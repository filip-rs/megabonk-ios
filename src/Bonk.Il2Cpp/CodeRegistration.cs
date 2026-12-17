using Bonk.Elf;
using Iced.Intel;
using Decoder = Iced.Intel.Decoder;

namespace Bonk.Il2Cpp;

/// <summary>One Il2CppCodeGenModule (one assembly): its method pointers indexed by method token RID - 1.</summary>
public sealed record CodeGenModule(string Name, ulong Address, ulong[] MethodPointers, ulong[] InvokerIndices,
    ulong ModuleInitializer, (uint Token, ulong Pointer)[] AdjustorThunks, (uint Token, int Index)[] ReversePInvokeWrapperIndices);

/// <summary>
/// The code-side IL2CPP registration tables (Il2CppCodeRegistration, Unity 2023.2 / metadata v29 layout), read from
/// the x86-64 GameAssembly.so with relocations applied. Every "pointer" is a virtual address in the original image.
/// </summary>
public sealed class CodeRegistration
{
    public required ulong Address { get; init; }
    public required ulong MetadataRegistration { get; init; }
    public required ulong CodeGenOptions { get; init; }
    public required ulong[] ReversePInvokeWrappers { get; init; }
    public required ulong ReversePInvokeWrappersAddress { get; init; }
    public required ulong[] GenericMethodPointers { get; init; }
    public required ulong[] GenericAdjustorThunks { get; init; }
    public required ulong[] InvokerPointers { get; init; }
    public required ulong InvokerPointersAddress { get; init; }
    public required ulong[] UnresolvedVirtualCallPointers { get; init; }
    public required ulong[] UnresolvedInstanceCallPointers { get; init; }
    public required ulong[] UnresolvedStaticCallPointers { get; init; }
    public required uint InteropDataCount { get; init; }
    public required ulong InteropData { get; init; }
    public required List<CodeGenModule> Modules { get; init; }

    /// <summary>Il2CppInteropData: 5 function pointers, then the guid and type pointers (56 bytes).</summary>
    public const int InteropDataSize = 56;

    /// <summary>
    /// Finds the registration through the generated s_Il2CppCodegenRegistration, which passes
    /// (&amp;g_CodeRegistration, &amp;g_MetadataRegistration, &amp;s_Il2CppCodeGenOptions) to il2cpp_codegen_register.
    /// </summary>
    /// <param name="registerFunction">Address of il2cpp_codegen_register (from the runtime map).</param>
    /// <param name="callers">Candidate functions (start, size) to search for the call.</param>
    public static CodeRegistration Find(ElfFile elf, RelocationIndex relocs, ulong registerFunction, IEnumerable<(ulong Start, ulong Size)> callers)
    {
        foreach (var (start, size) in callers)
        {
            if (size > 256 || !elf.TryVaToOffset(start, out _)) continue;
            var regs = new Dictionary<Register, ulong>();
            var dec = Decoder.Create(64, new ByteArrayCodeReader(elf.SpanAt(start, (int)size).ToArray()), start);
            while (dec.IP < start + size)
            {
                dec.Decode(out var ins);
                if (ins.Mnemonic == Mnemonic.Lea && ins.IsIPRelativeMemoryOperand)
                    regs[ins.Op0Register] = ins.IPRelativeMemoryAddress;
                else if (ins.Mnemonic == Mnemonic.Mov && ins.Op1Kind == OpKind.Memory && ins.IsIPRelativeMemoryOperand)
                    regs[ins.Op0Register] = ReadPointer(elf, relocs, ins.IPRelativeMemoryAddress);
                else if (ins.FlowControl is FlowControl.Call or FlowControl.UnconditionalBranch &&
                         ins.Op0Kind == OpKind.NearBranch64 && ins.NearBranchTarget == registerFunction &&
                         regs.TryGetValue(Register.RDI, out var code) && regs.TryGetValue(Register.RSI, out var meta))
                    return Read(elf, relocs, code, meta, regs.GetValueOrDefault(Register.RDX));
            }
        }
        throw new InvalidDataException("no call to il2cpp_codegen_register with constant arguments found");
    }

