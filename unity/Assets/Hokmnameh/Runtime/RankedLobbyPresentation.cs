using System;

namespace Hokmnameh.Unity
{
    // Presentation only; no endpoint, command, admission or session decision.
    // The future authenticated adapter must discard stale/out-of-order samples.
    internal static class RankedLobbyPresentation
    {
        internal enum ReadyState { Unavailable, Pending, AllReady, Declined, Expired }

        internal readonly struct QueueView
        {
            public readonly int? WaitedSeconds;
            public readonly bool ShowWiderSearch, CanCancel;

            public QueueView(int? waitedSeconds, bool showWiderSearch, bool canCancel)
            {
                WaitedSeconds = waitedSeconds;
                ShowWiderSearch = showWiderSearch;
                CanCancel = canCancel;
            }
        }

        internal readonly struct ReadyView
        {
            public readonly ReadyState State;
            public readonly int? ReadyCount, SecondsRemaining;
            public readonly bool CanAnswer;

            public ReadyView(ReadyState state, int? readyCount, int? secondsRemaining, bool canAnswer)
            {
                State = state;
                ReadyCount = readyCount;
                SecondsRemaining = secondsRemaining;
                CanAnswer = canAnswer;
            }
        }

        // elapsedSinceSample is measured by a monotonic timer from receipt of
        // the latest server sample, not the user's wall clock or a guessed ETA.
        internal static QueueView Queue(DateTimeOffset? joinedAt, DateTimeOffset serverSample,
            double elapsedSinceSample, bool isCurrent, bool widened, bool serverCanCancel)
        {
            if (!isCurrent || !ValidUtc(serverSample) || !ValidElapsed(elapsedSinceSample))
                return new QueueView(null, false, false);
            int? waited = null;
            if (joinedAt.HasValue && ValidUtc(joinedAt.Value) && joinedAt.Value <= serverSample)
                waited = DisplaySeconds((serverSample - joinedAt.Value).TotalSeconds + elapsedSinceSample);
            return new QueueView(waited, widened, serverCanCancel);
        }

        internal static ReadyView Ready(ReadyState state, int readyCount, DateTimeOffset deadline,
            DateTimeOffset serverSample, double elapsedSinceSample, bool isCurrent,
            bool seatAlreadyAnswered, bool serverCanAnswer)
        {
            if (readyCount < 0 || readyCount > 4 ||
                (state != ReadyState.Pending && state != ReadyState.AllReady &&
                 state != ReadyState.Declined && state != ReadyState.Expired) ||
                (state == ReadyState.AllReady && readyCount != 4) ||
                ((state == ReadyState.Pending || state == ReadyState.Declined) && readyCount == 4))
                return new ReadyView(ReadyState.Unavailable, null, null, false);

            if (!isCurrent) return new ReadyView(ReadyState.Unavailable, null, null, false);

            // Terminal states always come from the server, not a local timer.
            if (state != ReadyState.Pending) return new ReadyView(state, readyCount, null, false);

            if (!ValidUtc(deadline) || !ValidUtc(serverSample) || !ValidElapsed(elapsedSinceSample))
                return new ReadyView(state, readyCount, null, false);
            double remaining = Math.Max(0.0, (deadline - serverSample).TotalSeconds - elapsedSinceSample);
            return new ReadyView(state, readyCount, DisplaySeconds(Math.Ceiling(remaining)),
                remaining > 0.0 && !seatAlreadyAnswered && serverCanAnswer);
        }

        private static bool ValidElapsed(double seconds) =>
            seconds >= 0.0 && !double.IsInfinity(seconds);
        private static bool ValidUtc(DateTimeOffset time) =>
            time != default && time.Offset == TimeSpan.Zero;
        private static int DisplaySeconds(double seconds) =>
            (int)Math.Min(int.MaxValue, Math.Max(0.0, seconds));
    }
}
