using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Hokmnameh.Api;

// Independently supplied server-side reader, never HTTP/client/config facts.
// It resolves current exact policy + approved bilingual public free hint
// under the same account lock and must not acquire match locks.
internal sealed record RoyalHallPlayerPublication(RoyalContentRevision Puzzle,Guid PolicyApprovalId,string HintFa,string HintEn)
{
    internal bool Valid()=>RoyalStoryRegistryStore.Bounded(Puzzle)&&PolicyApprovalId!=Guid.Empty&&Safe(HintFa)&&Safe(HintEn);
    private static bool Safe(string? s)=>!string.IsNullOrWhiteSpace(s)&&s.Length<=240&&
        !s.Any(c=>char.IsControl(c)||c is '<' or '>' or >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069');
}
internal interface IRoyalHallPlayerAuthority
{
    RoyalHallPlayerPublication? ReadPublication(NpgsqlConnection c,NpgsqlTransaction tx,Guid account);
}

// Allowlist; never serialize a policy, unlock, answer, ordered clue times,
// approval receipt or another person's account data.
internal sealed record RoyalHallPlayerView(string PuzzleId,string Revision,string Status,int Completed,int Clues,
    string[] Symbols,string? HintFa,string? HintEn,string RewardStatus);
internal sealed record RoyalHallAttemptView(string PuzzleId,string Revision,string Status);

internal sealed record RoyalHallPlayerPilot(RoyalHallPuzzleStore Store,IRoyalHallPlayerAuthority Authority);
internal static class RoyalHallPlayerEndpoints
{
    internal sealed record AttemptInput(string? PuzzleId,string? Revision,string[]? Symbols);
    internal static RoyalHallPlayerPilot? Resolve(WebApplication app)=>
        app.Environment.IsDevelopment()&&app.Configuration.GetValue<bool>("Hokm:Royal:DevelopmentFocusEnabled")&&
        app.Configuration.GetValue<bool>("Hokm:Royal:DevelopmentHallEnabled")&&
        app.Services.GetService<RoyalHallPuzzleStore>() is { } store&&
        app.Services.GetService<IRoyalHallPlayerAuthority>() is { } authority?new(store,authority):null;

    internal static void MapDevelopmentRoyalHallPlayer(this RouteGroupBuilder api,WebApplication app)
    {
        if(Resolve(app) is not { } pilot)return;
        var root=api.MapGroup("/api/v1/royal/hall").RequireRateLimiting("authenticated-command");
        root.MapGet("/own",(HttpContext ctx,AuthService auth,CancellationToken ct)=>Run(ctx,auth,ct,actor=>
        {
            var view=pilot.Store.ReadPlayer(actor,pilot.Authority);
            return view==null?Results.NotFound():Results.Ok(view);
        }));
        root.MapPost("/attempt",(AttemptInput input,HttpContext ctx,AuthService auth,CancellationToken ct)=>Run(ctx,auth,ct,actor=>
        {
            if(input.PuzzleId is not {Length:>0 and <=128} id||input.Revision is not {Length:>0 and <=128} rev||
                input.Symbols is not {Length:3} symbols)return Results.BadRequest();
            var answer=new RoyalHallSymbol[3];
            for(int i=0;i<answer.Length;i++)
            {
                if(symbols[i] is not ("Root" or "Wave" or "Wind")||
                    !Enum.TryParse(symbols[i],out answer[i]))return Results.BadRequest();
            }
            if(answer.Distinct().Count()!=3)return Results.BadRequest();
            var result=pilot.Store.Submit(actor,new(id,rev),answer,pilot.Authority);
            var status=result.Status switch
            {
                RoyalHallPuzzleStatus.Proposed or RoyalHallPuzzleStatus.Replay=>"Solved",
                RoyalHallPuzzleStatus.Incorrect=>"Incorrect",
                RoyalHallPuzzleStatus.Locked=>"Locked",
                RoyalHallPuzzleStatus.NotApproved=>"Unavailable",
                _=>"Conflict"
            };
            // Valid incorrect guess is a successful zero-cost attempt, not a
            // transport failure. No new outbox or wallet write.
            return Results.Json(new RoyalHallAttemptView(id,rev,status),
                statusCode:status is "Solved" or "Incorrect"?200:409);
        }));
    }
    private static async Task<IResult> Run(HttpContext ctx,AuthService auth,CancellationToken ct,Func<Guid,IResult> action)
    {
        ctx.Response.Headers.CacheControl="private, no-store";
        try
        {
            var who=await auth.ValidateAsync(ctx.Request,ct);
            return who==null?Results.Unauthorized():action(who.AccountId);
        }
        catch(NpgsqlException){return Results.StatusCode(503);}
        catch(InvalidOperationException){return Results.StatusCode(503);}
    }
}
