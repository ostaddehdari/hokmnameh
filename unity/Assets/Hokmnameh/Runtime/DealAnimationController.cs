using Hokmnameh.Core;
using UnityEngine;

namespace Hokmnameh.Unity
{
    // Bounded presentation timeline based only on authority-confirmed public deal cursors.
    // It never receives card faces, mutates a snapshot, sends a command or blocks legal action.
    internal sealed class DealAnimationController
    {
        private const string Preference = "Hokmnameh.DealMotion";
        private static readonly string[] Stages = { "Initial deal · 5", "Second deal · 4", "Final deal · 4" };
        private static readonly float[] Seconds = { 0f, .26f, .55f, .82f };
        private static readonly float[] CutSeconds = { 0f, .14f, .28f, .42f };
        private static readonly float[] ShuffleSeconds = { 0f, .18f, .34f, .52f };
        private double _shuffleStart, _shuffleEnd, _cutStart, _cutEnd;
        private bool _cutPendingSeen, _awaitingBaseline;
        private int _skipFrame = -1;
        private readonly double[] _start = new double[3];
        private readonly double[] _end = new double[3];
        private int _round, _seat = -1, _lastStage = -1, _speed = -1;

        public void Reset()
        {
            _round = 0;
            _seat = -1;
            _lastStage = -1;
            _awaitingBaseline = false;
            SuppressMotion();
        }

        public int Speed
        {
            get
            {
                if (_speed < 0) _speed = Mathf.Clamp(PlayerPrefs.GetInt(Preference, 2), 0, Seconds.Length - 1);
                return _speed;
            }
        }

        public void SetSpeed(int next)
        {
            if (next < 0 || next >= Seconds.Length || next == Speed) return;
            _speed = next;
            SkipNow();
            PlayerPrefs.SetInt(Preference, _speed);
            PlayerPrefs.Save();
        }

        public void SkipNow()
        {
            _skipFrame = Time.frameCount;
            SuppressMotion();
        }

        public void RequireFreshBaseline()
        {
            SuppressMotion();
            _awaitingBaseline = true;
        }

        public void NotePendingCut()
        {
            ClearTimeline();
            _awaitingBaseline = false;
            _cutPendingSeen = true;
        }

        public void SuppressMotion()
        {
            _cutPendingSeen = false;
            ClearTimeline();
        }

        private void ClearTimeline()
        {
            _shuffleStart = 0;
            _shuffleEnd = 0;
            _cutStart = 0;
            _cutEnd = 0;
            System.Array.Clear(_start, 0, _start.Length);
            System.Array.Clear(_end, 0, _end.Length);
        }

        public void Observe(int round, int seat, int cursor, int cutIndex, GamePhase phase,
            bool publicPlayStarted, bool offlinePractice, double now)
        {
            // A pending marker is not a confirmation. It can survive a temporary waiting
            // snapshot, but will be consumed only by the next usable public deal snapshot.
            if (phase == GamePhase.Waiting)
            {
                ClearTimeline();
                return;
            }
            if (round <= 0 || seat < 0 || seat > 3 || phase == GamePhase.Finished)
            {
                Reset();
                return;
            }

            int stage = cursor == E04DealPlan.Cursor(0) ? 0 :
                cursor == E04DealPlan.Cursor(1) ? 1 : cursor == E04DealPlan.Cursor(2) ? 2 : -1;
            if (stage < 0 || (stage == 0 && phase != GamePhase.ChoosingTrump && phase != GamePhase.DealingSecond) ||
                (stage == 1 && phase != GamePhase.DealingFinal) || (stage == 2 && phase != GamePhase.Playing))
                return;

            if (_awaitingBaseline)
            {
                // A fresh usable snapshot after a gap is the present, not a list
                // of animations to catch up on. Only future observed transitions play.
                _awaitingBaseline = false;
                _round = round; _seat = seat; _lastStage = stage;
                return;
            }

            bool newRound = _round != round || _seat != seat;
            bool sawFirstDeal = newRound && stage == 0 && phase == GamePhase.ChoosingTrump;
            bool showConfirmedCut = _cutPendingSeen && sawFirstDeal && cutIndex >= 1 && cutIndex <= 51;
            // Do not play a shuffle for an online/LAN late join that did not see the cut pending.
            bool showShuffle = showConfirmedCut || (offlinePractice && sawFirstDeal);
            _cutPendingSeen = false;
            if (newRound)
            {
                Reset();
                _round = round; _seat = seat;
                // A late join or reconnect may already be past the first packet. Don't replay
                // deals the client didn't see begin; present the authoritative state immediately.
                if (stage > 0 || phase != GamePhase.ChoosingTrump) { _lastStage = stage; return; }
            }

            if (publicPlayStarted)
            {
                SuppressMotion();
                _lastStage = Mathf.Max(_lastStage, stage);
                return;
            }
            if (stage <= _lastStage) return;

            double next = _lastStage >= 0 ? System.Math.Max(now, _end[_lastStage]) : now;
            if (_speed > 0 && _skipFrame != Time.frameCount)
            {
                if (showShuffle)
                {
                    _shuffleStart = next;
                    _shuffleEnd = next + ShuffleSeconds[_speed];
                    next = _shuffleEnd;
                }
                if (showConfirmedCut)
                {
                    _cutStart = next;
                    _cutEnd = next + CutSeconds[_speed];
                    next = _cutEnd;
                }
                for (int i = _lastStage + 1; i <= stage; i++)
                {
                    _start[i] = next;
                    next += Seconds[_speed];
                    _end[i] = next;
                }
            }
            _lastStage = stage;
        }

