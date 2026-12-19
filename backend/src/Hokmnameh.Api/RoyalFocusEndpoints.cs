using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Hokmnameh.Api;

// Development-only, explicit pilot; this does not publish collections,
// grant assets, or activate ranked settlement. The bearer chooses only its
// own Focus among already approved and active registry revisions.
internal static class RoyalFocusEndpoints
{
    internal sealed record UpdateRequest(string? CollectionId,string? Revision,long? ExpectedVersion);
    internal static void MapDevelopmentRoyalFocus(this RouteGroupBuilder api,WebApplication app)
    {
        if(!app.Environment.IsDevelopment()||!app.Configuration.GetValue<bool>("Hokm:Royal:DevelopmentFocusEnabled")||
            app.Configuration.GetConnectionString("Postgres") is not {Length:>0} database)return;
        var connection=new NpgsqlConnectionStringBuilder(database){CommandTimeout=5,Timeout=4,MaxPoolSize=8,
            ApplicationName="hokm-royal-focus-dev"}.ConnectionString;
        var store=new PostgresRoyalRegistry(connection);
        var route=api.MapGroup("/api/v1/royal/focus").RequireRateLimiting("authenticated-command");
        route.MapGet("",(HttpContext http,AuthService auth,CancellationToken ct)=>Run(http,auth,ct,actor=>
            Respond(store.ReadOwnFocus(actor))));
        route.MapPut("",(UpdateRequest input,HttpContext http,AuthService auth,CancellationToken ct)=>Run(http,auth,ct,actor=>
        {
            if(input.CollectionId is not {Length:>0 and <=128} id||input.Revision is not {Length:>0 and <=128} rev||
                input.ExpectedVersion is not long version||version<0)return Results.BadRequest(new{code="invalid_focus"});
            return Respond(store.Select(actor,version,new(id,rev)));
        }));
    }

    private static async Task<IResult> Run(HttpContext http,AuthService auth,CancellationToken ct,Func<Guid,IResult> action)
    {
        http.Response.Headers.CacheControl="private, no-store";
        try
        {
            var identity=await auth.ValidateAsync(http.Request,ct);
            return identity is null?Results.Unauthorized():action(identity.AccountId);
        }
        catch(NpgsqlException){return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);}
    }
    private static IResult Respond(RoyalFocusReply reply)
    {
        var current=reply.Current;
        var view=current is null?null:new{collectionId=current.CollectionId,revision=current.CollectionRevision};
        var status=reply.Status switch
        {
            RoyalFocusStatus.Proposed=>"selected",RoyalFocusStatus.Unchanged=>"unchanged",
            RoyalFocusStatus.StaleVersion=>"stale_version",RoyalFocusStatus.Unavailable=>"unavailable",_=>"conflict"
        };
        return Results.Json(new{status,version=current?.Version??0,focus=view},statusCode:reply.Status switch
        {
            RoyalFocusStatus.Proposed or RoyalFocusStatus.Unchanged=>200,
            RoyalFocusStatus.StaleVersion or RoyalFocusStatus.Conflict=>409,
            _=>422
        });
    }
}
