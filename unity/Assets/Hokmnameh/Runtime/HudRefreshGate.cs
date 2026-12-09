namespace Hokmnameh.Unity
{
    // Separate request generations prevent a slow response from replacing newer HUD data.
    public sealed class HudRefreshGate
    {
        private long _identity;
        private long _progress;
        private long _reputation;

        // Profile reads and saves can overlap within one bearer generation.
        // The profile version pair handles their order, while this generation
        // rejects responses from a superseded identity, even for the same account.
        public long CaptureIdentity() => _identity;
        public bool IsCurrentIdentity(long identity) => identity == _identity;
        public long BeginProgress() => ++_progress;
        public long BeginReputation() => ++_reputation;
        public bool IsCurrentProgress(long request) => request == _progress;
        public bool IsCurrentReputation(long request) => request == _reputation;

        public void Reset()
        {
            ++_identity;
            ++_progress;
            ++_reputation;
        }
    }
}
