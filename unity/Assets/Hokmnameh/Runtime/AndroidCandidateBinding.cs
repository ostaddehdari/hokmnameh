using System;
namespace Hokmnameh.Unity
{
    // Public nonsecret metadata. Only the selected endpoint is bundled; no
    // signing credentials, reviewer receipts, secondary host or environment variables.
#pragma warning disable CS0649, CS8618, CS8632
    [Serializable] internal sealed class AndroidCandidateBinding
    {
        public string schemaVersion, channel, api, candidateCommit;
        internal const string Schema="hokmnameh-android-candidate-v1";
        internal bool Valid()=>schemaVersion==Schema&&(channel=="staging"||channel=="production")&&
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
                !Uri.TryCreate(value,UriKind.Absolute,out Uri parsed)||parsed.Scheme!=Uri.UriSchemeHttps||
                parsed.IsLoopback||parsed.HostNameType!=UriHostNameType.Dns||parsed.IdnHost.EndsWith(".",StringComparison.Ordinal)||
                parsed.IdnHost.IndexOf('.')<0||parsed.IdnHost.EndsWith(".localhost",StringComparison.OrdinalIgnoreCase)||
                parsed.UserInfo.Length!=0||parsed.Query.Length!=0||parsed.Fragment.Length!=0||
                parsed.AbsolutePath.TrimEnd('/')!="/hokmnameh")return false;
            canonical=parsed.GetLeftPart(UriPartial.Authority)+"/hokmnameh";
            // Require canonical spelling, except one optional trailing slash.
            if(value!=canonical&&value!=canonical+"/"){canonical="";return false;}
            return true;
        }
        internal static bool TryCreate(string channel,string staging,string production,string candidate,string commit,
            out AndroidCandidateBinding? binding)
        {
            binding=null;
            if((channel!="staging"&&channel!="production")||!ValidCommit(commit)||
                !TryEndpoint(staging,out var stage)||!TryEndpoint(production,out var prod)||
                new Uri(stage).IdnHost==new Uri(prod).IdnHost||!TryEndpoint(candidate,out var selected)||
                selected!=(channel=="staging"?stage:prod))return false;
            binding=new AndroidCandidateBinding{schemaVersion=Schema,channel=channel,api=selected,candidateCommit=commit};return true;
        }
        internal bool SameAs(AndroidCandidateBinding? other)=>Valid()&&other!=null&&other.Valid()&&
            schemaVersion==other.schemaVersion&&channel==other.channel&&api==other.api&&candidateCommit==other.candidateCommit;
        internal bool Allows(string endpoint)=>Valid()&&TryEndpoint(endpoint,out var normalized)&&normalized==api;
    }
#pragma warning restore CS0649, CS8618, CS8632
}
