#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using System.Diagnostics;
using System.Threading.Tasks;
using UnityDebug = UnityEngine.Debug;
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
            UnityDebug.Log("Hokmnameh candidate input preflight passed. No build or release authorization was issued.");
            return;
        }

        // Report identifiers only. Paths, endpoint values, signing credentials,
        // receipt values and filesystem exception text stay out of Editor logs.
        UnityDebug.LogWarning("Hokmnameh candidate input preflight blocked: " + string.Join(", ", blockers));
    }

    internal static IReadOnlyList<string> InspectInputs()
    {
        var blockers = new List<string>();
        if (!TryBinding(out var binding)) blockers.Add("candidate-url-or-commit-not-bound-to-channel");
        else if(!InspectSourceCheckout(binding.candidateCommit)) blockers.Add("candidate-source-checkout-mismatch");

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
        if(!TryBinding(out var binding)){UnityDebug.LogWarning("Hokmnameh candidate binding blocked: channel, URL or commit.");return;}
        // Only public channel, one URL and candidate SHA; never copy signing
        // inputs or policy references into Resources or project settings.
        try
        {
            string file=Path.GetFullPath(Path.Combine(Application.dataPath,"Hokmnameh/Resources/Hokmnameh/AndroidCandidateBinding.json"));
            // Fixed generated resource must never follow a linked file or directory.
            var parent=new DirectoryInfo(Path.GetDirectoryName(file));
            if(!parent.Exists||!InspectDirectoryChain(parent,out bool inGit)||!inGit||
                (File.Exists(file)&&(File.GetAttributes(file)&FileAttributes.ReparsePoint)!=0))
            {UnityDebug.LogWarning("Hokmnameh candidate binding blocked: local resource path.");return;}
            File.WriteAllText(file,JsonUtility.ToJson(binding,true));
            AssetDatabase.Refresh();
            UnityDebug.Log("Hokmnameh local Android endpoint binding prepared; no build or signing performed.");
        }
        catch(Exception error) when(error is IOException||error is UnauthorizedAccessException||error is ArgumentException||error is SecurityException)
        {UnityDebug.LogWarning("Hokmnameh candidate binding blocked: local asset write.");}
    }

    // Git is queried locally only. No remote fetch, status output, secret,
    // path, command error or source listing is written to the Editor log.
    private static bool InspectSourceCheckout(string expected)
    {
        try
        {
            if(!ReadGit(Application.dataPath,"rev-parse --show-toplevel",out var rootText))return false;
            string root=Path.GetFullPath(rootText.TrimEnd('\r','\n'));
            var comparison=Path.DirectorySeparatorChar=='\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if(!string.Equals(Path.GetFullPath(Application.dataPath),Path.GetFullPath(Path.Combine(root,"unity","Assets")),comparison))return false;
            if(!ReadGit(root,"rev-parse --verify HEAD",out var first)||
                !ReadGit(root,"status --porcelain=v1 -z --untracked-files=no --ignore-submodules=none",out var status)||
                !ReadGit(root,"ls-files -v -z",out var flags)||
                !ReadGit(root,"ls-files --others --exclude-standard -z -- unity/Assets unity/Packages unity/ProjectSettings",out var untracked)||
                !ReadGit(root,"ls-files --others --ignored --exclude-standard -z -- unity/Assets unity/Packages unity/ProjectSettings",out var ignored)||
                !ReadGit(root,"rev-parse --verify HEAD",out var last))return false;
            return AndroidCandidateBuildPolicy.SourceMatches(expected,first.TrimEnd('\r','\n'),last.TrimEnd('\r','\n'),
                status,flags,untracked,ignored);
        }
        catch(Exception error) when(error is IOException||error is ArgumentException||
            error is UnauthorizedAccessException||error is NotSupportedException||error is SecurityException)
        {return false;}
    }

    private static bool ReadGit(string directory,string arguments,out string output)
    {
        output="";
        try
        {
            var info=new ProcessStartInfo
            {
                FileName="git",Arguments="-c core.fsmonitor=false -c core.untrackedCache=false "+arguments,
                WorkingDirectory=directory,UseShellExecute=false,CreateNoWindow=true,
                RedirectStandardOutput=true,RedirectStandardError=true
            };
            // Prevent inherited Git overrides redirecting inspection to a
            // different checkout/index. Do not inspect or display their values.
            var remove=new List<string>();
            foreach(string key in info.EnvironmentVariables.Keys)
                if(key.StartsWith("GIT_",StringComparison.OrdinalIgnoreCase))remove.Add(key);
            foreach(string key in remove)info.EnvironmentVariables.Remove(key);
            info.EnvironmentVariables["GIT_TERMINAL_PROMPT"]="0";
            info.EnvironmentVariables["GIT_OPTIONAL_LOCKS"]="0";
            using(var process=Process.Start(info))
            {
                if(process==null)return false;
                Task<string> read=process.StandardOutput.ReadToEndAsync(),error=process.StandardError.ReadToEndAsync();
                if(!process.WaitForExit(8000))
                {try{process.Kill();}catch(InvalidOperationException){}return false;}
                if(!Task.WaitAll(new Task[]{read,error},1000)||process.ExitCode!=0||
                    read.Result.Length>2*1024*1024||error.Result.Length>65536)return false;
                output=read.Result;return true;
            }
        }
        catch(Exception error) when(error is IOException||error is UnauthorizedAccessException||
            error is ArgumentException||error is InvalidOperationException||error is NotSupportedException||
            error is SecurityException||error is System.ComponentModel.Win32Exception||error is AggregateException)
        {return false;}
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
