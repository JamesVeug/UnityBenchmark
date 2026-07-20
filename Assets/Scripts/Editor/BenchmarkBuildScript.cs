using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

/// <summary>
/// Batchmode entry point for the Unity-version benchmark matrix.
///
/// Invoked once per (Unity version × platform × scripting backend) by
/// run_benchmark_matrix.ps1:
///
///   Unity.exe -batchmode -quit -projectPath "&lt;proj&gt;" -buildTarget Win64 \
///       -executeMethod BenchmarkBuildScript.Build \
///       -backend Mono -out "&lt;path&gt;\UnityBenchmark.exe" -logFile build.log
///
///   Unity.exe -batchmode -quit -projectPath "&lt;proj&gt;" -buildTarget Android \
///       -executeMethod BenchmarkBuildScript.Build \
///       -backend IL2CPP -development -out "&lt;path&gt;\UnityBenchmark.apk" -logFile build.log
///
/// Recognised custom args:
///   -backend Mono|IL2CPP|CoreCLR   scripting backend to build with (default: Mono)
///                                  (CoreCLR requires Unity 6000.6 or newer)
///   -buildTarget Win64|Android     platform to build (default: Win64). This is a
///                                  built-in Unity batchmode arg, reused here to
///                                  pick the target/group/named build target.
///   -development                   build a development player (BuildOptions.Development).
///                                  Used for Android so the package is debuggable and
///                                  the results CSV can be pulled via `adb run-as`.
///   -out &lt;path&gt;             full path to the player artefact to produce (required;
///                                  .exe for Win64, .apk for Android)
///
/// On a failed build the method calls EditorApplication.Exit(1) so the harness
/// can detect the failure via the process exit code; a clean build returns and
/// lets -batchmode -quit close the editor with code 0.
/// </summary>
public static class BenchmarkBuildScript
{
    public static void Build()
    {
        string backendArg     = GetArg("-backend") ?? "Mono";
        string buildTargetArg = GetArg("-buildTarget") ?? "Win64";
        string outPath        = GetArg("-out");
        bool   development    = HasFlag("-development");

        if (string.IsNullOrEmpty(outPath))
            Fail("Missing required -out <path> argument.");

        ScriptingImplementation backend;
        switch (backendArg.Trim().ToLowerInvariant())
        {
            case "mono":
            case "mono2x":
                backend = ScriptingImplementation.Mono2x;
                break;
            case "il2cpp":
                backend = ScriptingImplementation.IL2CPP;
                break;
#if UNITY_6000_7_OR_NEWER
            case "coreclr":
                backend = ScriptingImplementation.CoreCLR;
                break;
#endif
            default:
                Fail($"Unknown or unsupported -backend '{backendArg}'. " +
                     "Expected Mono, IL2CPP, or CoreCLR (CoreCLR requires Unity 6000.7.0a2+).");
                return; // unreachable; keeps the compiler happy
        }

        // Map -buildTarget to the concrete target/group/named target. The
        // Standalone branch is byte-for-byte the original behaviour; Android adds
        // its own. Other targets fall through to Fail so an unsupported value is a
        // detectable build failure rather than a silent wrong-platform build.
        BuildTarget      target;
        BuildTargetGroup targetGroup;
        NamedBuildTarget namedTarget;
        switch (buildTargetArg.Trim().ToLowerInvariant())
        {
            case "win64":
            case "win":
                target      = BuildTarget.StandaloneWindows64;
                targetGroup = BuildTargetGroup.Standalone;
                namedTarget = NamedBuildTarget.Standalone;
                break;
            case "android":
                target      = BuildTarget.Android;
                targetGroup = BuildTargetGroup.Android;
                namedTarget = NamedBuildTarget.Android;
                break;
            default:
                Fail($"Unknown or unsupported -buildTarget '{buildTargetArg}'. " +
                     "Expected Win64 or Android.");
                return; // unreachable; keeps the compiler happy
        }

        // Apply the backend to the target's own named build target (Standalone for
        // Windows, Android for Android), not always Standalone.
        PlayerSettings.SetScriptingBackend(namedTarget, backend);

        // Android-specific settings, applied only on the Android branch so the
        // Standalone build is unchanged. ARM64 is required for current devices and
        // Play; produce an installable .apk (not an .aab) so adb can deploy it.
        if (target == BuildTarget.Android)
        {
            PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
            EditorUserBuildSettings.buildAppBundle      = false;

            // Emit the application id Unity is actually building with so the harness
            // can read the authoritative package name from the build log rather than
            // guessing it (ProjectSettings may not carry an Android-specific id, and
            // the default is derived from company/product).
            Debug.Log($"[BenchmarkBuildScript] ApplicationIdentifier: " +
                      $"{PlayerSettings.GetApplicationIdentifier(namedTarget)}");
        }

        string[] scenes = EditorBuildSettings.scenes
            .Where(s => s.enabled)
            .Select(s => s.path)
            .ToArray();

        if (scenes.Length == 0)
            Fail("No enabled scenes in EditorBuildSettings — nothing to build.");

        // A development build makes the Android package debuggable, which is what
        // lets `adb run-as` read the results CSV back out under scoped storage.
        BuildOptions buildOptions = development ? BuildOptions.Development : BuildOptions.None;

        BuildPlayerOptions options = new BuildPlayerOptions
        {
            scenes           = scenes,
            locationPathName = outPath,
            target           = target,
            targetGroup      = targetGroup,
            options          = buildOptions,
        };

        Debug.Log($"[BenchmarkBuildScript] Building {backend} for {target}" +
                  $"{(development ? " (development)" : string.Empty)} → {outPath}\n" +
                  $"  Scenes: {string.Join(", ", scenes)}");

        // Stamp the backend BenchmarkCsvWriter.ScriptingBackend should report into a
        // Resources asset so it can read back the value the build was actually
        // configured with, instead of inferring it at runtime (see
        // WriteScriptingBackendResource). Removed again once the build finishes so
        // it never lingers in the checked-out Assets folder.
        BuildReport report;
        try
        {
            WriteScriptingBackendResource(backend);
            report = BuildPipeline.BuildPlayer(options);
        }
        finally
        {
            DeleteScriptingBackendResource();
        }

        BuildSummary summary = report.summary;

        if (summary.result != BuildResult.Succeeded)
            Fail($"Build {summary.result} — {summary.totalErrors} error(s).");

        Debug.Log($"[BenchmarkBuildScript] Build succeeded: " +
                  $"{summary.totalSize} bytes in {summary.totalTime}.");
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    // Base name (no extension) of the Resources text asset that carries the
    // resolved scripting backend into the built player. Must match the name
    // BenchmarkCsvWriter.cs passes to Resources.Load.
    private const string k_backendResourceBaseName = "BenchmarkScriptingBackend";

    // Writes Assets/Resources/<k_backendResourceBaseName>.txt containing the
    // resolved backend's label ("Mono" / "IL2CPP" / "CoreCLR") and refreshes the
    // asset database so BuildPipeline.BuildPlayer picks it up. This exists because
    // the backend cannot be told apart reliably at runtime by scripting define or
    // type probing alone — in particular the CoreCLR backend still defines
    // ENABLE_MONO at compile time, and Unity 6000.7.0a2's CoreCLR player was
    // observed self-identifying as "Mono" via the old Mono.Runtime-type-presence
    // heuristic in BenchmarkCsvWriter.ScriptingBackend, silently merging its
    // results into the Mono CSV instead of writing its own. Stamping the value the
    // build script itself resolved sidesteps runtime guessing entirely.
    private static void WriteScriptingBackendResource(ScriptingImplementation backend)
    {
        string dir = Path.Combine(Application.dataPath, "Resources");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, $"{k_backendResourceBaseName}.txt"), BackendLabel(backend));
        AssetDatabase.Refresh();
    }

    // Removes the resource written by WriteScriptingBackendResource (and the
    // Resources folder itself if that left it empty), so a stale stamp from a
    // previous build can never be read by a later Editor Play Mode run and the
    // checked-out project is left exactly as it was found.
    private static void DeleteScriptingBackendResource()
    {
        string dir  = Path.Combine(Application.dataPath, "Resources");
        string path = Path.Combine(dir, $"{k_backendResourceBaseName}.txt");

        if (File.Exists(path)) File.Delete(path);
        if (File.Exists(path + ".meta")) File.Delete(path + ".meta");

        if (Directory.Exists(dir) && Directory.GetFileSystemEntries(dir).Length == 0)
        {
            Directory.Delete(dir);
            string dirMeta = dir + ".meta";
            if (File.Exists(dirMeta)) File.Delete(dirMeta);
        }

        AssetDatabase.Refresh();
    }

    private static string BackendLabel(ScriptingImplementation backend)
    {
        switch (backend)
        {
            case ScriptingImplementation.Mono2x: return "Mono";
            case ScriptingImplementation.IL2CPP: return "IL2CPP";
#if UNITY_6000_7_OR_NEWER
            case ScriptingImplementation.CoreCLR: return "CoreCLR";
#endif
            default: return backend.ToString();
        }
    }

    private static string GetArg(string name)
    {
        string[] args = Environment.GetCommandLineArgs();
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    private static bool HasFlag(string name)
    {
        string[] args = Environment.GetCommandLineArgs();
        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void Fail(string message)
    {
        Debug.LogError($"[BenchmarkBuildScript] {message}");
        EditorApplication.Exit(1);
    }
}
