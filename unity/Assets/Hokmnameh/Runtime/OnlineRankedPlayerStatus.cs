#nullable disable
#pragma warning disable 0649
using System;
using System.Globalization;
using UnityEngine;

namespace Hokmnameh.Unity
{
    [Serializable] internal sealed class RankedTicketCommand { public string ticketId; }
    [Serializable] internal sealed class RankedReadyCommand { public string receiptId,decision;public int expectedRevision; }
    [Serializable] internal sealed class RankedPartyCreateCommand { public string partyId; }
    [Serializable] internal sealed class RankedPartyInviteCommand
    { public long expectedVersion;public string operation,invitee,inviteId; }
    [Serializable] internal sealed class RankedPartyAnswerCommand
    { public long expectedVersion;public string operation,inviteId; }
    [Serializable] internal sealed class RankedPartyLeaveCommand { public long expectedVersion;public string operation; }
    [Serializable] internal sealed class RankedDuoQueueCommand { public long expectedVersion;public string ticketId; }

    public sealed partial class OnlineClient
    {
        private const string RankedPilotPath="/api/v1/ranked/pilot";
        private readonly RankedPlayerStatusTracker _rankedStatus=new RankedPlayerStatusTracker();
        private double _rankedLastRefresh=-100;
        private bool _rankedPanelOpen,_rankedCommandPending;
        private int _rankedCommandGeneration;
        private string _rankedCommandNotice,_rankedStatusBearer,_rankedStatusAccount;
        private Guid _rankedJoinTicket,_rankedCreateParty,_rankedReadyReceipt;
        private string _rankedReadyBinding;
        internal bool RankedPanelOpen=>_rankedPanelOpen&&!_stopped&&!HasRoom&&Profile!=null&&Profile.accountId==_accountId;
        internal bool RankedPending=>_rankedStatus.Pending||_rankedCommandPending;
        internal string RankedNotice=>_rankedCommandNotice??_rankedStatus.Error;
        private static double RankedNow=>Time.realtimeSinceStartupAsDouble;
        // All mutations are explicitly restricted to the existing local
        // Development pilot, not the default staging/production service.
        internal bool RankedLocalCommands=>DevPhoneEndpointGuard.IsLocalDevelopmentUrl(_baseUrl);
        internal RankedStatusSample RankedSample=>RankedPanelOpen&&_rankedStatusBearer==_token&&_rankedStatusAccount==_accountId?
            _rankedStatus.Current(RankedNow):null;
        internal RankedLobbyPresentation.QueueView RankedQueue=>_rankedStatus.Queue(RankedNow);
        internal RankedLobbyPresentation.ReadyView RankedReady=>_rankedStatus.Ready(RankedNow);
        internal double? RankedStatusLatencyMs=>_rankedStatus.LastRoundTripMilliseconds(RankedNow);
        internal bool RankedInviteActive(RankedInviteSample invite)=>_rankedStatus.InviteActive(invite,RankedNow);
        internal void ToggleRankedPlayerStatus()
        {
            if(_rankedPanelOpen){CloseRankedPlayerStatus();return;}
            if(_stopped||HasRoom||Profile==null||string.IsNullOrEmpty(_token))return;
            _rankedPanelOpen=true;_rankedLastRefresh=-100;_rankedCommandNotice=null;RefreshRankedPlayerStatus();
        }
        private void CloseRankedPlayerStatus()
        {
            _rankedPanelOpen=false;_rankedCommandPending=false;++_rankedCommandGeneration;
            _rankedStatus.Reset();_rankedStatusBearer=_rankedStatusAccount=null;
            _rankedJoinTicket=_rankedCreateParty=_rankedReadyReceipt=Guid.Empty;_rankedReadyBinding=null;
            _rankedCommandNotice=null;
        }
        internal void PumpRankedPlayerStatus()
        {
            if(!RankedPanelOpen||RankedPending)return;
            if(RankedNow-_rankedLastRefresh>=3)RefreshRankedPlayerStatus();
        }
        internal void RefreshRankedPlayerStatus()
        {
            if(!RankedPanelOpen||RankedPending||!Guid.TryParse(_accountId,out var actor)||actor==Guid.Empty)return;
            string bearer=_token,account=_accountId;
            _rankedStatusBearer=bearer;_rankedStatusAccount=account;
            int generation=_rankedStatus.Begin(actor,RankedNow);_rankedLastRefresh=RankedNow;
            bool Current()=>RankedPanelOpen&&_token==bearer&&_accountId==account&&_rankedStatus.IsCurrent(generation);
            string error="Ranked status unavailable. Retry.";
            _runner.StartCoroutine(Request("GET",RankedPilotPath+"/status",null,data=>
            {
                var sample=JsonUtility.FromJson<RankedStatusSample>(data);
                if(!_rankedStatus.Accept(generation,sample,RankedNow))return;
                if(sample.queue.state!="idle")_rankedJoinTicket=Guid.Empty;
                if(sample.party!=null)_rankedCreateParty=Guid.Empty;
            },onFailure:()=>_rankedStatus.Fail(generation,error),quiet:true,isCurrent:Current,
                onUnauthorized:()=>error="Sign-in expired. Please recover your online account.",
                onHttpFailure:code=>{if(code==404)error="Ranked pilot is not enabled on this server.";else if(code==429)error="Too many requests. Refresh shortly.";}));
        }
        private bool CanRankedCommand=>RankedLocalCommands&&RankedSample!=null&&!RankedPending;
        private void RankedCommand(string method,string suffix,string body)
        {
            if(!CanRankedCommand)return;
            string bearer=_token,account=_accountId;int gen=++_rankedCommandGeneration;
            _rankedCommandPending=true;_rankedCommandNotice="Submitting to server...";
            bool Current()=>RankedPanelOpen&&_token==bearer&&_accountId==account&&gen==_rankedCommandGeneration;
            void End(string message)
            {
                if(!Current())return;
                _rankedCommandPending=false;_rankedCommandNotice=message;
                _rankedStatus.Reset();RefreshRankedPlayerStatus();
            }
            string error="Command not confirmed. Status will be refreshed.";
            _runner.StartCoroutine(Request(method,RankedPilotPath+suffix,body,_=>End("Server confirmed. Refreshing status."),
                onFailure:()=>End(error),quiet:true,isCurrent:Current,
                onUnauthorized:()=>error="Sign-in expired; command not confirmed.",
                onHttpFailure:code=>
                {
                    if(code==404)error="Invitation, ticket or Ready state is no longer available.";
                    else if(code==409)error="Another action or active reservation changed this status. Refreshing.";
                    else if(code==422)error="Server rejected eligibility or network quality. No queue admission.";
                    else if(code==429)error="Too many requests. Retry after refresh.";
                }));
        }
        internal void RankedJoinSolo()
        {
            var s=RankedSample;if(!CanRankedCommand||s.queue.state!="idle"||s.party!=null)return;
            if(_rankedJoinTicket==Guid.Empty)_rankedJoinTicket=Guid.NewGuid();
            RankedCommand("POST","/solo",JsonUtility.ToJson(new RankedTicketCommand{ticketId=_rankedJoinTicket.ToString("D")}));
        }
        internal void RankedCancel()
        {
            var s=RankedSample;if(!CanRankedCommand||!RankedQueue.CanCancel||!Guid.TryParse(s.queue.ticketId,out var ticket))return;
            RankedCommand("DELETE","/tickets/"+ticket.ToString("D"),null);
        }
        internal void RankedAnswerReady(bool accept)
        {
            var s=RankedSample;if(!CanRankedCommand||!RankedReady.CanAnswer||!Guid.TryParse(s.queue.reservationId,out var id))return;
            string decision=accept?"ready":"decline",binding=id.ToString("D")+":"+s.queue.ready.revision+":"+decision;
            if(binding!=_rankedReadyBinding){_rankedReadyBinding=binding;_rankedReadyReceipt=Guid.NewGuid();}
            RankedCommand("POST","/ready/"+id.ToString("D"),JsonUtility.ToJson(new RankedReadyCommand{
                receiptId=_rankedReadyReceipt.ToString("D"),expectedRevision=s.queue.ready.revision,decision=decision}));
        }
        internal void RankedCreateDuo()
        {
            var s=RankedSample;if(!CanRankedCommand||!s.duoEnabled||s.party!=null||s.queue.state!="idle")return;
            if(_rankedCreateParty==Guid.Empty)_rankedCreateParty=Guid.NewGuid();
            RankedCommand("POST","/party",JsonUtility.ToJson(new RankedPartyCreateCommand{partyId=_rankedCreateParty.ToString("D")}));
        }
        internal void RankedInvite(string target)
        {
            var p=RankedSample?.party;
            if(!CanRankedCommand||p==null||!p.canInvite||!Guid.TryParse(target,out var peer)||peer==Guid.Empty||
                !Guid.TryParse(_accountId,out var own)||own==peer||!Guid.TryParse(p.partyId,out var id))return;
            RankedCommand("POST","/party/"+id.ToString("D")+"/change",JsonUtility.ToJson(new RankedPartyInviteCommand{
                expectedVersion=p.version,operation="invite",invitee=peer.ToString("D"),inviteId=Guid.NewGuid().ToString("D")}));
        }
        internal void RankedAnswerInvite(string inviteId,bool accept)
        {
            var s=RankedSample;if(!CanRankedCommand||!s.duoEnabled||s.queue.state!="idle"||s.party!=null)return;
            foreach(var invite in s.invitations)
            {
                if(invite.inviteId!=inviteId||!Guid.TryParse(invite.partyId,out var id)||!Guid.TryParse(invite.inviteId,out var receipt))continue;
                if(!RankedInviteActive(invite))return;
                // The server independently verifies actual invite expiry, actor and version.
                RankedCommand("POST","/party/"+id.ToString("D")+"/change",JsonUtility.ToJson(new RankedPartyAnswerCommand{
                    expectedVersion=invite.version,operation=accept?"accept":"decline",inviteId=receipt.ToString("D")}));
                return;
            }
        }
        internal void RankedLeaveDuo()
        {
            var p=RankedSample?.party;if(!CanRankedCommand||p==null||!p.canLeave||!Guid.TryParse(p.partyId,out var id))return;
            RankedCommand("POST","/party/"+id.ToString("D")+"/change",
                JsonUtility.ToJson(new RankedPartyLeaveCommand{expectedVersion=p.version,operation="leave"}));
        }
        internal void RankedQueueDuo()
        {
            var p=RankedSample?.party;if(!CanRankedCommand||p==null||!p.canQueue||!Guid.TryParse(p.partyId,out var id))return;
            if(_rankedJoinTicket==Guid.Empty)_rankedJoinTicket=Guid.NewGuid();
            RankedCommand("POST","/party/"+id.ToString("D")+"/queue",JsonUtility.ToJson(new RankedDuoQueueCommand{
                expectedVersion=p.version,ticketId=_rankedJoinTicket.ToString("D")}));
        }
    }
}
