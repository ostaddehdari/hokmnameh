using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Npgsql;
using NpgsqlTypes;

namespace Hokmnameh.Api;

public sealed record GuestIdentity(Guid AccountId, string Nickname, string AccessToken, DateTimeOffset ExpiresAt);
public sealed record Identity(Guid AccountId, string Nickname);
public sealed record AccountSession(Guid Id, Guid? DeviceId, DateTime CreatedAt,
    DateTime ExpiresAt, DateTime? LastSeenAt, bool Current);
public enum SessionRevokeResult { Unauthorized, NotFound, Revoked }
public sealed class AuthService
{
    private readonly string _connectionString;
    public AuthService(IConfiguration config)
    {
        _connectionString = config.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required");
    }
    public async Task<bool> ReadyAsync(CancellationToken ct)
    {
        try
        {
            await using var c = new NpgsqlConnection(_connectionString);
            await c.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand("SELECT 1 FROM accounts LIMIT 1", c);
            await cmd.ExecuteScalarAsync(ct);
            return true;
        }
        catch { return false; }
    }
    public Task<GuestIdentity> CreateGuestAsync(CancellationToken ct) => CreateGuestAsync(ct, true);
    public Task<GuestIdentity> CreateGuestAsync(HttpRequest request, CancellationToken ct) =>
        CreateGuestAsync(ct, true, DeviceId(request));
    internal Task<GuestIdentity> CreateGuestAccountOnlyAsync(CancellationToken ct) => CreateGuestAsync(ct, false);
    public static Guid? DeviceId(HttpRequest request)
    {
        var text = request.Headers["X-Hokm-Device-Id"].ToString();
        return text.Length == 36 && Guid.TryParse(text, out var id) && id != Guid.Empty ? id : null;
    }
    private async Task<GuestIdentity> CreateGuestAsync(CancellationToken ct, bool issueSession, Guid? deviceId = null)
    {
        await using var c = new NpgsqlConnection(_connectionString);
        await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var guest = await InsertGuestAsync(c, tx, issueSession, deviceId, ct);
        await tx.CommitAsync(ct);
        return guest;
    }

