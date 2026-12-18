using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Hokmnameh.Api;

// A trusted host must supply committed catalog snapshots and a fail-closed review-hold
// reader. The default host has no such authority registered; the flag alone is insufficient.
internal static class RoyalShowcaseEndpoints
{
    internal sealed record UpdateRequest(long? ExpectedVersion,long? ExpectedProfileVersion,RoyalContentRevision[]? Selected);
    internal static bool MapDevelopmentRoyalShowcase(this RouteGroupBuilder api,WebApplication app)
    {
        if(!app.Environment.IsDevelopment()||!app.Configuration.GetValue<bool>("Hokm:Royal:DevelopmentShowcaseEnabled")||
            app.Services.GetService<RoyalProfileShowcaseStore>() is not { } store)return false;
        var root=api.MapGroup("/api/v1/royal/showcase").RequireRateLimiting("authenticated-command");
        root.MapGet("/own",(HttpContext http,AuthService auth,CancellationToken ct)=>Run(http,auth,ct,async actor=>
            await store.ReadOwnAsync(actor,ct) is { } view?Results.Ok(view):Results.NotFound()));
        root.MapPut("/own",(UpdateRequest body,HttpContext http,AuthService auth,CancellationToken ct)=>Run(http,auth,ct,async actor=>
        {
            if(body.ExpectedVersion is not long version||version<0||body.ExpectedProfileVersion is not long profile||profile<1||
                !RoyalShowcaseSettings.ValidSelection(body.Selected))return Results.BadRequest();
            return await store.ReplaceAsync(actor,version,profile,body.Selected,ct) is { } view?Results.Ok(view):Results.Conflict();
        }));
        root.MapDelete("/own",(HttpContext http,AuthService auth,CancellationToken ct)=>Run(http,auth,ct,async actor=>
            await store.HideAsync(actor,ct)?Results.NoContent():Results.NotFound()));
        root.MapGet("/{publicProfileId:guid}",(Guid publicProfileId,string? lang,HttpContext http,AuthService auth,CancellationToken ct)=>
            Run(http,auth,ct,async actor=>
            {
                if(lang is not (null or "fa" or "en"))return Results.BadRequest();
                return await store.ReadVisibleAsync(actor,publicProfileId,lang!="en",ct) is { } view
                    ?Results.Ok(view):Results.NotFound();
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
