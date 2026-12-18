#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using Hokmnameh.Unity;
using UnityEngine;

public static class HokmnamehAndroidCandidatePreflight
{
    private const string Prefix = "HOKM_ANDROID_";
    internal const string BindingAsset = "Assets/Hokmnameh/Resources/Hokmnameh/AndroidCandidateBinding.json";

    [MenuItem("Hokmnameh/Release/Check Android Candidate Inputs")]
    public static void CheckInputs()
    {
        IReadOnlyList<string> blockers = InspectInputs();
        if (blockers.Count == 0)
        {
            Debug.Log("Hokmnameh candidate input preflight passed. No build or release authorization was issued.");
            return;
        }

        // Report identifiers only. Paths, endpoint values, signing credentials,
        // receipt values and filesystem exception text stay out of Editor logs.
        Debug.LogWarning("Hokmnameh candidate input preflight blocked: " + string.Join(", ", blockers));
    }

    internal static IReadOnlyList<string> InspectInputs()
    {
        var blockers = new List<string>();
        if (!TryBinding(out _)) blockers.Add("candidate-url-or-commit-not-bound-to-channel");

        if (!IsReadableOutsideGit(Read("KEYSTORE_PATH"))) blockers.Add("keystore-not-secure-local-input");
        if (string.IsNullOrWhiteSpace(Read("KEYSTORE_PASSWORD")) ||
            string.IsNullOrWhiteSpace(Read("KEY_ALIAS")) ||
            string.IsNullOrWhiteSpace(Read("KEY_PASSWORD")))
            blockers.Add("signing-environment-incomplete");
        if (!IsSha256Reference(Read("SIGNING_BACKUP_RECEIPT_SHA256"))) blockers.Add("signing-backup-reference-missing");

        if (Read("CONSENT_MODE") != "explicit-opt-in-v1" ||
            !IsRevision(Read("PRIVACY_POLICY_REVISION")) ||
            !IsSha256Reference(Read("PRIVACY_REVIEW_RECEIPT_SHA256")))
            blockers.Add("privacy-review-inputs-incomplete");
        return blockers.AsReadOnly();
    }

    private static string Read(string name) => Environment.GetEnvironmentVariable(Prefix + name) ?? "";

    // Check the configured signing settings in memory at build time, not
    // only the environment preflight. Never log values or write settings.
    internal static IReadOnlyList<string> InspectBuildProfile(BuildReport report, AndroidCandidateBinding expected)
    {
        bool matchingKeystore=false;
        try
        {
            string configured=PlayerSettings.Android.keystoreName ?? "";
            string required=Read("KEYSTORE_PATH");
            var comparison=Path.DirectorySeparatorChar=='\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            matchingKeystore=IsReadableOutsideGit(configured)&&IsReadableOutsideGit(required)&&
                string.Equals(Path.GetFullPath(configured),Path.GetFullPath(required),comparison);
        }
        catch(Exception error) when(error is IOException||error is ArgumentException||
            error is UnauthorizedAccessException||error is NotSupportedException||error is SecurityException) { }
        bool aliasMatches=!string.IsNullOrWhiteSpace(Read("KEY_ALIAS"))&&
            string.Equals(PlayerSettings.Android.keyaliasName,Read("KEY_ALIAS"),StringComparison.Ordinal);
        bool signingInputsMatch=!string.IsNullOrWhiteSpace(Read("KEYSTORE_PASSWORD"))&&
            !string.IsNullOrWhiteSpace(Read("KEY_PASSWORD"))&&
            string.Equals(PlayerSettings.Android.keystorePass,Read("KEYSTORE_PASSWORD"),StringComparison.Ordinal)&&
            string.Equals(PlayerSettings.Android.keyaliasPass,Read("KEY_PASSWORD"),StringComparison.Ordinal);
        var diagnostic=(report.summary.options&(BuildOptions.Development|BuildOptions.AllowDebugging|
            BuildOptions.ConnectWithProfiler|BuildOptions.EnableDeepProfilingSupport|BuildOptions.ConnectToHost|BuildOptions.EnableCodeCoverage))!=0;
        return AndroidCandidateBuildPolicy.Blockers(expected?.channel,EditorUserBuildSettings.buildAppBundle,
            Path.GetExtension(report.summary.outputPath ?? ""),diagnostic,PlayerSettings.Android.useCustomKeystore,
            matchingKeystore,aliasMatches,signingInputsMatch);
    }

    internal static bool TryBinding(out AndroidCandidateBinding binding) =>
        AndroidCandidateBinding.TryCreate(Read("CHANNEL"),Read("STAGING_API"),Read("PRODUCTION_API"),
            Read("CANDIDATE_API"),Read("CANDIDATE_COMMIT"),out binding);

