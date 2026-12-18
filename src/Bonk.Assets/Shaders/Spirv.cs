using System.Buffers.Binary;
using System.Text;

namespace Bonk.Assets.Shaders;

public enum SpirvResourceKind
{
    UniformBuffer,
    StorageBuffer,
    Texture,
    StorageTexture,
    Sampler,
}

public sealed class SpirvResource
{
    public uint Id;
    public SpirvResourceKind Kind;
    public uint DescSet;
    public uint Binding;
    public uint ImageDim;
    public string Name = "";
    public string TypeName = "";
    public bool IsCombinedSampler;
}

/// <summary>
/// Minimal SPIR-V module reader: entry point, global resource variables (bindings, kinds, image dimensions,
/// names) and which sampler variable samples each texture variable. Enough to split Unity's Vulkan program
/// containers into per-stage Metal programs and parameter tables.
/// </summary>
public sealed class SpirvModule
{
    public const uint Magic = 0x07230203;

    public uint ExecutionModel;
    public string EntryPointName = "main";
    public List<SpirvResource> Resources { get; } = [];
    public Dictionary<uint, uint> TextureToSamplerVar { get; } = [];

    private const int OpEntryPoint = 15, OpName = 5, OpDecorate = 71, OpTypeImage = 25, OpTypeSampler = 26,
        OpTypeSampledImage = 27, OpTypeStruct = 30, OpTypePointer = 32, OpTypeArray = 28, OpTypeRuntimeArray = 29,
        OpVariable = 59, OpLoad = 61, OpSampledImage = 86;

    private const uint DecBlock = 2, DecBufferBlock = 3, DecBinding = 33, DecDescriptorSet = 34;
    private const uint StorageUniformConstant = 0, StorageUniform = 2, StorageStorageBuffer = 12;

