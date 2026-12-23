using Microsoft.Extensions.Logging;

namespace Hokmnameh.Api;

// Operator-only, bounded process history. Never store recipients, OTPs, keys,
// response bodies, headers or arbitrary provider text.
public sealed record SmsDeliveryEntry(DateTimeOffset At, string Purpose, string Outcome,
    int? HttpStatus = null, string? ProviderCode = null, long? OutboxId = null);

public sealed class SmsDeliveryJournal(ILogger<SmsDeliveryJournal>? logger = null)
{
    private readonly object _gate = new();
    private readonly Queue<SmsDeliveryEntry> _entries = new();
    private readonly Queue<DateTimeOffset> _tests = new();
    public void Record(SmsDeliveryEntry entry)
    {
        lock (_gate)
        {
            _entries.Enqueue(entry);
            while (_entries.Count > 100) _entries.Dequeue();
        }
        logger?.LogInformation("SMS purpose={Purpose} outcome={Outcome} http={HttpStatus} provider={ProviderCode}",
            entry.Purpose, entry.Outcome, entry.HttpStatus, entry.ProviderCode);
    }
    public SmsDeliveryEntry[] Snapshot()
    {
        lock (_gate) return _entries.Reverse().ToArray();
    }
    public bool TryBeginTest()
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            while (_tests.TryPeek(out var first) && first <= now.AddHours(-1)) _tests.Dequeue();
            if (_tests.Count >= 3 || (_tests.Count > 0 && _tests.Last() > now.AddMinutes(-1)))
                return false;
            _tests.Enqueue(now);
            return true;
        }
    }
}
