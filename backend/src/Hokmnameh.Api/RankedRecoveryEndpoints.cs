using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Hokmnameh.Api;

internal static class RankedRecoveryEndpoints
{
    internal sealed record Appeal(Guid? RequestId,string? Reason);
    internal static bool MapDevelopmentRankedRecovery(this RouteGroupBuilder api,WebApplication app)
    {
        if(!app.Environment.IsDevelopment()||!app.Configuration.GetValue<bool>("Hokm:Ranked:DevelopmentRecoveryEnabled")||
            app.Services.GetService<IRankedBehaviorAuthority>()==null||
            app.Configuration.GetConnectionString("Postgres") is not {Length:>0} database)return false;
        var cs=new NpgsqlConnectionStringBuilder(database){Timeout=4,CommandTimeout=5,MaxPoolSize=6,ApplicationName="hokm-ranked-recovery-development"}.ConnectionString;
        var store=new RankedRecoveryOwnStore(cs);var clock=app.Services.GetService<TimeProvider>()??TimeProvider.System;
        var root=api.MapGroup("/api/v1/ranked/recovery/pilot").RequireRateLimiting("authenticated-command");
        root.MapGet("/own",(HttpContext ctx,AuthService auth,CancellationToken ct)=>Run(ctx,auth,ct,async actor=>
            Results.Ok(await store.ReadAsync(actor,clock.GetUtcNow(),ct))));
        root.MapPost("/own/{decision:guid}/appeal",(Guid decision,Appeal input,HttpContext ctx,AuthService auth,CancellationToken ct)=>
            Run(ctx,auth,ct,async actor=>
            {
                if(input.RequestId is not Guid request||request==Guid.Empty||input.Reason is not("evidence" or "identity" or "other"))
                    return Results.BadRequest();
                var result=await store.AppealAsync(actor,decision,request,input.Reason,clock.GetUtcNow(),ct);
                return result==RankedRecoveryWrite.Conflict?Results.Conflict():Results.Ok(new{recorded=true});
            }));
        return true;
    }
    private static async Task<IResult> Run(HttpContext ctx,AuthService auth,CancellationToken ct,Func<Guid,Task<IResult>> action)
    {
        ctx.Response.Headers.CacheControl="private, no-store";
        try
        {
            var actor=await auth.ValidateAsync(ctx.Request,ct);
            return actor is null?Results.Unauthorized():await action(actor.AccountId);
        }
        catch(NpgsqlException){return Results.StatusCode(503);}
    }
}
