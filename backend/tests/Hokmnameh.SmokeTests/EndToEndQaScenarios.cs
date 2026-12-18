using System.IO.Pipelines;
using System.Text.Json;
using Hokmnameh.Api;
using Hokmnameh.Core;
using Hokmnameh.Unity;

internal static class EndToEndQaScenarios
{
    private static readonly DateTimeOffset QuarterBoundary = new(2026, 4, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Wire = JsonOptions.Default;
    private const int MaxAuthoritySteps = 900;

    internal static async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var accounts = Enumerable.Range(1, 4).Select(SyntheticId).ToArray();
        await FourSeatRoomAsync(accounts, deadline.Token);
        Console.WriteLine("S13-W01 online authority, replacement, reconnect and completion");
        await LocalSeatChannelsAsync(deadline.Token);
        Console.WriteLine("S13-W01 LAN pair and private state contracts");
        PracticeControl(accounts[0], deadline.Token);
        EconomyAndSeason(accounts);
        Console.WriteLine("S13-W01 practice control, economy, season and reactions");
        LocalizedLayout();
        DeviceCapturePolicy();
        InstalledArtifactPolicy();
        EvidencePairPolicy();
        CandidateBindingPolicy();
        Console.WriteLine("S13-W01 Persian/English HUD layout contract");
    }

