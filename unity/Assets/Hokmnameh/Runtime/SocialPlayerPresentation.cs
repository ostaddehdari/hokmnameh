#nullable disable
#pragma warning disable 0649
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace Hokmnameh.Unity
{
    internal enum SocialPlayerPage { Friends, Clubs, Rankings, Relationship, Club, ClubConsent }
    // Immutable allowlisted route, no arbitrary URL, region or account ID.
    internal sealed class SocialPlayerQuery
    {
        internal readonly SocialPlayerPage Page;
        internal readonly SocialLeaderboardPresentation.Scope Scope;
        internal readonly SocialLeaderboardPresentation.Metric Metric;
        internal readonly string Key;
        internal const int PageLimit=25;
        private SocialPlayerQuery(SocialPlayerPage page,SocialLeaderboardPresentation.Scope scope,SocialLeaderboardPresentation.Metric metric,string key)
        {Page=page;Scope=scope;Metric=metric;Key=key;}
        internal static SocialPlayerQuery List(SocialPlayerPage page,string after=null)
            =>(page==SocialPlayerPage.Friends||page==SocialPlayerPage.Clubs)&&(after==null||SocialPlayerData.Alias(after))
                ?new SocialPlayerQuery(page,0,0,after):null;
        internal static SocialPlayerQuery Rankings(SocialLeaderboardPresentation.Scope scope,SocialLeaderboardPresentation.Metric metric)
            =>Enum.IsDefined(typeof(SocialLeaderboardPresentation.Scope),scope)&&Enum.IsDefined(typeof(SocialLeaderboardPresentation.Metric),metric)
                ?new SocialPlayerQuery(SocialPlayerPage.Rankings,scope,metric,null):null;
        internal static SocialPlayerQuery Detail(SocialPlayerPage page,string alias)
            =>(page==SocialPlayerPage.Relationship||page==SocialPlayerPage.Club)&&SocialPlayerData.Alias(alias)
                ?new SocialPlayerQuery(page,0,0,alias):null;
        internal static SocialPlayerQuery Consent()=>new SocialPlayerQuery(SocialPlayerPage.ClubConsent,0,0,null);
        internal string ScopeCode=>Scope==SocialLeaderboardPresentation.Scope.Country?"country":Scope==SocialLeaderboardPresentation.Scope.Province?"province":"city";
        internal string MetricCode=>Metric==SocialLeaderboardPresentation.Metric.Cups?"cups":Metric==SocialLeaderboardPresentation.Metric.Wins?"wins":"winRate";
        internal string Path
        {
            get
            {
                const string root="/api/v1/social";
                switch(Page)
                {
                    case SocialPlayerPage.Friends:return root+"/relationships?limit=25"+(Key==null?"":"&after="+Key);
                    case SocialPlayerPage.Clubs:return root+"/clubs?limit=25"+(Key==null?"":"&after="+Key);
                    case SocialPlayerPage.Relationship:return root+"/relationships/"+Key;
                    case SocialPlayerPage.Club:return root+"/clubs/"+Key;
                    case SocialPlayerPage.ClubConsent:return root+"/clubs/consent";
                    default:return root+"/leaderboard?scope="+ScopeCode+"&metric="+MetricCode;
                }
            }
        }
        internal SocialPlayerQuery Again()=>new SocialPlayerQuery(Page,Scope,Metric,Key);
    }
    [Serializable] internal sealed class SocialRelationshipRow
    {
        public string publicProfileId,connection;
        public long version;
        public bool blockedByMe;
        internal bool Valid(bool detail=false)=>SocialPlayerData.Alias(publicProfileId)&&version>=0&&
            (blockedByMe?connection=="none"&&version>0:
             connection=="friends"||connection=="incoming"||connection=="outgoing"?version>0:detail&&connection=="none");
    }
    [Serializable] internal sealed class SocialClubRow
    {
        public string clubId,name,role,invitationId,invitationExpiresBefore;
        public long version;
        internal bool Valid()=>SocialPlayerData.Alias(clubId)&&SocialPlayerData.SafeLabel(name,80)&&version>0&&
            (role=="leader"||role=="member"?string.IsNullOrEmpty(invitationId)&&string.IsNullOrEmpty(invitationExpiresBefore):
            role=="invitee"&&SocialPlayerData.Alias(invitationId)&&SocialPlayerData.UtcTime(invitationExpiresBefore));
    }
    [Serializable] internal sealed class SocialMemberRow
    {
        public string publicProfileId,role;
        internal bool Valid()=>SocialPlayerData.Alias(publicProfileId)&&(role=="leader"||role=="member");
    }
    [Serializable] internal sealed class SocialInviteRow
    {
        public string publicProfileId,invitationId,expiresBefore;
        internal bool Valid()=>SocialPlayerData.Alias(publicProfileId)&&SocialPlayerData.Alias(invitationId)&&SocialPlayerData.UtcTime(expiresBefore);
    }
    [Serializable] internal sealed class SocialClubDetail
    {
        public string clubId,name,role,invitationId,invitationExpiresBefore;
        public long version;
        public SocialMemberRow[] members;
        public SocialInviteRow[] invitations;
        internal bool Valid()=>new SocialClubRow{clubId=clubId,name=name,role=role,invitationId=invitationId,
            invitationExpiresBefore=invitationExpiresBefore,version=version}.Valid()&&members!=null&&invitations!=null&&
            members.Length<=100&&invitations.Length<=100&&members.All(x=>x!=null&&x.Valid())&&
            invitations.All(x=>x!=null&&x.Valid())&&SocialPlayerData.Unique(members.Select(x=>x.publicProfileId))&&
            SocialPlayerData.Unique(invitations.Select(x=>x.invitationId))&&
            (role!="invitee"||members.Length==0)&&(role=="leader"||invitations.Length==0);
    }
    [Serializable] internal sealed class SocialRankingRow
    {
        public int rank,cups,wins,played;
        public string publicProfileId,nickname,avatarId;
        public bool hasMetrics,hasWinPercent;
        public double displayWinPercent;
        internal bool Valid()=>hasMetrics&&SocialPlayerData.Alias(publicProfileId)&&SocialPlayerData.SafeLabel(nickname,64)&&
            SocialPlayerData.SafeLabel(avatarId,128)&&rank>0&&cups>=0&&wins>=0&&played>=wins&&
            (played==0?!hasWinPercent&&displayWinPercent==0:hasWinPercent&&!double.IsNaN(displayWinPercent)&&!double.IsInfinity(displayWinPercent)&&
             displayWinPercent>=0&&displayWinPercent<=100&&Math.Abs(displayWinPercent-100d*wins/played)<.0001d);
        internal SocialLeaderboardPresentation.Row Format(bool fa)=>SocialLeaderboardPresentation.ForRow(Valid(),rank,cups,wins,played,
            hasWinPercent?(decimal?)displayWinPercent:null,fa);
        internal decimal Score(SocialLeaderboardPresentation.Metric metric)=>metric==SocialLeaderboardPresentation.Metric.Cups?cups:
            metric==SocialLeaderboardPresentation.Metric.Wins?wins:played==0?0m:100m*wins/played;
    }
    [Serializable] internal sealed class SocialRankingPage
    {
        public int schemaVersion,total,validForMs;
        public string seasonId,scope,metric;
        public bool truncated;
        public SocialRankingRow[] rows;
        internal bool Valid(SocialPlayerQuery query)
        {
            if(schemaVersion!=1||scope!=query.ScopeCode||metric!=query.MetricCode||!SocialPlayerData.SafeLabel(seasonId,32)||
                validForMs<=0||validForMs>30000||total<0||total>10000||rows==null||rows.Length!=Math.Min(total,100)||
                truncated!=(total>100)||!rows.All(x=>x!=null&&x.Valid())||!SocialPlayerData.Unique(rows.Select(x=>x.publicProfileId)))return false;
            for(int i=0;i<rows.Length;i++)
            {
                if(query.Metric==SocialLeaderboardPresentation.Metric.WinRate&&!rows[i].hasWinPercent)return false;
                decimal value=rows[i].Score(query.Metric);
                if(i==0){if(rows[i].rank!=1)return false;}
                else
                {
                    decimal preceding=rows[i-1].Score(query.Metric);
                    if(value>preceding||rows[i].rank!=(value==preceding?rows[i-1].rank:i+1))return false;
                }
            }
            return true;
        }
    }
    [Serializable] internal sealed class SocialConsentSample { public bool known,enabled; }
    [Serializable] internal sealed class SocialRelationshipList { public SocialRelationshipRow[] items; }
    [Serializable] internal sealed class SocialClubList { public SocialClubRow[] items; }

    internal sealed class SocialPlayerData
    {
        internal readonly SocialPlayerQuery Query;
        internal SocialRelationshipRow[] Friends;
        internal SocialClubRow[] Clubs;
        internal SocialRelationshipRow Relationship;
        internal SocialClubDetail Club;
        internal SocialRankingPage Board;
        internal SocialConsentSample Consent;
        internal double Lifetime=>Board==null?20d:Math.Min(20d,Board.validForMs/1000d);
        internal SocialPlayerData(SocialPlayerQuery q){Query=q;}
        internal static bool Alias(string value)=>value!=null&&Guid.TryParseExact(value,"D",out var id)&&id!=Guid.Empty;
        internal static bool UtcTime(string value)=>value!=null&&DateTimeOffset.TryParse(value,System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None,out var t)&&t.Offset==TimeSpan.Zero;
        internal static bool SafeLabel(string value,int limit)=>DisplayLabelPolicy.IsSafe(value,limit);
        internal static bool Unique(IEnumerable<string> keys)=>keys.Distinct(StringComparer.OrdinalIgnoreCase).Count()==keys.Count();
        internal static string ShortAlias(string value)=>Alias(value)?value.Substring(0,8):"—";
        internal static SocialPlayerData Parse(SocialPlayerQuery q,string json)
        {
            if(q==null||!RealtimeEnvelope.TrySocialProjectionJson(json,q.Page))return null;
            var data=new SocialPlayerData(q);
            try
            {
                switch(q.Page)
                {
                    case SocialPlayerPage.Friends:
                        var f=JsonUtility.FromJson<SocialRelationshipList>("{\"items\":"+json+"}")?.items;
                        if(f==null||f.Length>SocialPlayerQuery.PageLimit||!f.All(x=>x!=null&&x.Valid())||!Unique(f.Select(x=>x.publicProfileId)))return null;
                        data.Friends=f;break;
                    case SocialPlayerPage.Clubs:
                        var c=JsonUtility.FromJson<SocialClubList>("{\"items\":"+json+"}")?.items;
                        if(c==null||c.Length>SocialPlayerQuery.PageLimit||!c.All(x=>x!=null&&x.Valid())||!Unique(c.Select(x=>x.clubId)))return null;
                        data.Clubs=c;break;
                    case SocialPlayerPage.Relationship:
                        data.Relationship=JsonUtility.FromJson<SocialRelationshipRow>(json);
                        if(data.Relationship?.Valid(true)!=true||!Same(data.Relationship.publicProfileId,q.Key))return null;break;
                    case SocialPlayerPage.Club:
                        data.Club=JsonUtility.FromJson<SocialClubDetail>(json);
                        if(data.Club?.Valid()!=true||!Same(data.Club.clubId,q.Key))return null;break;
                    case SocialPlayerPage.ClubConsent:
                        data.Consent=JsonUtility.FromJson<SocialConsentSample>(json);
                        if(data.Consent?.known!=true)return null;break;
                    case SocialPlayerPage.Rankings:
                        data.Board=JsonUtility.FromJson<SocialRankingPage>(json);
                        if(data.Board?.Valid(q)!=true)return null;break;
                    default:return null;
                }
                return data;
            }
            catch(ArgumentException){return null;}
        }
        internal static bool Same(string first,string second)=>string.Equals(first,second,StringComparison.OrdinalIgnoreCase);
    }

    // Monotonic lease tied to the exact request object; never treat missing,
    // stale, closed overlay, actor switch or a late reply as an empty board.
    internal sealed class SocialPlayerReadLease
    {
        private SocialPlayerQuery _query;
        private double _started,_lastClock;
        private SocialPlayerData _value;
        internal void Begin(SocialPlayerQuery query,double now)
        {_query=Finite(now)&&now>=0?query:null;_started=_lastClock=now;_value=null;}
        private static bool Finite(double value)=>!double.IsNaN(value)&&!double.IsInfinity(value);
        // A clock failure or expired value ends the lease permanently; an older
        // monotonic-looking timestamp cannot resurrect a social command source.
        private bool Observe(double now)
        {
            if(_query==null)return false;
            if(!Finite(now)||now<_lastClock){Clear();return false;}
            _lastClock=now;return true;
        }
        internal bool Accept(SocialPlayerQuery q,SocialPlayerData data,double now)
        {
            if(q==null||!ReferenceEquals(q,_query)||!Observe(now)||_value!=null||
                data==null||!ReferenceEquals(data.Query,q))return false;
            if(now-_started>12||now-_started>=data.Lifetime){Clear();return false;}
            _value=data;return true;
        }
        internal SocialPlayerData Current(double now)
        {
            if(!Observe(now))return null;
            if(_value!=null&&now-_started>=_value.Lifetime){Clear();return null;}
            if(_value==null&&now-_started>12){Clear();return null;}
            return _value;
        }
        internal void Clear(){_query=null;_value=null;_started=_lastClock=0;}
    }
}
