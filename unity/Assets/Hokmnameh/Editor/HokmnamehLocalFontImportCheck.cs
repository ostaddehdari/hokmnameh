#if UNITY_EDITOR
using System;
using System.IO;
using System.Security.Cryptography;
using UnityEditor;
using UnityEngine;

public static class HokmnamehLocalFontImportCheck
{
    private const string Asset="Assets/Hokmnameh/Resources/Hokmnameh/HokmnamehLobbySans.ttf";
    private const string Digest="49629b9ee856c6c5e695f27fd628c24ac17f6193fa809b0edb397bd9d66b0474";

    [MenuItem("Hokmnameh/QA/Check Local Persian Font Import")]
    public static void Check()
    {
        var font=AssetDatabase.LoadAssetAtPath<Font>(Asset);
        var resource=Resources.Load<Font>("Hokmnameh/HokmnamehLobbySans");
        bool valid=font!=null&&resource==font&&font.dynamic;
        if(valid)
        {
            foreach(char c in " ABC۱۲۳۴۵۶۷۸۹۰٫٪—✓\ufbfd\ufee0\ufecb\ufee1\ufefc\ufeb3\ufb56\ufb7a\ufe89\ufe8a\ufe8b\ufe8c")
                if(!font.HasCharacter(c)){valid=false;break;}
        }
        try
        {
            string path=Path.Combine(Application.dataPath,"Hokmnameh/Resources/Hokmnameh/HokmnamehLobbySans.ttf");
            using(var sha=SHA256.Create())
            using(var stream=File.OpenRead(path))
                valid=valid&&BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","").ToLowerInvariant()==Digest;
        }
        catch(IOException){valid=false;}
        catch(UnauthorizedAccessException){valid=false;}
        if(valid)Debug.Log("Hokmnameh local Persian font source and Unity import check passed; visual/device acceptance is still required.");
        else Debug.LogError("Hokmnameh local Persian font source/import/glyph check blocked.");
    }
}
#endif
