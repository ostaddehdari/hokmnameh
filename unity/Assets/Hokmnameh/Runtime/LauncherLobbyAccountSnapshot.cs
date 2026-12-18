using System;
using System.Linq;
using UnityEngine;

namespace Hokmnameh.Unity
{
    public sealed partial class Launcher
    {
        private readonly LobbyAccountTracker _lobbySnapshotTracker=new LobbyAccountTracker();
        private readonly RoyalArchiveCache _lobbyArchiveCache=new RoyalArchiveCache();
        private OnlineClient _lobbySnapshotClient;
        private string _lobbySnapshotAccount="",_lobbySnapshotEndpoint="",_lobbySnapshotBearer="";
        private double _lobbySnapshotNext;
        private Guid _lobbySnapshotScope;
        private LobbyAccountSample _shownLobbySnapshot;

        private void SyncLobbySnapshot(bool visible)
        {
            string endpoint=_onlineUrl.TrimEnd('/');
            double now=Time.realtimeSinceStartupAsDouble;
            if(!visible||!DevPhoneEndpointGuard.IsLocalDevelopmentUrl(endpoint)||
                !_onlineSession.TryRestore(endpoint,out var account,out var bearer,out _)||
                !Guid.TryParse(account,out var actor)||actor==Guid.Empty)
            { ClearLobbySnapshot();return; }
            if(endpoint!=_lobbySnapshotEndpoint||account!=_lobbySnapshotAccount||bearer!=_lobbySnapshotBearer)
            {
                ClearLobbySnapshot();_lobbySnapshotEndpoint=endpoint;_lobbySnapshotAccount=account;_lobbySnapshotBearer=bearer;
                _lobbySnapshotScope=Guid.NewGuid();
                _lobby?.SetInlineAccountScope(_lobbySnapshotScope);
                _lobby?.SetRoyalSessionScope(_lobbySnapshotScope);
            }
            ShowLobbySnapshot(_lobbySnapshotTracker.Current(now));
            if(_lobbySnapshotClient!=null||now<_lobbySnapshotNext)return;
            _lobbySnapshotNext=now+30;
            int generation=_lobbySnapshotTracker.Begin(actor,now);
            var reader=new OnlineClient(this,endpoint,_onlineSession);
            _lobbySnapshotClient=reader;
            bool Current()=>_lobbySnapshotClient==reader&&LobbyVisible&&_onlineUrl.TrimEnd('/')==endpoint&&
                _onlineSession.TryRestore(endpoint,out var currentAccount,out var currentBearer,out _)&&
                currentAccount==account&&currentBearer==bearer;
            bool started=reader.ReadLobbyAccountSnapshot(sample=>
            {
                if(!Current())return;
                double arrived=Time.realtimeSinceStartupAsDouble;
                if(!_lobbySnapshotTracker.Accept(generation,sample,arrived))_lobbySnapshotTracker.Reset();
                ShowLobbySnapshot(_lobbySnapshotTracker.Current(arrived));
                _lobbySnapshotClient=null;reader.Stop();
            },Current);
            if(!started){_lobbySnapshotClient=null;reader.Stop();}
        }

        private void SubmitRoyalFocus(LobbyAccountSample sample,RoyalPlayerCollectionSample collection)=>SubmitRoyalCommand(sample,collection,false);
        private void SubmitRoyalClaim(LobbyAccountSample sample,RoyalPlayerCollectionSample collection)=>SubmitRoyalCommand(sample,collection,true);
        private void SubmitRoyalCommand(LobbyAccountSample sample,RoyalPlayerCollectionSample collection,bool claim)
        {
            double now=Time.realtimeSinceStartupAsDouble;
            if(!LobbyVisible||!ReferenceEquals(sample,_lobbySnapshotTracker.Current(now))||
                sample?.royal?.Valid()!=true||!sample.royal.collections.Contains(collection)||
                _lobbySnapshotClient!=null||(claim?(!sample.royal.claimCommandEnabled||!collection.CanClaim):(!collection.canSelect||collection.focused)))return;
            string endpoint=_lobbySnapshotEndpoint,account=_lobbySnapshotAccount,bearer=_lobbySnapshotBearer;
            if(!DevPhoneEndpointGuard.IsLocalDevelopmentUrl(endpoint))return;
            var reader=new OnlineClient(this,endpoint,_onlineSession);_lobbySnapshotClient=reader;
            bool Current()=>_lobbySnapshotClient==reader&&LobbyVisible&&_onlineUrl.TrimEnd('/')==endpoint&&
                _onlineSession.TryRestore(endpoint,out var currentAccount,out var currentBearer,out _)&&currentAccount==account&&currentBearer==bearer;
            if(!Current()){ClearLobbySnapshot();return;}
            _lobbySnapshotTracker.Reset();ShowLobbySnapshot(null);
            void Finished(){if(!Current())return;_lobbySnapshotClient=null;reader.Stop();_lobbySnapshotNext=0;}
            bool started=claim?reader.ClaimRoyalCosmetic(collection,Finished,Current):reader.SelectRoyalFocus(collection,sample.royal.focusVersion,Finished,Current);
            if(!started)Finished();
        }

