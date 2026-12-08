using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Npgsql;
using NpgsqlTypes;

namespace Hokmnameh.Api;

// Public player OTP: CSPRNG code, server-keyed digest, database attempt/cooldown
// limits and one-time consumption. The Development fixed-code path is separate.
public sealed class PhoneOtpAuth(AuthService accounts, AdminSettingsStore settings,
    IpPanelPatternSender sender, IConfiguration config)
{
    private readonly string _connectionString = config.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("PostgreSQL required");
    private readonly byte[] _macKey = DeriveKey(config["Hokm:AuditKeyBase64"]);

    private static byte[] DeriveKey(string? base64)
    {
        byte[] audit;
        try { audit = Convert.FromBase64String(base64 ?? ""); }
        catch (FormatException) { throw new InvalidOperationException("OTP signing key is unavailable"); }
        if (audit.Length != 32) throw new InvalidOperationException("OTP signing key is unavailable");
        return HMACSHA256.HashData(audit, Encoding.UTF8.GetBytes("hokm-player-otp-v1"));
    }
    private byte[] Mac(Guid challenge, string phone, string code) =>
        HMACSHA256.HashData(_macKey, Encoding.UTF8.GetBytes($"{challenge:N}|{phone}|{code}"));

    public async Task<DevPhoneChallenge> RequestAsync(string input, Guid? guestId, CancellationToken ct)
    {
        var phone = DevPhoneAuth.Normalize(input);
        var provider = await settings.ProviderAsync(ct)
            ?? throw new DevPhoneException("sms_not_configured", 503);
        await using var c = new NpgsqlConnection(_connectionString);
        await c.OpenAsync(ct);

        // The lock serializes requests for the same phone, including requests from
        // distinct IPs or API instances. No plaintext code is stored in PostgreSQL.
        await using var tx = await c.BeginTransactionAsync(ct);
        await using (var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtext(@phone))", c, tx))
        {
            gate.Parameters.AddWithValue("phone", phone);
            await gate.ExecuteNonQueryAsync(ct);
        }
        await using (var quota = new NpgsqlCommand("""
            SELECT count(*) FILTER (WHERE created_at>now()-interval '1 hour'),
                   count(*) FILTER (WHERE created_at>now()-interval '24 hours'),
                   max(created_at)
            FROM phone_challenges_v1 WHERE phone_e164=@phone AND purpose='otp-login'
              AND created_at>now()-interval '24 hours'
            """, c, tx))
        {
            quota.Parameters.AddWithValue("phone", phone);
            await using var reader = await quota.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            if (reader.GetInt64(0) >= 5 || reader.GetInt64(1) >= 20 ||
                (!reader.IsDBNull(2) && reader.GetDateTime(2) > DateTime.UtcNow.AddSeconds(-60)))
                throw new DevPhoneException("sms_rate_limited", 429);
        }
        Guid accountId;
        await using (var lookup = new NpgsqlCommand(
            "SELECT id FROM accounts WHERE phone_e164=@phone AND phone_verified_at IS NOT NULL AND status='active'", c, tx))
        {
            lookup.Parameters.AddWithValue("phone", phone);
            accountId = await lookup.ExecuteScalarAsync(ct) is Guid id ? id : Guid.Empty;
        }
        if (accountId != Guid.Empty && guestId.HasValue && guestId.Value != accountId)
            throw new DevPhoneException("phone_belongs_to_another_account", 409);
        if (accountId == Guid.Empty && guestId.HasValue)
        {
            await using var lookup = new NpgsqlCommand(
                "SELECT id FROM accounts WHERE id=@id AND status='active' AND (phone_e164 IS NULL OR phone_e164=@phone)", c, tx);
            lookup.Parameters.AddWithValue("id", guestId.Value);
            lookup.Parameters.AddWithValue("phone", phone);
            accountId = await lookup.ExecuteScalarAsync(ct) is Guid id ? id : Guid.Empty;
            if (accountId == Guid.Empty) throw new DevPhoneException("guest_not_eligible", 409);
        }
        if (accountId == Guid.Empty)
        {
            // Reuse an unverified identity for bounded retries; only a valid OTP
            // can bind the phone. First request creates a guest with its own profile.
            await using var lookup = new NpgsqlCommand("""
                SELECT c.account_id FROM phone_challenges_v1 c JOIN accounts a ON a.id=c.account_id
                WHERE c.phone_e164=@phone AND c.purpose='otp-login' AND a.status='active'
                  AND a.phone_verified_at IS NULL
                ORDER BY c.created_at DESC LIMIT 1
                """, c, tx);
            lookup.Parameters.AddWithValue("phone", phone);
            accountId = await lookup.ExecuteScalarAsync(ct) is Guid id ? id : Guid.Empty;
        }
        if (accountId == Guid.Empty)
        {
            // AuthService opens a separate connection; create before the challenge
            // transaction only after the per-phone quota was checked.
            accountId = (await accounts.CreateGuestAccountOnlyAsync(ct)).AccountId;
        }
        var challenge = Guid.NewGuid();
        var code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
        var expires = DateTimeOffset.UtcNow.AddMinutes(5);
        await using (var invalidate = new NpgsqlCommand("""
            UPDATE phone_challenges_v1 SET invalidated_at=now()
            WHERE phone_e164=@phone AND purpose='otp-login'
              AND consumed_at IS NULL AND invalidated_at IS NULL
            """, c, tx))
        {
            invalidate.Parameters.AddWithValue("phone", phone);
            await invalidate.ExecuteNonQueryAsync(ct);
        }
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO phone_challenges_v1(id,account_id,phone_e164,purpose,code_mac,expires_at)
            VALUES (@id,@account,@phone,'otp-login',@mac,@expires)
            """, c, tx))
        {
            insert.Parameters.AddWithValue("id", challenge);
            insert.Parameters.AddWithValue("account", accountId);
            insert.Parameters.AddWithValue("phone", phone);
            insert.Parameters.AddWithValue("mac", Mac(challenge, phone, code));
            insert.Parameters.AddWithValue("expires", expires);
            await insert.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        try { await sender.SendToAsync(provider, phone, code, ct); }
        catch (Exception e) when (e is HttpRequestException or InvalidOperationException or ArgumentException ||
            (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            await using var fail = new NpgsqlCommand(
                "UPDATE phone_challenges_v1 SET invalidated_at=now() WHERE id=@id AND consumed_at IS NULL", c);
            fail.Parameters.AddWithValue("id", challenge);
            await fail.ExecuteNonQueryAsync(CancellationToken.None);
            throw new DevPhoneException("sms_delivery_unavailable", 503);
        }
        return new DevPhoneChallenge(challenge, phone, expires);
    }

    public Task<GuestIdentity> VerifyAsync(DevPhoneVerify request, CancellationToken ct) =>
        VerifyAsync(request, null, ct);

    public async Task<GuestIdentity> VerifyAsync(DevPhoneVerify request, Guid? deviceId, CancellationToken ct)
    {
        var phone = DevPhoneAuth.Normalize(request.Phone);
        if (!Regex.IsMatch(request.Code ?? "", @"^[0-9]{6}$"))
            throw new DevPhoneException("invalid_code", 400);
        await using var c = new NpgsqlConnection(_connectionString);
        await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        Guid accountId;
        byte[] mac;
        short attempts;
        await using (var read = new NpgsqlCommand("""
            SELECT account_id,code_mac,attempts FROM phone_challenges_v1
            WHERE id=@id AND phone_e164=@phone AND purpose='otp-login'
              AND consumed_at IS NULL AND invalidated_at IS NULL AND expires_at>now()
            FOR UPDATE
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
        // Serialize the account's transition independently of the per-challenge
        // lock. A concurrent verified login must observe the committed account
        // state and must not revoke the already-upgraded account's sessions.
        bool wasGuest;
        await using (var prior = new NpgsqlCommand("""
            SELECT is_guest FROM accounts
            WHERE id=@account AND status='active' AND (phone_e164 IS NULL OR phone_e164=@phone)
            FOR UPDATE
            """, c, tx))
        {
            prior.Parameters.AddWithValue("account", accountId);
            prior.Parameters.AddWithValue("phone", phone);
            if (await prior.ExecuteScalarAsync(ct) is not bool guest)
                throw new DevPhoneException("account_not_eligible", 409);
            wasGuest = guest;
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
        // Identity verification is not a profile edit. Preserve the player's
        // independent nickname, normalized value and version, including for
        // a newly created Guest-* profile; do not copy the phone to the HUD.
        string nickname;
        await using (var profile = new NpgsqlCommand(
            "SELECT nickname FROM profiles WHERE account_id=@account", c, tx))
        {
            profile.Parameters.AddWithValue("account", accountId);
            nickname = await profile.ExecuteScalarAsync(ct) as string
                ?? throw new DevPhoneException("profile_missing", 409);
        }
        // The old guest bearers authenticated a phone-unverified identity.
        // Revoke these active sessions only on the guest-to-permanent boundary,
        // before issuing the new 256-bit bearer in this same transaction.
        // Do not invalidate another device's verified session on ordinary login.
        if (wasGuest)
        {
            await using var revoke = new NpgsqlCommand("""
                UPDATE auth_sessions SET revoked_at=now(),revoked_reason='phone-upgrade'
                WHERE account_id=@account AND revoked_at IS NULL AND expires_at>now()
                """, c, tx);
            revoke.Parameters.AddWithValue("account", accountId);
            await revoke.ExecuteNonQueryAsync(ct);
        }
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=')
            .Replace('+', '-').Replace('/', '_');
        var expires = DateTimeOffset.UtcNow.AddDays(30);
        await using (var session = new NpgsqlCommand(
            "INSERT INTO auth_sessions(account_id,token_hash,expires_at,device_id) VALUES (@account,@hash,@expires,@device)", c, tx))
        {
            session.Parameters.AddWithValue("account", accountId);
            session.Parameters.AddWithValue("hash", SHA256.HashData(Encoding.UTF8.GetBytes(token)));
            session.Parameters.AddWithValue("expires", expires);
            session.Parameters.Add("device", NpgsqlDbType.Uuid).Value = (object?)deviceId ?? DBNull.Value;
            await session.ExecuteNonQueryAsync(ct);
        }
        await using (var consume = new NpgsqlCommand(
            "UPDATE phone_challenges_v1 SET consumed_at=now() WHERE id=@id", c, tx))
        {
            consume.Parameters.AddWithValue("id", request.ChallengeId);
            await consume.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return new GuestIdentity(accountId, nickname, token, expires);
    }
}
