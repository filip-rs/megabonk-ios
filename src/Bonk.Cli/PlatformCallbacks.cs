using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Bonk.Il2Cpp;

namespace Bonk.Cli;

/// <summary>
/// Engine callbacks the target platform's player looks up in the managed engine assemblies but the game's own build
/// (made for another platform) does not have. Unity builds UnityEngine.*Module.dll per platform: the iOS variants carry
/// [RequiredByNativeCode] methods (for example AudioSettings.Mobile.InvokeOnMuteStateChanged) that the Linux
/// variants leave out. The runtime answers lookups of these with stand-ins that return a default value.
/// </summary>
internal static class PlatformCallbacks
{
    /// <param name="Return">'v' void, 'b' bool, 'i' int32, 'l' int64, 'f' float, 'd' double, 'o' reference type.</param>
    public sealed record Callback(string Type, string Method, int ParameterCount, char Return);

    public static (List<Callback> Callbacks, List<string> Skipped) Find(string platformManagedDir, Il2CppMetadata game)
    {
        var have = new HashSet<(string, string, int)>();
        var gameTypes = new HashSet<string>(StringComparer.Ordinal);
        for (int t = 0; t < game.Types.Length; t++) gameTypes.Add(game.TypeFullName(t));
        for (int m = 0; m < game.Methods.Length; m++)
        {
            var md = game.Methods[m];
            have.Add((game.TypeFullName(md.DeclaringType), game.GetString(md.NameIndex), md.ParameterCount));
        }

        var callbacks = new List<Callback>();
        var skipped = new List<string>();
        foreach (var dll in Directory.EnumerateFiles(platformManagedDir, "UnityEngine*.dll").Order(StringComparer.Ordinal))
        {
            using var pe = new PEReader(File.OpenRead(dll));
            if (!pe.HasMetadata) continue;
            var md = pe.GetMetadataReader();
            foreach (var th in md.TypeDefinitions)
            {
                var type = md.GetTypeDefinition(th);
                var typeName = FullName(md, type);
                foreach (var mh in type.GetMethods())
                {
                    var method = md.GetMethodDefinition(mh);
                    if (!HasAttribute(md, method.GetCustomAttributes(), "RequiredByNativeCodeAttribute")) continue;
                    var name = md.GetString(method.Name);
                    if (!gameTypes.Contains(typeName))
                    {
                        // The game's build stripped the whole class: the player cannot find it, so no stand-in can be
                        // attached; il2cpp_runtime_invoke ignores the resulting NULL method instead.
                        skipped.Add($"{typeName}::{name} (class not in the game)");
                        continue;
                    }
                    var sig = method.DecodeSignature(new KindProvider(), null);
                    if (have.Contains((typeName, name, sig.ParameterTypes.Length))) continue;
                    if (sig.ReturnType == '?') { skipped.Add($"{typeName}::{name} (returns a structure)"); continue; }
                    callbacks.Add(new Callback(typeName, name, sig.ParameterTypes.Length, sig.ReturnType));
                }
            }
        }
        return (callbacks, skipped);
    }

    private static string FullName(MetadataReader md, TypeDefinition t)
    {
        var name = md.GetString(t.Name);
        if (t.GetDeclaringType() is { IsNil: false } outer) return FullName(md, md.GetTypeDefinition(outer)) + "/" + name;
        var ns = md.GetString(t.Namespace);
        return ns.Length > 0 ? ns + "." + name : name;
    }

    private static bool HasAttribute(MetadataReader md, CustomAttributeHandleCollection attrs, string name)
    {
        foreach (var h in attrs)
        {
            var ctor = md.GetCustomAttribute(h).Constructor;
            StringHandle typeName = ctor.Kind switch
            {
                HandleKind.MemberReference when md.GetMemberReference((MemberReferenceHandle)ctor).Parent.Kind == HandleKind.TypeReference =>
                    md.GetTypeReference((TypeReferenceHandle)md.GetMemberReference((MemberReferenceHandle)ctor).Parent).Name,
                HandleKind.MethodDefinition => md.GetTypeDefinition(md.GetMethodDefinition((MethodDefinitionHandle)ctor).GetDeclaringType()).Name,
                _ => default,
            };
            if (!typeName.IsNil && md.GetString(typeName) == name) return true;
        }
        return false;
    }

    /// <summary>Classifies a signature's return type into the kinds the runtime stand-ins support ('?' otherwise).</summary>
    private sealed class KindProvider : ISignatureTypeProvider<char, object?>
    {
        public char GetPrimitiveType(PrimitiveTypeCode c) => c switch
        {
            PrimitiveTypeCode.Void => 'v',
            PrimitiveTypeCode.Boolean => 'b',
            PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16 or PrimitiveTypeCode.Byte
                or PrimitiveTypeCode.SByte or PrimitiveTypeCode.Char => 'i',
            PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64 or PrimitiveTypeCode.IntPtr or PrimitiveTypeCode.UIntPtr => 'l',
            PrimitiveTypeCode.Single => 'f',
            PrimitiveTypeCode.Double => 'd',
            PrimitiveTypeCode.String or PrimitiveTypeCode.Object => 'o',
            _ => '?',
        };
        public char GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte kind) => kind == (byte)SignatureTypeKind.ValueType ? '?' : 'o';
        public char GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte kind) => kind == (byte)SignatureTypeKind.ValueType ? '?' : 'o';
        public char GetSZArrayType(char e) => 'o';
        public char GetArrayType(char e, ArrayShape s) => 'o';
        public char GetByReferenceType(char e) => 'l';
        public char GetPointerType(char e) => 'l';
        public char GetGenericInstantiation(char g, ImmutableArray<char> a) => g;
        public char GetGenericMethodParameter(object? c, int i) => '?';
        public char GetGenericTypeParameter(object? c, int i) => '?';
        public char GetFunctionPointerType(MethodSignature<char> s) => 'l';
        public char GetModifiedType(char m, char u, bool req) => u;
        public char GetPinnedType(char e) => e;
        public char GetTypeFromSpecification(MetadataReader r, object? c, TypeSpecificationHandle h, byte kind) => kind == (byte)SignatureTypeKind.ValueType ? '?' : 'o';
    }
}