    public static bool LooksLikeSpirv(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 20 && bytes.Length % 4 == 0 && BinaryPrimitives.ReadUInt32LittleEndian(bytes) == Magic;

    public static SpirvModule Parse(byte[] bytes)
    {
        if (!LooksLikeSpirv(bytes)) throw new InvalidDataException("not a SPIR-V module");
        var words = new uint[bytes.Length / 4];
        for (int i = 0; i < words.Length; i++) words[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i * 4));

        var m = new SpirvModule();
        var names = new Dictionary<uint, string>();
        var setOf = new Dictionary<uint, uint>();
        var bindingOf = new Dictionary<uint, uint>();
        var isStruct = new HashSet<uint>();
        var isBlock = new HashSet<uint>();
        var isBufferBlock = new HashSet<uint>();
        var ptrPointee = new Dictionary<uint, uint>();
        var imageDim = new Dictionary<uint, uint>();
        var imageSampled = new Dictionary<uint, uint>();
        var isSamplerType = new HashSet<uint>();
        var sampledImageInner = new Dictionary<uint, uint>();
        var arrayElem = new Dictionary<uint, uint>();
        var variables = new List<(uint TypeId, uint Id, uint Storage)>();
        var loadResult = new Dictionary<uint, uint>();
        var sampledImageLinks = new List<(uint Image, uint Sampler)>();

        for (int i = 5; i < words.Length;)
        {
            uint w = words[i];
            int op = (int)(w & 0xFFFF);
            int count = (int)(w >> 16);
            if (count == 0 || i + count > words.Length) break;
            switch (op)
            {
                case OpEntryPoint:
                    m.ExecutionModel = words[i + 1];
                    m.EntryPointName = ReadLiteral(words, i + 3, count - 3);
                    break;
                case OpName:
                    names[words[i + 1]] = ReadLiteral(words, i + 2, count - 2);
                    break;
                case OpDecorate:
                    if (count >= 3)
                    {
                        uint target = words[i + 1], dec = words[i + 2];
                        if (dec == DecBinding && count > 3) bindingOf[target] = words[i + 3];
                        else if (dec == DecDescriptorSet && count > 3) setOf[target] = words[i + 3];
                        else if (dec == DecBlock) isBlock.Add(target);
                        else if (dec == DecBufferBlock) isBufferBlock.Add(target);
                    }
                    break;
                case OpTypeImage:
                    imageDim[words[i + 1]] = words[i + 3];
                    imageSampled[words[i + 1]] = count > 7 ? words[i + 7] : 0;
                    break;
                case OpTypeSampler:
                    isSamplerType.Add(words[i + 1]);
                    break;
                case OpTypeSampledImage:
                    sampledImageInner[words[i + 1]] = words[i + 2];
                    break;
                case OpTypeStruct:
                    isStruct.Add(words[i + 1]);
                    break;
                case OpTypeArray:
                case OpTypeRuntimeArray:
                    arrayElem[words[i + 1]] = words[i + 2];
                    break;
                case OpTypePointer:
                    ptrPointee[words[i + 1]] = words[i + 3];
                    break;
                case OpVariable:
                    variables.Add((words[i + 1], words[i + 2], words[i + 3]));
                    break;
                case OpLoad:
                    loadResult[words[i + 2]] = words[i + 3];
                    break;
                case OpSampledImage:
                    sampledImageLinks.Add((words[i + 3], words[i + 4]));
                    break;
            }
            i += count;
        }

        uint Unwrap(uint t)
        {
            for (int i = 0; i < 8 && arrayElem.TryGetValue(t, out var e); i++) t = e;
            return t;
        }

        foreach (var (typeId, id, storage) in variables)
        {
            if (storage is not (StorageUniformConstant or StorageUniform or StorageStorageBuffer)) continue;
            if (!ptrPointee.TryGetValue(typeId, out var pointee)) continue;
            pointee = Unwrap(pointee);
            var res = new SpirvResource
            {
                Id = id, DescSet = setOf.TryGetValue(id, out var ds) ? ds : 0u, Binding = bindingOf.TryGetValue(id, out var bd) ? bd : 0u,
                Name = names.TryGetValue(id, out var vn0) ? vn0 : ""
            };

            if (storage == StorageUniformConstant)
            {
                uint t = pointee;
                if (sampledImageInner.TryGetValue(t, out var inner)) { t = inner; res.IsCombinedSampler = true; }
                if (imageDim.TryGetValue(t, out var dim))
                {
                    res.Kind = (imageSampled.TryGetValue(t, out var sp) ? sp : 0) == 2 ? SpirvResourceKind.StorageTexture : SpirvResourceKind.Texture;
                    res.ImageDim = dim;
                    res.TypeName = names.TryGetValue(t, out var tn) ? tn : "";
                }
                else if (isSamplerType.Contains(t) || isSamplerType.Contains(pointee))
                {
                    res.Kind = SpirvResourceKind.Sampler;
                }
                else continue;
            }
            else
            {
                bool storageBuffer = storage == StorageStorageBuffer || isBufferBlock.Contains(pointee);
                res.Kind = storageBuffer ? SpirvResourceKind.StorageBuffer : SpirvResourceKind.UniformBuffer;
                res.TypeName = names.TryGetValue(pointee, out var tn2) ? tn2 : "";
            }
            m.Resources.Add(res);
        }

        uint ResolveVar(uint id)
        {
            for (int i = 0; i < 8 && loadResult.TryGetValue(id, out var p); i++) id = p;
            return id;
        }
        var resIds = m.Resources.Select(r => r.Id).ToHashSet();
        foreach (var (imageOp, samplerOp) in sampledImageLinks)
        {
            uint img = ResolveVar(imageOp), smp = ResolveVar(samplerOp);
            if (resIds.Contains(img) && resIds.Contains(smp)) m.TextureToSamplerVar[img] = smp;
        }
        return m;
    }

    private static string ReadLiteral(uint[] words, int at, int count)
    {
        var bytes = new byte[count * 4];
        for (int i = 0; i < count; i++) BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[at + i]);
        int end = Array.IndexOf(bytes, (byte)0);
        if (end < 0) end = bytes.Length;
        return Encoding.UTF8.GetString(bytes, 0, end);
    }
}
