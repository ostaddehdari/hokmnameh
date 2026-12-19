#nullable disable
#pragma warning disable 0649 // Unity wire DTO fields are populated by JsonUtility.
using System;
using System.Globalization;

namespace Hokmnameh.Unity
{
    // Flat wire DTO compatible with Unity JsonUtility; known flags prevent
    // omitted/default primitive fields masquerading as authoritative zero.
    [Serializable] internal sealed class LobbyAccountSample
    {
        public int schemaVersion;
        public string accountId, serverTime, leagueId, nickname, avatarId;
        public bool hasCups, hasCoins, hasDiamonds, hasMissions, hasReputation;
        public int cups, missions, level, reputation;
        public long coins, diamonds, leagueVersion, avatarVersion, reputationVersion;
        public LobbyLuckySample lucky;
        public RoyalPlayerSample royal;

        internal bool ValidFor(Guid actor)
        {
            return schemaVersion==1 && actor!=Guid.Empty && Guid.TryParse(accountId,out var own)&&own==actor &&
                DateTimeOffset.TryParse(serverTime,CultureInfo.InvariantCulture,DateTimeStyles.None,out var time)&&time.Offset==TimeSpan.Zero &&
                (serverTime.EndsWith("Z",StringComparison.Ordinal)||serverTime.EndsWith("+00:00",StringComparison.Ordinal)) &&
                cups>=0&&coins>=0&&diamonds>=0&&missions>=0&&level>=1&&reputation>=0 &&
                leagueVersion>=0&&avatarVersion>=0&&reputationVersion>=0 &&
                (!hasReputation||reputationVersion>0) &&
                (string.IsNullOrEmpty(avatarId)||avatarVersion>0) &&
                (string.IsNullOrEmpty(leagueId)||leagueVersion>0) &&
                !string.IsNullOrWhiteSpace(nickname)&&nickname.Length<=64;
        }
    }

    [Serializable] internal sealed class LobbyLuckySample
    {
        public bool hasCycle,hasPool;
        public int charged,required,capacity,remaining,rewardHours;
        public string cosmeticId,kind,closesAt,rule;
    }

    internal static class LobbyLuckyPresentation
    {
        internal static bool Valid(LobbyLuckySample s)
        {
            if(s==null||s.rule!="eligible-capacity-no-draw"||s.rewardHours!=24)return false;
            if(s.hasCycle&&(s.required<1||s.required>1000||s.charged<0||s.charged>s.required))return false;
            if(s.hasPool&&(s.capacity<1||s.capacity>10000||s.remaining<0||s.remaining>s.capacity||
                (s.kind!="avatar"&&s.kind!="card-back"&&s.kind!="table")||!SafeId(s.cosmeticId)||
                !DateTimeOffset.TryParse(s.closesAt,CultureInfo.InvariantCulture,DateTimeStyles.None,out var closes)||closes.Offset!=TimeSpan.Zero))return false;
            return true;
        }
        private static bool SafeId(string id)
        {
            if(string.IsNullOrEmpty(id)||id.Length>128)return false;
            foreach(char c in id)if(!(c>='a'&&c<='z'||c>='A'&&c<='Z'||c>='0'&&c<='9'||c=='-'||c=='_'||c=='.'))return false;
            return true;
        }
        // State and capacity are read-only diagnostics, never a probability or
        // guarantee of entitlement. Numeric values remain exact.
        internal static string[] Lines(LobbyAccountSample account,bool persian)
        {
            var s=account?.lucky;
            if(!Valid(s))return new[]{"Charge: —","Reward: —","Pool: — · no draw"};
            string N(int value)=>LobbyAccountPresentation.DisplayNumber(value,persian);
            string charge=s.hasCycle?"Charge: "+N(s.charged)+" / "+N(s.required):"Charge: —";
            string reward=s.hasPool?s.kind+" / "+s.cosmeticId+" · "+N(s.rewardHours)+" h":"Reward: —";
            string pool=s.hasPool?"Pool: "+N(s.remaining)+" / "+N(s.capacity)+" · no draw":"Pool: unavailable · no draw";
            return new[]{charge,reward,pool};
        }
    }

    internal static class LobbyAccountPresentation
    {
        private static string Number(bool known,long value,bool persian)
        {
            if(!known||value<0)return LobbyPresentationPolicy.UnknownValue;
            string digits=value.ToString(CultureInfo.InvariantCulture);
            if(!persian)return digits;
            var chars=digits.ToCharArray();
            for(int i=0;i<chars.Length;i++)chars[i]=(char)('۰'+chars[i]-'0');
            return new string(chars);
        }

        internal static string DisplayNumber(long value,bool persian)=>Number(true,value,persian);

        // An ID is not a threshold inference or translated name. Limit to a
        // safe readable identifier; unexpected labels stay unknown.
        internal static string League(string id,long version)
        {
            if(version<=0||string.IsNullOrEmpty(id)||id.Length>24)return LobbyPresentationPolicy.UnknownValue;
            foreach(char ch in id)
                if(!(ch>='a'&&ch<='z'||ch>='A'&&ch<='Z'||ch>='0'&&ch<='9'||ch=='-'||ch=='_'))
                    return LobbyPresentationPolicy.UnknownValue;
            return id;
        }

        internal static string[] Metrics(LobbyAccountSample sample,bool persian) => new[]{
            Number(sample?.hasCups==true,sample?.cups??0,persian),
            League(sample?.leagueId,sample?.leagueVersion??0),
            Number(sample?.hasCoins==true,sample?.coins??0,persian),
            Number(sample?.hasDiamonds==true,sample?.diamonds??0,persian),
            Number(sample?.hasMissions==true,sample?.missions??0,persian)};

        internal static string Nickname(LobbyAccountSample sample)=>
            sample!=null&&DisplayLabelPolicy.IsSafe(sample.nickname,64)?sample.nickname:LobbyPresentationPolicy.UnknownValue;

        internal static string Level(LobbyAccountSample sample,bool persian)=>
            Number(sample!=null&&sample.level>=1,sample?.level??0,persian);
        internal static string Trust(LobbyAccountSample sample,bool persian)=>
            Number(sample?.hasReputation==true,sample?.reputation??0,persian);
        internal static int Avatar(LobbyAccountSample sample)
        {
            if(sample==null||sample.avatarVersion<=0)return 0;
            foreach(int value in StarterAvatarId.Bundled)if(sample.avatarId==StarterAvatarId.Id(value))return value;
            return 0;
        }
    }

    // Monotonic request deadline, generation and identity check. Old results
    // cannot resurrect hidden/account-switched UI. Freshness starts at send,
    // not reception. No client wall clock trust.
    internal sealed class LobbyAccountTracker
    {
        private int _generation;
        private Guid _actor;
        private double _started;
        private LobbyAccountSample _value;
        internal int Begin(Guid actor,double now)
        { Reset();_actor=actor;_started=now;return _generation; }
        internal bool Accept(int generation,LobbyAccountSample sample,double now)
        {
            if(generation!=_generation||sample==null||!sample.ValidFor(_actor)||
                double.IsNaN(now)||now<_started||now-_started>12)return false;
            _value=sample;return true;
        }
        internal LobbyAccountSample Current(double now)=>
            _value!=null&&now>=_started&&now-_started<=30?_value:null;
        internal void Reset(){unchecked{_generation++;}_actor=Guid.Empty;_value=null;_started=0;}
    }
}
