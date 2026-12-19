using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Hokmnameh.Api;
internal static class RoyalPlayerEndpoints
{
    internal sealed record ClaimInput(string? CollectionId,string? Revision,Guid? RequestId);
    internal static bool ClaimEnabled(WebApplication app)=>app.Environment.IsDevelopment()&&
        app.Configuration.GetValue<bool>("Hokm:Royal:DevelopmentFocusEnabled")&&
        app.Configuration.GetValue<bool>("Hokm:Royal:DevelopmentClaimEnabled")&&
        app.Services.GetService<IRoyalOperationsAuthority>()!=null;

    internal static void MapDevelopmentRoyalPlayer(this RouteGroupBuilder api,WebApplication app)
    {
        if(!app.Environment.IsDevelopment()||!app.Configuration.GetValue<bool>("Hokm:Royal:DevelopmentFocusEnabled")||
            app.Configuration.GetConnectionString("Postgres") is not {Length:>0} db)return;
        var cs=new NpgsqlConnectionStringBuilder(db){Timeout=4,CommandTimeout=5,MaxPoolSize=8,
            ApplicationName="hokm-royal-player-development"}.ConnectionString;
        var root=api.MapGroup("/api/v1/royal/player").RequireRateLimiting("authenticated-command");
        root.MapGet("/result/{match:guid}",(Guid match,HttpContext ctx,AuthService auth,CancellationToken ct)=>
            Run(ctx,auth,ct,async actor=>
            {
                if(match==Guid.Empty)return Results.NotFound();
                await using var c=new NpgsqlConnection(cs);await c.OpenAsync(ct);
                // Render only a committed own award. Compensation is not a
                // reason to expose review evidence or another player's receipt.
                await using var query=new NpgsqlCommand("""
                    SELECT p.collection_id,p.collection_revision,p.piece_id,p.compensation_id IS NOT NULL
                    FROM royal_player_pieces_v1 p JOIN recorded_matches m ON m.id=p.match_id
                    JOIN accounts a ON a.id=p.account_id AND a.status='active'
                    WHERE p.account_id=@actor AND p.match_id=@match AND m.game_mode='ranked' AND m.ended_at IS NOT NULL
                    """,c);
                query.Parameters.AddWithValue("actor",actor);query.Parameters.AddWithValue("match",match);
                await using var row=await query.ExecuteReaderAsync(ct);
                return await row.ReadAsync(ct)?Results.Ok(new{matchId=match,collectionId=row.GetString(0),
                    revision=row.GetString(1),pieceId=row.GetString(2),status=row.GetBoolean(3)?"Compensated":"Awarded"}):Results.NotFound();
            }));
        // No default review implementation: configuration alone cannot
        // authorize the claim. The ledger rechecks authoritative review and
        // effective ownership under the account lock for every invocation.
        if(!ClaimEnabled(app)||app.Services.GetService<IRoyalOperationsAuthority>() is not { } authority)return;
        var registry=new PostgresRoyalRegistry(cs);
        var ledger=new RoyalRewardLedger(cs,authority.ReadReviewHold,app.Services.GetService<TimeProvider>());
        root.MapPost("/claim",(ClaimInput input,HttpContext ctx,AuthService auth,CancellationToken ct)=>
            Run(ctx,auth,ct,actor=>
            {
                if(input.RequestId is not Guid request||request==Guid.Empty||
                    input.CollectionId is not {Length:>0 and <=128} id||input.Revision is not {Length:>0 and <=128} rev)
                    return Task.FromResult(Results.BadRequest());
                var entry=registry.Read(new(id,rev)); // immutable definition
                if(entry==null)return Task.FromResult(Results.NotFound());
                var status=ledger.RequestClaim(actor,entry.Definition,entry.Reward,request);
                return Task.FromResult(Results.Json(new{status=status.ToString()},statusCode:status switch
                    {RoyalClaimStatus.Pending or RoyalClaimStatus.Claimed=>200,RoyalClaimStatus.Unavailable=>422,_=>409}));
            }));
    }
    private static async Task<IResult> Run(HttpContext ctx,AuthService auth,CancellationToken ct,Func<Guid,Task<IResult>> action)
    {
        ctx.Response.Headers.CacheControl="private, no-store";
        try
        {
            var who=await auth.ValidateAsync(ctx.Request,ct);
            return who==null?Results.Unauthorized():await action(who.AccountId);
        }
        catch(NpgsqlException){return Results.StatusCode(503);}
        catch(InvalidOperationException){return Results.StatusCode(503);}
    }
}
