#nullable enable
using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hokmnameh.Core;

namespace Hokmnameh.Unity
{
    // A single replaceable snapshot and cumulative ACK, scoped to one connection.
    // A negative epoch means the corresponding connection has ended; zero is initial.
    internal sealed class RealtimeMailbox
    {
        private readonly object _gate = new object();
        private long _epoch;
        private string? _state;
        private long _highestPublishedVersion = -1;
        private long _offeredAck = -1;
        private long _takenAck = -1;
        private readonly SemaphoreSlim _wake = new SemaphoreSlim(0, 1);
        public long Epoch { get { lock (_gate) return _epoch; } }

        public long Begin()
        {
            lock (_gate)
            {
                _epoch = Math.Abs(_epoch) + 1;
                _state = null;
                _highestPublishedVersion = _offeredAck = _takenAck = -1;
                return _epoch;
            }
        }

        public void End(long epoch)
        {
            lock (_gate)
            {
                if (epoch <= 0 || _epoch != epoch) return;
                _epoch = -epoch;
                _state = null;
            }
        }

        public void Publish(long epoch, string message, long version)
        {
            lock (_gate)
            {
                if (epoch <= 0 || _epoch != epoch || version < 0 || version < _highestPublishedVersion) return;
                _highestPublishedVersion = version;
                _state = message;
            }
        }

        public bool TryRead(out string message, out long epoch)
        {
            lock (_gate)
            {
                epoch = _epoch;
                message = _state ?? string.Empty;
                if (_epoch <= 0 || _state == null) return false;
                _state = null;
                return true;
            }
        }

        public void Acknowledge(long epoch, long version)
        {
            lock (_gate)
            {
                if (epoch <= 0 || _epoch != epoch || version < 0 || version <= _offeredAck) return;
                _offeredAck = version;
                // At most one signal and one cumulative ACK, even if the main thread
                // consumes snapshots much faster than the network can send.
                if (_wake.CurrentCount == 0) _wake.Release();
            }
        }

        public long TakeAck(long epoch)
        {
            lock (_gate)
            {
                if (epoch <= 0 || _epoch != epoch || _offeredAck <= _takenAck) return -1;
                return _takenAck = _offeredAck;
            }
        }

        public Task<bool> WaitForAckAsync(TimeSpan timeout, CancellationToken ct) =>
            _wake.WaitAsync(timeout, ct);
    }

    // A transport heartbeat is not evidence that the projected table is current.
    // Time inputs are monotonic seconds, supplied by the Unity main thread.
    internal static class OnlineAuthorityFreshness
    {
        internal const double FallbackSeconds = 6;
        internal const double LiveSeconds = 20;
        internal const double VerifyAfterSeconds = 8;
        internal const double RetrySeconds = 3;

        internal static bool Recent(double now, double snapshotAt, double maxAge)
        {
            double age = now - snapshotAt;
            return age >= 0 && age <= maxAge;
        }

        internal static bool IsFresh(double now, double httpAt, double socketAt,
            bool unchanged, bool liveSocket) => unchanged &&
            (liveSocket
                ? Recent(now, Math.Max(httpAt, socketAt), LiveSeconds)
                : Recent(now, httpAt, FallbackSeconds));

        internal static bool ShouldVerify(double now, double httpAt, double socketAt,
            bool liveSocket, bool waiting, double lastAttempt) =>
            now - lastAttempt >= RetrySeconds &&
            (waiting || !liveSocket || !Recent(now, Math.Max(httpAt, socketAt), VerifyAfterSeconds));
    }

