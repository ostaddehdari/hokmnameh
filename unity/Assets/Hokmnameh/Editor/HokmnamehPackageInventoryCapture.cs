#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;

public static class HokmnamehPackageInventoryCapture
{
    [Serializable] private sealed class Entry
    {
        public string name, version, source;
    }
    [Serializable] private sealed class Dependency
    {
        public string name, version;
    }
    [Serializable] private sealed class RegisteredEntry
    {
        public string name, version, source;
        public Dependency[] dependencies;
    }
    [Serializable] private sealed class Inventory
    {
        public string schemaVersion = "hokmnameh-s06-package-inventory-v2";
        public string coreManifestSha256;
        public RegisteredEntry[] registeredPackages;
        public string editorVersion, observedAtUtc, manifestSha256, lockSha256;
        public bool uiType, tmpType, addressablesType;
        public Entry[] packages;
    }
    private static bool Target(string name) =>
        name=="com.unity.ugui"||name=="com.unity.textmeshpro"||name=="com.unity.addressables";

    // No compile-time reference to optional packages: the current bootstrap
    // remains importable without Addressables. This does not install anything.
    private static bool HasType(string assemblyQualifiedName)
    {
        try{return Type.GetType(assemblyQualifiedName,false)!=null;}
        catch(Exception){return false;}
    }
    private static string Digest(string path)
    {
        using(var stream=File.OpenRead(path))
        using(var sha=SHA256.Create())
        {
            if(stream.Length<1||stream.Length>1024*1024)throw new IOException("Package input size");
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","").ToLowerInvariant();
        }
    }

    [MenuItem("Hokmnameh/QA/Capture S06 Package Inventory")]
    public static void Capture()
    {
        if(EditorApplication.isCompiling||EditorApplication.isUpdating||EditorApplication.isPlaying)
        {
            Debug.LogWarning("S06 package inventory requires a settled Edit Mode.");
            return;
        }
        try
        {
            var root=Directory.GetParent(Application.dataPath).FullName;
            string manifest=Path.Combine(root,"Packages","manifest.json");
            string lockFile=Path.Combine(root,"Packages","packages-lock.json");
            string coreManifest=Path.Combine(root,"Packages","com.hokmnameh.core","package.json");
            string manifestSha=Digest(manifest),lockSha=Digest(lockFile),coreSha=Digest(coreManifest);
            var list=new List<Entry>();
            var registered=new List<RegisteredEntry>();int edgeCount=0;
            foreach(var package in PackageInfo.GetAllRegisteredPackages())
            {
                if(package==null||registered.Count>=513)throw new IOException("Registered package inventory");
                var dependencies=new List<Dependency>();
                if(package.dependencies!=null)
                    foreach(var dependency in package.dependencies)
                    {
                        if(++edgeCount>4096)throw new IOException("Registered dependency inventory");
                        dependencies.Add(new Dependency{name=dependency.name,version=dependency.version});
                    }
                dependencies.Sort((a,b)=>string.CompareOrdinal(a.name,b.name));
                string source=package.source.ToString();
                registered.Add(new RegisteredEntry{name=package.name,version=package.version,source=source,dependencies=dependencies.ToArray()});
                if(Target(package.name))list.Add(new Entry{name=package.name,version=package.version,source=source});
            }
            list.Sort((a,b)=>string.CompareOrdinal(a.name,b.name));
            registered.Sort((a,b)=>string.CompareOrdinal(a.name,b.name));
            var receipt=new Inventory
            {
                editorVersion=Application.unityVersion,
                observedAtUtc=DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",CultureInfo.InvariantCulture),
                manifestSha256=manifestSha,lockSha256=lockSha,coreManifestSha256=coreSha,
                registeredPackages=registered.ToArray(),
                uiType=HasType("UnityEngine.UI.Text, UnityEngine.UI"),
                tmpType=HasType("TMPro.TMP_Text, Unity.TextMeshPro"),
                addressablesType=HasType("UnityEngine.AddressableAssets.Addressables, Unity.Addressables"),
                packages=list.ToArray()
            };
            if(EditorApplication.isCompiling||EditorApplication.isUpdating||EditorApplication.isPlaying||
                Digest(manifest)!=manifestSha||Digest(lockFile)!=lockSha||Digest(coreManifest)!=coreSha)
                throw new IOException("Package inventory changed during capture");
            var output=Path.Combine(root,"Library","HokmnamehQA");
            Directory.CreateDirectory(output);
            File.WriteAllText(Path.Combine(output,"s06-package-inventory.json"),JsonUtility.ToJson(receipt,true));
            Debug.Log("S06 local package inventory captured. It is not import, bundle, Persian visual or device acceptance.");
        }
        catch(Exception)
        {
            Debug.LogError("S06 package inventory blocked: resolved lock/manifest or local inventory unavailable.");
        }
    }
}
#endif
