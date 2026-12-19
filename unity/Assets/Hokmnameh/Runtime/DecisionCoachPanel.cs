using System;
using UnityEngine;

namespace Hokmnameh.Unity
{
    public sealed partial class Launcher
    {
        private readonly MatchStatusFa _decisionCoachFa = new MatchStatusFa("DecisionCoachFa");
        private readonly ClassicCardFace _coachCardFace = new ClassicCardFace();
        private GUIStyle _coachRank, _coachRedRank, _coachFaValue;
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
            DrawCoachValue(Whole(_coachDecision + 1) + " / " + Whole(count),70,42);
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

            if (CoachPresentation.TryChoice(row,out var selected,out var best,out var tip))
            {
                DrawCoachFace("chosen-card", "You selected", selected, row.IsTrump);
                DrawCoachFace("best-card", "Highest model estimate", best, row.IsTrump);
                switch (tip)
                {
                    case 1: CoachLine("tip-forced", "Only one card was legal. There was no alternative."); break;
                    case 2: CoachLine("tip-lead", "When leading, compare which suit to open."); break;
                    case 3: CoachLine("tip-follow", "Follow the led suit, then compare its legal ranks."); break;
                    case 4: CoachLine("tip-void", "When void, compare discarding with playing trump."); break;
                    case 5: CoachLine("tip-trump", "Compare trump suits using only your initial five cards."); break;
                }
            }
            CoachMetric("chosen-estimate", "Your choice", Percent(row.chosenEstimate));
            CoachMetric("best-estimate", "Best estimate", Percent(row.bestEstimate));
            CoachMetric("chosen-range", "95% sampling interval for your choice", Range(row.chosenLower, row.chosenUpper));
            if (row.quality == null) return;

            var gap = row.quality.headroom;
            CoachMetric("gap", "Estimated gap (percentage points)", Points(gap.estimate));
            CoachMetric("gap-range", "Gap interval (percentage points)", Range(gap.lower, gap.upper, asPoints: true));
            if (CoachPresentation.Inconclusive(row)) CoachLine("overlap", "The model cannot distinguish these choices confidently.");
            DrawCoachComparison(report, row.kind);
        }

        private void DrawCoachComparison(CoachReport report, int kind)
        {
            if (!CoachPresentation.TryCompare(report,kind,out var early,out var late)) return;
            CoachMetric("early-gap", "Early sampled mean gap (points)", Points(early));
            CoachMetric("late-gap", "Later sampled mean gap (points)", Points(late));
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
            // A full interval is more important than putting all metrics in
            // two narrow columns. Keep both bounds on a dedicated row.
            if(value.Contains(" – "))
            {
                CoachLine(key,english);
                DrawCoachValue(value,0,34);
                return;
            }
            GUILayout.BeginHorizontal();
            bool persian = _lobby?.UsesPersian == true;
            if (persian) DrawCoachValue(value);
            CoachLine(key, english);
            if (!persian) DrawCoachValue(value);
            GUILayout.EndHorizontal();
        }

        private void DrawCoachValue(string value,float width=132,float height=34)
        {
            var style=_body;var display=value;
            if(_lobby?.UsesPersian==true&&CoachPresentation.TryPersianMetric(value,out var logical)&&
                LegacyPersianFont.TryVisual(logical,out var visual,out var font))
            {
                _coachFaValue??=new GUIStyle(_body){richText=false,fontStyle=FontStyle.Normal};
                _coachFaValue.font=font;style=_coachFaValue;display=visual;
            }
            // Invariant English numeric fallback still preserves the value
            // when the bundled Persian font is unavailable.
            if(width>0)GUILayout.Label(display,style,GUILayout.Width(width),GUILayout.Height(height));
            else GUILayout.Label(display,style,GUILayout.ExpandWidth(true),GUILayout.Height(height));
        }

        private static string Whole(int value) => CoachPresentation.Whole(value);
        private static string Points(double value) => CoachPresentation.Points(value);
        private static string Percent(double value) => CoachPresentation.Percent(value);
        private static string Range(double lower, double upper, bool asPoints = false) => CoachPresentation.Range(lower,upper,asPoints);
    }
}
