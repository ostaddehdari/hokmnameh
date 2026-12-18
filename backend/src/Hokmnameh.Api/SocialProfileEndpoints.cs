using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Hokmnameh.Api;

// Explicit Development pilot only; no global search, contact import, private
// account ID, inferred geography, production publication or user messaging.
internal static class SocialProfileEndpoints
{
    internal sealed record PrivacyInput(long? ExpectedVersion,string? Visibility,bool? AllowFriendRequests,bool? AllowLeaderboard);
    internal sealed record FriendInput(long? ExpectedVersion,string? Action);
    internal static void MapDevelopmentSocialProfiles(this RouteGroupBuilder api,WebApplication app)
    {
        if(!app.Environment.IsDevelopment()||!app.Configuration.GetValue<bool>("Hokm:SocialProfiles:Enabled")||
            string.IsNullOrWhiteSpace(app.Configuration.GetConnectionString("Postgres")))return;
        var store=new SocialProfileStore(app.Configuration.GetConnectionString("Postgres")!);
        var social=api.MapGroup("/api/v1/social");
        social.MapGet("/me",(HttpContext ctx,AuthService auth,CancellationToken ct)=>WithActor(ctx,auth,ct,async actor=>
            await store.EnsureOwnSettingsAsync(actor,ct) is { } own?Results.Ok(Own(own)):Results.NotFound()))
            .RequireRateLimiting("authenticated-command");
        social.MapPut("/me/privacy",(PrivacyInput input,HttpContext ctx,AuthService auth,CancellationToken ct)=>WithActor(ctx,auth,ct,async actor=>
        {
            SocialVisibility? visibility=input.Visibility switch
            {"private"=>SocialVisibility.Private,"friends"=>SocialVisibility.FriendsOnly,"public"=>SocialVisibility.Public,_=>null};
            if(input.ExpectedVersion is not >0||visibility is null||input.AllowFriendRequests is not bool requests||
                input.AllowLeaderboard is not bool leaderboard||leaderboard&&visibility!=SocialVisibility.Public)
                return Results.BadRequest();
            if(await store.EnsureOwnSettingsAsync(actor,ct) is null)return Results.NotFound();
            var own=await store.ChangePrivacyAsync(actor,input.ExpectedVersion.Value,visibility.Value,requests,leaderboard,
                SocialRegionDisclosure.None,ct);
            return own is null?Results.Conflict():Results.Ok(Own(own));
        })).RequireRateLimiting("social-write");
        social.MapGet("/profiles/{alias:guid}",(Guid alias,HttpContext ctx,AuthService auth,CancellationToken ct)=>WithActor(ctx,auth,ct,async actor=>
            await store.ReadVisibleProfileAsync(actor,alias,ct) is { } profile?Results.Ok(profile):Results.NotFound()))
            .RequireRateLimiting("authenticated-command");
        social.MapGet("/relationships",(Guid? after,int? limit,HttpContext ctx,AuthService auth,CancellationToken ct)=>WithActor(ctx,auth,ct,async actor=>
        {
            if(limit is <1 or >100)return Results.BadRequest();
            return Results.Ok(await store.ListAliasRelationshipsAsync(actor,after??Guid.Empty,limit??50,ct));
        })).RequireRateLimiting("authenticated-command");
        social.MapGet("/relationships/{alias:guid}",(Guid alias,HttpContext ctx,AuthService auth,CancellationToken ct)=>WithActor(ctx,auth,ct,async actor=>
            await store.ReadAliasRelationshipAsync(actor,alias,ct) is { } view?Results.Ok(view):Results.NotFound()))
            .RequireRateLimiting("authenticated-command");
        social.MapPost("/relationships/{alias:guid}/action",(Guid alias,FriendInput input,HttpContext ctx,AuthService auth,CancellationToken ct)=>WithActor(ctx,auth,ct,async actor=>
        {
            SocialFriendAction? action=input.Action switch
            {
                "request"=>SocialFriendAction.Request,"accept"=>SocialFriendAction.Accept,"decline"=>SocialFriendAction.Decline,
                "cancel"=>SocialFriendAction.Cancel,"remove"=>SocialFriendAction.Remove,"block"=>SocialFriendAction.Block,
                "unblock"=>SocialFriendAction.Unblock,_=>null
            };
            if(input.ExpectedVersion is not >=0||action is null)return Results.BadRequest();
            return (await store.ApplyAliasActionAsync(actor,alias,input.ExpectedVersion.Value,action.Value,ct)) switch
            {
                SocialFriendStatus.Proposed or SocialFriendStatus.Unchanged=>Results.NoContent(),
                SocialFriendStatus.StaleVersion or SocialFriendStatus.Conflict=>Results.Conflict(),
                _=>Results.NotFound()
            };
        })).RequireRateLimiting("social-write");
    }

    private static object Own(SocialOwnSettings settings)=>new
    {
        settings.PublicProfileId,settings.Privacy.Version,
        visibility=settings.Privacy.Visibility switch {SocialVisibility.Public=>"public",SocialVisibility.FriendsOnly=>"friends",_=>"private"},
        settings.Privacy.AllowFriendRequests,settings.Privacy.AllowLeaderboard,
        regionDisclosure="none"
    };
    private static async Task<IResult> WithActor(HttpContext ctx,AuthService auth,CancellationToken ct,Func<Guid,Task<IResult>> work)
    {
        ctx.Response.Headers.CacheControl="private, no-store";
        try
        {
            var identity=await auth.ValidateAsync(ctx.Request,ct);
            return identity is null?Results.Unauthorized():await work(identity.AccountId);
        }
        catch(NpgsqlException){return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);}
    }
}
