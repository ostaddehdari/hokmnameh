using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Hokmnameh.Core;

namespace Hokmnameh.Api;

// Internal inputs are already committed, public-value events with the actual
// match/round context supplied by a trusted store or replay cursor.
internal sealed record RoundEventChainItemV1(Guid MatchId, long RoundId, MatchEventV1 Event);
internal sealed record RoundEventHashLinkV1(Guid MatchId, long RoundId, long Sequence,
    string PrevHash, string EventHash);
internal sealed record RoundEventHashCheckpointV1(Guid MatchId, long StateVersion, string LastEventHash);
internal sealed record RoundEventChainV1(IReadOnlyList<RoundEventHashLinkV1> Links,
    RoundEventHashCheckpointV1 Checkpoint);

// Preparatory integrity contract, not an authoritative replay verifier or
// permission to reveal private evidence. No seed, hand, deck, room checkpoint
// roster, invite code or account identifier is accepted by this format.
internal static class RoundEventHashChain
{
    private static readonly byte[] GenesisDomain = Encoding.ASCII.GetBytes("HOKM-E04-ROUND-HASH-GENESIS-v1\0");
    private static readonly byte[] EventDomain = Encoding.ASCII.GetBytes("HOKM-E04-ROUND-HASH-EVENT-v1\0");

    internal static RoundEventChainV1 Build(Guid matchId, IReadOnlyList<RoundEventChainItemV1> ordered)
    {
        ArgumentNullException.ThrowIfNull(ordered);
        if (matchId == Guid.Empty) throw new ArgumentException("Missing chain match", nameof(matchId));

        var previous = Genesis(matchId);
        var links = new List<RoundEventHashLinkV1>(ordered.Count);
        var actionIds = new HashSet<Guid>();
        long priorRound = 1;
        for (var i = 0; i < ordered.Count; i++)
        {
            var item = ordered[i];
            if (item == null || item.Event == null || item.MatchId != matchId ||
                item.RoundId < priorRound || item.RoundId > priorRound + 1 ||
                (i == 0 && item.RoundId != 1) || item.Event.Sequence != (long)i + 1 ||
                !actionIds.Add(item.Event.ActionId))
                throw new ArgumentException("Invalid or noncontiguous committed chain input", nameof(ordered));

            // Reject unrecognized kinds, private projections, invalid actor/value
            // pairs, missing IDs, non-UTC times and noncanonical state versions.
            var envelope = RoundEventEnvelopeV1.FromCommittedRoundEvent(matchId, item.RoundId, item.Event);
            var hash = HashEvent(previous, envelope, item.Event);
            links.Add(new RoundEventHashLinkV1(matchId, item.RoundId, envelope.Sequence,
                Hex(previous), Hex(hash)));
            previous = hash;
            priorRound = item.RoundId;
        }

        return new RoundEventChainV1(links.AsReadOnly(),
            new RoundEventHashCheckpointV1(matchId, ordered.Count, Hex(previous)));
    }

    // A checkpoint must be independently trusted (not just another mutable row
    // returned by the same DB). The caller must compare a complete ordered prefix
    // through that exact checkpoint. An old checkpoint does not assert freshness.
    // Recomputing unanchored hashes alone cannot prevent a privileged DBA from
    // rewriting both the events and the chain. This is not a signature or ACL.
    internal static bool VerifyAgainstCheckpoint(Guid matchId,
        IReadOnlyList<RoundEventChainItemV1> ordered,
        IReadOnlyList<RoundEventHashLinkV1> stored,
        RoundEventHashCheckpointV1 expectedCheckpoint)
    {
        if (ordered == null || stored == null || expectedCheckpoint == null ||
            expectedCheckpoint.MatchId != matchId ||
            expectedCheckpoint.StateVersion != (long)ordered.Count ||
            stored.Count != ordered.Count)
            return false;

        RoundEventChainV1 rebuilt;
        try { rebuilt = Build(matchId, ordered); }
        catch (ArgumentException) { return false; }

        // Record equality compares every canonical field; null rows, uppercase
        // or malformed digests, cross-match rows and changed prev_hash fail.
        return rebuilt.Checkpoint == expectedCheckpoint && rebuilt.Links.SequenceEqual(stored);
    }

    internal static string GenesisDigest(Guid matchId)
    {
        if (matchId == Guid.Empty) throw new ArgumentException("Missing chain match");
        return Hex(Genesis(matchId));
    }

    // Incremental append uses the identical V1 encoding and the database-returned
    // event timestamp. The store has already fenced the expected head/version.
    internal static RoundEventHashLinkV1 AppendLink(Guid matchId, long priorVersion,
        string previousHash, long round, MatchEventV1 committed)
    {
        if (priorVersion < 0 || priorVersion == long.MaxValue || committed.Sequence != priorVersion + 1 ||
            previousHash is not { Length: 64 } ||
            previousHash.Any(value => value is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new ArgumentException("Invalid chain predecessor");
        var envelope = RoundEventEnvelopeV1.FromCommittedRoundEvent(matchId, round, committed);
        var previous = Convert.FromHexString(previousHash);
        if (priorVersion == 0 && !previous.AsSpan().SequenceEqual(Genesis(matchId)))
            throw new ArgumentException("Invalid chain genesis");
        return new RoundEventHashLinkV1(matchId, round, committed.Sequence, previousHash,
            Hex(HashEvent(previous, envelope, committed)));
    }

    private static byte[] Genesis(Guid matchId)
    {
        using var data = new MemoryStream();
        data.Write(GenesisDomain);
        WriteGuid(data, matchId);
        WriteText(data, ClassicRules.ImmutableId);
        return SHA256.HashData(data.ToArray());
    }

    // V1 encoding: fixed ASCII domain + NUL; raw 32 byte prev hash; GUIDs in
    // canonical textual hex/RFC 4122 byte order; integers big-endian signed;
    // UTF-8 strings prefixed by a signed 32-bit byte length; exact committed
    // UTC ticks (not local time); known stable enum IDs; value presence byte.
    // A future DB writer must hash post-commit timestamp precision (not an
    // unrounded pre-write wall-clock value) and preserve this exact format.
    private static byte[] HashEvent(byte[] previous, RoundEventEnvelopeV1 envelope, MatchEventV1 committed)
    {
        using var data = new MemoryStream();
        data.Write(EventDomain);
        data.Write(previous);
        WriteGuid(data, envelope.MatchId);
        WriteInt64(data, envelope.RoundId);
        WriteInt32(data, envelope.SchemaVersion);
        WriteInt64(data, envelope.Sequence);
        WriteInt64(data, envelope.StateVersion);
        WriteGuid(data, envelope.EventId);
        WriteInt32(data, committed.ActorSeat);
        WriteText(data, envelope.RulesetVersion);
        WriteInt64(data, envelope.Timestamp.UtcDateTime.Ticks);
        WriteInt32(data, (int)envelope.Kind);
        WriteInt32(data, (int)envelope.Visibility);
        data.WriteByte(committed.PublicValue.HasValue ? (byte)1 : (byte)0);
        if (committed.PublicValue is int value) WriteInt32(data, value);
        return SHA256.HashData(data.ToArray());
    }

    private static string Hex(byte[] value) => Convert.ToHexString(value).ToLowerInvariant();

    private static void WriteGuid(Stream stream, Guid value) =>
        stream.Write(Convert.FromHexString(value.ToString("N")));

    private static void WriteText(Stream stream, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteInt32(stream, bytes.Length);
        stream.Write(bytes);
    }

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteInt64(Stream stream, long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        stream.Write(bytes);
    }
}
