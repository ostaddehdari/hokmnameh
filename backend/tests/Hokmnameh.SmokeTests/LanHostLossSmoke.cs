using System.Diagnostics;
using System.Net;
using Hokmnameh.Core;
using Hokmnameh.Unity;

internal static class LanHostLossSmoke
{
    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException("LAN host loss: " + detail);
    }

    internal static async Task RunAsync()
    {
        await Scenario(false);
        await Scenario(true);
        Console.WriteLine("PASS: S05-W03-T03 actual LanHost and LanClient x3 terminate during cut and active play; no stale view, command or host transfer");
    }

    private static async Task Scenario(bool duringPlay)
    {
        using var host = new LanHost();
        int port = host.Start(IPAddress.Loopback, 0);
        using var first = new LanClient();
        using var second = new LanClient();
        using var third = new LanClient();
        LanClient[] clients = { first, second, third };
        var connections = clients.Select((c, i) => c.ConnectAsync("127.0.0.1",host.GetJoinCode(i+1), port)).ToArray();
        async Task Await(Func<bool> condition, string label, bool pumpHost = true)
        {
            var timer = Stopwatch.StartNew();
            while (!condition() && timer.Elapsed < TimeSpan.FromSeconds(5))
            {
                if (pumpHost) host.Pump();
                foreach (var client in clients) client.Pump();
                await Task.Delay(5);
            }
            Require(condition(), label);
        }
        await Await(() => clients.All(c => c.Seat >= 1 && c.CutSeat == 3 && !c.SessionEnded), "all three paired in cut");
        Require(third.CanCut && !first.CanCut && !second.CanCut, "only assigned client may cut");
        if (duringPlay)
        {
            third.SelectCut(19);
            await Await(() => clients.All(c => c.Snapshot?.phase == (int)GamePhase.ChoosingTrump), "cut completed");
            host.LocalChooseTrump(0);
            await Await(() => clients.All(c => c.Snapshot?.phase == (int)GamePhase.Playing), "active play synchronized");
            host.LocalPlay(host.Game.LegalCards(0)[0]);
            await Await(() => clients.All(c => c.Snapshot?.trick.Length == 1), "public first move");
            Require(clients.Any(c => c.CanAct), "guest has active command before host loss");
        }

        host.Dispose();
        await Await(() => clients.All(c => c.SessionEnded), "host stops all three physical transports", false);
        await Task.WhenAll(connections).WaitAsync(TimeSpan.FromSeconds(5));
        foreach (var c in clients)
        {
            Require(c.PairedBeforeEnd && c.TransportReached && c.Seat == -1 && c.Snapshot == null &&
                c.CutSeat == -1 && c.CutCommitment == "" && c.ReplacementMask == 0 &&
                !c.CanAct && !c.CanCut && c.Status == "Local table connection ended", "terminal private state cleared");
            c.SelectCut(7);
            c.ChooseTrump(2);
            c.Play(0);
            c.Pump();
            Require(c.SessionEnded && c.Snapshot == null && !c.CanAct && !c.CanCut, "post-loss commands cannot revive session");
            try
            {
                _ = c.ConnectAsync("127.0.0.1",host.GetJoinCode(1), port);
                throw new Exception("LAN client allowed reuse after terminal host loss");
            }
            catch (InvalidOperationException) { /* a new table requires a fresh client */ }
        }
    }
}
