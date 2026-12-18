// Batch-mode build entry points for bonkport's own test project (no game content).
//
//   Unity -batchmode -quit -projectPath testproj -executeMethod BonkBuild.LinuxIl2Cpp \
//         -bonkOut <dir> [-bonkConfig Release|Master|Debug] -logFile <file>
//   Unity -batchmode -quit -projectPath testproj -executeMethod BonkBuild.IosXcode -bonkOut <dir>
//   Unity -batchmode -quit -projectPath testproj -executeMethod BonkBuild.ReferenceBundles -bonkOut <dir>
using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

public static class BonkBuild
{
    private const string GeneratedDir = "Assets/Generated";
    private const string ScenePath = GeneratedDir + "/Main.unity";

    public static void LinuxIl2Cpp()
    {
        var target = NamedBuildTarget.Standalone;
        var config = ParseConfig(Arg("-bonkConfig") ?? "Release");
        ConfigureCommon(target, config);
        Build(BuildTarget.StandaloneLinux64, Path.Combine(RequireArg("-bonkOut"), "BonkTest.x86_64"));
    }

    public static void IosXcode()
    {
        var target = NamedBuildTarget.iOS;
        ConfigureCommon(target, ParseConfig(Arg("-bonkConfig") ?? "Release"));
        // Built-in shaders a game references from unity_builtin_extra (-bonkAlwaysInclude "Name|Name|..."), so this
        // build's unity_builtin_extra contains their iOS versions under the same object IDs.
        if (Arg("-bonkAlwaysInclude") is { } include) AddAlwaysIncludedShaders(include.Split('|', StringSplitOptions.RemoveEmptyEntries));
        PlayerSettings.SetApplicationIdentifier(target, "dev.bonkport.testproj");
        PlayerSettings.iOS.sdkVersion = iOSSdkVersion.DeviceSDK;
        PlayerSettings.iOS.targetOSVersionString = "15.0";
        PlayerSettings.SetArchitecture(target, 1); // arm64
        Build(BuildTarget.iOS, RequireArg("-bonkOut"));
    }

    // ---------------------------------------------------------------------------------------------------------
    // Reference bundles: the same assets of our own built for the desktop (Linux, OpenGL Core) and iOS (Metal)
    // players, uncompressed and with type trees, so bonkport can learn the serialized layouts of this Unity version
    // and how each platform encodes shaders, textures and audio.
    // ---------------------------------------------------------------------------------------------------------
    private const string ReferenceDir = GeneratedDir + "/Reference";

