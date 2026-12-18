using Hokmnameh.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Hokmnameh.Api;

// Deliberately isolated from RoomDirectory: no public free/practice invite,
// ranked start/commands cannot be reached by those routes. This pilot is
// process-local; durable state CAS fences a stale writer, and restores the
// exact sealed pending round after a restart. Live worker ownership and tick
// scheduling must be supplied before production activation.
internal sealed class RankedPilotRooms(PostgresMatchStore store,RankedSessionStarter starter,TimeProvider clock,int turnSeconds):IDisposable
{
    private readonly Dictionary<Guid,GameRoom> _rooms=[];
    private readonly object _gate=new();
    internal async Task<GameRoom?> MemberAsync(Guid actor,Guid matchId,CancellationToken ct=default)
    {
        if(await starter.ReadOwnAsync(actor,matchId,ct)==null)return null;
        lock(_gate)
        {
            if(_rooms.TryGetValue(matchId,out var existing))return existing.SeatOf(actor)!=null?existing:null;
            var recovered=store.LoadRecovery(matchId);
            if(!recovered.HasValue)return null;
            var (checkpoint,bundle,pending)=recovered.Value;
            using(bundle)
            {
                var room=GameRoom.RestoreConsistent(checkpoint,bundle,store,turnSeconds,pending,clock);
                if(room.SeatOf(actor)==null){room.DisconnectActorSockets();return null;}
                _rooms.Add(matchId,room);return room;
            }
        }
    }
    public void Dispose()
    {
        lock(_gate)
        {
            foreach(var room in _rooms.Values)room.DisconnectActorSockets();
            _rooms.Clear();
        }
    }
}

internal static class RankedStartEndpoints
{
    internal sealed record StartRequest(Guid? CandidateId,Guid? ReservationId);
    internal static bool MapDevelopmentRankedStart(this RouteGroupBuilder api,WebApplication app)
    {
        if(!app.Environment.IsDevelopment()||!app.Configuration.GetValue<bool>("Hokm:Ranked:DevelopmentStartEnabled")||
            app.Services.GetService<IRankedStartAuthority>() is not { } authority||
            app.Configuration.GetConnectionString("Postgres") is not {Length:>0} database||
            app.Configuration.GetValue<string>("Hokm:AuditKeyBase64") is not {Length:>0} key)return false;
        var cs=new NpgsqlConnectionStringBuilder(database){Timeout=5,CommandTimeout=8,MaxPoolSize=12,ApplicationName="hokm-ranked-start-development"}.ConnectionString;
        var clock=app.Services.GetService<TimeProvider>()??TimeProvider.System;
        var store=PostgresMatchStore.ForRankedWorker(cs,key);var starter=new RankedSessionStarter(cs,store,authority,clock);
        var rooms=new RankedPilotRooms(store,starter,clock,app.Configuration.GetValue<int?>("Hokm:TurnSeconds")??30);
        app.Lifetime.ApplicationStopping.Register(rooms.Dispose);
        var root=api.MapGroup("/api/v1/ranked/session/pilot").RequireRateLimiting("authenticated-command");
        root.MapPost("/staff/start",(StartRequest input,HttpContext ctx,AuthService auth,CancellationToken ct)=>
            Run(ctx,auth,ct,async actor=>
            {
                if(input.CandidateId is not Guid candidate||candidate==Guid.Empty||input.ReservationId is not Guid reservation||reservation==Guid.Empty)
                    return Results.BadRequest();
                return await starter.StartAsync(actor,candidate,reservation,ct) is { } started?Results.Ok(started):Results.Conflict();
            }));
        root.MapGet("/own",(HttpContext ctx,AuthService auth,CancellationToken ct)=>Run(ctx,auth,ct,async actor=>
            await starter.ReadOwnAsync(actor,null,ct) is { } match?Results.Ok(match):Results.NotFound()));
        root.MapGet("/{matchId:guid}/state",(Guid matchId,long? afterStateVersion,HttpContext ctx,AuthService auth,CancellationToken ct)=>
            Run(ctx,auth,ct,async actor=>
            {
                if(afterStateVersion is <-1)return Results.BadRequest();
                return await rooms.MemberAsync(actor,matchId,ct) is { } room?
                    Results.Ok(afterStateVersion is long cursor?room.Resume(actor,cursor):room.State(actor)):Results.NotFound();
            }));
        root.MapPost("/{matchId:guid}/cut",(Guid matchId,CutCardRequest input,HttpContext ctx,AuthService auth,CancellationToken ct)=>
            Command(ctx,auth,ct,rooms,matchId,(room,actor)=>room.Cut(actor,input).State));
        root.MapPost("/{matchId:guid}/trump",(Guid matchId,VersionedTrumpRequest input,HttpContext ctx,AuthService auth,CancellationToken ct)=>
            Command(ctx,auth,ct,rooms,matchId,(room,actor)=>room.ChooseTrump(actor,input).State));
        root.MapPost("/{matchId:guid}/play",(Guid matchId,VersionedPlayRequest input,HttpContext ctx,AuthService auth,CancellationToken ct)=>
            Command(ctx,auth,ct,rooms,matchId,(room,actor)=>room.Play(actor,input)));
        root.MapPost("/{matchId:guid}/leave",(Guid matchId,SeatControlRequest input,HttpContext ctx,AuthService auth,CancellationToken ct)=>
            Command(ctx,auth,ct,rooms,matchId,(room,actor)=>{room.Leave(actor,input);return room.State(actor);}));
        root.MapPost("/{matchId:guid}/reclaim",(Guid matchId,SeatControlRequest input,HttpContext ctx,AuthService auth,CancellationToken ct)=>
            Command(ctx,auth,ct,rooms,matchId,(room,actor)=>{room.Reclaim(actor,input);return room.State(actor);}));
        return true;
    }
    private static Task<IResult> Command(HttpContext ctx,AuthService auth,CancellationToken ct,RankedPilotRooms rooms,
        Guid match,Func<GameRoom,Guid,object> command)=>Run(ctx,auth,ct,async actor=>
        await rooms.MemberAsync(actor,match,ct) is { } room?Results.Ok(command(room,actor)):Results.NotFound());
    private static async Task<IResult> Run(HttpContext ctx,AuthService auth,CancellationToken ct,Func<Guid,Task<IResult>> action)
    {
        ctx.Response.Headers.CacheControl="private, no-store";
        try
        {
            var actor=await auth.ValidateAsync(ctx.Request,ct);
            return actor==null?Results.Unauthorized():await action(actor.AccountId);
        }
        catch(CutCommandException e){return Results.Json(new{code=e.Code},statusCode:e.StatusCode);}
        catch(GameRuleException){return Results.Conflict();}
        catch(NpgsqlException){return Results.StatusCode(503);}
        catch(InvalidOperationException){return Results.StatusCode(503);}
    }
}
