using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Hokmnameh.Api;

public sealed record DevPhoneRequest(string Phone);
public sealed record DevPhoneVerify(Guid ChallengeId, string Phone, string Code);
public sealed record DevPhoneChallenge(Guid ChallengeId, string Phone, DateTimeOffset ExpiresAt);

public sealed class DevPhoneException(string code, int status) : Exception(code)
{
    public string Code { get; } = code;
    public int Status { get; } = status;
}

public interface IPhoneVerificationSender
{
    Task SendAsync(string phone, string code, CancellationToken ct);
}

// Explicit placeholder: this implementation never contacts a messaging provider.
public sealed class DisabledPhoneVerificationSender : IPhoneVerificationSender
{
    public Task SendAsync(string phone, string code, CancellationToken ct) => Task.CompletedTask;
}

// Registered only in Development when the local-only fake login flag is enabled.
public sealed class DevPhoneAuth(AuthService accounts, IConfiguration config, IPhoneVerificationSender sender)
{
    private const string DevelopmentCode = "12345";
    private readonly string _connectionString = config.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("PostgreSQL required");

    public static bool IsEnabled(string environment, bool optedIn) =>
        optedIn && string.Equals(environment, "Development", StringComparison.Ordinal);

    public static string Normalize(string input)
    {
        var phone = input?.Trim() ?? "";
        if (Regex.IsMatch(phone, @"^09[0-9]{9}$", RegexOptions.CultureInvariant))
            phone = "+98" + phone[1..];
        else if (Regex.IsMatch(phone, @"^98[0-9]{10}$", RegexOptions.CultureInvariant))
            phone = "+" + phone;
        if (!Regex.IsMatch(phone, @"^\+[1-9][0-9]{7,14}$", RegexOptions.CultureInvariant))
            throw new DevPhoneException("invalid_phone", 400);
        return phone;
    }

    private static byte[] Mac(Guid challenge, string phone, string code) =>
        SHA256.HashData(Encoding.UTF8.GetBytes($"{challenge:N}|{phone}|{code}"));