    private static async Task FourSeatRoomAsync(Guid[] accounts, CancellationToken ct)
    {
        var events = new OutcomeCapture();
        var room = new GameRoom(SyntheticId(51), "QA-S13", "free", accounts[0], 30,
            ClassicRules.ImmutableId, new ManualTimeProvider(QuarterBoundary), events, requireCut: true);
        var connections = accounts.Select((_, seat) => SyntheticId(10 + seat)).ToArray();
        var sockets = accounts.Select(_ => new CapturingSocket()).ToArray();
        try
        {
            for (var seat = 1; seat < 4; seat++)
                Check(room.Join(accounts[seat]).Seat == seat, "Four distinct original members");
            Check(room.Join(accounts[2]).Seat == 2 && room.View().PlayerCount == 4, "Join is idempotent");
            for (var seat = 0; seat < 4; seat++)
                room.RegisterSocket(connections[seat], sockets[seat], accounts[seat]);

            var cut = JsonSerializer.SerializeToElement(room.State(accounts[3]), Wire);
            Check(ValidOnlineProjection(cut,3,null),"actual initial cut projection accepted without previous hand");
            Check(cut.GetProperty("isYourCut").GetBoolean(), "Cut authority belongs to the fourth seat");
            room.Cut(accounts[3], new(17, SyntheticId(20), cut.GetProperty("cutStateVersion").GetInt64()));
            await room.BroadcastAsync(ct);
            CheckFourPrivateFrames(sockets, ClassicRules.PreliminaryCardsPerSeat);

            var chooser = Read(room, accounts[0]);
            var validChooser=JsonSerializer.SerializeToElement(room.State(accounts[0]), Wire);
            var duplicateHand=Read(room,accounts[0]).Game;
            duplicateHand.hand[1]=duplicateHand.hand[0];
            Check(!ValidOnlineProjection(validChooser,0,duplicateHand),"duplicate hand cannot promote online cursor");
            var impossible=Read(room,accounts[0]).Game;
            impossible.tricksWon[0]=int.MaxValue;
            Check(!ValidOnlineProjection(validChooser,0,impossible),"overflowing trick counts rejected");
            var wrongSeat=Read(room,accounts[0]).Game;
            wrongSeat.yourSeat=1;
            Check(!ValidOnlineProjection(validChooser,0,wrongSeat),"foreign private hand rejected");
            Check(!OnlineSnapshotPolicy.Valid(0,"practice",ClassicRules.ImmutableId,4,(int)GamePhase.ChoosingTrump,true,null,null,
                "2030-01-01T00:00:00Z","human",0,false,false,chooser.Game),"contradictory turn flag rejected");
            Check(!OnlineSnapshotPolicy.Valid(0,"free","different-rules",4,(int)GamePhase.ChoosingTrump,true,null,null,
                "2030-01-01T00:00:00Z","human",0,true,false,chooser.Game),"wrong ruleset rejected");
            room.ChooseTrump(accounts[0], new VersionedTrumpRequest(HokmBot.PickTrump(chooser.Game),
                SyntheticId(21), chooser.Version));
            await room.BroadcastAsync(ct);
            CheckFourPrivateFrames(sockets, ClassicRules.CardsPerSeat);

            var control = Read(room, accounts[0]);
            Check(control.Game.turn == 0, "Hakem leads the first trick");
            var mailbox = new RealtimeMailbox();
            long oldEpoch = mailbox.Begin();
            mailbox.Publish(oldEpoch, sockets[0].Messages[^1], control.Version);
            mailbox.End(oldEpoch);
            room.RemoveSocket(connections[0]);
            room.Leave(accounts[0], new(control.Epoch, SyntheticId(22)));
            var replaced = Read(room, accounts[0]);
            Check(replaced.Control == "replacement-bot" && replaced.Epoch == control.Epoch + 1,
                "Explicit handover binds replacement to the original seat");
            Check(room.Tick(), "Replacement plays a server-authoritative move");
            var played = Read(room, accounts[0]);
            Check(played.Version == replaced.Version + 1 &&
                played.Game.trick.Length == 1 && played.Game.trick[0].seat == 0 &&
                played.Game.hand.Length == ClassicRules.CardsPerSeat - 1 &&
                events.AutomaticSeats.Contains(0), "Replacement commits one legal move for its seat");

            var wrongTurn=Read(room,accounts[0]).Game;
            wrongTurn.turn=(wrongTurn.turn+1)%4;
            Check(!LanWire.IsPrivateRoundView(wrongTurn,0),"public next seat must follow lead and trick cursor");
            var wrongLead=Read(room,accounts[0]).Game;
            wrongLead.trick[0].seat=1;
            Check(!LanWire.IsPrivateRoundView(wrongLead,0),"first trick cannot start at a foreign lead seat");
            var falseVoid=Read(room,accounts[0]).Game;
            falseVoid.observedVoidSuits[0]|=1<<HokmGame.SuitOf(falseVoid.hand[0]);
            Check(!LanWire.IsPrivateRoundView(falseVoid,0),"own hand cannot contradict public void suit observation");
            using var reconnected = new CapturingSocket();
            room.RegisterSocket(SyntheticId(23), reconnected, accounts[0]);
            await room.BroadcastAsync(ct);
            room.RemoveSocket(SyntheticId(23));
            var newEpoch = mailbox.Begin();
            mailbox.Publish(newEpoch, reconnected.Messages.Single(), played.Version);
            mailbox.Publish(oldEpoch, sockets[0].Messages[^1], control.Version);
            Check(mailbox.TryRead(out var recovered, out var epoch) && epoch == newEpoch,
                "A delayed frame cannot replace the reconnect generation");
            using (var frame = JsonDocument.Parse(recovered))
                Check(frame.RootElement.GetProperty("stateVersion").GetInt64() == played.Version &&
                    frame.RootElement.GetProperty("state").GetProperty("yourSeat").GetInt32() == 0,
                    "Reconnected member receives the same committed seat and cursor");

            room.Reclaim(accounts[0], new(played.Epoch, SyntheticId(24)));
            var reclaimed = Read(room, accounts[0]);
            Check(reclaimed.Control == "human" && reclaimed.Epoch == played.Epoch + 1,
                "Current control epoch returns the original seat to its member");
            for (var seat = 1; seat < 4; seat++) room.RemoveSocket(connections[seat]);
            // Replace all four sockets and mailboxes after a real authority
            // handover/reclaim. A delayed prior connection frame/ACK must not
            // alter the recovered private seat, cursor or cumulative ACK.
            var freshSockets=accounts.Select(_=>new CapturingSocket()).ToArray();
            try
            {
                for(int seat=0;seat<4;seat++) room.RegisterSocket(SyntheticId(100+seat),freshSockets[seat],accounts[seat]);
                await room.BroadcastAsync(ct);
                var cards=new HashSet<int>();
                for(int seat=0;seat<4;seat++)
                {
                    var m=new RealtimeMailbox();var previous=m.Begin();
                    m.Publish(previous,sockets[seat].Messages[0],control.Version);m.Acknowledge(previous,control.Version);m.End(previous);
                    var current=m.Begin();
                    m.Publish(current,freshSockets[seat].Messages.Single(),reclaimed.Version);
                    m.Publish(previous,sockets[seat].Messages[0],control.Version);m.Acknowledge(previous,long.MaxValue);
                    Check(m.TryRead(out var body,out var gen)&&gen==current&&m.TakeAck(current)==-1,"old frame and ACK cannot cross reconnect generation");
                    using var data=JsonDocument.Parse(body);
                    var snapshot=data.RootElement.GetProperty("state").Deserialize<GameSnapshot>(Wire)!;
                    var authority=Read(room,accounts[seat]);
                    Check(data.RootElement.GetProperty("stateVersion").GetInt64()==authority.Version&&
                        snapshot.yourSeat==seat&&LanWire.IsPrivateRoundView(snapshot,seat)&&
                        snapshot.hand.SequenceEqual(authority.Game.hand)&&snapshot.hand.All(cards.Add)&&
                        snapshot.turn==authority.Game.turn&&snapshot.shuffleCommitment==authority.Game.shuffleCommitment,
                        "four reconnect generations agree on exact current authority with distinct private hands");
                    m.Acknowledge(current,authority.Version);m.Acknowledge(current,authority.Version-1);
                    Check(m.TakeAck(current)==authority.Version&&m.TakeAck(current)==-1,"current epoch cumulative ACK monotone");
                }
                Check(cards.Count==51,"bot consumed one card, no overlapping or leaked hand");
            }
            finally
            {
                for(int seat=0;seat<4;seat++){room.RemoveSocket(SyntheticId(100+seat));freshSockets[seat].Dispose();}
            }
            Console.WriteLine("PASS: S13-W01-T01 four actual authority socket reconnect generations preserve own hands, cursor and ACK isolation");
            var terminal = Finish(room, accounts, ct);
            Check(terminal.winnerTeam is 0 or 1 && terminal.matchPoints[terminal.winnerTeam] >= ClassicRules.MatchTargetPoints,
                "A reclaimed four-seat match reaches a terminal winner");
            Check(events.ClosedRounds.Count == terminal.round && (events.ClosedRounds[0].EligibleSeats & 1) == 0,
                "An assisted seat stays ineligible for the round despite reclaim");
            foreach(var account in accounts) Read(room,account);
            Console.WriteLine("PASS: S04-W02-T03 S05-W03-T01 S13-W01-T01 exact per-seat count, ordered public trick, next turn, winner and void-suit fences");
            Console.WriteLine("PASS: S04-W02-T03 and S13-W01-T01 authoritative online projection shape validates each phase, rejects duplicate/foreign hand and inconsistent authority flags");
        }
        finally
        {
            room.DisconnectActorSockets();
            foreach (var socket in sockets) socket.Dispose();
        }
    }

