#nullable disable
#pragma warning disable 0649 // Unity wire DTO fields are populated by JsonUtility.
using System;
using UnityEngine;

namespace Hokmnameh.Unity
{
    public sealed partial class OnlineClient
    {
        [Serializable] private sealed class RoyalFocusBody
        {
            public string collectionId,revision;
            public long expectedVersion;
        }
        internal bool SelectRoyalFocus(RoyalPlayerCollectionSample entry,long version,Action completed,Func<bool> stillCurrent)
        {
            if(_stopped||!DevPhoneEndpointGuard.IsLocalDevelopmentUrl(_baseUrl)||entry==null||!entry.Valid()||
                !entry.canSelect||entry.focused||version<0||!Guid.TryParse(_accountId,out var actor)||actor==Guid.Empty||string.IsNullOrEmpty(_token))return false;
            string account=_accountId,bearer=_token;
            bool Current()=>!_stopped&&_accountId==account&&_token==bearer&&stillCurrent();
            // Server compare-and-swap; both success and stale/error cause a new
            // read, never optimistic local selection or automatic mutation retry.
            _runner.StartCoroutine(Request("PUT","/api/v1/royal/focus",JsonUtility.ToJson(new RoyalFocusBody{
                collectionId=entry.collectionId,revision=entry.revision,expectedVersion=version}),
                _=>completed(),onFailure:completed,quiet:true,isCurrent:Current));
            return true;
        }
        [Serializable] private sealed class RoyalClaimBody
        {
            public string collectionId,revision,requestId;
        }
        internal bool ClaimRoyalCosmetic(RoyalPlayerCollectionSample entry,Action completed,Func<bool> stillCurrent)
        {
            if(_stopped||!DevPhoneEndpointGuard.IsLocalDevelopmentUrl(_baseUrl)||entry==null||!entry.Valid()||!entry.CanClaim||
                !Guid.TryParse(_accountId,out var actor)||actor==Guid.Empty||string.IsNullOrEmpty(_token))return false;
            string account=_accountId,bearer=_token;
            bool Current()=>!_stopped&&_accountId==account&&_token==bearer&&stillCurrent();
            _runner.StartCoroutine(Request("POST","/api/v1/royal/player/claim",JsonUtility.ToJson(new RoyalClaimBody{
                collectionId=entry.collectionId,revision=entry.revision,requestId=Guid.NewGuid().ToString("D")}),
                _=>completed(),onFailure:completed,quiet:true,isCurrent:Current));
            return true;
        }
        [Serializable] private sealed class RoyalShowcaseBody
        {
            public long expectedVersion,expectedProfileVersion;
            public RoyalShowcaseKeySample[] selected;
        }
        internal bool ModifyRoyalShowcase(RoyalOwnShowcaseSample settings,RoyalShowcaseKeySample[] selected,
            Action finished,Func<bool> stillCurrent)
        {
            if(_stopped||!DevPhoneEndpointGuard.IsLocalDevelopmentUrl(_baseUrl)||settings?.Valid()!=true||selected==null||
                selected.Length>12||!System.Linq.Enumerable.All(selected,k=>k!=null&&k.Valid())||
                !Guid.TryParse(_accountId,out var actor)||actor==Guid.Empty||string.IsNullOrEmpty(_token))return false;
            string account=_accountId,bearer=_token;
            bool Current()=>!_stopped&&_accountId==account&&_token==bearer&&stillCurrent();
            // Explicit revocation on empty selection. CAS for all opt-ins.
            string body=selected.Length==0?null:JsonUtility.ToJson(new RoyalShowcaseBody{
                expectedVersion=settings.version,expectedProfileVersion=settings.profileVersion,selected=selected});
            _runner.StartCoroutine(Request(selected.Length==0?"DELETE":"PUT","/api/v1/royal/showcase/own",body,
                _=>finished(),onFailure:finished,quiet:true,isCurrent:Current));
            return true;
        }
        [Serializable] private sealed class RoyalHallBody
        {
            public string puzzleId,revision;
            public string[] symbols;
        }
        internal bool SubmitRoyalHall(RoyalHallSample hall,string[] symbols,Action<RoyalHallAttemptSample> completed,Func<bool> stillCurrent)
        {
            if(_stopped||!DevPhoneEndpointGuard.IsLocalDevelopmentUrl(_baseUrl)||hall?.Valid()!=true||
                hall.status!="Available"||!RoyalHallSample.Sequence(symbols)||
                !Guid.TryParse(_accountId,out var actor)||actor==Guid.Empty||string.IsNullOrEmpty(_token))return false;
            string account=_accountId,bearer=_token;
            bool Current()=>!_stopped&&_accountId==account&&_token==bearer&&stillCurrent();
            _runner.StartCoroutine(Request("POST","/api/v1/royal/hall/attempt",JsonUtility.ToJson(new RoyalHallBody{
                puzzleId=hall.puzzleId,revision=hall.revision,symbols=symbols}),data=>
                {
                    RoyalHallAttemptSample reply=null;
                    try{reply=JsonUtility.FromJson<RoyalHallAttemptSample>(data);}catch(ArgumentException){}
                    completed(reply?.ValidFor(hall)==true?reply:null);
                },onFailure:()=>completed(null),quiet:true,isCurrent:Current));
            return true;
        }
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

