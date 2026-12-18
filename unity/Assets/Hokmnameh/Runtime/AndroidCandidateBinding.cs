using System;
using System.Collections.Generic;
namespace Hokmnameh.Unity
{
    // Public nonsecret metadata. Only the selected endpoint is bundled; no
    // signing credentials, reviewer receipts, secondary host or environment variables.
#pragma warning disable CS0649, CS8618, CS8632
    [Serializable] public sealed class AndroidCandidateBinding
    {
        public string schemaVersion, channel, api, candidateCommit;
        internal const string Schema="hokmnameh-android-candidate-v1";
        public bool Valid()=>schemaVersion==Schema&&(channel=="staging"||channel=="production")&&
            ValidCommit(candidateCommit)&&TryEndpoint(api,out string canonical)&&api==canonical;
        internal static bool ValidCommit(string value)
        {
            if(value==null||value.Length!=40)return false;
            bool nonzero=false;
            foreach(char c in value)
            {
                if(!(c>='0'&&c<='9'||c>='a'&&c<='f'))return false;
                if(c!='0')nonzero=true;
            }
            return nonzero;
        }
        internal static bool TryEndpoint(string value,out string canonical)
        {
            canonical="";
            if(string.IsNullOrEmpty(value)||value.Length>256||value!=value.Trim()||value.Contains("\\")||
                !Uri.TryCreate(value,UriKind.Absolute,out var parsed)||parsed.Scheme!=Uri.UriSchemeHttps||
                parsed.IsLoopback||parsed.HostNameType!=UriHostNameType.Dns||parsed.IdnHost.EndsWith(".",StringComparison.Ordinal)||
                parsed.IdnHost.IndexOf('.')<0||parsed.IdnHost.EndsWith(".localhost",StringComparison.OrdinalIgnoreCase)||
                parsed.UserInfo.Length!=0||parsed.Query.Length!=0||parsed.Fragment.Length!=0||
                parsed.AbsolutePath.TrimEnd('/')!="/hokmnameh")return false;
            canonical=parsed.GetLeftPart(UriPartial.Authority)+"/hokmnameh";
            // Require canonical spelling, except one optional trailing slash.
            if(value!=canonical&&value!=canonical+"/"){canonical="";return false;}
            return true;
        }
        public static bool TryCreate(string channel,string staging,string production,string candidate,string commit,
            out AndroidCandidateBinding? binding)
        {
            binding=null;
            if((channel!="staging"&&channel!="production")||!ValidCommit(commit)||
                !TryEndpoint(staging,out var stage)||!TryEndpoint(production,out var prod)||
                new Uri(stage).IdnHost==new Uri(prod).IdnHost||!TryEndpoint(candidate,out var selected)||
                selected!=(channel=="staging"?stage:prod))return false;
            binding=new AndroidCandidateBinding{schemaVersion=Schema,channel=channel,api=selected,candidateCommit=commit};return true;
        }
        public bool SameAs(AndroidCandidateBinding? other)=>Valid()&&other!=null&&other.Valid()&&
            schemaVersion==other.schemaVersion&&channel==other.channel&&api==other.api&&candidateCommit==other.candidateCommit;
        internal bool Allows(string endpoint)=>Valid()&&TryEndpoint(endpoint,out var normalized)&&normalized==api;
    }
#pragma warning restore CS0649, CS8618, CS8632

    // Pure guard for the selected build profile; only booleans and the
    // output extension cross into this helper. No key material or paths.
    public static class AndroidCandidateBuildPolicy
    {
        // Result of local read-only git inspection at build time. No path or
        // credential is part of the output. The generated binding is the only
        // allowed ignored source file (+ Unity's metadata file).
        public static bool SourceMatches(string expected,string before,string after,string trackedStatus,
            string indexFlags,string untrackedSources,string ignoredSources)
        {
            if(!AndroidCandidateBinding.ValidCommit(expected)||before!=expected||after!=expected||
                trackedStatus!=""||untrackedSources!=""||string.IsNullOrEmpty(indexFlags)||
                !indexFlags.EndsWith("\0",StringComparison.Ordinal)||ignoredSources==null)return false;
            bool asset=false,package=false,settings=false;
            var entries=indexFlags.Split('\0');
            for(int i=0;i<entries.Length-1;i++)
            {
                string entry=entries[i];
                // H means unmodified tracked metadata status; lower case is
                // assume-unchanged, S is skip-worktree. Neither may hide inputs.
                if(entry.Length<3||entry[0]!='H'||entry[1]!=' ')return false;
                string path=entry.Substring(2);
                asset|=path.StartsWith("unity/Assets/",StringComparison.Ordinal);
                package|=path.StartsWith("unity/Packages/",StringComparison.Ordinal);
                settings|=path.StartsWith("unity/ProjectSettings/",StringComparison.Ordinal);
            }
            if(!asset||!package||!settings)return false;
            if(ignoredSources=="")return true;
            if(!ignoredSources.EndsWith("\0",StringComparison.Ordinal))return false;
            const string binding="unity/Assets/Hokmnameh/Resources/Hokmnameh/AndroidCandidateBinding.json";
            var allowed=new HashSet<string>(StringComparer.Ordinal);
            entries=ignoredSources.Split('\0');
            for(int i=0;i<entries.Length-1;i++)
                if((entries[i]!=binding&&entries[i]!=binding+".meta")||!allowed.Add(entries[i]))return false;
            return true;
        }

        public static IReadOnlyList<string> Blockers(string channel,bool bundle,string outputExtension,
            bool diagnosticBuild,bool customSigning,bool keyStoreMatches,bool aliasMatches,bool signingInputsMatch)
        {
            var blockers=new List<string>();
            if(channel!="staging"&&channel!="production")blockers.Add("candidate-build-channel");
            if(!string.Equals(outputExtension,bundle?".aab":".apk",StringComparison.OrdinalIgnoreCase))
                blockers.Add("candidate-output-format-mismatch");
            if(channel=="production"&&!bundle)blockers.Add("production-candidate-requires-aab");
            if(channel=="production"&&diagnosticBuild)blockers.Add("production-candidate-diagnostics-enabled");
            if(!customSigning)blockers.Add("candidate-debug-signing");
            if(!keyStoreMatches||!aliasMatches||!signingInputsMatch)blockers.Add("candidate-signing-profile-mismatch");
            return blockers.AsReadOnly();
        }
    }
}