    private static GameSnapshot Finish(GameRoom room, IReadOnlyList<Guid> accounts, CancellationToken ct)
    {
        bool duplicateHistoryTested=false;
        for (int step = 0; step < MaxAuthoritySteps; step++)
        {
            ct.ThrowIfCancellationRequested();
            var state = JsonSerializer.SerializeToElement(room.State(accounts[0]), Wire);
            if (room.View().CutPhase == "CUT_PENDING")
            {
                var cutter = Enumerable.Range(0, accounts.Count).FirstOrDefault(seat =>
                    JsonSerializer.SerializeToElement(room.State(accounts[seat]), Wire).GetProperty("isYourCut").GetBoolean(), -1);
                if (cutter >= 0)
                    room.Cut(accounts[cutter], new(19, Guid.NewGuid(), state.GetProperty("cutStateVersion").GetInt64()));
                else
                    Check(room.Tick(), "A replacement may complete its cut");
                continue;
            }
            var current = Read(room, accounts[0]);
            var phase = (GamePhase)current.Game.phase;
            for(int seat=1;seat<accounts.Count;seat++)
                Check(LanWire.IsPrivateRoundView(Read(room,accounts[seat]).Game,seat),"all four views validate at every settled state");
            if (!duplicateHistoryTested && current.Game.lastTrick.Length==4)
            {
                var invalidHistory=Read(room,accounts[0]).Game;
                invalidHistory.lastTrick[1].card=invalidHistory.lastTrick[0].card;
                var frame=JsonSerializer.SerializeToElement(room.State(accounts[0]),Wire);
                Check(!ValidOnlineProjection(frame,0,invalidHistory),"duplicate card in last trick rejected for both LAN and online");
                var wrongWinner=Read(room,accounts[0]).Game;
                wrongWinner.lastTrickWinner=(wrongWinner.lastTrickWinner+1)%4;
                Check(!LanWire.IsPrivateRoundView(wrongWinner,0),"last trick winner must agree with public cards/trump");
                var wrongOrder=Read(room,accounts[0]).Game;
                (wrongOrder.lastTrick[1],wrongOrder.lastTrick[2])=(wrongOrder.lastTrick[2],wrongOrder.lastTrick[1]);
                Check(!LanWire.IsPrivateRoundView(wrongOrder,0),"last trick must be ordered counter-clockwise");
                var misallocated=Read(room,accounts[0]).Game;
                misallocated.handCounts[1]--;
                misallocated.handCounts[2]++;
                Check(!LanWire.IsPrivateRoundView(misallocated,0),"equal total cannot hide incorrect other-seat counts");
                var missingHistory=Read(room,accounts[0]).Game;
                missingHistory.lastTrick=Array.Empty<CardPlayed>();missingHistory.lastTrickWinner=-1;
                Check(!LanWire.IsPrivateRoundView(missingHistory,0),"nonzero completed count requires latest public trick");
                duplicateHistoryTested=true;
            }
            if (phase == GamePhase.Finished)
            {
                Check(duplicateHistoryTested,"full round exercised history validation");
                return current.Game;
            }
            if (phase == GamePhase.Waiting || current.Game.turn >= accounts.Count)
            {
                Check(room.Tick(), "Only a round boundary or bot control advances the clock-free fixture");
                continue;
            }
            int turn = current.Game.turn;
            var acting = Read(room, accounts[turn]);
            if (phase == GamePhase.ChoosingTrump)
                room.ChooseTrump(accounts[turn], new VersionedTrumpRequest(HokmBot.PickTrump(acting.Game),
                    Guid.NewGuid(), acting.Version));
            else
                room.Play(accounts[turn], new VersionedPlayRequest(
                    ClassicRules.LegalCards(acting.Game.hand, acting.Game.ledSuit).Min(), Guid.NewGuid(), acting.Version));
        }
        throw new InvalidOperationException("A fixture match must finish within the authority step bound");
    }

    private static void CheckFourPrivateFrames(CapturingSocket[] sockets, int expectedHand)
    {
        var distinct = new HashSet<int>();
        long? cursor = null;
        string? commitment = null;
        for (int seat = 0; seat < sockets.Length; seat++)
        {
            using var frame = JsonDocument.Parse(sockets[seat].Messages[^1]);
            var root = frame.RootElement;
            Check(RealtimeEnvelope.TryRoomStateVersion(root.GetRawText(),true,out var actualPush) &&
                actualPush==root.GetProperty("stateVersion").GetInt64(),"actual authority WS envelope shape");
            var game = root.GetProperty("state").Deserialize<GameSnapshot>(Wire);
            Check(game is not null && LanWire.IsPrivateRoundView(game, seat) &&
                game.hand.Length == expectedHand && game.hand.All(distinct.Add), "Only one disjoint private hand per socket");
            long version = root.GetProperty("stateVersion").GetInt64();
            cursor ??= version;
            commitment ??= game!.shuffleCommitment;
            Check(cursor == version && commitment == game!.shuffleCommitment, "Seats agree on the public round and cursor");
            var privatePackets = root.GetProperty("privateRoundDeals");
            Check(privatePackets.GetArrayLength() == (expectedHand == ClassicRules.PreliminaryCardsPerSeat ? 1 : 2),
                "Only committed boundary packets for the caller are projected");
            foreach (var deal in privatePackets.EnumerateArray())
                Check(deal.GetProperty("metadata").GetProperty("recipientSeat").GetInt32() == seat,
                    "Private E-04 metadata selects the bound recipient");
        }
        Check(distinct.Count == expectedHand * 4, "The four legal packets do not overlap");
    }

