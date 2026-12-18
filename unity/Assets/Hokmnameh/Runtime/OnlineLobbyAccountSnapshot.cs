#nullable disable
#pragma warning disable 0649 // Unity wire DTO fields are populated by JsonUtility.
using System;
using UnityEngine;

namespace Hokmnameh.Unity
{
    public sealed partial class OnlineClient
    {
        // A lobby visit may read a remembered local test session, but never
        // creates/refreshes an account, writes ledger or joins a queue.
        internal bool ReadLobbyAccountSnapshot(Action<LobbyAccountSample> completed,Func<bool> stillCurrent)
        {
            if(_stopped||!DevPhoneEndpointGuard.IsLocalDevelopmentUrl(_baseUrl)||
                !Guid.TryParse(_accountId,out var actor)||actor==Guid.Empty||string.IsNullOrEmpty(_token))return false;
            string account=_accountId,bearer=_token;
            bool Current()=>!_stopped&&_accountId==account&&_token==bearer&&stillCurrent();
            _runner.StartCoroutine(Request("GET","/api/v1/lobby/me",null,data=>
            {
                var sample=JsonUtility.FromJson<LobbyAccountSample>(data);
                completed(sample!=null&&sample.ValidFor(actor)?sample:null);
            },onFailure:()=>completed(null),quiet:true,isCurrent:Current));
            return true;
        }
    }
}
