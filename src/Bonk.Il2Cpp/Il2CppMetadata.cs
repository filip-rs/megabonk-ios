using System.Buffers.Binary;
using System.Text;

namespace Bonk.Il2Cpp;

/// <summary>Il2CppMethodDefinition (metadata v29).</summary>
public readonly record struct MethodDef(
    uint NameIndex, int DeclaringType, int ReturnType, int ParameterStart, int GenericContainerIndex,
    uint Token, ushort Flags, ushort IFlags, ushort Slot, ushort ParameterCount)
{
    public const ushort METHOD_ATTRIBUTE_STATIC = 0x0010, METHOD_ATTRIBUTE_VIRTUAL = 0x0040,
        METHOD_ATTRIBUTE_ABSTRACT = 0x0400, METHOD_ATTRIBUTE_PINVOKE_IMPL = 0x2000;
    public const ushort METHOD_IMPL_ATTRIBUTE_INTERNAL_CALL = 0x1000, METHOD_IMPL_ATTRIBUTE_RUNTIME = 0x0003;

    public bool IsStatic => (Flags & METHOD_ATTRIBUTE_STATIC) != 0;
    public bool IsAbstract => (Flags & METHOD_ATTRIBUTE_ABSTRACT) != 0;
    public bool IsPInvoke => (Flags & METHOD_ATTRIBUTE_PINVOKE_IMPL) != 0;
    public bool IsInternalCall => (IFlags & METHOD_IMPL_ATTRIBUTE_INTERNAL_CALL) != 0;
}

/// <summary>Il2CppTypeDefinition (metadata v29).</summary>
public readonly record struct TypeDef(
    uint NameIndex, uint NamespaceIndex, int ByvalTypeIndex, int DeclaringTypeIndex, int ParentIndex,
    int ElementTypeIndex, int GenericContainerIndex, uint Flags, int FieldStart, int MethodStart,
    int EventStart, int PropertyStart, int NestedTypesStart, int InterfacesStart, int VtableStart,
    int InterfaceOffsetsStart, ushort MethodCount, ushort PropertyCount, ushort FieldCount, ushort EventCount,
    ushort NestedTypeCount, ushort VtableCount, ushort InterfacesCount, ushort InterfaceOffsetsCount,
    uint Bitfield, uint Token)
{
    public bool IsValueType => (Bitfield & 1) != 0;
    public bool IsEnum => (Bitfield & 2) != 0;
}

/// <summary>Il2CppImageDefinition (metadata v29).</summary>
public readonly record struct ImageDef(
    uint NameIndex, int AssemblyIndex, int TypeStart, uint TypeCount, int ExportedTypeStart, uint ExportedTypeCount,
    int EntryPointIndex, uint Token, int CustomAttributeStart, uint CustomAttributeCount);

/// <summary>
/// Reader for IL2CPP global-metadata.dat. Supports format version 29 (Unity 2021.3 – 2023.x); other versions are
/// rejected with a clear error rather than mis-parsed.
/// </summary>
public sealed class Il2CppMetadata
{
    public const uint Sanity = 0xFAB11BAF;
    public const int HeaderSize = 256;
    public const int MethodDefSize = 32, TypeDefSize = 88, ImageDefSize = 40;

    /// <summary>Header table names, in file order (each is an offset/size pair).</summary>
    public static readonly string[] TableNames =
    [
        "stringLiteral", "stringLiteralData", "string", "events", "properties", "methods",
        "parameterDefaultValues", "fieldDefaultValues", "fieldAndParameterDefaultValueData", "fieldMarshaledSizes",
        "parameters", "fields", "genericParameters", "genericParameterConstraints", "genericContainers",
        "nestedTypes", "interfaces", "vtableMethods", "interfaceOffsets", "typeDefinitions", "images",
        "assemblies", "fieldRefs", "referencedAssemblies", "attributeData", "attributeDataRange",
        "unresolvedVirtualCallParameterTypes", "unresolvedVirtualCallParameterRanges",
        "windowsRuntimeTypeNames", "windowsRuntimeStrings", "exportedTypeDefinitions",
    ];

    public byte[] Data { get; }
    public int Version { get; }
    public IReadOnlyDictionary<string, (int Offset, int Size)> Tables { get; }
    public MethodDef[] Methods { get; }
    public TypeDef[] Types { get; }
    public ImageDef[] Images { get; }