    private static async Task LocalSeatChannelsAsync(CancellationToken ct)
    {
        var matchId = SyntheticId(52);
        var hostGame = new HokmGame(matchId);
        using var prepared = E04Shuffle.Create(matchId, 1, ClassicRules.ImmutableId,
            Enumerable.Range(1, 32).Select(value => (byte)value).ToArray(),
            Enumerable.Range(41, 16).Select(value => (byte)value).ToArray(), 17);
        hostGame.StartRound(0, prepared);
        hostGame.ChooseTrump(0, HokmBot.PickTrump(hostGame.Snapshot(0)));
        var seats = Enumerable.Range(0, 4).Select(_ => LanSecureChannel.NewSecret()).ToArray();
        try
        {
            // The three guest links exercise actual pairing and wire payloads. Pipe streams
            // stay in-process and have a finite cancellation budget.
            var guests = Enumerable.Range(1, 3).Select(seat => RoundTripSeatAsync(hostGame.Snapshot(seat), seat, seats, ct));
            int[] confirmed = await Task.WhenAll(guests);
            Check(confirmed.SequenceEqual(new[] { 1, 2, 3 }) && LanWire.IsPrivateRoundView(hostGame.Snapshot(0), 0),
                "A local host with three independently paired peers scopes every private view");
        }
        finally
        {
            foreach (var secret in seats) System.Security.Cryptography.CryptographicOperations.ZeroMemory(secret);
        }
    }

    private static async Task<int> RoundTripSeatAsync(GameSnapshot view, int seat, byte[][] seatSecrets, CancellationToken ct)
    {
        var toGuest = new Pipe();
        var toHost = new Pipe();
        await using var host = new InProcessPipeStream(toHost.Reader.AsStream(), toGuest.Writer.AsStream(), ct);
        await using var guest = new InProcessPipeStream(toGuest.Reader.AsStream(), toHost.Writer.AsStream(), ct);
        var hostTask = Task.Run(() =>
        {
            var channel = LanSecureChannel.Accept(host, seatSecrets, out int bound);
            Check(bound == seat && view.yourSeat == bound, "Pairing binds the host's outgoing view");
            channel.Write(JsonSerializer.Serialize(new LanPacket
            {
                type = "state", seat = bound, version = 1, state = JsonSerializer.Serialize(view, Wire)
            }, Wire));
            Check(JsonSerializer.Deserialize<LanPacket>(channel.Read(), Wire) is { type: "ping" } ping &&
                LanWire.IsGuestCommand(ping), "A supported guest command arrives on the paired link");
            return bound;
        }, ct);
        var guestTask = Task.Run(() =>
        {
            var channel = LanSecureChannel.Connect(guest, seatSecrets[seat]);
            var packet = JsonSerializer.Deserialize<LanPacket>(channel.Read(), Wire);
            Check(packet is { type: "state", version: 1 } && packet.seat == seat &&
                JsonSerializer.Deserialize<GameSnapshot>(packet.state, Wire) is { } game &&
                LanWire.IsPrivateRoundView(game, seat), "A round-trip view is usable by its receiving LAN seat");
            channel.Write(JsonSerializer.Serialize(new LanPacket { type = "ping" }, Wire));
        }, ct);
        await Task.WhenAll(hostTask, guestTask);
        return await hostTask;
    }

    private static void PracticeControl(Guid owner, CancellationToken ct)
    {
        var events = new OutcomeCapture();
        var room = new GameRoom(SyntheticId(53), "QA-BOTS", "practice", owner, 30,
            ClassicRules.ImmutableId, new ManualTimeProvider(QuarterBoundary), events);
        try
        {
            var terminal = Finish(room, new[] { owner }, ct);
            Check(events.AutomaticSeats.SetEquals(new[] { 1, 2, 3 }) && terminal.winnerTeam is 0 or 1 &&
                events.ClosedRounds.Count > 0 && events.ClosedRounds.All(result => (result.EligibleSeats & ~1) == 0),
                "Practice bots play but never become eligible human seats");
        }
        finally { room.DisconnectActorSockets(); }
    }

