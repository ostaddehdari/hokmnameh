using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Hokmnameh.Api;

internal sealed record SocialBoardSnapshot(Guid Viewer,RankedSeasonWindow Season,SocialLeaderboardFilter Filter,
    bool Complete,DateTimeOffset ObservedAt,IReadOnlyCollection<SocialLeaderboardCandidate> Candidates);
// Trusted server-side consent directory and adjudicated statistics reader.
// The viewer's region must derive from explicit consent, never IP, device or
// client-supplied region. No default authority/production enrollment.
internal interface ISocialBoardAuthority
{
    Task<SocialBoardSnapshot?> ReadAsync(Guid viewer,RankedSeasonWindow season,SocialLeaderboardScope scope,CancellationToken ct);
}
internal static class SocialLeaderboardEndpoints
{
    internal static void MapDevelopmentSocialLeaderboard(this RouteGroupBuilder api,WebApplication app)
    {
        if(!app.Environment.IsDevelopment()||!app.Configuration.GetValue<bool>("Hokm:SocialProfiles:Enabled")||
            !app.Configuration.GetValue<bool>("Hokm:SocialLeaderboard:Enabled")||
            app.Services.GetService<ISocialBoardAuthority>() is not { } authority)return;
        var clock=app.Services.GetService<TimeProvider>()??TimeProvider.System;
        api.MapGet("/api/v1/social/leaderboard",(string? scope,string? metric,HttpContext ctx,AuthService auth,CancellationToken ct)=>
            Read(scope,metric,ctx,auth,authority,clock,ct)).RequireRateLimiting("authenticated-command");
    }
    private static async Task<IResult> Read(string? scope,string? metric,HttpContext ctx,AuthService auth,
        ISocialBoardAuthority authority,TimeProvider clock,CancellationToken ct)
    {
        ctx.Response.Headers.CacheControl="private, no-store";
        try
        {
            var who=await auth.ValidateAsync(ctx.Request,ct);if(who==null)return Results.Unauthorized();
            SocialLeaderboardScope? level=scope switch{"country"=>SocialLeaderboardScope.Country,"province"=>SocialLeaderboardScope.Province,
                "city"=>SocialLeaderboardScope.City,_=>null};
            SocialLeaderboardMetric? score=metric switch{"cups"=>SocialLeaderboardMetric.Cups,"wins"=>SocialLeaderboardMetric.Wins,
                "winRate"=>SocialLeaderboardMetric.WinRate,_=>null};
            if(level==null||score==null)return Results.BadRequest();
            var now=clock.GetUtcNow();var season=RankedSeasonPolicy.WindowContaining(now);
            var board=await authority.ReadAsync(who.AccountId,season,level.Value,ct);
            if(board==null)return Results.NotFound();
            now=clock.GetUtcNow();if(RankedSeasonPolicy.WindowContaining(now)!=season)return Results.StatusCode(503);
            if(board.Viewer!=who.AccountId||!board.Complete||board.Season!=season||board.Filter?.Scope!=level||
                board.ObservedAt.Offset!=TimeSpan.Zero||board.ObservedAt>now||now-board.ObservedAt>TimeSpan.FromSeconds(30)||
                board.Candidates==null||board.Candidates.Count>10000)return Results.StatusCode(503);
            var rows=SocialLeaderboard.Project(who.AccountId,season,board.Filter,score.Value,board.Candidates);
            if(rows==null)return Results.StatusCode(503);
            // Rank the complete authorized scope before bounding the response.
            int validForMs=(int)Math.Floor((TimeSpan.FromSeconds(30)-(clock.GetUtcNow()-board.ObservedAt)).TotalMilliseconds);
            if(validForMs<=0||validForMs>30000)return Results.StatusCode(503);
            return Results.Ok(new{schemaVersion=1,seasonId=season.Id,scope,metric,total=rows.Count,validForMs,
                truncated=rows.Count>100,rows=rows.Take(100).Select(row=>new{row.Rank,row.PublicProfileId,row.Nickname,row.AvatarId,
                    row.Cups,row.Played,row.Wins,hasMetrics=true,hasWinPercent=row.WinPercent.HasValue,displayWinPercent=row.WinPercent??0m,row.WinPercent}).ToArray()});
        }
        catch(NpgsqlException){return Results.StatusCode(503);}
        catch(InvalidOperationException){return Results.StatusCode(503);}
    }
}

