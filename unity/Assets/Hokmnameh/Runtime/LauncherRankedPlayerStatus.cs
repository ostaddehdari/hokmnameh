#nullable disable
using System;
using System.Globalization;
using UnityEngine;

namespace Hokmnameh.Unity
{
    public sealed partial class Launcher
    {
        private string _rankedInviteTarget="";
        private void DrawRankedPlayerStatus()
        {
            if(_online==null||_online.HasRoom||_online.Profile==null)return;
            if(GUILayout.Button(_online.RankedPanelOpen?"Hide ranked account":"View ranked account",GUILayout.Height(44)))
            { _rankedInviteTarget="";_online.ToggleRankedPlayerStatus(); }
            if(!_online.RankedPanelOpen)return;
            if(Event.current.type==EventType.Layout)_online.PumpRankedPlayerStatus();
            GUILayout.BeginVertical("box");
            GUILayout.Label("Ranked • account status",_body);
            if(!string.IsNullOrEmpty(_online.RankedNotice))GUILayout.Label(_online.RankedNotice,_body);
            if(_online.RankedSample is not { } status)
            {
                GUILayout.Label(_online.RankedPending?"Refreshing from server...":"No current server status. Actions paused.",_body);
                bool enabled=GUI.enabled;GUI.enabled=enabled&&!_online.RankedPending;
                if(GUILayout.Button("Refresh",GUILayout.Height(40)))_online.RefreshRankedPlayerStatus();
                GUI.enabled=enabled;GUILayout.EndVertical();return;
            }
            if(_online.RankedStatusLatencyMs is double latency)
                GUILayout.Label("Status response: "+Math.Ceiling(latency).ToString("0",CultureInfo.InvariantCulture)+" ms",_body);
            GUILayout.Label("Profile league: "+RankedPlayerStatusTracker.LeagueLabel(status.profileLeagueId),_body);
            var season=status.currentSeason;
            if(season==null)GUILayout.Label("No published current-season record",_body);
            else
            {
                GUILayout.Label("Season "+season.seasonId+" • Cups: "+(season.hasCups?season.cups.ToString(CultureInfo.InvariantCulture):"unavailable"),_body);
                GUILayout.Label("Settled matches: "+season.settledMatches+" • Wins: "+season.wins,_body);
            }
            foreach(var old in status.recentSeasons)
                GUILayout.Label(old.seasonId+" • "+old.cups+" cups • "+old.wins+"/"+old.settledMatches+" wins",_body);
            var q=status.queue;
            if(q.state=="idle")GUILayout.Label("Queue: not waiting",_body);
            else
            {
                GUILayout.Label((q.partySize==2?"Duo":"Solo")+" • "+RankedQueueLabel(q.state),_body);
                if(_online.RankedQueue.WaitedSeconds is int waited)GUILayout.Label("Queue elapsed: "+waited+" s",_body);
                else GUILayout.Label("Queue elapsed: unknown",_body);
                GUILayout.Label("Admission network sample: "+Math.Ceiling(q.networkRttMs).ToString("0",CultureInfo.InvariantCulture)+" ms (historical)",_body);
            }
            var ready=_online.RankedReady;
            if(ready.ReadyCount is int count)
            {
                GUILayout.Label("Ready: "+count+"/4 • "+ready.State,_body);
                if(ready.SecondsRemaining is int seconds)GUILayout.Label("Ready response remaining: "+seconds+" s",_body);
                if(q.ready.ownAnswered)GUILayout.Label("Your answer is recorded.",_body);
                if(ready.State==RankedLobbyPresentation.ReadyState.Pending&&ready.SecondsRemaining==0)
                    GUILayout.Label("Awaiting server decision. Late answers disabled.",_body);
            }
            if(q.state=="started")GUILayout.Label("Server confirms start. Ranked gameplay client handoff is separate.",_body);
            bool prior=GUI.enabled;GUI.enabled=prior&&!_online.RankedPending&&_online.RankedLocalCommands;
            if(!_online.RankedLocalCommands)GUILayout.Label("Read-only here. Ranked commands require the local test pilot.",_body);
            if(q.state=="idle"&&status.party==null)
            {
                if(GUILayout.Button("Join Solo (free)",GUILayout.Height(44)))_online.RankedJoinSolo();
                if(status.duoEnabled&&GUILayout.Button("Create Duo party",GUILayout.Height(44)))_online.RankedCreateDuo();
            }
            if(status.duoEnabled)
            {
                if(status.party is { } party)
                {
                    GUILayout.Label(party.hasPartner?"Duo • both members accepted":party.invitePending?"Duo • waiting for invitation answer":"Duo • partner required",_body);
                    if(party.canInvite)
                    {
                        GUILayout.Label("Partner account ID",_body);
                        _rankedInviteTarget=GUILayout.TextField(_rankedInviteTarget,64,GUILayout.Height(44));
                        bool canInvite=GUI.enabled;GUI.enabled=canInvite&&Guid.TryParse(_rankedInviteTarget,out _);
                        if(GUILayout.Button("Invite partner",GUILayout.Height(44)))_online.RankedInvite(_rankedInviteTarget);
                        GUI.enabled=canInvite;
                    }
                    if(party.canQueue&&GUILayout.Button("Queue intact Duo (free)",GUILayout.Height(44)))_online.RankedQueueDuo();
                    if(party.canLeave&&GUILayout.Button("Leave Duo (cancel unreserved ticket)",GUILayout.Height(44)))
                        _online.RankedLeaveDuo();
                }
                foreach(var invite in status.invitations)
                {
                    GUILayout.Label("Duo invitation • "+invite.partyId.Substring(0,8),_body);
                    bool inviteEnabled=GUI.enabled;GUI.enabled=inviteEnabled&&_online.RankedInviteActive(invite);
                    GUILayout.BeginHorizontal();
                    if(GUILayout.Button("Accept",GUILayout.Height(44)))_online.RankedAnswerInvite(invite.inviteId,true);
                    if(GUILayout.Button("Decline",GUILayout.Height(44)))_online.RankedAnswerInvite(invite.inviteId,false);
                    GUILayout.EndHorizontal();GUI.enabled=inviteEnabled;
                }
                // Own account ID, not a bearer or secret. Explicit user action only.
                if(GUILayout.Button("Copy my account ID for Duo invitation",GUILayout.Height(40)))GUIUtility.systemCopyBuffer=status.accountId;
            }
            if(_online.RankedQueue.CanCancel&&GUILayout.Button("Cancel queue (before Ready, no fee)",GUILayout.Height(44)))_online.RankedCancel();
            if(ready.CanAnswer)
            {
                GUILayout.BeginHorizontal();
                if(GUILayout.Button("Ready",GUILayout.Height(44)))_online.RankedAnswerReady(true);
                if(GUILayout.Button("Decline",GUILayout.Height(44)))_online.RankedAnswerReady(false);
                GUILayout.EndHorizontal();
            }
            GUI.enabled=prior&&!_online.RankedPending;
            if(GUILayout.Button("Refresh ranked status",GUILayout.Height(40)))_online.RefreshRankedPlayerStatus();
            GUI.enabled=prior;GUILayout.EndVertical();
        }
        private static string RankedQueueLabel(string state)
        {
            switch(state)
            {
                case "queued":return "Waiting in queue";
                case "reserved":return "Ready reservation";
                case "prepared_no_start":return "Prepared, not started";
                case "return_pending":return "Waiting for safe queue return";
                case "started":return "Match started";
                default:return "Unavailable";
            }
        }
    }
}
