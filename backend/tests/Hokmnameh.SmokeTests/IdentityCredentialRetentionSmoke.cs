using System.Security.Cryptography;
using Hokmnameh.Api;
using Microsoft.Extensions.Configuration;
using Npgsql;

internal static class IdentityCredentialRetentionSmoke
{
    internal static async Task RunAsync(string database)
    {
        var connection = new NpgsqlConnectionStringBuilder(database);
        // The production prune command affects a whole database; exercise it only
        // on the exclusive, disposable PostgreSQL service created by backend CI.
        if (connection.Host != "127.0.0.1" || connection.Port != 15432 ||
            connection.Database != "hokmnameh_ci" || connection.Username != "hokm_ci")
            throw new InvalidOperationException("Retention smoke requires the disposable CI database.");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["ConnectionStrings:Postgres"] = database
        }).Build();
        var guest = await new AuthService(config).CreateGuestAsync(CancellationToken.None);
        await using var db = new NpgsqlConnection(database);
        await db.OpenAsync();
        var ages = new[] { 26, 2, -2, -2 };
        var sessionIds = new Guid[ages.Length];
        var challengeIds = new Guid[ages.Length];
        for (var i = 0; i < ages.Length; i++)
        {
            sessionIds[i] = Guid.NewGuid();
            challengeIds[i] = Guid.NewGuid();
            await using var fixture = new NpgsqlCommand("""
                INSERT INTO auth_sessions(id,account_id,token_hash,device_id,created_at,expires_at,revoked_at)
                VALUES (@sid,@account,@hash,@device,now()-interval '48 hours',
                    now()-(@age * interval '1 hour'),CASE WHEN @revoked THEN now() ELSE NULL END);
                INSERT INTO phone_challenges_v1(id,account_id,phone_e164,purpose,code_mac,created_at,expires_at)
                VALUES (@cid,@account,'+12025550126','otp-login',@mac,
                    now()-interval '48 hours',now()-(@age * interval '1 hour'));
                """, db);
            fixture.Parameters.AddWithValue("sid",sessionIds[i]);
            fixture.Parameters.AddWithValue("cid",challengeIds[i]);
            fixture.Parameters.AddWithValue("account",guest.AccountId);
            fixture.Parameters.AddWithValue("hash",RandomNumberGenerator.GetBytes(32));
            fixture.Parameters.AddWithValue("mac",RandomNumberGenerator.GetBytes(32));
            fixture.Parameters.AddWithValue("device",Guid.NewGuid());
            fixture.Parameters.AddWithValue("age",ages[i]);
            fixture.Parameters.AddWithValue("revoked",i == 3);
            Require(await fixture.ExecuteNonQueryAsync() == 2,"retention fixture creates credentials");
        }
        await using (var consent = new NpgsqlCommand("""
            INSERT INTO account_consents_v1(account_id,policy_id,policy_version,accepted_at)
            VALUES (@account,'ci-retention','v1',now())
            """,db))
        {
            consent.Parameters.AddWithValue("account",guest.AccountId);
            Require(await consent.ExecuteNonQueryAsync() == 1,"retention fixture creates consent");
        }
        for (var attempt = 0; attempt < 2; attempt++)
        {
            Require(await IdentityCredentialRetention.RunAsync(["--prune-identity-credentials"],config) == 0,
                "retention production command succeeds");
            await using var verify = new NpgsqlCommand("""
                SELECT ARRAY(SELECT id FROM auth_sessions WHERE id=ANY(@sessions) ORDER BY id),
                       ARRAY(SELECT id FROM phone_challenges_v1 WHERE id=ANY(@challenges) ORDER BY id),
                       EXISTS(SELECT 1 FROM accounts WHERE id=@account),
                       EXISTS(SELECT 1 FROM account_consents_v1 WHERE account_id=@account AND policy_id='ci-retention'),
                       EXISTS(SELECT 1 FROM auth_sessions WHERE id=@revoked AND revoked_at IS NOT NULL)
                """,db);
            verify.Parameters.AddWithValue("sessions",sessionIds);
            verify.Parameters.AddWithValue("challenges",challengeIds);
            verify.Parameters.AddWithValue("account",guest.AccountId);
            verify.Parameters.AddWithValue("revoked",sessionIds[3]);
            await using var result = await verify.ExecuteReaderAsync();
            Require(await result.ReadAsync() &&
                result.GetFieldValue<Guid[]>(0).ToHashSet().SetEquals(sessionIds.Skip(1)) &&
                result.GetFieldValue<Guid[]>(1).ToHashSet().SetEquals(challengeIds.Skip(1)) &&
                result.GetBoolean(2) && result.GetBoolean(3) && result.GetBoolean(4),
                "retention removes only old expired credentials and preserves quota history, active/revoked sessions, account and consent");
        }
        Console.WriteLine("PASS: S03-W01-T02 credential retention is idempotent on disposable PostgreSQL");
        // Concurrency and FK deletion are tested only in this disposable database,
        // on identities created above/below, never via a live account-erasure job.
        var auth = new AuthService(config);
        var rival = await auth.CreateGuestAsync(CancellationToken.None);
        await using var contender = new NpgsqlConnection(database);
        await contender.OpenAsync();
        await using var winnerTx = await db.BeginTransactionAsync();
        await using var winner = new NpgsqlCommand("""
            UPDATE accounts SET phone_e164='+12025550129',phone_verified_at=now(),is_guest=false
            WHERE id=@account
            """,db,winnerTx);
        winner.Parameters.AddWithValue("account",guest.AccountId);
        Require(await winner.ExecuteNonQueryAsync() == 1,"unique-phone winner fixture prepared");
        await using var loser = new NpgsqlCommand("""
            UPDATE accounts SET phone_e164='+12025550129',phone_verified_at=now(),is_guest=false
            WHERE id=@account
            """,contender) { CommandTimeout = 15 };
        loser.Parameters.AddWithValue("account",rival.AccountId);
        var conflictingWrite = loser.ExecuteNonQueryAsync();
        await using var observer = new NpgsqlConnection(database);
        await observer.OpenAsync();
        bool waitingOnLock = false;
        for (var poll = 0; poll < 100 && !conflictingWrite.IsCompleted; poll++)
        {
            await using var activity = new NpgsqlCommand("""
                SELECT EXISTS(SELECT 1 FROM pg_stat_activity
                    WHERE pid=@pid AND wait_event_type='Lock')
                """,observer);
            activity.Parameters.AddWithValue("pid",contender.ProcessID);
            if (await activity.ExecuteScalarAsync() is true) { waitingOnLock = true; break; }
            await Task.Delay(25);
        }
        await winnerTx.CommitAsync();
        bool uniqueViolation = false;
        try { await conflictingWrite; }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        { uniqueViolation = true; }
        Require(waitingOnLock && uniqueViolation,
            "concurrent verified-phone assignment waits for PostgreSQL lock then rejects duplicate");
        await using (var verify = new NpgsqlCommand("""
            SELECT count(*) FILTER (WHERE phone_e164='+12025550129' AND phone_verified_at IS NOT NULL),
                   count(*) FILTER (WHERE id=@rival AND is_guest AND phone_e164 IS NULL)
            FROM accounts WHERE id IN (@guest,@rival)
            """,db))
        {
            verify.Parameters.AddWithValue("guest",guest.AccountId);
            verify.Parameters.AddWithValue("rival",rival.AccountId);
            await using var result = await verify.ExecuteReaderAsync();
            Require(await result.ReadAsync() && result.GetInt64(0)==1 && result.GetInt64(1)==1,
                "unique phone race leaves one owner and preserves losing guest");
        }
        // The synthetic account has no match history. Test schema cascade,
        // not the product's legal-retention/anonymization policy.
        await using (var erase = new NpgsqlCommand("DELETE FROM accounts WHERE id=@account",db))
        {
            erase.Parameters.AddWithValue("account",guest.AccountId);
            Require(await erase.ExecuteNonQueryAsync()==1,"disposable fixture account deleted");
        }
        await using (var check = new NpgsqlCommand("""
            SELECT NOT EXISTS(SELECT 1 FROM accounts WHERE id=@guest)
               AND NOT EXISTS(SELECT 1 FROM profiles WHERE account_id=@guest)
               AND NOT EXISTS(SELECT 1 FROM auth_sessions WHERE account_id=@guest)
               AND NOT EXISTS(SELECT 1 FROM phone_challenges_v1 WHERE account_id=@guest)
               AND NOT EXISTS(SELECT 1 FROM account_consents_v1 WHERE account_id=@guest)
               AND EXISTS(SELECT 1 FROM accounts WHERE id=@rival)
               AND EXISTS(SELECT 1 FROM auth_sessions WHERE account_id=@rival)
            """,db))
        {
            check.Parameters.AddWithValue("guest",guest.AccountId);
            check.Parameters.AddWithValue("rival",rival.AccountId);
            Require(await check.ExecuteScalarAsync() is true,
                "disposable account cascade removes only its identity, profile, sessions, challenges and consent");
        }
        Console.WriteLine("PASS: S03-W01-T02 verified phone race and isolated identity FK deletion");

    }

    private static void Require(bool valid,string message)
    {
        if (!valid) throw new Exception("FAILED: " + message);
    }
}
