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
        var id = Guid.NewGuid();
        var token = issueSession ? Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_') : "";
        var nickname = "Guest-" + id.ToString("N")[..8];
        var expires = DateTimeOffset.UtcNow.AddDays(30);
        await using var c = new NpgsqlConnection(_connectionString);
        await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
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
        await tx.CommitAsync(ct);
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
                  AND (last_seen_at IS NULL OR last_seen_at<now()-interval '5 minutes')
                """, c);
            touch.Parameters.AddWithValue("id", sessionId);
            await touch.ExecuteNonQueryAsync(ct);
        }
        return identity;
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

    public async Task<IReadOnlyList<AccountSession>> ListSessionsAsync(Guid accountId,
        HttpRequest request, CancellationToken ct)
    {
        var hash = TokenHash(request) ?? throw new InvalidOperationException("Bearer required");
        await using var c = new NpgsqlConnection(_connectionString);
        await c.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT id,device_id,created_at,expires_at,last_seen_at,token_hash=@hash
            FROM auth_sessions
            WHERE account_id=@account AND revoked_at IS NULL AND expires_at>now()
            ORDER BY (token_hash=@hash) DESC,created_at DESC,id DESC LIMIT 100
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
        return sessions;
    }

    public async Task<bool> RevokeSessionAsync(Guid accountId, Guid sessionId, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(_connectionString);
        await c.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            UPDATE auth_sessions SET revoked_at=now(),revoked_reason='user-session-revoke'
            WHERE id=@session AND account_id=@account AND revoked_at IS NULL AND expires_at>now()
            """, c);
        cmd.Parameters.AddWithValue("session", sessionId);
        cmd.Parameters.AddWithValue("account", accountId);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    private static byte[]? TokenHash(HttpRequest request)
    {
        var authorization = request.Headers.Authorization.ToString();
        if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
        var token = authorization.Substring(7).Trim();
        if (token.Length < 40 || token.Length > 256) return null;
        return SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token));
    }
}
