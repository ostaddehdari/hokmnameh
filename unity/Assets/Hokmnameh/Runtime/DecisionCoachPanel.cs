using System;
using System.Globalization;
using UnityEngine;

namespace Hokmnameh.Unity
{
    public sealed partial class Launcher
    {
        private readonly MatchStatusFa _decisionCoachFa = new MatchStatusFa("DecisionCoachFa");
        private readonly ClassicCardFace _coachCardFace = new ClassicCardFace();
        private GUIStyle _coachRank, _coachRedRank;
        private int _coachDecision;

        private void DrawFinishedDecisionCoach()
        {
            var state = _online.CoachState;
            bool open = state != DecisionCoachState.Closed;
            if (LanButton(open ? "close" : "open", open ? "Close decision review" : "Review my decisions",
                44, _decisionCoachFa))
            {
                if (open) _online.CloseDecisionCoach();
                else
                {
                    _coachDecision = 0;
                    _online.OpenDecisionCoach();
                }
                return;
            }
            if (!open) return;

            switch (state)
            {
                case DecisionCoachState.Loading:
                    CoachLine("requesting", "Requesting your private report…");
                    return;
                case DecisionCoachState.Pending:
                    CoachLine("pending", "The server is reviewing this finished match…");
                    return;
                case DecisionCoachState.Retry:
                    CoachLine("retry-later", "Report not ready. Check again in a few seconds.");
                    var enabled = GUI.enabled;
                    try
                    {
                        GUI.enabled &= _online.CanRetryDecisionCoach;
                        if (LanButton("retry", "Check again", 42, _decisionCoachFa))
                            _online.RetryDecisionCoach();
                    }
                    finally { GUI.enabled = enabled; }
                    return;
                case DecisionCoachState.Unavailable:
                    CoachLine("unavailable", "A decision report is unavailable for this match.");
                    return;
            }

            var report = _online.DecisionCoachReport;
            if (report == null) return;
            CoachMetric("observed", "Manual decisions", Whole(report.observed));
            CoachMetric("inspected", "Decisions sampled", Whole(report.inspected));
            CoachMetric("evaluated", "Decisions scored", Whole(report.summaries.Length));
            CoachLine("simulation", "Estimates compare hypothetical deals and play policies.");
            CoachLine("uncertainty", "Sampling intervals do not measure player skill.");
            if (report.summaries.Length == 0)
            {
                CoachLine("no-decisions", "There were no decisions the model could evaluate.");
                return;
            }

            if (report.summaries.Length > 1) DrawCoachPager(report.summaries.Length);
            _coachDecision = Mathf.Clamp(_coachDecision, 0, report.summaries.Length - 1);
            DrawCoachDecision(report, report.summaries[_coachDecision]);
        }

        private void DrawCoachPager(int count)
        {
            GUILayout.BeginHorizontal();
            bool persian = _lobby?.UsesPersian == true;
            if (persian) DrawCoachMove(+1, count);
            else DrawCoachMove(-1, count);
            GUILayout.Label(Whole(_coachDecision + 1) + " / " + Whole(count), _body, GUILayout.Width(70), GUILayout.Height(42));
            if (persian) DrawCoachMove(-1, count);
            else DrawCoachMove(+1, count);
            GUILayout.EndHorizontal();
        }

        private void DrawCoachMove(int direction, int count)
        {
            bool enabled = GUI.enabled;
            int to = _coachDecision + direction;
            try
            {
                GUI.enabled &= to >= 0 && to < count;
                bool previous = direction < 0;
                if (LanButton(previous ? "prev" : "next", previous ? "Previous decision" : "Next decision", 42,
                    _decisionCoachFa))
                    _coachDecision = to;
            }
            finally { GUI.enabled = enabled; }
        }

