#nullable disable
#pragma warning disable 0649 // Unity JsonUtility fills public serialized DTO fields.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace Hokmnameh.Unity
{
    // Unity JsonUtility field contract. These are redacted own-account
    // projections, not client-supplied queue, score or policy inputs.
    [Serializable] internal sealed class RankedStatusSample
    {
        public string accountId, serverTime, profileLeagueId;
        public long profileLeagueVersion;
        public RankedQueueSample queue;
        public RankedSeasonSample currentSeason;
        public RankedSeasonSample[] recentSeasons;
        public bool duoEnabled;
        public RankedPartySample party;
        public RankedInviteSample[] invitations;
    }
    [Serializable] internal sealed class RankedQueueSample
    {
        public string state, ticketId, reservationId, enqueuedAt, networkObservedAt;
        public double networkRttMs;
        public int partySize;
        public bool canCancel;
        public RankedReadySample ready;
    }
    [Serializable] internal sealed class RankedReadySample
    {
        public string status, deadline;
        public int revision, readyCount;
        public bool ownAnswered, canAnswer;
    }
    [Serializable] internal sealed class RankedPartySample
    {
        public string partyId, inviteExpires;
        public long version;
        public bool isLeader, hasPartner, invitePending, canInvite, canQueue, canLeave;
    }
    [Serializable] internal sealed class RankedInviteSample
    {
        public string partyId, inviteId, expiresAt;
        public long version;
    }
    [Serializable] internal sealed class RankedSeasonSample
    {
        public string seasonId, startsAt, endsBefore, policyVersion;
        public int cups;
        public long ladderVersion, settledMatches, wins;
        public bool hasCups;
    }

    internal sealed class RankedPlayerStatusTracker
    {
        internal const double FreshnessSeconds = 8;
        private int _generation;
        private Guid _actor;
        private double _sent, _received;
        private DateTimeOffset _lastServerTime;
        private RankedStatusSample _sample;
        internal bool Pending { get; private set; }
        internal string Error { get; private set; }
        internal bool IsCurrent(int generation) => generation == _generation;
        internal int Begin(Guid actor,double sent)
        {
            if(actor!=_actor){Reset();_actor=actor;}
            ++_generation;_sent=sent;Pending=true;Error=null;
            return _generation;
        }
        internal void Reset()
        {
            ++_generation;_actor=Guid.Empty;_sample=null;_lastServerTime=default;_sent=_received=0;Pending=false;Error=null;
        }
        internal void Fail(int generation,string error)
        {
            if(!IsCurrent(generation))return;
            Pending=false;_sample=null;Error=error;
        }
        internal bool Accept(int generation,RankedStatusSample sample,double received)
        {
            if(!IsCurrent(generation))return false;
            if(!Finite(received)||!Finite(_sent)||received<_sent||!Valid(sample,_actor,out var serverTime)||
                serverTime<_lastServerTime)
            {Fail(generation,"Invalid or out-of-order ranked status");return false;}
            Pending=false;_sample=sample;_received=received;_lastServerTime=serverTime;Error=null;return true;
        }
        internal RankedStatusSample Current(double now)
        {
            // Include the full request duration in the freshness bound so a
            // slow response cannot grant fresh commands/skew the Ready timer.
            if(_sample==null||Pending||!Finite(now)||now<_received||now-_sent>FreshnessSeconds)return null;
            return _sample;
        }
        internal bool InviteActive(RankedInviteSample invite,double now)
        {
            if(Current(now)==null||invite==null||!Time(invite.expiresAt,out var ends))return false;
            return (ends-_lastServerTime).TotalSeconds>now-_sent;
        }
        internal double? LastRoundTripMilliseconds(double now)=>Current(now)!=null?(_received-_sent)*1000:(double?)null;
        internal RankedLobbyPresentation.QueueView Queue(double now)
        {
            var s=Current(now);
            if(s==null)return RankedLobbyPresentation.Queue(null,default,0,false,false,false);
            return RankedLobbyPresentation.Queue(Time(s.queue.enqueuedAt,out var joined)?joined:(DateTimeOffset?)null,
                _lastServerTime,now-_received,true,false,s.queue.canCancel);
        }
        internal RankedLobbyPresentation.ReadyView Ready(double now)
        {
            var s=Current(now);var r=s?.queue?.ready;
            if(r==null||!Enum.TryParse(r.status,false,out RankedLobbyPresentation.ReadyState state)||!Time(r.deadline,out var deadline))
                return RankedLobbyPresentation.Ready(RankedLobbyPresentation.ReadyState.Unavailable,0,default,default,0,false,false,false);
            // Count displayed from the server; no local auto-expiry or fake
            // Ready answers. Full RTT is a conservative local disable cutoff.
            return RankedLobbyPresentation.Ready(state,r.readyCount,deadline,_lastServerTime,now-_sent,true,r.ownAnswered,r.canAnswer);
        }

        internal static string LeagueLabel(string id)
        {
            if(string.IsNullOrWhiteSpace(id)||id.Length>64)return "Unavailable";
            switch(id.ToLowerInvariant())
            {
                case "bronze":return "Bronze";case "silver":return "Silver";case "gold":return "Gold";
                case "diamond":return "Diamond";case "master":return "Master";case "legend":return "Legend";
                default:return "Unavailable";
            }
        }
        private static bool Valid(RankedStatusSample s,Guid actor,out DateTimeOffset time)
        {
            time=default;
            if(s==null||actor==Guid.Empty||!Guid.TryParse(s.accountId,out var returned)||returned!=actor||
                !Time(s.serverTime,out time)||s.queue==null||s.recentSeasons==null||s.recentSeasons.Length>4)return false;
            var q=s.queue;
            bool idle=q.state=="idle",queued=q.state=="queued",reserved=q.state=="reserved";
            if(!idle&&!queued&&!reserved&&q.state!="prepared_no_start"&&q.state!="return_pending"&&q.state!="started")return false;
            if(idle)
            {
                if(!string.IsNullOrEmpty(q.ticketId)||!string.IsNullOrEmpty(q.reservationId)||q.partySize!=0||q.canCancel||q.ready!=null)return false;
            }
            else
            {
                if(!Guid.TryParse(q.ticketId,out var ticket)||ticket==Guid.Empty||q.partySize<1||q.partySize>2||
                    !Time(q.enqueuedAt,out _)||q.canCancel!=queued)return false;
                if(queued)
                {if(!string.IsNullOrEmpty(q.reservationId)||q.ready!=null)return false;}
                else
                {
                    if(!Guid.TryParse(q.reservationId,out var reservation)||reservation==Guid.Empty||q.ready==null)return false;
                    var r=q.ready;
                    if(r.revision<0||r.revision>5||r.readyCount<0||r.readyCount>4||!Time(r.deadline,out var deadline)||
                        !Enum.TryParse(r.status,false,out RankedLobbyPresentation.ReadyState state)||(state!=RankedLobbyPresentation.ReadyState.Pending&&state!=RankedLobbyPresentation.ReadyState.AllReady&&state!=RankedLobbyPresentation.ReadyState.Declined&&state!=RankedLobbyPresentation.ReadyState.Expired)||
                        (state==RankedLobbyPresentation.ReadyState.AllReady&&r.readyCount!=4)||
                        ((state==RankedLobbyPresentation.ReadyState.Pending||state==RankedLobbyPresentation.ReadyState.Declined)&&r.readyCount==4)||
                        r.canAnswer&&(!reserved||r.ownAnswered||state!=RankedLobbyPresentation.ReadyState.Pending||deadline<=time))
                        return false;
                }
                if(!Time(q.networkObservedAt,out _)||!Finite(q.networkRttMs)||q.networkRttMs>10000)return false;
            }
            if(s.invitations==null||s.invitations.Length>5||(!s.duoEnabled&&(s.party!=null||s.invitations.Length>0)))return false;
            if(s.party!=null)
            {
                var p=s.party;
                if(!Guid.TryParse(p.partyId,out var id)||id==Guid.Empty||p.version<1||
                    (p.invitePending&&(!Time(p.inviteExpires,out var expiry)||expiry<=time||p.hasPartner))||
                    (p.canInvite&&(!idle||!p.isLeader||p.hasPartner||p.invitePending))||
                    (p.canQueue&&(!idle||!p.isLeader||!p.hasPartner))||
                    (p.canLeave&&!idle&&!queued)||s.invitations.Length>0)return false;
            }
            var inviteIds=new HashSet<Guid>();
            foreach(var invite in s.invitations)
                if(!idle||invite==null||!Guid.TryParse(invite.partyId,out var pid)||pid==Guid.Empty||
                    !Guid.TryParse(invite.inviteId,out var iid)||iid==Guid.Empty||!inviteIds.Add(iid)||invite.version<1||
                    !Time(invite.expiresAt,out var expires)||expires<=time)return false;
            var seen=new HashSet<string>(StringComparer.Ordinal);
            if(s.currentSeason!=null&&(!Season(s.currentSeason,time,true)||!seen.Add(s.currentSeason.seasonId)))return false;
            foreach(var season in s.recentSeasons)
                if(!Season(season,time,false)||!seen.Add(season.seasonId))return false;
            return true;
        }
        private static bool Season(RankedSeasonSample s,DateTimeOffset now,bool current)
        {
            if(s==null||string.IsNullOrWhiteSpace(s.policyVersion)||s.policyVersion.Length>128||
                !Time(s.startsAt,out var starts)||!Time(s.endsBefore,out var ends)||starts.Day!=1||starts.Hour!=0||starts.Minute!=0||
                starts.Year>=9999||starts.Second!=0||starts.Ticks%TimeSpan.TicksPerSecond!=0||(starts.Month-1)%3!=0||ends!=starts.AddMonths(3))return false;
            string id=starts.Year.ToString("0000",CultureInfo.InvariantCulture)+"-Q"+((starts.Month-1)/3+1).ToString(CultureInfo.InvariantCulture);
            return s.seasonId==id&&(current?starts<=now&&now<ends:ends<=now&&s.hasCups)&&
                (s.hasCups?s.cups>=0&&s.ladderVersion>0:s.cups==0&&s.ladderVersion==0)&&s.settledMatches>=0&&s.wins>=0&&s.wins<=s.settledMatches;
        }
        private static bool Finite(double value)=>!double.IsNaN(value)&&!double.IsInfinity(value)&&value>=0;
        private static bool Time(string text,out DateTimeOffset time)=>DateTimeOffset.TryParse(text,CultureInfo.InvariantCulture,
            DateTimeStyles.None,out time)&&time!=default&&time.Offset==TimeSpan.Zero;
    }
}
