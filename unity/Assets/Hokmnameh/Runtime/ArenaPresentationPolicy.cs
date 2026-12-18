using System;
using Hokmnameh.Core.Arena;
namespace Hokmnameh.Unity
{
    internal static class ArenaPresentationPolicy
    {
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
        internal static int SecondsRemaining(ArenaSeatSnapshot view)=>
            view==null||view.Phase==ArenaPhase.Finished||view.RemainingMs<=0?0:(int)Math.Min(30,(view.RemainingMs+999)/1000);
        internal static bool IsPower(ArenaActionKind kind)=>kind==ArenaActionKind.VetoTrump||kind==ArenaActionKind.DelegateTrump||
            kind==ArenaActionKind.TransferLead||kind==ArenaActionKind.BreakSuit;
    }

    // Only public action metadata, not the actor's hand, value, legal choices or
    // charges, may control a decorative highlight. No automatic replay after gap.
    internal sealed class ArenaPowerCue
    {
        private int revision=-1;
        private long until, clock=-1;
        private ArenaActionKind? active;
        internal void Reset(){revision=-1;until=0;clock=-1;active=null;}
        internal void Observe(int currentRevision,ArenaActionReceipt? action,long now)
        {
            if(now<clock||now<0||currentRevision<revision){active=null;until=0;return;}
            clock=now;
            if(currentRevision==revision)return;
            revision=currentRevision;active=null;until=0;
            if(action is ArenaActionReceipt receipt&&receipt.Revision==currentRevision&&!receipt.IsTimeout&&
                ArenaPresentationPolicy.IsPower(receipt.Kind)&&now<=long.MaxValue-500)
            {active=receipt.Kind;until=now+500;}
        }
        internal bool Highlight(int currentRevision,ArenaActionReceipt? action,long now,bool effects,bool reducedMotion)
        {
            if(now<clock||now<0){active=null;until=0;return false;}
            clock=now;
            return effects&&!reducedMotion&&currentRevision==revision&&now<until&&active.HasValue&&
                action is ArenaActionReceipt receipt&&!receipt.IsTimeout&&receipt.Revision==revision&&receipt.Kind==active.Value;
        }
    }
}
