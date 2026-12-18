#nullable disable
using System;
using System.Collections.Generic;

namespace Hokmnameh.Unity
{
    // An immutable snapshot of *resolved* locations supplied by a future
    // main-thread provider adapter. Node zero is the exact reviewed asset.
    // These records are not a catalog, actual provider identity, or a load.
    internal sealed class LocalBundleLocation
    {
        internal readonly string PrimaryKey, InternalId, ProviderId;
        internal readonly IReadOnlyList<int> Dependencies;
        internal LocalBundleLocation(string key,string id,string provider,int[] dependencies)
        {
            PrimaryKey=key;InternalId=id;ProviderId=provider;
            Dependencies=dependencies==null?null:Array.AsReadOnly((int[])dependencies.Clone());
        }
    }

    internal static class LocalBundleGraphPolicy
    {
        internal const string AssetProvider="UnityEngine.ResourceManagement.ResourceProviders.BundledAssetProvider";
        internal const string BundleProvider="UnityEngine.ResourceManagement.ResourceProviders.AssetBundleProvider";
        private const int MaximumNodes=64, MaximumEdges=256;

        // Only a trusted runtime StreamingAssets/aa root is acceptable. A
        // main-thread adapter must obtain it from Unity itself, match the
        // actual provider instances and reject custom ID transforms/remote
        // catalogs/web overrides before and throughout acquisition.
        private static bool LocalRoot(string root)
        {
            if(string.IsNullOrEmpty(root)||root.Length>1024)return false;
            const string jar="jar:file://", suffix="!/assets/aa";
            if(root.StartsWith(jar,StringComparison.Ordinal))
            {
                if(!root.EndsWith(suffix,StringComparison.Ordinal))return false;
                string apk=root.Substring(jar.Length,root.Length-jar.Length-suffix.Length);
                return apk.StartsWith("/",StringComparison.Ordinal)&&apk.EndsWith(".apk",StringComparison.Ordinal)&&AbsoluteLocalPath(apk);
            }
            const string file="file://";
            string path=root.StartsWith(file,StringComparison.Ordinal)?root.Substring(file.Length):root;
            // Windows file URI: /C:/... (but no remote file host/UNC).
            if(root.StartsWith(file,StringComparison.Ordinal))
            {
                if(!path.StartsWith("/",StringComparison.Ordinal))return false;
                if(path.Length>3&&path[2]==':'&&path[3]=='/')path=path.Substring(1);
            }
            return path.EndsWith("/StreamingAssets/aa",StringComparison.Ordinal)&&AbsoluteLocalPath(path);
        }
        private static bool AbsoluteLocalPath(string path)
        {
            if(string.IsNullOrEmpty(path))return false;
            int at;
            bool windows=path[0]!='/';
            if(!windows)at=1;
            else if(path.Length>3&&(path[0]>='A'&&path[0]<='Z'||path[0]>='a'&&path[0]<='z')&&
                path[1]==':'&&path[2]=='/')at=3;
            else return false;
            foreach(string part in path.Substring(at).Split('/'))
            {
                if(part.Length==0||part=="."||part==".."||part.Trim()!=part||part.EndsWith(".",StringComparison.Ordinal)||
                    windows&&ReservedDeviceSegment(part))return false;
                foreach(char ch in part)
                    if(char.IsControl(ch)||char.IsSurrogate(ch)||":?#%!\\<>|*\"".IndexOf(ch)>=0)return false;
            }
            return true;
        }

        // Conservative portable-asset naming rule: do not let an ordinary
        // filename or folder resolve to a legacy Windows device instead.
        private static bool ReservedDeviceSegment(string part)
        {
            int dot=part.IndexOf('.');
            string stem=(dot<0?part:part.Substring(0,dot)).TrimEnd(' ').ToUpperInvariant();
            if(stem=="CON"||stem=="PRN"||stem=="AUX"||stem=="NUL"||stem=="CONIN$"||stem=="CONOUT$")return true;
            return stem.Length==4&&(stem.StartsWith("COM",StringComparison.Ordinal)||stem.StartsWith("LPT",StringComparison.Ordinal))&&
                (stem[3]>='1'&&stem[3]<='9'||stem[3]=='\u00b9'||stem[3]=='\u00b2'||stem[3]=='\u00b3');
        }