    // Both HTTP and WS use this shared private snapshot shape before a
    // cursor is persisted or movement is enabled. Server authority still
    // owns action validity; this is not offline signature verification.
    internal static class OnlineSnapshotPolicy
    {
        internal static bool Valid(int seat, string mode, string rules, int players, int phase, bool started,
            string? cutPhase, string? cutDeadline, string? turnDeadline, string control, long controlEpoch,
            bool yourTurn, bool yourCut, GameSnapshot? game)
        {
            if (seat < 0 || seat > 3 || (mode != "free" && mode != "practice" && mode != "ranked") ||
                rules != ClassicRules.ImmutableId || players < 1 || players > 4 ||
                phase < (int)GamePhase.Waiting || phase > (int)GamePhase.Finished ||
                controlEpoch < 0 || controlEpoch > int.MaxValue ||
                (control != "human" && control != "replacement-bot")) return false;
            bool pending = cutPhase == "CUT_PENDING", human = control == "human";
            if ((!pending && !string.IsNullOrEmpty(cutPhase)) || (pending && (!started || players != 4 || phase != (int)GamePhase.Waiting ||
                !Deadline(cutDeadline))) || (!pending && yourCut) || (!human && (yourTurn || yourCut)) ||
                (pending && yourTurn)) return false;
            if (game == null)
                return phase == (int)GamePhase.Waiting && started == pending && !yourTurn;
            if (!started || players != 4 || game.phase != phase || !LanWire.IsPrivateRoundView(game, seat)) return false;
            bool timed = phase == (int)GamePhase.ChoosingTrump || phase == (int)GamePhase.Playing;
            if (timed && !Deadline(turnDeadline)) return false;
            bool expectedTurn = human && !pending &&
                (phase == (int)GamePhase.ChoosingTrump && game.hakem == seat ||
                 phase == (int)GamePhase.Playing && game.turn == seat);
            return yourTurn == expectedTurn;
        }

