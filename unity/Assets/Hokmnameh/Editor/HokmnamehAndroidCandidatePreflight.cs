#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using UnityEditor;
using UnityEngine;

public static class HokmnamehAndroidCandidatePreflight
{
    private const string Prefix = "HOKM_ANDROID_";
    private const string ApiPath = "/hokmnameh";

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

    private static IReadOnlyList<string> InspectInputs()
    {
        var blockers = new List<string>();
        string channel = Read("CHANNEL");
        if (channel != "staging" && channel != "production") blockers.Add("channel-invalid");

        bool stagingValid = TryReadEndpoint(Read("STAGING_API"), out Uri staging);
        bool productionValid = TryReadEndpoint(Read("PRODUCTION_API"), out Uri production);
        if (!stagingValid || !productionValid)
            blockers.Add("environment-url-invalid");
        else if (string.Equals(staging.IdnHost.TrimEnd('.'), production.IdnHost.TrimEnd('.'),
                     StringComparison.OrdinalIgnoreCase))
            blockers.Add("environment-hosts-not-isolated");

        Uri expected = channel == "staging" ? staging : channel == "production" ? production : null;
        if (!TryReadEndpoint(Read("CANDIDATE_API"), out Uri candidate) || expected == null ||
            !string.Equals(candidate.IdnHost, expected.IdnHost, StringComparison.OrdinalIgnoreCase) ||
            candidate.Port != expected.Port)
            blockers.Add("candidate-url-not-bound-to-channel");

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

    private static bool TryReadEndpoint(string value, out Uri endpoint)
    {
        endpoint = null;
        if (value.Length == 0 || value.Length > 256 || value != value.Trim() || value.Contains("\\") ||
            !Uri.TryCreate(value, UriKind.Absolute, out Uri parsed) ||
            parsed.Scheme != Uri.UriSchemeHttps || parsed.IsLoopback ||
            parsed.HostNameType != UriHostNameType.Dns || parsed.IdnHost.EndsWith(".", StringComparison.Ordinal) ||
            parsed.IdnHost.IndexOf('.') < 0 || parsed.IdnHost.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            parsed.UserInfo.Length != 0 || parsed.Query.Length != 0 || parsed.Fragment.Length != 0 ||
            parsed.AbsolutePath.TrimEnd('/') != ApiPath)
            return false;

        endpoint = parsed;
        return true;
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
#endif
