using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Hokmnameh.Api;

// Independent Development pilot. No arbitrary name, private account ID, points,
// season-close command, paid entitlement, public search or production exposure.
internal static class SocialClubEndpoints
{
    internal sealed record ConsentInput(bool? Enabled);
    internal sealed record ActionInput(long? ExpectedVersion,string? Action,Guid? PublicProfileId,Guid? InvitationId);
    internal static void MapDevelopmentSocialClubs(this RouteGroupBuilder api,WebApplication app)
    {
        if(!app.Environment.IsDevelopment()||!app.Configuration.GetValue<bool>("Hokm:SocialClubs:Enabled")||
            !app.Configuration.GetValue<bool>("Hokm:SocialProfiles:Enabled")||
            string.IsNullOrWhiteSpace(app.Configuration.GetConnectionString("Postgres")))return;
        var cs=app.Configuration.GetConnectionString("Postgres")!;
        var store=new SocialClubStore(cs);var profiles=new SocialProfileStore(cs);var group=api.MapGroup("/api/v1/social/clubs");
        group.MapGet("/consent",(HttpContext ctx,AuthService auth,CancellationToken ct)=>WithActor(ctx,auth,ct,async actor=>
            await store.SetPilotConsentAsync(actor,null,ct) is bool enabled?Results.Ok(new{known=true,enabled}):Results.NotFound()))
            .RequireRateLimiting("authenticated-command");
        group.MapPut("/consent",(ConsentInput input,HttpContext ctx,AuthService auth,CancellationToken ct)=>WithActor(ctx,auth,ct,async actor=>
        {
            if(input.Enabled is not bool enable)return Results.BadRequest();
            if(enable&&await profiles.EnsureOwnSettingsAsync(actor,ct) is null)return Results.NotFound();
            return await store.SetPilotConsentAsync(actor,enable,ct) is bool enabled?Results.Ok(new{known=true,enabled}):Results.NotFound();
        })).RequireRateLimiting("social-write");
        group.MapGet("",(Guid? after,int? limit,HttpContext ctx,AuthService auth,CancellationToken ct)=>WithActor(ctx,auth,ct,async actor=>
        {
            if(limit is <1 or >50)return Results.BadRequest();
            return Results.Ok(await store.ListPilotAsync(actor,after??Guid.Empty,limit??25,ct));
        })).RequireRateLimiting("authenticated-command");
        group.MapPost("",(HttpContext ctx,AuthService auth,CancellationToken ct)=>WithActor(ctx,auth,ct,async actor=>
        {
            var id=Guid.NewGuid();var name="Pilot Club "+id.ToString("N")[..8];
            var created=await store.CreateAsync(actor,id,name,true,ct,developmentPilot:true);
            return created is null?Results.Conflict():Results.Created("/api/v1/social/clubs/"+id,new{clubId=id,name,version=created.Club.Version,role="leader"});
        })).RequireRateLimiting("social-write");
        group.MapGet("/{club:guid}",(Guid club,HttpContext ctx,AuthService auth,CancellationToken ct)=>WithActor(ctx,auth,ct,async actor=>
            await store.ReadPilotAsync(actor,club,ct) is { } view?Results.Ok(view):Results.NotFound()))
            .RequireRateLimiting("authenticated-command");
        group.MapPost("/{club:guid}/action",(Guid club,ActionInput input,HttpContext ctx,AuthService auth,CancellationToken ct)=>WithActor(ctx,auth,ct,async actor=>
        {
            SocialClubAction? action=input.Action switch
            {
                "invite"=>SocialClubAction.Invite,"accept"=>SocialClubAction.Accept,"decline"=>SocialClubAction.Decline,
                "revoke"=>SocialClubAction.RevokeInvite,"remove"=>SocialClubAction.Remove,"transfer"=>SocialClubAction.Transfer,
                "leave"=>SocialClubAction.Leave,_=>null
            };
            if(input.ExpectedVersion is not >0||action is null)return Results.BadRequest();
            bool byAlias=action is SocialClubAction.Invite or SocialClubAction.RevokeInvite or SocialClubAction.Remove or SocialClubAction.Transfer;
            bool byInvitation=action is SocialClubAction.Accept or SocialClubAction.Decline or SocialClubAction.RevokeInvite;
            if(byAlias!=(input.PublicProfileId is Guid alias&&alias!=Guid.Empty)||
                byInvitation!=(input.InvitationId is Guid invite&&invite!=Guid.Empty))return Results.BadRequest();
            Guid invitation=action==SocialClubAction.Invite?Guid.NewGuid():input.InvitationId??Guid.Empty;
            DateTimeOffset? expiry=action==SocialClubAction.Invite?DateTimeOffset.UtcNow.AddHours(24):null;
            var changed=await store.ApplyAsync(club,actor,input.ExpectedVersion.Value,action.Value,Guid.Empty,invitation,expiry,
                true,ct,developmentPilot:true,requiredAlias:byAlias?input.PublicProfileId:null);
            // Do not distinguish stale/hidden/missing/not allowed for mutation.
            return changed is null?Results.NotFound():Results.Ok(new{clubId=club,version=changed.Club.Version});
        })).RequireRateLimiting("social-write");
    }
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

