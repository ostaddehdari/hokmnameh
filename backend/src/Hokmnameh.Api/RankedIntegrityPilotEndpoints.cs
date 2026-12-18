using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Hokmnameh.Api;

// Host authority is mandatory and absent by default. It supplies the approved
// policy and independently authorizes a staff account per request.
internal interface IRankedIntegrityPilotAuthority
{
    Task<bool> IsReviewerAsync(Guid actor,CancellationToken ct);
    Task<RankedIntegrityReview?> ResolvePolicyAsync(Guid reviewer,CancellationToken ct);
}
internal static class RankedIntegrityPilotEndpoints
{
    internal sealed record Open(Guid? CaseId,Guid? Subject);
    internal sealed record Command(Guid? RequestId,int? ExpectedRevision,string? Decision);
    internal static bool MapDevelopmentRankedIntegrity(this RouteGroupBuilder api,WebApplication app)
    {
        if(!app.Environment.IsDevelopment()||!app.Configuration.GetValue<bool>("Hokm:Ranked:DevelopmentIntegrityEnabled")||
            app.Services.GetService<IRankedIntegrityPilotAuthority>() is not { } authority||
            app.Configuration.GetConnectionString("Postgres") is not {Length:>0} database)return false;
        var store=new PostgresRankedIntegrityStore(new NpgsqlConnectionStringBuilder(database)
            {Timeout=4,CommandTimeout=8,MaxPoolSize=8,ApplicationName="hokm-ranked-integrity-development"}.ConnectionString);
        var clock=app.Services.GetService<TimeProvider>()??TimeProvider.System;
        var routes=api.MapGroup("/api/v1/ranked/integrity/pilot").RequireRateLimiting("authenticated-command");
        routes.MapGet("/own/{caseId:guid}",(Guid caseId,HttpContext ctx,AuthService auth,CancellationToken ct)=>
            Run(ctx,auth,ct,async actor=>await store.ReadOwnAsync(caseId,actor,ct) is { } view?Results.Ok(view):Results.NotFound()));
        routes.MapPost("/own/{caseId:guid}/appeal",(Guid caseId,Command input,HttpContext ctx,AuthService auth,CancellationToken ct)=>
            Run(ctx,auth,ct,async actor=>
            {
                if(await store.ReadOwnAsync(caseId,actor,ct)==null)return Results.NotFound();
                if(!Valid(input)||input.Decision!="appeal")return Results.BadRequest();
                return Outcome(await store.ApplyAsync(caseId,new(input.RequestId!.Value,actor,input.ExpectedRevision!.Value,RankedCaseOperation.Appeal),false,ct));
            }));
        routes.MapPost("/staff/open",(Open input,HttpContext ctx,AuthService auth,CancellationToken ct)=>Run(ctx,auth,ct,async actor=>
        {
            if(!await authority.IsReviewerAsync(actor,ct))return Results.StatusCode(403);
            if(input.CaseId is not Guid id||id==Guid.Empty||input.Subject is not Guid subject||subject==Guid.Empty||subject==actor)
                return Results.BadRequest();
            var policy=await authority.ResolvePolicyAsync(actor,ct);
            if(policy==null)return Results.StatusCode(503);
            var now=clock.GetUtcNow().ToUniversalTime();now=new(now.Ticks-now.Ticks%10,TimeSpan.Zero);
            try{return await store.EvaluateAndOpenAsync(id,subject,policy,now,ct) is Guid opened?
                Results.Ok(new{caseId=opened}):Results.Json(new{code="no_new_case"},statusCode:422);}
            catch(ArgumentException){return Results.Json(new{code="invalid_or_oversize_evidence"},statusCode:422);}
        }));
        routes.MapGet("/staff/{caseId:guid}",(Guid caseId,HttpContext ctx,AuthService auth,CancellationToken ct)=>Run(ctx,auth,ct,async actor=>
        {
            if(!await authority.IsReviewerAsync(actor,ct))return Results.StatusCode(403);
            return await store.ReadStaffAsync(caseId,actor,ct) is { } review?Results.Ok(review):Results.NotFound();
        }));
        routes.MapPost("/staff/{caseId:guid}/decision",(Guid caseId,Command input,HttpContext ctx,AuthService auth,CancellationToken ct)=>
            Run(ctx,auth,ct,async actor=>
            {
                if(!await authority.IsReviewerAsync(actor,ct))return Results.StatusCode(403);
                if(await store.ReadStaffAsync(caseId,actor,ct)==null)return Results.NotFound();
                if(!Valid(input))return Results.BadRequest();
                RankedCaseOperation? op=input.Decision switch
                {
                    "clarify"=>RankedCaseOperation.Clarify,"close"=>RankedCaseOperation.Close,
                    "accept-appeal"=>RankedCaseOperation.AcceptAppeal,"decline-appeal"=>RankedCaseOperation.DeclineAppeal,_=>null
                };
                if(op is not RankedCaseOperation operation)return Results.BadRequest();
                return Outcome(await store.ApplyAsync(caseId,new(input.RequestId!.Value,actor,input.ExpectedRevision!.Value,operation),true,ct));
            }));
        return true;
    }
    private static bool Valid(Command input)=>input.RequestId is Guid id&&id!=Guid.Empty&&input.ExpectedRevision is >=0 and <=3;
    private static IResult Outcome(RankedCaseApply value)=>value.Recorded?Results.Ok(value):Results.Conflict(new{code="case_conflict"});
    private static async Task<IResult> Run(HttpContext ctx,AuthService auth,CancellationToken ct,Func<Guid,Task<IResult>> action)
    {
        ctx.Response.Headers.CacheControl="private, no-store";
        try
        {
            var identity=await auth.ValidateAsync(ctx.Request,ct);
            return identity==null?Results.Unauthorized():await action(identity.AccountId);
        }
        catch(NpgsqlException){return Results.StatusCode(503);}
    }
}
