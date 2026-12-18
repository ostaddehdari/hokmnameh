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
        await Scenario(0);
        await Scenario(1);
        await Scenario(2);
        await PausedHost();
        Console.WriteLine("PASS: S05-W04-T03 real LAN cut, choosing Hokm and active play host loss; isolated pause lease disables input and resumes on authenticated heartbeat");
        Console.WriteLine("PASS: S05-W03-T03 actual LanHost and LanClient x3 terminate during cut and active play; no stale view, command or host transfer");
    }

    private static async Task Scenario(int phase)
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
        if (phase >= 1)
        {
            third.SelectCut(19);
            await Await(() => clients.All(c => c.Snapshot?.phase == (int)GamePhase.ChoosingTrump), "cut completed");
            Require(clients.All(c => c.Snapshot!.hand.Length == 5 && !c.CanAct), "initial Hokm selection belongs to host");
            if (phase == 2)
            {
                host.LocalChooseTrump(0);
                await Await(() => clients.All(c => c.Snapshot?.phase == (int)GamePhase.Playing), "active play synchronized");
                host.LocalPlay(host.Game.LegalCards(0)[0]);
                await Await(() => clients.All(c => c.Snapshot?.trick.Length == 1), "public first move");
                Require(clients.Any(c => c.CanAct), "guest has active command before host loss");
            }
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

    private static async Task PausedHost()
    {
        Require(LanAuthorityFreshness.Recent(12,0)&&!LanAuthorityFreshness.Recent(12.01,0)&&
            !LanAuthorityFreshness.Recent(0,1)&&!LanAuthorityFreshness.Recent(0,double.NegativeInfinity),"lease boundaries");
        using var host = new LanHost();
        int port = host.Start(IPAddress.Loopback,0);
        long syntheticSeconds = 0;
        using var one = new LanClient(()=>Interlocked.Read(ref syntheticSeconds));
        using var two = new LanClient(()=>Interlocked.Read(ref syntheticSeconds));
        using var three = new LanClient(()=>Interlocked.Read(ref syntheticSeconds));
        LanClient[] clients={one,two,three};
        var connections=clients.Select((c,i)=>c.ConnectAsync("127.0.0.1",host.GetJoinCode(i+1),port)).ToArray();
        async Task Until(Func<bool> condition,string label,bool hostPump=true,double seconds=5)
        {
            var watch=Stopwatch.StartNew();
            do
            {
                if(hostPump)host.Pump();
                foreach(var c in clients)c.Pump();
                Require(clients.All(c=>!c.SessionEnded),"unexpected terminal: "+label);
                if(condition())return;
                await Task.Delay(5);
            }while(watch.Elapsed.TotalSeconds<seconds);
            Require(false,label);
        }
        try
        {
            await Until(()=>three.CanCut,"initial cut");
            three.SelectCut(21);
            await Until(()=>clients.All(c=>c.Snapshot?.phase==(int)GamePhase.ChoosingTrump),"Hokm");
            host.LocalChooseTrump(0);
            await Until(()=>clients.All(c=>c.Snapshot?.phase==(int)GamePhase.Playing),"cards dealt");
            host.LocalPlay(host.Game.LegalCards(0)[0]);
            await Until(()=>clients.All(c=>c.Snapshot?.trick.Length==1)&&clients.Any(c=>c.CanAct),"guest turn");
            int seat=host.Game.Turn;
            var actor=clients[seat-1];
            int card=host.Game.LegalCards(seat)[0];
            // Stop the host main-thread pump and advance only the guest's
            // injected monotonic time. TCP is still connected.
            Interlocked.Exchange(ref syntheticSeconds,13);
            foreach(var c in clients)c.Pump();
            Require(clients.All(c=>c.AwaitingHost&&!c.CanAct&&!c.CanCut),"silent open TCP cannot authorize stale input");
            actor.Play(card);
            Require(host.Game.CurrentTrickCount==1,"stale click suppressed locally");

            // No migration/rejoin or new hand: original authenticated host
            // resumes its normal five-second heartbeat and same seat state.
            await Until(()=>clients.All(c=>c.HasFreshAuthority)&&actor.CanAct,"heartbeat recovery",seconds:7);
            Require(host.Game.CurrentTrickCount==1,"stale click not queued for replay");
            actor.Play(card);
            await Until(()=>host.Game.CurrentTrickCount==2&&clients.All(c=>c.Snapshot?.trick.Length==2),"one fresh move");
        }
        finally
        {
            foreach(var c in clients)c.Dispose();
            host.Dispose();
            await Task.WhenAll(connections).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
