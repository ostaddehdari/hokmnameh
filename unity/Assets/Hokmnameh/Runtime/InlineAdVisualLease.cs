using System;

namespace Hokmnameh.Unity
{
    // Fail-closed local visual lease. This is not a trusted billing observation.
    internal sealed class InlineAdVisualLease
    {
        internal enum Surface { Unavailable, Lobby, TournamentDirectory, CompletedResults }
        private Surface surface;
        private Guid? match;
        private bool safe;
        private double observed = -1, expires = -1;
        internal bool Observe(Surface next, Guid? nextMatch, bool foreground, bool blocking, double now)
        {
            bool changed = next != surface || nextMatch != match;
            bool valid = foreground && !blocking && ValidScope(next,nextMatch) && Finite(now) &&
                now >= 0 && now >= observed;
            if (changed || !valid || (observed >= 0 && now-observed > .25d)) Clear();
            surface=next; match=nextMatch; safe=valid; observed=valid?now:-1;
            return expires >= 0;
        }
        internal bool Present(Surface allowed, Guid? expectedMatch, double seconds, double now)
        {
            Clear();
            if (!safe || allowed!=surface || expectedMatch!=match || !Fresh(now) ||
                !Finite(seconds) || seconds<=0 || seconds>120d) return false;
            expires=now+seconds;
            return true;
        }
        internal bool Visible(double now) => safe && expires>=0 && Fresh(now) && now<expires;
        internal void Clear() => expires=-1;
        internal void Reset() { Clear(); safe=false; observed=-1; surface=Surface.Unavailable; match=null; }
        private bool Fresh(double now) => Finite(now) && observed>=0 && now>=observed && now-observed<=.25d;
        private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
        private static bool ValidScope(Surface value, Guid? id) =>
            (value==Surface.Lobby || value==Surface.TournamentDirectory) ? !id.HasValue :
            value==Surface.CompletedResults && id.HasValue && id.Value!=Guid.Empty;
    }
    // Local navigation epoch: an asynchronous creative response may not
    // outlive the exact account-session, route, language or foreground frame.
    // This opaque epoch is not an advertiser credential or billing receipt.
    internal sealed class LobbyInlineAdRoute
    {
        private Guid scope,epoch,pendingTicket,pendingRoute;
        private bool persian;
        private double last=-1,lastSample=-1;
        internal void Reset(){scope=epoch=Guid.Empty;last=lastSample=-1;CancelTicket();}
        // Off-frame requests and responses sample the same monotonic clock as
        // navigation. A rollback between two frames can otherwise appear fresh.
        private bool ClockValid(double now)=>Finite(now)&&now>=0&&now>=lastSample;
        internal static bool Fits(double width,double height) =>
            Finite(width)&&Finite(height)&&width>=144&&height>=72;
        internal static bool FitsViewport(float screenWidth,float screenHeight,float x,float y,float width,float height)
        {
            return SafeAreaLayout.TryClip(screenWidth,screenHeight,x,y,width,height,out var clipped)&&
                Fits((clipped.Right-clipped.Left)*.43d,(clipped.Top-clipped.Bottom)*.10d);
        }
        internal Guid Observe(Guid accountSession,bool safe,bool fa,double now)
        {
            if(accountSession==Guid.Empty||!safe||!ClockValid(now)){Reset();return Guid.Empty;}
            if(epoch==Guid.Empty||scope!=accountSession||persian!=fa||
                last<0||now-last>.25d){epoch=Guid.NewGuid();CancelTicket();}
            scope=accountSession;persian=fa;last=lastSample=now;return epoch;
        }
        internal Guid Capture(double now)
        {
            if(epoch==Guid.Empty||!ClockValid(now)||last<0||now-last>.25d)
            {Reset();return Guid.Empty;}
            lastSample=now;return epoch;
        }
        internal bool Allows(Guid expected,double now) =>
            expected!=Guid.Empty&&expected==Capture(now);
        // A route epoch alone does not distinguish two requests on the
        // same foreground page. Only the newest ticket can be consumed once.
        internal Guid Issue(double now,bool safeNow)
        {
            // A callback can sample the real screen between normal route
            // observations. An unsafe sample invalidates the entire route.
            if(!safeNow){Reset();return Guid.Empty;}
            CancelTicket();pendingRoute=Capture(now);
            if(pendingRoute==Guid.Empty)return Guid.Empty;
            return pendingTicket=Guid.NewGuid();
        }
        internal bool TryConsume(Guid ticket,double now,bool safeNow)
        {
            // Refusal must not leave the old ticket reusable if the actual
            // screen becomes safe before the next per-frame observation.
            if(!safeNow){Reset();return false;}
            if(ticket==Guid.Empty||ticket!=pendingTicket)return false;
            var expected=pendingRoute;CancelTicket();
            return Allows(expected,now);
        }
        private void CancelTicket(){pendingTicket=pendingRoute=Guid.Empty;}
        private static bool Finite(double v)=>!double.IsNaN(v)&&!double.IsInfinity(v);
    }
}
