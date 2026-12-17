using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Primitives;

namespace Hokmnameh.Api;

internal enum ArenaCohort { Unavailable, Control, Treatment }

internal readonly record struct ArenaAdmission(ArenaCohort Cohort, string? Revision, string? Generation);

// Admission and queuing are the only operations governed by this policy.
// An existing allocation can finish under the revision it started with.
internal sealed class ArenaRollout : IDisposable
{
    private const string AssignmentDomain = "hokmnameh-arena-cohort-v1\0";
    private const int MaxRevisionLength = 48;
    private readonly IConfigurationSection _settings;
    private readonly IDisposable? _subscription;
    private readonly bool _development;
    private readonly object _gate = new();
    private Policy? _current;

    public ArenaRollout(IConfiguration configuration, IHostEnvironment environment)
    {
        _settings = configuration.GetSection("Hokm:Arena");
        _development = environment.IsDevelopment();
        if (_development)
            _subscription = ChangeToken.OnChange(_settings.GetReloadToken, ObserveReload);
    }

    internal ArenaAdmission GetAdmission(Guid accountId)
    {
        if (accountId == Guid.Empty) return default;
        Policy? policy;
        lock (_gate) policy = ReadPolicy();
        if (policy is null) return default;

        Span<byte> input = stackalloc byte[AssignmentDomain.Length + MaxRevisionLength + 16];
        policy.Scope.AsSpan().CopyTo(input);
        int scopeLength = policy.Scope.Length;
        accountId.TryWriteBytes(input.Slice(scopeLength, 16));
        Span<byte> digest = stackalloc byte[32];
        HMACSHA256.HashData(policy.Key, input[..(scopeLength + 16)], digest);
        uint highBits = BinaryPrimitives.ReadUInt32BigEndian(digest);
        int bucket = (int)(((ulong)highBits * 100) >> 32);
        var cohort = bucket < policy.TreatmentPercent ? ArenaCohort.Treatment : ArenaCohort.Control;
        return new(cohort, policy.Revision, policy.Generation);
    }

    internal bool IsCurrent(ArenaAdmission admission) => CheckAdmission(admission, commit: null);

    // The queue already holds its own lock. The commit mutates only queue state
    // and cannot call this policy; it is serialized with generation retirement.
    internal bool TryCommitAdmission(ArenaAdmission admission, Action commit) => CheckAdmission(admission, commit);

    internal static bool IsValidRevision([NotNullWhen(true)] string? revision)
    {
        if (revision is not { Length: > 0 and <= MaxRevisionLength }) return false;
        foreach (char ch in revision)
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_' or '.')) return false;
        return true;
    }

    public void Dispose() => _subscription?.Dispose();

    private bool CheckAdmission(ArenaAdmission admission, Action? commit)
    {
        if (admission.Cohort != ArenaCohort.Treatment) return false;
        lock (_gate)
        {
            if (ReadPolicy() is not { } policy ||
                admission.Revision != policy.Revision || admission.Generation != policy.Generation) return false;
            commit?.Invoke();
            return true;
        }
    }

    private void ObserveReload()
    {
        lock (_gate) ReadPolicy();
    }

    // Call under _gate to serialize reload observations and allocation commits.
    private Policy? ReadPolicy()
    {
        if (!_development) return null;
        var configuration = _settings.GetReloadToken();
        string? revision = _settings["ExperimentRevision"];
        string? key = _settings["AssignmentKeyBase64"];
        if (!bool.TryParse(_settings["Enabled"], out bool enabled) || !enabled ||
            !bool.TryParse(_settings["KillSwitch"], out bool killed) || killed ||
            !IsValidRevision(revision) || key is not { Length: 44 } ||
            !int.TryParse(_settings["TreatmentPercent"], NumberStyles.None, CultureInfo.InvariantCulture, out int percent) ||
            percent is < 0 or > 100 || configuration.HasChanged)
            return _current = null;

        if (_current is { } existing && existing.Revision == revision &&
            existing.EncodedKey == key && existing.TreatmentPercent == percent) return existing;

        var keyBytes = new byte[32];
        if (!Convert.TryFromBase64String(key, keyBytes, out int written) || written != keyBytes.Length)
            return _current = null;

        return _current = new Policy(revision, key, keyBytes, percent);
    }

    private sealed class Policy(string revision, string encodedKey, byte[] key, int treatmentPercent)
    {
        internal string Revision { get; } = revision;
        internal string EncodedKey { get; } = encodedKey;
        internal byte[] Key { get; } = key;
        internal int TreatmentPercent { get; } = treatmentPercent;
        internal byte[] Scope { get; } = Encoding.ASCII.GetBytes(AssignmentDomain + revision);
        internal string Generation { get; } = Guid.NewGuid().ToString("N");
    }
}