        private void DrawCoachDecision(CoachReport report, CoachDecision row)
        {
            CoachMetric(row.IsTrump ? "trump-round" : "card-round",
                row.IsTrump ? "Trump choice, round" : "Card choice, round", Whole(row.round));
            CoachLine(row.IsTrump ? "match-horizon" : "round-horizon",
                row.IsTrump ? "Estimate for winning the match" : "Estimate for winning this round");

            if (row.quality?.coach is { } choices)
            {
                DrawCoachFace("chosen-card", "You selected", choices.selectedValue, row.IsTrump);
                DrawCoachFace("best-card", "Highest model estimate", choices.modelBestValue, row.IsTrump);
                switch (choices.tip)
                {
                    case 1: CoachLine("tip-forced", "Only one card was legal. There was no alternative."); break;
                    case 2: CoachLine("tip-lead", "When leading, compare which suit to open."); break;
                    case 3: CoachLine("tip-follow", "Follow the led suit, then compare its legal ranks."); break;
                    case 4: CoachLine("tip-void", "When void, compare discarding with playing trump."); break;
                    case 5: CoachLine("tip-trump", "Compare trump suits using only your initial five cards."); break;
                }
            }
            else if (row.IsTrump && row.quality != null)
            {
                foreach (var option in row.quality.options)
                {
                    if (option.chosen) DrawCoachFace("chosen-card", "You selected", option.ordinal, true);
                    if (option.best) DrawCoachFace("best-card", "Highest model estimate", option.ordinal, true);
                }
            }

            CoachMetric("chosen-estimate", "Your choice", Percent(row.chosenEstimate));
            CoachMetric("best-estimate", "Best estimate", Percent(row.bestEstimate));
            CoachMetric("chosen-range", "95% sampling interval for your choice", Range(row.chosenLower, row.chosenUpper));
            if (row.quality == null) return;

            var gap = row.quality.headroom;
            CoachMetric("gap", "Estimated gap (percentage points)", Points(gap.estimate));
            CoachMetric("gap-range", "Gap interval (percentage points)", Range(gap.lower, gap.upper, asPoints: true));
            if (gap.lower <= 0 && gap.estimate > 0) CoachLine("overlap", "The model cannot distinguish these choices confidently.");
            DrawCoachComparison(report, row.kind);
        }

        private void DrawCoachComparison(CoachReport report, int kind)
        {
            // Compare only the same horizon, and only when there are at least
            // two scored decisions in each half. This is a match-local view.
            int count = 0;
            foreach (var item in report.summaries)
                if (item.kind == kind && item.quality != null) count++;
            if (count < 4) return;

            double early = 0, late = 0;
            int half = count / 2, index = 0;
            foreach (var item in report.summaries)
            {
                if (item.kind != kind || item.quality == null) continue;
                if (index++ < half) early += item.quality.headroom.estimate;
                else late += item.quality.headroom.estimate;
            }
            CoachMetric("early-gap", "Early sampled mean gap (points)", Points(early / half));
            CoachMetric("late-gap", "Later sampled mean gap (points)", Points(late / (count - half)));
            CoachLine("small-sample", "This small match sample is not a long-term trend.");
        }

        private void DrawCoachFace(string key, string english, int value, bool suitOnly)
        {
            GUILayout.BeginHorizontal();
            bool persian = _lobby?.UsesPersian == true;
            if (persian) DrawCoachSymbol(value, suitOnly);
            CoachLine(key, english, 42);
            if (!persian) DrawCoachSymbol(value, suitOnly);
            GUILayout.EndHorizontal();
        }

        private void DrawCoachSymbol(int value, bool suitOnly)
        {
            var area = GUILayoutUtility.GetRect(68f, 42f, GUILayout.Width(68f));
            if (Event.current.type != EventType.Repaint) return;
            _coachRank ??= new GUIStyle(_body);
            if (_coachRedRank == null)
            {
                _coachRedRank = new GUIStyle(_body);
                _coachRedRank.normal.textColor = new Color(1f, .51f, .53f);
            }
            if (suitOnly)
            {
                var tint = value is 1 or 2 ? _coachRedRank.normal.textColor : _coachRank.normal.textColor;
                _coachCardFace.DrawSymbol(new Rect(area.center.x - 10, area.center.y - 10, 20, 20), value, tint);
            }
            else _coachCardFace.Draw(area, value, _coachRank, _coachRedRank);
        }

        private void CoachLine(string key, string english, int height = 34) =>
            LanLine(key, english, _body, height, _decisionCoachFa);

        private void CoachMetric(string key, string english, string value)
        {
            GUILayout.BeginHorizontal();
            bool persian = _lobby?.UsesPersian == true;
            if (persian) DrawCoachValue(value);
            CoachLine(key, english);
            if (!persian) DrawCoachValue(value);
            GUILayout.EndHorizontal();
        }

        private void DrawCoachValue(string value) => GUILayout.Label(value, _body,
            GUILayout.Width(132), GUILayout.Height(34));

        private static string Whole(int value) => value.ToString(CultureInfo.InvariantCulture);
        private static string Points(double value) => (100 * value).ToString("0.0", CultureInfo.InvariantCulture);
        private static string Percent(double value) => Points(value) + "%";
        private static string Range(double lower, double upper, bool asPoints = false) =>
            (asPoints ? Points(lower) : Percent(lower)) + " – " + (asPoints ? Points(upper) : Percent(upper));
    }
}
