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
}
