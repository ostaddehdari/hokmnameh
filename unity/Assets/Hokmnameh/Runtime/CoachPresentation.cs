using System;
using System.Globalization;
using Hokmnameh.Core;

namespace Hokmnameh.Unity
{
#pragma warning disable CS0649, CS8618
    [Serializable] internal sealed class CoachEstimate
    {
        public double estimate, lower, upper;

        internal bool IsProbability() => lower >= 0 && lower <= estimate && estimate <= upper && upper <= 1;
    }

    [Serializable] internal sealed class CoachOption
    {
        public int ordinal;
        public bool chosen, best;
        public CoachEstimate winRate;
    }

    [Serializable] internal sealed class CoachChoice
    {
        public int selectedValue, modelBestValue, tip;
    }

    [Serializable] internal sealed class CoachQuality
    {
        public long beforeSequence;
        public int round, kind, horizon, samples;
        public string model;
        public CoachEstimate headroom;
        public CoachOption[] options;
        public CoachChoice coach;

        internal bool IsValidFor(CoachDecision row, bool expectsLabels)
        {
            if (beforeSequence != row.beforeSequence || round != row.round || kind != row.kind ||
                horizon != (row.IsTrump ? 1 : 0) || samples != row.samples || model != row.model ||
                headroom == null || !headroom.IsProbability() ||
                Math.Abs(headroom.estimate - (row.bestEstimate - row.chosenEstimate)) > 1e-9 ||
                options == null || options.Length is < 1 or > 13 || (row.IsTrump && options.Length != 4))
                return false;

            int selected = -1, best = -1;
            for (int i = 0; i < options.Length; i++)
            {
                var option = options[i];
                if (option == null || option.ordinal != i || option.winRate == null ||
                    !option.winRate.IsProbability() || option.winRate.estimate > row.bestEstimate)
                    return false;
                if (option.chosen)
                {
                    if (selected >= 0 || option.winRate.estimate != row.chosenEstimate ||
                        option.winRate.lower != row.chosenLower || option.winRate.upper != row.chosenUpper)
                        return false;
                    selected = i;
                }
                if (option.best)
                {
                    if (best >= 0 || option.winRate.estimate != row.bestEstimate) return false;
                    best = i;
                }
            }
            if (selected < 0 || best < 0) return false;
            if (!expectsLabels) return coach == null;
            if (coach == null) return false;
            if (row.IsTrump) return coach.tip == 5 && coach.selectedValue == selected && coach.modelBestValue == best;
            if ((uint)coach.selectedValue >= 52u || (uint)coach.modelBestValue >= 52u ||
                coach.selectedValue.CompareTo(coach.modelBestValue) != selected.CompareTo(best))
                return false;
            return coach.tip switch
            {
                1 => options.Length == 1,
                2 or 4 => options.Length > 1,
                3 => options.Length > 1 &&
                    HokmGame.SuitOf(coach.selectedValue) == HokmGame.SuitOf(coach.modelBestValue),
                _ => false
            };
        }
    }

    [Serializable] internal sealed class CoachDecision
    {
        public long beforeSequence;
        public int round, kind, samples;
        public string model;
        public double chosenEstimate, bestEstimate, chosenLower, chosenUpper;
        public CoachQuality quality;

        internal bool IsTrump => kind == 0;

        internal bool IsValid(long terminalVersion, bool expectsQuality, bool expectsLabels) =>
            beforeSequence > 0 && beforeSequence < terminalVersion && round is >= 1 and <= 13 &&
            kind is 0 or 1 && samples == 128 &&
            model == (IsTrump ? "classic-match-uniform-first-five-low-rank-v1" : "classic-round-uniform-low-rank-v1") &&
            chosenLower >= 0 && chosenLower <= chosenEstimate && chosenEstimate <= chosenUpper && chosenUpper <= 1 &&
            bestEstimate >= chosenEstimate && bestEstimate <= 1 &&
            (expectsQuality ? quality != null && quality.IsValidFor(this, expectsLabels) : quality == null);
    }

    [Serializable] internal sealed class CoachReport
    {
        public string modelVersion, observationVersion, status, expiresAt;
        public int observed, inspected;
        public CoachDecision[] summaries;

        [NonSerialized] internal DateTimeOffset Expiry;

        // The API serializes a PostgreSQL UTC DateTimeOffset. A date-only,
        // local-zone or culture-specific value cannot authorize cached visibility.
        private static readonly string[] UtcExpiryFormats = {
            "yyyy-MM-dd'T'HH:mm:sszzz","yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz",
            "yyyy-MM-dd'T'HH:mm:ss'Z'","yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"
        };
        private static bool TryUtcExpiry(string value,out DateTimeOffset expiry)
        {
            expiry=default;
            return !string.IsNullOrEmpty(value)&&value.Length>=20&&value.Length<=33&&
                (value.EndsWith("Z",StringComparison.Ordinal)||value.EndsWith("+00:00",StringComparison.Ordinal))&&
                DateTimeOffset.TryParseExact(value,UtcExpiryFormats,CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal,out expiry)&&expiry.Offset==TimeSpan.Zero;
        }

        internal bool IsValid(long terminalVersion, DateTimeOffset now)
        {
            Expiry=default;
            if (terminalVersion is < 1 or > 2048) return false;
            bool hasLabels = modelVersion == "classic-seat-coach-report-v3";
            bool hasQuality = hasLabels || modelVersion == "classic-seat-quality-report-v2";
            if ((!hasQuality && modelVersion != "classic-seat-baseline-report-v1") ||
                observationVersion != "hokmnameh-decision-observation-v2" ||
                !TryUtcExpiry(expiresAt,out var expiry) ||
                expiry <= now || expiry-now>TimeSpan.FromDays(8))
                return false;
            if (status is "pending" or "unavailable")
            {
                if (observed!=0||inspected!=0||(summaries!=null&&summaries.Length!=0))return false;
                Expiry=expiry;return true;
            }
            if (status != "ready" || observed < 0 || observed >= terminalVersion || inspected < 0 ||
                inspected > observed || inspected > 8 || summaries == null || summaries.Length > inspected)
                return false;
            long previous = 0;
            foreach (var row in summaries)
            {
                if (row == null || row.beforeSequence <= previous ||
                    !row.IsValid(terminalVersion, hasQuality, hasLabels)) return false;
                previous = row.beforeSequence;
            }
            Expiry=expiry;return true;
        }
    }

#pragma warning restore CS0649, CS8618