        // Catalog-relative bundle paths: ASCII only, case-exact, no alternate
        // URI representations, traversal, percent decoding or wildcard/path
        // aliases. The approved allowlist is from a separately reviewed build.
        private static bool Relative(string path)
        {
            if(string.IsNullOrEmpty(path)||path.Length>240)return false;
            foreach(string part in path.Split('/'))
            {
                if(part.Length==0||part=="."||part==".."||part.EndsWith(".",StringComparison.Ordinal)||ReservedDeviceSegment(part))return false;
                foreach(char ch in part)
                    if(!(ch>='a'&&ch<='z'||ch>='A'&&ch<='Z'||ch>='0'&&ch<='9'||ch=='.'||ch=='_'||ch=='-'))return false;
            }
            return true;
        }
        private static bool AssetId(string id)
        {
            if(string.IsNullOrEmpty(id))return false;
            if(id.StartsWith("Assets/Hokmnameh/",StringComparison.Ordinal))return Relative(id);
            if(id.Length!=32)return false;
            foreach(char ch in id)if(!(ch>='0'&&ch<='9'||ch>='a'&&ch<='f'))return false;
            return true;
        }

        // Checks *all* reachable transitive bundle locations. All nodes must
        // be reachable with exact distinct allowlisted paths, no extra node,
        // edge repetition, cycle or second asset load. Returns only a boolean;
        // never resolves another catalog or initiates a provider operation.
        internal static bool Valid(string streamingRoot,string expectedKey,string expectedAssetId,
            IReadOnlyList<string> reviewedRelativeBundles,IReadOnlyList<LocalBundleLocation> graph)
        {
            if(!LocalRoot(streamingRoot)||!LocalAssetKeyPolicy.Valid(expectedKey)||!AssetId(expectedAssetId)||
                reviewedRelativeBundles==null||graph==null||graph.Count<2||graph.Count>MaximumNodes||
                reviewedRelativeBundles.Count!=graph.Count-1)return false;
            var approved=new HashSet<string>(StringComparer.Ordinal);
            // Exact catalog matching remains case-sensitive, but the reviewed
            // build must also be portable to a case-insensitive filesystem.
            var portable=new Dictionary<string,(string Path,bool Directory)>(StringComparer.OrdinalIgnoreCase);
            foreach(string path in reviewedRelativeBundles)
            {
                if(!Relative(path)||!path.EndsWith(".bundle",StringComparison.Ordinal)||!approved.Add(path))return false;
                // Mirror the reviewed desktop byte preflight: every ancestor
                // has one exact spelling and role, even for different leaves.
                // Android/case-sensitive input must not merge two directories
                // on a case-insensitive build host or provider.
                int slash=path.IndexOf('/');
                while(true)
                {
                    bool directory=slash>=0;
                    string component=directory?path.Substring(0,slash):path;
                    if(portable.TryGetValue(component,out var prior))
                    {
                        if(!directory||!prior.Directory||prior.Path!=component)return false;
                    }
                    else portable.Add(component,(component,directory));
                    if(!directory)break;
                    slash=path.IndexOf('/',slash+1);
                }
            }
            string prefix=streamingRoot+"/";
            int edges=0;
            var used=new HashSet<string>(StringComparer.Ordinal);
            for(int i=0;i<graph.Count;i++)
            {
                var node=graph[i];
                if(node==null||node.Dependencies==null)return false;
                if(i==0)
                {
                    if(node.PrimaryKey!=expectedKey||node.InternalId!=expectedAssetId||node.ProviderId!=AssetProvider||
                        node.Dependencies.Count==0)return false;
                }
                else
                {
                    if(node.ProviderId!=BundleProvider||node.InternalId==null||
                        !node.InternalId.StartsWith(prefix,StringComparison.Ordinal))return false;
                    string path=node.InternalId.Substring(prefix.Length);
                    if(!approved.Contains(path)||!used.Add(path))return false;
                }
                var perNode=new HashSet<int>();
                foreach(int dep in node.Dependencies)
                    if(++edges>MaximumEdges||dep<1||dep>=graph.Count||!perNode.Add(dep))return false;
            }
            // Bounded DFS; shared dependencies are valid, unlike a cycle.
            var colors=new byte[graph.Count];int reached=0;
            bool Visit(int i)
            {
                if(colors[i]==1)return false;
                if(colors[i]==2)return true;
                colors[i]=1;reached++;
                foreach(int dep in graph[i].Dependencies)if(!Visit(dep))return false;
                colors[i]=2;return true;
            }
            return used.SetEquals(approved)&&Visit(0)&&reached==graph.Count;
        }
    }
}