    [MenuItem("Hokmnameh/Release/Prepare Local Android Endpoint Binding")]
    public static void PrepareLocalBinding()
    {
        if(!TryBinding(out var binding)){Debug.LogWarning("Hokmnameh candidate binding blocked: channel, URL or commit.");return;}
        // Only public channel, one URL and candidate SHA; never copy signing
        // inputs or policy references into Resources or project settings.
        try
        {
            string file=Path.GetFullPath(Path.Combine(Application.dataPath,"Hokmnameh/Resources/Hokmnameh/AndroidCandidateBinding.json"));
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllText(file,JsonUtility.ToJson(binding,true));
            AssetDatabase.Refresh();
            Debug.Log("Hokmnameh local Android endpoint binding prepared; no build or signing performed.");
        }
        catch(Exception error) when(error is IOException||error is UnauthorizedAccessException||error is ArgumentException||error is SecurityException)
        {Debug.LogWarning("Hokmnameh candidate binding blocked: local asset write.");}
    }

    private static bool IsReadableOutsideGit(string value)
    {
        try
        {
            if (value.Length == 0 || !Path.IsPathRooted(value) ||
                value.StartsWith("\\\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal))
                return false;
            string fullPath = Path.GetFullPath(value);
            // Path.IsPathRooted alone also accepts Windows drive-relative paths.
            if (!string.Equals(Path.GetPathRoot(value), Path.GetPathRoot(fullPath), StringComparison.OrdinalIgnoreCase))
                return false;

            var assets = new DirectoryInfo(Path.GetFullPath(Application.dataPath));
            // Allow clone and worktree markers. Refuse unverifiable source roots,
            // and refuse relative, repository-local or linked signing paths.
            if (!InspectDirectoryChain(assets, out bool projectInGit) || !projectInGit) return false;
            var file = new FileInfo(fullPath);
            if (!file.Exists || file.Length == 0 || (file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                !InspectDirectoryChain(file.Directory, out bool signerInGit) || signerInGit)
                return false;

            using (var stream = file.OpenRead())
                return stream.Length > 0;
        }
        catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                                      error is ArgumentException || error is NotSupportedException || error is SecurityException)
        {
            return false;
        }
    }

    private static bool InspectDirectoryChain(DirectoryInfo directory, out bool inGit)
    {
        inGit = false;
        if (directory == null) return false;
        for (DirectoryInfo current = directory; current != null; current = current.Parent)
        {
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            string marker = Path.Combine(current.FullName, ".git");
            if (Directory.Exists(marker) || File.Exists(marker)) inGit = true;
        }
        return true;
    }

    private static bool IsRevision(string value)
    {
        if (value.Length == 0 || value.Length > 64) return false;
        foreach (char ch in value)
            if (!(ch >= 'a' && ch <= 'z') && !(ch >= 'A' && ch <= 'Z') &&
                !(ch >= '0' && ch <= '9') && ch != '-' && ch != '_' && ch != '.')
                return false;
        return true;
    }

    private static bool IsSha256Reference(string value)
    {
        if (value.Length != 64) return false;
        bool nonzero = false;
        foreach (char ch in value)
        {
            if (!(ch >= '0' && ch <= '9') && !(ch >= 'a' && ch <= 'f')) return false;
            if (ch != '0') nonzero = true;
        }
        return nonzero;
    }
}

// Build-time guard: no Editor-generated local binding is checked into Git.
// This processor does not sign, build, deploy or alter signing settings.
public sealed class HokmnamehAndroidBindingBuildGuard : IPreprocessBuildWithReport
{
    public int callbackOrder => -100;
    public void OnPreprocessBuild(BuildReport report)
    {
        if(report.summary.platform!=BuildTarget.Android)return;
        var blockers=new List<string>(HokmnamehAndroidCandidatePreflight.InspectInputs());
        var expected=HokmnamehAndroidCandidatePreflight.TryBinding(out var candidate)?candidate:null;
        var guids=AssetDatabase.FindAssets("AndroidCandidateBinding t:TextAsset");
        if(guids.Length!=1||AssetDatabase.GUIDToAssetPath(guids[0])!=HokmnamehAndroidCandidatePreflight.BindingAsset)
            blockers.Add("candidate-binding-asset-missing-or-ambiguous");
        var asset=AssetDatabase.LoadAssetAtPath<TextAsset>(HokmnamehAndroidCandidatePreflight.BindingAsset);
        bool exact=false;
        if(asset!=null&&asset.text.Length<=2048)
        {
            try{var actual=JsonUtility.FromJson<AndroidCandidateBinding>(asset.text);exact=actual!=null&&actual.SameAs(expected)&&asset.text==JsonUtility.ToJson(expected,true);}
            catch(ArgumentException){}
        }
        if(!exact)blockers.Add("candidate-binding-mismatch");
        blockers.AddRange(HokmnamehAndroidCandidatePreflight.InspectBuildProfile(report,expected));
        if(blockers.Count>0)throw new BuildFailedException("Hokmnameh Android candidate blocked: "+string.Join(", ",blockers));
    }
}
#endif