    // A cached private report may never regain visibility after expiry.
    // Bind the validated server UTC expiry to a monotonic duration at receipt;
    // a local wall-clock rollback cannot prolong that duration.
    internal sealed class CoachReportLifetime
    {
        private DateTimeOffset expires;
        private double deadline,last;
        private bool active;
        private static bool Finite(double value)=>!double.IsNaN(value)&&!double.IsInfinity(value);
        internal bool Start(DateTimeOffset utcNow,double monotonicNow,DateTimeOffset serverExpiry)
        {
            Reset();
            double seconds=(serverExpiry-utcNow).TotalSeconds;
            if(!Finite(monotonicNow)||monotonicNow<0||seconds<=0||seconds>8d*24d*60d*60d)return false;
            double end=monotonicNow+seconds;
            if(!Finite(end)||end<=monotonicNow)return false;
            expires=serverExpiry;deadline=end;last=monotonicNow;active=true;return true;
        }
        internal bool Current(DateTimeOffset utcNow,double monotonicNow)
        {
            if(!active)return false;
            if(!Finite(monotonicNow)||monotonicNow<last||monotonicNow>=deadline||utcNow>=expires)
            {Reset();return false;}
            last=monotonicNow;return true;
        }
        internal void Reset(){active=false;expires=default;deadline=last=0;}
    }

    internal static class CoachPresentation
    {
        // Pure display policy also used by the synthetic hosted HTTP fixture.
        // Server still owns original-seat finality, model and authorization.
        internal static bool FinishedScope(string mode, bool started, int roomPhase, int gamePhase,
            int seat, int ownerSeat, long version, long acceptedVersion, bool awaiting) =>
            started && !awaiting && (mode == "free" || mode == "practice") &&
            roomPhase == (int)GamePhase.Finished && gamePhase == (int)GamePhase.Finished &&
            seat >= 0 && seat <= 3 && seat == ownerSeat &&
            version >= 1 && version <= 2048 && version == acceptedVersion;

        internal static bool TryChoice(CoachDecision row, out int selected, out int best, out int tip)
        {
            selected = best = -1; tip = 0;
            if (row?.quality?.coach is { } labels)
            {
                selected=labels.selectedValue; best=labels.modelBestValue; tip=labels.tip;
                return true;
            }
            if (row == null || !row.IsTrump || row.quality?.options == null) return false;
            foreach (var option in row.quality.options)
            {
                if (option.chosen) selected=option.ordinal;
                if (option.best) best=option.ordinal;
            }
            return selected >= 0 && best >= 0;
        }

        internal static bool Inconclusive(CoachDecision row) =>
            row?.quality?.headroom is { } gap && gap.estimate > 0 && gap.lower <= 0;

        internal static bool TryCompare(CoachReport report, int kind, out double early, out double late)
        {
            early=late=0;
            if (report == null || report.status != "ready" || report.summaries == null || kind is < 0 or > 1)
                return false;
            int count=0;
            foreach (var row in report.summaries)
                if (row.kind == kind && row.quality != null) count++;
            if (count < 4) return false;
            int half=count/2, index=0;
            foreach (var row in report.summaries)
            {
                if (row.kind != kind || row.quality == null) continue;
                if (index++ < half) early += row.quality.headroom.estimate;
                else late += row.quality.headroom.estimate;
            }
            early/=half; late/=count-half;
            return true;
        }
        // Only local, already-formatted numeric metrics enter this adapter.
        // Keep invariant strings for English/fallback and the model untouched.
        internal static bool TryPersianMetric(string invariant,out string logical)
        {
            logical=string.Empty;
            if(string.IsNullOrEmpty(invariant)||invariant.Length>32)return false;
            var chars=invariant.ToCharArray();bool digit=false;
            for(int i=0;i<chars.Length;i++)
            {
                char c=chars[i];
                if(c>='0'&&c<='9'){chars[i]=(char)('\u06f0'+c-'0');digit=true;}
                else if(c=='.')chars[i]='\u066b';
                else if(c=='%')chars[i]='\u066a';
                else if(c!=' '&&c!='/'&&c!='–'&&c!='-')return false;
            }
            if(!digit)return false;
            var candidate=new string(chars);
            if(!LegacyPersianVisual.TryShape(candidate,out _))return false;
            logical=candidate;return true;
        }
        internal static string Whole(int value) => value.ToString(CultureInfo.InvariantCulture);
        internal static string Points(double value) => (100 * value).ToString("0.0", CultureInfo.InvariantCulture);
        internal static string Percent(double value) => Points(value) + "%";
        internal static string Range(double lower, double upper, bool asPoints = false) =>
            (asPoints ? Points(lower) : Percent(lower)) + " – " + (asPoints ? Points(upper) : Percent(upper));
    }
}