    /// <summary>Reads a pointer-sized slot, resolving the relocation that fills it at load time.</summary>
    public static ulong ReadPointer(ElfFile elf, RelocationIndex relocs, ulong va)
    {
        if (relocs.TryGet(va, out var rel))
        {
            if (rel.Type == RelocType.Relative) return (ulong)rel.Addend;
            if (rel.Symbol != 0)
            {
                var sym = elf.DynamicSymbols[(int)rel.Symbol];
                return sym.IsDefined ? sym.Value + (ulong)rel.Addend : 0;
            }
        }
        var sec = elf.SectionAt(va);
        return sec is null || !sec.HasFileData ? 0 : elf.ReadU64(va); // .bss reads as zero
    }

    private static ulong[] ReadPointers(ElfFile elf, RelocationIndex relocs, ulong va, long count)
    {
        if (va == 0 || count <= 0) return [];
        var a = new ulong[count];
        for (long i = 0; i < count; i++) a[i] = ReadPointer(elf, relocs, va + (ulong)(i * 8));
        return a;
    }

    public static CodeRegistration Read(ElfFile elf, RelocationIndex relocs, ulong code, ulong metadata, ulong options)
    {
        ulong P(ulong off) => ReadPointer(elf, relocs, code + off);
        uint U(ulong off) => elf.ReadU32(code + off);
        uint unresolved = U(56);
        var modules = new List<CodeGenModule>();
        uint moduleCount = U(120);
        ulong moduleArray = P(128);
        for (uint i = 0; i < moduleCount; i++)
        {
            ulong m = ReadPointer(elf, relocs, moduleArray + i * 8);
            ulong MP(ulong off) => ReadPointer(elf, relocs, m + off);
            uint MU(ulong off) => elf.ReadU32(m + off);
            string name = elf.ReadCString(MP(0));
            uint methodCount = MU(8);
            var methods = ReadPointers(elf, relocs, MP(16), methodCount);
            uint adjCount = MU(24);
            ulong adjArray = MP(32);
            var adjustors = new (uint, ulong)[adjCount];
            for (uint k = 0; k < adjCount; k++)
                adjustors[k] = (elf.ReadU32(adjArray + k * 16), ReadPointer(elf, relocs, adjArray + k * 16 + 8));
            ulong invokerIdx = MP(40);
            var invokers = new ulong[methodCount];
            for (uint k = 0; k < methodCount && invokerIdx != 0; k++) invokers[k] = (ulong)(long)elf.ReadI32(invokerIdx + k * 4);
            uint rpwCount = MU(48);
            ulong rpwArray = MP(56);
            var rpw = new (uint, int)[rpwCount];
            // Il2CppTokenIndexMethodTuple { u32 token; i32 index; void** method; u32 genericMethodIndex; } = 24 bytes
            for (uint k = 0; k < rpwCount; k++) rpw[k] = (elf.ReadU32(rpwArray + k * 24), elf.ReadI32(rpwArray + k * 24 + 4));
            modules.Add(new CodeGenModule(name, m, methods, invokers, MP(104), adjustors, rpw));
        }
        return new CodeRegistration
        {
            Address = code,
            MetadataRegistration = metadata,
            CodeGenOptions = options,
            ReversePInvokeWrappers = ReadPointers(elf, relocs, P(8), U(0)),
            ReversePInvokeWrappersAddress = P(8),
            GenericMethodPointers = ReadPointers(elf, relocs, P(24), U(16)),
            GenericAdjustorThunks = ReadPointers(elf, relocs, P(32), GenericAdjustorThunkCount(elf, relocs, metadata)),
            InvokerPointers = ReadPointers(elf, relocs, P(48), U(40)),
            InvokerPointersAddress = P(48),
            UnresolvedVirtualCallPointers = ReadPointers(elf, relocs, P(64), unresolved),
            UnresolvedInstanceCallPointers = ReadPointers(elf, relocs, P(72), unresolved),
            UnresolvedStaticCallPointers = ReadPointers(elf, relocs, P(80), unresolved),
            InteropDataCount = U(88),
            InteropData = P(96),
            Modules = modules,
        };
    }

