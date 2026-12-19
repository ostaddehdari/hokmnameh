using System;
using UnityEngine;

namespace Hokmnameh.Unity
{
    public sealed partial class Launcher
    {
        private readonly SocialPlayerReadLease _socialLease=new SocialPlayerReadLease();
        private OnlineClient _socialClient;
        private SocialPlayerQuery _socialRequest;
        private string _socialEndpoint="",_socialAccount="",_socialBearer="";
        private bool _socialAttempted;
        private void SyncSocialPlayer(bool visible)
        {
            var query=_lobby?.ActiveSocialQuery;string endpoint=_onlineUrl.TrimEnd('/');
            if(!visible||query==null||!DevPhoneEndpointGuard.IsLocalDevelopmentUrl(endpoint)||
                !_onlineSession.TryRestore(endpoint,out var actor,out var token,out _)||!Guid.TryParse(actor,out var id)||id==Guid.Empty)
            {
                ClearSocialPlayer();_lobby?.ReceiveSocial(query,null,false);return;
            }
            if(!ReferenceEquals(query,_socialRequest)||endpoint!=_socialEndpoint||actor!=_socialAccount||token!=_socialBearer)
            {
                ClearSocialPlayer();_socialRequest=query;_socialEndpoint=endpoint;_socialAccount=actor;_socialBearer=token;
            }
            if(_socialClient!=null)return;
            double now=Time.realtimeSinceStartupAsDouble;
            if(_socialAttempted){_lobby.ReceiveSocial(query,_socialLease.Current(now),false);return;}
            _socialAttempted=true;_socialLease.Begin(query,now);_lobby.ReceiveSocial(query,null,true);
            var reader=new OnlineClient(this,endpoint,_onlineSession);_socialClient=reader;
            bool Current()=>_socialClient==reader&&LobbyVisible&&ReferenceEquals(_lobby?.ActiveSocialQuery,query)&&
                _onlineUrl.TrimEnd('/')==endpoint&&_onlineSession.TryRestore(endpoint,out var a,out var b,out _)&&a==actor&&b==token;
            if(!reader.ReadSocialPlayer(query,data=>
            {
                if(!Current())return;
                var arrived=Time.realtimeSinceStartupAsDouble;
                _socialLease.Accept(query,data,arrived);
                _socialClient=null;reader.Stop();_lobby.ReceiveSocial(query,_socialLease.Current(arrived),false);
            },Current))
            {_socialClient=null;reader.Stop();_lobby.ReceiveSocial(query,null,false);}
        }
        private bool SubmitSocialPlayer(SocialPlayerCommand command)
        {
            var query=_lobby?.ActiveSocialQuery;
            if(command==null||query==null||!ReferenceEquals(command.Source.Query,query)||
                !ReferenceEquals(command.Source,_socialLease.Current(Time.realtimeSinceStartupAsDouble))||
                _socialClient!=null||!ReferenceEquals(query,_socialRequest)||!LobbyVisible)return false;
            string endpoint=_socialEndpoint,actor=_socialAccount,token=_socialBearer;
            if(!DevPhoneEndpointGuard.IsLocalDevelopmentUrl(endpoint))return false;
            var reader=new OnlineClient(this,endpoint,_onlineSession);_socialClient=reader;
            bool Current()=>_socialClient==reader&&LobbyVisible&&ReferenceEquals(_lobby?.ActiveSocialQuery,query)&&
                _onlineUrl.TrimEnd('/')==endpoint&&_onlineSession.TryRestore(endpoint,out var a,out var b,out _)&&a==actor&&b==token;
            if(!Current()){ClearSocialPlayer();return false;}
            _socialLease.Clear();
            bool started=reader.SendSocialPlayer(command,ok=>
            {
                if(!Current())return;
                _socialClient=null;reader.Stop();_lobby.FinishSocialCommand(query,ok,command.After);
            },Current);
            if(!started){_socialClient=null;reader.Stop();}
            return started;
        }
        private void ClearSocialPlayer()
        {
            var old=_socialClient;_socialClient=null;old?.Stop();_socialLease.Clear();_socialRequest=null;
            _socialEndpoint=_socialAccount=_socialBearer="";_socialAttempted=false;
        }
    }
}
