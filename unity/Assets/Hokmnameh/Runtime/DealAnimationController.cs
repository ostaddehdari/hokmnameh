using Hokmnameh.Core;
using UnityEngine;

namespace Hokmnameh.Unity
{
    // Bounded presentation timeline based only on authority-confirmed public deal cursors.
    // It never receives card faces, mutates a snapshot, sends a command or blocks legal action.
    internal sealed class DealAnimationController
    {
        private const string Preference = "Hokmnameh.DealMotion";
        private static readonly string[] Motion = { "Reduced", "Fast", "Normal", "Cinematic" };
        private static readonly string[] Stages = { "Initial deal · 5", "Second deal · 4", "Final deal · 4" };
        private static readonly float[] Seconds = { 0f, .26f, .55f, .82f };
        private static readonly float[] CutSeconds = { 0f, .14f, .28f, .42f };
        private double _cutStart, _cutEnd;
        private bool _cutPendingSeen;
        private int _skipFrame = -1;
        private readonly double[] _start = new double[3];
        private readonly double[] _end = new double[3];
        private int _round, _seat = -1, _lastStage = -1, _speed = -1;

        public void Reset()
        {
            _round = 0;
            _seat = -1;
            _lastStage = -1;
            SuppressMotion();
        }

        public void DrawControls(GUIStyle text)
        {
            if (_speed < 0) _speed = Mathf.Clamp(PlayerPrefs.GetInt(Preference, 2), 0, Seconds.Length - 1);
            GUILayout.Label("Deal motion", text, GUILayout.Height(25));
            GUILayout.BeginHorizontal();
            int next = GUILayout.Toolbar(_speed, Motion, GUILayout.Height(37));
            if (next != _speed)
            {
                _speed = next;
                SkipNow();
                PlayerPrefs.SetInt(Preference, _speed);
                PlayerPrefs.Save();
            }
            if (GUILayout.Button("Skip", GUILayout.Width(62), GUILayout.Height(37))) SkipNow();
            GUILayout.EndHorizontal();
        }

        private void SkipNow()
        {
            _skipFrame = Time.frameCount;
            SuppressMotion();
        }

        public void NotePendingCut()
        {
            ClearTimeline();
            _cutPendingSeen = true;
        }

        public void SuppressMotion()
        {
            _cutPendingSeen = false;
            ClearTimeline();
        }

        private void ClearTimeline()
        {
            _cutStart = 0;
            _cutEnd = 0;
            System.Array.Clear(_start, 0, _start.Length);
            System.Array.Clear(_end, 0, _end.Length);
        }

        public void Observe(int round, int seat, int cursor, int cutIndex, GamePhase phase,
            bool publicPlayStarted, double now)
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

            bool newRound = _round != round || _seat != seat;
            bool showConfirmedCut = _cutPendingSeen && newRound && stage == 0 &&
                phase == GamePhase.ChoosingTrump && cutIndex >= 1 && cutIndex <= 51;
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
                if (showConfirmedCut)
                {
                    _cutStart = now;
                    _cutEnd = now + CutSeconds[_speed];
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

        public void Draw(Rect table, int hakem, int ownSeat, double now, GUIStyle text)
        {
            if (hakem < 0 || hakem > 3 || ownSeat < 0 || ownSeat > 3 || _speed <= 0) return;
            if (now >= _cutStart && now < _cutEnd)
            {
                DrawConfirmedCut(table, (float)((now - _cutStart) / (_cutEnd - _cutStart)), text);
                return;
            }
            for (int stage = 0; stage <= _lastStage; stage++)
            {
                if (now < _start[stage] || now >= _end[stage]) continue;
                float time = (float)((now - _start[stage]) / (_end[stage] - _start[stage]));
                int count = E04DealPlan.PacketSize(stage);
                GUI.Label(new Rect(table.center.x - 100, table.center.y - 44, 200, 26), Stages[stage], text);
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
                        var end = new Vector2(table.x + target.x * table.width + (card - count * .5f) * 3f,
                            table.y + target.y * table.height);
                        var point = Vector2.Lerp(table.center, end, travel);
                        DrawBack(new Rect(point.x - 9f, point.y - 13f, 18f, 26f));
                    }
                }
                return;
            }
        }

        private static void DrawConfirmedCut(Rect table, float time, GUIStyle text)
        {
            // Move two decorative backs only. The physical cut index is not a visual input.
            float separation = Mathf.Sin(Mathf.PI * time) * Mathf.Min(50f, table.width * .11f);
            var center = table.center;
            GUI.Label(new Rect(center.x - 100, center.y - 54, 200, 26), "Cut confirmed", text);
            DrawBack(new Rect(center.x - separation - 18, center.y - 18, 30, 42));
            DrawBack(new Rect(center.x + separation - 12, center.y - 22, 30, 42));
        }

        private static void DrawBack(Rect rect)
        {
            var previous = GUI.color;
            GUI.color = new Color32(239, 191, 107, 255);
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = new Color32(32, 77, 76, 255);
            GUI.DrawTexture(new Rect(rect.x + 2, rect.y + 2, rect.width - 4, rect.height - 4), Texture2D.whiteTexture);
            GUI.color = previous;
        }
    }
}
