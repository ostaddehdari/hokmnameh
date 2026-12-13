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
        private readonly DealAnimationTimeline _timeline = new DealAnimationTimeline();
        private int _speed = -1;

        public void Reset() => _timeline.Reset();

        public int Speed
        {
            get
            {
                if (_speed < 0)
                    _speed = Mathf.Clamp(PlayerPrefs.GetInt(Preference, 2), 0, DealAnimationTimeline.SpeedCount - 1);
                return _speed;
            }
        }

        public void SetSpeed(int next)
        {
            if (next < 0 || next >= DealAnimationTimeline.SpeedCount || next == Speed) return;
            _speed = next;
            SkipNow();
            PlayerPrefs.SetInt(Preference, _speed);
            PlayerPrefs.Save();
        }

        public void SkipNow() => _timeline.SkipNow(Time.frameCount);
        public void RequireFreshBaseline() => _timeline.RequireFreshBaseline();
        public void NotePendingCut() => _timeline.NotePendingCut();
        public void SuppressMotion() => _timeline.SuppressMotion();

        public void Observe(int round, int seat, int cursor, int cutIndex, GamePhase phase,
            bool publicPlayStarted, bool offlinePractice, double now) =>
            _timeline.Observe(round, seat, cursor, cutIndex, phase, publicPlayStarted,
                offlinePractice, now, Time.frameCount, _speed);

        public void Draw(Rect table, int hakem, int ownSeat, double now, bool persian, System.Action<Rect, string, bool> label, CardBackPalette back)
        {
            if (hakem < 0 || hakem > 3 || ownSeat < 0 || ownSeat > 3 || _speed <= 0) return;
            var motion = _timeline.At(now);
            if (motion.Cue == DealMotionCue.Shuffle)
            {
                DrawShuffle(table, motion.Progress, back);
                return;
            }
            if (motion.Cue == DealMotionCue.ConfirmedCut)
            {
                label(new Rect(table.center.x - 100, table.center.y - 54, 200, 26), "Cut confirmed", persian);
                DrawConfirmedCut(table, motion.Progress, back);
                return;
            }
            if (motion.Cue != DealMotionCue.Packet) return;

            int stage = motion.Stage;
            float time = motion.Progress;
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
