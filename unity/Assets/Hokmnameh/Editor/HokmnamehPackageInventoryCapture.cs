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
    [Serializable] private sealed class Inventory
    {
        public string schemaVersion = "hokmnameh-s06-package-inventory-v1";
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
            var list=new List<Entry>();
            foreach(var package in PackageInfo.GetAllRegisteredPackages())
                if(package!=null&&Target(package.name))
                    list.Add(new Entry{name=package.name,version=package.version,source=package.source.ToString()});
            list.Sort((a,b)=>string.CompareOrdinal(a.name,b.name));
            var receipt=new Inventory
            {
                editorVersion=Application.unityVersion,
                observedAtUtc=DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",CultureInfo.InvariantCulture),
                manifestSha256=Digest(manifest),lockSha256=Digest(lockFile),
                uiType=HasType("UnityEngine.UI.Text, UnityEngine.UI"),
                tmpType=HasType("TMPro.TMP_Text, Unity.TextMeshPro"),
                addressablesType=HasType("UnityEngine.AddressableAssets.Addressables, Unity.Addressables"),
                packages=list.ToArray()
            };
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
