using System;
using Hokmnameh.Core;

namespace Hokmnameh.Unity
{
    internal enum DealMotionCue { None, Shuffle, ConfirmedCut, Packet }

    internal readonly struct DealMotionFrame
    {
        internal readonly DealMotionCue Cue;
        internal readonly int Stage;
        internal readonly float Progress;

        internal DealMotionFrame(DealMotionCue cue, int stage, double progress)
        {
            Cue = cue;
            Stage = stage;
            Progress = (float)progress;
        }
    }

    // Shared by the Unity renderer and the clock-driven acceptance fixture.
    // Only public cursors and time enter this presentation-only state machine.
    internal sealed class DealAnimationTimeline
    {
        private static readonly float[] Seconds = { 0f, .26f, .55f, .82f };
        private static readonly float[] CutSeconds = { 0f, .14f, .28f, .42f };
        private static readonly float[] ShuffleSeconds = { 0f, .18f, .34f, .52f };
        internal static int SpeedCount => Seconds.Length;
        // All four UI modes share this exclusive range. Unknown persisted
        // preferences reduce motion rather than clamp to the fastest/longest mode.
        internal static int NormalizeSpeed(int value)=>value>=0&&value<SpeedCount?value:0;

        private double _shuffleStart, _shuffleEnd, _cutStart, _cutEnd;
        private bool _cutPendingSeen, _awaitingBaseline;
        private int _skipFrame = -1;
        private readonly double[] _start = new double[3];
        private readonly double[] _end = new double[3];
        private int _round, _seat = -1, _lastStage = -1;
        private double _lastClock = -1d;
        private int _lastFrame = -1;

        internal void Reset()
        {
            _round = 0;
            _seat = -1;
            _lastStage = -1;
            _awaitingBaseline = false;
            _lastClock = -1d;
            _lastFrame = -1;
            SuppressMotion();
        }

        internal void SkipNow(int frame)
        {
            _skipFrame = frame;
            SuppressMotion();
        }

        internal void RequireFreshBaseline()
        {
            SuppressMotion();
            _awaitingBaseline = true;
        }

        internal void NotePendingCut()
        {
            ClearTimeline();
            // The same pending cut can still be visible on reconnect or
            // resume; it cannot cancel an outstanding baseline fence.
            _cutPendingSeen = !_awaitingBaseline;
        }

        internal void SuppressMotion()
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
            Array.Clear(_start, 0, _start.Length);
            Array.Clear(_end, 0, _end.Length);
        }

        internal void Observe(int round, int seat, int cursor, int cutIndex, GamePhase phase,
            bool publicPlayStarted, bool offlinePractice, double now, int frame, int speed)
        {
            if (!AcceptClock(now) || frame<0 || frame<_lastFrame)
            {RequireFreshBaseline();return;}
            _lastFrame=frame;
            speed=NormalizeSpeed(speed);
            if(speed==0)SuppressMotion();
            // A pending marker can survive a waiting projection. It is consumed
            // only by a usable public deal snapshot.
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
            {
                // An unusable authority projection must not keep old motion
                // visible or replay queued cards when a coherent baseline returns.
                RequireFreshBaseline();
                return;
            }

            // Delayed same-seat projections never rewind a live renderer.
            // Room/session transitions call Reset before a new stream.
            if (seat==_seat&&_round>0&&(round<_round||round==_round&&stage<_lastStage))
            {SuppressMotion();return;}

            if (_awaitingBaseline)
            {
                _awaitingBaseline = false;
                _round = round;
                _seat = seat;
                _lastStage = stage;
                return;
            }

            bool newRound = _round != round || _seat != seat;
            bool sawFirstDeal = newRound && stage == 0 && phase == GamePhase.ChoosingTrump;
            bool showConfirmedCut = _cutPendingSeen && sawFirstDeal && cutIndex >= 1 && cutIndex <= 51;
            bool showShuffle = showConfirmedCut || (offlinePractice && sawFirstDeal);
            _cutPendingSeen = false;
            if (newRound)
            {
                Reset();
                _lastClock=now;
                _lastFrame=frame;
                _round = round;
                _seat = seat;
                if (stage > 0 || phase != GamePhase.ChoosingTrump)
                {
                    _lastStage = stage;
                    return;
                }
            }

            if (publicPlayStarted)
            {
                SuppressMotion();
                _lastStage = Math.Max(_lastStage, stage);
                return;
            }
            if (stage <= _lastStage) return;

            double next = _lastStage >= 0 ? Math.Max(now, _end[_lastStage]) : now;
            if (speed > 0 && speed < SpeedCount && _skipFrame != frame)
            {
                if (showShuffle)
                {
                    _shuffleStart = next;
                    _shuffleEnd = next + ShuffleSeconds[speed];
                    next = _shuffleEnd;
                }
                if (showConfirmedCut)
                {
                    _cutStart = next;
                    _cutEnd = next + CutSeconds[speed];
                    next = _cutEnd;
                }
                for (int i = _lastStage + 1; i <= stage; i++)
                {
                    _start[i] = next;
                    next += Seconds[speed];
                    _end[i] = next;
                }
            }
            _lastStage = stage;
        }

        // Both observation and drawing share one monotone clock watermark. A
        // delayed draw, frame rollback or invalid clock cannot resurrect a cue.
        private bool AcceptClock(double now)
        {
            if(double.IsNaN(now)||double.IsInfinity(now)||now<0||now<_lastClock)return false;
            _lastClock=now;
            return true;
        }

        internal DealMotionFrame At(double now)
        {
            if(!AcceptClock(now)){RequireFreshBaseline();return default;}
            if (now >= _shuffleStart && now < _shuffleEnd)
                return new DealMotionFrame(DealMotionCue.Shuffle, -1, (now - _shuffleStart) / (_shuffleEnd - _shuffleStart));
            if (now >= _cutStart && now < _cutEnd)
                return new DealMotionFrame(DealMotionCue.ConfirmedCut, -1, (now - _cutStart) / (_cutEnd - _cutStart));
            for (int stage = 0; stage <= _lastStage; stage++)
                if (now >= _start[stage] && now < _end[stage])
                    return new DealMotionFrame(DealMotionCue.Packet, stage, (now - _start[stage]) / (_end[stage] - _start[stage]));
            return default;
        }
    }
}