        public void Draw(Rect table, int hakem, int ownSeat, double now, bool persian, System.Action<Rect, string, bool> label, CardBackPalette back)
        {
            if (hakem < 0 || hakem > 3 || ownSeat < 0 || ownSeat > 3 || _speed <= 0) return;
            if (now >= _shuffleStart && now < _shuffleEnd)
            {
                DrawShuffle(table, (float)((now - _shuffleStart) / (_shuffleEnd - _shuffleStart)), back);
                return;
            }
            if (now >= _cutStart && now < _cutEnd)
            {
                label(new Rect(table.center.x - 100, table.center.y - 54, 200, 26), "Cut confirmed", persian);
                DrawConfirmedCut(table, (float)((now - _cutStart) / (_cutEnd - _cutStart)), back);
                return;
            }
            for (int stage = 0; stage <= _lastStage; stage++)
            {
                if (now < _start[stage] || now >= _end[stage]) continue;
                float time = (float)((now - _start[stage]) / (_end[stage] - _start[stage]));
                int count = E04DealPlan.PacketSize(stage);
                label(new Rect(table.center.x - 100, table.center.y - 44, 200, 26), Stages[stage], persian);
                for (int order = 0; order < 4; order++)
                {
                    int relative = (E04DealPlan.Seat(hakem, order) - ownSeat + 4) % 4;
                    var target = relative == 0 ? new Vector2(.5f, .78f) : relative == 1 ? new Vector2(.18f, .5f) :
                        relative == 2 ? new Vector2(.5f, .24f) : new Vector2(.82f, .5f);
                    for (int card = 0; card < count; card++)
                    {
                        float start = (order * count + card) * .028f;
                        if (time < start || time >= start + .33f) continue;
                        float travel = Mathf.SmoothStep(0f, 1f, (time - start) / .33f);
                        var end = MatchTableView.ProjectTablePoint(table, target);
                        end.x += (card - (count - 1) * .5f) * 3f;
                        var point = Vector2.Lerp(table.center, end, travel);
                        CardBackPainter.Draw(new Rect(point.x - 9f, point.y - 13f, 18f, 26f), back);
                    }
                }
                return;
            }
        }

        private static void DrawShuffle(Rect table, float time, CardBackPalette back)
        {
            // Fixed backs riffle toward center. No card order, cut index, or RNG feeds this cue.
            var center = table.center;
            float spread = Mathf.Min(53f, table.width * .14f);
            for (int i = 0; i < 3; i++)
            {
                float t = Mathf.Clamp01((time - i * .12f) / .76f);
                float slide = spread * (1f - Mathf.SmoothStep(0f, 1f, t));
                float lift = Mathf.Sin(t * Mathf.PI) * (8f + 2f * i);
                CardBackPainter.Draw(new Rect(center.x - 16f - slide, center.y - 22f + lift - 2f * i, 32f, 44f), back);
                CardBackPainter.Draw(new Rect(center.x - 16f + slide, center.y - 22f - lift - 2f * i, 32f, 44f), back);
            }
        }

        private static void DrawConfirmedCut(Rect table, float time, CardBackPalette back)
        {
            // Move two decorative backs only. The physical cut index is not a visual input.
            float separation = Mathf.Sin(Mathf.PI * time) * Mathf.Min(50f, table.width * .11f);
            var center = table.center;
            CardBackPainter.Draw(new Rect(center.x - separation - 18, center.y - 18, 30, 42), back);
            CardBackPainter.Draw(new Rect(center.x + separation - 12, center.y - 22, 30, 42), back);
        }

    }
}
