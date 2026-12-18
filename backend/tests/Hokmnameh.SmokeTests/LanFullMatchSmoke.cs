using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Hokmnameh.Core;
using Hokmnameh.Unity;

internal static class LanFullMatchSmoke
{
    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException("LAN full match: " + detail);
    }

    // The real LAN authority and three production clients, using only loopback
    // and deterministic synthetic shuffle inputs. No online wallet or device.
    internal static async Task RunAsync()
    {
        var id = Guid.Parse("dcb397c2-284b-4f8b-a089-2990ba01df56");
        using var host = new LanHost(id, (match, round, rules) => E04Shuffle.Create(match, round, rules,
            SHA256.HashData(Encoding.ASCII.GetBytes("offline-full-match-seed-" + round)),
            SHA256.HashData(Encoding.ASCII.GetBytes("offline-full-match-nonce-" + round))[..16]));
        int port = host.Start(IPAddress.Loopback, 0);
        LanClient[] clients = { new(), new(), new() };
        var transports = new List<Task>();
        var clock = Stopwatch.StartNew();
        try
        {
            for (int i = 0; i < clients.Length; i++)
                transports.Add(clients[i].ConnectAsync("127.0.0.1", host.GetJoinCode(i + 1), port));

            async Task Wait(Func<bool> condition, string label)
            {
                var deadline = clock.Elapsed + TimeSpan.FromSeconds(5);
                while (true)
                {
                    host.Pump();
                    foreach (var client in clients) client.Pump();
                    Require(clients.All(c => !c.SessionEnded), "unexpected device-style terminal session: " + label);
                    if (condition()) return;
                    Require(clock.Elapsed < deadline && clock.Elapsed < TimeSpan.FromSeconds(90), "timeout: " + label);
                    await Task.Delay(2);
                }
            }

            bool ViewMatches(LanClient c, int seat)
            {
                if (c.Seat != seat || c.ReplacementMask != host.ReplacementMask) return false;
                if (host.CutSeat >= 0)
                    return c.CutSeat == host.CutSeat && c.CutCommitment == host.CutCommitment && c.Snapshot == null;
                var v = c.Snapshot;
                if (v == null || c.CutSeat != -1) return false;
                var h = host.Game.Snapshot(seat);
                return LanWire.IsPrivateRoundView(v, seat) && v.round == h.round && v.phase == h.phase &&
                    v.hakem == h.hakem && v.turn == h.turn && v.trump == h.trump && v.winnerTeam == h.winnerTeam &&
                    v.cutIndex == h.cutIndex && v.shuffleCommitment == h.shuffleCommitment &&
                    v.dealCursor == h.dealCursor && v.ledSuit == h.ledSuit &&
                    v.lastTrickWinner == h.lastTrickWinner && v.hand.SequenceEqual(h.hand) &&
                    v.handCounts.SequenceEqual(h.handCounts) && v.matchPoints.SequenceEqual(h.matchPoints) &&
                    v.tricksWon.SequenceEqual(h.tricksWon) && v.observedVoidSuits.SequenceEqual(h.observedVoidSuits) &&
                    v.trick.Select(x => (x.seat, x.card)).SequenceEqual(h.trick.Select(x => (x.seat, x.card))) &&
                    v.lastTrick.Select(x => (x.seat, x.card)).SequenceEqual(h.lastTrick.Select(x => (x.seat, x.card)));
            }

            bool AllViews() => Enumerable.Range(1, 3).All(seat => ViewMatches(clients[seat - 1], seat));
            void CheckViews()
            {
                host.Game.AssertInvariant();
                Require(AllViews(), "each private projection is exactly its seat's authoritative snapshot");
                foreach (var c in clients)
                {
                    if (c.Snapshot == null) continue;
                    for (int other = 0; other < 4; other++)
                        if (other != c.Seat)
                            Require(!c.Snapshot.hand.Intersect(host.Game.CardsInHandForAuthority(other)).Any(),
                                "no foreign hand");
                }
            }

            await Wait(() => host.ConnectedPlayers == 4 && host.CutSeat >= 0 && AllViews(), "four participants and first cut");
            int cuts = 0, trumps = 0, moves = 0, completedRounds = 0, tricks = 0;
            bool rejoined = false;
            while (host.Game.Phase != GamePhase.Finished)
            {
                Require(host.Game.Round <= 13 && clock.Elapsed < TimeSpan.FromSeconds(90), "match bound");
                CheckViews();
                if (host.CutSeat >= 0)
                {
                    int seat = host.CutSeat, previousRound = host.Game.Round, index = 1 + cuts * 7 % 51;
                    Require(clients.Count(c => c.CanCut) == (seat == 0 ? 0 : 1), "only cutter may act");
                    if (seat == 0) { Require(host.CanCut, "local cut permitted"); host.LocalCut(index); }
                    else { Require(clients[seat - 1].CanCut, "guest cut permitted"); clients[seat - 1].SelectCut(index); }
                    await Wait(() => host.Game.Round == previousRound + 1 && host.CutSeat == -1 && AllViews(), "committed cut and five-card state");
                    Require(host.Game.CutIndex == index && host.Game.Phase == GamePhase.ChoosingTrump &&
                        Enumerable.Range(0,4).All(s => host.Game.CardsInHandForAuthority(s).Length == 5),
                        "cut followed by preliminary deal only");
                    cuts++;
                }
                else if (host.Game.Phase == GamePhase.ChoosingTrump)
                {
                    int seat = host.Game.Hakem;
                    int suit = HokmBot.PickTrump(host.Game, seat);
                    if (seat == 0) host.LocalChooseTrump(suit);
                    else { Require(clients[seat - 1].CanAct, "guest hakem can select trump"); clients[seat - 1].ChooseTrump(suit); }
                    await Wait(() => host.Game.Phase == GamePhase.Playing && AllViews(), "trump and final deal");
                    Require(host.Game.Trump == suit &&
                        Enumerable.Range(0,4).All(s => host.Game.CardsInHandForAuthority(s).Length == 13),
                        "complete 52-card distribution");
                    trumps++;

                    if (!rejoined)
                    {
                        int leaving = Enumerable.Range(1,3).First(s => s != host.Game.Turn);
                        var old = clients[leaving-1];
                        old.Dispose();
                        await Wait(() => host.ConnectedPlayers == 3 && host.ReplacementMask == (1 << leaving) &&
                            Enumerable.Range(1,3).Where(s => s != leaving).All(s => ViewMatches(clients[s-1],s)),
                            "one guest voluntarily exits; remaining players retain current table");
                        Require(old.Snapshot == null && !old.CanAct && !old.CanCut, "departed client cannot act");
                        clients[leaving-1] = new LanClient();
                        transports.Add(clients[leaving-1].ConnectAsync("127.0.0.1", host.GetJoinCode(leaving), port));
                        await Wait(() => host.ConnectedPlayers == 4 && host.ReplacementMask == 0 && AllViews(),
                            "same guest seat authenticated and restored");
                        rejoined = true;
                    }
                }
                else
                {
                    Require(host.Game.Phase == GamePhase.Playing, "unexpected active phase");
                    int seat = host.Game.Turn, roundHakem = host.Game.Hakem;
                    var priorScore = host.Game.Score;
                    int priorCards = Enumerable.Range(0,4).Sum(s => host.Game.CardsInHandForAuthority(s).Length);
                    int priorTricks = host.Game.Tricks.Sum();
                    int card = host.Game.LegalCards(seat)[0];
                    Require(clients.Count(c => c.CanAct) == (seat == 0 ? 0 : 1), "only current seat may play");
                    if (seat == 0) host.LocalPlay(card);
                    else { Require(clients[seat - 1].CanAct, "guest actor can play"); clients[seat - 1].Play(card); }
                    await Wait(() => Enumerable.Range(0,4).Sum(s => host.Game.CardsInHandForAuthority(s).Length) == priorCards - 1 &&
                        AllViews(), "exactly one card committed and synchronized");
                    moves++;
                    int newTricks = host.Game.Tricks.Sum();
                    Require(newTricks == priorTricks || newTricks == priorTricks + 1, "at most one trick awarded per card");
                    tricks += newTricks - priorTricks;
                    if (host.Game.Phase != GamePhase.Playing)
                    {
                        int winning = Array.IndexOf(host.Game.Tricks, 7);
                        Require(winning >= 0 && newTricks >= 7 && newTricks <= 13 &&
                            host.Game.Score[winning] - priorScore[winning] ==
                                ClassicRules.RoundPoints(winning, roundHakem % 2, host.Game.Tricks[1-winning]) &&
                            host.Game.Score[1-winning] == priorScore[1-winning], "round scored exactly once");
                        completedRounds++;
                    }
                }
            }

            CheckViews();
            Require(rejoined && cuts == trumps && cuts == completedRounds && completedRounds > 1 &&
                moves == tricks * 4 && host.Game.WinnerTeam >= 0 && host.Game.Score[host.Game.WinnerTeam] >= 7 &&
                clients.All(c => !c.CanAct && !c.CanCut && c.Snapshot?.winnerTeam == host.Game.WinnerTeam),
                "terminal match and exact score across all four participants");
            Console.WriteLine($"PASS: S05-W03-T01 actual offline LAN full match: {completedRounds} rounds, {tricks} tricks, {moves} legal moves, guest exit and authenticated rejoin");
        }
        finally
        {
            foreach (var client in clients) client.Dispose();
            host.Dispose();
            await Task.WhenAll(transports).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
