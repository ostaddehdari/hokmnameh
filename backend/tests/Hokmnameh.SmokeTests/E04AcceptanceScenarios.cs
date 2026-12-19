using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hokmnameh.Api;
using Hokmnameh.Core;
using Hokmnameh.Unity;

// Synthetic, process-local acceptance entry. No listener, database, external
// input target or credential. Success output contains only gates and aggregates.
internal static class E04AcceptanceScenarios
{
    private static readonly Guid SyntheticMatch = new("e0400000-0000-4000-8000-000000000001");
    private static readonly string[] SeatSnapshotFields =
    [
        "phase", "yourSeat", "hakem", "turn", "trump", "round", "hand", "handCounts", "tricksWon",
        "matchPoints", "trick", "lastTrick", "observedVoidSuits", "lastTrickWinner", "winnerTeam",
        "ledSuit", "ruleset", "shuffleAlgorithmId", "shuffleCommitment", "cutIndex", "dealPlanVersion", "dealCursor"
    ];

    internal static void Run()
    {
        E04AttemptAuditSmoke.Run();
        using var store = new FixtureStore();
        var clock = new FixtureClock();
        var seats = Enumerable.Range(1, 4).Select(seat => new Guid(seat, 0, 0, new byte[8])).ToArray();
        var room = OpenRoom(SyntheticMatch, seats, clock, store);
        var beforeCut = State(room, seats[3]);
        string commitment = store.PendingCommitment ?? throw new InvalidOperationException("E04-01: pending commitment missing.");

        Gate("E04-01", () =>
        {
            Need(beforeCut.GetProperty("game").ValueKind == JsonValueKind.Null &&
                beforeCut.GetProperty("privateRoundDeals").GetArrayLength() == 0 &&
                beforeCut.GetProperty("publicRoundDeals").GetArrayLength() == 0 &&
                store.Events.Count == 0 && store.Proofs.Count == 0 && commitment.Length == 64,
                "Commit before first delivery");
            Need(!State(room, seats[0]).GetProperty("isYourCut").GetBoolean() &&
                beforeCut.GetProperty("isYourCut").GetBoolean(), "Fixed Cutter seat");
        });

        // A valid local Cut, then an ordinary retry of that same action.
        var request = new CutCardRequest(17, Guid.NewGuid(), Cursor(beforeCut));
        room.Cut(seats[3], request);
        var initial = seats.Select(seat => State(room, seat)).ToArray();
        var proof = store.Proofs.Single();
        var firstStates = initial.Select(Snapshot).ToArray();
        using var planned = E04Shuffle.Create(SyntheticMatch, 1, ClassicRules.ImmutableId,
            proof.Seed, proof.Nonce, proof.Cut);

        Gate("E04-02", () =>
        {
            Need(store.Events.Select(e => e.Kind).SequenceEqual(new[] { "cut-selected", "round-started", "deal-initial" }) &&
                store.Events[0].ActorSeat == 3 && store.Events[0].PublicValue == 17 &&
                proof.Commitment == commitment && proof.Cut == 17 &&
                firstStates.All(s => s.shuffleCommitment == commitment && s.cutIndex == 17),
                "Cut bound to the original commitment and committed once");
        });

        Gate("E04-03", () =>
        {
            var before = store.Events.Count;
            var replay = room.Cut(seats[3], request);
            Need(replay.Replayed && store.Events.Count == before && store.Proofs.Count == 1,
                "Retry acknowledges the original cut without another cut or round");
        });

        Gate("E04-04", () =>
        {
            Need(E04DealPlan.Seat(0, 0) == 0 &&
                Enumerable.Range(0, 4).Select(i => E04DealPlan.Seat(0, i)).SequenceEqual(new[] { 0, 3, 2, 1 }),
                "Hakem first and counter-clockwise");
            for (int offset = 0; offset < 4; offset++)
            {
                var seat = E04DealPlan.Seat(0, offset);
                Need(firstStates[seat].hand.SequenceEqual(planned.Deck.Skip(offset * 5).Take(5)),
                    "Initial authorized hand follows committed deck");
            }
            for (int seat = 0; seat < 4; seat++)
                CheckScope(initial[seat], seat, firstStates[seat], [20]);
        });

        room.ChooseTrump(seats[0], new VersionedTrumpRequest(0, Guid.NewGuid(), Cursor(initial[0])));
        var final = seats.Select(seat => State(room, seat)).ToArray();
        var finalStates = final.Select(Snapshot).ToArray();

        Gate("E04-05", () =>
        {
            Need(store.Events.Where(e => e.Kind.StartsWith("deal-", StringComparison.Ordinal))
                    .Select(e => e.PublicValue ?? -1).SequenceEqual(new[] { 20, 36, 52 }) &&
                store.Proofs.Count == 1 && finalStates.All(s => s.turn == 0 && s.trump == 0),
                "Fixed packet cursor and opening turn");
            for (int offset = 0; offset < 4; offset++)
            {
                int seat = E04DealPlan.Seat(0, offset);
                var expected = planned.Deck.Skip(offset * 5).Take(5)
                    .Concat(planned.Deck.Skip(20 + offset * 4).Take(4))
                    .Concat(planned.Deck.Skip(36 + offset * 4).Take(4));
                Need(finalStates[seat].hand.SequenceEqual(expected) && finalStates[seat].shuffleCommitment == commitment,
                    "Every final hand uses only the original cut deck");
            }
            Need(finalStates.SelectMany(s => s.hand).Order().SequenceEqual(Enumerable.Range(0, 52)),
                "Consistent partition into four distinct hands");
        });

        Gate("E04-06", () =>
        {
            for (int seat = 0; seat < 4; seat++)
                CheckScope(final[seat], seat, finalStates[seat], [36, 52]);
        });

        using var playBundle = store.Bundle(SyntheticMatch);
        var replay = MatchReplay.Rebuild(playBundle);
        Gate("E04-07", () =>
        {
            var result = MatchReplay.VerifyAudit(playBundle);
            Need(result.Verified && !result.AllRoundsClosed && replay.StateVersion == store.Events.Count,
                "Authority replay of the exact active committed prefix");
            for (int seat = 0; seat < 4; seat++)
                ExpectSame(finalStates[seat], replay.Game.Snapshot(seat));
        });

        Gate("E04-08", () =>
        {
            using var secondStore = new FixtureStore();
            var secondClock = new FixtureClock();
            var otherMatch = new Guid("e0400000-0000-4000-8000-000000000002");
            var second = OpenRoom(otherMatch, seats, secondClock, secondStore);
            var pending = secondStore.PendingCommitment;
            secondClock.Advance(TimeSpan.FromMilliseconds(7999));
            Need(!second.Tick(), "Cut fallback does not precede deadline");
            secondClock.Advance(TimeSpan.FromMilliseconds(1));
            Need(second.Tick() && !second.Tick(), "Cut timeout advances exactly once");
            var sealedRound = secondStore.Proofs.Single();
            using var fallback = E04Shuffle.Create(otherMatch, 1, ClassicRules.ImmutableId,
                sealedRound.Seed, sealedRound.Nonce);
            Need(secondStore.Events[0].Kind == "cut-fallback" && secondStore.Events[0].ActorSeat == -1 &&
                secondStore.Events[0].PublicValue == fallback.CutIndex && sealedRound.Commitment == pending,
                "Authority fallback reproduces its committed choice");
        });

        Gate("E04-09", () => SponsoredSkinParityFixture.Run(Need));

        // Finish the first round through normal legal play; no restarts or
        // actions are issued after the verified closure cursor.
        for (int play = 0; play < 52 && room.View().Phase == (int)GamePhase.Playing; play++)
        {
            int actor = Snapshot(State(room, seats[0])).turn;
            var state = State(room, seats[actor]);
            var view = Snapshot(state);
            var legal = ClassicRules.LegalCards(view.hand, view.ledSuit);
            room.Play(seats[actor], new VersionedPlayRequest(legal[0], Guid.NewGuid(), Cursor(state)));
        }
        using var closedBundle = store.Bundle(SyntheticMatch);
        Gate("E04-10", () =>
        {
            var verified = MatchReplay.VerifyAudit(closedBundle);
            var closure = store.Events[^1];
            Need(verified.Verified && verified.AllRoundsClosed && closure.Kind == "round-closed",
                "Replay verifies legal closed state");

            var ordered = store.Events.Select(e => new RoundEventChainItemV1(SyntheticMatch, 1, e)).ToArray();
            var chain = RoundEventHashChain.Build(SyntheticMatch, ordered);
            var scope = new AuditRevealScopeV1(SyntheticMatch, 1, seats[0]);
            var grant = new AuditRevealGrantV1(scope, 1, chain.Checkpoint, true);
            var evidence = new AuditRevealEvidenceV1(SyntheticMatch, 1, 1, closure.Sequence,
                closure.ActionId, chain.Checkpoint, AuditRevealReplayStatusV1.VerifiedClosedRound,
                AuditRevealResumeStatusV1.Ended, AuditRevealCaseStatusV1.NoOpenCase);

            Need(AuditRevealEligibility.CanReveal(scope, grant, evidence, ordered, chain.Links) &&
                !AuditRevealEligibility.CanReveal(scope, grant, evidence with
                    { ResumeStatus = AuditRevealResumeStatusV1.Resumable }, ordered, chain.Links) &&
                !AuditRevealEligibility.CanReveal(scope, grant, evidence with
                    { CaseStatus = AuditRevealCaseStatusV1.Open }, ordered, chain.Links),
                "Metadata-only eligibility is bound to closure, resume status and review state");
        });

        VerifyVectorAndProperties();
        VerifyPresentation(firstStates, finalStates, replay.Game);
        Console.WriteLine("E04 acceptance fixtures completed (synthetic only).");
    }

