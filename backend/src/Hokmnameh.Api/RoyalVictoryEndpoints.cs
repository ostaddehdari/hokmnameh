using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Hokmnameh.Api;

internal static class RoyalVictoryEndpoints
{
    internal static bool MapDevelopmentRoyalVictory(this RouteGroupBuilder api,WebApplication app)
    {
        if(!app.Environment.IsDevelopment()||!app.Configuration.GetValue<bool>("Hokm:Royal:DevelopmentVictoryEnabled")||
            app.Configuration.GetConnectionString("Postgres") is not {Length:>0} cs)return false;
        var store=new PostgresRoyalVictoryLedger(new NpgsqlConnectionStringBuilder(cs)
            {Timeout=4,CommandTimeout=5,MaxPoolSize=6,ApplicationName="hokm-royal-victory-development"}.ConnectionString);
        api.MapGet("/api/v1/royal/victory",async (HttpContext ctx,AuthService auth,CancellationToken ct)=>
        {
            ctx.Response.Headers.CacheControl="private, no-store";
            try
            {
                var actor=await auth.ValidateAsync(ctx.Request,ct);
                return actor==null?Results.Unauthorized():Results.Ok(store.ReadAuthorized(actor.AccountId));
            }
            catch(NpgsqlException){return Results.StatusCode(503);}
        }).RequireRateLimiting("authenticated-command");
        return true;
    }
}