    private static void EconomyAndSeason(Guid[] accounts)
    {
        var seats = accounts.Select((id, seat) => new RoyalResultSeat(id, seat % 2, true, true, false)).ToArray();
        var result = new RoyalAdjudicatedMatch(SyntheticId(60), SyntheticId(61), RoyalMatchMode.Ranked,
            RoyalAdjudicationStatus.Final, QuarterBoundary.AddMinutes(-5), QuarterBoundary, 0, seats);
        MatchSoftCoinDecision Coin(RoyalAdjudicatedMatch match, bool? bots) =>
            MatchSoftCoinBudget.Plan(accounts[0], new(match, bots), 10, 100, [], []).Decision;
        Check(Coin(result, false) == MatchSoftCoinDecision.Proposed &&
            Coin(result with { Mode = RoyalMatchMode.Practice }, false) == MatchSoftCoinDecision.NotEligible &&
            Coin(result with { Mode = RoyalMatchMode.Lan }, false) == MatchSoftCoinDecision.NotEligible &&
            Coin(result, true) == MatchSoftCoinDecision.NotEligible && Coin(result, null) == MatchSoftCoinDecision.NotEligible,
            "Practice, LAN, assisted or unattested results propose no soft coins");
        var subject = new RankedAdmissionSubject(accounts[0], true, true, true, false, new RankedSkill(100, 10),
            RankedParticipation.None, false);
        Check(RankedQueueAdmission.TryCreateSolo(accounts[0], subject, SyntheticId(62), QuarterBoundary, out var ticket) ==
            RankedAdmissionResult.Allowed && ticket?.FirstAccountId == accounts[0],
            "Ranked admission relies on eligibility facts without a wallet requirement");
        var policy = new RankedSeasonPolicy("qa-fixture", new[] { 0, 100, 200, 300, 400, 500 }, 5000);
        var before = RankedSeasonPolicy.WindowContaining(QuarterBoundary.AddTicks(-1));
        var after = RankedSeasonPolicy.WindowContaining(QuarterBoundary);
        Check(before.Id == "2026-Q1" && before.EndsBefore == QuarterBoundary && after.Id == "2026-Q2" &&
            after.StartsAt == QuarterBoundary && policy.PreviewResetCups(500, 100) == 300,
            "The UTC quarter changes exactly once and reset preview cannot grant cups");
        Check(TableReactionCatalog.Find("gg") is { Kind: "phrase" } &&
            TableReactionCatalog.Find("hello, this is free text") is null &&
            !TableReactionCatalog.View.DeliveryEnabled, "Table reactions are limited to approved catalog entries");
    }

    private static void LocalizedLayout()
    {
        foreach (int width in new[] { 300, 520, 720 })
        {
            var rtl = ProfileHudLayout.CreateResponsive(width, true, true, true);
            var ltr = ProfileHudLayout.CreateResponsive(width, false, true, true);
            foreach (var (fa, en) in new[] { (rtl.Avatar, ltr.Avatar), (rtl.Name, ltr.Name),
                (rtl.Level, ltr.Level), (rtl.Reputation, ltr.Reputation) })
                Check(fa.Width == en.Width && fa.Y == en.Y && Math.Abs(fa.X + en.X + en.Width - width) < 0.001,
                    "Both layouts preserve the same independent profile values");
        }
        Check(ProfileHudText.Level(12, true) == "سطح ۱۲" && ProfileHudText.Level(12, false) == "Lv 12" &&
            SafeAreaLayout.TryCreate(1080, 1920, 50, 90, 980, 1750, out var safe) && safe.Scale > 0,
            "Localized stat values and constrained viewport projection remain available");
    }