    private static void VerifyVectorAndProperties()
    {
        using var vector = JsonDocument.Parse(File.ReadAllText(Path.Combine("docs", "e04_test_vector_v1.json")));
        var document = vector.RootElement;
        var input = document.GetProperty("input");
        var expected = document.GetProperty("expected");
        var matchId = input.GetProperty("matchId").GetGuid();
        ulong round = input.GetProperty("roundNumber").GetUInt64();
        string ruleset = input.GetProperty("rulesetId").GetString()!;
        byte[] seed = Convert.FromHexString(input.GetProperty("seedHex").GetString()!);
        byte[] nonce = Convert.FromHexString(input.GetProperty("nonceHex").GetString()!);
        int cutIndex = input.GetProperty("cutIndex").GetInt32();
        using var chosen = E04Shuffle.Create(matchId, round, ruleset, seed, nonce, cutIndex);
        using var fallback = E04Shuffle.Create(matchId, round, ruleset, seed, nonce);
        Need(document.GetProperty("vectorId").GetString() == "E04-TV-001" &&
            input.GetProperty("shuffleAlgorithmId").GetString() == E04Shuffle.AlgorithmId &&
            Convert.ToHexString(E04Shuffle.Context(matchId, round, ruleset)).Equals(
                expected.GetProperty("contextHex").GetString(), StringComparison.OrdinalIgnoreCase) &&
            chosen.CommitmentHex == expected.GetProperty("commitmentHex").GetString() &&
            chosen.Deck.SequenceEqual(Cards(expected.GetProperty("cutDeck"))) &&
            chosen.Deck.Skip(52 - cutIndex).Concat(chosen.Deck.Take(52 - cutIndex))
                .SequenceEqual(Cards(expected.GetProperty("shuffledDeck"))) &&
            fallback.CutIndex == expected.GetProperty("fallbackCutIndex").GetInt32() &&
            fallback.CommitmentHex == chosen.CommitmentHex, "Official C# vector mismatch");

        const int samples = 2048;
        var firstCards = new int[52];
        var fallbackCuts = new int[51];
        for (int trial = 0; trial < samples; trial++)
        {
            var trialId = trial.ToString(CultureInfo.InvariantCulture);
            var fixtureSeed = SHA256.HashData(Encoding.ASCII.GetBytes("E04 acceptance seed " + trialId));
            var fixtureNonce = SHA256.HashData(Encoding.ASCII.GetBytes("E04 acceptance nonce " + trialId))[..16];
            using var left = E04Shuffle.Create(SyntheticMatch, (ulong)trial + 1, ClassicRules.ImmutableId,
                fixtureSeed, fixtureNonce);
            int explicitCut = trial % 51 + 1;
            using var right = E04Shuffle.Create(SyntheticMatch, (ulong)trial + 1, ClassicRules.ImmutableId,
                fixtureSeed, fixtureNonce, explicitCut);
            var shift = (explicitCut - left.CutIndex + 52) % 52;
            Need(left.Deck.Order().SequenceEqual(Enumerable.Range(0, 52)) &&
                left.Deck.Skip(shift).Concat(left.Deck.Take(shift)).SequenceEqual(right.Deck) &&
                left.CommitmentHex == right.CommitmentHex,
                "Synthetic deck must remain a permutation and cut only a rotation");
            firstCards[right.Deck[0]]++;
            fallbackCuts[left.CutIndex - 1]++;
        }

        double firstChi = ChiSquared(firstCards, samples);
        double fallbackChi = ChiSquared(fallbackCuts, samples);
        // Broad fixed regression sentinels. These are not a certification of
        // uniform cryptographic randomness or a probability of fair operation.
        Need(firstChi <= 2.5 * (firstCards.Length - 1) && fallbackChi <= 2.5 * (fallbackCuts.Length - 1),
            "Synthetic distribution outside the diagnostic limits");
        Console.WriteLine(FormattableString.Invariant(
            $"E04-TV-001 and {samples} synthetic properties: first chi-square={firstChi:F2}; cut chi-square={fallbackChi:F2}."));
    }

