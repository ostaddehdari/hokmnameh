using Hokmnameh.Api;

internal static class ValkeyRealSmoke
{
    internal static async Task RunAsync(string mode,int port,Action<bool,string> assert)
    {
        if(port is < 1024 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var hints=new MatchActorValkeyHints("127.0.0.1",port,false,null,null,"hkm:ci-smoke:actors:v1:");
        var worker=Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var ct=CancellationToken.None;
        if(mode=="--s12-valkey-down")
        {
            await hints.HintAsync(Guid.NewGuid(),ct);
            assert(await hints.PollAsync(worker,ct)==null,"stopped Valkey returns no hint without an exception");
            return;
        }
        if(mode=="--s12-valkey-probe")
        {
            var id=Guid.NewGuid();
            await hints.HintAsync(id,ct);
            assert(await hints.PollAsync(worker,ct)==id,"restarted Valkey accepts and delivers a new wake hint");
            return;
        }
        var ids=Enumerable.Range(0,132).Select(_=>Guid.NewGuid()).ToArray();
        foreach(var id in ids) await hints.HintAsync(id,ct);
        foreach(var id in ids.Reverse().Take(128))
            if(await hints.PollAsync(worker,ct)!=id) throw new Exception("unexpected bounded wake hint order");
        assert(await hints.PollAsync(worker,ct)==null,"real Valkey bounds wake list at 128 newest hints");
        await hints.HintAsync(Guid.NewGuid(),ct);
        Console.WriteLine("PASS: real Valkey presence and wake keys available for external TTL check");
    }
}