    public static void ReferenceBundles()
    {
        var outDir = RequireArg("-bonkOut");
        var assets = EnsureReferenceAssets();
        PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneLinux64, false);
        PlayerSettings.SetGraphicsAPIs(BuildTarget.StandaloneLinux64, new[] { UnityEngine.Rendering.GraphicsDeviceType.Vulkan, UnityEngine.Rendering.GraphicsDeviceType.OpenGLCore });
        var build = new[] { new AssetBundleBuild { assetBundleName = "reference", assetNames = assets.ToArray() } };
        foreach (var (target, folder) in new[] { (BuildTarget.StandaloneLinux64, "linux"), (BuildTarget.iOS, "ios") })
        {
            var dir = Path.Combine(outDir, folder);
            Directory.CreateDirectory(dir);
            var manifest = BuildPipeline.BuildAssetBundles(dir, build,
                BuildAssetBundleOptions.UncompressedAssetBundle | BuildAssetBundleOptions.ForceRebuildAssetBundle, target);
            Debug.Log($"[bonkport] reference bundle {target} -> {dir}: {(manifest != null ? "ok" : "FAILED")}");
            if (manifest == null) EditorApplication.Exit(1);
        }
    }

    private static List<string> EnsureReferenceAssets()
    {
        Directory.CreateDirectory(ReferenceDir);
        var assets = new List<string>();

        // Textures: (name, width, height, alpha, desktop format, iOS format, extra importer settings)
        var textures = new (string Name, int W, int H, bool Alpha, TextureImporterFormat Desktop, TextureImporterFormat Ios, Action<TextureImporter> Setup)[]
        {
            ("tex_dxt1", 256, 256, false, TextureImporterFormat.DXT1, TextureImporterFormat.ASTC_6x6, null),
            ("tex_dxt5", 256, 256, true, TextureImporterFormat.DXT5, TextureImporterFormat.ASTC_4x4, null),
            ("tex_bc7", 256, 256, true, TextureImporterFormat.BC7, TextureImporterFormat.ASTC_4x4, null),
            ("tex_bc4", 256, 256, false, TextureImporterFormat.BC4, TextureImporterFormat.ASTC_4x4, i => i.textureType = TextureImporterType.SingleChannel),
            ("tex_bc5", 256, 256, false, TextureImporterFormat.BC5, TextureImporterFormat.ASTC_4x4, i => i.textureType = TextureImporterType.NormalMap),
            ("tex_rgba32", 64, 64, true, TextureImporterFormat.RGBA32, TextureImporterFormat.RGBA32, null),
            ("tex_rgb24", 64, 64, false, TextureImporterFormat.RGB24, TextureImporterFormat.RGB24, null),
            ("tex_alpha8", 64, 64, true, TextureImporterFormat.Alpha8, TextureImporterFormat.Alpha8, null),
            ("tex_nomip", 128, 128, true, TextureImporterFormat.DXT5, TextureImporterFormat.ASTC_4x4, i => i.mipmapEnabled = false),
            ("tex_linear", 128, 128, true, TextureImporterFormat.DXT5, TextureImporterFormat.ASTC_4x4, i => i.sRGBTexture = false),
            ("tex_npot", 100, 60, true, TextureImporterFormat.DXT5, TextureImporterFormat.ASTC_4x4, i => i.npotScale = TextureImporterNPOTScale.None),
            ("tex_readable", 64, 64, true, TextureImporterFormat.DXT5, TextureImporterFormat.ASTC_4x4, i => i.isReadable = true),
            ("tex_sprite", 128, 128, true, TextureImporterFormat.DXT5, TextureImporterFormat.ASTC_4x4, i => { i.textureType = TextureImporterType.Sprite; i.mipmapEnabled = false; }),
        };
        foreach (var t in textures)
        {
            var path = $"{ReferenceDir}/{t.Name}.png";
            if (!File.Exists(path)) File.WriteAllBytes(path, Pattern(t.W, t.H, t.Alpha).EncodeToPNG());
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            t.Setup?.Invoke(importer);
            importer.alphaSource = t.Alpha ? TextureImporterAlphaSource.FromInput : TextureImporterAlphaSource.None;
            importer.SetPlatformTextureSettings(new TextureImporterPlatformSettings { name = "Standalone", overridden = true, format = t.Desktop, maxTextureSize = 2048 });
            importer.SetPlatformTextureSettings(new TextureImporterPlatformSettings { name = "iPhone", overridden = true, format = t.Ios, maxTextureSize = 2048 });
            importer.SaveAndReimport();
            assets.Add(path);
        }

        // HDR texture (BC6H on desktop).
        var exr = $"{ReferenceDir}/tex_bc6h.exr";
        if (!File.Exists(exr))
        {
            var hdr = new Texture2D(64, 64, TextureFormat.RGBAFloat, false);
            hdr.SetPixels(Pattern(64, 64, false).GetPixels().Select(c => c * 4f).ToArray());
            File.WriteAllBytes(exr, hdr.EncodeToEXR(Texture2D.EXRFlags.None));
        }
        AssetDatabase.ImportAsset(exr, ImportAssetOptions.ForceSynchronousImport);
        var exrImporter = (TextureImporter)AssetImporter.GetAtPath(exr);
        exrImporter.SetPlatformTextureSettings(new TextureImporterPlatformSettings { name = "Standalone", overridden = true, format = TextureImporterFormat.BC6H });
        exrImporter.SetPlatformTextureSettings(new TextureImporterPlatformSettings { name = "iPhone", overridden = true, format = TextureImporterFormat.ASTC_HDR_4x4 });
        exrImporter.SaveAndReimport();
        assets.Add(exr);

        // Audio: one second of a sine sweep, Vorbis-compressed everywhere.
        var wav = $"{ReferenceDir}/audio_sweep.wav";
        if (!File.Exists(wav)) File.WriteAllBytes(wav, SineWav(44100, 1f));
        AssetDatabase.ImportAsset(wav, ImportAssetOptions.ForceSynchronousImport);
        var audioImporter = (AudioImporter)AssetImporter.GetAtPath(wav);
        audioImporter.defaultSampleSettings = new AudioImporterSampleSettings
            { compressionFormat = AudioCompressionFormat.Vorbis, quality = 0.7f, loadType = AudioClipLoadType.DecompressOnLoad, sampleRateSetting = AudioSampleRateSetting.PreserveSampleRate };
        audioImporter.SaveAndReimport();
        assets.Add(wav);

        // Mesh, cubemap, texture array, materials for every reference shader.
        var mesh = $"{ReferenceDir}/mesh.asset";
        if (!File.Exists(mesh))
        {
            var src = Resources.GetBuiltinResource<Mesh>("Sphere.fbx");
            var copy = UnityEngine.Object.Instantiate(src);
            AssetDatabase.CreateAsset(copy, mesh);
        }
        assets.Add(mesh);
        var cube = $"{ReferenceDir}/cubemap.cubemap";
        if (!File.Exists(cube))
        {
            var c = new Cubemap(32, TextureFormat.RGBA32, true);
            foreach (CubemapFace f in Enum.GetValues(typeof(CubemapFace)))
                if (f != CubemapFace.Unknown) c.SetPixels(Pattern(32, 32, false).GetPixels(), f);
            c.Apply();
            AssetDatabase.CreateAsset(c, cube);
        }
        assets.Add(cube);
        var array = $"{ReferenceDir}/array.asset";
        if (!File.Exists(array))
        {
            var a = new Texture2DArray(32, 32, 4, TextureFormat.RGBA32, true);
            for (int i = 0; i < 4; i++) a.SetPixels(Pattern(32, 32, true).GetPixels(), i);
            a.Apply();
            AssetDatabase.CreateAsset(a, array);
        }
        assets.Add(array);
        foreach (var shaderPath in Directory.GetFiles("Assets/Reference", "*.shader"))
        {
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(shaderPath);
            var matPath = $"{ReferenceDir}/{Path.GetFileNameWithoutExtension(shaderPath)}.mat";
            if (!File.Exists(matPath)) AssetDatabase.CreateAsset(new Material(shader), matPath);
            assets.Add(matPath);
            assets.Add(shaderPath);
        }
        assets.AddRange(Directory.GetFiles("Assets/Reference", "*.compute"));
        AssetDatabase.SaveAssets();
        return assets.Select(p => p.Replace('\\', '/')).ToList();
    }

    private static Texture2D Pattern(int w, int h, bool alpha)
    {
        var t = new Texture2D(w, h, TextureFormat.RGBA32, false);
        var px = new Color32[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                px[y * w + x] = new Color32((byte)(x * 255 / w), (byte)(y * 255 / h), (byte)((x ^ y) * 4), alpha ? (byte)((x + y) * 255 / (w + h)) : (byte)255);
        t.SetPixels32(px);
        t.Apply();
        return t;
    }

    private static byte[] SineWav(int rate, float seconds)
    {
        int n = (int)(rate * seconds);
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(System.Text.Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + n * 2); w.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
        w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write(System.Text.Encoding.ASCII.GetBytes("data")); w.Write(n * 2);
        for (int i = 0; i < n; i++) w.Write((short)(Mathf.Sin(2 * Mathf.PI * (220 + 440 * i / (float)n) * i / rate) * 12000));
        return ms.ToArray();
    }

    private static void AddAlwaysIncludedShaders(IEnumerable<string> names)
    {
        var settings = new SerializedObject(AssetDatabase.LoadAssetAtPath<UnityEngine.Object>("ProjectSettings/GraphicsSettings.asset"));
        var list = settings.FindProperty("m_AlwaysIncludedShaders");
        var present = new HashSet<Shader>();
        for (int i = 0; i < list.arraySize; i++) present.Add(list.GetArrayElementAtIndex(i).objectReferenceValue as Shader);
        foreach (var name in names)
        {
            var shader = Shader.Find(name);
            if (shader == null) { Debug.LogWarning($"[bonkport] built-in shader not found: {name}"); continue; }
            if (!present.Add(shader)) continue;
            list.InsertArrayElementAtIndex(list.arraySize);
            list.GetArrayElementAtIndex(list.arraySize - 1).objectReferenceValue = shader;
        }
        settings.ApplyModifiedPropertiesWithoutUndo();
        AssetDatabase.SaveAssets();
    }

    private const string NativePlugin = "Assets/Plugins/bonk_native.c";

    private static void ConfigureCommon(NamedBuildTarget target, Il2CppCompilerConfiguration config)
    {
        EnsureScene();
        EnableNativeSourcePlugin();
        PlayerSettings.companyName = "bonkport";
        PlayerSettings.productName = "BonkTest";
        PlayerSettings.SetScriptingBackend(target, ScriptingImplementation.IL2CPP);
        PlayerSettings.SetIl2CppCompilerConfiguration(target, config);
        PlayerSettings.SetIl2CppCodeGeneration(target, Il2CppCodeGeneration.OptimizeSpeed);
        PlayerSettings.SetManagedStrippingLevel(target, ManagedStrippingLevel.Minimal);
        PlayerSettings.stripEngineCode = false;
        PlayerSettings.SetStackTraceLogType(LogType.Log, StackTraceLogType.None);
        AssetDatabase.SaveAssets();
    }

    private static void Build(BuildTarget target, string location)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(location)) ?? ".");
        var options = new BuildPlayerOptions
        {
            scenes = new[] { ScenePath },
            locationPathName = location,
            target = target,
            options = BuildOptions.None,
        };
        var report = BuildPipeline.BuildPlayer(options);
        var s = report.summary;
        Debug.Log($"[bonkport] build {target} -> {location}: {s.result}, {s.totalErrors} errors, {s.totalSize} bytes, {s.totalTime}");
        if (s.result != BuildResult.Succeeded)
            EditorApplication.Exit(1);
    }

    /// <summary>Makes IL2CPP compile our C source plugin into every player build.</summary>
    private static void EnableNativeSourcePlugin()
    {
        AssetDatabase.ImportAsset(NativePlugin, ImportAssetOptions.ForceSynchronousImport);
        if (AssetImporter.GetAtPath(NativePlugin) is PluginImporter importer && !importer.GetCompatibleWithAnyPlatform())
        {
            importer.SetCompatibleWithAnyPlatform(true);
            importer.SetCompatibleWithEditor(false);
            importer.SaveAndReimport();
        }
    }

    /// <summary>Creates the test scene from code so the repository holds no binary/serialized assets.</summary>
    private static void EnsureScene()
    {
        Directory.CreateDirectory(GeneratedDir);
        AssetDatabase.Refresh();

        var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
        var cam = Camera.main;
        if (cam != null)
        {
            cam.transform.position = new Vector3(0, 1.5f, -5);
            cam.transform.LookAt(Vector3.zero);
            cam.backgroundColor = new Color(0.15f, 0.18f, 0.25f);
            cam.clearFlags = CameraClearFlags.SolidColor;
        }

        var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
        cube.name = "SpinningCube";
        cube.AddComponent<Spinner>();

        var floor = GameObject.CreatePrimitive(PrimitiveType.Plane);
        floor.name = "Floor";
        floor.transform.position = new Vector3(0, -1, 0);

        var exercise = new GameObject("FeatureExercise");
        exercise.AddComponent<FeatureExercise>();

        EditorSceneManager.SaveScene(scene, ScenePath);
        EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };
        SceneManager.SetActiveScene(scene);
    }

    private static Il2CppCompilerConfiguration ParseConfig(string s) =>
        (Il2CppCompilerConfiguration)Enum.Parse(typeof(Il2CppCompilerConfiguration), s, ignoreCase: true);

    private static string Arg(string name)
    {
        var args = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static string RequireArg(string name) =>
        Arg(name) ?? throw new ArgumentException($"missing {name} <value>");
}
