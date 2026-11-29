namespace Hokmnameh.Unity
{
    // Separate request generations prevent a slow response from replacing newer HUD data.
    public sealed class HudRefreshGate
    {
        private long _progress;
        private long _reputation;

        public long BeginProgress() => ++_progress;
        public long BeginReputation() => ++_reputation;
        public bool IsCurrentProgress(long request) => request == _progress;
        public bool IsCurrentReputation(long request) => request == _reputation;

        public void Reset()
        {
            ++_progress;
            ++_reputation;
        }
    }
}
