using System;
using Hokmnameh.Core;
namespace Hokmnameh.Unity
{
    // Public wire fields are populated by Unity JsonUtility / fixture JSON deserialization.
#pragma warning disable CS0649, CS8618
    [Serializable] internal sealed class ResultReactionItem
    {
        public int seat;
        public string presetId;
    }

    [Serializable] internal sealed class ResultReactionView
    {
        public string revision;
        public int phase, ownSeat, remainingMilliseconds;
        public bool canChoose;
        public string ownChoice;
        public int[] mutedSeats, reportedSeats;
        public ResultReactionItem[] items;

        internal const int Choosing = 0, Released = 1, Closed = 2;
        internal static bool KnownPreset(string value) =>
            value is "gg" or "thanks" or "congrats" or "applause" or "handshake";

        internal bool IsValidFor(int seat)
        {
            if (revision != "table-reactions-v1" || ownSeat != seat || seat is < 0 or > 3 ||
                phase is < Choosing or > Closed || items == null || items.Length > 4 ||
                !ValidSeatList(mutedSeats, seat) || !ValidSeatList(reportedSeats, seat) ||
                (!string.IsNullOrEmpty(ownChoice) && !KnownPreset(ownChoice)) ||
                (canChoose && (phase != Choosing || !string.IsNullOrEmpty(ownChoice))))
                return false;
            if (phase == Closed)
                return remainingMilliseconds == 0 && items.Length == 0 && string.IsNullOrEmpty(ownChoice) &&
                    mutedSeats.Length == 0 && reportedSeats.Length == 0;
            if (remainingMilliseconds < 1 || remainingMilliseconds > (phase == Choosing ? 30000 : 120000))
                return false;
            if (phase == Choosing) return items.Length == 0 && reportedSeats.Length == 0;

            var lastSeat = -1;
            var hasOwnItem = false;
            foreach (var item in items)
            {
                if (item == null || item.seat <= lastSeat || item.seat > 3 || !KnownPreset(item.presetId) ||
                    Array.IndexOf(mutedSeats, item.seat) >= 0)
                    return false;
                lastSeat = item.seat;
                if (item.seat != seat) continue;
                if (item.presetId != ownChoice) return false;
                hasOwnItem = true;
            }
            return hasOwnItem == !string.IsNullOrEmpty(ownChoice);
        }

        private static bool ValidSeatList(int[] seats, int ownSeat)
        {
            if (seats == null || seats.Length > 3) return false;
            var last = -1;
            foreach (var seat in seats)
            {
                if (seat <= last || seat > 3 || seat == ownSeat) return false;
                last = seat;
            }
            return true;
        }
    }

#pragma warning restore CS0649, CS8618
    // One local request generation per visible reaction scope. On a loss of
    // authority, never apply a late read or replay a possibly committed write.
    internal sealed class ReactionAuthorityFence
    {
        private long generation;
        internal long Generation => generation;
        internal void Invalidate() => generation++;
        internal bool Accept(long captured, bool authorized) => authorized && captured == generation;
    }

    // Conservative local lease for a single authorized result scope.
    // The server remains the sole authority for release and writes.
    internal sealed class ReactionWindowFence
    {
        private int phase=-1;
        private double deadline,clock=-1;
        private bool clockFault;
        internal double Deadline=>deadline;
        internal bool ClockFault=>clockFault;
        internal void Reset(){phase=-1;deadline=0;clock=-1;clockFault=false;}
        private static bool Finite(double value)=>!double.IsNaN(value)&&!double.IsInfinity(value);
        private bool ObserveClock(double now)
        {
            if(clockFault||!Finite(now)||now<0||now<clock){clockFault=true;return false;}
            clock=now;return true;
        }
        internal bool Accept(ResultReactionView view,double sent,double now)
        {
            if(!ObserveClock(now)||view==null||!Finite(sent)||sent<0||sent>now||
                view.phase<ResultReactionView.Choosing||view.phase>ResultReactionView.Closed||
                view.phase<phase||
                (view.phase==ResultReactionView.Closed?view.remainingMilliseconds!=0:
                    view.remainingMilliseconds<1||view.remainingMilliseconds>(view.phase==ResultReactionView.Choosing?30000:120000)))
                return false;
            double candidate=sent+view.remainingMilliseconds/1000d;
            if(!Finite(candidate))return false;
            deadline=view.phase==phase?Math.Min(deadline,candidate):candidate;
            phase=view.phase;return true;
        }
        internal bool Visible(int expectedPhase,double now)=>
            ObserveClock(now)&&expectedPhase==phase&&phase>=0&&
            (phase==ResultReactionView.Closed||now<deadline);
    }

    // The panel is deliberately not a tactical/live table feature.
    internal static class ResultReactionPanelPolicy
    {
        internal static bool FinishedFree(string mode,int roomPhase,int gamePhase,bool awaiting)=>
            !awaiting&&mode=="free"&&roomPhase==(int)GamePhase.Finished&&gamePhase==(int)GamePhase.Finished;
        internal static bool Choose(ResultReactionView view,string preset)=>
            view is {phase:ResultReactionView.Choosing,canChoose:true}&&ResultReactionView.KnownPreset(preset);
        internal static bool Mute(ResultReactionView view,int seat)=>view is {phase:ResultReactionView.Released}&&
            seat>=0&&seat<=3&&seat!=view.ownSeat&&
            (Array.IndexOf(view.mutedSeats,seat)>=0||Array.Exists(view.items,item=>item.seat==seat));
        internal static bool Report(ResultReactionView view,int seat,string reason)=>
            view is {phase:ResultReactionView.Released}&&seat!=view.ownSeat&&Array.IndexOf(view.mutedSeats,seat)<0&&
            Array.IndexOf(view.reportedSeats,seat)<0&&Array.Exists(view.items,item=>item.seat==seat)&&
            (reason=="harassment"||reason=="suspected-signaling"||reason=="other-policy");
    }
}
