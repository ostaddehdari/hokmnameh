using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Hokmnameh.Api;

internal enum RankedRehearsalRole { Read,Author,DryRun,Reviewer,Placement }
internal interface IRankedRehearsalAuthority
{
    Task<bool> IsAllowedAsync(Guid actor,RankedRehearsalRole role,CancellationToken ct);
    Task<RankedRehearsalPlacement?> ResolvePlacementAsync(Guid actor,string region,CancellationToken ct);
}
internal static class RankedPolicyPilotEndpoints
{
    internal sealed record DryRun(Guid? ReceiptId);
    internal sealed record Move(Guid? ReceiptId,long? ExpectedRevision,string? Version,bool? Rollback);
    internal sealed record Place(Guid? ReservationId,Guid? CandidateId,long? ExpectedRevision,string? Region,DateTimeOffset? AfterAge,Guid? AfterTicket);
    internal static bool MapDevelopmentRankedPolicy(this RouteGroupBuilder api,WebApplication app)
    {
        if(!app.Environment.IsDevelopment()||!app.Configuration.GetValue<bool>("Hokm:Ranked:DevelopmentPolicyEnabled")||
            app.Services.GetService<IRankedRehearsalAuthority>() is not { } authority||
            app.Configuration.GetConnectionString("Postgres") is not {Length:>0} database)return false;
        var cs=new NpgsqlConnectionStringBuilder(database){Timeout=4,CommandTimeout=8,MaxPoolSize=8,ApplicationName="hokm-ranked-policy-development"}.ConnectionString;
        var registry=new PostgresRankedPolicyRegistry(cs);var selector=new PostgresRankedRehearsalSelector(cs);var ready=new PostgresRankedReadyStore(cs);
        var clock=app.Services.GetService<TimeProvider>()??TimeProvider.System;
        var routes=api.MapGroup("/api/v1/ranked/policy/pilot").RequireRateLimiting("authenticated-command");
        routes.MapGet("/pointer",(HttpContext ctx,AuthService auth,CancellationToken ct)=>Run(ctx,auth,RankedRehearsalRole.Read,ct,async _=>
        {
            var pointer=await registry.ReadPointerAsync(ct);
            return pointer==null?Results.Ok(new{revision=0,version=(string?)null}):Results.Ok(new{pointer.Revision,pointer.Version,definition=pointer.Definition});
        }));
        routes.MapPost("/versions",(RankedPolicyDraft draft,HttpContext ctx,AuthService auth,CancellationToken ct)=>
            Run(ctx,auth,RankedRehearsalRole.Author,ct,async actor=>Outcome(await registry.RegisterAsync(draft,actor,ct))));
        routes.MapPost("/versions/{version}/dry-run",(string version,DryRun input,HttpContext ctx,AuthService auth,CancellationToken ct)=>
            Run(ctx,auth,RankedRehearsalRole.DryRun,ct,async _=>
            {
                if(input.ReceiptId is not Guid receipt||receipt==Guid.Empty)return Results.BadRequest();
                var draft=await registry.ReadVersionAsync(version,ct);if(draft==null)return Results.NotFound();
                var result=RankedRehearsalDryRun.Run(draft);
                if(result.Executed==0||result.Passed!=result.Executed)return Results.Json(new{code="dry_run_failed",result},statusCode:422);
                var write=await registry.RecordDryRunAsync(version,receipt,result.Executed,ct);
                return write==RankedPolicyWrite.Conflict?Results.Conflict():Results.Ok(new{status=write.ToString(),result});
            }));
        routes.MapPost("/pointer",(Move input,HttpContext ctx,AuthService auth,CancellationToken ct)=>Run(ctx,auth,RankedRehearsalRole.Reviewer,ct,async actor=>
        {
            if(input.ReceiptId is not Guid receipt||receipt==Guid.Empty||input.ExpectedRevision is not long rev||rev<0||
                input.Version is not {Length:>0 and <=64} version||input.Rollback is not bool rollback)return Results.BadRequest();
            return Outcome(await registry.MoveRehearsalPointerAsync(receipt,actor,rev,version,rollback,ct));
        }));
        routes.MapPost("/reserve",(Place input,HttpContext ctx,AuthService auth,CancellationToken ct)=>Run(ctx,auth,RankedRehearsalRole.Placement,ct,async actor=>
        {
            if(input.ReservationId is not Guid reservation||reservation==Guid.Empty||input.CandidateId is not Guid candidate||candidate==Guid.Empty||
                input.ExpectedRevision is not long revision||revision<=0||!RankedNetworkPolicy.ValidRegion(input.Region)||
                input.AfterAge.HasValue!=input.AfterTicket.HasValue||
                input.AfterAge is { } age&&(age.Offset!=TimeSpan.Zero||age.Ticks%10!=0||input.AfterTicket==Guid.Empty))return Results.BadRequest();
            var region=input.Region!;var cursor=input.AfterAge.HasValue?new RankedRehearsalCursor(input.AfterAge.Value,input.AfterTicket!.Value):null;
            var prior=await selector.ReplayAsync(reservation,revision,actor,region,candidate,cursor,ct);
            if(prior.Found)return prior.Exact&&prior.Check is { } existing?Reserved(existing,true):Results.Conflict();
            var placement=await authority.ResolvePlacementAsync(actor,region,ct);if(placement==null)return Results.StatusCode(503);
            var at=clock.GetUtcNow().ToUniversalTime();at=new(at.Ticks-at.Ticks%10,TimeSpan.Zero);
            var scan=await selector.ScanAsync(revision,region,cursor,placement,at,ct);
            if(scan==null)return Results.Conflict(new{code="policy_or_scope_changed"});
            if(scan.Proposal==null)return Results.Ok(new{state="no_candidate",scan.Considered,scan.HasMore,scan.Next});
            var binding=new RankedRehearsalBinding(scan.Snapshot.Revision,scan.Snapshot.Version,actor,region,candidate,cursor);
            var check=await ready.ReserveAsync(scan.Proposal,candidate,reservation,placement.ServerId,scan.Snapshot.Version,at,
                placement.ReadyWindow,ct,binding);
            if(check==null)
            {
                prior=await selector.ReplayAsync(reservation,revision,actor,region,candidate,cursor,ct);
                return prior.Exact&&prior.Check is { } concurrent?Reserved(concurrent,true):Results.Conflict(new{code="reservation_conflict"});
            }
            return Reserved(check,false);
        }));
        return true;
        async Task<IResult> Run(HttpContext ctx,AuthService auth,RankedRehearsalRole role,CancellationToken ct,Func<Guid,Task<IResult>> action)
        {
            ctx.Response.Headers.CacheControl="private, no-store";
            try
            {
                var who=await auth.ValidateAsync(ctx.Request,ct);
                if(who==null)return Results.Unauthorized();
                if(!await authority.IsAllowedAsync(who.AccountId,role,ct))return Results.StatusCode(403);
                return await action(who.AccountId);
            }
            catch(NpgsqlException){return Results.StatusCode(503);}
            catch(ArgumentException){return Results.BadRequest(new{code="invalid_rehearsal_input"});}
        }
    }
    private static IResult Reserved(RankedReadyCheck ready,bool replay)=>
        Results.Ok(new{state="reserved_no_start",ready.ReservationId,ready.Revision,ready.Deadline,ready.ReadyCount,replay});
    private static IResult Outcome(RankedPolicyWrite value)=>value==RankedPolicyWrite.Conflict?Results.Conflict():Results.Ok(new{status=value.ToString()});
}