    private static void CandidateBindingPolicy()
    {
        string stage="https://staging.fixture.invalid/hokmnameh",prod="https://release.fixture.invalid/hokmnameh",commit=new string('a',40);
        Check(AndroidCandidateBinding.TryCreate("staging",stage,prod,stage+"/",commit,out var binding)&&
            binding!=null&&binding.Allows(stage)&&!binding.Allows(prod)&&!binding.Allows("http://127.0.0.1/hokmnameh"),
            "Android binding pins one channel, not production or local development");
        Check(!AndroidCandidateBinding.TryCreate("staging",stage,prod,prod,commit,out _)&&
            !AndroidCandidateBinding.TryCreate("production",stage,stage,stage,commit,out _)&&
            !AndroidCandidateBinding.TryCreate("staging",stage,prod,stage,new string('0',40),out _),
            "Android build binding rejects incorrect channel, shared host and missing candidate");
        foreach(var invalid in new[]{"https://localhost/hokmnameh","https://staging.fixture.invalid/foo/../hokmnameh",
            stage+"?unexpected=1",stage+"#fragment","https://user@staging.fixture.invalid/hokmnameh","https://staging.fixture.invalid/hokmnameh//"})
            Check(!AndroidCandidateBinding.TryEndpoint(invalid,out _),"Android endpoint rejects ambiguous or mixed address");
        var copy=new AndroidCandidateBinding{schemaVersion=AndroidCandidateBinding.Schema,channel="staging",api=stage,candidateCommit=commit};
        Check(binding!.SameAs(copy),"same candidate metadata");copy.candidateCommit=new string('b',40);
        Check(!binding.SameAs(copy),"local candidate asset cannot cross commits");
        static IReadOnlyList<string> Profile(string channel,bool bundle,string ext,bool diagnostics=false,
            bool custom=true,bool keyStore=true,bool alias=true,bool inputs=true)=>
            AndroidCandidateBuildPolicy.Blockers(channel,bundle,ext,diagnostics,custom,keyStore,alias,inputs);
        Check(Profile("production",true,".aab").Count==0&&
            Profile("staging",false,".apk",diagnostics:true).Count==0&&
            Profile("staging",true,".aab").Count==0,"staging QA APK and production AAB profiles remain distinct");
        Check(Profile("production",false,".apk").Contains("production-candidate-requires-aab")&&
            Profile("production",true,".aab",diagnostics:true).Contains("production-candidate-diagnostics-enabled")&&
            Profile("production",true,".apk").Contains("candidate-output-format-mismatch")&&
            Profile("staging",false,"").Contains("candidate-output-format-mismatch")&&
            Profile("debug",false,".apk").Contains("candidate-build-channel"),"wrong candidate output or channel fails closed");
        Check(Profile("staging",false,".apk",custom:false).Contains("candidate-debug-signing")&&
            Profile("production",true,".aab",keyStore:false).Contains("candidate-signing-profile-mismatch")&&
            Profile("production",true,".aab",alias:false).Contains("candidate-signing-profile-mismatch")&&
            Profile("production",true,".aab",inputs:false).Contains("candidate-signing-profile-mismatch"),
            "actual build must match custom signing configuration");
        const string flagFixture="H unity/Assets/Test.cs\0H unity/Packages/manifest.json\0H unity/ProjectSettings/ProjectVersion.txt\0";
        const string allowedLocal="unity/Assets/Hokmnameh/Resources/Hokmnameh/AndroidCandidateBinding.json\0"+
            "unity/Assets/Hokmnameh/Resources/Hokmnameh/AndroidCandidateBinding.json.meta\0";
        static bool Source(string expected,string before,string after,string changes="",string flags=flagFixture,
            string untracked="",string ignored="")=>AndroidCandidateBuildPolicy.SourceMatches(expected,before,after,changes,flags,untracked,ignored);
        Check(Source(commit,commit,commit)&&Source(commit,commit,commit,ignored:allowedLocal),"only exact clean candidate and local generated binding permitted");
        Check(!Source(commit,new string('b',40),commit)&&!Source(commit,commit,new string('b',40))&&
            !Source(commit,commit,commit,changes:" M unity/Assets/Test.cs\0")&&
            !Source(commit,commit,commit,flags:flagFixture.Replace("H unity/Assets","S unity/Assets"))&&
            !Source(commit,commit,commit,flags:flagFixture.Replace("H unity/Assets","h unity/Assets"))&&
            !Source(commit,commit,commit,untracked:"unity/Assets/New.cs\0")&&
            !Source(commit,commit,commit,ignored:allowedLocal+"unity/Assets/hidden.cs\0")&&
            !Source(commit,commit,commit,flags:"H unrelated.txt\0"),
            "candidate checkout fails closed on ref drift, tracked edits, hidden index entries and unexpected local source");
        Console.WriteLine("PASS: S13-W02-T01 exact source HEAD, clean tracked source, index flags and generated-binding-only fence");
        Console.WriteLine("PASS: S13-W02-T01/T02 candidate profile rejects debug signing, wrong key configuration and production non-AAB or diagnostics; synthetic policy only");
        Console.WriteLine("PASS: S13-W02-T01 shared Android candidate binding rejects mixed channels, ambiguous endpoint, stale candidate; no real endpoint or build");
    }

    private static void InstalledArtifactPolicy()
    {
        var folder=Path.Combine(Path.GetTempPath(),"hokm-s13-hash-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string path=Path.Combine(folder,"fixture.apk");
            byte[] bytes=System.Text.Encoding.UTF8.GetBytes("synthetic opaque APK hash fixture; not a package");
            string expected=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
            File.WriteAllBytes(path,bytes);
            Check(QaInstalledArtifact.Matches(path,expected),"exact opaque artifact SHA matches");
            Check(!QaInstalledArtifact.Matches(path,new string('0',64)),"different expected APK fails");
            Check(!QaInstalledArtifact.Matches(path,expected.ToUpperInvariant()),"noncanonical expected SHA fails");
            Check(!QaInstalledArtifact.Matches(Path.Combine(folder,"missing.apk"),expected),"missing artifact fails");
            File.Copy(path,Path.Combine(folder,"fixture.obb"));
            Check(!QaInstalledArtifact.Matches(Path.Combine(folder,"fixture.obb"),expected),"non-APK path fails closed");
            File.WriteAllText(path,"changed bytes");
            Check(!QaInstalledArtifact.Matches(path,expected),"changed installed file fails");
            Console.WriteLine("PASS: S13-W01-T03 standalone installed artifact digest comparison; opaque local fixture only");
        }
        finally { Directory.Delete(folder,true); } // Only this isolated fixture directory.
    }

