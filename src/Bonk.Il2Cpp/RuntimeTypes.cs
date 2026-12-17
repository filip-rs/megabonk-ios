using Bonk.Elf;

namespace Bonk.Il2Cpp;

/// <summary>An Il2CppType as stored in the binary: the data union, attributes, type kind and by-ref flag.</summary>
public readonly record struct RtType(ulong Address, ulong Data, int Attrs, int Kind, bool ByRef);

/// <summary>
/// The runtime type table of the metadata registration (Il2CppType structs in the binary), with the C types IL2CPP's
/// generated code uses for them at native call boundaries (internal calls).
/// </summary>
public sealed class RuntimeTypes
{
    public const int VOID = 0x01, BOOLEAN = 0x02, CHAR = 0x03, I1 = 0x04, U1 = 0x05, I2 = 0x06, U2 = 0x07, I4 = 0x08, U4 = 0x09,
        I8 = 0x0a, U8 = 0x0b, R4 = 0x0c, R8 = 0x0d, STRING = 0x0e, PTR = 0x0f, VALUETYPE = 0x11, CLASS = 0x12, VAR = 0x13,
        ARRAY = 0x14, GENERICINST = 0x15, TYPEDBYREF = 0x16, I = 0x18, U = 0x19, FNPTR = 0x1b, OBJECT = 0x1c, SZARRAY = 0x1d, MVAR = 0x1e;

    private readonly ElfFile _elf;
    private readonly RelocationIndex _relocs;
    private readonly Il2CppMetadata _meta;
    private readonly ulong[] _types;

    public RuntimeTypes(ElfFile elf, RelocationIndex relocs, ulong metadataRegistration, Il2CppMetadata meta)
    {
        _elf = elf;
        _relocs = relocs;
        _meta = meta;
        int count = elf.ReadI32(metadataRegistration + 48);
        ulong array = CodeRegistration.ReadPointer(elf, relocs, metadataRegistration + 56);
        _types = new ulong[count];
        for (int i = 0; i < count; i++) _types[i] = CodeRegistration.ReadPointer(elf, relocs, array + (ulong)i * 8);
    }

    public int Count => _types.Length;

    public RtType ByIndex(int typeIndex) => At(_types[typeIndex]);

    public RtType At(ulong address)
    {
        uint bits = _elf.ReadU32(address + 8);
        int kind = (int)((bits >> 16) & 0xFF);
        // The union holds a pointer for PTR/SZARRAY/ARRAY/GENERICINST (relocated) and an index otherwise.
        ulong data = kind is PTR or SZARRAY or ARRAY or GENERICINST or FNPTR
            ? CodeRegistration.ReadPointer(_elf, _relocs, address)
            : _elf.ReadU64(address);
        return new RtType(address, data, (int)(bits & 0xFFFF), kind, ((bits >> 29) & 1) != 0);
    }

    /// <summary>The type's name as IL2CPP spells it in internal call names ("System.Int32", "A.B/C&amp;", "List`1&lt;X&gt;").</summary>
    public string Name(RtType t)
    {
        string n = t.Kind switch
        {
            VOID => "System.Void", BOOLEAN => "System.Boolean", CHAR => "System.Char", I1 => "System.SByte", U1 => "System.Byte",
            I2 => "System.Int16", U2 => "System.UInt16", I4 => "System.Int32", U4 => "System.UInt32", I8 => "System.Int64",
            U8 => "System.UInt64", R4 => "System.Single", R8 => "System.Double", STRING => "System.String", I => "System.IntPtr",
            U => "System.UIntPtr", OBJECT => "System.Object", TYPEDBYREF => "System.TypedReference",
            CLASS or VALUETYPE => _meta.TypeFullName((int)(uint)t.Data),
            PTR => Name(At(t.Data)) + "*",
            SZARRAY => Name(At(t.Data)) + "[]",
            GENERICINST => GenericName(t.Data),
            _ => $"?{t.Kind:x}",
        };
        return t.ByRef ? n + "&" : n;
    }

    private string GenericName(ulong genericClass)
    {
        // Il2CppGenericClass { const Il2CppType* type; Il2CppGenericContext { class_inst, method_inst }; cached_class }
        var def = At(CodeRegistration.ReadPointer(_elf, _relocs, genericClass));
        ulong inst = CodeRegistration.ReadPointer(_elf, _relocs, genericClass + 8);
        var args = new List<string>();
        if (inst != 0)
        {
            uint argc = _elf.ReadU32(inst);
            ulong argv = CodeRegistration.ReadPointer(_elf, _relocs, inst + 8);
            for (uint i = 0; i < argc; i++) args.Add(Name(At(CodeRegistration.ReadPointer(_elf, _relocs, argv + i * 8))));
        }
        return Name(def with { ByRef = false }) + "<" + string.Join(",", args) + ">";
    }

    /// <summary>
    /// The C type generated code passes for this type across a native call, or null (with the reason) when it is a
    /// structure passed by value, which needs a layout-aware bridge.
    /// </summary>
    public string? CType(RtType t, out string? problem)
    {
        problem = null;
        if (t.ByRef) return "void*";
        switch (t.Kind)
        {
            case VOID: return "void";
            case BOOLEAN: return "bool";
            case CHAR: return "char16_t";
            case I1: return "int8_t";
            case U1: return "uint8_t";
            case I2: return "int16_t";
            case U2: return "uint16_t";
            case I4: return "int32_t";
            case U4: return "uint32_t";
            case I8: return "int64_t";
            case U8: return "uint64_t";
            case R4: return "float";
            case R8: return "double";
            case I: return "intptr_t";
            case U: return "uintptr_t";
            case STRING or PTR or CLASS or OBJECT or SZARRAY or ARRAY or FNPTR: return "void*";
            case VALUETYPE:
            {
                var td = _meta.Types[(int)(uint)t.Data];
                if (td.IsEnum && td.ElementTypeIndex >= 0) return CType(ByIndex(td.ElementTypeIndex), out problem);
                problem = $"structure {Name(t)} by value";
                return null;
            }
            case GENERICINST:
            {
                var def = At(CodeRegistration.ReadPointer(_elf, _relocs, t.Data));
                if (def.Kind == CLASS) return "void*";
                problem = $"structure {Name(t)} by value";
                return null;
            }
            default:
                problem = $"type kind 0x{t.Kind:x}";
                return null;
        }
    }

    /// <summary>
    /// The C function type of a method as IL2CPP calls it natively (for internal calls: this first for instance
    /// methods, no trailing MethodInfo*), e.g. "float(void*, int32_t)", or null with the reason.
    /// </summary>
    public string? CFunctionType(int methodIndex, out string? problem)
    {
        var m = _meta.Methods[methodIndex];
        var ret = CType(ByIndex(m.ReturnType), out problem);
        if (ret is null) return null;
        var ps = new List<string>();
        if (!m.IsStatic) ps.Add("void*");
        for (int i = 0; i < m.ParameterCount; i++)
        {
            var pt = CType(ByIndex(_meta.Parameter(m.ParameterStart + i).TypeIndex), out problem);
            if (pt is null) return null;
            ps.Add(pt);
        }
        return $"{ret}({string.Join(", ", ps)})";
    }

    public IReadOnlyList<string> ParameterNames(int methodIndex)
    {
        var m = _meta.Methods[methodIndex];
        return Enumerable.Range(0, m.ParameterCount).Select(i => Name(ByIndex(_meta.Parameter(m.ParameterStart + i).TypeIndex))).ToList();
    }
}
