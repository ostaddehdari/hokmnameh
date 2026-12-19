using System.Net.Http.Json;
using System.Text.Json;
using Hokmnameh.Api;
using Hokmnameh.Unity;
using UnityEngine;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

internal static class RoyalHallPlayerHttpSmoke
{
    internal sealed class Authority(RoyalHallPlayerPublication publication):IRoyalHallPlayerAuthority
    {
        internal RoyalHallPlayerPublication? Current=publication;
        public RoyalHallPlayerPublication? ReadPublication(NpgsqlConnection c,NpgsqlTransaction tx,Guid account)=>Current;
    }
    internal static async Task RunAsync(string cs,RoyalHallPuzzleStore hall,Authority authority,string ownerToken,string otherToken,
        Guid owner,RoyalContentRevision puzzle,RoyalHallSymbol[] answer,Action<bool,string> assert)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(35));var ct=deadline.Token;
        WebApplication Build(string env,bool flag,bool trusted)
        {
            var b=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName=env});
            b.Logging.ClearProviders();b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{
                ["ConnectionStrings:Postgres"]=cs,["Hokm:Royal:DevelopmentFocusEnabled"]="true",
                ["Hokm:Royal:DevelopmentHallEnabled"]=flag.ToString()});
            b.Services.AddSingleton<AuthService>();b.Services.AddSingleton(hall);
            if(trusted)b.Services.AddSingleton<IRoyalHallPlayerAuthority>(authority);
            b.Services.AddRateLimiter(o=>o.AddFixedWindowLimiter("authenticated-command",l=>{l.PermitLimit=100;l.Window=TimeSpan.FromMinutes(1);l.QueueLimit=0;}));
            var app=b.Build();app.UseRouting();app.UseRateLimiter();app.MapGroup("/hokmnameh").MapDevelopmentRoyalHallPlayer(app);return app;
        }
        const string root="/hokmnameh/api/v1/royal/hall";
        async Task<(int Code,JsonElement? Body)> Send(HttpClient http,HttpMethod method,string path,string? token,object? input=null)
        {
            using var req=new HttpRequestMessage(method,root+path);
            if(token!=null)req.Headers.Authorization=new("Bearer",token);
            if(input!=null)req.Content=JsonContent.Create(input);
            using var response=await http.SendAsync(req,ct);int code=(int)response.StatusCode;
            if(code is 200 or 401 or 409)
                assert(response.Headers.CacheControl is {Private:true,NoStore:true},"Hall own private no-store");
            if(code is 200 or 409)
            {
                using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                return(code,json.RootElement.Clone());
            }
            return(code,null);
        }
        object Guess(RoyalHallSymbol[] symbols,string? revision=null)=>new
        {puzzleId=puzzle.Id,revision=revision??puzzle.Revision,symbols=symbols.Select(s=>s.ToString()).ToArray(),accountId=owner};
        foreach(var (env,flag,trusted) in new[]{("Production",true,true),("Development",false,true),("Development",true,false)})
        {
            await using var disabled=Build(env,flag,trusted);await disabled.StartAsync(ct);
            try
            {
                using var http=new HttpClient{BaseAddress=new Uri(disabled.Urls.Single())};
                assert((await Send(http,HttpMethod.Get,"/own",ownerToken)).Code==404,"Hall requires Development, explicit flag and authority");
            }
            finally{await disabled.StopAsync();}
        }
        await using var host=Build("Development",true,true);await host.StartAsync(ct);
        try
        {
            using var http=new HttpClient{BaseAddress=new Uri(host.Urls.Single()),Timeout=TimeSpan.FromSeconds(7)};
            assert((await Send(http,HttpMethod.Get,"/own",null)).Code==401,"Hall requires bearer");
            var current=authority.Current;
            authority.Current=null;
            assert((await Send(http,HttpMethod.Get,"/own",ownerToken)).Code==404&&
                (await Send(http,HttpMethod.Post,"/attempt",ownerToken,Guess(answer))).Code==409,"missing current publication fails closed");
            authority.Current=current! with {PolicyApprovalId=Guid.NewGuid()};
            assert((await Send(http,HttpMethod.Get,"/own",ownerToken)).Code==404,"wrong policy approval cannot reveal clue");
            authority.Current=current;
            var own=await Send(http,HttpMethod.Get,"/own",ownerToken);
            var peer=await Send(http,HttpMethod.Get,"/own",otherToken);
            var ownView=own.Body!.Value;var otherView=peer.Body!.Value;
            assert(own.Code==200&&ownView.GetProperty("status").GetString()=="Available"&&
                ownView.GetProperty("symbols").EnumerateArray().Select(x=>x.GetString()).SequenceEqual(new[]{"Root","Wave","Wind"})&&
                !ownView.TryGetProperty("answer",out _)&&!ownView.TryGetProperty("approvalId",out _)&&
                ownView.GetProperty("hintEn").GetString()==current!.HintEn,"approved free hint and canonical symbols, never private answer");
            assert(peer.Code==200&&otherView.GetProperty("status").GetString()=="Locked"&&otherView.GetProperty("completed").GetInt32()==0&&
                otherView.GetProperty("hintEn").ValueKind==JsonValueKind.Null&&otherView.GetProperty("symbols").GetArrayLength()==0,
                "peer cannot read owner clues or completion");
            // Deserialize the actual HTTP wire using the same field DTOs used by
            // runtime Unity and drive the local sequence state without an answer.
            var player=JsonUtility.FromJson<RoyalHallSample>(ownView.GetRawText());
            var locked=JsonUtility.FromJson<RoyalHallSample>(otherView.GetRawText());
            assert(player.Valid()&&locked.Valid()&&player.status=="Available"&&locked.status=="Locked","Unity wire accepts available and locked player-only Hall states");
            var sequence=new RoyalHallSequence();
            assert(!sequence.Ready&&!sequence.Add("Other")&&sequence.Add("Wave")&&!sequence.Add("Wave")&&
                sequence.Add("Root")&&sequence.Add("Wind")&&sequence.Ready&&!sequence.Add("Root")&&
                sequence.Values.SequenceEqual(new[]{"Wave","Root","Wind"}),"tap and drop append distinct canonical symbols in user order");
            var localCopy=sequence.Values;localCopy[0]="Other";
            assert(sequence.Ready&&sequence.Values[0]=="Wave","sequence copy cannot mutate local selection");
            sequence.Clear();assert(!sequence.Ready&&sequence.Values.Length==0,"clear removes local sequence without mutation");
            player.hintEn="<invalid>";assert(!player.Valid(),"unsafe hint fails closed");
            player=JsonUtility.FromJson<RoyalHallSample>(ownView.GetRawText());
            locked.hintEn="private";assert(!locked.Valid(),"locked wire cannot reveal a hint");
            var wrong=await Send(http,HttpMethod.Post,"/attempt",ownerToken,Guess(answer.Reverse().ToArray()));
            assert(wrong.Code==200&&wrong.Body!.Value.GetProperty("status").GetString()=="Incorrect"&&
                hall.ReadPending(200).All(x=>x.AccountId!=owner),"wrong attempt no grant");
            var receipt=JsonUtility.FromJson<RoyalHallAttemptSample>(wrong.Body!.Value.GetRawText());
            assert(receipt.ValidFor(player)&&receipt.status=="Incorrect","runtime receives incorrect answer without local grant");
            receipt.revision="stale";assert(!receipt.ValidFor(player),"stale puzzle receipt rejected by client");
            assert((await Send(http,HttpMethod.Post,"/attempt",otherToken,Guess(answer))).Code==409&&
                (await Send(http,HttpMethod.Post,"/attempt",ownerToken,Guess(answer,"other-revision"))).Code==409&&
                (await Send(http,HttpMethod.Post,"/attempt",ownerToken,Guess([answer[0],answer[0],answer[1]]))).Code==400,
                "spoofed account, stale revision and malformed answer rejected");
            assert((await new PostgresWalletLedger(cs).ReadAuthorizedAsync(owner)).Count==0,"wrong attempt no wallet mutation");
            var replies=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>Send(http,HttpMethod.Post,"/attempt",ownerToken,Guess(answer))));
            assert(replies.All(x=>x.Code==200&&x.Body!.Value.GetProperty("status").GetString()=="Solved")&&
                hall.ReadPending(200).Count(x=>x.AccountId==owner)==1,"concurrent authenticated correct attempts create one pending cosmetic");
            var solved=await Send(http,HttpMethod.Get,"/own",ownerToken);
            assert(solved.Body!.Value.GetProperty("status").GetString()=="Solved"&&
                solved.Body.Value.GetProperty("rewardStatus").GetString()=="Pending"&&
                solved.Body.Value.GetProperty("hintEn").ValueKind==JsonValueKind.Null,
                "solved receipt read independently from cosmetic delivery");
            var solvedSample=JsonUtility.FromJson<RoyalHallSample>(solved.Body!.Value.GetRawText());
            assert(solvedSample.Valid()&&solvedSample.rewardStatus=="Pending"&&!receipt.ValidFor(solvedSample),"solved wire is read-only pending cosmetic; no further command");
            solvedSample.rewardStatus="Unavailable";assert(!solvedSample.Valid(),"contradictory solved reward fails closed");
            Console.WriteLine("PASS: S06-W06-T05 actual Hall HTTP wire -> runtime DTO, canonical drag/tap sequence input and stale receipt rejection");
            authority.Current=null;
            assert((await Send(http,HttpMethod.Get,"/own",ownerToken)).Body!.Value.GetProperty("status").GetString()=="Solved",
                "historical unlock survives release withdrawal");
            authority.Current=current;
            Console.WriteLine("PASS: S06-W06-T05 actual Hall HTTP own approved free hint, no answer leak, locked peer, zero-cost incorrect guess, concurrent one unlock and historical pending receipt");
        }
        finally{await host.StopAsync();}
    }
}