        private static bool Deadline(string? value) => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out _);
    }

    // Scope auxiliary presentation reads to one authority generation, even
    // when the same room, identity and exact terminal version survive a loss.
    internal sealed class RoomProjectionFence
    {
        internal long Generation { get; private set; }
        internal void Invalidate() => Generation++;
        internal bool Accept(long ticket, bool authorityFresh) => Matches(ticket, Generation, authorityFresh);
        internal static bool Matches(long captured, long current, bool authorityFresh) =>
            authorityFresh && captured == current;
    }

    // Inspect only the canonical top-level wire envelope, not a nested
    // payload or a quoted occurrence of "type". Validate the entire bounded
    // JSON grammar and canonical unique property names before advancing the
    // mailbox high-watermark. Unity still validates room/seat/proof before ACK.
    internal static class RealtimeEnvelope
    {
        internal static bool TryStateVersion(string text, out long version) => TryEnvelope(text,0,out version);

        // HTTP and WS projections use the same canonical, required-field
        // boundary before Unity's permissive field deserializer sees them.
        // Mode 0 remains the generic transport-envelope parser for fixtures.
        internal static bool TryRoomStateVersion(string text,bool push,out long version) =>
            TryEnvelope(text,push?2:1,out version);

        private static readonly Dictionary<string,char> RoomFields = new Dictionary<string,char>(StringComparer.Ordinal)
        { ["id"]='s',["code"]='s',["mode"]='s',["rulesetVersion"]='s',["playerCount"]='i',["phase"]='i',
            ["started"]='b',["cutPhase"]='n',["cutDeadline"]='n' };
        private static readonly Dictionary<string,char> GameFields = new Dictionary<string,char>(StringComparer.Ordinal)
        { ["phase"]='i',["yourSeat"]='i',["hakem"]='i',["turn"]='i',["trump"]='i',["round"]='i',
            ["hand"]='a',["handCounts"]='a',["tricksWon"]='a',["matchPoints"]='a',["trick"]='a',
            ["lastTrick"]='a',["observedVoidSuits"]='a',["lastTrickWinner"]='i',["winnerTeam"]='i',
            ["ledSuit"]='i',["ruleset"]='s',["shuffleAlgorithmId"]='s',["shuffleCommitment"]='s',
            ["cutIndex"]='i',["dealPlanVersion"]='s',["dealCursor"]='i' };
        private static readonly Dictionary<string,char> ProofFields = new Dictionary<string,char>(StringComparer.Ordinal)
        { ["stateVersion"]='i',["signature"]='s' };

        private static bool TryEnvelope(string text,int mode,out long version)
        {
            version = -1;
            if (string.IsNullOrEmpty(text) || text.Length > 65536) return false;
            int i = 0; bool state = false, hasType = false, hasVersion = false;
            long seenVersion = -1;
            White(text, ref i);
            if (i == text.Length || text[i++] != '{') return false;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            var foldedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                White(text, ref i);
                if (!Quoted(text, ref i, out var key, out var escapedKey) || escapedKey ||
                    !keys.Add(key) || !foldedKeys.Add(key)) return false;
                White(text, ref i);
                if (i == text.Length || text[i++] != ':') return false;
                White(text, ref i);
                if (i == text.Length) return false;
                if (key == "type")
                {
                    if (mode==1 || hasType || !Quoted(text, ref i, out var kind, out var escapedKind) || escapedKind) return false;
                    hasType = true; state = kind == "state";
                }
                else if (key == "stateVersion")
                {
                    if (hasVersion || !Digit(text[i]) || !ReadInteger(text,ref i,out seenVersion)) return false;
                    hasVersion = true;
                }
                else if (mode!=0 && (key=="room" || key=="game" || key=="state" || key=="snapshotProof"))
                {
                    if ((mode==1&&key=="state")||(mode==2&&key=="game")) return false;
                    if (key!="room" && text[i]=='n')
                    { if(!Literal(text,ref i,"null"))return false; }
                    else if(!RequiredObject(text,ref i,key=="room"?RoomFields:key=="snapshotProof"?ProofFields:GameFields,1))return false;
                }
                else if(mode!=0 && (key=="isYourTurn"||key=="isYourCut"))
                { if(!TypedValue(text,ref i,'b',1))return false; }
                else if(mode!=0 && (key=="yourControl"||key=="roomId"))
                { if(!TypedValue(text,ref i,'s',1))return false; }
                else if(mode!=0 && key=="controlEpoch")
                { if(!TypedValue(text,ref i,'i',1))return false; }
                else if(mode!=0 && key=="turnDeadline")
                { if(!TypedValue(text,ref i,'n',1))return false; }
                else if (!SkipValue(text, ref i, 1)) return false;
                White(text, ref i);
                if (i == text.Length) return false;
                char next = text[i++];
                if (next == '}') break;
                if (next != ',') return false;
            }
            White(text, ref i);
            if (i != text.Length || !hasVersion || (mode!=1&&(!hasType||!state))) return false;
            if(mode!=0 && (!keys.Contains("room") || !keys.Contains(mode==1?"game":"state") ||
                !keys.Contains("snapshotProof") || !keys.Contains("isYourTurn") || !keys.Contains("isYourCut") ||
                !keys.Contains("yourControl") || !keys.Contains("controlEpoch") || !keys.Contains("turnDeadline") ||
                (mode==2&&!keys.Contains("roomId")))) return false;
            version = seenVersion;
            return true;
        }

        // Optional read-only projections must also reject missing fields before
        // JsonUtility can fabricate defaults (seat/card zero, false, 0.0).
        private static readonly Dictionary<string,char> SponsorFields=new Dictionary<string,char>(StringComparer.Ordinal)
        {["revision"]='s',["matchId"]='s',["slots"]='S'};
        private static readonly Dictionary<string,char> SponsorSlotFields=new Dictionary<string,char>(StringComparer.Ordinal)
        {["seat"]='i',["skinId"]='s'};
        internal static bool TrySponsorSkinJson(string text)=>ExactWireObject(text,SponsorFields,2048);
        private static readonly Dictionary<string,char> CoachFields=new Dictionary<string,char>(StringComparer.Ordinal)
        {["modelVersion"]='s',["observationVersion"]='s',["status"]='s',["expiresAt"]='s',
            ["observed"]='i',["inspected"]='i',["summaries"]='D'};
        private static readonly Dictionary<string,char> CoachWaitingFields=new Dictionary<string,char>(StringComparer.Ordinal)
        {["modelVersion"]='s',["observationVersion"]='s',["status"]='s',["expiresAt"]='s',
            ["observed"]='z',["inspected"]='z',["summaries"]='z'};
        private static readonly Dictionary<string,char> CoachDecisionFields=new Dictionary<string,char>(StringComparer.Ordinal)
        {["beforeSequence"]='i',["round"]='i',["kind"]='i',["model"]='s',["samples"]='i',
            ["chosenEstimate"]='d',["bestEstimate"]='d',["chosenLower"]='d',["chosenUpper"]='d'};
        private static readonly Dictionary<string,char> CoachDecisionOptional=new Dictionary<string,char>(StringComparer.Ordinal)
        {["quality"]='Q'};
        private static readonly Dictionary<string,char> CoachQualityFields=new Dictionary<string,char>(StringComparer.Ordinal)
        {["beforeSequence"]='i',["round"]='i',["kind"]='i',["horizon"]='i',["model"]='s',["samples"]='i',
            ["options"]='O',["headroom"]='E',["sensitivity"]='v'};
        private static readonly Dictionary<string,char> CoachQualityOptional=new Dictionary<string,char>(StringComparer.Ordinal)
        {["coach"]='C'};
        private static readonly Dictionary<string,char> CoachOptionFields=new Dictionary<string,char>(StringComparer.Ordinal)
        {["ordinal"]='i',["chosen"]='b',["best"]='b',["winRate"]='E'};
        private static readonly Dictionary<string,char> CoachEstimateFields=new Dictionary<string,char>(StringComparer.Ordinal)
        {["estimate"]='d',["lower"]='d',["upper"]='d'};
        private static readonly Dictionary<string,char> CoachChoiceFields=new Dictionary<string,char>(StringComparer.Ordinal)
        {["selectedValue"]='i',["modelBestValue"]='i',["tip"]='i'};
        internal static bool TryCoachReportJson(string text)=>
            ExactWireObject(text,CoachFields,40960)||ExactWireObject(text,CoachWaitingFields,40960);

        private static readonly Dictionary<string,char> SocialRelationshipFields=new Dictionary<string,char>(StringComparer.Ordinal)
        {["publicProfileId"]='s',["version"]='i',["connection"]='s',["blockedByMe"]='b'};
        private static readonly Dictionary<string,char> SocialClubFields=new Dictionary<string,char>(StringComparer.Ordinal)
        {["clubId"]='s',["name"]='s',["version"]='i',["role"]='s',["invitationId"]='n',["invitationExpiresBefore"]='n'};
        private static readonly Dictionary<string,char> SocialClubDetailFields=new Dictionary<string,char>(SocialClubFields,StringComparer.Ordinal)
        {["members"]='M',["invitations"]='J'};
        private static readonly Dictionary<string,char> SocialMemberFields=new Dictionary<string,char>(StringComparer.Ordinal)
        {["publicProfileId"]='s',["role"]='s'};
        private static readonly Dictionary<string,char> SocialInviteFields=new Dictionary<string,char>(StringComparer.Ordinal)
        {["publicProfileId"]='s',["invitationId"]='s',["expiresBefore"]='s'};
        private static readonly Dictionary<string,char> SocialRankingFields=new Dictionary<string,char>(StringComparer.Ordinal)
        {["schemaVersion"]='i',["seasonId"]='s',["scope"]='s',["metric"]='s',["total"]='i',
            ["validForMs"]='i',["truncated"]='b',["rows"]='B'};
        private static readonly Dictionary<string,char> SocialRankingRowFields=new Dictionary<string,char>(StringComparer.Ordinal)
        {["rank"]='i',["publicProfileId"]='s',["nickname"]='s',["avatarId"]='s',["cups"]='i',["played"]='i',
            ["wins"]='i',["hasMetrics"]='b',["hasWinPercent"]='b',["displayWinPercent"]='d',["winPercent"]='N'};
        private static readonly Dictionary<string,char> SocialConsentFields=new Dictionary<string,char>(StringComparer.Ordinal)
        {["known"]='b',["enabled"]='b'};
        internal static bool TrySocialProjectionJson(string text,SocialPlayerPage page)
        {
            const int max=250000;
            if(string.IsNullOrEmpty(text)||text.Length>max)return false;
            switch(page)
            {
                case SocialPlayerPage.Relationship:return ExactWireObject(text,SocialRelationshipFields,max);
                case SocialPlayerPage.Club:return ExactWireObject(text,SocialClubDetailFields,max);
                case SocialPlayerPage.ClubConsent:return ExactWireObject(text,SocialConsentFields,max);
                case SocialPlayerPage.Rankings:return ExactWireObject(text,SocialRankingFields,max);
                case SocialPlayerPage.Friends:
                case SocialPlayerPage.Clubs:
                    int i=0;White(text,ref i);
                    if(!ObjectArray(text,ref i,page==SocialPlayerPage.Friends?SocialRelationshipFields:SocialClubFields,25,1))return false;
                    White(text,ref i);return i==text.Length;
                default:return false;
            }
        }

        private static readonly Dictionary<string,char> ReactionFields=new Dictionary<string,char>(StringComparer.Ordinal)
        {["revision"]='s',["phase"]='i',["ownSeat"]='i',["canChoose"]='b',["remainingMilliseconds"]='i',
            ["ownChoice"]='n',["mutedSeats"]='L',["items"]='T',["reportedSeats"]='L'};
        private static readonly Dictionary<string,char> ReactionItemFields=new Dictionary<string,char>(StringComparer.Ordinal)
        {["seat"]='i',["presetId"]='s'};
        internal static bool TryResultReactionJson(string text)=>ExactWireObject(text,ReactionFields,4096);
        private static readonly Dictionary<string,char> LanPacketFields = new Dictionary<string,char>(StringComparer.Ordinal)
        { ["type"]='s',["seat"]='i',["card"]='i',["suit"]='i',["cutIndex"]='i',["cutSeat"]='i',
            ["round"]='i',["commitment"]='s',["version"]='i',["replacementMask"]='i',["state"]='s',["message"]='s' };
        internal static bool TryLanPacketJson(string text) => ExactWireObject(text,LanPacketFields);
        internal static bool TryPrivateGameJson(string text) => ExactWireObject(text,GameFields);
        private static bool ExactWireObject(string text,Dictionary<string,char> fields,int limit=LanSecureChannel.MaxPayload)
        {
            if(string.IsNullOrEmpty(text)||text.Length>limit)return false;
            int i=0;White(text,ref i);
            if(!RequiredObject(text,ref i,fields,1,true))return false;
            White(text,ref i);return i==text.Length;
        }

        private static bool RequiredObject(string text,ref int i,Dictionary<string,char> required,int depth,bool exact=false,
            Dictionary<string,char>? optional=null)
        {
            if(depth>64||!Take(text,ref i,'{'))return false;
            var keys=new HashSet<string>(StringComparer.Ordinal);
            var folded=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while(true)
            {
                White(text,ref i);
                if(!Quoted(text,ref i,out var key,out var escaped)||escaped||!keys.Add(key)||!folded.Add(key))return false;
                White(text,ref i);
                if(!Take(text,ref i,':'))return false;
                White(text,ref i);
                if(required.TryGetValue(key,out var type))
                { if(!TypedValue(text,ref i,type,depth+1))return false; }
                else if(optional!=null&&optional.TryGetValue(key,out var optionalType))
                { if(!TypedValue(text,ref i,optionalType,depth+1))return false; }
                else if(exact||!SkipValue(text,ref i,depth+1))return false;
                White(text,ref i);
                if(Take(text,ref i,'}'))break;
                if(!Take(text,ref i,','))return false;
            }
            foreach(var key in required.Keys)if(!keys.Contains(key))return false;
            return true;
        }

        private static bool TypedValue(string text,ref int i,char type,int depth)
        {
            if(i>=text.Length||depth>64)return false;
            char first=text[i];
            if(type=='i')return ReadInteger(text,ref i,out _);
            if(type=='s')return Quoted(text,ref i,out _,out _);
            if(type=='n')return first=='n'?Literal(text,ref i,"null"):Quoted(text,ref i,out _,out _);
            if(type=='b')return first=='t'?Literal(text,ref i,"true"):Literal(text,ref i,"false");
            if(type=='a')return first=='['&&SkipValue(text,ref i,depth);
            if(type=='d')return Number(text,ref i);
            if(type=='z')return Literal(text,ref i,"null");
            if(type=='v')return SkipValue(text,ref i,depth);
            if(type=='S')return ObjectArray(text,ref i,SponsorSlotFields,4,depth);
            if(type=='D')return ObjectArray(text,ref i,CoachDecisionFields,8,depth,CoachDecisionOptional);
            if(type=='O')return ObjectArray(text,ref i,CoachOptionFields,13,depth);
            if(type=='E')return RequiredObject(text,ref i,CoachEstimateFields,depth,true);
            if(type=='Q')return RequiredObject(text,ref i,CoachQualityFields,depth,true,CoachQualityOptional);
            if(type=='C')return RequiredObject(text,ref i,CoachChoiceFields,depth,true);
            if(type=='M')return ObjectArray(text,ref i,SocialMemberFields,100,depth);
            if(type=='J')return ObjectArray(text,ref i,SocialInviteFields,100,depth);
            if(type=='B')return ObjectArray(text,ref i,SocialRankingRowFields,100,depth);
            if(type=='N')return first=='n'?Literal(text,ref i,"null"):Number(text,ref i);
            if(type=='L')return SeatArray(text,ref i);
            if(type=='T')return ObjectArray(text,ref i,ReactionItemFields,4,depth);
            return false;
        }

        private static bool ObjectArray(string text,ref int i,Dictionary<string,char> fields,int limit,int depth,
            Dictionary<string,char>? optional=null)
        {
            if(depth>64||!Take(text,ref i,'['))return false;
            White(text,ref i);
            if(Take(text,ref i,']'))return true;
            int count=0;
            while(true)
            {
                White(text,ref i);
                if(++count>limit||!RequiredObject(text,ref i,fields,depth+1,true,optional))return false;
                White(text,ref i);
                if(Take(text,ref i,']'))return true;
                if(!Take(text,ref i,','))return false;
            }
        }

        private static bool SeatArray(string text,ref int i)
        {
            if(!Take(text,ref i,'['))return false;
            White(text,ref i);if(Take(text,ref i,']'))return true;
            int count=0,previous=-1;
            while(true)
            {
                White(text,ref i);
                if(++count>3||!ReadInteger(text,ref i,out long value)||value<0||value>3||value<=previous)return false;
                previous=(int)value;
                White(text,ref i);if(Take(text,ref i,']'))return true;
                if(!Take(text,ref i,','))return false;
            }
        }

        private static bool ReadInteger(string text,ref int i,out long value)
        {
            value=-1;int start=i;
            Take(text,ref i,'-');
            if(i==text.Length||!Digit(text[i]))return false;
            if(text[i++]!='0')while(i<text.Length&&Digit(text[i]))i++;
            return long.TryParse(text.Substring(start,i-start),NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out value);
        }

        private static bool Digit(char c) => c >= '0' && c <= '9';
        private static bool Space(char c) => c == ' ' || c == '\t' || c == '\r' || c == '\n';
        private static void White(string text, ref int i)
        {
            while (i < text.Length && Space(text[i])) i++;
        }

        private static bool Quoted(string text, ref int i, out string value, out bool escaped)
        {
            value = ""; escaped = false;
            if (i >= text.Length || text[i++] != '"') return false;
            int start = i;
            while (i < text.Length)
            {
                char c = text[i++];
                if (c == '"')
                {
                    value = text.Substring(start, i - start - 1);
                    return true;
                }
                if (c < 32) return false;
                if (c != '\\') continue;
                escaped = true;
                if (i == text.Length) return false;
                c = text[i++];
                if (c == 'u')
                {
                    for (int hex = 0; hex < 4; hex++)
                        if (i == text.Length || !Uri.IsHexDigit(text[i++])) return false;
                }
                else if (c != '"' && c != '\\' && c != '/' && c != 'b' && c != 'f' && c != 'n' && c != 'r' && c != 't')
                    return false;
            }
            return false;
        }

        // Canonical server DTOs use unescaped property names. Accept arbitrary
        // escaped string values (including Persian labels), but reject escaped
        // or repeated property names rather than passing ambiguous snapshots
        // to a second parser with different duplicate-key semantics.
        private static bool SkipValue(string text, ref int i, int depth)
        {
            if (depth > 64) return false;
            White(text, ref i);
            if (i == text.Length) return false;
            char first = text[i];
            if (first == '"') return Quoted(text, ref i, out _, out _);
            if (first == '{')
            {
                i++;
                White(text, ref i);
                if (Take(text, ref i, '}')) return true;
                var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                while (true)
                {
                    White(text, ref i);
                    if (!Quoted(text, ref i, out var key, out var escaped) || escaped || !keys.Add(key)) return false;
                    White(text, ref i);
                    if (!Take(text, ref i, ':') || !SkipValue(text, ref i, depth + 1)) return false;
                    White(text, ref i);
                    if (Take(text, ref i, '}')) return true;
                    if (!Take(text, ref i, ',')) return false;
                }
            }
            if (first == '[')
            {
                i++;
                White(text, ref i);
                if (Take(text, ref i, ']')) return true;
                while (true)
                {
                    if (!SkipValue(text, ref i, depth + 1)) return false;
                    White(text, ref i);
                    if (Take(text, ref i, ']')) return true;
                    if (!Take(text, ref i, ',')) return false;
                }
            }
            if (first == 't') return Literal(text, ref i, "true");
            if (first == 'f') return Literal(text, ref i, "false");
            if (first == 'n') return Literal(text, ref i, "null");
            return Number(text, ref i);
        }

        private static bool Take(string text, ref int i, char expected)
        {
            if (i >= text.Length || text[i] != expected) return false;
            i++;
            return true;
        }

        private static bool Literal(string text, ref int i, string literal)
        {
            if (text.Length - i < literal.Length ||
                string.CompareOrdinal(text, i, literal, 0, literal.Length) != 0) return false;
            i += literal.Length;
            return true;
        }

        private static bool Number(string text, ref int i)
        {
            Take(text, ref i, '-');
            if (i == text.Length || !Digit(text[i])) return false;
            if (text[i++] != '0')
                while (i < text.Length && Digit(text[i])) i++;
            if (Take(text, ref i, '.'))
            {
                int start = i;
                while (i < text.Length && Digit(text[i])) i++;
                if (i == start) return false;
            }
            if (i < text.Length && (text[i] == 'e' || text[i] == 'E'))
            {
                i++;
                if (i < text.Length && (text[i] == '+' || text[i] == '-')) i++;
                int start = i;
                while (i < text.Length && Digit(text[i])) i++;
                if (i == start) return false;
            }
            // The caller requires a legal delimiter; e.g. 01/truex cannot
            // become valid by ending this token at the first canonical value.
            return true;
        }
    }

    // Transport only. The Unity main thread drains snapshots and updates the UI.
    internal sealed class OnlineRealtime : IDisposable
    {
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private readonly Uri _uri;
        private readonly string _token;
        private readonly RealtimeMailbox _mailbox = new RealtimeMailbox();
        private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();
        private volatile ClientWebSocket? _socket;
        public long ConnectionEpoch => _mailbox.Epoch;
        public bool IsConnected => ConnectionEpoch > 0;

        public OnlineRealtime(string baseUrl, string roomId, string token)
        {
            var builder = new UriBuilder(baseUrl.TrimEnd('/') + "/ws/rooms/" + Uri.EscapeDataString(roomId));
            builder.Scheme = builder.Scheme == "https" ? "wss" : "ws";
            _uri = builder.Uri;
            _token = token;
            _ = RunAsync();
        }

        public bool TryRead(out string message, out long epoch) => _mailbox.TryRead(out message, out epoch);
        public void Acknowledge(long epoch, long stateVersion) => _mailbox.Acknowledge(epoch, stateVersion);

        private static async Task SendAsync(ClientWebSocket socket, string text, CancellationToken ct)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var bytes = Encoding.UTF8.GetBytes(text);
            await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, deadline.Token)
                .ConfigureAwait(false);
        }

        private static void Abort(ClientWebSocket? socket)
        {
            try { socket?.Abort(); } catch (ObjectDisposedException) { }
        }

        private async Task RunAsync()
        {
            var ct = _lifetime.Token;
            var delaySeconds = 1;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var socket = new ClientWebSocket();
                    _socket = socket;
                    socket.Options.SetRequestHeader("Authorization", "Bearer " + _token);
                    socket.Options.SetRequestHeader(ClientReleaseProtocol.Header, ClientReleaseProtocol.Version);
                    socket.Options.SetRequestHeader(ClientReleaseProtocol.RulesHeader, ClientReleaseProtocol.Rules);
                    using (var connectDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        connectDeadline.CancelAfter(TimeSpan.FromSeconds(15));
                        await socket.ConnectAsync(_uri, connectDeadline.Token).ConfigureAwait(false);
                    }
                    ct.ThrowIfCancellationRequested();
                    using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var epoch = _mailbox.Begin();
                    var connectedFor = Stopwatch.StartNew();
                    var writer = SendLoopAsync(socket, epoch, session.Token);
                    try
                    {
                        var buffer = new byte[8192];
                        while (socket.State == WebSocketState.Open && !session.IsCancellationRequested)
                        {
                            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                            using var message = new MemoryStream();
                            timeout.CancelAfter(TimeSpan.FromSeconds(45));
                            WebSocketReceiveResult result;
                            do
                            {
                                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token)
                                    .ConfigureAwait(false);
                                if (result.MessageType == WebSocketMessageType.Close) break;
                                if (result.MessageType != WebSocketMessageType.Text || message.Length + result.Count > 65536)
                                    throw new IOException("Unexpected or oversized realtime frame");
                                message.Write(buffer, 0, result.Count);
                            } while (!result.EndOfMessage);
                            if (result.MessageType == WebSocketMessageType.Close) break;
                            var text = StrictUtf8.GetString(message.ToArray());
                            if (RealtimeEnvelope.TryRoomStateVersion(text,true,out var version))
                                _mailbox.Publish(epoch,text,version);
                            else if (text != "{\"type\":\"pong\"}")
                                // No invalid frame advances the mailbox cursor or leaves the
                                // old connection's authority fresh. Reconnect and resync.
                                throw new IOException("Unexpected realtime envelope");
                        }
                    }
                    finally
                    {
                        // Also execute on receive timeout, cancellation or frame failure.
                        // Never let the previous heartbeat or ACK use a replacement socket.
                        _mailbox.End(epoch);
                        session.Cancel();
                        Abort(socket);
                        await writer.ConfigureAwait(false);
                        if (connectedFor.Elapsed >= TimeSpan.FromSeconds(30)) delaySeconds = 1;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception) { }
                finally { _socket = null; }
                try { await Task.Delay(TimeSpan.FromSeconds(delaySeconds), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                delaySeconds = Math.Min(delaySeconds * 2, 16);
            }
        }

        private async Task SendLoopAsync(ClientWebSocket socket, long epoch, CancellationToken ct)
        {
            var clock = Stopwatch.StartNew();
            var interval = TimeSpan.FromSeconds(15);
            var nextHeartbeat = interval;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    if (clock.Elapsed >= nextHeartbeat)
                    {
                        await SendAsync(socket, "{\"type\":\"ping\"}", ct).ConfigureAwait(false);
                        nextHeartbeat = clock.Elapsed + interval;
                    }
                    var version = _mailbox.TakeAck(epoch);
                    if (version >= 0)
                    {
                        await SendAsync(socket, "{\"type\":\"ack\",\"stateVersion\":" +
                            version.ToString(CultureInfo.InvariantCulture) + "}", ct).ConfigureAwait(false);
                        continue;
                    }
                    var wait = nextHeartbeat - clock.Elapsed;
                    if (wait > TimeSpan.Zero) await _mailbox.WaitForAckAsync(wait, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception)
            {
                _mailbox.End(epoch);
                Abort(socket);
            }
        }

        public void Dispose()
        {
            _lifetime.Cancel();
            _mailbox.End(_mailbox.Epoch);
            Abort(_socket);
        }
    }
}