    private Il2CppMetadata(byte[] data)
    {
        Data = data;
        var s = data.AsSpan();
        if (BinaryPrimitives.ReadUInt32LittleEndian(s) != Sanity)
            throw new InvalidDataException("global-metadata.dat: bad magic (encrypted or not IL2CPP metadata)");
        Version = BinaryPrimitives.ReadInt32LittleEndian(s[4..]);
        if (Version != 29)
            throw new NotSupportedException($"global-metadata.dat version {Version} is not supported yet (expected 29)");

        var tables = new Dictionary<string, (int, int)>();
        for (int i = 0; i < TableNames.Length; i++)
        {
            int off = BinaryPrimitives.ReadInt32LittleEndian(s[(8 + i * 8)..]);
            int size = BinaryPrimitives.ReadInt32LittleEndian(s[(12 + i * 8)..]);
            if (off < 0 || size < 0 || (long)off + size > data.Length)
                throw new InvalidDataException($"global-metadata.dat: table {TableNames[i]} out of range");
            tables[TableNames[i]] = (off, size);
        }
        Tables = tables;
        if (tables["stringLiteral"].Item1 != HeaderSize)
            throw new InvalidDataException("global-metadata.dat: unexpected header size; layout differs from v29");

        Methods = ReadArray(tables["methods"], MethodDefSize, o => new MethodDef(
            U32(data, o), I32(data, o + 4), I32(data, o + 8), I32(data, o + 12), I32(data, o + 16),
            U32(data, o + 20), U16(data, o + 24), U16(data, o + 26), U16(data, o + 28), U16(data, o + 30)));

        Types = ReadArray(tables["typeDefinitions"], TypeDefSize, o => new TypeDef(
            U32(data, o), U32(data, o + 4), I32(data, o + 8), I32(data, o + 12), I32(data, o + 16), I32(data, o + 20), I32(data, o + 24),
            U32(data, o + 28), I32(data, o + 32), I32(data, o + 36), I32(data, o + 40), I32(data, o + 44), I32(data, o + 48),
            I32(data, o + 52), I32(data, o + 56), I32(data, o + 60),
            U16(data, o + 64), U16(data, o + 66), U16(data, o + 68), U16(data, o + 70), U16(data, o + 72), U16(data, o + 74),
            U16(data, o + 76), U16(data, o + 78), U32(data, o + 80), U32(data, o + 84)));

        Images = ReadArray(tables["images"], ImageDefSize, o => new ImageDef(
            U32(data, o), I32(data, o + 4), I32(data, o + 8), U32(data, o + 12), I32(data, o + 16), U32(data, o + 20),
            I32(data, o + 24), U32(data, o + 28), I32(data, o + 32), U32(data, o + 36)));

        // Cross-check: images must exactly tile the type table.
        long covered = Images.Length == 0 ? 0 : Images.Max(i => (long)i.TypeStart + i.TypeCount);
        if (covered != Types.Length)
            throw new InvalidDataException($"global-metadata.dat: images cover {covered} types but there are {Types.Length}");
    }

    public static Il2CppMetadata Load(string path) => new(File.ReadAllBytes(path));

    /// <summary>Il2CppParameterDefinition: nameIndex, token, typeIndex (12 bytes).</summary>
    public (uint NameIndex, uint Token, int TypeIndex) Parameter(int index)
    {
        var (off, _) = Tables["parameters"];
        int o = off + index * 12;
        return (U32(Data, o), U32(Data, o + 4), I32(Data, o + 8));
    }

    /// <summary>Il2CppFieldDefinition: nameIndex, typeIndex, token (12 bytes).</summary>
    public (uint NameIndex, int TypeIndex, uint Token) Field(int index)
    {
        var (off, _) = Tables["fields"];
        int o = off + index * 12;
        return (U32(Data, o), I32(Data, o + 4), U32(Data, o + 8));
    }

    public string GetString(uint index)
    {
        var (off, size) = Tables["string"];
        var span = Data.AsSpan(off + (int)index, size - (int)index);
        int end = span.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? span : span[..end]);
    }

    /// <summary>
    /// Full name with nested types separated by '/' ("Ns.Outer/Inner"). The declaring type comes from the nestedTypes
    /// table: TypeDef.DeclaringTypeIndex indexes the runtime type table in the binary, not the type definitions.
    /// </summary>
    public string TypeFullName(int typeIndex)
    {
        var t = Types[typeIndex];
        var name = GetString(t.NameIndex);
        if (DeclaringTypes.TryGetValue(typeIndex, out int outer)) return TypeFullName(outer) + "/" + name;
        var ns = GetString(t.NamespaceIndex);
        return ns.Length > 0 ? ns + "." + name : name;
    }

    private Dictionary<int, int>? _declaring;

    /// <summary>Nested type definition index → declaring type definition index.</summary>
    public IReadOnlyDictionary<int, int> DeclaringTypes => _declaring ??= BuildDeclaringTypes();

    private Dictionary<int, int> BuildDeclaringTypes()
    {
        var map = new Dictionary<int, int>();
        var (off, size) = Tables["nestedTypes"];
        for (int i = 0; i < Types.Length; i++)
        {
            var t = Types[i];
            for (int k = 0; k < t.NestedTypeCount; k++)
            {
                long o = off + (long)(t.NestedTypesStart + k) * 4;
                if (o + 4 > off + size) break;
                map.TryAdd(I32(Data, (int)o), i);
            }
        }
        return map;
    }

    public string MethodFullName(int methodIndex)
    {
        var m = Methods[methodIndex];
        return TypeFullName(m.DeclaringType) + "::" + GetString(m.NameIndex);
    }

    /// <summary>Image name (e.g. "Assembly-CSharp.dll") that declares the given type.</summary>
    public string ImageOfType(int typeIndex)
    {
        foreach (var img in Images)
            if (typeIndex >= img.TypeStart && typeIndex < img.TypeStart + img.TypeCount)
                return GetString(img.NameIndex);
        return "?";
    }

    private T[] ReadArray<T>((int Offset, int Size) table, int recordSize, Func<int, T> read)
    {
        if (table.Size % recordSize != 0)
            throw new InvalidDataException($"global-metadata.dat: table size {table.Size} is not a multiple of {recordSize}");
        var arr = new T[table.Size / recordSize];
        for (int i = 0; i < arr.Length; i++) arr[i] = read(table.Offset + i * recordSize);
        return arr;
    }

    private static ushort U16(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt16LittleEndian(s[o..]);
    private static uint U32(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt32LittleEndian(s[o..]);
    private static int I32(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadInt32LittleEndian(s[o..]);
}