    private static double ChiSquared(int[] counts, int samples)
    {
        double expected = (double)samples / counts.Length;
        return counts.Sum(count => (count - expected) * (count - expected) / expected);
    }

    private static void VerifyPresentation(GameSnapshot[] initial, GameSnapshot[] final, HokmGame replay)
    {
        int[] rates = [15, 30, 60, 120];
        for (int seat = 0; seat < 4; seat++)
        {
            foreach (bool skip in new[] { false, true })
            {
                var timeline = new DealAnimationTimeline();
                var fps = rates[seat];
                double start = 5;
                timeline.NotePendingCut();
                timeline.Observe(initial[seat].round, seat, 0, 0, GamePhase.Waiting,
                    false, false, start, 0, 2);
                Observe(timeline, initial[seat], start, 1);
                Need(timeline.At(start).Cue == DealMotionCue.Shuffle, "Confirmed cut begins a public visual sequence");
                int? lastStage = null;
                for (int frame = 0; frame <= fps * 4; frame++)
                {
                    double now = start + (double)frame / fps;
                    if (frame == fps) Observe(timeline, final[seat], now, frame);
                    if (skip && frame == fps * 3 / 2)
                    {
                        timeline.SkipNow(frame);
                        Need(timeline.At(now).Cue == DealMotionCue.None, "Skip clears all outstanding motion");
                    }
                    Observe(timeline, frame < fps ? initial[seat] : final[seat], now, frame);
                    var cue = timeline.At(now);
                    if (skip && frame >= fps * 3 / 2)
                        Need(cue.Cue == DealMotionCue.None, "Skip cannot replay consumed packets");
                    if (cue.Cue != DealMotionCue.Packet) continue;
                    Need(cue.Stage >= (lastStage ?? 0) && cue.Progress is >= 0 and <= 1, "Monotone bounded packet cues");
                    lastStage = cue.Stage;
                }
                Need(timeline.At(start + 4).Cue == DealMotionCue.None && (skip || lastStage == 2),
                    "Motion reaches the authoritative settled state");
                ExpectSame(final[seat], replay.Snapshot(seat));
            }

            foreach(int speed in Enumerable.Range(0,DealAnimationTimeline.SpeedCount))
            {
                var jitter=new DealAnimationTimeline();
                double now=10;
                jitter.NotePendingCut();
                // All four seat clocks run the identical pure runtime timeline,
                // but include missed frames, stale packets and clock rollback.
                jitter.Observe(initial[seat].round,seat,initial[seat].dealCursor,initial[seat].cutIndex,
                    (GamePhase)initial[seat].phase,false,false,now,1,speed);
                var first=jitter.At(now);
                Need(speed==0?first.Cue==DealMotionCue.None:first.Cue==DealMotionCue.Shuffle,"speed setting uses public cue only");
                int fps=rates[seat];
                for(int frame=2;frame<=fps;frame++)
                {
                    double step=(frame%7==0?3d:1d)/fps;
                    now+=step;
                    jitter.Observe(initial[seat].round,seat,initial[seat].dealCursor,initial[seat].cutIndex,
                        (GamePhase)initial[seat].phase,false,false,now,frame,speed);
                    var cue=jitter.At(now);
                    Need(cue.Progress is >=0 and <=1,"jitter frame bounded");
                }
                Need(jitter.At(now-0.01).Cue==DealMotionCue.None,"clock rollback must not replay motion");
                now+=1d/fps;
                jitter.Observe(final[seat].round,seat,final[seat].dealCursor,final[seat].cutIndex,
                    (GamePhase)final[seat].phase,false,false,now,fps+1,speed);
                Need(jitter.At(now).Cue==DealMotionCue.None,"coherent post-rollback baseline must not replay packets");
                jitter.Observe(initial[seat].round,seat,initial[seat].dealCursor,initial[seat].cutIndex,
                    (GamePhase)initial[seat].phase,false,false,now+.01,fps,speed);
                Need(jitter.At(now+.01).Cue==DealMotionCue.None,"out-of-order frame must not rewind renderer");
                now+=.02;
                jitter.Observe(final[seat].round,seat,final[seat].dealCursor,final[seat].cutIndex,
                    (GamePhase)final[seat].phase,false,false,now,fps+2,speed);
                Need(jitter.At(now).Cue==DealMotionCue.None,"fresh authority baseline after stale frame");
                jitter.RequireFreshBaseline();
                jitter.Observe(final[seat].round,seat,final[seat].dealCursor,final[seat].cutIndex,
                    (GamePhase)final[seat].phase,false,false,now+.02,fps+3,speed);
                Need(jitter.At(now+.02).Cue==DealMotionCue.None,"authority loss cannot replay intervening deal steps");
                ExpectSame(final[seat],replay.Snapshot(seat));
            }

            var resumed = new DealAnimationTimeline();
            resumed.RequireFreshBaseline();
            Observe(resumed, final[seat], 5, 1);
            Need(resumed.At(5).Cue == DealMotionCue.None, "Reconnect uses current baseline without replaying deals");

            var resumedCut = new DealAnimationTimeline();
            resumedCut.RequireFreshBaseline();
            resumedCut.NotePendingCut();
            resumedCut.Observe(initial[seat].round,seat,0,0,GamePhase.Waiting,false,false,20,1,2);
            resumedCut.NotePendingCut();
            Observe(resumedCut,initial[seat],20.1,2);
            Need(resumedCut.At(20.1).Cue==DealMotionCue.None,
                "retained waiting cut cannot cancel resume baseline");
            resumedCut.NotePendingCut();
            resumedCut.Observe(initial[seat].round+1,seat,initial[seat].dealCursor,initial[seat].cutIndex,
                (GamePhase)initial[seat].phase,false,false,21,3,2);
            Need(resumedCut.At(21).Cue==DealMotionCue.Shuffle,
                "a later new-round cut after coherent baseline still shows legitimate motion");
        }
        Console.WriteLine("PASS: S12-W04-T04 retained pending cut cannot override fresh baseline on four synthetic seats");
        Console.WriteLine("E04 presentation timeline checked at synthetic 15/30/60/120 FPS, with and without Skip.");
        Console.WriteLine("PASS: S12-W04-T04 same four seat replay states, all motion speeds, frame gaps, stale frame, backward clock and authority-loss baselines; synthetic");
    }