    private static void EvidencePairPolicy()
    {
        var folder=Path.Combine(Path.GetTempPath(),"hokm-s13-pair-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            byte[] receipt=System.Text.Encoding.UTF8.GetBytes("synthetic capture");
            byte[] original=(byte[])receipt.Clone();
            string expected=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(original)).ToLowerInvariant();
            string first=QaEvidencePair.Write(folder,"device-a",receipt,hash=>
            {
                Check(hash==expected,"sidecar uses exact original receipt hash");
                receipt[0]=0; // A caller/builder cannot mutate the published bytes.
                return System.Text.Encoding.UTF8.GetBytes(hash);
            });
            var firstReceipt=Path.Combine(first,"hokm-qa-device-a.json");
            var firstProfile=Path.Combine(first,"hokm-qa-ui-device-a.json");
            Check(File.ReadAllBytes(firstReceipt).SequenceEqual(original)&&File.ReadAllText(firstProfile)==expected,
                "first receipt and profile are published together with exact binding");
            byte[] secondBytes=System.Text.Encoding.UTF8.GetBytes("second synthetic capture");
            string second=QaEvidencePair.Write(folder,"device-a",secondBytes,hash=>System.Text.Encoding.UTF8.GetBytes(hash));
            Check(first!=second&&File.ReadAllBytes(firstReceipt).SequenceEqual(original)&&
                File.ReadAllText(firstProfile)==expected&&File.ReadAllBytes(Path.Combine(second,"hokm-qa-device-a.json")).SequenceEqual(secondBytes),
                "same alias repeated export never overwrites previous evidence");
            string root=Path.Combine(folder,"hokm-qa-evidence");
            foreach(string alias in new[]{"../bad","device-e"})
            {
                bool rejected=false;
                try{QaEvidencePair.Write(folder,alias,original,_=>original);}catch(ArgumentException){rejected=true;}
                Check(rejected,"invalid alias cannot choose evidence paths");
            }
            bool invalid=false;
            try{QaEvidencePair.Write(folder,"device-a",original,_=>new byte[32769]);}catch(ArgumentException){invalid=true;}
            Check(invalid&&Directory.GetDirectories(root).Length==2,"oversized sidecar never publishes a partial sample");
            bool builderFailed=false;
            try{QaEvidencePair.Write(folder,"device-a",original,_=>throw new IOException("fixture factory failure"));}
            catch(IOException){builderFailed=true;}
            Check(builderFailed&&Directory.GetDirectories(root).Length==2,"sidecar generation failure leaves prior pairs intact");
            foreach(var dir in Directory.GetDirectories(root))
                Check(!dir.EndsWith(".partial",StringComparison.Ordinal)&&Directory.GetFiles(dir).Length==2,"final export has exactly two files");
            Console.WriteLine("PASS: S06-W01-T03 S13-W01-T03 immutable paired QA export and exact sidecar hash; local synthetic files only");
        }
        finally{Directory.Delete(folder,true);} // Only this isolated fixture directory.
    }

    private static void DeviceCapturePolicy()
    {
        foreach(int target in new[]{30,60})
        {
            var sample=new QaFrameSampler();Check(sample.Begin(target,10),"QA frame sampler starts target");
            QaFrameSampleStatus state=QaFrameSampleStatus.Pending;
            QaFrameMeasurement? window=null;
            for(int i=1;i<=target*32&&state==QaFrameSampleStatus.Pending;i++)
                state=sample.Tick(10+(double)i/target,true,out window);
            Check(state==QaFrameSampleStatus.Complete&&window!=null&&window.targetFps==target&&
                window.measuredSeconds>=30&&window.measuredFrames>=target*29&&
                Math.Abs(window.p95FrameMs-1000d/target)<.001,"pure frame sampler uses monotonic foreground intervals and excludes warmup");
            Check(sample.Begin(target,100)&&sample.Tick(100.1,false,out _)==QaFrameSampleStatus.Invalid&&
                sample.Tick(130,true,out _)==QaFrameSampleStatus.Invalid,"focus loss aborts capture and cannot resume");
            Check(sample.Begin(target,200)&&sample.Tick(200.1,true,out _)==QaFrameSampleStatus.Pending&&
                sample.Tick(199,true,out _)==QaFrameSampleStatus.Invalid,"backward clock aborts capture");
            Check(sample.Begin(target,300)&&sample.Tick(450,true,out _)==QaFrameSampleStatus.Invalid,"oversized gap fails capture shape");
        }
        // Warmup can cross an entire long frame, e.g. a stalled editor or
        // low-end initialization. Only intervals after the sampled boundary
        // count toward a complete 30-second observation.
        var stalled=new QaFrameSampler();
        Check(stalled.Begin(30,0)&&stalled.Tick(29,true,out _)==QaFrameSampleStatus.Pending&&
            stalled.Tick(31,true,out _)==QaFrameSampleStatus.Pending,"warmup crossing cannot fabricate a full observation");
        QaFrameMeasurement? captured=null;
        QaFrameSampleStatus complete=QaFrameSampleStatus.Pending;
        for(int i=32;i<=59&&complete==QaFrameSampleStatus.Pending;i++)
            complete=stalled.Tick(i,true,out captured);
        Check(complete==QaFrameSampleStatus.Complete&&captured!=null&&
            captured.measuredSeconds==30&&captured.measuredFrames==29&&captured.p95FrameMs==1000,
            "reported measurement is exactly the included intervals, not time before first sampled frame");
        Check(stalled.Begin(60,0)&&stalled.Tick(100,true,out _)==QaFrameSampleStatus.Pending&&
            stalled.Tick(121,true,out _)==QaFrameSampleStatus.Pending&&
            stalled.Tick(130,true,out _)==QaFrameSampleStatus.Invalid,"late warmup is not a reason to bypass maximum capture duration");
        var battery=new QaBatteryEvidenceFence();
        Check(battery.Begin(10,true,80)&&!battery.Due(10.99)&&battery.Due(11)&&
            battery.Observe(11,true,79)&&battery.Valid&&!battery.Due(11.5),
            "QA battery cadence remains bounded with valid discharging observations");
        Check(!battery.Observe(12,false,79)&&!battery.Valid&&!battery.Observe(13,true,78),
            "observed charging/unavailable status permanently retires the current sample, even after unplug");
        Check(battery.Begin(20,true,80)&&!battery.Observe(21,true,-1)&&
            !battery.Observe(22,true,80),"lost battery level cannot recover within the same sample");
        Check(battery.Begin(30,true,80)&&battery.Observe(31,true,80)&&
            battery.Due(30.5)&&!battery.Observe(30.5,true,80),"backward monotonic battery observation invalidates sample");
        Check(!battery.Begin(1,true,float.NaN)&&!battery.Begin(double.PositiveInfinity,true,80)&&
            !battery.Begin(1,false,80),"invalid initial battery reports are not evidence");
        Check(battery.Begin(40,true,80),"new explicit sample may start normally");
        battery.Invalidate();Check(!battery.Valid&&!battery.Observe(41,true,79),"disabled capture cannot reuse old battery proof");
        battery.Reset();Check(!battery.Valid&&!battery.Observe(42,true,79),"reset does not manufacture evidence");
        Console.WriteLine("PASS: S06-W01-T03/S13-W01-T03 observed charging or unavailable battery invalidates current physical capture; synthetic only");
        var geometry=new QaGeometrySnapshot(1080,2400,0,32,1080,2350,420);
        Check(geometry.Valid&&geometry.Matches(new QaGeometrySnapshot(1080,2400,0,32,1080,2350,420))&&
            !geometry.Matches(new QaGeometrySnapshot(1080,2400,0,32,1080,2350,421))&&
            !geometry.Matches(new QaGeometrySnapshot(1080,2400,0,32,1080,2349,420)),
            "QA exact mid-window DPI and safe area drift must invalidate profile");
        var unknown=new QaGeometrySnapshot(1080,2400,0,32,1080,2350,0);
        Check(unknown.Matches(new QaGeometrySnapshot(1080,2400,0,32,1080,2350,float.NaN))&&
            !unknown.Matches(geometry)&&!new QaGeometrySnapshot(1080,2400,0,32,1081,2350,420).Valid&&
            !new QaGeometrySnapshot(1080,2400,0,32,1080,2350,5001).Valid,
            "QA unknown DPI remains zero and invalid screen bounds are not evidence");
        Console.WriteLine("PASS: S13-W01-T03 exact mid-window DPI and safe area drift fence; synthetic");
        Console.WriteLine("PASS: S13-W01-T03 measured-duration fence excludes stalled warmup from 30-second foreground evidence");
        Console.WriteLine("PASS: S13-W01-T03 shared QA frame sampler 30/60 targets, bounded warmup, focus and clock interruption; synthetic");
    }

    private static Guid SyntheticId(int value) => new(value, 0, 0, new byte[8]);
    private sealed record SeatState(GameSnapshot Game, long Version, string Control, int Epoch);

    private static bool ValidOnlineProjection(JsonElement root,int seat,GameSnapshot? game)
    {
        var room=root.GetProperty("room");
        return OnlineSnapshotPolicy.Valid(seat,room.GetProperty("mode").GetString()!,room.GetProperty("rulesetVersion").GetString()!,
            room.GetProperty("playerCount").GetInt32(),room.GetProperty("phase").GetInt32(),room.GetProperty("started").GetBoolean(),
            room.GetProperty("cutPhase").GetString(),room.GetProperty("cutDeadline").GetString(),root.GetProperty("turnDeadline").GetString(),
            root.GetProperty("yourControl").GetString()!,root.GetProperty("controlEpoch").GetInt64(),root.GetProperty("isYourTurn").GetBoolean(),
            root.GetProperty("isYourCut").GetBoolean(),game);
    }

    private static SeatState Read(GameRoom room, Guid account)
    {
        var state = JsonSerializer.SerializeToElement(room.State(account), Wire);
        Check(RealtimeEnvelope.TryRoomStateVersion(state.GetRawText(),false,out var actualHttp) &&
            actualHttp==state.GetProperty("stateVersion").GetInt64(),"actual authority HTTP envelope shape");
        var game=state.GetProperty("game").Deserialize<GameSnapshot>(Wire) ??
            throw new InvalidOperationException("Expected a committed game state");
        Check(ValidOnlineProjection(state,room.SeatOf(account)!.Value,game),"actual authority private state projection");
        return new(game,
            state.GetProperty("stateVersion").GetInt64(),
            state.GetProperty("yourControl").GetString() ?? "",
            state.GetProperty("controlEpoch").GetInt32());
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
    }

    // Retains only no-secret round/outcome metadata. The real authority still
    // generates and disposes its prepared round outside this capture adapter.
    private sealed class OutcomeCapture : IMatchEventStore
    {
        internal HashSet<int> AutomaticSeats { get; } = new();
        internal List<RoundOutcomeV1> ClosedRounds { get; } = new();

        public void Append(Guid roomId, CommandV1 command, int? publicValue, E04Round? preparedRound, RoundOutcomeV1? outcome)
        {
            if (command.Kind == "card-auto-played") AutomaticSeats.Add(command.ActorSeat);
            if (outcome is not null) ClosedRounds.Add(outcome);
        }
    }

    // LanSecureChannel has a synchronous Stream contract. This adapter gives
    // every read/write a shared finite deadline without creating a listener.
    private sealed class InProcessPipeStream(Stream readable, Stream writable, CancellationToken ct) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) =>
            readable.ReadAsync(buffer.AsMemory(offset, count), ct).AsTask().GetAwaiter().GetResult();
        public override void Write(byte[] buffer, int offset, int count) =>
            writable.WriteAsync(buffer.AsMemory(offset, count), ct).AsTask().GetAwaiter().GetResult();
        public override void Flush() => writable.FlushAsync(ct).GetAwaiter().GetResult();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) { readable.Dispose(); writable.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