    internal async Task<GuestIdentity> InsertGuestAsync(NpgsqlConnection c, NpgsqlTransaction tx,
        bool issueSession, Guid? deviceId, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var token = issueSession ? Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_') : "";
        var nickname = "Guest-" + id.ToString("N")[..8];
        var expires = DateTimeOffset.UtcNow.AddDays(30);
        await using (var cmd = new NpgsqlCommand("INSERT INTO accounts(id,status,is_guest) VALUES (@id,'active',true)", c, tx))
        {
            cmd.Parameters.AddWithValue("id", id);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await using (var cmd = new NpgsqlCommand("INSERT INTO profiles(account_id,nickname,nickname_normalized) VALUES (@id,@n,@nn)", c, tx))
        {
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("n", nickname);
            cmd.Parameters.AddWithValue("nn", nickname.ToLowerInvariant());
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await using (var cmd = new NpgsqlCommand(
            "INSERT INTO player_profiles_v1(account_id,avatar_id) VALUES (@id,'avatar-01')", c, tx))
        {
            cmd.Parameters.AddWithValue("id", id);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        foreach (var table in new[] { "player_reputation_v1", "player_league_v1" })
        {
            await using var cmd = new NpgsqlCommand($"INSERT INTO {table}(account_id) VALUES (@id)", c, tx);
            cmd.Parameters.AddWithValue("id", id);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        if (issueSession)
        {
            await using var cmd = new NpgsqlCommand("INSERT INTO auth_sessions(account_id,token_hash,expires_at,device_id) VALUES (@id,@hash,@expires,@device)", c, tx);
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("hash", SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));
            cmd.Parameters.AddWithValue("expires", expires);
            cmd.Parameters.Add("device", NpgsqlDbType.Uuid).Value = (object?)deviceId ?? DBNull.Value;
            await cmd.ExecuteNonQueryAsync(ct);
        }
        return new GuestIdentity(id, nickname, token, expires);
    }
    public async Task<Identity?> ValidateAsync(HttpRequest request, CancellationToken ct)
    {
        var hash = TokenHash(request);
        if (hash == null) return null;
        await using var c = new NpgsqlConnection(_connectionString);
        await c.OpenAsync(ct);
        const string sql = """
          SELECT a.id, p.nickname, s.id, s.last_seen_at FROM auth_sessions s
          JOIN accounts a ON a.id=s.account_id
          JOIN profiles p ON p.account_id=a.id
          WHERE s.token_hash=@hash AND s.expires_at>now() AND s.revoked_at IS NULL
            AND a.status='active'
          """;
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("hash", hash);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var identity = new Identity(reader.GetGuid(0), reader.GetString(1));
        var sessionId = reader.GetGuid(2);
        var stale = reader.IsDBNull(3) || reader.GetDateTime(3) < DateTime.UtcNow.AddMinutes(-5);
        await reader.DisposeAsync();
        if (stale)
        {
            await using var touch = new NpgsqlCommand("""
                UPDATE auth_sessions SET last_seen_at=now() WHERE id=@id AND revoked_at IS NULL
                  AND expires_at>now()
                  AND EXISTS (SELECT 1 FROM accounts a WHERE a.id=auth_sessions.account_id AND a.status='active')
                  AND (last_seen_at IS NULL OR last_seen_at<now()-interval '5 minutes')
                """, c);
            touch.Parameters.AddWithValue("id", sessionId);
            await touch.ExecuteNonQueryAsync(ct);
        }
        return identity;
    }

    // Capture only the hashed bearer and the authenticated account, not the HTTP
    // request or raw credential. A socket must reauthorize the original session.
    internal Func<CancellationToken, Task<bool>>? BindSocketSession(HttpRequest request, Guid accountId)
    {
        var hash = TokenHash(request);
        if (hash == null || accountId == Guid.Empty) return null;
        return ct => IsSocketSessionActiveAsync(accountId, hash, ct);
    }

    private async Task<bool> IsSocketSessionActiveAsync(Guid accountId, byte[] hash, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(_connectionString);
        await c.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT EXISTS (
                SELECT 1 FROM auth_sessions s
                JOIN accounts a ON a.id=s.account_id AND a.status='active'
                WHERE s.account_id=@account AND s.token_hash=@hash
                  AND s.revoked_at IS NULL AND s.expires_at>now()
            )
            """, c);
        cmd.Parameters.AddWithValue("account", accountId);
        cmd.Parameters.AddWithValue("hash", hash);
        // Read-only revalidation; no write amplification through heartbeat frames.
        return await cmd.ExecuteScalarAsync(ct) is true;
    }

    public async Task<bool> LogoutAsync(HttpRequest request, CancellationToken ct)
    {
        var hash = TokenHash(request);
        if (hash == null) return false;
        await using var c = new NpgsqlConnection(_connectionString);
        await c.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            UPDATE auth_sessions SET revoked_at=now(),revoked_reason='user-logout'
            WHERE token_hash=@hash AND revoked_at IS NULL AND expires_at>now()
            """, c);
        cmd.Parameters.AddWithValue("hash", hash);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<IReadOnlyList<AccountSession>?> ListSessionsAsync(Guid accountId,
        HttpRequest request, CancellationToken ct)
    {
        var hash = TokenHash(request);
        if (hash == null) return null;
        await using var c = new NpgsqlConnection(_connectionString);
        await c.OpenAsync(ct);
        // Recheck the caller at this statement's snapshot, not merely at the
        // route's earlier validation (logout/rotation/expiry can intervene).
        // The valid caller is itself a visible row, so zero rows means unauthorized.
        await using var cmd = new NpgsqlCommand("""
            SELECT target.id,target.device_id,target.created_at,target.expires_at,target.last_seen_at,target.id=caller.id
            FROM auth_sessions caller
            JOIN accounts a ON a.id=caller.account_id AND a.status='active'
            JOIN auth_sessions target ON target.account_id=caller.account_id
            WHERE caller.account_id=@account AND caller.token_hash=@hash
              AND caller.revoked_at IS NULL AND caller.expires_at>now()
              AND target.revoked_at IS NULL AND target.expires_at>now()
            ORDER BY (target.id=caller.id) DESC,target.created_at DESC,target.id DESC LIMIT 100
            """, c);
        cmd.Parameters.AddWithValue("account", accountId);
        cmd.Parameters.AddWithValue("hash", hash);
        var sessions = new List<AccountSession>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            sessions.Add(new AccountSession(reader.GetGuid(0),
                reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.GetDateTime(2),
                reader.GetDateTime(3), reader.IsDBNull(4) ? null : reader.GetDateTime(4),
                reader.GetBoolean(5)));
        return sessions.Count == 0 ? null : sessions;
    }

    public async Task<SessionRevokeResult> RevokeSessionAsync(Guid accountId, Guid sessionId,
        HttpRequest request, CancellationToken ct)
    {
        var hash = TokenHash(request);
        if (hash == null) return SessionRevokeResult.Unauthorized;
        await using var c = new NpgsqlConnection(_connectionString);
        await c.OpenAsync(ct);
        // The caller authorization and ownership-constrained mutation share
        // one statement. A stale, foreign or inactive caller is never sufficient
        // authority just because an application passed a previously validated ID.
        await using var cmd = new NpgsqlCommand("""
            WITH caller AS MATERIALIZED (
                SELECT s.account_id FROM auth_sessions s
                JOIN accounts a ON a.id=s.account_id AND a.status='active'
                WHERE s.account_id=@account AND s.token_hash=@hash
                  AND s.revoked_at IS NULL AND s.expires_at>now()
            ), revoked AS (
                UPDATE auth_sessions target SET revoked_at=now(),revoked_reason='user-session-revoke'
                WHERE target.id=@session AND target.revoked_at IS NULL AND target.expires_at>now()
                  AND EXISTS (SELECT 1 FROM caller WHERE caller.account_id=target.account_id)
                RETURNING target.id
            )
            SELECT EXISTS (SELECT 1 FROM caller), EXISTS (SELECT 1 FROM revoked)
            """, c);
        cmd.Parameters.AddWithValue("session", sessionId);
        cmd.Parameters.AddWithValue("account", accountId);
        cmd.Parameters.AddWithValue("hash", hash);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct) || !reader.GetBoolean(0)) return SessionRevokeResult.Unauthorized;
        return reader.GetBoolean(1) ? SessionRevokeResult.Revoked : SessionRevokeResult.NotFound;
    }

    internal static byte[]? TokenHash(HttpRequest request)
    {
        var authorization = request.Headers.Authorization.ToString();
        if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
        var token = authorization.Substring(7).Trim();
        if (token.Length < 40 || token.Length > 256) return null;
        return SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token));
    }
}
