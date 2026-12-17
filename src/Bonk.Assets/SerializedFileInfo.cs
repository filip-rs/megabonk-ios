using System.Buffers.Binary;
using System.Text;

namespace Bonk.Assets;

public readonly record struct SerializedType(int ClassId, bool IsStripped, short ScriptTypeIndex);

public readonly record struct SerializedObject(long PathId, long ByteStart, uint ByteSize, int TypeIndex);

public readonly record struct SerializedExternal(Guid Guid, int Type, string PathName);

/// <summary>
/// Header-level view of a Unity serialized file (format 14+, tested on 22): types, object table, externals.
/// Does not parse object contents.
/// </summary>
public sealed class SerializedFileInfo
{
    public required string Path { get; init; }
    public required uint FormatVersion { get; init; }
    public required string UnityVersion { get; init; }
    public required int TargetPlatform { get; init; }
    public required bool EnableTypeTree { get; init; }
    public required bool BigEndian { get; init; }
    public required long DataOffset { get; init; }
    public required long FileSize { get; init; }
    public required IReadOnlyList<SerializedType> Types { get; init; }
    public required IReadOnlyList<SerializedObject> Objects { get; init; }
    public required IReadOnlyList<SerializedExternal> Externals { get; init; }

    public int ClassIdOf(in SerializedObject o) => Types[o.TypeIndex].ClassId;

    /// <summary>Cheap check whether a file looks like a Unity serialized file (not a bundle).</summary>
    public static bool LooksLikeSerializedFile(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            Span<byte> h = stackalloc byte[64];
            if (fs.Read(h) < 64) return false;
            uint version = BinaryPrimitives.ReadUInt32BigEndian(h[8..]);
            if (version is < 9 or > 64) return false;
            int vpos = version >= 22 ? 48 : 20;
            return h[vpos] is >= (byte)'1' and <= (byte)'9' && h[vpos + 4] == (byte)'.';
        }
        catch (IOException) { return false; }
    }

    public static SerializedFileInfo Read(string path)
    {
        using var fs = File.OpenRead(path);
        var head = new byte[48];
        fs.ReadExactly(head);
        uint version = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(8));
        if (version < 14) throw new NotSupportedException($"{path}: serialized format {version} is too old");

        long metadataSize, fileSize, dataOffset, metaStart;
        bool bigEndian;
        if (version >= 22)
        {
            bigEndian = head[16] != 0;
            metadataSize = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(20));
            fileSize = BinaryPrimitives.ReadInt64BigEndian(head.AsSpan(24));
            dataOffset = BinaryPrimitives.ReadInt64BigEndian(head.AsSpan(32));
            metaStart = 48;
        }
        else
        {
            metadataSize = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(0));
            fileSize = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(4));
            dataOffset = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(12));
            bigEndian = head[16] != 0;
            metaStart = 20;
        }

        var meta = new byte[metadataSize];
        fs.Position = metaStart;
        fs.ReadExactly(meta);
        var r = new Reader(meta, bigEndian, metaStart);

        string unityVersion = r.CString();
        int platform = r.I32();
        bool typeTree = r.Bool();

        int typeCount = r.I32();
        var types = new SerializedType[typeCount];
        for (int i = 0; i < typeCount; i++) types[i] = ReadType(r, version, isRefType: false, typeTree);

        int objectCount = r.I32();
        var objects = new SerializedObject[objectCount];
        for (int i = 0; i < objectCount; i++)
        {
            r.Align4();
            long pathId = r.I64();
            long start = version >= 22 ? r.I64() : r.U32();
            uint size = r.U32();
            int typeIdx = r.I32();
            objects[i] = new SerializedObject(pathId, start, size, typeIdx);
        }

        int scriptCount = r.I32();
        for (int i = 0; i < scriptCount; i++)
        {
            r.I32();
            r.Align4();
            r.I64();
        }

        int externalCount = r.I32();
        var externals = new SerializedExternal[externalCount];
        for (int i = 0; i < externalCount; i++)
        {
            r.CString();
            var guid = new Guid(r.Bytes(16));
            int type = r.I32();
            externals[i] = new SerializedExternal(guid, type, r.CString());
        }

        return new SerializedFileInfo
        {
            Path = path, FormatVersion = version, UnityVersion = unityVersion, TargetPlatform = platform,
            EnableTypeTree = typeTree, BigEndian = bigEndian, DataOffset = dataOffset, FileSize = fileSize,
            Types = types, Objects = objects, Externals = externals,
        };
    }

    private static SerializedType ReadType(Reader r, uint version, bool isRefType, bool typeTree)
    {
        int classId = r.I32();
        bool stripped = version >= 16 && r.Bool();
        short scriptIdx = version >= 17 ? r.I16() : (short)-1;
        if ((isRefType && scriptIdx >= 0) || classId == 114) r.Bytes(16); // script ID hash
        r.Bytes(16); // old type hash
        if (typeTree)
        {
            // Type tree blob (format 12+): node table + string buffer, then (21+) dependencies.
            int nodeCount = r.I32();
            int stringBufferSize = r.I32();
            r.Bytes(nodeCount * (version >= 19 ? 32 : 24) + stringBufferSize);
            if (version >= 21)
            {
                if (isRefType) { r.CString(); r.CString(); r.CString(); }
                else { int deps = r.I32(); r.Bytes(deps * 4); }
            }
        }
        return new SerializedType(classId, stripped, scriptIdx);
    }

    private sealed class Reader(byte[] buf, bool bigEndian, long baseOffset)
    {
        private int _pos;

        public byte[] Bytes(int n) { var b = buf.AsSpan(_pos, n).ToArray(); _pos += n; return b; }
        public bool Bool() => buf[_pos++] != 0;
        public short I16() { var v = bigEndian ? BinaryPrimitives.ReadInt16BigEndian(buf.AsSpan(_pos)) : BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(_pos)); _pos += 2; return v; }
        public int I32() { var v = bigEndian ? BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(_pos)) : BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(_pos)); _pos += 4; return v; }
        public uint U32() => (uint)I32();
        public long I64() { var v = bigEndian ? BinaryPrimitives.ReadInt64BigEndian(buf.AsSpan(_pos)) : BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(_pos)); _pos += 8; return v; }

        /// <summary>Aligns relative to the start of the file (metadata begins at <c>baseOffset</c>).</summary>
        public void Align4()
        {
            long abs = baseOffset + _pos;
            _pos += (int)((4 - (abs & 3)) & 3);
        }

        public string CString()
        {
            int end = Array.IndexOf(buf, (byte)0, _pos);
            var s = Encoding.UTF8.GetString(buf, _pos, end - _pos);
            _pos = end + 1;
            return s;
        }
    }
}

