// Batch-mode build entry points for bonkport's own test project (no game content).
//
//   Unity -batchmode -quit -projectPath testproj -executeMethod BonkBuild.LinuxIl2Cpp \
//         -bonkOut <dir> [-bonkConfig Release|Master|Debug] -logFile <file>
//   Unity -batchmode -quit -projectPath testproj -executeMethod BonkBuild.IosXcode -bonkOut <dir>
using System;
using System.IO;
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
        PlayerSettings.SetApplicationIdentifier(target, "dev.bonkport.testproj");
        PlayerSettings.iOS.sdkVersion = iOSSdkVersion.DeviceSDK;
        PlayerSettings.iOS.targetOSVersionString = "15.0";
        PlayerSettings.SetArchitecture(target, 1); // arm64
        Build(BuildTarget.iOS, RequireArg("-bonkOut"));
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
