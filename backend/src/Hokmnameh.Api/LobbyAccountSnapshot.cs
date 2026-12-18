using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Hokmnameh.Api;

// All fields describe the authenticated account. Unknown is distinct from a
// real zero; a mission counter is not inferred from XP or practice activity.
internal sealed record LobbyLuckySnapshot(bool HasCycle,int Charged,int Required,bool HasPool,string? CosmeticId,string? Kind,
    int Capacity,int Remaining,DateTimeOffset? ClosesAt,string Rule,int RewardHours);
internal sealed record LobbyAccountSnapshot(int SchemaVersion,Guid AccountId,DateTimeOffset ServerTime,
    bool HasCups,int Cups,string? LeagueId,long LeagueVersion,bool HasCoins,long Coins,
    bool HasDiamonds,long Diamonds,bool HasMissions,int Missions,
    string Nickname,string? AvatarId,long AvatarVersion,int Level,bool HasReputation,int Reputation,long ReputationVersion,LobbyLuckySnapshot Lucky,RoyalPlayerSnapshot? Royal=null);

internal sealed class LobbyAccountSnapshotStore(string cs,bool includeRoyal=false,bool royalClaimEnabled=false,RoyalProfileShowcaseStore? showcase=null,RoyalHallPlayerPilot? hall=null)
{
    internal async Task<LobbyAccountSnapshot?> ReadAsync(Guid actor,DateTimeOffset now,CancellationToken ct)
    {
        if(actor==Guid.Empty)return null;
        var season=RankedSeasonPolicy.WindowContaining(now);
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync(ct);
        // One PostgreSQL statement sees one consistent MVCC snapshot. No
        // initialization, wallet ledger append, XP, season or badge mutation.
        await using var sql=new NpgsqlCommand("""
            SELECT p.nickname,v.avatar_id,v.version,p.level,r.score,r.version,
                league.league_id,league.version,l.cups,soft.balance,hard.balance,
                cy.charged,cy.required_charges,pool.item_id,pool.kind,pool.capacity,
                pool.capacity-(SELECT count(*)::int FROM lucky_card_claims_v1 claims WHERE claims.pool_id=pool.pool_id),pool.opens_at
            FROM accounts a JOIN profiles p ON p.account_id=a.id
            LEFT JOIN player_profiles_v1 v ON v.account_id=a.id
            LEFT JOIN player_reputation_v1 r ON r.account_id=a.id
            LEFT JOIN player_league_v1 league ON league.account_id=a.id
            LEFT JOIN ranked_rating_ladders_v1 l ON l.account_id=a.id AND l.season_id=@season
            LEFT JOIN wallet_balances_v1 soft ON soft.account_id=a.id AND soft.currency=1
            LEFT JOIN wallet_balances_v1 hard ON hard.account_id=a.id AND hard.currency=2
            LEFT JOIN lucky_card_cycles_v1 cy ON cy.account_id=a.id AND cy.claimed_at IS NULL
            LEFT JOIN lucky_card_pools_v1 pool ON pool.opens_at=@day
            WHERE a.id=@actor AND a.status='active'
            """,c);
        sql.Parameters.AddWithValue("actor",actor);sql.Parameters.AddWithValue("season",season.Id);
        sql.Parameters.AddWithValue("day",new DateTimeOffset(now.UtcDateTime.Date,TimeSpan.Zero));
        await using var row=await sql.ExecuteReaderAsync(ct);
        if(!await row.ReadAsync(ct))return null;
        var result=new LobbyAccountSnapshot(1,actor,now,!row.IsDBNull(8),row.IsDBNull(8)?0:row.GetInt32(8),
            row.IsDBNull(6)?null:row.GetString(6),row.IsDBNull(7)?0:row.GetInt64(7),
            !row.IsDBNull(9),row.IsDBNull(9)?0:row.GetInt64(9),!row.IsDBNull(10),row.IsDBNull(10)?0:row.GetInt64(10),
            false,0,row.GetString(0),row.IsDBNull(1)?null:row.GetString(1),row.IsDBNull(2)?0:row.GetInt64(2),
            row.GetInt32(3),!row.IsDBNull(4),row.IsDBNull(4)?0:row.GetInt32(4),row.IsDBNull(5)?0:row.GetInt64(5),
            new(!row.IsDBNull(11),row.IsDBNull(11)?0:row.GetInt32(11),row.IsDBNull(12)?0:row.GetInt32(12),
                !row.IsDBNull(13),row.IsDBNull(13)?null:row.GetString(13),row.IsDBNull(14)?null:row.GetString(14),
                row.IsDBNull(15)?0:row.GetInt32(15),row.IsDBNull(16)?0:row.GetInt32(16),
                row.IsDBNull(17)?null:row.GetFieldValue<DateTimeOffset>(17).AddDays(1),"eligible-capacity-no-draw",24));
        await row.DisposeAsync();await c.CloseAsync();
        if(!includeRoyal)return result;
        // Royal is optional and independently gated; a failed Royal read
        // cannot fabricate zeros or take the existing lobby metrics offline.
        try
        {
            var royal=new RoyalPlayerSnapshotStore(cs,royalClaimEnabled).Read(actor,now);
            if(royal==null)return result;
            if(showcase!=null)
            {
                try{royal=royal with {Showcase=await showcase.ReadOwnAsync(actor,ct)};}
                catch(NpgsqlException){/* private status unavailable */}
                catch(InvalidOperationException){/* private status unavailable */}
            }
            if(hall!=null)
            {
                try{royal=royal with {Hall=hall.Store.ReadPlayer(actor,hall.Authority)};}
                catch(NpgsqlException){/* private Hall unavailable */}
                catch(InvalidOperationException){/* private Hall unavailable */}
            }
            return result with {Royal=royal};
        }
        catch(NpgsqlException){return result;}
        catch(InvalidOperationException){return result;}
    }
}

