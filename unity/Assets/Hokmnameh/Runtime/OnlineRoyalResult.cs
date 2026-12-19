#nullable disable
#pragma warning disable 0649
using System;
using UnityEngine;

namespace Hokmnameh.Unity
{
    [Serializable] internal sealed class RoyalResultSample
    {
        public string matchId,collectionId,revision,pieceId,status;
        internal bool ValidFor(Guid match)=>Guid.TryParse(matchId,out var id)&&id==match&&
            SafeId(collectionId)&&SafeId(revision)&&SafeId(pieceId)&&(status=="Awarded"||status=="Compensated");
        private static bool SafeId(string id)
        {
            if(string.IsNullOrEmpty(id)||id.Length>128)return false;
            foreach(char c in id)if(!(c>='A'&&c<='Z'||c>='a'&&c<='z'||c>='0'&&c<='9'||c=='-'||c=='_'||c=='.'))return false;
            return true;
        }
    }
    public sealed partial class OnlineClient
    {
#if !HOKM_HEADLESS_UI_TESTS
        internal long RoyalResultIdentity=>_hudRefresh.CaptureIdentity();
#endif
        internal bool ReadRoyalResult(Guid match,Action<RoyalResultSample> finished,Func<bool> stillCurrent)
        {
            if(_stopped||match==Guid.Empty||!DevPhoneEndpointGuard.IsLocalDevelopmentUrl(_baseUrl)||
                !Guid.TryParse(_accountId,out var actor)||actor==Guid.Empty||string.IsNullOrEmpty(_token))return false;
            string account=_accountId,bearer=_token;
            bool Current()=>!_stopped&&_accountId==account&&_token==bearer&&stillCurrent();
            _runner.StartCoroutine(Request("GET","/api/v1/royal/player/result/"+match.ToString("D"),null,data=>
            {
                var sample=JsonUtility.FromJson<RoyalResultSample>(data);finished(sample?.ValidFor(match)==true?sample:null);
            },onFailure:()=>finished(null),quiet:true,isCurrent:Current));
            return true;
        }
    }
}