    /// <summary>
    /// genericAdjustorThunks is indexed by Il2CppGenericMethodFunctionsDefinitions.indices.adjustorThunkIndex in the
    /// metadata registration's generic method table (16-byte entries: genericMethodIndex, methodIndex, invokerIndex,
    /// adjustorThunkIndex), so its length is the largest index used plus one.
    /// </summary>
    private static long GenericAdjustorThunkCount(ElfFile elf, RelocationIndex relocs, ulong metadataRegistration)
    {
        int count = elf.ReadI32(metadataRegistration + 32);
        ulong table = ReadPointer(elf, relocs, metadataRegistration + 40);
        long max = -1;
        for (int i = 0; i < count && table != 0; i++) max = Math.Max(max, elf.ReadI32(table + (ulong)i * 16 + 12));
        return max + 1;
    }

    /// <summary>CodeGenModule.moduleInitializer offset.</summary>
    public const int ModuleInitializerOffset = 104;

    /// <summary>
    /// Pointer slots the native runtime calls through with a fixed C signature, as (slot, target, kind): invokers,
    /// module initializers, P/Invoke marshaling and CCW factories, reverse P/Invoke wrappers. Everything else in the
    /// tables is only ever called by generated code (or passed to an invoker), so it can stay a guest address.
    /// </summary>
    public IEnumerable<(ulong Slot, ulong Target, string Kind)> NativeCallSlots(ElfFile elf, RelocationIndex relocs)
    {
        for (int i = 0; i < InvokerPointers.Length; i++)
            if (InvokerPointers[i] != 0) yield return (InvokerPointersAddress + (ulong)i * 8, InvokerPointers[i], "invoker");
        for (int i = 0; i < ReversePInvokeWrappers.Length; i++)
            if (ReversePInvokeWrappers[i] != 0) yield return (ReversePInvokeWrappersAddress + (ulong)i * 8, ReversePInvokeWrappers[i], "reverse-pinvoke");
        foreach (var m in Modules)
            if (m.ModuleInitializer != 0) yield return (m.Address + ModuleInitializerOffset, m.ModuleInitializer, "module-init");
        string[] interopKinds = ["delegate-pinvoke", "marshal-to-native", "marshal-from-native", "marshal-cleanup", "create-ccw"];
        for (uint i = 0; i < InteropDataCount; i++)
            for (int f = 1; f < 5; f++) // [0] delegatePInvokeWrapper is a method pointer for delegates: generated code calls it
            {
                ulong slot = InteropData + i * InteropDataSize + (ulong)(f * 8);
                ulong p = ReadPointer(elf, relocs, slot);
                if (p != 0) yield return (slot, p, interopKinds[f]);
            }
    }

    /// <summary>Every code address the native runtime can call directly, with the kind of table it came from.</summary>
    public IEnumerable<(ulong Target, string Kind)> NativeEntryPoints(ElfFile elf, RelocationIndex relocs)
    {
        foreach (var m in Modules)
        {
            foreach (var p in m.MethodPointers) if (p != 0) yield return (p, "method");
            foreach (var (_, p) in m.AdjustorThunks) if (p != 0) yield return (p, "adjustor");
            if (m.ModuleInitializer != 0) yield return (m.ModuleInitializer, "module-init");
        }
        foreach (var p in GenericMethodPointers) if (p != 0) yield return (p, "generic-method");
        foreach (var p in GenericAdjustorThunks) if (p != 0) yield return (p, "generic-adjustor");
        foreach (var p in InvokerPointers) if (p != 0) yield return (p, "invoker");
        foreach (var p in ReversePInvokeWrappers) if (p != 0) yield return (p, "reverse-pinvoke");
        foreach (var p in UnresolvedVirtualCallPointers.Concat(UnresolvedInstanceCallPointers).Concat(UnresolvedStaticCallPointers))
            if (p != 0) yield return (p, "unresolved-call");
        for (uint i = 0; i < InteropDataCount; i++)
            for (int f = 0; f < 5; f++) // delegatePInvoke, marshalToNative, marshalFromNative, marshalCleanup, createCCW
            {
                ulong p = ReadPointer(elf, relocs, InteropData + i * InteropDataSize + (ulong)(f * 8));
                if (p != 0) yield return (p, "interop");
            }
    }
}
