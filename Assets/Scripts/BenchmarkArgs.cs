using System;
using UnityEngine;

/// <summary>
/// Single source of truth for the benchmark run flags
/// (<c>-benchmarkQuit</c> / <c>-benchmarkAppend</c>).
///
/// On desktop the flags come from the process command line exactly as before
/// (<see cref="Environment.GetCommandLineArgs"/>). On Android the player is
/// launched by <c>adb am start</c>, which provides no command line, so the same
/// flags are passed as boolean intent extras (e.g. <c>--ez benchmarkQuit true</c>)
/// and read back here via the launching Activity's intent. The dash-prefixed flag
/// name maps to the un-prefixed extra key (<c>-benchmarkQuit</c> →
/// <c>benchmarkQuit</c>).
///
/// This keeps the desktop code path byte-for-byte unchanged (command-line lookup
/// only) while letting the mobile run drive the *same* code paths the flags drive
/// today. <see cref="AndroidJavaObject"/> is Unity-supported and IL2CPP/AOT-safe,
/// so no NuGet or runtime-codegen dependency is introduced.
/// </summary>
public static class BenchmarkArgs
{
    /// <summary>
    /// True when <paramref name="flag"/> (dash-prefixed, e.g. <c>-benchmarkQuit</c>)
    /// is set, either on the command line or — on an Android player — as a boolean
    /// intent extra.
    /// </summary>
    public static bool HasFlag(string flag)
    {
        if (Array.IndexOf(Environment.GetCommandLineArgs(), flag) >= 0)
            return true;

#if UNITY_ANDROID && !UNITY_EDITOR
        return AndroidIntentBool(flag.TrimStart('-'));
#else
        return false;
#endif
    }

#if UNITY_ANDROID && !UNITY_EDITOR
    // Reads a boolean extra off the intent that started the current Activity.
    // Any failure (no activity, no intent, missing extra) is treated as "flag not
    // set" so a malformed launch degrades to default behaviour rather than throwing.
    private static bool AndroidIntentBool(string key)
    {
        try
        {
            using (var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
            using (var activity = player.GetStatic<AndroidJavaObject>("currentActivity"))
            {
                if (activity == null)
                    return false;

                using (var intent = activity.Call<AndroidJavaObject>("getIntent"))
                {
                    if (intent == null)
                        return false;

                    return intent.Call<bool>("getBooleanExtra", key, false);
                }
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[BenchmarkArgs] Could not read intent extra '{key}': {ex.Message}");
            return false;
        }
    }
#endif
}