/// <summary>Human-readable names for common Unity class IDs.</summary>
public static class UnityClassIds
{
    private static readonly Dictionary<int, string> Names = new()
    {
        [1] = "GameObject", [4] = "Transform", [8] = "Behaviour", [20] = "Camera", [21] = "Material",
        [23] = "MeshRenderer", [25] = "Renderer", [27] = "Texture", [28] = "Texture2D", [29] = "OcclusionCullingSettings",
        [30] = "GraphicsSettings", [33] = "MeshFilter", [41] = "OcclusionPortal", [43] = "Mesh", [47] = "QualitySettings",
        [48] = "Shader", [49] = "TextAsset", [50] = "Rigidbody2D", [54] = "Rigidbody", [55] = "PhysicsManager",
        [56] = "Collider", [64] = "MeshCollider", [65] = "BoxCollider", [72] = "ComputeShader", [74] = "AnimationClip",
        [78] = "TagManager", [81] = "AudioListener", [82] = "AudioSource", [83] = "AudioClip", [84] = "RenderTexture",
        [89] = "Cubemap", [90] = "Avatar", [91] = "AnimatorController", [93] = "RuntimeAnimatorController",
        [95] = "Animator", [102] = "TextMesh", [104] = "RenderSettings", [108] = "Light", [111] = "Animation",
        [114] = "MonoBehaviour", [115] = "MonoScript", [117] = "Texture3D", [119] = "Projector", [120] = "LineRenderer",
        [128] = "Font", [129] = "PlayerSettings", [134] = "PhysicMaterial", [135] = "SphereCollider",
        [136] = "CapsuleCollider", [137] = "SkinnedMeshRenderer", [141] = "BuildSettings", [142] = "AssetBundle",
        [146] = "WheelCollider", [147] = "ResourceManager", [150] = "PreloadData", [156] = "TerrainData",
        [157] = "LightmapSettings", [158] = "WebCamTexture", [180] = "Tree", [182] = "WindZone", [187] = "Texture2DArray",
        [188] = "CubemapArray", [192] = "OffMeshLink", [195] = "NavMeshAgent", [196] = "NavMeshSettings",
        [198] = "ParticleSystem", [199] = "ParticleSystemRenderer", [200] = "ShaderVariantCollection",
        [205] = "LODGroup", [207] = "Motion", [212] = "SpriteRenderer", [213] = "Sprite", [215] = "ReflectionProbe",
        [218] = "Terrain", [220] = "LightProbeGroup", [221] = "AnimatorOverrideController", [222] = "CanvasRenderer",
        [223] = "Canvas", [224] = "RectTransform", [225] = "CanvasGroup", [226] = "BillboardAsset",
        [228] = "SpringJoint2D", [238] = "NavMeshData", [258] = "LightProbes", [271] = "SampleClip",
        [290] = "AssetBundleManifest", [319] = "AvatarMask", [320] = "PlayableDirector", [328] = "VideoPlayer",
        [329] = "VideoClip", [331] = "SpriteMask", [363] = "OcclusionCullingData", [687078895] = "SpriteAtlas",
        [1953259897] = "TerrainLayer", [19719996] = "TilemapCollider2D", [483693784] = "TilemapRenderer",
        [1839735485] = "Tilemap", [156049354] = "Grid", [1742807556] = "GridLayout",
        [11] = "AudioManager", [12] = "ParticleAnimator", [13] = "InputManager", [5] = "TimeManager",
        [6] = "GlobalGameManager", [3] = "LevelGameManager", [19] = "Physics2DSettings", [94] = "ScriptMapper",
        [126] = "NavMeshProjectSettings", [130] = "CloudWebServicesManager", [159] = "EditorSettings",
        [240] = "AudioMixer", [241] = "AudioMixerController", [243] = "AudioMixerGroupController",
        [244] = "AudioMixerEffectController", [245] = "AudioMixerSnapshotController", [272] = "AudioMixerSnapshot",
        [273] = "AudioMixerGroup",
        [310] = "UnityConnectSettings", [1045] = "EditorBuildSettings",
        [850595691] = "LightingSettings", [1480428607] = "LowerResBlitTexture", [655991488] = "MultiplayerManager",
        [1386491679] = "PresetManager", [73398921] = "VFXRenderer", [2083052967] = "VisualEffect",
        [2058629511] = "VisualEffectAsset", [1210832254] = "LocalizationAsset", [612988286] = "SpriteShapeRenderer",
    };

    public static string Name(int classId) => Names.TryGetValue(classId, out var n) ? n : $"Class{classId}";
}