    private static void Observe(DealAnimationTimeline timeline, GameSnapshot snapshot, double time, int frame) =>
        timeline.Observe(snapshot.round, snapshot.yourSeat, snapshot.dealCursor, snapshot.cutIndex,
            (GamePhase)snapshot.phase, snapshot.trick.Length != 0, false, time, frame, 2);

    private static void CheckScope(JsonElement state, int seat, GameSnapshot view, int[] cursors)
    {
        Need(view.yourSeat == seat &&
            state.GetProperty("game").EnumerateObject().Select(property => property.Name).ToHashSet()
                .SetEquals(SeatSnapshotFields), "Exact public + own-seat state shape");
        var publicDeals = state.GetProperty("publicRoundDeals").EnumerateArray().ToArray();
        var privateDeals = state.GetProperty("privateRoundDeals").EnumerateArray().ToArray();
        Need(publicDeals.Length == cursors.Length && privateDeals.Length == cursors.Length, "Bounded packet delivery");
        for (int i = 0; i < cursors.Length; i++)
        {
            var publicDeal = publicDeals[i];
            var privateDeal = privateDeals[i];
            var metadata = publicDeal.GetProperty("metadata");
            var privateMetadata = privateDeal.GetProperty("metadata");
            int count = publicDeal.GetProperty("packetCardsPerSeat").GetInt32();
            int cursor = cursors[i];
            var cards = Cards(privateDeal.GetProperty("cards"));
            Need(publicDeal.EnumerateObject().Select(p => p.Name).ToHashSet()
                    .SetEquals(new[] { "metadata", "dealCursor", "packetCardsPerSeat", "totalCardsPerSeat" }) &&
                metadata.GetProperty("recipientSeat").ValueKind == JsonValueKind.Null &&
                publicDeal.GetProperty("dealCursor").GetInt32() == cursor &&
                privateMetadata.GetProperty("recipientSeat").GetInt32() == seat &&
                privateDeal.GetProperty("dealCursor").GetInt32() == cursor &&
                metadata.GetProperty("eventId").GetGuid() == privateDeal.GetProperty("publicEventId").GetGuid() &&
                cards.SequenceEqual(view.hand.Skip(cursor / 4 - count).Take(count)),
                "Public counts contain no cards and private packet binds to the authenticated own hand");
        }
    }

