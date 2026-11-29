#if UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

public static class HokmnamehAndroidQaBuild
{
    [MenuItem("Hokmnameh/Build Android QA APK")]
    public static void Build()
    {
        if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.Android)
            throw new InvalidOperationException("Select Android in Build Profiles, or launch the Editor with -buildTarget Android.");

        if (!EditorBuildSettings.scenes.Any(scene => scene.enabled && File.Exists(scene.path)))
            HokmnamehSetup.Generate();

        var scenes = EditorBuildSettings.scenes
            .Where(scene => scene.enabled && File.Exists(scene.path))
            .Select(scene => scene.path).ToArray();
        if (scenes.Length == 0) throw new InvalidOperationException("No enabled build scene exists.");

        const string output = "Builds/Android/hokmnameh-qa.apk";
        Directory.CreateDirectory("Builds/Android");
        var previousBundle = EditorUserBuildSettings.buildAppBundle;
        var previousArchitecture = PlayerSettings.Android.targetArchitectures;
        var previousInternetPermission = PlayerSettings.Android.forceInternetPermission;
        var previousBackend = PlayerSettings.GetScriptingBackend(NamedBuildTarget.Android);
        var previousOrientation = PlayerSettings.defaultInterfaceOrientation;
        var previousPortrait = PlayerSettings.allowedAutorotateToPortrait;
        var previousLandscape = PlayerSettings.allowedAutorotateToLandscapeLeft;
        try
        {
            EditorUserBuildSettings.buildAppBundle = false;
            PlayerSettings.SetScriptingBackend(NamedBuildTarget.Android, ScriptingImplementation.IL2CPP);
            PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
            PlayerSettings.Android.forceInternetPermission = true;
            PlayerSettings.defaultInterfaceOrientation = UIOrientation.AutoRotation;
            PlayerSettings.allowedAutorotateToPortrait = true;
            PlayerSettings.allowedAutorotateToLandscapeLeft = true;
            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = scenes,
                locationPathName = output,
                target = BuildTarget.Android,
                options = BuildOptions.Development | BuildOptions.AllowDebugging
            });
            if (report.summary.result != BuildResult.Succeeded || !File.Exists(output))
                throw new InvalidOperationException("Android QA build failed: " + report.summary.result);
            Debug.Log("Android QA APK ready: " + output + " (" + report.summary.totalSize + " bytes)");
        }
        finally
        {
            EditorUserBuildSettings.buildAppBundle = previousBundle;
            PlayerSettings.SetScriptingBackend(NamedBuildTarget.Android, previousBackend);
            PlayerSettings.Android.targetArchitectures = previousArchitecture;
            PlayerSettings.Android.forceInternetPermission = previousInternetPermission;
            PlayerSettings.defaultInterfaceOrientation = previousOrientation;
            PlayerSettings.allowedAutorotateToPortrait = previousPortrait;
            PlayerSettings.allowedAutorotateToLandscapeLeft = previousLandscape;
        }
    }
}
#endif