    public async Task<DevPhoneChallenge> RequestAsync(string input, Guid? guestId, CancellationToken ct)
    {
        var phone = Normalize(input);
        await using var c = new NpgsqlConnection(_connectionString);
        await c.OpenAsync(ct);
        Guid accountId;
        await using (var lookup = new NpgsqlCommand(
            "SELECT id FROM accounts WHERE phone_e164=@phone AND phone_verified_at IS NOT NULL AND status='active'", c))
        {
            lookup.Parameters.AddWithValue("phone", phone);
            var existing = await lookup.ExecuteScalarAsync(ct);
            accountId = existing is Guid id ? id : Guid.Empty;
        }
        // Never discard an existing guest's progress by silently switching to another account.
        if (accountId != Guid.Empty && guestId.HasValue && guestId.Value != accountId)
            throw new DevPhoneException("phone_belongs_to_another_account", 409);
        if (accountId == Guid.Empty && guestId.HasValue)
        {
            await using var lookup = new NpgsqlCommand(
                "SELECT id FROM accounts WHERE id=@id AND status='active' AND (phone_e164 IS NULL OR phone_e164=@phone)", c);
            lookup.Parameters.AddWithValue("id", guestId.Value);
            lookup.Parameters.AddWithValue("phone", phone);
            accountId = await lookup.ExecuteScalarAsync(ct) is Guid id ? id : Guid.Empty;
            if (accountId == Guid.Empty) throw new DevPhoneException("guest_not_eligible", 409);
        }
        if (accountId == Guid.Empty)
            accountId = (await accounts.CreateGuestAccountOnlyAsync(ct)).AccountId;

        var challengeId = Guid.NewGuid();
        var expires = DateTimeOffset.UtcNow.AddMinutes(5);
        await using var tx = await c.BeginTransactionAsync(ct);
        await using (var invalidate = new NpgsqlCommand(
            """
            UPDATE phone_challenges_v1 SET invalidated_at=now()
            WHERE phone_e164=@phone AND purpose IN ('login','upgrade')
              AND consumed_at IS NULL AND invalidated_at IS NULL
            """, c, tx))
        {
            invalidate.Parameters.AddWithValue("phone", phone);
            await invalidate.ExecuteNonQueryAsync(ct);
        }
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO phone_challenges_v1(id,account_id,phone_e164,purpose,code_mac,expires_at)
            VALUES (@id,@account,@phone,'login',@mac,@expires)
            """, c, tx))
        {
            insert.Parameters.AddWithValue("id", challengeId);
            insert.Parameters.AddWithValue("account", accountId);
            insert.Parameters.AddWithValue("phone", phone);
            insert.Parameters.AddWithValue("mac", Mac(challengeId, phone, DevelopmentCode));
            insert.Parameters.AddWithValue("expires", expires);
            await insert.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        await sender.SendAsync(phone, DevelopmentCode, ct); // Disabled sender; never transmits.
        return new DevPhoneChallenge(challengeId, phone, expires);
    }

    public async Task<GuestIdentity> VerifyAsync(DevPhoneVerify request, CancellationToken ct)
    {
        var phone = Normalize(request.Phone);
        await using var c = new NpgsqlConnection(_connectionString);
        await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        Guid accountId;
        byte[] mac;
        short attempts;
        await using (var read = new NpgsqlCommand("""
            SELECT account_id, code_mac, attempts FROM phone_challenges_v1
            WHERE id=@id AND phone_e164=@phone AND purpose IN ('login','upgrade')
              AND consumed_at IS NULL AND invalidated_at IS NULL
              AND expires_at>now() FOR UPDATE
            """, c, tx))
        {
            read.Parameters.AddWithValue("id", request.ChallengeId);
            read.Parameters.AddWithValue("phone", phone);
            await using var reader = await read.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) throw new DevPhoneException("invalid_challenge", 400);
            accountId = reader.GetGuid(0);
            mac = reader.GetFieldValue<byte[]>(1);
            attempts = reader.GetInt16(2);
        }
        if (attempts >= 5) throw new DevPhoneException("invalid_challenge", 400);
        if (!CryptographicOperations.FixedTimeEquals(mac, Mac(request.ChallengeId, phone, request.Code ?? "")))
        {
            await using var fail = new NpgsqlCommand(
                "UPDATE phone_challenges_v1 SET attempts=attempts+1 WHERE id=@id", c, tx);
            fail.Parameters.AddWithValue("id", request.ChallengeId);
            await fail.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            throw new DevPhoneException("invalid_code", 400);
        }
        await using (var update = new NpgsqlCommand("""
            UPDATE accounts SET phone_e164=@phone,phone_verified_at=now(),is_guest=false
            WHERE id=@account AND status='active' AND (phone_e164 IS NULL OR phone_e164=@phone)
            """, c, tx))
        {
            update.Parameters.AddWithValue("phone", phone);
            update.Parameters.AddWithValue("account", accountId);
            if (await update.ExecuteNonQueryAsync(ct) != 1)
                throw new DevPhoneException("account_not_eligible", 409);
        }
        await using (var profile = new NpgsqlCommand(
            "UPDATE profiles SET nickname=@phone,nickname_normalized=@phone,nickname_version=nickname_version+1 WHERE account_id=@account", c, tx))
        {
            profile.Parameters.AddWithValue("phone", phone);
            profile.Parameters.AddWithValue("account", accountId);
            if (await profile.ExecuteNonQueryAsync(ct) != 1)
                throw new DevPhoneException("profile_missing", 409);
        }
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=')
            .Replace('+', '-').Replace('/', '_');
        var expires = DateTimeOffset.UtcNow.AddDays(30);
        await using (var session = new NpgsqlCommand(
            "INSERT INTO auth_sessions(account_id,token_hash,expires_at) VALUES (@account,@hash,@expires)", c, tx))
        {
            session.Parameters.AddWithValue("account", accountId);
            session.Parameters.AddWithValue("hash", SHA256.HashData(Encoding.UTF8.GetBytes(token)));
            session.Parameters.AddWithValue("expires", expires);
            await session.ExecuteNonQueryAsync(ct);
        }
        await using (var consume = new NpgsqlCommand(
            "UPDATE phone_challenges_v1 SET consumed_at=now() WHERE id=@id", c, tx))
        {
            consume.Parameters.AddWithValue("id", request.ChallengeId);
            await consume.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return new GuestIdentity(accountId, phone, token, expires);
    }
}
