using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Hokmnameh.Api;
using Hokmnameh.Core;

internal static class SponsoredSkinParityFixture
{
    private static readonly Guid Match = Guid.Parse("c7c75ef8-0eca-4129-8a77-1df9b32d3951");
    private static readonly Guid Campaign = Guid.Parse("2654ee45-5444-42c7-a1ab-7e6bf4801687");
    private static readonly JsonSerializerOptions IncludeFields = new() { IncludeFields = true };

    internal static void Run(Action<bool, string> assert)
    {
        var plain = Simulate(sponsored: false);
        var branded = Simulate(sponsored: true);
        assert(plain.Slots == 0 && branded.Slots == 3 && branded.Receipts == 3,
            "Sponsored and personal fixture takes only eligible slots");
        assert(plain.EntropyDraws == plain.Rounds * 2 && plain.EntropyDraws == branded.EntropyDraws &&
            plain.EntropyBytes == plain.Rounds * 48 && plain.EntropyBytes == branded.EntropyBytes,
            "Sponsored playback requests exactly the same E-04 entropy");
        assert(plain.Traces.SequenceEqual(branded.Traces, StringComparer.Ordinal) &&
            plain.Winner == branded.Winner && plain.Winner is 0 or 1,
            "Sponsored and unbranded matches share commitments, legal moves, cards, scoring and winner");
    }

    private static ParityRun Simulate(bool sponsored)
    {
        var game = new HokmGame(Match);
        using var random = new FixtureEntropy();
        var approved = new ApprovedSponsoredSkin(Campaign, "qa-sponsor-skin");
        var placements = SponsoredSkinSnapshot.Capture(Match, Enumerable.Range(0, 4)
            .Select(seat => new SponsoredSeatInput(seat, true, seat == 1,
                sponsored ? approved : null)).ToArray());
        var receipts = new List<SponsoredExposureReceipt>();
        var traces = new List<string>();

        while (game.Phase != GamePhase.Finished)
        {
            if (game.Round >= 13) throw new InvalidOperationException("Classic parity fixture did not finish.");
            using var shuffle = E04Shuffle.CreateWithRandom(Match, (ulong)(game.Round + 1), ClassicRules.ImmutableId, random);
            game.StartRound(game.Round == 0 ? 0 : game.Hakem, shuffle);
            RecordState(traces, game);
            game.ChooseTrump(game.Hakem, HokmBot.PickTrump(game.Snapshot(game.Hakem)));
            RecordState(traces, game);
            // The snapshot and receipt work run next to the game, never as
            // inputs to an authority command or entropy source.
            foreach (var slot in placements.Placements)
            {
                var exposure = new SponsoredVerifiedExposure(Match, slot.Seat, slot.CampaignId, slot.SkinId);
                var result = placements.CompareVerifiedExposure(exposure, receipts, out var receipt);
                if (result == SponsoredExposureDecision.Record) receipts.Add(receipt);
                else if (result != SponsoredExposureDecision.AlreadyRecorded)
                    throw new InvalidOperationException("Sponsored parity fixture rejected its approved slot.");
            }
            while (game.Phase == GamePhase.Playing)
            {
                int seat = game.Turn;
                var legal = game.LegalCards(seat);
                traces.Add(string.Join(",", legal));
                game.Play(seat, legal.Min());
                RecordState(traces, game);
            }
        }
        return new(game.Round, game.WinnerTeam, random.Draws, random.Bytes, placements.Placements.Count, receipts.Count, traces);
    }

    private static void RecordState(List<string> traces, HokmGame game)
    {
        // All views in this fixture are synthetic. Nothing is emitted to logs.
        for (int seat = 0; seat < 4; seat++)
            traces.Add(JsonSerializer.Serialize(game.Snapshot(seat), IncludeFields));
    }

    private sealed record ParityRun(int Rounds, int Winner, int EntropyDraws, int EntropyBytes,
        int Slots, int Receipts, IReadOnlyList<string> Traces);

    private sealed class FixtureEntropy : RandomNumberGenerator
    {
        internal int Draws { get; private set; }
        internal int Bytes { get; private set; }

        public override void GetBytes(byte[] data)
        {
            Span<byte> sequence = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(sequence, ++Draws);
            var sample = SHA256.HashData(sequence);
            sample.AsSpan(0, data.Length).CopyTo(data);
            Bytes += data.Length;
        }

        public override void GetNonZeroBytes(byte[] data) => throw new InvalidOperationException("Unexpected entropy API.");
    }
}