internal static class LobbyAccountSnapshotEndpoints
{
    internal static void MapDevelopmentLobbySnapshot(this RouteGroupBuilder api,WebApplication app)
    {
        if(!app.Environment.IsDevelopment()||!app.Configuration.GetValue<bool>("Hokm:LobbySnapshot:Enabled")||
            app.Configuration.GetConnectionString("Postgres") is not {Length:>0} db)return;
        var connection=new NpgsqlConnectionStringBuilder(db){Timeout=4,CommandTimeout=5,MaxPoolSize=8,
            ApplicationName="hokm-lobby-snapshot-development"}.ConnectionString;
        var store=new LobbyAccountSnapshotStore(connection,app.Configuration.GetValue<bool>("Hokm:Royal:DevelopmentFocusEnabled"),RoyalPlayerEndpoints.ClaimEnabled(app),
            app.Configuration.GetValue<bool>("Hokm:Royal:DevelopmentShowcaseEnabled")?app.Services.GetService<RoyalProfileShowcaseStore>():null,RoyalHallPlayerEndpoints.Resolve(app));
        var clock=app.Services.GetService<TimeProvider>()??TimeProvider.System;
        api.MapGet("/api/v1/lobby/me",async (HttpContext http,AuthService auth,CancellationToken ct)=>
        {
            http.Response.Headers.CacheControl="private, no-store";
            try
            {
                var who=await auth.ValidateAsync(http.Request,ct);
                if(who==null)return (IResult)Results.Unauthorized();
                var snapshot=await store.ReadAsync(who.AccountId,clock.GetUtcNow().ToUniversalTime(),ct);
                return snapshot==null?(IResult)Results.NotFound():Results.Ok(snapshot);
            }
            catch(NpgsqlException){return Results.StatusCode(503);}
        }).RequireRateLimiting("authenticated-command");
    }
}
