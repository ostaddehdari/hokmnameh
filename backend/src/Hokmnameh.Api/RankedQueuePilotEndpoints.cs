using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Hokmnameh.Api;

// Development pilot requires a trusted resolver registered by the host, not
// request-provided eligibility/financial/measurement fields. Default host has
// no resolver. No public ranked room, score, wallet or MatchStarted activation.
internal sealed record RankedQueuePilotAdmission(RankedAdmissionSubject Subject,RankedNetworkSnapshot Measurement,
    RankedNetworkPolicy Network,string Region);
internal interface IRankedQueuePilotAuthority
{
    Task<RankedQueuePilotAdmission?> ResolveAsync(Guid authenticatedAccount,DateTimeOffset utcNow,CancellationToken ct);
}
internal static class RankedQueuePilotEndpoints
{
    internal sealed record Join(Guid? TicketId);
    internal sealed record Ready(Guid? ReceiptId,int? ExpectedRevision,string? Decision);
    internal static bool MapDevelopmentRankedQueue(this RouteGroupBuilder api,WebApplication app)
    {
        var authority=app.Services.GetService<IRankedQueuePilotAuthority>()??RankedNetworkProbeEndpoints.CreateAdmissionAuthority(app);
        if(!app.Environment.IsDevelopment()||!app.Configuration.GetValue<bool>("Hokm:Ranked:DevelopmentQueueEnabled")||
            authority==null||
            app.Configuration.GetConnectionString("Postgres") is not {Length:>0} database)return false;
        var clock=app.Services.GetService<TimeProvider>()??TimeProvider.System;
        var conn=new NpgsqlConnectionStringBuilder(database){Timeout=4,CommandTimeout=5,MaxPoolSize=12,
            ApplicationName="hokm-ranked-queue-development"}.ConnectionString;
        var queue=new PostgresRankedQueueStore(conn);var ready=new PostgresRankedReadyStore(conn);
        var statusStore=new RankedPlayerStatusStore(conn);
        DateTimeOffset Now(){var time=clock.GetUtcNow().ToUniversalTime();return new(time.Ticks-time.Ticks%10,TimeSpan.Zero);}
        var routes=api.MapGroup("/api/v1/ranked/pilot").RequireRateLimiting("authenticated-command");
        routes.MapGet("/status",(HttpContext http,AuthService auth,CancellationToken ct)=>Run(http,auth,ct,async actor=>
        {
            var status=await statusStore.ReadAsync(actor,Now(),app.Configuration.GetValue<int?>("Hokm:Ranked:DevelopmentInviteSeconds") is int seconds&&seconds is >=5 and <=300,ct);
            return status==null?Results.StatusCode(503):Results.Ok(status);
        }));
        routes.MapPost("/solo",(Join input,HttpContext http,AuthService auth,CancellationToken ct)=>Run(http,auth,ct,async actor=>
        {
            if(input.TicketId is not Guid ticket||ticket==Guid.Empty)return Results.BadRequest(new{code="invalid_ticket"});
            var now=Now();var proof=await authority.ResolveAsync(actor,now,ct);
            if(proof==null||proof.Subject.AccountId!=actor||proof.Measurement.AccountId!=actor)
                return Results.Json(new{code="admission_rejected"},statusCode:422);
            var decision=await queue.EnqueueAsync(actor,ticket,null,null,[proof.Subject],[proof.Measurement],proof.Network,proof.Region,now,ct);
            return decision switch
            {
                RankedQueueWrite.Appended or RankedQueueWrite.AlreadyRecorded=>Results.Ok(new{state="queued",ticketId=ticket}),
                RankedQueueWrite.Conflict=>Results.Conflict(new{code="active_or_conflicting_ticket"}),
                RankedQueueWrite.NetworkRejected=>Results.Json(new{code="network_rejected"},statusCode:422),
                _=>Results.Json(new{code="admission_rejected"},statusCode:422)
            };
        }));
        routes.MapGet("/own",(HttpContext http,AuthService auth,CancellationToken ct)=>Run(http,auth,ct,async actor=>
        {
            var own=await queue.ReadOwnAsync(actor,ct);
            if(own==null)return Results.Ok(new{state="idle"});
            RankedReadyCheck? journal=null;
            if(own.ReservationId is Guid rid)journal=await ready.ReadInternalAsync(rid,ct);
            return Results.Ok(new{own.State,own.TicketId,own.EnqueuedAt,own.PartySize,own.ReservationId,
                ready=journal==null?null:new{journal.Revision,journal.Deadline,status=journal.Status.ToString(),journal.ReadyCount}});
        }));
        routes.MapPost("/ready/{reservationId:guid}",(Guid reservationId,Ready input,HttpContext http,AuthService auth,CancellationToken ct)=>
            Run(http,auth,ct,async actor=>
        {
            if(input.ReceiptId is not Guid receipt||receipt==Guid.Empty||input.ExpectedRevision is not int revision||revision<0||
                input.Decision is not("ready" or "decline"))return Results.BadRequest(new{code="invalid_ready"});
            var own=await queue.ReadOwnAsync(actor,ct);
            if(own is null||own.ReservationId!=reservationId||own.State!="reserved")return Results.NotFound();
            var journal=await ready.ReadInternalAsync(reservationId,ct);
            if(journal==null)return Results.NotFound();
            var reply=await ready.RespondAsync(reservationId,journal.Fence,revision,actor,own.TicketId,receipt,
                input.Decision=="ready"?RankedReadyDecision.Ready:RankedReadyDecision.Decline,Now(),ct);
            return reply==null?Results.Conflict(new{code="ready_conflict"}):
                Results.Ok(new{reply.Revision,reply.ReadyCount,status=reply.Status.ToString()});
        }));
        routes.MapDelete("/tickets/{ticketId:guid}",(Guid ticketId,HttpContext http,AuthService auth,CancellationToken ct)=>
            Run(http,auth,ct,async actor=>await queue.CancelQueuedAsync(actor,ticketId,ct)?
                Results.NoContent():Results.NotFound()));
        RankedDuoPilotEndpoints.Map(routes,app,queue,authority,Now,Run);
        return true;
    }

    private static async Task<IResult> Run(HttpContext http,AuthService auth,CancellationToken ct,Func<Guid,Task<IResult>> action)
    {
        http.Response.Headers.CacheControl="private, no-store";
        try
        {
            var identity=await auth.ValidateAsync(http.Request,ct);
            return identity==null?Results.Unauthorized():await action(identity.AccountId);
        }
        catch(NpgsqlException){return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);}
    }
}