    private static void ExpectSame(GameSnapshot left, GameSnapshot right)
    {
        Need(left.phase == right.phase && left.turn == right.turn && left.trump == right.trump &&
            left.dealCursor == right.dealCursor && left.cutIndex == right.cutIndex &&
            left.shuffleCommitment == right.shuffleCommitment && left.hand.SequenceEqual(right.hand),
            "Presentation and exact authority replay retain the same commitment, turn and hand");
    }


    internal static async Task RunLanParityAsync()
    {
        using var store = new FixtureStore();
        var clock = new FixtureClock();
        Guid id = new("e0400000-0000-4000-8000-000000000321");
        Guid[] seats = Enumerable.Range(1,4).Select(seat => new Guid(seat, 0, 0, new byte[8])).ToArray();
        var backend = OpenRoom(id, seats, clock, store);
        backend.Cut(seats[3], new CutCardRequest(17, Guid.NewGuid(), Cursor(State(backend,seats[3]))));
        var proof = store.Proofs.Single();
        // Only the fixture supplies the backend's synthetic proof to the LAN
        // authority. Production hosts continue creating random private deals.
        using var host = new LanHost(id, (match, round, rule) => E04Shuffle.Create(match, round, rule, proof.Seed, proof.Nonce));
        int port = host.Start(System.Net.IPAddress.Loopback, 0);
        using var g1 = new LanClient();
        using var g2 = new LanClient();
        using var g3 = new LanClient();
        LanClient[] guests = { g1, g2, g3 };
        var transports = guests.Select((g,i) => g.ConnectAsync("127.0.0.1",host.GetJoinCode(i+1),port)).ToArray();
        async Task Until(Func<bool> condition, string label)
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            while (!condition() && System.Diagnostics.Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5))
            {
                host.Pump();
                foreach (var guest in guests) guest.Pump();
                await Task.Delay(5);
            }
            Need(condition(), "LAN parity: " + label);
        }
        static string Encode(GameSnapshot value) => JsonSerializer.Serialize(value,JsonOptions.Default);
        int snapshots = 0;
        async Task Compare(bool waitForGuests)
        {
            var expected = seats.Select(account => Snapshot(State(backend,account))).ToArray();
            bool HostMatches() => Enumerable.Range(0,4).All(seat => Encode(host.Game.Snapshot(seat)) == Encode(expected[seat]));
            bool GuestsMatch() => guests.Select((g,i) => g.Snapshot is { } snap && Encode(snap) == Encode(expected[i+1])).All(x => x);
            await Until(() => HostMatches() && (!waitForGuests || GuestsMatch()), "exact per-seat snapshot");
            snapshots += waitForGuests ? 7 : 4;
        }
        await Until(() => guests.All(g => g.CutSeat == 3 && g.CutCommitment == proof.Commitment), "same pre-cut commitment");
        g3.SelectCut(17);
        await Compare(true);
        backend.ChooseTrump(seats[0], new VersionedTrumpRequest(0,Guid.NewGuid(),Cursor(State(backend,seats[0]))));
        host.LocalChooseTrump(0);
        await Compare(true);
        int plays = 0;
        while (backend.View().Phase == (int)GamePhase.Playing && plays < 52)
        {
            var view = Snapshot(State(backend,seats[0]));
            int seat = view.turn;
            var own = State(backend,seats[seat]);
            var hand = Snapshot(own);
            int card = ClassicRules.LegalCards(hand.hand,hand.ledSuit)[0];
            backend.Play(seats[seat], new VersionedPlayRequest(card,Guid.NewGuid(),Cursor(own)));
            if (seat == 0) host.LocalPlay(card);
            else guests[seat-1].Play(card);
            // LAN immediately announces the next cut after the round closes.
            // The final core state remains available for exact comparison, while
            // guest presentations intentionally stop showing the previous hand.
            await Compare(backend.View().Phase == (int)GamePhase.Playing);
            plays++;
        }
        Need(plays >= 28 && plays <= 52 && backend.View().Phase != (int)GamePhase.Playing,
            "LAN parity completes round under shared rules");
        host.Dispose();
        await Task.WhenAll(transports).WaitAsync(TimeSpan.FromSeconds(5));
        Console.WriteLine($"PASS: S05-W04-T01 real backend and LAN authority same E04 proof, {plays} identical legal plays, {snapshots} exact seat snapshots");
    }

    private static GameRoom OpenRoom(Guid matchId, Guid[] seats, FixtureClock clock, FixtureStore store)
    {
        var room = new GameRoom(matchId, "E04-demo", "free", seats[0], 30,
            ClassicRules.ImmutableId, clock, store, requireCut: true);
        foreach (var seat in seats.Skip(1)) room.Join(seat);
        return room;
    }

    private static JsonElement State(GameRoom room, Guid account) =>
        JsonSerializer.SerializeToElement(room.State(account), JsonOptions.Default);

    private static GameSnapshot Snapshot(JsonElement state) =>
        state.GetProperty("game").Deserialize<GameSnapshot>(JsonOptions.Default)
            ?? throw new InvalidOperationException("Expected an authority state.");

    private static long Cursor(JsonElement state) => state.GetProperty("stateVersion").GetInt64();
    private static int[] Cards(JsonElement cards) => cards.EnumerateArray().Select(x => x.GetInt32()).ToArray();

    private static void Gate(string gate, Action assertion)
    {
        assertion();
        Console.WriteLine(gate + " PASS");
    }

    private static void Need(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    private sealed class FixtureClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch.AddDays(1);
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(TimeSpan amount) => _now += amount;
    }

    private sealed class FixtureStore : IMatchEventStore, IMatchTransitionStore, IDisposable
    {
        internal List<MatchEventV1> Events { get; } = [];
        internal List<ReplayRoundSecretV1> Proofs { get; } = [];
        internal string? PendingCommitment { get; private set; }

        public void SaveCheckpoint(RoomCheckpointV1 checkpoint) => SaveCheckpoint(checkpoint, null);

        public void SaveCheckpoint(RoomCheckpointV1 checkpoint, E04Round? pendingCut)
        {
            Need(checkpoint.PendingRound.HasValue == (pendingCut != null), "Fixture checkpoint scope");
            PendingCommitment = pendingCut?.CommitmentHex;
        }

        public void AppendTransition(Guid roomId, IReadOnlyList<TransitionEventV1> events,
            RoomCheckpointV1 checkpoint, E04Round? pendingCut = null)
        {
            foreach (var transition in events)
                Append(roomId, transition.Command, transition.PublicValue, transition.PreparedRound, transition.Outcome);
            SaveCheckpoint(checkpoint, pendingCut);
        }

        public void Append(Guid roomId, CommandV1 command, int? publicValue,
            E04Round? preparedRound, RoundOutcomeV1? outcome)
        {
            Events.Add(new(command.Sequence, command.ActionId, command.ActorSeat,
                command.RulesetVersion, command.Timestamp, command.Sequence, command.Kind, publicValue));
            if (preparedRound != null)
                Proofs.Add(new((long)preparedRound.RoundNumber, (byte[])preparedRound.Seed.Clone(),
                    (byte[])preparedRound.Nonce.Clone(), preparedRound.CommitmentHex,
                    preparedRound.CutIndex, E04Shuffle.AlgorithmId));
        }

        internal ReplayBundleV1 Bundle(Guid matchId) => new(matchId, ClassicRules.ImmutableId, Events.Count,
            Events.ToArray(), Proofs.Select(p => new ReplayRoundSecretV1(p.Round, (byte[])p.Seed.Clone(),
                (byte[])p.Nonce.Clone(), p.Commitment, p.Cut, p.Algorithm)).ToArray());

        public void Dispose()
        {
            foreach (var proof in Proofs) proof.Dispose();
        }
    }
}