        private void SubmitRoyalShowcase(LobbyAccountSample sample,RoyalShowcaseKeySample[] selected)
        {
            double now=Time.realtimeSinceStartupAsDouble;
            if(!LobbyVisible||!ReferenceEquals(sample,_lobbySnapshotTracker.Current(now))||sample?.royal?.Valid()!=true||
                sample.royal.Showcase is not { } settings||selected==null||_lobbySnapshotClient!=null)return;
            string endpoint=_lobbySnapshotEndpoint,account=_lobbySnapshotAccount,bearer=_lobbySnapshotBearer;
            if(!DevPhoneEndpointGuard.IsLocalDevelopmentUrl(endpoint))return;
            var reader=new OnlineClient(this,endpoint,_onlineSession);_lobbySnapshotClient=reader;
            bool Current()=>_lobbySnapshotClient==reader&&LobbyVisible&&_onlineUrl.TrimEnd('/')==endpoint&&
                _onlineSession.TryRestore(endpoint,out var a,out var b,out _)&&a==account&&b==bearer;
            if(!Current()){ClearLobbySnapshot();return;}
            _lobbySnapshotTracker.Reset();ShowLobbySnapshot(null);
            void Finished(){if(!Current())return;_lobbySnapshotClient=null;reader.Stop();_lobbySnapshotNext=0;}
            if(!reader.ModifyRoyalShowcase(settings,selected,Finished,Current))Finished();
        }
        private bool SubmitRoyalHall(LobbyAccountSample sample,RoyalHallSample hall,string[] sequence)
        {
            Guid scope=_lobbySnapshotScope;
            if(scope==Guid.Empty)return false;
            double now=Time.realtimeSinceStartupAsDouble;
            if(!LobbyVisible||!ReferenceEquals(sample,_lobbySnapshotTracker.Current(now))||sample?.royal?.Valid()!=true||
                !ReferenceEquals(sample.royal.Hall,hall)||hall?.status!="Available"||!RoyalHallSample.Sequence(sequence)||
                _lobbySnapshotClient!=null)return false;
            string endpoint=_lobbySnapshotEndpoint,account=_lobbySnapshotAccount,bearer=_lobbySnapshotBearer;
            if(!DevPhoneEndpointGuard.IsLocalDevelopmentUrl(endpoint))return false;
            var reader=new OnlineClient(this,endpoint,_onlineSession);_lobbySnapshotClient=reader;
            bool Current()=>_lobbySnapshotClient==reader&&LobbyVisible&&_onlineUrl.TrimEnd('/')==endpoint&&
                _onlineSession.TryRestore(endpoint,out var a,out var b,out _)&&a==account&&b==bearer;
            if(!Current()){ClearLobbySnapshot();return false;}
            bool started=reader.SubmitRoyalHall(hall,sequence,receipt=>
            {
                if(!Current()||scope!=_lobbySnapshotScope)return;
                _lobby?.ReceiveRoyalHallAttempt(scope,sample,hall,receipt);
                _lobbySnapshotClient=null;reader.Stop();
                _lobbySnapshotTracker.Reset();_lobbySnapshotNext=0;
            },Current);
            if(!started){_lobbySnapshotClient=null;reader.Stop();}
            return started;
        }
        private void ShowLobbySnapshot(LobbyAccountSample sample)
        {
            bool changed=!ReferenceEquals(_shownLobbySnapshot,sample);
            if(Guid.TryParse(_lobbySnapshotAccount,out var actor)&&actor!=Guid.Empty)
            {
                if(changed&&sample!=null)_lobbyArchiveCache.Accept(actor,sample);
                _lobby?.SetRoyalArchive(_lobbyArchiveCache.Read(actor),sample!=null);
            }
            else _lobby?.SetRoyalArchive(null,false);
            if(!changed)return;
            _shownLobbySnapshot=sample;_lobby?.SetAccountSnapshot(sample);
        }

        private void ClearLobbySnapshot()
        {
            if(_lobbySnapshotScope!=Guid.Empty)
            {
                _lobbySnapshotScope=Guid.Empty;
                _lobby?.SetRoyalSessionScope(Guid.Empty);
            }
            _lobby?.SetInlineAccountScope(Guid.Empty);
            _lobbyArchiveCache.Clear();_lobby?.SetRoyalArchive(null,false);
            if(_lobbySnapshotClient==null&&_lobbySnapshotEndpoint.Length==0&&_shownLobbySnapshot==null)return;
            var previous=_lobbySnapshotClient;_lobbySnapshotClient=null;previous?.Stop();
            _lobbySnapshotTracker.Reset();_lobbySnapshotEndpoint=_lobbySnapshotAccount=_lobbySnapshotBearer="";
            _lobbySnapshotNext=0;ShowLobbySnapshot(null);
        }
    }
}

