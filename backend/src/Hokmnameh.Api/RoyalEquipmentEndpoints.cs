using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Hokmnameh.Api;

internal static class RoyalEquipmentEndpoints
{
    internal sealed record SetRequest(long? ExpectedVersion,string? RewardId,string? RewardRevision);
    internal static bool MapDevelopmentRoyalEquipment(this RouteGroupBuilder api,WebApplication app)
    {
        if(!app.Environment.IsDevelopment()||!app.Configuration.GetValue<bool>("Hokm:Royal:DevelopmentEquipmentEnabled")||
            app.Configuration.GetConnectionString("Postgres") is not {Length:>0} cs)return false;
        var store=new RoyalCosmeticEquipment(new NpgsqlConnectionStringBuilder(cs)
            {Timeout=4,CommandTimeout=5,MaxPoolSize=6,ApplicationName="hokm-royal-equipment-development"}.ConnectionString);
        var root=api.MapGroup("/api/v1/royal/cosmetics").RequireRateLimiting("authenticated-command");
        root.MapGet("/own",(int? limit,string? afterId,string? afterRevision,HttpContext http,AuthService auth,CancellationToken ct)=>
            Run(http,auth,ct,async actor=>
            {
                int take=limit??40;
                if(take is <1 or >100||!RoyalCosmeticEquipment.ValidRef(afterId,afterRevision))return Results.BadRequest();
                return Results.Ok(await store.ReadAsync(actor,take,afterId,afterRevision,ct));
            }));
        root.MapPut("/own/slots/{kind:int}",(int kind,SetRequest body,HttpContext http,AuthService auth,CancellationToken ct)=>
            Run(http,auth,ct,async actor=>
            {
                if(body.ExpectedVersion is not long version)return Results.BadRequest();
                var result=await store.SetAsync(actor,(RoyalCosmeticKind)kind,version,body.RewardId,body.RewardRevision,ct);
                return result.Status switch
                {
                    RoyalEquipmentStatus.Invalid=>Results.BadRequest(),
                    RoyalEquipmentStatus.Unavailable=>Results.NotFound(),
                    RoyalEquipmentStatus.Stale=>Results.Conflict(result.Slot),
                    _=>Results.Ok(result.Slot)
                };
            }));
        return true;
    }
    private static async Task<IResult> Run(HttpContext http,AuthService auth,CancellationToken ct,Func<Guid,Task<IResult>> run)
    {
        http.Response.Headers.CacheControl="private, no-store";
        try
        {
            var identity=await auth.ValidateAsync(http.Request,ct);
            return identity is null?Results.Unauthorized():await run(identity.AccountId);
        }
        catch(NpgsqlException){return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);}
    }
}
