using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;

namespace Hokmnameh.Api;

internal static class RankedDuoPilotEndpoints
{
    internal sealed record Create(Guid? PartyId);
    internal sealed record Change(long? ExpectedVersion,string? Operation,Guid? Invitee,Guid? InviteId);
    internal sealed record Join(Guid? TicketId,long? ExpectedVersion);
    internal static void Map(RouteGroupBuilder routes,WebApplication app,PostgresRankedQueueStore store,
        IRankedQueuePilotAuthority authority,Func<DateTimeOffset> now,
        Func<HttpContext,AuthService,CancellationToken,Func<Guid,Task<IResult>>,Task<IResult>> run)
    {
        // Explicit test policy: no inferred invitation TTL or production availability.
        if(app.Configuration.GetValue<int?>("Hokm:Ranked:DevelopmentInviteSeconds") is not int seconds||seconds is <5 or >300)return;
        routes.MapPost("/party",(Create body,HttpContext ctx,AuthService auth,CancellationToken ct)=>run(ctx,auth,ct,async actor=>
        {
            if(body.PartyId is not Guid id||id==Guid.Empty)return Results.BadRequest();
            var proof=await authority.ResolveAsync(actor,now(),ct);
            if(proof==null||proof.Subject.AccountId!=actor||!proof.Subject.Human)return Results.Json(new{code="admission_rejected"},statusCode:422);
            return await store.CreatePartyAsync(id,actor,now(),ct) is { } p?View(p):Results.Conflict();
        }));
        routes.MapGet("/party/{partyId:guid}",(Guid partyId,HttpContext ctx,AuthService auth,CancellationToken ct)=>run(ctx,auth,ct,async actor=>
            await store.ReadPartyForActorAsync(partyId,actor,now(),ct) is { } p?View(p):Results.NotFound()));
        routes.MapPost("/party/{partyId:guid}/change",(Guid partyId,Change body,HttpContext ctx,AuthService auth,CancellationToken ct)=>run(ctx,auth,ct,async actor=>
        {
            if(await store.ReadPartyForActorAsync(partyId,actor,now(),ct)==null)return Results.NotFound();
            if(body.ExpectedVersion is not long version||version<1||version==long.MaxValue)return Results.BadRequest();
            RankedPartyOperation? operation=body.Operation switch{"invite"=>RankedPartyOperation.Invite,"accept"=>RankedPartyOperation.Accept,
                "decline"=>RankedPartyOperation.Decline,"leave"=>RankedPartyOperation.Leave,_=>null};
            if(operation is not RankedPartyOperation op)return Results.BadRequest();
            if(op==RankedPartyOperation.Invite&&(body.Invitee is not Guid target||target==Guid.Empty||body.InviteId is not Guid id||id==Guid.Empty))
                return Results.BadRequest();
            if((op==RankedPartyOperation.Accept||op==RankedPartyOperation.Decline)&&(body.InviteId is not Guid receipt||receipt==Guid.Empty))return Results.BadRequest();
            if(op==RankedPartyOperation.Accept)
            {
                var proof=await authority.ResolveAsync(actor,now(),ct);
                if(proof==null||proof.Subject.AccountId!=actor||!proof.Subject.Human)return Results.Json(new{code="admission_rejected"},statusCode:422);
            }
            var next=await store.ApplyPartyAsync(partyId,new(op,actor,version,body.Invitee,body.InviteId,TimeSpan.FromSeconds(seconds)),now(),ct);
            return next==null?Results.Conflict(new{code="party_conflict"}):View(next);
        }));
        routes.MapPost("/party/{partyId:guid}/queue",(Guid partyId,Join body,HttpContext ctx,AuthService auth,CancellationToken ct)=>run(ctx,auth,ct,async actor=>
        {
            if(body.TicketId is not Guid ticket||ticket==Guid.Empty||body.ExpectedVersion is not long version||version<1)return Results.BadRequest();
            var at=now();var party=await store.ReadPartyForActorAsync(partyId,actor,at,ct);
            if(party==null||party.LeaderId!=actor)return Results.NotFound();
            if(party.PartnerId is not Guid partner||party.PartyVersion!=version||party.Closed)return Results.Conflict(new{code="party_conflict"});
            var a=await authority.ResolveAsync(actor,at,ct);var b=await authority.ResolveAsync(partner,at,ct);
            if(a==null||b==null||a.Subject.AccountId!=actor||b.Subject.AccountId!=partner||
                a.Measurement.AccountId!=actor||b.Measurement.AccountId!=partner)return Results.Json(new{code="admission_rejected"},statusCode:422);
            if(a.Region!=b.Region||!Equal(a.Network,b.Network))return Results.Json(new{code="network_rejected"},statusCode:422);
            var result=await store.EnqueueAsync(actor,ticket,partyId,version,[a.Subject,b.Subject],[a.Measurement,b.Measurement],a.Network,a.Region,at,ct);
            return result switch
            {
                RankedQueueWrite.Appended or RankedQueueWrite.AlreadyRecorded=>Results.Ok(new{state="queued",ticketId=ticket}),
                RankedQueueWrite.NetworkRejected=>Results.Json(new{code="network_rejected"},statusCode:422),
                RankedQueueWrite.Conflict=>Results.Conflict(new{code="active_or_conflicting_ticket"}),
                _=>Results.Json(new{code="admission_rejected"},statusCode:422)
            };
        }));
    }
    private static bool Equal(RankedNetworkPolicy a,RankedNetworkPolicy b)=>a.Version==b.Version&&a.MaximumAge==b.MaximumAge&&
        a.MinimumSamples==b.MinimumSamples&&a.MaximumRttMs==b.MaximumRttMs&&a.MaximumJitterMs==b.MaximumJitterMs&&
        a.MaximumLossRatio==b.MaximumLossRatio;
    private static IResult View(RankedDuoParty p)
    {
        var s=p.Snapshot();
        return Results.Ok(new{s.PartyId,s.LeaderId,s.PartnerId,s.Version,s.Closed,s.InviteId,s.Invitee,s.InviteExpires});
    }
}
