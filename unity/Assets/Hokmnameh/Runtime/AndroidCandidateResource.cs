using System;
using UnityEngine;
namespace Hokmnameh.Unity
{
    internal static class AndroidCandidateResource
    {
        internal const string Path="Hokmnameh/AndroidCandidateBinding";
        internal static AndroidCandidateBinding Read()
        {
            var text=Resources.Load<TextAsset>(Path);
            if(text==null||text.text.Length>2048)return null;
            try
            {
                var binding=JsonUtility.FromJson<AndroidCandidateBinding>(text.text);
                return binding!=null&&binding.Valid()?binding:null;
            }
            catch(ArgumentException){return null;}
        }
    }
}
