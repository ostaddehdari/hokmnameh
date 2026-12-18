using System;
using Hokmnameh.Core.Arena;
namespace Hokmnameh.Unity
{
    internal static class ArenaPresentationPolicy
    {
        // Local teaching is available in Editor, or in explicitly diagnostic
        // staging Android candidates only. No public/production Arena route.
        internal static bool CanOpenLocalLesson(bool editor,bool androidDevelopment,bool diagnostics,bool staging)=>
            editor||(androidDevelopment&&diagnostics&&staging);
        internal static bool CanInteractLocalLesson(bool eligible,bool foreground,bool interactiveViewport)=>
            eligible&&foreground&&interactiveViewport;
        internal static bool Has(ArenaSeatSnapshot view,ArenaActionKind kind) =>
            view!=null&&view.Phase!=ArenaPhase.Finished&&view.RemainingMs>0&&Array.IndexOf(view.AvailableActions,kind)>=0;
        internal static bool CanConfirm(ArenaSeatSnapshot view,int expectedSeat,int revision,ArenaActionKind kind,int value) =>
            view!=null&&view.YourSeat==expectedSeat&&view.Revision==revision&&Has(view,kind)&&(kind switch
            {
                ArenaActionKind.ChooseTrump=>value>=0&&value<=3&&value!=view.RejectedTrump,
                ArenaActionKind.PlayCard=>value>=0&&value<52&&Array.IndexOf(view.Hand,value)>=0&&Array.IndexOf(view.LegalCards,value)>=0,
                ArenaActionKind.BreakSuit=>view.YourCharges>=2&&value>=0&&value<52&&Array.IndexOf(view.Hand,value)>=0&&Array.IndexOf(view.BreakSuitCards,value)>=0,
                ArenaActionKind.DelegateTrump or ArenaActionKind.VetoTrump or ArenaActionKind.TransferLead=>view.YourCharges>=1&&value==-1,
                ArenaActionKind.Pass=>value==-1,
                _=>false
            });
        // Confirmation displays only an explicitly selected and still legal
        // card in the caller's private seat projection, never another hand.
        internal static bool TryConfirmationCard(ArenaSeatSnapshot view,int seat,int revision,ArenaActionKind kind,int value,out int card)
        {
            card=-1;
            if((kind!=ArenaActionKind.PlayCard&&kind!=ArenaActionKind.BreakSuit)||
                !CanConfirm(view,seat,revision,kind,value))return false;
            card=value;return true;
        }
        internal static int SecondsRemaining(ArenaSeatSnapshot view)=>
            view==null||view.Phase==ArenaPhase.Finished||view.RemainingMs<=0?0:(int)((Math.Min(30000L,view.RemainingMs)+999)/1000);
        internal static bool IsPower(ArenaActionKind kind)=>kind==ArenaActionKind.VetoTrump||kind==ArenaActionKind.DelegateTrump||
            kind==ArenaActionKind.TransferLead||kind==ArenaActionKind.BreakSuit;
    }

    // BreakSuit is a charge-spending mode, not a persistent preference.
    // Even before a card has been selected, bind the explicit opt-in to a
    // seat/revision with a legal own BreakSuit card. An invalid observation
    // consumes the opt-in; returning to an old projection cannot revive it.
    internal sealed class ArenaBreakDraft
    {
        private int seat=-1,revision=-1;
        private static bool CanArm(ArenaSeatSnapshot view,int expectedSeat,int expectedRevision)
        {
            if(view==null||view.YourSeat!=expectedSeat||view.Revision!=expectedRevision||
                view.BreakSuitCards==null)return false;
            foreach(int card in view.BreakSuitCards)
                if(ArenaPresentationPolicy.CanConfirm(view,expectedSeat,expectedRevision,ArenaActionKind.BreakSuit,card))return true;
            return false;
        }
        internal bool TryArm(ArenaSeatSnapshot view,int expectedSeat)
        {
            Reset();
            if(view==null||!CanArm(view,expectedSeat,view.Revision))return false;
            seat=expectedSeat;revision=view.Revision;return true;
        }
        internal bool Active(ArenaSeatSnapshot view,int expectedSeat)
        {
            if(seat>=0&&seat==expectedSeat&&CanArm(view,seat,revision))return true;
            Reset();return false;
        }
        internal void Reset(){seat=revision=-1;}
    }

    // Only public action metadata, not the actor's hand, value, legal choices or
    // charges, may control a decorative highlight. No automatic replay after gap.
    internal sealed class ArenaPowerCue
    {
        private int revision=-1;
        private long until, clock=-1;
        private int actor=-1;
        private ArenaActionKind? active;
        private void Clear(){active=null;until=0;actor=-1;}
        internal void Reset(){revision=-1;clock=-1;Clear();}
        private bool SameReceipt(ArenaActionReceipt? action)=>
            active.HasValue&&action is ArenaActionReceipt receipt&&!receipt.IsTimeout&&
            receipt.Revision==revision&&receipt.Kind==active.Value&&receipt.Seat==actor;
        internal void Observe(int currentRevision,ArenaActionReceipt? action,long now)
        {
            if(now<clock||now<0||currentRevision<revision||currentRevision<1){Clear();return;}
            clock=now;
            if(currentRevision==revision)
            {
                if(!SameReceipt(action)||now>=until)Clear();
                return;
            }
            bool contiguous=revision>=1&&(long)currentRevision==(long)revision+1;
            revision=currentRevision;Clear();
            // First view/resume and skipped revisions establish a baseline;
            // a retained public receipt is not a newly observed action.
            if(contiguous&&action is ArenaActionReceipt receipt&&receipt.Revision==currentRevision&&!receipt.IsTimeout&&
                receipt.Seat>=0&&receipt.Seat<4&&ArenaPresentationPolicy.IsPower(receipt.Kind)&&now<=long.MaxValue-500)
            {active=receipt.Kind;actor=receipt.Seat;until=now+500;}
        }
        internal bool Highlight(int currentRevision,ArenaActionReceipt? action,long now,bool effects,bool reducedMotion)
        {
            if(now<clock||now<0){Clear();return false;}
            clock=now;
            // Once hidden by a preference or expiry, this receipt must not
            // reappear if effects are enabled again on the same revision.
            if(!effects||reducedMotion||now>=until||currentRevision!=revision||!SameReceipt(action)){Clear();return false;}
            return true;
        }
    }
}
