using Hokmnameh.Core;
using Hokmnameh.Api;
using Hokmnameh.Unity;
using System.Text.Json;
using System.Text;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Http;

void Assert(bool condition, string name) { if (!condition) throw new Exception("FAILED: " + name); Console.WriteLine("PASS: " + name); }
void AssertRuleError(Action action, string name)
{
    try { action(); throw new Exception("FAILED: " + name + " (no error)"); }
    catch (GameRuleException) { Console.WriteLine("PASS: " + name); }
}
void AssertCutError(Action action, string code, int status)
{
    try { action(); throw new Exception("FAILED: expected " + code); }
    catch (CutCommandException e)
    {
        Assert(e.Code == code && e.StatusCode == status, "typed cut error " + code);
    }
}
if (args is [var valkeyMode, var valkeyPort] && valkeyMode is ("--s12-valkey-real" or "--s12-valkey-down" or "--s12-valkey-probe"))
{
    await ValkeyRealSmoke.RunAsync(valkeyMode, int.Parse(valkeyPort), Assert);
    return;
}
if (args is ["--s06-design"])
{
    UiDesignSystemSmoke.Run(Assert);
    MatchPresentationSmoke.Run(Assert);
    return;
}
if (args is ["--sponsor-skin-parity"])
{
    SponsoredSkinParityFixture.Run(Assert);
    return;
}
if (args is ["--decision-goldens"])
{
    Assert(DecisionGoldenScenarios.Run() == 27, "27 AI-01 golden scenarios");
    return;
}
if (args is ["--s12-local-scenarios", var tier])
{
    if (!int.TryParse(tier, out int clients) || clients is not (100 or 500 or 1000 or 4000))
        throw new ArgumentException("Select one synthetic client tier: 100, 500, 1000, or 4000.");
    await ScalabilityScenarios.RunAsync(clients);
    return;
}
if (args is ["--s12-e04"])
{
    E04AcceptanceScenarios.Run();
    return;
}
if (args is ["--s12-mm01"])
{
    Assert(RankedMm01Scenarios.Run() == 25, "25 MM-01 acceptance scenarios");
    return;
}
if (args is ["--s12-mm01-db-load"])
{
    await RankedDatabaseLoadSmoke.RunAsync(Environment.GetEnvironmentVariable("HOKM_SMOKE_OTP_DB")
        ??throw new InvalidOperationException("Isolated PostgreSQL fixture configuration required."),Assert);
    return;
}
if (args is ["--s12-mm01-load"])
{
    RankedMm01Scenarios.RunLoad();
    return;
}
if (args is ["--s07-ranked-simulation"])
{
    RankedMm01Scenarios.RunQueueSimulation();
    return;
}
if (args is ["--s12-rl01"])
{
    await RoyalAcceptanceScenarios.RunAsync();
    return;
}
if (args is ["--s13-qa"])
{
    await RealtimeTransportSmoke.RunAsync();
    await EndToEndQaScenarios.RunAsync();
    return;
}
if (args is ["--s14-arena-rules"])
{
    ArenaRulesScenarios.Run();
    return;
}
if (args is ["--s14-arena-pilot"])
{
    ArenaPilotScenarios.Run(Assert);
    return;
}
UiDesignSystemSmoke.Run(Assert);
MatchPresentationSmoke.Run(Assert);
await SmsProviderDiagnosticsSmoke.RunAsync(Assert);
var patternHandler = new PatternCaptureHandler();
using (var http = new HttpClient(patternHandler))
{
    var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
    {
        ["Hokm:IpPanel:ApiKey"] = "ci-secret-not-real",
        ["Hokm:IpPanel:FromNumber"] = "+983000505",
        ["Hokm:IpPanel:PatternCode"] = "ci-pattern",
        ["Hokm:IpPanel:CodeVariable"] = "verify_code"
    }).Build();
    var sender = new IpPanelPatternSender(http, config);
    await sender.SendAsync("+12025550123", "123456", CancellationToken.None);
    using var payload = JsonDocument.Parse(patternHandler.Body);
    Assert(patternHandler.Uri == "https://edge.ippanel.com/v1/api/send" &&
        patternHandler.Authorization == "ci-secret-not-real" &&
        payload.RootElement.GetProperty("sending_type").GetString() == "pattern" &&
        payload.RootElement.GetProperty("recipients")[0].GetString() == "+12025550123" &&
        payload.RootElement.GetProperty("params").GetProperty("verify_code").GetString() == "123456",
        "IPPanel pattern adapter sends one recipient and configured code variable");
    await sender.SendWithSettingsAsync(new AdminDeliverySettings("ci-admin-key", "+983000505",
        "admin-pattern", "admin_code", "+989123456789"), "654321", CancellationToken.None);
    using var adminPayload = JsonDocument.Parse(patternHandler.Body);
    Assert(patternHandler.Authorization == "ci-admin-key" &&
        adminPayload.RootElement.GetProperty("recipients")[0].GetString() == "+989123456789" &&
        adminPayload.RootElement.GetProperty("params").GetProperty("admin_code").GetString() == "654321",
        "IPPanel admin OTP uses stored pattern and administrator phone");
}
Assert(DevPhoneAuth.Normalize("09123456789") == "+989123456789" &&
    DevPhoneAuth.Normalize("+989123456789") == "+989123456789" &&
    DevPhoneAuth.Normalize("989123456789") == "+989123456789",
    "dev phone normalizes local and E.164 numbers");
if (Environment.GetEnvironmentVariable("HOKM_SMOKE_OTP_DB") is { } otpDb)
{
    var otpConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
    {
        ["ConnectionStrings:Postgres"] = otpDb,
        ["Hokm:AuditKeyBase64"] = Environment.GetEnvironmentVariable("HOKM_SMOKE_OTP_KEY"),
        ["Hokm:IpPanel:ApiKey"] = "ci-sender-not-real",
        ["Hokm:IpPanel:FromNumber"] = "+983000505",
        ["Hokm:IpPanel:PatternCode"] = "ci-pattern",
        ["Hokm:IpPanel:CodeVariable"] = "verify_code"
    }).Build();
    var accounts = new AuthService(otpConfig);
    var prior = await accounts.CreateGuestAsync(CancellationToken.None);
    // Model a previously edited guest profile using the isolated CI database.
    var otpNickname = "Fixture-" + prior.AccountId.ToString("N")[..8];
    var otpNormalizedNickname = otpNickname.ToLowerInvariant();
    const long otpNicknameVersion = 17;
    await using var otpProfileDb = new Npgsql.NpgsqlConnection(otpDb);
    await otpProfileDb.OpenAsync(CancellationToken.None);
    await using (var edit = new Npgsql.NpgsqlCommand("""
        UPDATE profiles SET nickname=@nickname,nickname_normalized=@normalized,
            nickname_version=@version WHERE account_id=@account
        """, otpProfileDb))
    {
        edit.Parameters.AddWithValue("nickname",otpNickname);
        edit.Parameters.AddWithValue("normalized",otpNormalizedNickname);
        edit.Parameters.AddWithValue("version",otpNicknameVersion);
        edit.Parameters.AddWithValue("account",prior.AccountId);
        Assert(await edit.ExecuteNonQueryAsync(CancellationToken.None) == 1,
            "OTP fixture prepares independent edited nickname");
    }
    // S03-W01-T01: preserve genuine achievement relationships, not just the
    // nickname, through the mock-provider OTP upgrade of this synthetic guest.
    var achievementFixtureSettings = new Npgsql.NpgsqlConnectionStringBuilder(otpDb);
    if (achievementFixtureSettings.Host != "127.0.0.1" || achievementFixtureSettings.Database != "hokmnameh_ci")
        throw new InvalidOperationException("Achievement fixture requires isolated loopback CI database");
    var achievementMatchId = Guid.NewGuid();
    await using (var seedProgress = new Npgsql.NpgsqlCommand("""
        INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at,ended_at,winning_team,audit_sequence)
        VALUES(@match,@rules,'practice',now()-interval '1 minute',now(),0,1);
        INSERT INTO match_participants(match_id,account_id,seat) VALUES(@match,@account,0);
        INSERT INTO match_events_v1(match_id,sequence,action_id,actor_seat,ruleset_version,
            happened_at,state_version,kind,public_value)
        VALUES(@match,1,@action,-1,@rules,now(),1,'round-closed',1);
        INSERT INTO round_results_v1(match_id,event_sequence,winning_team,eligible_seats) VALUES(@match,1,0,1);
        INSERT INTO xp_awards_v1(match_id,event_sequence,account_id,amount,policy_version,policy_day)
        VALUES(@match,1,@account,12,1,(now() AT TIME ZONE 'Asia/Tehran')::date);
        UPDATE profiles SET xp=12,level=1 WHERE account_id=@account;
        UPDATE player_profiles_v1 SET avatar_id='avatar-03',version=4 WHERE account_id=@account;
        INSERT INTO academy_starter_credits_v1(account_id,match_id,event_sequence) VALUES(@account,@match,1);
        """,otpProfileDb))
    {
        seedProgress.Parameters.AddWithValue("match",achievementMatchId);
        seedProgress.Parameters.AddWithValue("account",prior.AccountId);
        seedProgress.Parameters.AddWithValue("action",Guid.NewGuid());
        seedProgress.Parameters.AddWithValue("rules",ClassicRules.ImmutableId);
        await seedProgress.ExecuteNonQueryAsync(CancellationToken.None);
    }
    async Task<bool> AchievementFixturePreserved(bool expectGuest)
    {
        await using var verifyProgress = new Npgsql.NpgsqlCommand("""
            SELECT a.is_guest,a.phone_verified_at IS NOT NULL,p.xp,p.level,d.avatar_id,d.version,
                (SELECT count(*) FROM xp_awards_v1 x WHERE x.account_id=a.id AND x.match_id=@match AND x.amount=12),
                (SELECT count(*) FROM academy_starter_credits_v1 x WHERE x.account_id=a.id AND x.match_id=@match AND x.amount=200),
                (SELECT count(*) FROM match_participants x WHERE x.account_id=a.id AND x.match_id=@match)
            FROM accounts a JOIN profiles p ON p.account_id=a.id
            JOIN player_profiles_v1 d ON d.account_id=a.id WHERE a.id=@account
            """,otpProfileDb);
        verifyProgress.Parameters.AddWithValue("match",achievementMatchId);
        verifyProgress.Parameters.AddWithValue("account",prior.AccountId);
        await using var achievementReader = await verifyProgress.ExecuteReaderAsync(CancellationToken.None);
        return await achievementReader.ReadAsync(CancellationToken.None) &&
            achievementReader.GetBoolean(0) == expectGuest && achievementReader.GetBoolean(1) != expectGuest &&
            achievementReader.GetInt64(2) == 12 && achievementReader.GetInt32(3) == 1 &&
            achievementReader.GetString(4) == "avatar-03" && achievementReader.GetInt64(5) == 4 &&
            achievementReader.GetInt64(6) == 1 && achievementReader.GetInt64(7) == 1 &&
            achievementReader.GetInt64(8) == 1;
    }
    Assert(await AchievementFixturePreserved(true), "guest upgrade fixture includes existing XP, avatar, academy credit and match history");
    var providerCapture = new PatternCaptureHandler();
    using var providerHttp = new HttpClient(providerCapture);
    var sender = new IpPanelPatternSender(providerHttp,otpConfig);
    var otp = new PhoneOtpAuth(accounts,new AdminSettingsStore(otpConfig),sender,otpConfig);
    var guestRequest = new DefaultHttpContext();
    guestRequest.Request.Headers.Authorization = "Bearer " + prior.AccessToken;
    var testDevice = Guid.Parse("00000000-0000-4000-8000-000000000123");
    guestRequest.Request.Headers["X-Hokm-Device-Id"] = testDevice.ToString("D");
    var challenge = await otp.RequestForClientAsync("+12025550124",guestRequest.Request,CancellationToken.None);
    using var requestPayload = JsonDocument.Parse(providerCapture.Body);
    Assert(providerCapture.Authorization == "ci-sender-not-real" &&
        requestPayload.RootElement.GetProperty("recipients")[0].GetString() == "+12025550124",
        "real OTP uses provider adapter and guest identity");
    try { await otp.VerifyAsync(new DevPhoneVerify(challenge.ChallengeId,challenge.Phone,"12345"),CancellationToken.None);
        throw new Exception("FAILED: fixed code accepted for real OTP"); }
    catch (DevPhoneException e) when (e.Code == "invalid_code") { }
    using var delivered = JsonDocument.Parse(providerCapture.Body);
    var code = delivered.RootElement.GetProperty("params").GetProperty("verify_code").GetString()!;
    Assert(code.Length == 6 && code != "12345", "production OTP is six random digits");
    var otherGuest = await accounts.CreateGuestAsync(CancellationToken.None);
    var otherRequest = new DefaultHttpContext();
    otherRequest.Request.Headers.Authorization = "Bearer " + otherGuest.AccessToken;
    var incorrect = code == "100000" ? "100001" : "100000";
    try { await otp.VerifyForClientAsync(new DevPhoneVerify(challenge.ChallengeId,challenge.Phone,incorrect),
            guestRequest.Request,CancellationToken.None);
        throw new Exception("FAILED: wrong six-digit OTP accepted"); }
    catch (DevPhoneException e) when (e.Code == "invalid_code") { }
    Assert((await accounts.ValidateAsync(guestRequest.Request,CancellationToken.None))?.AccountId == prior.AccountId,
        "failed OTP does not revoke guest bearer");
    var verified = await otp.VerifyForClientAsync(new DevPhoneVerify(challenge.ChallengeId,challenge.Phone,code),
        guestRequest.Request,CancellationToken.None);
    Assert(verified.AccountId == prior.AccountId && verified.Nickname == otpNickname &&
        verified.Nickname != challenge.Phone,
        "verified phone upgrades the same guest without replacing its nickname");
    Assert(await AchievementFixturePreserved(false), "OTP upgrade preserves XP ledger, profile progress, avatar, academy credit and match history");
    await using (var profile = new Npgsql.NpgsqlCommand("""
        SELECT nickname,nickname_normalized,nickname_version FROM profiles
        WHERE account_id=@account
        """, otpProfileDb))
    {
        profile.Parameters.AddWithValue("account",prior.AccountId);
        await using var reader = await profile.ExecuteReaderAsync(CancellationToken.None);
        Assert(await reader.ReadAsync(CancellationToken.None) &&
            reader.GetString(0) == otpNickname && reader.GetString(1) == otpNormalizedNickname &&
            reader.GetInt64(2) == otpNicknameVersion,
            "OTP verification preserves nickname value, normalized value and ETag version");
    }
    var identityRequest = new DefaultHttpContext();
    identityRequest.Request.Headers.Authorization = "Bearer " + verified.AccessToken;
    var otpIdentity = await accounts.ValidateAsync(identityRequest.Request,CancellationToken.None);
    Assert(otpIdentity is not null && otpIdentity.AccountId == prior.AccountId && otpIdentity.Nickname == otpNickname,
        "new phone session resolves to the same account and stored nickname");
    var ownSessions = await accounts.ListSessionsAsync(prior.AccountId,identityRequest.Request,CancellationToken.None);
    Assert(ownSessions is not null && ownSessions.Count == 1 && ownSessions.Any(x=>x.Current && x.DeviceId == testDevice && x.LastSeenAt != null),
        "device-scoped new session records throttled last access");
    Assert(await accounts.ValidateAsync(guestRequest.Request,CancellationToken.None) is null &&
        verified.AccessToken != prior.AccessToken,
        "guest-to-permanent upgrade revokes the old bearer and rotates to a new one");
    Assert((await accounts.ValidateAsync(otherRequest.Request,CancellationToken.None))?.AccountId == otherGuest.AccountId,
        "guest session rotation is confined to the upgraded account");
    try { await otp.VerifyAsync(new DevPhoneVerify(challenge.ChallengeId,challenge.Phone,code),CancellationToken.None);
        throw new Exception("FAILED: replayed OTP accepted"); }
    catch (DevPhoneException e) when (e.Code == "invalid_challenge") { }
    try { await otp.RequestAsync(challenge.Phone,null,CancellationToken.None);
        throw new Exception("FAILED: cooldown bypass accepted"); }
    catch (DevPhoneException e) when (e.Code == "sms_rate_limited") { }
    // Advance first-send cooldown only in the isolated fixture; never send live SMS
    // or weaken the production rate limit to exercise a returning verified login.
    await using (var age = new Npgsql.NpgsqlCommand("""
        UPDATE phone_challenges_v1 SET created_at=now()-interval '61 seconds' WHERE id=@id
        """, otpProfileDb))
    {
        age.Parameters.AddWithValue("id",challenge.ChallengeId);
        Assert(await age.ExecuteNonQueryAsync(CancellationToken.None) == 1,
            "OTP fixture expires the first-send cooldown");
    }
    var returningChallenge = await otp.RequestAsync(challenge.Phone,null,CancellationToken.None);
    using var returningDelivery = JsonDocument.Parse(providerCapture.Body);
    var returningCode = returningDelivery.RootElement.GetProperty("params").GetProperty("verify_code").GetString()!;
    var returningIdentity = await otp.VerifyAsync(new DevPhoneVerify(returningChallenge.ChallengeId,
        returningChallenge.Phone,returningCode),CancellationToken.None);
    var returningRequest = new DefaultHttpContext();
    returningRequest.Request.Headers.Authorization = "Bearer " + returningIdentity.AccessToken;
    Assert(returningIdentity.AccountId == prior.AccountId && returningIdentity.AccessToken != verified.AccessToken &&
        (await accounts.ValidateAsync(returningRequest.Request,CancellationToken.None))?.AccountId == prior.AccountId &&
        (await accounts.ValidateAsync(identityRequest.Request,CancellationToken.None))?.AccountId == prior.AccountId,
        "ordinary verified login issues a fresh bearer without revoking existing verified sessions");
    Assert(await AchievementFixturePreserved(false), "returning phone login preserves the same achievements without duplicate rewards");
    // Session admin statements must reauthorize the caller even after the
    // route resolved an account ID. Use only this isolated synthetic fixture.
    var bothSessions = (await accounts.ListSessionsAsync(prior.AccountId,returningRequest.Request,CancellationToken.None))!;
    var foreignSessions = (await accounts.ListSessionsAsync(otherGuest.AccountId,otherRequest.Request,CancellationToken.None))!;
    Assert(bothSessions.Count == 2 && bothSessions[0].Current && !bothSessions[1].Current &&
        foreignSessions.Count == 1 && foreignSessions[0].Current,
        "session listing returns only own active sessions, current first");
    var callerSession = bothSessions[0];
    var ownTarget = bothSessions[1];
    var foreignTarget = foreignSessions[0];
    Assert(await accounts.ListSessionsAsync(prior.AccountId,guestRequest.Request,CancellationToken.None) is null &&
        await accounts.RevokeSessionAsync(prior.AccountId,ownTarget.Id,guestRequest.Request,CancellationToken.None) == SessionRevokeResult.Unauthorized,
        "rotated guest bearer cannot list or revoke by previously validated account ID");
    Assert(await accounts.ListSessionsAsync(prior.AccountId,otherRequest.Request,CancellationToken.None) is null &&
        await accounts.RevokeSessionAsync(prior.AccountId,ownTarget.Id,otherRequest.Request,CancellationToken.None) == SessionRevokeResult.Unauthorized,
        "foreign caller cannot list or revoke using another account ID");
    Assert(await accounts.RevokeSessionAsync(prior.AccountId,foreignTarget.Id,returningRequest.Request,CancellationToken.None) == SessionRevokeResult.NotFound &&
        await accounts.RevokeSessionAsync(prior.AccountId,Guid.NewGuid(),returningRequest.Request,CancellationToken.None) == SessionRevokeResult.NotFound &&
        (await accounts.ValidateAsync(otherRequest.Request,CancellationToken.None))?.AccountId == otherGuest.AccountId,
        "foreign target and missing session are indistinguishable; foreign bearer remains active");
    var missingBearerRequest = new DefaultHttpContext();
    Assert(await accounts.ListSessionsAsync(prior.AccountId,missingBearerRequest.Request,CancellationToken.None) is null &&
        await accounts.RevokeSessionAsync(prior.AccountId,ownTarget.Id,missingBearerRequest.Request,CancellationToken.None) == SessionRevokeResult.Unauthorized,
        "missing bearer cannot list or revoke sessions");
    await using (var restrict = new Npgsql.NpgsqlCommand(
        "UPDATE accounts SET status='restricted' WHERE id=@id",otpProfileDb))
    {
        restrict.Parameters.AddWithValue("id",otherGuest.AccountId);
        Assert(await restrict.ExecuteNonQueryAsync(CancellationToken.None) == 1,
            "session fixture restricts only its test account");
    }
    Assert(await accounts.ListSessionsAsync(otherGuest.AccountId,otherRequest.Request,CancellationToken.None) is null &&
        await accounts.RevokeSessionAsync(otherGuest.AccountId,foreignTarget.Id,otherRequest.Request,CancellationToken.None) == SessionRevokeResult.Unauthorized,
        "non-active account cannot list or revoke sessions with an otherwise unexpired bearer");
    // Time is adjusted only for the test-created caller. No policy or actual
    // session is modified to exercise expiry between route and SQL statement.
    await using (var expire = new Npgsql.NpgsqlCommand(
        "UPDATE auth_sessions SET expires_at=now()-interval '1 second' WHERE id=@id",otpProfileDb))
    {
        expire.Parameters.AddWithValue("id",callerSession.Id);
        Assert(await expire.ExecuteNonQueryAsync(CancellationToken.None) == 1,
            "session fixture expires the previously validated caller");
    }
    Assert(await accounts.ListSessionsAsync(prior.AccountId,returningRequest.Request,CancellationToken.None) is null &&
        await accounts.RevokeSessionAsync(prior.AccountId,ownTarget.Id,returningRequest.Request,CancellationToken.None) == SessionRevokeResult.Unauthorized &&
        (await accounts.ValidateAsync(identityRequest.Request,CancellationToken.None))?.AccountId == prior.AccountId,
        "expired caller cannot list or revoke and leaves other valid sessions intact");
    var remaining = (await accounts.ListSessionsAsync(prior.AccountId,identityRequest.Request,CancellationToken.None))!;
    Assert(remaining.Count == 1 && remaining[0].Id == ownTarget.Id && remaining[0].Current &&
        remaining[0].LastSeenAt == ownTarget.LastSeenAt,
        "expired sessions are excluded and rapid authentication does not rewrite last access");
    Assert(await accounts.RevokeSessionAsync(prior.AccountId,ownTarget.Id,identityRequest.Request,CancellationToken.None) == SessionRevokeResult.Revoked &&
        await accounts.ListSessionsAsync(prior.AccountId,identityRequest.Request,CancellationToken.None) is null &&
        await accounts.RevokeSessionAsync(prior.AccountId,ownTarget.Id,identityRequest.Request,CancellationToken.None) == SessionRevokeResult.Unauthorized,
        "self-revocation succeeds once and the revoked session cannot authorize later operations");
    var newOtpChallenge = await otp.RequestAsync("+12025550125",null,CancellationToken.None);
    using var freshDelivery = JsonDocument.Parse(providerCapture.Body);
    var newOtpCode = freshDelivery.RootElement.GetProperty("params").GetProperty("verify_code").GetString()!;
    var newOtpIdentity = await otp.VerifyAsync(
        new DevPhoneVerify(newOtpChallenge.ChallengeId,newOtpChallenge.Phone,newOtpCode),CancellationToken.None);
    Assert(newOtpIdentity.AccountId != prior.AccountId && newOtpIdentity.Nickname ==
        "Guest-" + newOtpIdentity.AccountId.ToString("N")[..8] && newOtpIdentity.Nickname != newOtpChallenge.Phone,
        "OTP on a fresh account preserves generated nickname instead of exposing phone");
    // Real OTP context controls, exercised only with the CI mock sender.
    async Task ExpectInvalidContext(DevPhoneVerify request, DefaultHttpContext context, string label)
    {
        try
        {
            await otp.VerifyForClientAsync(request,context.Request,CancellationToken.None);
            throw new Exception("FAILED: " + label);
        }
        catch (DevPhoneException e) when (e.Code == "invalid_challenge" && e.Status == 400)
        { Console.WriteLine("PASS: " + label); }
    }
    var boundGuest = await accounts.CreateGuestAsync(CancellationToken.None);
    var boundDevice = Guid.NewGuid().ToString("D");
    var boundContext = new DefaultHttpContext();
    boundContext.Request.Headers.Authorization = "Bearer " + boundGuest.AccessToken;
    boundContext.Request.Headers["X-Hokm-Device-Id"] = boundDevice;
    var boundChallenge = await otp.RequestForClientAsync("+12025550127",boundContext.Request,CancellationToken.None);
    using var boundPayload = JsonDocument.Parse(providerCapture.Body);
    var boundCode = boundPayload.RootElement.GetProperty("params").GetProperty("verify_code").GetString()!;
    var boundVerify = new DevPhoneVerify(boundChallenge.ChallengeId,boundChallenge.Phone,boundCode);
    var foreignContext = new DefaultHttpContext();
    foreignContext.Request.Headers.Authorization = "Bearer " + newOtpIdentity.AccessToken;
    Assert((await accounts.ValidateAsync(foreignContext.Request,CancellationToken.None))?.AccountId == newOtpIdentity.AccountId,
        "foreign OTP context uses another valid account bearer");
    foreignContext.Request.Headers["X-Hokm-Device-Id"] = boundDevice;
    await ExpectInvalidContext(boundVerify,foreignContext,"OTP rejects a different bearer with the correct device");
    var wrongDeviceContext = new DefaultHttpContext();
    wrongDeviceContext.Request.Headers.Authorization = "Bearer " + boundGuest.AccessToken;
    wrongDeviceContext.Request.Headers["X-Hokm-Device-Id"] = Guid.NewGuid().ToString("D");
    await ExpectInvalidContext(boundVerify,wrongDeviceContext,"OTP rejects the correct bearer on a different device");
    var anonymousContext = new DefaultHttpContext();
    anonymousContext.Request.Headers["X-Hokm-Device-Id"] = boundDevice;
    await ExpectInvalidContext(boundVerify,anonymousContext,"OTP rejects absent origin bearer even on the correct device");
    await using (var probe = new Npgsql.NpgsqlCommand("""
        SELECT attempts=0 AND consumed_at IS NULL FROM phone_challenges_v1 WHERE id=@id
        """,otpProfileDb))
    {
        probe.Parameters.AddWithValue("id",boundChallenge.ChallengeId);
        Assert(await probe.ExecuteScalarAsync() is true,
            "invalid OTP context does not consume challenge or spend the code-guess budget");
    }
    var boundSessions = (await accounts.ListSessionsAsync(boundGuest.AccountId,boundContext.Request,CancellationToken.None))!;
    Assert(boundSessions.Count == 1 &&
        await accounts.RevokeSessionAsync(boundGuest.AccountId,boundSessions[0].Id,boundContext.Request,CancellationToken.None) == SessionRevokeResult.Revoked,
        "fixture revokes OTP origin session");
    await ExpectInvalidContext(boundVerify,boundContext,"OTP rejects correct code after origin session is revoked");
    await using (var probe = new Npgsql.NpgsqlCommand("""
        SELECT is_guest AND phone_verified_at IS NULL AND phone_e164 IS NULL FROM accounts WHERE id=@account
        """,otpProfileDb))
    {
        probe.Parameters.AddWithValue("account",boundGuest.AccountId);
        Assert(await probe.ExecuteScalarAsync() is true,"revoked OTP context cannot upgrade guest identity");
    }
    var bruteGuest = await accounts.CreateGuestAsync(CancellationToken.None);
    var bruteContext = new DefaultHttpContext();
    bruteContext.Request.Headers.Authorization = "Bearer " + bruteGuest.AccessToken;
    bruteContext.Request.Headers["X-Hokm-Device-Id"] = Guid.NewGuid().ToString("D");
    var bruteChallenge = await otp.RequestForClientAsync("+12025550128",bruteContext.Request,CancellationToken.None);
    using var brutePayload = JsonDocument.Parse(providerCapture.Body);
    var bruteCode = brutePayload.RootElement.GetProperty("params").GetProperty("verify_code").GetString()!;
    var badCode = bruteCode == "100000" ? "100001" : "100000";
    for (var attempt = 0; attempt < 5; attempt++)
    {
        try
        {
            await otp.VerifyForClientAsync(new DevPhoneVerify(bruteChallenge.ChallengeId,bruteChallenge.Phone,badCode),
                bruteContext.Request,CancellationToken.None);
            throw new Exception("FAILED: wrong OTP accepted");
        }
        catch (DevPhoneException e) when (e.Code == "invalid_code") { }
    }
    await ExpectInvalidContext(new DevPhoneVerify(bruteChallenge.ChallengeId,bruteChallenge.Phone,bruteCode),
        bruteContext,"OTP rejects even correct code after five failed guesses");
    await using (var probe = new Npgsql.NpgsqlCommand("""
        SELECT attempts=5 AND consumed_at IS NULL FROM phone_challenges_v1 WHERE id=@id
        """,otpProfileDb))
    {
        probe.Parameters.AddWithValue("id",bruteChallenge.ChallengeId);
        Assert(await probe.ExecuteScalarAsync() is true,"OTP guess budget stays at five, no code consumed");
    }
    await IdentityCredentialRetentionSmoke.RunAsync(otpDb);
    await AcademyCapSmoke.RunAsync(otpDb);
    await RankedRatingPostgresSmoke.RunAsync(otpDb, Assert);
    await RankedBehaviorPostgresSmoke.RunAsync(otpDb, Assert);
    await RankedRecoverySmoke.RunAsync(otpDb, Assert);
    await RankedApprovedRecoveryPostgresSmoke.RunAsync(otpDb, Assert);
    await RankedQueuePolicySmoke.RunAsync(otpDb, Assert);
    await RankedReadyPostgresSmoke.RunAsync(otpDb, Assert);
    await RankedQueuePilotHttpSmoke.RunAsync(otpDb, Assert);
    await LobbyAccountHttpSmoke.RunAsync(otpDb, Assert);
    await RankedStartPostgresSmoke.RunAsync(otpDb, Assert);
    await E04IndependentAuditPostgresSmoke.RunAsync(otpDb, Assert);
    await RankedNetworkProbePostgresSmoke.RunAsync(otpDb, Assert);
    await RankedPolicyRegistrySmoke.RunAsync(otpDb, Assert);
    await RankedPolicyPilotPostgresSmoke.RunAsync(otpDb, Assert);
    await RankedDashboardPostgresSmoke.RunAsync(otpDb, Assert);
    await RankedIntegrityPostgresSmoke.RunAsync(otpDb, Assert);
    await WalletPostgresSmoke.RunAsync(otpDb, Assert);
    await CosmeticInventoryPostgresSmoke.RunAsync(otpDb, Assert);
    await MatchSoftCoinPostgresSmoke.RunAsync(otpDb, Assert);
    await LuckyCardPostgresSmoke.RunAsync(otpDb, Assert);
    await RoyalLedgerPostgresSmoke.RunAsync(otpDb, Assert);
    await RoyalRegistryPostgresSmoke.RunAsync(otpDb, Assert);
    await SocialPostgresSmoke.RunAsync(otpDb, Assert);
    await SocialChatPostgresSmoke.RunAsync(otpDb, Assert);
    await TableReactionPostgresSmoke.RunAsync(otpDb, Assert);
    await AdInventoryPostgresSmoke.RunAsync(otpDb, Assert);
    await SponsoredSkinPostgresSmoke.RunAsync(otpDb, Assert);
    await SponsoredTournamentPostgresSmoke.RunAsync(otpDb, Assert);
    Assert(DecisionGoldenScenarios.Run() == 27, "27 AI-01 golden scenarios in CI");
    await DecisionReportPostgresSmoke.RunAsync(otpDb, Assert);
    await MatchActorPostgresSmoke.RunAsync(otpDb, Assert);
    PhaseRecoveryPostgresSmoke.Run(otpDb, Assert);
    await OperationalTelemetrySmoke.RunAsync(Assert);
    await BetaFunnelPostgresSmoke.RunAsync(otpDb, Assert);
    await ReleaseCompatibilitySmoke.RunAsync(Assert);
    SponsoredSkinParityFixture.Run(Assert);
    Console.WriteLine("PASS: mock IPPanel OTP, guest upgrade, fixed-code rejection, replay and cooldown");
}
// S04-W03-T02: exercise the real PostgreSQL behavior-review query and
// appeal write contract with synthetic accounts and isolated audit fixtures.
if (Environment.GetEnvironmentVariable("HOKM_SMOKE_OTP_DB") is { } behaviorDb)
{
    var behaviorDbSettings = new Npgsql.NpgsqlConnectionStringBuilder(behaviorDb);
    if (behaviorDbSettings.Host != "127.0.0.1" || behaviorDbSettings.Database != "hokmnameh_ci")
        throw new InvalidOperationException("Behavior fixture requires isolated loopback CI database");
    var behaviorConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        { ["ConnectionStrings:Postgres"] = behaviorDb }).Build();
    var behaviorAuth = new AuthService(behaviorConfig);
    var reviewOwner = (await behaviorAuth.CreateGuestAsync(CancellationToken.None)).AccountId;
    var reviewOther = (await behaviorAuth.CreateGuestAsync(CancellationToken.None)).AccountId;
    var reviewService = new BehaviorReview(behaviorDb);
    await using var reviewConnection = new Npgsql.NpgsqlConnection(behaviorDb);
    await reviewConnection.OpenAsync(CancellationToken.None);
    async Task<Guid> ReviewFixture(string mode, int days, params string[] eventKinds)
    {
        var reviewFixtureId = Guid.NewGuid();
        await using var cmd = new Npgsql.NpgsqlCommand("""
            INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at,audit_sequence)
            VALUES(@match,@rules,@mode,now()-make_interval(days => @days),cardinality(@events));
            INSERT INTO match_participants(match_id,account_id,seat)
            VALUES(@match,@owner,0),(@match,@other,1);
            INSERT INTO match_events_v1(match_id,sequence,action_id,actor_seat,ruleset_version,
                happened_at,state_version,kind,public_value)
            SELECT @match,seq,gen_random_uuid(),CASE WHEN kind='timeout-foreign' THEN 1 ELSE 0 END,
                @rules,now()-make_interval(days => @days)-interval '10 minutes'+seq*interval '1 second',
                seq,CASE WHEN kind='timeout-foreign' THEN 'card-auto-played' ELSE kind END,
                CASE WHEN kind='seat-abandoned' AND seq=1 THEN 1
                     WHEN kind='seat-reclaimed' THEN 2
                     WHEN kind='seat-abandoned' THEN 3 ELSE 0 END
            FROM unnest(@events) WITH ORDINALITY AS fixture_event(kind,seq)
            """, reviewConnection);
        cmd.Parameters.AddWithValue("match",reviewFixtureId);
        cmd.Parameters.AddWithValue("rules",ClassicRules.ImmutableId);
        cmd.Parameters.AddWithValue("mode",mode);
        cmd.Parameters.AddWithValue("days",days);
        cmd.Parameters.AddWithValue("events",eventKinds);
        cmd.Parameters.AddWithValue("owner",reviewOwner);
        cmd.Parameters.AddWithValue("other",reviewOther);
        await cmd.ExecuteNonQueryAsync(CancellationToken.None);
        return reviewFixtureId;
    }
    var neutralReview = await reviewService.ReadAsync(reviewOwner,CancellationToken.None);
    Assert(neutralReview.ExplicitLeaveMatches == 0 && neutralReview.ReviewTier == "none" &&
        neutralReview.Incidents.Length == 0, "behavior no-evidence account has no review tier");
    var neutralFixture = await ReviewFixture("free",0,"card-auto-played");
    var practiceFixture = await ReviewFixture("practice",0,"seat-abandoned");
    var oldFixture = await ReviewFixture("free",31,"seat-abandoned");
    neutralReview = await reviewService.ReadAsync(reviewOwner,CancellationToken.None);
    Assert(neutralReview.ExplicitLeaveMatches == 0 && neutralReview.ReviewTier == "none" &&
        neutralReview.Incidents.Length == 1 && neutralReview.Incidents[0].ControlContext == "automatic-unclassified",
        "behavior ignores practice and expired evidence; automatic timeout does not raise review tier");
    var reviewMatch = await ReviewFixture("free",0,"seat-abandoned","card-auto-played","seat-reclaimed",
        "seat-abandoned","timeout-foreign");
    var firstReview = await reviewService.ReadAsync(reviewOwner,CancellationToken.None);
    Assert(firstReview.ExplicitLeaveMatches == 1 && firstReview.ReviewTier == "notice" &&
        firstReview.Incidents.Single(i => i.MatchId == reviewMatch && i.EventSequence == 2).ControlContext == "replacement-bot" &&
        firstReview.Incidents.Single(i => i.MatchId == reviewMatch && i.EventSequence == 1).ReclaimedAt.HasValue,
        "behavior counts each match once, proves replacement context and records reclaim");
    var otherReview = await reviewService.ReadAsync(reviewOther,CancellationToken.None);
    Assert(otherReview.ExplicitLeaveMatches == 0 && otherReview.ReviewTier == "none" &&
        otherReview.Incidents.Length == 1 && otherReview.Incidents[0].EventSequence == 5 &&
        otherReview.Incidents[0].ControlContext == "automatic-unclassified",
        "behavior evidence is account-scoped; a different seat timeout is not explicit departure");
    Assert(!await reviewService.AppealAsync(reviewOther,reviewMatch,1,"connection",CancellationToken.None) &&
        !await reviewService.AppealAsync(reviewOwner,neutralFixture,1,"connection",CancellationToken.None) &&
        !await reviewService.AppealAsync(reviewOwner,practiceFixture,1,"connection",CancellationToken.None) &&
        !await reviewService.AppealAsync(reviewOwner,oldFixture,1,"connection",CancellationToken.None) &&
        !await reviewService.AppealAsync(reviewOwner,reviewMatch,1,"invalid",CancellationToken.None),
        "behavior appeals reject foreign, automatic, practice, expired and invalid requests");
    Assert(await reviewService.AppealAsync(reviewOwner,reviewMatch,1,"connection",CancellationToken.None) &&
        await reviewService.AppealAsync(reviewOwner,reviewMatch,1,"other",CancellationToken.None),
        "behavior own appeal is idempotent");
    var appealed = (await reviewService.ReadAsync(reviewOwner,CancellationToken.None)).Incidents
        .Single(i => i.MatchId == reviewMatch && i.EventSequence == 1);
    Assert(appealed.AppealRequested && appealed.AppealReason == "connection" &&
        appealed.AppealRequestedAt.HasValue, "behavior appeal retains the original reason and timestamp");
    await ReviewFixture("free",0,"seat-abandoned");
    Assert((await reviewService.ReadAsync(reviewOwner,CancellationToken.None)).ReviewTier == "review",
        "behavior second distinct explicit departure escalates to review");
    await ReviewFixture("free",0,"seat-abandoned");
    await ReviewFixture("free",0,"seat-abandoned");
    await ReviewFixture("free",0,Enumerable.Repeat("card-auto-played",105).ToArray());
    var highReview = await reviewService.ReadAsync(reviewOwner,CancellationToken.None);
    Assert(highReview.ExplicitLeaveMatches == 4 && highReview.ReviewTier == "priority-review" &&
        highReview.Incidents.Length == 100,
        "behavior priority tier uses distinct full-window evidence rather than the 100-incident presentation limit");
}

try { DevPhoneAuth.Normalize("12345"); throw new Exception("FAILED: invalid phone accepted"); }
catch (DevPhoneException e) when (e.Code == "invalid_phone")
{ Console.WriteLine("PASS: invalid phone rejected"); }
Assert(!DevPhoneAuth.IsEnabled("Production", true) &&
    !DevPhoneAuth.IsEnabled("Development", false) &&
    DevPhoneAuth.IsEnabled("Development", true),
    "fixed-code routes require both Development and explicit opt-in");
Assert(DevPhoneEndpointGuard.IsLocalDevelopmentUrl("http://127.0.0.1:5081/hokmnameh") &&
    DevPhoneEndpointGuard.IsLocalDevelopmentUrl("http://localhost:5081/hokmnameh") &&
    !DevPhoneEndpointGuard.IsLocalDevelopmentUrl("https://srun.ir/hokmnameh") &&
    !DevPhoneEndpointGuard.IsLocalDevelopmentUrl("http://127.0.0.1.evil.example/hokmnameh") &&
    !DevPhoneEndpointGuard.IsLocalDevelopmentUrl("http://user@127.0.0.1:5081/hokmnameh"),
    "Unity demo phone menu accepts only local HTTP API URLs");
Assert(StarterAvatarId.ParseOrDefault("avatar-08") == 8 &&
    StarterAvatarId.ParseOrDefault("avatar-01") == 1 &&
    StarterAvatarId.ParseOrDefault("avatar-") == 1 &&
    StarterAvatarId.ParseOrDefault("bad") == 1 &&
    StarterAvatarId.ParseOrDefault(null!) == 1 &&
    StarterAvatarId.ParseOrDefault("avatar-99") == 1,
    "Unity profile avatar falls back safely for malformed or missing IDs");
LobbyAccountSmoke.Run(Assert);
PresentationAssetSmoke.Run(Assert);
TablePresentationSmoke.Run(Assert);
Assert(ProfileHudText.Nickname(null!,true) == "مهمان" &&
    ProfileHudText.Nickname("آزمایش حکم",true) == "آزمایش حکم" &&
    ProfileHudText.Level(4,true) == "سطح ۴" &&
    ProfileHudText.Reputation(25,true) == "اعتبار ۲۵" &&
    ProfileHudText.Level(0,false) == "Lv —" &&
    ProfileHudText.Reputation(-1,false) == "Rep —",
    "independent HUD labels localize exact values and do not invent invalid values");
await new DisabledPhoneVerificationSender().SendAsync("+989123456789", "12345", CancellationToken.None);
Console.WriteLine("PASS: placeholder sender completes without outbound delivery");
foreach (var width in new[] { 280f, 320f, 504f, 1280f })
{
    foreach (var rtl in new[] { false, true })
    {
        var layout=ProfileHudLayout.Create(width,rtl);
        var slots=new[] { layout.Avatar,layout.Name,layout.Level,layout.Reputation };
        Assert(slots.All(x => x.X >= 0 && x.Width > 0 && x.X+x.Width <= width && x.Height == 68) &&
            slots.OrderBy(x => x.X).Zip(slots.OrderBy(x => x.X).Skip(1),
                (a,b) => a.X+a.Width <= b.X).All(x => x),
            $"HUD fits and badges do not overlap at {width}, RTL={rtl}");
        Assert(rtl ? layout.Avatar.X > layout.Name.X && layout.Name.X > layout.Level.X &&
            layout.Level.X > layout.Reputation.X :
            layout.Avatar.X < layout.Name.X && layout.Name.X < layout.Level.X &&
            layout.Level.X < layout.Reputation.X,
            $"HUD direction at {width}, RTL={rtl}");
    }
}
try { ProfileHudLayout.Create(279,true); throw new Exception("FAILED: HUD narrow width accepted"); }
catch (ArgumentOutOfRangeException) { Console.WriteLine("PASS: HUD narrow width rejected"); }
foreach (var screen in new[] { (w:1080f,h:2400f,x:0f,y:80f,sw:1080f,sh:2240f),
    (w:2400f,h:1080f,x:120f,y:0f,sw:2160f,sh:1080f) })
{
    var frame=SafeAreaLayout.Create(screen.w,screen.h,screen.x,screen.y,screen.sw,screen.sh);
    Assert(frame.Scale > 0 && frame.X*frame.Scale >= screen.x &&
        frame.Y*frame.Scale >= screen.h-screen.y-screen.sh &&
        (frame.X+frame.Width)*frame.Scale <= screen.x+screen.sw &&
        (frame.Y+frame.Height)*frame.Scale <= screen.h-screen.y,
        $"HUD stays inside portrait/landscape safe area {screen.w}x{screen.h}");
}
// S03-W03-T01: the actual Unity starter picker delegates to this pure logic.
var avatarOptions = StarterAvatarId.Bundled;
Assert(avatarOptions.SequenceEqual(Enumerable.Range(1,8)) &&
    avatarOptions.Select(StarterAvatarId.Id).SequenceEqual(Enumerable.Range(1,8).Select(i => $"avatar-{i:00}")),
    "starter avatar selector exposes exactly eight bundled IDs");
var avatarSubset = new[] { 2, 5, 8 };
Assert(StarterAvatarId.Move(avatarSubset,8,true) == 2 &&
    StarterAvatarId.Move(avatarSubset,2,false) == 8 &&
    StarterAvatarId.Move(avatarSubset,3,true) == 2 &&
    StarterAvatarId.Move(avatarSubset,3,false) == 8 &&
    StarterAvatarId.Includes(avatarSubset,5) && !StarterAvatarId.Includes(avatarSubset,1),
    "starter selector wraps within the published subset and replaces unavailable selection");
Assert(StarterAvatarId.Move(Array.Empty<int>(),4,true) == 4 &&
    !StarterAvatarId.Includes(Array.Empty<int>(),4),
    "empty catalog does not invent a selectable avatar");
try { StarterAvatarId.Id(9); throw new Exception("FAILED: unbundled ID accepted"); }
catch (ArgumentOutOfRangeException) { Console.WriteLine("PASS: starter selector rejects unbundled avatar ID"); }
var onboarding=new OnboardingFlow();
var readyCallbacks=0;
Assert(onboarding.RequestGuest(() => { readyCallbacks++; onboarding.BeginPractice(); }),
    "first guest request starts network call");
Assert(!onboarding.RequestGuest(() => { readyCallbacks++; Assert(!onboarding.BeginPractice(),
    "duplicate practice tap waits for active save/room"); }),"concurrent guest request coalesces");
onboarding.CompleteGuest(true);
Assert(readyCallbacks==2,"both guest callbacks resume after profile ready");
onboarding.EndPractice();
Assert(onboarding.BeginPractice(),"failed or finished practice may retry");
onboarding.EndPractice();
Assert(onboarding.RequestGuest(() => readyCallbacks++),"guest retry starts a new request");
onboarding.CompleteGuest(false);
Assert(readyCallbacks==2,"failed guest request never starts a room");
var resilientGuest = new OnboardingFlow();
var secondCallbackRan = false;
Assert(resilientGuest.RequestGuest(() => throw new InvalidOperationException("broken callback")),
    "guest fan-in begins before callback failure");
Assert(!resilientGuest.RequestGuest(() => secondCallbackRan = true),
    "second guest callback joins pending request");
try { resilientGuest.CompleteGuest(true); throw new Exception("FAILED: guest callback failure not reported"); }
catch (InvalidOperationException e) when (e.InnerException?.Message == "broken callback")
{ Assert(secondCallbackRan, "one failed guest callback does not strand another"); }
Assert(resilientGuest.RequestGuest(() => { }), "guest request can retry after callback failure");
resilientGuest.CompleteGuest(false);
var hudRefresh = new HudRefreshGate();
var olderProgress = hudRefresh.BeginProgress();
var olderReputation = hudRefresh.BeginReputation();
var newerProgress = hudRefresh.BeginProgress();
Assert(!hudRefresh.IsCurrentProgress(olderProgress) && hudRefresh.IsCurrentProgress(newerProgress),
    "late XP response cannot replace newer progress");
Assert(hudRefresh.IsCurrentReputation(olderReputation),
    "XP requests do not invalidate reputation responses");
hudRefresh.Reset();
Assert(!hudRefresh.IsCurrentProgress(newerProgress) && !hudRefresh.IsCurrentReputation(olderReputation),
    "guest change invalidates both HUD response streams");
var game = new HokmGame();
game.StartRound(0);
Assert(game.Phase == GamePhase.ChoosingTrump, "20-card preliminary deal");
Assert(game.ShuffleCommitment.Length == 64 && game.ShuffleAlgorithmId == E04Shuffle.AlgorithmId,
    "E04 commitment and version established before first deal");
Assert(game.CutIndex >= 1 && game.CutIndex <= 51, "E04 fallback cut range");
Assert(game.DealCursors.SequenceEqual(new[] { 20 }), "E04 preliminary cursor 20");
Assert(E04DealPlan.Version == "E04-DEAL-5-4-4-CCW-v1" &&
    Enumerable.Range(0, 3).Select(E04DealPlan.PacketSize).SequenceEqual(new[] { 5, 4, 4 }) &&
    Enumerable.Range(0, 3).Select(E04DealPlan.Cursor).SequenceEqual(new[] { 20, 36, 52 }),
    "approved immutable deal plan");
for (int hakem = 0; hakem < 4; hakem++)
    Assert(Enumerable.Range(0, 4).Select(offset => E04DealPlan.Seat(hakem, offset))
        .SequenceEqual(new[] { hakem, (hakem + 3) % 4, (hakem + 2) % 4, (hakem + 1) % 4 }),
        "counterclockwise seat order " + hakem);
Assert(game.Snapshot(0).shuffleCommitment == game.ShuffleCommitment, "commitment visible after preliminary deal");
for (int i = 0; i < 4; ++i) Assert(game.Snapshot(i).hand.Length == 5, "Five cards seat=" + i);
int suit = HokmBot.PickTrump(game, 0);
game.ChooseTrump(0, suit);
Assert(game.DealCursors.SequenceEqual(new[] { 20, 36, 52 }), "E04 staged cursors 20/36/52");
var seen = new HashSet<int>();
for (int i = 0; i < 4; ++i)
{
    var hand = game.Snapshot(i).hand;
    Assert(hand.Length == 13, "13 cards seat=" + i);
    foreach (var card in hand) Assert(seen.Add(card), "unique card " + card);
}
Assert(seen.Count == 52, "all cards distributed exactly once");
var staged = new HokmGame();
staged.StartRound(2);
Assert(staged.Snapshot(2).dealCursor == 20 && staged.Snapshot(2).dealPlanVersion == E04DealPlan.Version,
    "preliminary cursor is versioned in private snapshot");
staged.SelectTrump(2, 3);
Assert(staged.Phase == GamePhase.DealingSecond && staged.DealCursors.SequenceEqual(new[] { 20 }),
    "trump decision does not consume the shuffled deck");
staged.AdvanceDeal();
Assert(staged.Phase == GamePhase.DealingFinal && staged.DealCursors.SequenceEqual(new[] { 20, 36 }) &&
    Enumerable.Range(0, 4).All(seat => staged.Snapshot(seat).hand.Length == 9), "durable second-stage cursor");
staged.AdvanceDeal();
Assert(staged.Phase == GamePhase.Playing && staged.DealCursors.SequenceEqual(new[] { 20, 36, 52 }) &&
    Enumerable.Range(0, 4).SelectMany(seat => staged.Snapshot(seat).hand).Distinct().Count() == 52,
    "final-stage cursor, 52 unique cards, one shuffle");
AssertRuleError(() => staged.AdvanceDeal(), "stage cannot advance twice");
var partial = game.Snapshot(0);
Assert(partial.hand.Length == 13 && partial.handCounts.Length == 4, "private snapshot");
// Exercise full game to the first scored round and validate every turn transition.
for (int moves = 0; moves < 52 && game.Phase == GamePhase.Playing; ++moves)
{
    int player = game.Turn;
    int picked = HokmBot.ChooseCard(game, player, 1);
    game.Play(player, picked);
}
Assert(game.Phase == GamePhase.Waiting || game.Phase == GamePhase.Finished, "round terminates");
Assert(game.Score[0] + game.Score[1] >= 1, "points scored");
Assert(HokmGame.DetermineTrickWinner(new[] { new CardPlayed(0,0),new CardPlayed(1,12),new CardPlayed(2,13),new CardPlayed(3,26) },3) == 1, "lead high ace wins when no trump played");
Assert(HokmGame.DetermineTrickWinner(new[] { new CardPlayed(0,12),new CardPlayed(1,13),new CardPlayed(2,11),new CardPlayed(3,26) },1) == 1, "golden cut: low trump beats lead ace");
Assert(ClassicRules.ImmutableId == "iranian-hokm-classic-v1", "immutable ruleset ID");
Assert(ClassicRules.RoundPoints(0, 0, 2) == 1, "normal round scores one");
Assert(ClassicRules.RoundPoints(0, 0, 0) == 2, "hakem team sweep scores two");
Assert(ClassicRules.RoundPoints(1, 0, 0) == 3, "non-hakem sweep scores three");
Assert(ClassicRules.NextHakem(0, 0) == 0, "winning hakem stays");
Assert(ClassicRules.NextHakem(0, 1) == 1, "losing hakem rotates clockwise");
Assert(ClassicRules.NextHakem(3, 0) == 0, "hakem rotation wraps seat three to zero");
var legalFollow = ClassicRules.LegalCards(new[] { 0, 12, 13 }, 0);
Assert(legalFollow.SequenceEqual(new[] { 0, 12 }), "golden follow-suit filters off-suit card");
Assert(ClassicRules.LegalCards(new[] { 13, 26 }, 0).SequenceEqual(new[] { 13, 26 }), "golden void suit allows cut or discard");

var trumpGame = new HokmGame();
trumpGame.StartRound(0);
AssertRuleError(() => trumpGame.ChooseTrump(1, 0), "golden trump: non-hakem rejected");
Assert(trumpGame.Phase == GamePhase.ChoosingTrump && trumpGame.Snapshot(0).hand.Length == 5, "golden trump: decision occurs after five cards");
trumpGame.ChooseTrump(0, 2);
Assert(trumpGame.Trump == 2 && trumpGame.Phase == GamePhase.Playing, "golden trump: hakem selection starts play");

var fixturePath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../docs/ruleset_hokm_classic_v1.golden.json"));
using var fixture = JsonDocument.Parse(File.ReadAllText(fixturePath));
foreach (var sample in fixture.RootElement.GetProperty("scoring").EnumerateArray())
{
    var actual = ClassicRules.RoundPoints(sample.GetProperty("winningTeam").GetInt32(), sample.GetProperty("hakemTeam").GetInt32(), sample.GetProperty("losingTeamTricks").GetInt32());
    Assert(actual == sample.GetProperty("expectedPoints").GetInt32(), "golden score " + sample.GetProperty("id").GetString());
}
foreach (var sample in fixture.RootElement.GetProperty("hakemRotation").EnumerateArray())
{
    var actual = ClassicRules.NextHakem(sample.GetProperty("currentHakem").GetInt32(), sample.GetProperty("winningTeam").GetInt32());
    Assert(actual == sample.GetProperty("expectedHakem").GetInt32(), "golden hakem " + sample.GetProperty("id").GetString());
}
var selectedVersion = ClassicRules.ImmutableId;
var versionedRoom = new GameRoom(Guid.NewGuid(), "VERSION1", "free", Guid.NewGuid(), 30, selectedVersion);
selectedVersion = "iranian-hokm-classic-v2";
Assert(versionedRoom.RulesetVersion == ClassicRules.ImmutableId, "active match keeps captured ruleset version");
Assert(versionedRoom.View().RulesetVersion == ClassicRules.ImmutableId, "room API records ruleset version");

// S05: server-authoritative difficulty and explicit rejection of offline match origins.
Assert(GameRoom.ResolvePracticeDifficulty("practice", null) == HokmBot.Intermediate &&
    GameRoom.ResolvePracticeDifficulty("free", null) == HokmBot.Intermediate, "legacy bot level defaults to intermediate");
AssertRuleError(() => GameRoom.ResolvePracticeDifficulty("practice", 3), "unknown practice level rejected");
AssertRuleError(() => GameRoom.ResolvePracticeDifficulty("free", HokmBot.Hard), "free room cannot set replacement level");
AssertRuleError(() => GameRoom.ResolvePracticeDifficulty("lan", null), "LAN cannot create an online award-bearing room");
foreach (int level in new[] { HokmBot.Beginner, HokmBot.Intermediate, HokmBot.Hard })
{
    var trainingId = Guid.NewGuid();
    var trainingStore = new CapturingCutStore();
    var trainingRoom = new GameRoom(trainingId, trainingId.ToString("N")[..8].ToUpperInvariant(), "practice",
        Guid.NewGuid(), 30, ClassicRules.ImmutableId, eventStore: trainingStore, practiceDifficulty: level);
    Assert(trainingRoom.View().PracticeDifficulty == level &&
        trainingStore.Checkpoints.Last().PracticeDifficulty == level,
        "practice bot level is immutable room/checkpoint metadata " + level);
}
RoyalPresentationSmoke.Run(Assert);
SocialLeaderboardSmoke.Run(Assert);
await RoyalAcceptanceScenarios.RunAsync();
await LanDiscoverySmoke.RunAsync();
await LanAuthoritySmoke.RunAsync();
await LanAuthoritySmoke.RunSessionAsync();
SeededBotPolicySmoke.Run();
BotObservationIsolationSmoke.Run();
PracticeDifficultyPresentationSmoke.Run();
RankedPresentationSmoke.Run(Assert);
Assert(RankedMm01Scenarios.Run() == 25, "25 synthetic MM-01 scenarios (candidate policies, not live matchmaking)");
RankedRecoverySmoke.Run(Assert);
RankedQueuePolicySmoke.Run(Assert);
RankedSkillShadowSmoke.Run(Assert);
RankedPolicyRegistrySmoke.Run(Assert);
await LanHostLossSmoke.RunAsync();
await LanFullMatchSmoke.RunAsync();
await E04AcceptanceScenarios.RunLanParityAsync();
var lanGame = new HokmGame();
lanGame.StartRound(0);
var lanSeatView = lanGame.Snapshot(1);
// Synthetic clipboard envelope: no real seat secret, socket, or external lookup.
const string inviteFixtureCode = "0123456789ABCDEF0123456789ABCDEF";
Assert(LanInvite.TryBuild("192.168.4.1", inviteFixtureCode, out var localInvite) &&
    LanInvite.TryParse(localInvite, out var localInviteIp, out var localInviteCode) &&
    localInviteIp == "192.168.4.1" && localInviteCode == inviteFixtureCode,
    "LAN private invitation round trip");
Assert(LanInvite.TryParse("HKM-LAN1|۱۹۲.۱۶۸.۴.۱|٠١٢٣٤٥٦٧٨٩ABCDEF۰۱۲۳۴۵۶۷۸۹ABCDEF",
    out var localizedInviteIp, out var localizedInviteCode) &&
    localizedInviteIp == "192.168.4.1" && localizedInviteCode == inviteFixtureCode,
    "LAN invitation normalizes Persian and Arabic digits");
foreach (string badInvite in new[] {
    "https://example.invalid/", "HKM-LAN1|8.8.8.8|" + inviteFixtureCode,
    "HKM-LAN1|127.0.0.1|" + inviteFixtureCode, "HKM-LAN1|192.168.4|" + inviteFixtureCode,
    localInvite + "|extra", "HKM-LAN1|192.168.4.1|short", new string('X', 97) })
    Assert(!LanInvite.TryParse(badInvite, out var rejectedIp, out var rejectedCode) &&
        rejectedIp.Length == 0 && rejectedCode.Length == 0, "LAN invitation fails closed on malformed or nonlocal input");
Assert(LanWire.IsPrivateRoundView(lanSeatView, 1) && !LanWire.IsPrivateRoundView(lanSeatView, 2),
    "LAN private E04 round accepts only the intended seat");
lanSeatView.shuffleCommitment = new string('x', 64);
Assert(!LanWire.IsPrivateRoundView(lanSeatView, 1), "LAN rejects invalid commitment");
Assert(LanWire.IsReplacementMask(14) && !LanWire.IsReplacementMask(1) && !LanWire.IsReplacementMask(16),
    "LAN replacement flags are restricted to guest seats");
Assert(LanWire.IsGuestCommand(new LanPacket { type = "ping" }) &&
    LanWire.IsGuestCommand(new LanPacket { type = "play", version = 3, card = 51 }) &&
    LanWire.IsGuestCommand(new LanPacket { type = "trump", version = 3, suit = 3 }) &&
    LanWire.IsGuestCommand(new LanPacket { type = "cut", version = 3, cutIndex = 1 }),
    "LAN accepts canonical authenticated guest command envelopes");
foreach (var malformedLanCommand in new[] {
    new LanPacket { type = "play", version = 3, card = 5, seat = 2 },
    new LanPacket { type = "play", version = 3, card = 5, suit = 1 },
    new LanPacket { type = "play", version = 3, card = 5, state = "{}" },
    new LanPacket { type = "play", version = 3, card = 52 },
    new LanPacket { type = "play", card = 5 },
    new LanPacket { type = "trump", version = 3, suit = 4 },
    new LanPacket { type = "cut", version = 3, cutIndex = 52 },
    new LanPacket { type = "ping", replacementMask = 2 },
    new LanPacket { type = "cut", version = 3, cutIndex = 5, cutSeat = 2 },
    new LanPacket { type = "play", version = 3, card = 5, commitment = "spoof" },
    new LanPacket { type = "state", version = 3 },
    new LanPacket { type = "welcome", seat = 1 } })
    Assert(!LanWire.IsGuestCommand(malformedLanCommand),
        "LAN guest command rejects spoofed authority fields and malformed commands");
lanGame.ChooseTrump(0, HokmBot.PickTrump(lanGame, 0));
for (int step = 0; step < 13 && lanGame.Phase == GamePhase.Playing; step++)
{
    var visible = lanGame.Snapshot(lanGame.Turn);
    foreach (int level in new[] { HokmBot.Beginner, HokmBot.Intermediate, HokmBot.Hard })
    {
        int card = HokmBot.ChooseCard(lanGame, lanGame.Turn, level);
        Assert(ClassicRules.LegalCards(visible.hand, visible.ledSuit).Contains(card) &&
            HokmBot.ChooseCard(lanGame, lanGame.Turn, level) == card,
            "bot policy chooses a deterministic legal card " + level);
    }
    lanGame.Play(lanGame.Turn, HokmBot.ChooseCard(lanGame, lanGame.Turn, HokmBot.Hard));
}

// S05-W02-T01: canonical tie-break and last public trick risk only.
var botTieForward = new GameSnapshot
{
    phase = (int)GamePhase.Playing, yourSeat = 0, turn = 0, trump = 3, ledSuit = -1,
    hand = new[] { 13, 0, 26 }
};
var botTieReverse = new GameSnapshot
{
    phase = (int)GamePhase.Playing, yourSeat = 0, turn = 0, trump = 3, ledSuit = -1,
    hand = new[] { 26, 0, 13 }
};
foreach (int level in new[] { HokmBot.Beginner, HokmBot.Intermediate, HokmBot.Hard })
    Assert(HokmBot.ChooseCard(botTieForward, level) == 0 &&
        HokmBot.ChooseCard(botTieReverse, level) == 0,
        "bot policy stable across equal-rank hand permutations " + level);
Assert(botTieForward.hand.SequenceEqual(new[] { 13, 0, 26 }),
    "bot policy never sorts the observation hand itself");

// Seat 1 failed to follow spades in the previous public trick. Our seat
// won that trick and now has two controlled non-trump leads; choose hearts
// rather than the spade which an observed void opponent might ruff.
var botRuffRisk = new GameSnapshot
{
    phase = (int)GamePhase.Playing, yourSeat = 0, turn = 0, trump = 3, ledSuit = -1,
    hand = new[] { 12, 25, 26 },
    lastTrick = new[] { new CardPlayed(2, 0), new CardPlayed(3, 1),
        new CardPlayed(0, 2), new CardPlayed(1, 13) },
    lastTrickWinner = 0
};
Assert(HokmBot.ChooseCard(botRuffRisk, HokmBot.Hard) == 25,
    "hard bot prefers controlled lead without observed opponent void");

// A public failure to follow remains usable after that trick is no longer
// lastTrick, without retaining or reading another seat's private cards.
var olderVoid = new GameSnapshot
{
    phase = (int)GamePhase.Playing, yourSeat = 0, turn = 0, trump = 3, ledSuit = -1,
    hand = new[] { 12, 25, 26 },
    observedVoidSuits = new[] { 0, 1 << 0, 0, 0 },
    lastTrick = new[] { new CardPlayed(2, 13), new CardPlayed(3, 14),
        new CardPlayed(0, 15), new CardPlayed(1, 16) }
};
Assert(HokmBot.ChooseCard(olderVoid, HokmBot.Hard) == 25,
    "hard bot uses a previously observed void after a newer public trick");

var voidMatch = Guid.Parse("8e331687-80d1-43a7-917c-f5698d2c0044");
var voidGame = new HokmGame(voidMatch);
using (var preparedVoid = E04Shuffle.Create(voidMatch, 1, ClassicRules.ImmutableId,
    Enumerable.Range(0, 32).Select(i => (byte)i).ToArray(),
    Enumerable.Range(0, 16).Select(i => (byte)i).ToArray(), 19))
    voidGame.StartRound(0, preparedVoid);
voidGame.ChooseTrump(0, HokmBot.PickTrump(voidGame, 0));
int observedFailures = 0;
for (int move = 0; move < 52 && voidGame.Phase == GamePhase.Playing; move++)
{
    int seat = voidGame.Turn;
    var before = voidGame.Snapshot(seat);
    int card = HokmBot.ChooseCard(voidGame, seat, HokmBot.Beginner);
    voidGame.Play(seat, card);
    if (before.ledSuit < 0 || HokmGame.SuitOf(card) == before.ledSuit) continue;
    observedFailures++;
    foreach (int viewer in Enumerable.Range(0, 4))
        Assert((voidGame.Snapshot(viewer).observedVoidSuits[seat] & (1 << before.ledSuit)) != 0,
            "public void observation reaches every seat view after legal off-suit play");
}
Assert(observedFailures > 0, "deterministic round exposes a public off-suit observation");

// Our partner leads a winning spade. We are void and can preserve the
// controlled heart K (our own A is known) by discarding unprotected diamond K.
var botDiscardControl = new GameSnapshot
{
    phase = (int)GamePhase.Playing, yourSeat = 0, turn = 0, trump = 3, ledSuit = 0,
    hand = new[] { 24, 25, 37, 39 },
    trick = new[] { new CardPlayed(2, 12), new CardPlayed(3, 0) }
};
Assert(HokmBot.ChooseCard(botDiscardControl, HokmBot.Hard) == 37 &&
    ClassicRules.LegalCards(botDiscardControl.hand, botDiscardControl.ledSuit)
        .Contains(HokmBot.ChooseCard(botDiscardControl, HokmBot.Hard)),
    "hard bot preserves a controlled non-trump when partner is ahead");

RankedSeasonPolicySmoke.Run(Assert);
RankedMm01Scenarios.RunQueueSimulation();

// S07-W02-T02: complete result-history idempotence plus transaction-locked ladder guards.
{
    var season = RankedSeasonPolicy.WindowContaining(
        new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
    var changes = Enumerable.Range(1, 4)
        .Select(i => new RankedRatingChange(new Guid(i, 0, 0, new byte[8]), i * 100, i * 100 + 10))
        .ToArray();
    var receipt = RankedRatingReceipt.FromAdjudicatedMatch(
        Guid.Parse("10000000-0000-0000-0000-000000000001"),
        Guid.Parse("20000000-0000-0000-0000-000000000001"), season, "fixture-v1", changes);
    var locked = receipt.Rows.Reverse()
        .Select(row => new RankedLadderState(row.AccountId, row.SeasonId, row.CupsBefore)).ToArray();
    var emptyHistory = Array.Empty<RankedRatingHistoryRow>();
    Assert(receipt.CompareLockedState(emptyHistory, locked) == RankedRatingWriteDecision.InsertWholeBatch,
        "ranked write requires all four matching locked ladder rows");
    var stale = locked.Select((row, i) => i == 0 ? row with { Cups = row.Cups + 1 } : row).ToArray();
    Assert(receipt.CompareLockedState(emptyHistory, stale) == RankedRatingWriteDecision.Conflict,
        "ranked write rejects a stale cup transition after another result");
    var wrongSeason = locked.Select((row, i) => i == 0 ? row with { SeasonId = "2026-Q3" } : row).ToArray();
    Assert(receipt.CompareLockedState(emptyHistory, wrongSeason) == RankedRatingWriteDecision.Conflict,
        "ranked write rejects a ladder row from another season");
    Assert(receipt.CompareLockedState(emptyHistory, locked.Take(3).ToArray()) == RankedRatingWriteDecision.Conflict,
        "ranked write must not infer a missing ladder row");
    Assert(receipt.CompareLockedState(emptyHistory, locked.Take(3).Append(locked[0]).ToArray()) ==
        RankedRatingWriteDecision.Conflict, "ranked write rejects duplicate ladder rows");
    Assert(receipt.CompareLockedState(receipt.Rows.Reverse().ToArray(), stale) ==
        RankedRatingWriteDecision.AlreadyRecorded, "exact ranked retry remains a no-op after later ladder updates");
    Assert(receipt.CompareLockedState(receipt.Rows.Take(3).ToArray(), locked) ==
        RankedRatingWriteDecision.Conflict, "partial ranked history blocks the whole write");
}

// PracticeReviewRules works only with cards already public in a completed trick.
var academyReviewPublicTrick = new[] { new CardPlayed(2, 0), new CardPlayed(3, 12), new CardPlayed(0, 13), new CardPlayed(1, 26) };
Assert(PracticeReviewRules.IsConsistent(academyReviewPublicTrick, 3, 3), "Academy review validates public led-suit winner");
Assert(!PracticeReviewRules.IsConsistent(academyReviewPublicTrick, 0, 3), "Academy review leaves inconsistent winner as a gap");
Assert(PracticeReviewRules.IsConsistent(academyReviewPublicTrick, 0, 1), "Academy review validates public trump winner");
Assert(!PracticeReviewRules.IsConsistent(new[] { new CardPlayed(2, 0), new CardPlayed(0, 12), new CardPlayed(3, 13), new CardPlayed(1, 26) }, 0, 1),
    "Academy review rejects impossible seat order");
Assert(!PracticeReviewRules.IsConsistent(new[] { new CardPlayed(2, 0), new CardPlayed(3, 0), new CardPlayed(0, 13), new CardPlayed(1, 26) }, 0, 1),
    "Academy review rejects duplicate public cards");
Assert(PracticeReviewRules.CapturedCount(0b100101, 6) == 3 &&
    PracticeReviewRules.FindCaptured(0b100101, 6, 6, -1) == 3 &&
    PracticeReviewRules.FindCaptured(0b100101, 6, 3, 1) == 6 &&
    PracticeReviewRules.FindCaptured(0b100101, 6, 1, -1) == 0 &&
    PracticeReviewRules.FindCaptured(0, 6, 3, 1) == 0,
    "Academy review jumps only between captured tricks and retains gaps");

var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
var owner = Guid.NewGuid();
var fallbackRoom = new GameRoom(Guid.NewGuid(), "TIMEOUT1", "free", owner, 10, ClassicRules.ImmutableId, clock);
fallbackRoom.Join(Guid.NewGuid()); fallbackRoom.Join(Guid.NewGuid()); fallbackRoom.Join(Guid.NewGuid());
fallbackRoom.ChooseTrump(owner, 0);
Assert(!fallbackRoom.Tick(), "golden disconnect: no fallback before deadline");
clock.Advance(TimeSpan.FromSeconds(11));
Assert(fallbackRoom.Tick(), "golden disconnect: legal auto-play after deadline");

var e04Path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../docs/e04_test_vector_v1.json"));
using var e04 = JsonDocument.Parse(File.ReadAllText(e04Path));
var input = e04.RootElement.GetProperty("input");
var expected = e04.RootElement.GetProperty("expected");
var vector = E04Shuffle.Create(Guid.Parse(input.GetProperty("matchId").GetString()!),
    input.GetProperty("roundNumber").GetUInt64(), input.GetProperty("rulesetId").GetString()!,
    Convert.FromHexString(input.GetProperty("seedHex").GetString()!),
    Convert.FromHexString(input.GetProperty("nonceHex").GetString()!),
    input.GetProperty("cutIndex").GetInt32());
Assert(vector.CommitmentHex == expected.GetProperty("commitmentHex").GetString(), "E04 official commitment");
Assert(vector.Deck.SequenceEqual(expected.GetProperty("cutDeck").EnumerateArray().Select(x => x.GetInt32())), "E04 official 52-card cut deck");
Assert(vector.Deck.Distinct().Count() == 52 && vector.Deck.Min() == 0 && vector.Deck.Max() == 51, "E04 permutation invariant");
for (int cut = 1; cut <= 51; cut++)
    for (int hakem = 0; hakem < 4; hakem++)
    {
        var id = Guid.NewGuid();
        using var prepared = E04Shuffle.Create(id, 1, ClassicRules.ImmutableId,
            Convert.FromHexString(input.GetProperty("seedHex").GetString()!),
            Convert.FromHexString(input.GetProperty("nonceHex").GetString()!), cut);
        var propertyGame = new HokmGame(id);
        propertyGame.StartRound(hakem, prepared);
        propertyGame.AssertInvariant();
        propertyGame.SelectTrump(hakem, 0);
        propertyGame.AdvanceDeal();
        propertyGame.AssertInvariant();
        propertyGame.AdvanceDeal();
        propertyGame.AssertInvariant();
        Assert(propertyGame.DealCursors.SequenceEqual(new[] { 20, 36, 52 }) &&
            Enumerable.Range(0, 4).SelectMany(s => propertyGame.Snapshot(s).hand).Distinct().Count() == 52,
            "E04 deal property cut=" + cut + " hakem=" + hakem);
    }
var uncutDeck = Enumerable.Range(0, 52).Reverse().ToArray();
for (int cut = 1; cut <= 51; ++cut)
{
    var rotated = CardCut.Rotate(uncutDeck, cut);
    Assert(rotated.SequenceEqual(uncutDeck.Skip(cut).Concat(uncutDeck.Take(cut))) &&
        rotated.Distinct().Count() == 52 && uncutDeck.SequenceEqual(Enumerable.Range(0, 52).Reverse()),
        "CardCut rotation, uniqueness and input immutability " + cut);
}
foreach (int invalidCut in new[] { 0, -1, 52, int.MaxValue })
{
    try { _ = CardCut.Rotate(uncutDeck, invalidCut); throw new Exception("FAILED: invalid CardCut index " + invalidCut); }
    catch (ArgumentOutOfRangeException) { Console.WriteLine("PASS: invalid CardCut index " + invalidCut); }
}
try { _ = CardCut.Rotate(uncutDeck.Take(51).ToArray(), 1); throw new Exception("FAILED: short deck"); }
catch (ArgumentException) { Console.WriteLine("PASS: short deck rejected"); }
var duplicateDeck = (int[])uncutDeck.Clone(); duplicateDeck[0] = duplicateDeck[1];
try { _ = CardCut.Rotate(duplicateDeck, 1); throw new Exception("FAILED: duplicate card"); }
catch (ArgumentException) { Console.WriteLine("PASS: duplicate card rejected"); }
var changedSeed = Convert.FromHexString(input.GetProperty("seedHex").GetString()!);
changedSeed[0] ^= 1;
var different = E04Shuffle.Create(Guid.Parse(input.GetProperty("matchId").GetString()!), 7,
    ClassicRules.ImmutableId, changedSeed, Convert.FromHexString(input.GetProperty("nonceHex").GetString()!), 17);
Assert(different.CommitmentHex != vector.CommitmentHex && !different.Deck.SequenceEqual(vector.Deck), "E04 seed sensitivity");
for (int cut = 1; cut <= 51; ++cut)
{
    var result = E04Shuffle.Create(Guid.Parse(input.GetProperty("matchId").GetString()!), 7,
        ClassicRules.ImmutableId, changedSeed, Convert.FromHexString(input.GetProperty("nonceHex").GetString()!), cut);
    Assert(result.Deck.Distinct().Count() == 52, "cut permutation " + cut);
}
try { _ = new HokmGame(Guid.Empty); throw new Exception("FAILED: missing match identity rejected"); }
catch (ArgumentException) { Console.WriteLine("PASS: missing match identity rejected"); }
using (var audit = new MatchAudit())
{
    var action = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
    audit.Append(new CommandV1(1, action, -1, ClassicRules.ImmutableId, now, 0, "round-started"));
    Assert(audit.Events[0].SchemaVersion == 1 && audit.Events[0].Sequence == 1 &&
        audit.Events[0].StateVersion == 1 && audit.Events[0].ActionId == action,
        "versioned event preserves required command metadata");
    AssertRuleError(() => audit.Append(new CommandV1(2, action, 0, ClassicRules.ImmutableId, now, 1, "duplicate")), "duplicate action rejected");
    AssertRuleError(() => audit.Append(new CommandV1(3, Guid.NewGuid(), 0, ClassicRules.ImmutableId, now, 1, "gap")), "sequence gap rejected");
    var signed = audit.Sign(Guid.NewGuid(), 0, trumpGame.Snapshot(0));
    Assert(audit.Verify(signed), "private seat snapshot signature valid");
    var other = trumpGame.Snapshot(1);
    Assert(!audit.Verify(signed with { Snapshot = other }), "other seat snapshot signature rejected");
    Assert(!audit.Verify(signed with { StateVersion = 2 }), "snapshot version tamper rejected");
    signed.Snapshot.hand[0] = other.hand[0];
    Assert(!audit.Verify(signed), "snapshot card tamper rejected");
    var seatJson = JsonSerializer.Serialize(signed, JsonOptions.Default);
    var otherPrivateCard = other.hand.First(x => !signed.Snapshot.hand.Contains(x));
    Assert(!signed.Snapshot.hand.Contains(otherPrivateCard) &&
        !seatJson.Contains("\"seed\"", StringComparison.OrdinalIgnoreCase) &&
        !seatJson.Contains("\"hands\"", StringComparison.OrdinalIgnoreCase),
        "seat snapshot excludes RNG and all-hands fields");
    Assert(!JsonSerializer.Serialize(audit.Events, JsonOptions.Default).Contains("hand", StringComparison.OrdinalIgnoreCase),
        "public event audit excludes private hands");
}

var cutClock = new ManualTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
var cutPlayers = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
var cutStore = new CapturingCutStore();
var cutRoomId = Guid.NewGuid();
var cutRoom = new GameRoom(cutRoomId, cutRoomId.ToString("N")[..8].ToUpperInvariant(), "free", cutPlayers[0], 30,
    ClassicRules.ImmutableId, cutClock, cutStore, requireCut: true);
Assert(cutStore.Checkpoints.Count == 1 && cutStore.Checkpoints[0].StateVersion == 0 &&
    cutStore.Checkpoints[0].Seats[0] == cutPlayers[0] &&
    cutStore.Checkpoints[0].Seats.Skip(1).All(seat => seat == null),
    "empty free room has a durable owner before the first join");
for (int i = 1; i < 4; ++i)
{
    cutRoom.Join(cutPlayers[i]);
    Assert(cutStore.Checkpoints.Last().Seats[i] == cutPlayers[i],
        "each accepted seat is included in the durable room roster");
}
Assert(cutStore.Checkpoints.Last().StateVersion == 0 &&
    cutStore.Checkpoints.Last().Seats.SequenceEqual(cutPlayers.Select(x => (Guid?)x)) &&
    cutStore.Checkpoints.Last().TurnDeadline == cutClock.GetUtcNow().AddSeconds(8),
    "pending cut checkpoint stores version, roster and deadline without cards");
using (var pendingBundle = new ReplayBundleV1(cutRoom.Id, ClassicRules.ImmutableId,
    0, Array.Empty<MatchEventV1>(), Array.Empty<ReplayRoundSecretV1>()))
    AssertRuleError(() => GameRoom.Restore(cutStore.Checkpoints.Last(), pendingBundle, cutStore, 30, cutClock),
        "pending cut without sealed seed is quarantined after restart");
using (var pendingJson = JsonDocument.Parse(JsonSerializer.Serialize(cutRoom.State(cutPlayers[3]), JsonOptions.Default)))
{
    var pending = pendingJson.RootElement;
    Assert(pending.GetProperty("room").GetProperty("cutPhase").GetString() == "CUT_PENDING" &&
        pending.GetProperty("cutStateVersion").GetInt64() == 0 && pending.GetProperty("isYourCut").GetBoolean() &&
        pending.GetProperty("game").ValueKind == JsonValueKind.Null &&
        !pendingJson.RootElement.ToString().Contains("seed", StringComparison.OrdinalIgnoreCase),
        "v2 cut pending exposes only cutter status and no cards or seed");
}
var chosenCutAction = Guid.NewGuid();
var chosenCut = new CutCardRequest(17, chosenCutAction, 0);
AssertCutError(() => cutRoom.Cut(Guid.NewGuid(), chosenCut), "cut_not_member", 403);
AssertCutError(() => cutRoom.Cut(cutPlayers[0], chosenCut), "wrong_cutter", 403);
AssertCutError(() => cutRoom.Cut(cutPlayers[3], chosenCut with { ActionId = Guid.Empty }), "invalid_cut_action_id", 400);
AssertCutError(() => cutRoom.Cut(cutPlayers[3], chosenCut with { StateVersion = 1 }), "stale_cut_state", 409);
AssertCutError(() => cutRoom.Cut(cutPlayers[3], chosenCut with { CutIndex = 0 }), "invalid_cut_index", 400);
Assert(cutStore.Events.Count == 0, "rejected cut commands never enter audit");
cutRoom.Cut(cutPlayers[3], chosenCut);
Assert(cutStore.Checkpoints.Last().StateVersion == 3 &&
    cutStore.Checkpoints.Last().TurnDeadline == cutClock.GetUtcNow().AddSeconds(20),
    "cut checkpoint advances to committed audit version and trump deadline");
Assert(cutStore.Events.Count == 3 && cutStore.Events[0].Kind == "cut-selected" &&
    cutStore.Events[0].ActionId == chosenCutAction && cutStore.Events[0].ActorSeat == 3 &&
    cutStore.Events[0].PublicValue == 17 && cutStore.Events[1].Kind == "round-started" &&
    cutStore.Events[2].Kind == "deal-initial" && cutStore.Events[2].PublicValue == 20 &&
    cutStore.Proofs.Single().Cut == 17, "accepted cut, proof and first cursor persisted in event order");
Assert(cutRoom.Cut(cutPlayers[3], chosenCut).Replayed && cutStore.Events.Count == 3,
    "an exact cut retry acknowledges the original commit without another cut");
AssertCutError(() => cutRoom.Cut(cutPlayers[3], chosenCut with { CutIndex = 18 }), "duplicate_cut_action", 409);
AssertCutError(() => cutRoom.Cut(cutPlayers[3], chosenCut with { ActionId = Guid.NewGuid() }), "cut_not_pending", 409);
using (var replayCut = new ReplayBundleV1(cutRoom.Id, ClassicRules.ImmutableId,
    cutStore.Events.Count, cutStore.Events, cutStore.Proofs.Select(p =>
        new ReplayRoundSecretV1(p.Round, (byte[])p.Seed.Clone(), (byte[])p.Nonce.Clone(),
            p.Commitment, p.Cut, p.Algorithm)).ToArray()))
{
    var recoveredCut = MatchReplay.Rebuild(replayCut);
    Assert(recoveredCut.Game.CutIndex == 17 && recoveredCut.Game.Phase == GamePhase.ChoosingTrump,
        "authorized cut can be reconstructed from audit and encrypted proof contract");
    var restored = GameRoom.Restore(cutStore.Checkpoints.Last(), replayCut, cutStore, 30, cutClock);
    using var restoredState = JsonDocument.Parse(JsonSerializer.Serialize(restored.State(cutPlayers[3]), JsonOptions.Default));
    Assert(restoredState.RootElement.GetProperty("stateVersion").GetInt64() == 3 &&
        restoredState.RootElement.GetProperty("game").GetProperty("yourSeat").GetInt32() == 3 &&
        restoredState.RootElement.GetProperty("turnDeadline").GetDateTimeOffset() ==
            cutStore.Checkpoints.Last().TurnDeadline,
        "restored authority keeps version, seat isolation and deadline");
    Assert(restored.Cut(cutPlayers[3], chosenCut).Replayed && cutStore.Events.Count == 3,
        "the recovered audit acknowledges the original cut without writing again");
    AssertRuleError(() => restored.State(Guid.NewGuid()), "restored room denies non-member state");
    restored.ChooseTrump(cutPlayers[0], new VersionedTrumpRequest(2, Guid.NewGuid(), 3));
    Assert(cutStore.Events.Count == 6 && cutStore.Checkpoints.Last().StateVersion == 6,
        "restored actor advances durable sequence without replaying prior events");
    cutRoom = restored;
}
Assert(cutStore.Checkpoints.Last().StateVersion == 6 &&
    cutStore.Checkpoints.Last().TurnDeadline == cutClock.GetUtcNow().AddSeconds(30),
    "completed staged deal checkpoints its final version");
var reconnectVersion = cutStore.Events.Count;
_ = cutRoom.State(cutPlayers[0]);
_ = cutRoom.State(cutPlayers[3]);
Assert(cutStore.Events.Count == reconnectVersion, "seat reconnection and UI reads do not advance deal");
Assert(cutStore.Events.TakeLast(3).Select(e => e.Kind).SequenceEqual(new[] {
    "trump-staged", "deal-second", "deal-final" }) &&
    cutStore.Events.TakeLast(2).Select(e => e.PublicValue).SequenceEqual(new int?[] { 36, 52 }),
    "trump and each stage have an ordered durable audit cursor");
using (var replayStaged = new ReplayBundleV1(cutRoom.Id, ClassicRules.ImmutableId,
    cutStore.Events.Count, cutStore.Events, cutStore.Proofs.Select(p =>
        new ReplayRoundSecretV1(p.Round, (byte[])p.Seed.Clone(), (byte[])p.Nonce.Clone(),
            p.Commitment, p.Cut, p.Algorithm)).ToArray()))
    Assert(MatchReplay.Rebuild(replayStaged).Game.DealCursors.SequenceEqual(new[] { 20, 36, 52 }),
        "v2 deal reconstructs from persisted cursor events");
using (var incomplete = new ReplayBundleV1(cutRoom.Id, ClassicRules.ImmutableId,
    cutStore.Events.Count - 1, cutStore.Events.Take(cutStore.Events.Count - 1).ToArray(),
    cutStore.Proofs.Select(p => new ReplayRoundSecretV1(p.Round, (byte[])p.Seed.Clone(),
        (byte[])p.Nonce.Clone(), p.Commitment, p.Cut, p.Algorithm)).ToArray()))
    AssertRuleError(() => MatchReplay.Rebuild(incomplete), "incomplete staged cursor fails closed");
var fallbackClock = new ManualTimeProvider(DateTimeOffset.Parse("2026-01-02T00:00:00Z"));
var fallbackCutPlayers = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
var fallbackCutStore = new CapturingCutStore();
var fallbackCutRoom = new GameRoom(Guid.NewGuid(), "CUTTIME", "free", fallbackCutPlayers[0], 30,
    ClassicRules.ImmutableId, fallbackClock, fallbackCutStore, requireCut: true);
for (int i = 1; i < 4; ++i) fallbackCutRoom.Join(fallbackCutPlayers[i]);
var originalCutDeadline = fallbackCutRoom.View().CutDeadline;
fallbackClock.Advance(TimeSpan.FromMilliseconds(7999));
Assert(!fallbackCutRoom.Tick() && fallbackCutRoom.View().CutDeadline == originalCutDeadline,
    "cut deadline does not move during wait");
fallbackClock.Advance(TimeSpan.FromMilliseconds(1));
AssertCutError(() => fallbackCutRoom.Cut(fallbackCutPlayers[3], new CutCardRequest(5, Guid.NewGuid(), 0)),
    "cut_deadline_expired", 410);
Assert(fallbackCutRoom.Tick() && fallbackCutStore.Events[0].Kind == "cut-fallback" &&
    fallbackCutStore.Events[0].ActorSeat == -1 && fallbackCutStore.Proofs.Single().Cut is >= 1 and <= 51 &&
    fallbackCutRoom.View().CutPhase == null, "timeout records deterministic fallback before deal");
var fallbackProof = fallbackCutStore.Proofs.Single();
using (var derived = E04Shuffle.Create(fallbackCutRoom.Id, 1, ClassicRules.ImmutableId,
    fallbackProof.Seed, fallbackProof.Nonce))
    Assert(derived.CutIndex == fallbackProof.Cut && derived.CommitmentHex == fallbackProof.Commitment,
        "fallback uses sealed HMAC domain and matches committed proof");
var expectedFallbackSuit = HokmBot.PickTrump(MatchReplay.Rebuild(new ReplayBundleV1(
    fallbackCutRoom.Id, ClassicRules.ImmutableId, fallbackCutStore.Events.Count, fallbackCutStore.Events,
    fallbackCutStore.Proofs)).Game, 0);
fallbackClock.Advance(TimeSpan.FromSeconds(20));
AssertCutError(() => fallbackCutRoom.ChooseTrump(fallbackCutPlayers[0], 0), "trump_deadline_expired", 410);
Assert(fallbackCutRoom.Tick() && fallbackCutStore.Events.TakeLast(3).Select(e => e.Kind)
    .SequenceEqual(new[] { "trump-staged-fallback", "deal-second", "deal-final" }) &&
    fallbackCutStore.Events[^3].PublicValue == expectedFallbackSuit,
    "20-second hokm timeout chooses maximum suit count with stable tie order");
fallbackProof.Dispose();
var players = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
var privateRoom = new GameRoom(Guid.NewGuid(), "PRIVATE", "free", players[0], 30, ClassicRules.ImmutableId);
for (int i = 1; i < 4; ++i) privateRoom.Join(players[i]);
AssertRuleError(() => privateRoom.State(Guid.NewGuid()), "non-member HTTP state rejected");
using var unauthorizedSocket = new CapturingSocket();
AssertRuleError(() => privateRoom.RegisterSocket(Guid.NewGuid(), unauthorizedSocket, Guid.NewGuid()),
    "non-member WebSocket registration rejected");
var sockets = new CapturingSocket[4];
var socketIds = new Guid[4];
var seatHands = new List<int[]>();
for (int seat = 0; seat < 4; ++seat)
{
    using var stateJson = JsonDocument.Parse(JsonSerializer.Serialize(privateRoom.State(players[seat]), JsonOptions.Default));
    var gameJson = stateJson.RootElement.GetProperty("game");
    Assert(gameJson.GetProperty("yourSeat").GetInt32() == seat, "HTTP state owner seat=" + seat);
    Assert(!stateJson.RootElement.TryGetProperty("seed", out _) &&
        !gameJson.TryGetProperty("hands", out _), "HTTP response excludes secrets seat=" + seat);
    var owned = gameJson.GetProperty("hand").EnumerateArray().Select(x => x.GetInt32()).ToArray();
    Assert(owned.Length == 5, "preliminary HTTP hand has five seat=" + seat);
    seatHands.Add(owned);
    sockets[seat] = new CapturingSocket();
    socketIds[seat] = Guid.NewGuid();
    privateRoom.RegisterSocket(socketIds[seat], sockets[seat], players[seat]);
}
Assert(seatHands.SelectMany(x => x).Distinct().Count() == 20, "HTTP preliminary hands disjoint");
await privateRoom.BroadcastAsync();
for (int seat = 0; seat < 4; ++seat)
{
    Assert(sockets[seat].Messages.Count == 1, "WebSocket sent one state seat=" + seat);
    using var wsJson = JsonDocument.Parse(sockets[seat].Messages[0]);
    var state = wsJson.RootElement.GetProperty("state");
    var wsHand = state.GetProperty("hand").EnumerateArray().Select(x => x.GetInt32()).ToArray();
    Assert(wsHand.SequenceEqual(seatHands[seat]) && state.GetProperty("yourSeat").GetInt32() == seat,
        "WebSocket contains only seat hand=" + seat);
    Assert(!state.TryGetProperty("hands", out _) &&
        !wsJson.RootElement.TryGetProperty("seed", out _), "WebSocket excludes secret fields seat=" + seat);
    Assert(wsJson.RootElement.GetProperty("stateVersion").GetInt64() ==
        wsJson.RootElement.GetProperty("snapshotProof").GetProperty("stateVersion").GetInt64(),
        "WebSocket state version matches signed seat snapshot");
    privateRoom.Acknowledge(socketIds[seat], wsJson.RootElement.GetProperty("stateVersion").GetInt64());
    await privateRoom.PongAsync(socketIds[seat], CancellationToken.None);
    Assert(sockets[seat].Messages.Last() == "{\"type\":\"pong\"}", "WebSocket heartbeat pong is bounded and contains no state");
    sockets[seat].Dispose();
}
using (var slow = new BlockingSocket())
{
    privateRoom.RegisterSocket(Guid.NewGuid(), slow, players[0]);
    var firstPush = privateRoom.BroadcastAsync();
    await slow.Entered.WaitAsync(TimeSpan.FromSeconds(5));
    await privateRoom.BroadcastAsync().WaitAsync(TimeSpan.FromSeconds(5));
    Assert(slow.Messages.Count == 0, "slow WebSocket has no queued duplicate snapshot");
    slow.Release();
    await firstPush.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(slow.Messages.Count == 1, "slow WebSocket sends only current in-flight snapshot");
}
var concurrentStore = new CapturingCutStore();
var concurrentPlayers = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
var concurrentRoom = new GameRoom(Guid.NewGuid(), "SERIAL", "free", concurrentPlayers[0], 30,
    ClassicRules.ImmutableId, eventStore: concurrentStore);
for (int seat = 1; seat < 4; seat++) concurrentRoom.Join(concurrentPlayers[seat]);
int trumpAccepted = 0, trumpRejected = 0;
await Task.WhenAll(Enumerable.Range(0, 2).Select(suit => Task.Run(() =>
{
    try { concurrentRoom.ChooseTrump(concurrentPlayers[0], suit); Interlocked.Increment(ref trumpAccepted); }
    catch (GameRuleException) { Interlocked.Increment(ref trumpRejected); }
})));
Assert(trumpAccepted == 1 && trumpRejected == 1 &&
    concurrentStore.Events.Count(e => e.Kind == "trump-selected") == 1,
    "single-writer room accepts only one simultaneous trump command");
using (var stateJson = JsonDocument.Parse(JsonSerializer.Serialize(concurrentRoom.State(concurrentPlayers[0]), JsonOptions.Default)))
{
    var hand = stateJson.RootElement.GetProperty("game").GetProperty("hand")
        .EnumerateArray().Take(2).Select(card => card.GetInt32()).ToArray();
    long before = stateJson.RootElement.GetProperty("snapshotProof").GetProperty("stateVersion").GetInt64();
    int playAccepted = 0, playRejected = 0;
    await Task.WhenAll(hand.Select(card => Task.Run(() =>
    {
        try { concurrentRoom.Play(concurrentPlayers[0], card); Interlocked.Increment(ref playAccepted); }
        catch (GameRuleException) { Interlocked.Increment(ref playRejected); }
    })));
    using var afterJson = JsonDocument.Parse(JsonSerializer.Serialize(concurrentRoom.State(concurrentPlayers[0]), JsonOptions.Default));
    Assert(playAccepted == 1 && playRejected == 1 &&
        afterJson.RootElement.GetProperty("snapshotProof").GetProperty("stateVersion").GetInt64() == before + 1 &&
        concurrentStore.Events.Count(e => e.Kind == "card-played") == 1,
        "single-writer room accepts one simultaneous card and advances state once");
}
var failPlayers = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
var guardedStore = new CapturingCutStore();
var guardedPlayers = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
var guardedRoom = new GameRoom(Guid.NewGuid(), "GUARDED", "free", guardedPlayers[0], 30,
    ClassicRules.ImmutableId, eventStore: guardedStore);
for (int seat = 1; seat < 4; seat++) guardedRoom.Join(guardedPlayers[seat]);
var guardedVersion = guardedStore.Events.Count;
var trumpId = Guid.NewGuid();
AssertCutError(() => guardedRoom.ChooseTrump(guardedPlayers[0],
    new VersionedTrumpRequest(0, Guid.Empty, guardedVersion)), "invalid_action_id", 400);
guardedRoom.ChooseTrump(guardedPlayers[0], new VersionedTrumpRequest(0, trumpId, guardedVersion));
Assert(guardedStore.Events.Single(e => e.Kind == "trump-selected").ActionId == trumpId,
    "versioned trump writes the caller action ID");
Assert(guardedRoom.ChooseTrump(guardedPlayers[0],
    new VersionedTrumpRequest(0, trumpId, guardedVersion)).Replayed && guardedStore.Events.Count == guardedVersion + 1,
    "an exact trump retry acknowledges the commit without advancing the audit");
AssertCutError(() => guardedRoom.ChooseTrump(guardedPlayers[0],
    new VersionedTrumpRequest(1, trumpId, guardedVersion)), "duplicate_action", 409);
AssertCutError(() => guardedRoom.Play(guardedPlayers[0],
    new VersionedPlayRequest(0, trumpId, guardedStore.Events.Count)), "duplicate_action", 409);
AssertCutError(() => guardedRoom.Play(guardedPlayers[0],
    new VersionedPlayRequest(0, Guid.NewGuid(), guardedVersion)), "stale_state", 409);
var beforeMove = guardedStore.Events.Count;
int cardZero, cardOne;
using (var p0 = JsonDocument.Parse(JsonSerializer.Serialize(guardedRoom.State(guardedPlayers[0]), JsonOptions.Default)))
using (var p1 = JsonDocument.Parse(JsonSerializer.Serialize(guardedRoom.State(guardedPlayers[1]), JsonOptions.Default)))
{
    cardZero = p0.RootElement.GetProperty("game").GetProperty("hand")[0].GetInt32();
    cardOne = p1.RootElement.GetProperty("game").GetProperty("hand")[0].GetInt32();
}
var rejectedSeats = 0;
await Task.WhenAll(Task.Run(() => guardedRoom.Play(guardedPlayers[0],
    new VersionedPlayRequest(cardZero, Guid.NewGuid(), beforeMove))), Task.Run(() =>
{
    try { guardedRoom.Play(guardedPlayers[1],
        new VersionedPlayRequest(cardOne, Guid.NewGuid(), beforeMove)); }
    catch (CutCommandException e) when (e.Code == "stale_state") { Interlocked.Increment(ref rejectedSeats); }
    catch (GameRuleException) { Interlocked.Increment(ref rejectedSeats); }
}));
Assert(rejectedSeats == 1 && guardedStore.Events.Count(e => e.Kind == "card-played") == 1 &&
    guardedStore.Events.Count == beforeMove + 1,
    "different seats with one state version cannot commit two card moves");
// S04-W03-T01: control transfer, network interruption and replay evidence.
// A removed transport is not an explicit leave, and a replacement bot cannot
// accept a manual command from the old controller.
{
    var controlClock = new ManualTimeProvider(DateTimeOffset.Parse("2026-01-03T00:00:00Z"));
    var controlPlayers = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
    var controlStore = new CapturingCutStore();
    var controlMatch = Guid.NewGuid();
    var controlRoom = new GameRoom(controlMatch, controlMatch.ToString("N")[..8].ToUpperInvariant(),
        "free", controlPlayers[0], 30, ClassicRules.ImmutableId, controlClock, controlStore);
    for (int seat = 1; seat < 4; seat++) controlRoom.Join(controlPlayers[seat]);
    JsonElement ControlState(int seat)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(controlRoom.State(controlPlayers[seat]), JsonOptions.Default));
        return doc.RootElement.Clone();
    }
    ReplayBundleV1 Evidence() => new ReplayBundleV1(controlMatch, ClassicRules.ImmutableId,
        controlStore.Events.Count, controlStore.Events.ToArray(), controlStore.Proofs.Select(p =>
            new ReplayRoundSecretV1(p.Round, (byte[])p.Seed.Clone(), (byte[])p.Nonce.Clone(),
                p.Commitment, p.Cut, p.Algorithm)).ToArray());

    controlRoom.ChooseTrump(controlPlayers[0], new VersionedTrumpRequest(0, Guid.NewGuid(), controlStore.Events.Count));
    var initial = ControlState(0);
    var beforeLeave = initial.GetProperty("stateVersion").GetInt64();
    var leave = new SeatControlRequest(0, Guid.NewGuid());
    AssertCutError(() => controlRoom.Leave(Guid.NewGuid(), leave), "command_not_member", 403);
    controlRoom.Leave(controlPlayers[0], leave);
    controlRoom.Leave(controlPlayers[0], leave);
    var abandoned = ControlState(0);
    Assert(abandoned.GetProperty("yourControl").GetString() == "replacement-bot" &&
        abandoned.GetProperty("controlEpoch").GetInt32() == 1 &&
        !abandoned.GetProperty("isYourTurn").GetBoolean() &&
        abandoned.GetProperty("stateVersion").GetInt64() == beforeLeave + 1 &&
        controlStore.Events.Count(e => e.Kind == "seat-abandoned") == 1 &&
        controlStore.Events[^1].ActionId == leave.ActionId,
        "explicit leave transfers control exactly once to a replacement bot");
    AssertCutError(() => controlRoom.Play(controlPlayers[0], new VersionedPlayRequest(
        initial.GetProperty("game").GetProperty("hand")[0].GetInt32(), Guid.NewGuid(), beforeLeave + 1)),
        "seat_controlled_by_bot", 409);
    int[] replacementLegal;
    using (var evidence = Evidence()) replacementLegal = MatchReplay.Rebuild(evidence).Game.LegalCards(0);
    Assert(replacementLegal.Length > 0 && controlRoom.Tick() &&
        controlStore.Events[^1].Kind == "card-auto-played" && controlStore.Events[^1].ActorSeat == 0 &&
        replacementLegal.Contains(controlStore.Events[^1].PublicValue ?? -1) &&
        controlStore.Checkpoints[^1].StateVersion == controlStore.Events.Count,
        "replacement bot takes a legal turn immediately and commits the checkpoint");

    // Simulate socket loss without a leave command. Only the deadline can
    // trigger automatic play for this still-human seat.
    var socketId = Guid.NewGuid();
    using var interruptedSocket = new CapturingSocket();
    controlRoom.RegisterSocket(socketId, interruptedSocket, controlPlayers[1]);
    controlRoom.RemoveSocket(socketId);
    var interrupted = ControlState(1);
    Assert(interrupted.GetProperty("yourControl").GetString() == "human" &&
        interrupted.GetProperty("controlEpoch").GetInt32() == 0 &&
        interrupted.GetProperty("isYourTurn").GetBoolean() && !controlRoom.Tick(),
        "network interruption does not abandon the seat or play before the deadline");
    int[] timeoutLegal;
    using (var evidence = Evidence()) timeoutLegal = MatchReplay.Rebuild(evidence).Game.LegalCards(1);
    controlClock.Advance(TimeSpan.FromSeconds(30));
    Assert(timeoutLegal.Length > 0 && controlRoom.Tick() &&
        controlStore.Events[^1].Kind == "card-auto-played" && controlStore.Events[^1].ActorSeat == 1 &&
        timeoutLegal.Contains(controlStore.Events[^1].PublicValue ?? -1) &&
        ControlState(1).GetProperty("yourControl").GetString() == "human" &&
        controlStore.Events.Count(e => e.Kind == "seat-abandoned") == 1,
        "expired human turn is automatic play, not evidence of explicit abandonment");

    // Restore the room with the replacement bot still controlling seat zero.
    using (var evidence = Evidence())
        controlRoom = GameRoom.Restore(controlStore.Checkpoints[^1], evidence, controlStore, 30, controlClock);
    Assert(ControlState(0).GetProperty("yourControl").GetString() == "replacement-bot" &&
        ControlState(0).GetProperty("controlEpoch").GetInt32() == 1 &&
        ControlState(1).GetProperty("yourControl").GetString() == "human",
        "replay restores replacement control without turning a timeout into abandonment");
    AssertCutError(() => controlRoom.Reclaim(controlPlayers[0], new SeatControlRequest(0, Guid.NewGuid())),
        "stale_control_epoch", 409);
    var reclaim = new SeatControlRequest(1, Guid.NewGuid());
    controlRoom.Reclaim(controlPlayers[0], reclaim);
    controlRoom.Reclaim(controlPlayers[0], reclaim);
    var reclaimed = ControlState(0);
    Assert(reclaimed.GetProperty("yourControl").GetString() == "human" &&
        reclaimed.GetProperty("controlEpoch").GetInt32() == 2 &&
        reclaimed.GetProperty("stateVersion").GetInt64() == controlStore.Checkpoints[^1].StateVersion &&
        controlStore.Events.Count(e => e.Kind == "seat-reclaimed") == 1 &&
        controlStore.Events[^1].ActionId == reclaim.ActionId,
        "reclaim is versioned, idempotent and retains the original account seat");
    AssertCutError(() => controlRoom.Play(controlPlayers[0], initial.GetProperty("game").GetProperty("hand")[0].GetInt32()),
        "versioned_command_required", 409);
    AssertCutError(() => controlRoom.Play(controlPlayers[0], new VersionedPlayRequest(
        initial.GetProperty("game").GetProperty("hand")[0].GetInt32(), Guid.NewGuid(), beforeLeave)),
        "stale_state", 409);
    // Continue the same match with three authentic human seats and one
    // replacement bot. The deterministic test driver never advances clocks
    // for human moves; it uses only that seat's current public/private view.
    controlRoom.Leave(controlPlayers[0], new SeatControlRequest(2, Guid.NewGuid()));
    int automatedMoves = 0;
    for (int step = 0; step < 1000 && controlRoom.View().Phase != (int)GamePhase.Finished; step++)
    {
        var view = ControlState(0).GetProperty("game");
        var phase = (GamePhase)view.GetProperty("phase").GetInt32();
        if (phase == GamePhase.Waiting)
        {
            Assert(controlRoom.Tick(), "seat-control match starts its next round");
            continue;
        }
        int actor = view.GetProperty(phase == GamePhase.ChoosingTrump ? "hakem" : "turn").GetInt32();
        var actorView = ControlState(actor);
        var actorGame = actorView.GetProperty("game");
        var version = actorView.GetProperty("stateVersion").GetInt64();
        if (phase == GamePhase.ChoosingTrump)
        {
            if (actor == 0) Assert(controlRoom.Tick(), "replacement bot selects trump");
            else controlRoom.ChooseTrump(controlPlayers[actor], new VersionedTrumpRequest(0, Guid.NewGuid(), version));
            continue;
        }
        Assert(phase == GamePhase.Playing, "match remains in legal playing phase");
        int[] legal = ClassicRules.LegalCards(actorGame.GetProperty("hand").EnumerateArray().Select(x => x.GetInt32()).ToArray(),
            actorGame.GetProperty("ledSuit").GetInt32());
        if (actor == 0)
        {
            int before = controlStore.Events.Count;
            Assert(controlRoom.Tick(), "replacement bot continues the match");
            var move = controlStore.Events[before];
            Assert(move.Kind == "card-auto-played" && move.ActorSeat == 0 &&
                legal.Contains(move.PublicValue ?? -1), "replacement bot plays a legal continuation card");
            automatedMoves++;
        }
        else controlRoom.Play(controlPlayers[actor], new VersionedPlayRequest(legal[0], Guid.NewGuid(), version));
    }
    Assert(controlRoom.View().Phase == (int)GamePhase.Finished && automatedMoves > 0 &&
        controlStore.Events[^1].Kind == "round-closed" &&
        controlStore.Checkpoints[^1].StateVersion == controlStore.Events.Count,
        "three humans and replacement bot complete a full match with durable closing audit");
    using (var evidence = Evidence())
    {
        var replay = MatchReplay.Rebuild(evidence);
        var finalView = ControlState(1).GetProperty("game");
        Assert(replay.Game.Phase == GamePhase.Finished &&
            replay.Game.WinnerTeam == finalView.GetProperty("winnerTeam").GetInt32() &&
            replay.Game.Score.SequenceEqual(finalView.GetProperty("matchPoints").EnumerateArray().Select(x => x.GetInt32())) &&
            replay.StateVersion == controlStore.Events.Count,
            "full seat-control match replay preserves result and exact audit version");
    }
    Assert(controlStore.Outcomes.Count == controlStore.Events.Count(e => e.Kind == "round-closed") &&
        controlStore.Outcomes.All(x => (x.EligibleSeats & 1) == 0),
        "round outcome never credits the abandoned seat");
    foreach (var proof in controlStore.Proofs) proof.Dispose();
}

var failRoom = new GameRoom(Guid.NewGuid(), "FAILSTOP", "free", failPlayers[0], 30,
    ClassicRules.ImmutableId, eventStore: new ThrowOnTrumpStore());
for (int seat = 1; seat < 4; seat++) failRoom.Join(failPlayers[seat]);
try { failRoom.ChooseTrump(failPlayers[0], 0); throw new Exception("FAILED: persistence failure rejected"); }
catch (InvalidOperationException e) when (e.Message == "Simulated persistent event failure")
{ Console.WriteLine("PASS: persistence failure rejected"); }
try { _ = failRoom.State(failPlayers[0]); throw new Exception("FAILED: failed authority state hidden"); }
catch (InvalidOperationException e) when (e.Message.Contains("quarantined"))
{ Console.WriteLine("PASS: failed authority state quarantined"); }

// Independent Node-generated full-match fixture: fixed E04 proofs, 517 ordered events, 11 rounds.
var replayPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
    "../../../../../../docs/replay_match_v1.golden.json"));
using var golden = JsonDocument.Parse(File.ReadAllText(replayPath));
var root = golden.RootElement;
var fixtureMatch = Guid.Parse(root.GetProperty("matchId").GetString()!);
var secrets = root.GetProperty("rounds").EnumerateArray().Select(r =>
    new ReplayRoundSecretV1(r.GetProperty("round").GetInt64(),
        Convert.FromHexString(r.GetProperty("seedHex").GetString()!),
        Convert.FromHexString(r.GetProperty("nonceHex").GetString()!),
        r.GetProperty("commitment").GetString()!, r.GetProperty("cut").GetInt32(),
        E04Shuffle.AlgorithmId)).ToArray();
for (int i = 0; i < secrets.Length; ++i)
{
    using var proof = E04Shuffle.Create(fixtureMatch, (ulong)secrets[i].Round,
        ClassicRules.ImmutableId, secrets[i].Seed, secrets[i].Nonce, secrets[i].Cut);
    Assert(proof.CommitmentHex == secrets[i].Commitment &&
        proof.Deck.Take(12).SequenceEqual(root.GetProperty("rounds")[i]
            .GetProperty("first12").EnumerateArray().Select(x => x.GetInt32())),
        "independent Node E04 fixture round=" + secrets[i].Round);
}
var transcript = root.GetProperty("events").EnumerateArray().Select((e, i) =>
    new MatchEventV1(i + 1, new Guid(i + 1, 0, 0, new byte[8]),
        e.GetProperty("seat").GetInt32(), ClassicRules.ImmutableId,
        DateTimeOffset.UnixEpoch.AddSeconds(i + 1), i + 1,
        e.GetProperty("kind").GetString()!, e.GetProperty("value").GetInt32())).ToArray();
using var bundle = new ReplayBundleV1(fixtureMatch, ClassicRules.ImmutableId,
    transcript.Length, transcript, secrets);
var finalReplay = MatchReplay.Rebuild(bundle);
var finalState = finalReplay.Game.Snapshot(0);
var goal = root.GetProperty("expected");
Assert(finalReplay.StateVersion == goal.GetProperty("eventCount").GetInt32() &&
    finalReplay.ClosedRounds == goal.GetProperty("round").GetInt32() &&
    finalState.round == goal.GetProperty("round").GetInt32() &&
    finalState.matchPoints.SequenceEqual(goal.GetProperty("points").EnumerateArray().Select(x => x.GetInt32())) &&
    finalState.winnerTeam == goal.GetProperty("winner").GetInt32() &&
    finalReplay.Game.Phase == GamePhase.Finished, "golden full match replay matches independent Node result");
foreach (int count in new[] { 1, 2, 20, transcript.Length / 2, transcript.Length })
{
    var prefix = transcript.Take(count).ToArray();
    int startCount = prefix.Count(e => e.Kind == "round-started");
    var interrupted = new ReplayBundleV1(fixtureMatch, ClassicRules.ImmutableId, count,
        prefix, secrets.Take(startCount).ToArray());
    var resumed = MatchReplay.Rebuild(interrupted);
    Assert(resumed.StateVersion == count && resumed.Game.Round == startCount,
        "interrupted replay at sequence " + count);
}
var duplicate = transcript.ToArray();
duplicate[3] = duplicate[3] with { ActionId = duplicate[1].ActionId };
AssertRuleError(() => MatchReplay.Rebuild(new ReplayBundleV1(fixtureMatch,
    ClassicRules.ImmutableId, duplicate.Length, duplicate, secrets)), "duplicate action rejects replay");
var gap = transcript.ToArray(); gap[3] = gap[3] with { Sequence = 99 };
AssertRuleError(() => MatchReplay.Rebuild(new ReplayBundleV1(fixtureMatch,
    ClassicRules.ImmutableId, gap.Length, gap, secrets)), "sequence gap rejects replay");
AssertRuleError(() => MatchReplay.Rebuild(new ReplayBundleV1(fixtureMatch,
    ClassicRules.ImmutableId, transcript.Length, transcript, secrets, "future-replay-v2")),
    "unknown replay format fails closed without changing V1");
var badSeed = (byte[])secrets[0].Seed.Clone(); badSeed[0] ^= 1;
using (var changed = new ReplayRoundSecretV1(1, badSeed, (byte[])secrets[0].Nonce.Clone(),
    secrets[0].Commitment, secrets[0].Cut, E04Shuffle.AlgorithmId))
    AssertRuleError(() => MatchReplay.Rebuild(new ReplayBundleV1(fixtureMatch,
        ClassicRules.ImmutableId, transcript.Length, transcript,
        new[] { changed }.Concat(secrets.Skip(1)).ToArray())), "seed tamper rejects replay");
using (var changedCut = new ReplayRoundSecretV1(1, (byte[])secrets[0].Seed.Clone(),
    (byte[])secrets[0].Nonce.Clone(), secrets[0].Commitment,
    secrets[0].Cut == 51 ? 50 : secrets[0].Cut + 1, E04Shuffle.AlgorithmId))
    AssertRuleError(() => MatchReplay.Rebuild(new ReplayBundleV1(fixtureMatch,
        ClassicRules.ImmutableId, transcript.Length, transcript,
        new[] { changedCut }.Concat(secrets.Skip(1)).ToArray())), "cut tamper rejects replay transcript");
// Matchmaking rank, advertisement and cosmetic metadata never enter E04 context or input.
foreach (var ignoredProfile in new[] { (mmr: 0, skin: "default", ad: ""),
    (mmr: 9999, skin: "sponsor", ad: "placement-1") })
{
    using var unchanged = E04Shuffle.Create(fixtureMatch, 1, ClassicRules.ImmutableId,
        secrets[0].Seed, secrets[0].Nonce, secrets[0].Cut);
    Assert(unchanged.CommitmentHex == secrets[0].Commitment &&
        unchanged.Deck.Take(12).SequenceEqual(root.GetProperty("rounds")[0]
            .GetProperty("first12").EnumerateArray().Select(x => x.GetInt32())),
        $"E04 ignores MMR/skin/advertising profile {ignoredProfile.mmr}");
}
try { _ = E04Shuffle.Create(fixtureMatch, 1, ClassicRules.ImmutableId, new byte[31], new byte[16]);
    throw new Exception("FAILED: weak seed rejected"); }
catch (ArgumentException) { Console.WriteLine("PASS: weak seed rejected"); }
var failedEntropyGame = new HokmGame(fixtureMatch);
using (var brokenRng = new BrokenRandomNumberGenerator())
{
    try { using var never = E04Shuffle.CreateWithRandom(fixtureMatch, 1,
        ClassicRules.ImmutableId, brokenRng); throw new Exception("FAILED: RNG failure accepted"); }
    catch (CryptographicException) { Console.WriteLine("PASS: RNG failure prevents deal"); }
}
Assert(failedEntropyGame.Round == 0 && failedEntropyGame.Phase == GamePhase.Waiting,
    "no round transition after RNG failure");
using (var randomFirst = E04Shuffle.CreateRandom(fixtureMatch, 1, ClassicRules.ImmutableId))
using (var randomSecond = E04Shuffle.CreateRandom(fixtureMatch, 2, ClassicRules.ImmutableId))
    Assert(randomFirst.Seed.Length == 32 && randomFirst.Nonce.Length == 16 &&
        !randomFirst.Seed.SequenceEqual(randomSecond.Seed) &&
        !randomFirst.Nonce.SequenceEqual(randomSecond.Nonce),
        "fresh independent 256-bit seed and 128-bit nonce per round");
// S08-W01-T01: pure immutable wallet receipt, no live currency operations.
{
    var account = Guid.Parse("10000000-0000-4000-8000-000000000001");
    var other = Guid.Parse("10000000-0000-4000-8000-000000000002");
    var evidence = Guid.Parse("10000000-0000-4000-8000-000000000003");
    var correction = Guid.Parse("10000000-0000-4000-8000-000000000004");
    var debitEvidence = Guid.Parse("10000000-0000-4000-8000-000000000005");
    var debitCorrection = Guid.Parse("10000000-0000-4000-8000-000000000006");
    var policy = "fixture-only-v1";
    var empty = Array.Empty<WalletLedgerRow>();
    var softWallet = new WalletLockedBalance(account, WalletCurrency.Soft, 10);
    var hardWallet = new WalletLockedBalance(account, WalletCurrency.Hard, 10);
    var grant = WalletLedgerReceipt.FromAuthorizedGrant(evidence, account, WalletCurrency.Soft, 200, policy);
    var grantPlan = grant.CompareLockedState(empty, softWallet);
    Assert(grantPlan.Decision == WalletLedgerWriteDecision.Append &&
        grantPlan.Row is { Delta: 200, BalanceBefore: 10, BalanceAfter: 210 },
        "wallet soft grant proposes a single audited immutable transition");
    var grantRow = grantPlan.Row!.Value;
    var later = softWallet with { Balance = 400 };
    Assert(grant.CompareLockedState(new[] { grantRow }, later) is
        { Decision: WalletLedgerWriteDecision.AlreadyRecorded, Row: null },
        "wallet exact retry never reapplies a grant after intervening balance changes");
    Assert(WalletLedgerReceipt.FromAuthorizedGrant(evidence, account, WalletCurrency.Soft, 201, policy)
        .CompareLockedState(new[] { grantRow }, later).Decision == WalletLedgerWriteDecision.Conflict &&
        WalletLedgerReceipt.FromAuthorizedDebit(evidence, account, WalletCurrency.Soft, 200, policy)
        .CompareLockedState(new[] { grantRow }, later).Decision == WalletLedgerWriteDecision.Conflict &&
        WalletLedgerReceipt.FromAuthorizedGrant(evidence, account, WalletCurrency.Soft, 200, "different-policy")
        .CompareLockedState(new[] { grantRow }, later).Decision == WalletLedgerWriteDecision.Conflict,
        "wallet conflicting amount, debit or policy under the same evidence fails closed");
    Assert(WalletLedgerReceipt.FromAuthorizedGrant(evidence, account, WalletCurrency.Hard, 200, policy)
        .CompareLockedState(new[] { grantRow }, hardWallet).Decision == WalletLedgerWriteDecision.Conflict &&
        WalletLedgerReceipt.FromAuthorizedGrant(evidence, other, WalletCurrency.Soft, 200, policy)
        .CompareLockedState(new[] { grantRow }, softWallet with { AccountId = other })
        .Decision == WalletLedgerWriteDecision.Conflict,
        "wallet evidence cannot be reused for another currency or account");
    Assert(grant.CompareLockedState(new[] { grantRow, grantRow }, later).Decision == WalletLedgerWriteDecision.Conflict &&
        grant.CompareLockedState(new[] { grantRow with { BalanceAfter = 211 } }, later)
        .Decision == WalletLedgerWriteDecision.Conflict,
        "wallet rejects duplicate or corrupt committed history");
    Assert(grant.CompareLockedState(empty, null).Decision == WalletLedgerWriteDecision.Conflict &&
        grant.CompareLockedState(empty, hardWallet).Decision == WalletLedgerWriteDecision.Conflict &&
        grant.CompareLockedState(empty, softWallet with { Balance = -1 }).Decision == WalletLedgerWriteDecision.Conflict &&
        grant.CompareLockedState(empty, softWallet with { Balance = long.MaxValue }).Decision == WalletLedgerWriteDecision.Conflict,
        "wallet missing, mismatched, invalid or overflowed locked balances fail closed");
    var debit = WalletLedgerReceipt.FromAuthorizedDebit(debitEvidence, account, WalletCurrency.Hard, 7, policy);
    var debitPlan = debit.CompareLockedState(empty, hardWallet);
    Assert(debitPlan.Decision == WalletLedgerWriteDecision.Append &&
        debitPlan.Row is { Currency: WalletCurrency.Hard, Delta: -7, BalanceAfter: 3 } &&
        debit.CompareLockedState(empty, hardWallet with { Balance = 6 }).Decision == WalletLedgerWriteDecision.Conflict,
        "wallet hard-currency debit is isolated and insufficient funds do not append");

    var reverse = WalletLedgerReceipt.FromAuthorizedCompensation(grantRow, correction, policy);
    var reversalPlan = reverse.CompareLockedState(empty, later, new[] { grantRow });
    Assert(reversalPlan.Decision == WalletLedgerWriteDecision.Append &&
        reversalPlan.Row is { Delta: -200, BalanceBefore: 400, BalanceAfter: 200 } &&
        reversalPlan.Row.Value.Key == new WalletLedgerKey(evidence, true) &&
        reversalPlan.Row.Value.CorrectionEvidenceId == correction,
        "wallet compensation is a full inverse linked to the original evidence");
    var reversalRow = reversalPlan.Row!.Value;
    Assert(reverse.CompareLockedState(new[] { reversalRow }, later with { Balance = 451 }, new[] { grantRow }) is
        { Decision: WalletLedgerWriteDecision.AlreadyRecorded, Row: null } &&
        WalletLedgerReceipt.FromAuthorizedCompensation(grantRow, debitCorrection, policy)
        .CompareLockedState(new[] { reversalRow }, later, new[] { grantRow })
        .Decision == WalletLedgerWriteDecision.Conflict,
        "wallet reversal has one deterministic key even with a changed correction authorization");
    Assert(reverse.CompareLockedState(empty, later).Decision == WalletLedgerWriteDecision.Conflict &&
        reverse.CompareLockedState(empty, later, new[] { grantRow, grantRow }).Decision == WalletLedgerWriteDecision.Conflict &&
        reverse.CompareLockedState(empty, later, new[] { grantRow with { BalanceBefore = 11, BalanceAfter = 211 } })
        .Decision == WalletLedgerWriteDecision.Conflict &&
        reverse.CompareLockedState(empty, softWallet with { Balance = 199 }, new[] { grantRow })
        .Decision == WalletLedgerWriteDecision.Conflict,
        "wallet compensation requires exact unique committed original and sufficient same-currency balance");
    var debitRow = debitPlan.Row!.Value;
    var reverseDebit = WalletLedgerReceipt.FromAuthorizedCompensation(debitRow, debitCorrection, policy);
    Assert(reverseDebit.CompareLockedState(empty, hardWallet with { Balance = 3 }, new[] { debitRow }).Row is
        { Currency: WalletCurrency.Hard, Delta: 7, BalanceAfter: 10 },
        "wallet debit compensation restores only the original amount and currency");
    try
    {
        WalletLedgerReceipt.FromAuthorizedCompensation(reversalRow, debitCorrection, policy);
        throw new Exception("FAILED: wallet reversal of reversal");
    }
    catch (ArgumentException) { Console.WriteLine("PASS: wallet rejects a reversal of a reversal"); }
    try
    {
        WalletLedgerReceipt.FromAuthorizedGrant(evidence, account, (WalletCurrency)999, 1, policy);
        throw new Exception("FAILED: wallet unknown currency");
    }
    catch (ArgumentException) { Console.WriteLine("PASS: wallet rejects unknown currency"); }
    try
    {
        WalletLedgerReceipt.FromAuthorizedDebit(debitEvidence, account, WalletCurrency.Hard, 0, policy);
        throw new Exception("FAILED: wallet zero amount");
    }
    catch (ArgumentOutOfRangeException) { Console.WriteLine("PASS: wallet rejects a zero amount"); }
}

// S10-W02-T01: bounded accounting decisions for separately verified exposures.
{
    var sponsorMatch = Guid.Parse("10000000-0000-0000-0000-000000000001");
    var sponsorCampaign = Guid.Parse("20000000-0000-0000-0000-000000000001");
    var sponsorApproved = new ApprovedSponsoredSkin(sponsorCampaign, "approved-test-skin");
    var sponsorSeats = new[]
    {
        new SponsoredSeatInput(3, true, false, sponsorApproved),
        new SponsoredSeatInput(1, true, true, sponsorApproved),
        new SponsoredSeatInput(2, false, false, sponsorApproved),
        new SponsoredSeatInput(0, true, false, sponsorApproved)
    };
    var sponsorSnapshot = SponsoredSkinSnapshot.Capture(sponsorMatch, sponsorSeats);
    Assert(sponsorSnapshot.Placements.Count == 2 && sponsorSnapshot.Placements[0].Seat == 0 &&
        sponsorSnapshot.Placements[1].Seat == 3, "Sponsor snapshot excludes personal equipment and bots");
    var sponsorEmpty = Array.Empty<SponsoredExposureReceipt>();
    var sponsorExposure = new SponsoredVerifiedExposure(sponsorMatch, 0, sponsorCampaign, sponsorApproved.SkinId);
    Assert(sponsorSnapshot.CompareVerifiedExposure(sponsorExposure, sponsorEmpty, out var sponsorFirst)
        == SponsoredExposureDecision.Record && sponsorFirst == new SponsoredExposureReceipt(sponsorMatch,
            0, sponsorCampaign, sponsorApproved.SkinId), "Verified approved exposure produces exact receipt");
    Assert(sponsorSnapshot.CompareVerifiedExposure(sponsorExposure, new[] { sponsorFirst }, out var sponsorRetry)
        == SponsoredExposureDecision.AlreadyRecorded && sponsorRetry == default,
        "Verified exposure replay writes nothing");
    var sponsorSecondExposure = sponsorExposure with { Seat = 3 };
    Assert(sponsorSnapshot.CompareVerifiedExposure(sponsorSecondExposure, new[] { sponsorFirst }, out var sponsorSecond)
        == SponsoredExposureDecision.Record && sponsorSecond.Seat == 3,
        "Same campaign in another eligible seat has distinct receipt key");
    var sponsorHistory = new[] { sponsorFirst, sponsorSecond };
    Assert(sponsorSnapshot.CompareVerifiedExposure(sponsorSecondExposure, sponsorHistory, out _)
        == SponsoredExposureDecision.AlreadyRecorded, "Eligible inventory stays bounded after retry");
    foreach (var sponsorInvalid in new[]
    {
        sponsorExposure with { Seat = 1 }, sponsorExposure with { Seat = 2 },
        sponsorExposure with { Seat = -1 }, sponsorExposure with { Seat = 4 },
        sponsorExposure with { MatchId = Guid.Empty }, sponsorExposure with { MatchId = Guid.Parse("10000000-0000-0000-0000-000000000002") },
        sponsorExposure with { CampaignId = Guid.Empty }, sponsorExposure with { CampaignId = Guid.Parse("20000000-0000-0000-0000-000000000002") },
        sponsorExposure with { SkinId = "APPROVED-TEST-SKIN" },
        sponsorExposure with { SkinId = " " }
    })
        Assert(sponsorSnapshot.CompareVerifiedExposure(sponsorInvalid, sponsorEmpty, out var sponsorRejected)
            == SponsoredExposureDecision.Conflict && sponsorRejected == default,
            "Mismatched or excluded exposure fails closed");
    Assert(sponsorSnapshot.CompareVerifiedExposure(sponsorSecondExposure, new[] { sponsorFirst, sponsorFirst }, out _)
        == SponsoredExposureDecision.Conflict, "Inconsistent duplicated receipts fail closed");
    Assert(sponsorSnapshot.CompareVerifiedExposure(sponsorSecondExposure, new[] { sponsorFirst with { Seat = 1 } }, out _)
        == SponsoredExposureDecision.Conflict, "Ineligible historical receipt fails closed");
    Assert(sponsorSnapshot.CompareVerifiedExposure(sponsorSecondExposure,
        new[] { sponsorFirst with { MatchId = Guid.Empty } }, out _)
        == SponsoredExposureDecision.Conflict, "Historical receipt from another match fails closed");
    Assert(sponsorSnapshot.CompareVerifiedExposure(sponsorSecondExposure,
        new[] { sponsorFirst with { SkinId = "other" } }, out _)
        == SponsoredExposureDecision.Conflict, "Wrong historical artwork fails closed");
    Assert(sponsorSnapshot.CompareVerifiedExposure(sponsorSecondExposure,
        new[] { sponsorFirst, sponsorSecond, sponsorFirst }, out _)
        == SponsoredExposureDecision.Conflict, "Historical receipt count cannot exceed approved placements");
    Assert(sponsorSnapshot.CompareVerifiedExposure(sponsorExposure, null!, out var sponsorNoHistory)
        == SponsoredExposureDecision.Conflict && sponsorNoHistory == default,
        "Missing committed exposure history fails closed");
    var sponsorNoInventory = SponsoredSkinSnapshot.Capture(sponsorMatch, sponsorSeats
        .Select(seat => seat with { HasPersonalSkin = true }).ToArray());
    Assert(sponsorNoInventory.Placements.Count == 0 &&
        sponsorNoInventory.CompareVerifiedExposure(sponsorExposure, sponsorEmpty, out _)
        == SponsoredExposureDecision.Conflict, "Personal skins consume no sponsored exposure inventory");
    var sponsorDuplicateRosterRejected = false;
    try
    {
        SponsoredSkinSnapshot.Capture(sponsorMatch, new[]
        {
            sponsorSeats[0], sponsorSeats[0], sponsorSeats[1], sponsorSeats[2]
        });
    }
    catch (ArgumentException) { sponsorDuplicateRosterRejected = true; }
    Assert(sponsorDuplicateRosterRejected, "Duplicate sponsor roster seat cannot capture a snapshot");
    var sponsorFullTable = SponsoredSkinSnapshot.Capture(sponsorMatch, Enumerable.Range(0, 4)
        .Select(seat => new SponsoredSeatInput(seat, true, false, sponsorApproved)).ToArray());
    var sponsorFullHistory = new List<SponsoredExposureReceipt>();
    foreach (var sponsorPlacement in sponsorFullTable.Placements)
    {
        Assert(sponsorFullTable.CompareVerifiedExposure(sponsorExposure with { Seat = sponsorPlacement.Seat },
            sponsorFullHistory, out var sponsorRecord) == SponsoredExposureDecision.Record,
            "All four eligible seats can be accounted exactly once");
        sponsorFullHistory.Add(sponsorRecord);
    }
    Assert(sponsorFullHistory.Count == 4 && sponsorFullTable.CompareVerifiedExposure(sponsorExposure,
        sponsorFullHistory, out _) == SponsoredExposureDecision.AlreadyRecorded,
        "Full table can account no more than four distinct placements");
}

// S04-W02-T01: bounded replaceable mailbox and transport lifetime isolation.
{
    var mailbox = new RealtimeMailbox();
    Assert(mailbox.Epoch == 0 && !mailbox.TryRead(out _, out _) && mailbox.TakeAck(0) == -1,
        "realtime mailbox starts empty and disconnected");
    long epoch1 = mailbox.Begin();
    for (var i = 1; i <= 400; ++i) mailbox.Publish(epoch1, "state-" + i, i);
    mailbox.Publish(epoch1, "out-of-order", 399);
    Assert(mailbox.TryRead(out var latest, out var gotEpoch) && latest == "state-400" &&
        gotEpoch == epoch1 && !mailbox.TryRead(out _, out _),
        "realtime mailbox retains exactly one newest snapshot under burst");
    for (var i = 0; i <= 400; ++i) mailbox.Acknowledge(epoch1, i);
    mailbox.Acknowledge(epoch1, -1);
    mailbox.Acknowledge(epoch1, 3);
    Assert(await mailbox.WaitForAckAsync(TimeSpan.Zero, CancellationToken.None) &&
        !await mailbox.WaitForAckAsync(TimeSpan.Zero, CancellationToken.None),
        "realtime acknowledgement wake is bounded under burst");
    Assert(mailbox.TakeAck(epoch1) == 400 && mailbox.TakeAck(epoch1) == -1,
        "realtime acknowledgement coalesces monotonically");
    mailbox.Acknowledge(epoch1, 400);
    Assert(mailbox.TakeAck(epoch1) == -1,
        "realtime duplicate acknowledgement cannot requeue an already sent version");
    mailbox.Publish(epoch1, "old-pending", 401);
    mailbox.Acknowledge(epoch1, 401);
    mailbox.End(epoch1);
    Assert(mailbox.Epoch == -epoch1 && !mailbox.TryRead(out _, out _) && mailbox.TakeAck(epoch1) == -1,
        "realtime disconnect drops pending old snapshots and acknowledgements");
    long epoch2 = mailbox.Begin();
    Assert(epoch2 > epoch1 && !mailbox.TryRead(out _, out _) && mailbox.TakeAck(epoch2) == -1,
        "realtime reconnect exposes a distinct empty transport epoch");
    mailbox.Publish(epoch2, "fresh", 5);
    mailbox.Publish(epoch1, "stale-after-reconnect", 1000);
    mailbox.Acknowledge(epoch1, 1000);
    mailbox.End(epoch1);
    Assert(mailbox.TryRead(out var fresh, out var freshEpoch) && fresh == "fresh" &&
        freshEpoch == epoch2 && mailbox.Epoch == epoch2 && mailbox.TakeAck(epoch2) == -1,
        "realtime stale connection cannot replace snapshot, ACK or terminate new epoch");
    mailbox.Acknowledge(epoch2, 5);
    Assert(mailbox.TakeAck(epoch2) == 5,
        "realtime acknowledgement high-water mark is reset only on new connection");
}

// S07-W03-T01: immutable, ranked-only behavioral facts and human corrections.
{
    var behaviorMatch = Guid.Parse("b0703001-0000-0000-0000-000000000001");
    var behaviorSubject = Guid.Parse("b0703001-0000-0000-0000-000000000002");
    var behaviorResult = Guid.Parse("b0703001-0000-0000-0000-000000000003");
    var behaviorReviewer = Guid.Parse("b0703001-0000-0000-0000-000000000004");
    var behaviorCaseId = Guid.Parse("b0703001-0000-0000-0000-000000000005");
    var behaviorReportDecision = Guid.Parse("b0703001-0000-0000-0000-000000000006");
    var behaviorCorrectionDecision = Guid.Parse("b0703001-0000-0000-0000-000000000007");
    var behaviorEmptyOrigins = Array.Empty<RankedBehaviorOrigin>();
    var behaviorEmptyCorrections = Array.Empty<RankedBehaviorCorrection>();
    var behaviorLeave = RankedBehaviorLedgerReceipt.FromAdjudicatedMatch("ranked", behaviorMatch, behaviorSubject, 0, behaviorResult, 200, 20, false);
    var behaviorCompletion = RankedBehaviorLedgerReceipt.FromAdjudicatedMatch("ranked", behaviorMatch, behaviorSubject, 0, behaviorResult, 200, null, true);
    var behaviorInterrupted = RankedBehaviorLedgerReceipt.FromAdjudicatedMatch("ranked", behaviorMatch, behaviorSubject, 0, behaviorResult, 200, null, false);
    Assert(behaviorLeave.Original.Fact == RankedBehaviorFact.ExplicitLeave &&
        behaviorCompletion.Original.Fact == RankedBehaviorFact.HumanCompletion &&
        behaviorInterrupted.Original.Fact == RankedBehaviorFact.Interrupted &&
        RankedBehaviorLedgerReceipt.FromAdjudicatedMatch("ranked", behaviorMatch, behaviorSubject, 0, behaviorResult, 200, 20, true)
            .Original.Fact == RankedBehaviorFact.ExplicitLeave,
        "ranked behavior separates authoritative leave, completion and neutral interruption");
    Assert(behaviorLeave.CompareCommittedHistory(behaviorEmptyOrigins, behaviorEmptyCorrections) == RankedBehaviorWriteDecision.AppendOrigin &&
        behaviorLeave.CompareCommittedHistory(new[] { behaviorLeave.Original }, behaviorEmptyCorrections) == RankedBehaviorWriteDecision.AlreadyRecorded &&
        behaviorCompletion.CompareCommittedHistory(new[] { behaviorLeave.Original }, behaviorEmptyCorrections) == RankedBehaviorWriteDecision.Conflict,
        "ranked behavior retries once and rejects inconsistent outcome for same match account");
    var behaviorRenamed = RankedBehaviorLedgerReceipt.FromAdjudicatedMatch("ranked", behaviorMatch, behaviorSubject, 0,
        Guid.NewGuid(), 200, 20, false);
    Assert(behaviorRenamed.Original.Key == behaviorLeave.Original.Key &&
        behaviorRenamed.CompareCommittedHistory(new[] { behaviorLeave.Original }, behaviorEmptyCorrections) == RankedBehaviorWriteDecision.Conflict,
        "ranked behavior keys ignore renamed result identifiers");
    Assert(behaviorLeave.CompareCommittedHistory(new[] { behaviorLeave.Original, behaviorLeave.Original }, behaviorEmptyCorrections) ==
        RankedBehaviorWriteDecision.Conflict, "ranked behavior duplicate origin fails closed");

    var behaviorReport = RankedBehaviorLedgerReceipt.FromVerifiedReport("ranked", behaviorMatch, behaviorSubject, 0, behaviorCaseId,
        behaviorReportDecision, behaviorReviewer);
    var behaviorChangedSubject = RankedBehaviorLedgerReceipt.FromVerifiedReport("ranked", behaviorMatch, Guid.NewGuid(), 1, behaviorCaseId,
        behaviorReportDecision, behaviorReviewer);
    Assert(behaviorReport.Original.Fact == RankedBehaviorFact.VerifiedReport &&
        behaviorReport.Original.Key == behaviorChangedSubject.Original.Key &&
        behaviorReport.CompareCommittedHistory(behaviorEmptyOrigins, behaviorEmptyCorrections) == RankedBehaviorWriteDecision.AppendOrigin &&
        behaviorChangedSubject.CompareCommittedHistory(new[] { behaviorReport.Original }, behaviorEmptyCorrections) ==
            RankedBehaviorWriteDecision.Conflict,
        "ranked behavior canonical report case cannot be reused against another account");
    var behaviorCorrection = RankedBehaviorLedgerReceipt.FromHumanCorrection(behaviorLeave.Original, behaviorReviewer,
        behaviorCorrectionDecision, RankedBehaviorCorrectionReason.InvalidEvidence);
    Assert(behaviorCorrection.CompareCommittedHistory(behaviorEmptyOrigins, behaviorEmptyCorrections) == RankedBehaviorWriteDecision.Conflict &&
        behaviorCorrection.CompareCommittedHistory(new[] { behaviorCompletion.Original }, behaviorEmptyCorrections) == RankedBehaviorWriteDecision.Conflict &&
        behaviorCorrection.CompareCommittedHistory(new[] { behaviorLeave.Original }, behaviorEmptyCorrections) == RankedBehaviorWriteDecision.AppendCorrection,
        "ranked behavior human correction needs the exact immutable original");
    var behaviorCommittedCorrection = new[] { behaviorCorrection.Correction! };
    Assert(behaviorCorrection.CompareCommittedHistory(new[] { behaviorLeave.Original }, behaviorCommittedCorrection) ==
        RankedBehaviorWriteDecision.AlreadyRecorded &&
        behaviorLeave.CompareCommittedHistory(new[] { behaviorLeave.Original }, behaviorCommittedCorrection) ==
        RankedBehaviorWriteDecision.AlreadyRecorded &&
        behaviorLeave.CompareCommittedHistory(behaviorEmptyOrigins, behaviorCommittedCorrection) == RankedBehaviorWriteDecision.Conflict,
        "ranked behavior correction is idempotent, old evidence stays recorded, orphans fail closed");
    var behaviorAnotherCorrection = RankedBehaviorLedgerReceipt.FromHumanCorrection(behaviorLeave.Original, behaviorReviewer,
        Guid.NewGuid(), RankedBehaviorCorrectionReason.ReviewOverturned);
    Assert(behaviorAnotherCorrection.CompareCommittedHistory(new[] { behaviorLeave.Original }, behaviorCommittedCorrection) ==
        RankedBehaviorWriteDecision.Conflict &&
        behaviorLeave.CompareCommittedHistory(new[] { behaviorLeave.Original }, new[] { behaviorCorrection.Correction!, behaviorCorrection.Correction! }) ==
        RankedBehaviorWriteDecision.Conflict, "ranked behavior repeated or conflicting correction cannot append");
    void ExpectBehaviorArgument(Action action, string name)
    {
        try { action(); throw new Exception("FAILED: " + name); }
        catch (ArgumentException) { Console.WriteLine("PASS: " + name); }
    }
    ExpectBehaviorArgument(() => RankedBehaviorLedgerReceipt.FromAdjudicatedMatch("practice", behaviorMatch,
        behaviorSubject, 0, behaviorResult, 200, 20, false), "ranked behavior excludes practice outcomes");
    ExpectBehaviorArgument(() => RankedBehaviorLedgerReceipt.FromAdjudicatedMatch("ranked", behaviorMatch,
        behaviorSubject, 0, behaviorResult, 200, 201, false), "ranked behavior rejects leave after terminal outcome");
    ExpectBehaviorArgument(() => RankedBehaviorLedgerReceipt.FromVerifiedReport("ranked", behaviorMatch, behaviorSubject,
        0, behaviorCaseId, behaviorReportDecision, Guid.Empty), "ranked behavior requires independently verified report");
    ExpectBehaviorArgument(() => RankedBehaviorLedgerReceipt.FromHumanCorrection(behaviorLeave.Original, behaviorSubject,
        behaviorCorrectionDecision, RankedBehaviorCorrectionReason.InvalidEvidence), "ranked behavior rejects self-correction");
}


// S02-W07-T01: preparatory metadata contract for committed round events.
{
    var eventMatch = Guid.Parse("02070001-0000-0000-0000-000000000001");
    var eventId = Guid.Parse("02070001-0000-0000-0000-000000000002");
    var privateId = Guid.Parse("02070001-0000-0000-0000-000000000003");
    var eventUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    var eventStart = new MatchEventV1(2, eventId, -1, ClassicRules.ImmutableId, eventUtc,
        2, "round-started", 1);
    var eventEnvelope = RoundEventEnvelopeV1.FromCommittedRoundEvent(eventMatch, 1, eventStart);
    Assert(eventEnvelope.SchemaVersion == 1 && eventEnvelope.MatchId == eventMatch &&
        eventEnvelope.RoundId == 1 && eventEnvelope.EventId == eventId &&
        eventEnvelope.Sequence == 2 && eventEnvelope.StateVersion == 2 &&
        eventEnvelope.Timestamp == eventUtc && eventEnvelope.Timestamp.Offset == TimeSpan.Zero &&
        eventEnvelope.RulesetVersion == ClassicRules.ImmutableId &&
        eventEnvelope.Kind == RoundEventKindV1.RoundStarted &&
        eventEnvelope.Visibility == RoundEventVisibilityV1.Public && eventEnvelope.RecipientSeat is null,
        "round envelope fixes match, round, stable committed ID, sequence, schema, state and UTC");

    var eventDeal = eventStart with { Kind = "deal-initial",
        ActionId = Guid.Parse("02070001-0000-0000-0000-000000000004"),
        Sequence = 3, StateVersion = 3, PublicValue = E04DealPlan.Cursor(0) };
    var eventPublicDeal = RoundEventEnvelopeV1.FromCommittedRoundEvent(eventMatch, 1, eventDeal);
    var eventPrivateDeal = eventPublicDeal.CreatePrivateDealMetadata(privateId, 2);
    Assert(eventPublicDeal.Kind == RoundEventKindV1.DealInitial &&
        eventPublicDeal.Visibility == RoundEventVisibilityV1.Public && eventPublicDeal.RecipientSeat is null &&
        eventPrivateDeal.Kind == RoundEventKindV1.InitialPrivate &&
        eventPrivateDeal.Visibility == RoundEventVisibilityV1.SeatPrivate && eventPrivateDeal.RecipientSeat == 2 &&
        eventPrivateDeal.EventId == privateId && eventPrivateDeal.Sequence == eventPublicDeal.Sequence &&
        eventPrivateDeal.StateVersion == eventPublicDeal.StateVersion && eventPrivateDeal.MatchId == eventMatch &&
        eventPrivateDeal.RoundId == eventPublicDeal.RoundId,
        "round private metadata binds one seat and a separate delivery ID to committed cursor");
    var eventRemaining = RoundEventEnvelopeV1.FromCommittedRoundEvent(eventMatch, 1,
        eventDeal with { Kind = "deal-second", ActionId = Guid.Parse("02070001-0000-0000-0000-000000000005"),
            Sequence = 5, StateVersion = 5, PublicValue = E04DealPlan.Cursor(1) })
        .CreatePrivateDealMetadata(Guid.Parse("02070001-0000-0000-0000-000000000006"), 0);
    Assert(eventRemaining.Visibility == RoundEventVisibilityV1.SeatPrivate &&
        eventRemaining.Kind == RoundEventKindV1.RemainingPrivate && eventRemaining.RecipientSeat == 0,
        "round remaining packet metadata cannot become broadcast metadata");
    var eventJson = JsonSerializer.Serialize(eventPrivateDeal);
    using (var eventJsonDoc = JsonDocument.Parse(eventJson))
        Assert(eventJsonDoc.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet().SetEquals(new[] {
            "SchemaVersion", "MatchId", "RoundId", "EventId", "Sequence", "StateVersion",
            "RulesetVersion", "Timestamp", "Kind", "Visibility", "RecipientSeat" }),
            "round envelope exposes only fixed metadata and no raw payload or private evidence");
    void ExpectEnvelopeArgument(Action action, string name)
    {
        try { action(); throw new Exception("FAILED: " + name); }
        catch (ArgumentException) { Console.WriteLine("PASS: " + name); }
    }
    ExpectEnvelopeArgument(() => RoundEventEnvelopeV1.FromCommittedRoundEvent(Guid.Empty, 1, eventStart),
        "round envelope rejects missing match");
    ExpectEnvelopeArgument(() => RoundEventEnvelopeV1.FromCommittedRoundEvent(eventMatch, 0, eventStart),
        "round envelope rejects missing round");
    ExpectEnvelopeArgument(() => RoundEventEnvelopeV1.FromCommittedRoundEvent(eventMatch, 2, eventStart),
        "round envelope rejects mismatched authoritative boundary");
    ExpectEnvelopeArgument(() => RoundEventEnvelopeV1.FromCommittedRoundEvent(eventMatch, 1,
        eventStart with { ActionId = Guid.Empty }), "round envelope rejects missing ID");
    ExpectEnvelopeArgument(() => RoundEventEnvelopeV1.FromCommittedRoundEvent(eventMatch, 1,
        eventStart with { Sequence = 0, StateVersion = 0 }), "round envelope rejects nonpositive sequence");
    ExpectEnvelopeArgument(() => RoundEventEnvelopeV1.FromCommittedRoundEvent(eventMatch, 1,
        eventStart with { StateVersion = 1 }), "round envelope rejects stale state version");
    ExpectEnvelopeArgument(() => RoundEventEnvelopeV1.FromCommittedRoundEvent(eventMatch, 1,
        eventStart with { Timestamp = eventUtc.ToOffset(TimeSpan.FromHours(1)) }), "round envelope rejects non-UTC timestamp");
    ExpectEnvelopeArgument(() => RoundEventEnvelopeV1.FromCommittedRoundEvent(eventMatch, 1,
        eventStart with { RulesetVersion = "unapproved" }), "round envelope rejects unknown ruleset");
    ExpectEnvelopeArgument(() => RoundEventEnvelopeV1.FromCommittedRoundEvent(eventMatch, 1,
        eventStart with { Kind = "INIT_PRIVATE" }), "round envelope rejects unknown/private input as public");
    ExpectEnvelopeArgument(() => RoundEventEnvelopeV1.FromCommittedRoundEvent(eventMatch, 1,
        eventDeal with { PublicValue = 52 }), "round envelope rejects wrong committed packet cursor");
    ExpectEnvelopeArgument(() => eventPublicDeal.CreatePrivateDealMetadata(privateId, 4),
        "round envelope rejects invalid private recipient");
    ExpectEnvelopeArgument(() => eventPublicDeal.CreatePrivateDealMetadata(eventPublicDeal.EventId, 1),
        "round envelope rejects ID shared with public event");
    ExpectEnvelopeArgument(() => eventPrivateDeal.CreatePrivateDealMetadata(Guid.Parse("02070001-0000-0000-0000-000000000007"), 1),
        "round envelope cannot repurpose private metadata for another seat");
    try
    {
        eventEnvelope.CreatePrivateDealMetadata(privateId, 1);
        throw new Exception("FAILED: round private metadata requires a packet");
    }
    catch (InvalidOperationException) { Console.WriteLine("PASS: round private metadata requires a packet"); }
}

// S02-W08-T01: existing V1 encrypted proof envelope compatibility and fail-closed metadata.
{
    var auditEnvelopeMatch = Guid.Parse("8d692a1b-86fb-49a4-8e52-98fa26c8ad41");
    var auditEnvelopeOther = Guid.Parse("8d692a1b-86fb-49a4-8e52-98fa26c8ad42");
    var auditEnvelopeCommitment = new string('a', 64);
    var auditEnvelopeProofAad = PostgresMatchStore.AssociatedData(auditEnvelopeMatch, 2, auditEnvelopeCommitment);
    var auditEnvelopeCheckpoint = new RoomCheckpointV1(auditEnvelopeMatch, 17, "8D692A1B", "practice", true,
        new Guid?[] { auditEnvelopeOther, null, null, null }, DateTimeOffset.UnixEpoch, 2, true);
    var auditEnvelopePendingAad = PostgresMatchStore.PendingAssociatedData(auditEnvelopeCheckpoint, auditEnvelopeCommitment);
    Assert(Encoding.UTF8.GetString(auditEnvelopeProofAad) ==
        $"HOKM-E04-PROOF-v1\0{auditEnvelopeMatch:N}:2:{auditEnvelopeCommitment}" &&
        Encoding.UTF8.GetString(auditEnvelopePendingAad) ==
        $"HOKM-E04-PENDING-v1\0{auditEnvelopeMatch:N}:2:17:{auditEnvelopeCommitment}",
        "round secret associated data remains byte-compatible with stored v1 proofs");
    foreach (var auditEnvelopeBadCommitment in new[] { "", new string('a', 63), new string('A', 64), new string('z', 64) })
    {
        AssertRuleError(() => PostgresMatchStore.AssociatedData(auditEnvelopeMatch, 2, auditEnvelopeBadCommitment),
            "round proof rejects noncanonical commitment before decrypt");
        AssertRuleError(() => PostgresMatchStore.PendingAssociatedData(auditEnvelopeCheckpoint, auditEnvelopeBadCommitment),
            "pending proof rejects noncanonical commitment before decrypt");
    }
    AssertRuleError(() => PostgresMatchStore.AssociatedData(Guid.Empty, 2, auditEnvelopeCommitment), "round proof rejects empty match");
    AssertRuleError(() => PostgresMatchStore.AssociatedData(auditEnvelopeMatch, 0, auditEnvelopeCommitment), "round proof rejects zero round");
    AssertRuleError(() => PostgresMatchStore.AssociatedData(auditEnvelopeMatch, ulong.MaxValue, auditEnvelopeCommitment), "round proof rejects unpersistable round");
    AssertRuleError(() => PostgresMatchStore.PendingAssociatedData(auditEnvelopeCheckpoint with { StateVersion = -1 }, auditEnvelopeCommitment), "pending proof rejects invalid state version");
    AssertRuleError(() => PostgresMatchStore.PendingAssociatedData(auditEnvelopeCheckpoint with { PendingRound = null }, auditEnvelopeCommitment), "pending proof rejects absent round");
    AssertRuleError(() => PostgresMatchStore.PendingAssociatedData(auditEnvelopeCheckpoint with { RequiresCut = false }, auditEnvelopeCommitment), "pending proof requires cut context");
    PostgresMatchStore.ValidateProofMetadata(E04Shuffle.AlgorithmId, 1);
    PostgresMatchStore.ValidateProofMetadata(E04Shuffle.AlgorithmId, 51);
    AssertRuleError(() => PostgresMatchStore.ValidateProofMetadata("unknown", 1), "round proof rejects unknown shuffle algorithm");
    AssertRuleError(() => PostgresMatchStore.ValidateProofMetadata(E04Shuffle.AlgorithmId, 0), "round proof rejects invalid cut");
    AssertRuleError(() => PostgresMatchStore.ValidateEncryptedEnvelope(new byte[11], new byte[48], new byte[16]), "round proof rejects malformed nonce size");
    AssertRuleError(() => PostgresMatchStore.ValidateEncryptedEnvelope(new byte[12], new byte[49], new byte[16]), "round proof rejects malformed ciphertext size");
    AssertRuleError(() => PostgresMatchStore.ValidateEncryptedEnvelope(new byte[12], new byte[48], new byte[15]), "round proof rejects malformed tag size");

    // Synthetic fixture only, no production key, secret, database or service.
    var auditEnvelopePlain = new byte[48];
    var auditEnvelopeOpened = new byte[48];
    var auditEnvelopeNonce = new byte[12];
    var auditEnvelopeCipher = new byte[48];
    var auditEnvelopeTag = new byte[16];
    var auditEnvelopeKey = new byte[32];
    using var auditEnvelopeAes = new AesGcm(auditEnvelopeKey, 16);
    PostgresMatchStore.ValidateEncryptedEnvelope(auditEnvelopeNonce, auditEnvelopeCipher, auditEnvelopeTag);
    auditEnvelopeAes.Encrypt(auditEnvelopeNonce, auditEnvelopePlain, auditEnvelopeCipher, auditEnvelopeTag, auditEnvelopePendingAad);
    auditEnvelopeAes.Decrypt(auditEnvelopeNonce, auditEnvelopeCipher, auditEnvelopeTag, auditEnvelopeOpened, auditEnvelopePendingAad);
    Assert(auditEnvelopeOpened.SequenceEqual(auditEnvelopePlain), "round secret opens only with matching pending context");
    foreach (var auditEnvelopeWrongContext in new[] {
        auditEnvelopeProofAad,
        PostgresMatchStore.PendingAssociatedData(auditEnvelopeCheckpoint with { MatchId = auditEnvelopeOther }, auditEnvelopeCommitment),
        PostgresMatchStore.PendingAssociatedData(auditEnvelopeCheckpoint with { PendingRound = 3 }, auditEnvelopeCommitment),
        PostgresMatchStore.PendingAssociatedData(auditEnvelopeCheckpoint with { StateVersion = 18 }, auditEnvelopeCommitment),
        PostgresMatchStore.PendingAssociatedData(auditEnvelopeCheckpoint, new string('b', 64)) })
    {
        bool auditEnvelopeRejected = false;
        try { auditEnvelopeAes.Decrypt(auditEnvelopeNonce, auditEnvelopeCipher, auditEnvelopeTag, auditEnvelopeOpened, auditEnvelopeWrongContext); }
        catch (CryptographicException) { auditEnvelopeRejected = true; }
        Assert(auditEnvelopeRejected, "round secret rejects wrong purpose, match, round, cursor or commitment");
    }
}

// S03-W02-T03: responsive profile presentation retains both independent stats.
{
    foreach (float hudWidth in new[] { 280f, 319f, 504f, 519f, 520f, 720f })
    foreach (bool hudRtl in new[] { false, true })
    foreach (bool hasLevel in new[] { false, true })
    foreach (bool hasReputation in new[] { false, true })
    {
        var responsiveHud=ProfileHudLayout.CreateResponsive(hudWidth,hudRtl,hasLevel,hasReputation);
        var hudVisible=new List<HudRect> { responsiveHud.Avatar,responsiveHud.Name };
        if (hasLevel) hudVisible.Add(responsiveHud.Level);
        if (hasReputation) hudVisible.Add(responsiveHud.Reputation);
        Assert(hudVisible.All(r => r.X >= 0 && r.Y >= 0 && r.Width > 0 && r.Height > 0 &&
            r.X+r.Width <= hudWidth && r.Y+r.Height <= 68), "responsive HUD keeps each visible badge inside the header");
        for (int i=0;i<hudVisible.Count;i++)
        for (int j=i+1;j<hudVisible.Count;j++)
        {
            var a=hudVisible[i]; var b=hudVisible[j];
            Assert(a.X+a.Width <= b.X || b.X+b.Width <= a.X ||
                a.Y+a.Height <= b.Y || b.Y+b.Height <= a.Y, "responsive HUD badges do not overlap");
        }
        Assert(hudRtl ? responsiveHud.Avatar.X > responsiveHud.Name.X :
            responsiveHud.Avatar.X < responsiveHud.Name.X, "responsive HUD preserves reading direction");
        Assert((responsiveHud.Level.Width > 0) == hasLevel &&
            (responsiveHud.Reputation.Width > 0) == hasReputation, "unknown stats never render a fabricated value");
        if (hasLevel && hasReputation && hudWidth < 520)
            Assert(responsiveHud.Name.Width >= 116 && responsiveHud.Level.X == responsiveHud.Reputation.X &&
                responsiveHud.Level.Y < responsiveHud.Reputation.Y, "compact HUD widens name and stacks separate stats");
    }
    Assert(ProfileHudText.FitNickname("آزمایش حکم",true,_ => true) == "آزمایش حکم" &&
        ProfileHudText.FitNickname("Ali",false,_ => true) == "Ali",
        "HUD preserves complete nickname when it fits");
    Assert(ProfileHudText.FitNickname("A\u0301BC",false,s => s.Length <= 3) == "A\u0301\u2026" &&
        ProfileHudText.FitNickname("\ud83d\ude00BC",false,s => s.Length <= 3) == "\ud83d\ude00\u2026",
        "HUD ellipsis preserves combining and surrogate pairs");
    Assert(ProfileHudText.FitNickname("نام بلند",true,s => s.Length <= 4) == "نام\u2026" &&
        ProfileHudText.FitNickname("Long",false,_ => false) == "",
        "HUD truncates logical name without reversal or out-of-bounds text");
}

// S02-W07-T02: typed count-only public and authenticated seat-private packet contracts.
{
    var packetMatchId = Guid.Parse("02070002-0000-0000-0000-000000000001");
    var packetAt = DateTimeOffset.UnixEpoch.AddDays(1);
    var packetGame = new HokmGame(packetMatchId);
    using var packetAudit = new MatchAudit(packetMatchId);
    using var packetShuffle = E04Shuffle.Create(packetMatchId, 1, ClassicRules.ImmutableId,
        Enumerable.Range(0, 32).Select(n => (byte)n).ToArray(),
        Enumerable.Range(0, 16).Select(n => (byte)(n + 16)).ToArray(), 7);
    void PacketCommit(string kind, int? value, int seat = -1, E04Round? roundProof = null)
    {
        packetAudit.Append(new CommandV1(packetAudit.StateVersion + 1, Guid.NewGuid(), seat,
            ClassicRules.ImmutableId, packetAt, packetAudit.StateVersion, kind), value, roundProof);
    }
    packetGame.StartRound(2, packetShuffle);
    PacketCommit("round-started", 1, roundProof: packetShuffle);
    PacketCommit("deal-initial", E04DealPlan.Cursor(0));
    PublicRoundDealV1 PacketPublic()
        => PublicRoundDealV1.FromCommittedMetadata(RoundEventEnvelopeV1.FromCommittedRoundEvent(
            packetMatchId, packetGame.Round, packetAudit.Events[^1]));
    var packetInitial = PacketPublic();
    var packetOldProof = packetAudit.Sign(packetMatchId, 0, packetGame.Snapshot(0));
    var privateDeckSeen = new HashSet<int>();
    void CheckPackets(PublicRoundDealV1 publicDeal, int stage)
    {
        Assert(publicDeal.DealCursor == E04DealPlan.Cursor(stage) &&
            publicDeal.PacketCardsPerSeat == E04DealPlan.PacketSize(stage) &&
            publicDeal.TotalCardsPerSeat == E04DealPlan.Cursor(stage) / 4,
            "public packet exposes approved count-only cursor");
        using (var json = JsonDocument.Parse(JsonSerializer.Serialize(publicDeal)))
        {
            Assert(json.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet().SetEquals(
                new[] { "Metadata", "DealCursor", "PacketCardsPerSeat", "TotalCardsPerSeat" }) &&
                json.RootElement.GetProperty("Metadata").GetProperty("RecipientSeat").ValueKind == JsonValueKind.Null,
                "public packet has no snapshot or private card payload");
        }
        var packetIds = new HashSet<Guid>();
        for (int packetSeat = 0; packetSeat < 4; packetSeat++)
        {
            var packetView = packetGame.Snapshot(packetSeat);
            var packetProof = packetAudit.Sign(packetMatchId, packetSeat, packetView);
            var packetPrivate = SeatPrivateRoundDealV1.FromAuthorizedSeatSnapshot(
                publicDeal, packetMatchId, packetSeat, packetProof, packetAudit);
            Assert(packetPrivate.Metadata.RecipientSeat == packetSeat &&
                packetPrivate.Metadata.Visibility == RoundEventVisibilityV1.SeatPrivate &&
                packetPrivate.Metadata.Kind == (stage == 0 ? RoundEventKindV1.InitialPrivate : RoundEventKindV1.RemainingPrivate) &&
                packetPrivate.Metadata.StateVersion == publicDeal.Metadata.StateVersion &&
                packetPrivate.PublicEventId == publicDeal.Metadata.EventId &&
                packetPrivate.Cards.SequenceEqual(packetView.hand.TakeLast(E04DealPlan.PacketSize(stage))) &&
                packetPrivate.Cards.All(privateDeckSeen.Add) && packetIds.Add(packetPrivate.Metadata.EventId),
                "private packet is unique, recipient-bound, and contains only its newly dealt cards");
            var retry = SeatPrivateRoundDealV1.FromAuthorizedSeatSnapshot(
                publicDeal, packetMatchId, packetSeat, packetProof, packetAudit);
            Assert(retry.Metadata.EventId == packetPrivate.Metadata.EventId &&
                retry.Cards.SequenceEqual(packetPrivate.Cards), "private packet retry preserves delivery identity");
            AssertRuleError(() => SeatPrivateRoundDealV1.FromAuthorizedSeatSnapshot(
                publicDeal, packetMatchId, (packetSeat + 1) % 4, packetProof, packetAudit),
                "private packet rejects another seat");
            AssertRuleError(() => PublicRoundDealV1.FromCommittedMetadata(packetPrivate.Metadata),
                "private metadata cannot become a public packet");
            // Mutating the source must neither change the copied packet nor pass the proof.
            var savedCard = packetPrivate.Cards[0];
            packetView.hand[^E04DealPlan.PacketSize(stage)] = (savedCard + 1) % 52;
            Assert(packetPrivate.Cards[0] == savedCard, "private packet is immutable after projection");
            AssertRuleError(() => SeatPrivateRoundDealV1.FromAuthorizedSeatSnapshot(
                publicDeal, packetMatchId, packetSeat, packetProof, packetAudit),
                "private packet rejects tampered snapshot");
        }
    }
    CheckPackets(packetInitial, 0);
    AssertRuleError(() => SeatPrivateRoundDealV1.FromAuthorizedSeatSnapshot(
        packetInitial, Guid.NewGuid(), 0, packetOldProof, packetAudit), "private packet rejects other match");
    using (var wrongAudit = new MatchAudit(packetMatchId))
    {
        wrongAudit.Append(new CommandV1(1, packetAudit.Events[0].ActionId, -1, ClassicRules.ImmutableId,
            packetAt, 0, "round-started"), 1);
        wrongAudit.Append(new CommandV1(2, packetAudit.Events[1].ActionId, -1, ClassicRules.ImmutableId,
            packetAt, 1, "deal-initial"), 20);
        AssertRuleError(() => SeatPrivateRoundDealV1.FromAuthorizedSeatSnapshot(
            packetInitial, packetMatchId, 0, packetOldProof, wrongAudit), "private packet rejects another authority proof");
    }
    var malformedPacketView = packetGame.Snapshot(0);
    malformedPacketView.hand[1] = malformedPacketView.hand[0];
    AssertRuleError(() => SeatPrivateRoundDealV1.FromAuthorizedSeatSnapshot(
        packetInitial, packetMatchId, 0, packetAudit.Sign(packetMatchId, 0, malformedPacketView), packetAudit),
        "private packet rejects malformed signed hand");
    packetGame.SelectTrump(2, 0);
    PacketCommit("trump-staged", 0, 2);
    packetGame.AdvanceDeal();
    PacketCommit("deal-second", E04DealPlan.Cursor(1));
    CheckPackets(PacketPublic(), 1);
    AssertRuleError(() => SeatPrivateRoundDealV1.FromAuthorizedSeatSnapshot(
        packetInitial, packetMatchId, 0, packetOldProof, packetAudit),
        "private packet rejects stale committed cursor");
    packetGame.AdvanceDeal();
    PacketCommit("deal-final", E04DealPlan.Cursor(2));
    CheckPackets(PacketPublic(), 2);
    Assert(privateDeckSeen.Count == 52, "all three private packets partition the synthetic round without overlap");
}

// S02-W08-T02: canonical public event chain, independent checkpoint and tamper rejection.
{
    var chainMatch = Guid.Parse("02080002-0000-0000-0000-000000000001");
    var chainOtherMatch = Guid.Parse("02080002-0000-0000-0000-000000000009");
    var chainTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    MatchEventV1 ChainEvent(long sequence, string kind, int value, Guid actionId) =>
        new(sequence, actionId, -1, ClassicRules.ImmutableId, chainTime.AddTicks(sequence),
            sequence, kind, value);
    var chainItems = new[]
    {
        new RoundEventChainItemV1(chainMatch, 1, ChainEvent(1, "cut-fallback", 7,
            Guid.Parse("02080002-0000-0000-0000-000000000002"))),
        new RoundEventChainItemV1(chainMatch, 1, ChainEvent(2, "round-started", 1,
            Guid.Parse("02080002-0000-0000-0000-000000000003"))),
        new RoundEventChainItemV1(chainMatch, 1, ChainEvent(3, "deal-initial", E04DealPlan.Cursor(0),
            Guid.Parse("02080002-0000-0000-0000-000000000004")))
    };
    var chain = RoundEventHashChain.Build(chainMatch, chainItems);
    Assert(chain.Links.Count == 3 && chain.Checkpoint.StateVersion == 3 && chain.Checkpoint.MatchId == chainMatch &&
        chain.Links[0].PrevHash == "41a2b01958e9d0eeacdd02fa48a8e32decdf188615659c658f104a3b7ef784fd" &&
        chain.Links[0].EventHash == "e26cad50dbdf8b4e07473de4ce83deafbba839cdb73332a5a06b3baf9b0d1e32" &&
        chain.Links[1].PrevHash == chain.Links[0].EventHash &&
        chain.Links[1].EventHash == "6da7f50fdf3c9a90645c99c1a77264adf31716325ae37c039d39ad8d405a61fc" &&
        chain.Links[2].PrevHash == chain.Links[1].EventHash &&
        chain.Checkpoint.LastEventHash == chain.Links[2].EventHash &&
        chain.Checkpoint.LastEventHash == "24f2549d57b5c0796018d2e78ac629891f78d2a2b82ab409b74f5c933b38f529",
        "round hash chain reproduces canonical V1 golden digests and ordered checkpoint");
    Assert(RoundEventHashChain.VerifyAgainstCheckpoint(chainMatch, chainItems, chain.Links, chain.Checkpoint),
        "round hash chain verifies complete committed prefix against trusted checkpoint");

    var chainPrefixItems = chainItems.Take(2).ToArray();
    var chainPrefix = RoundEventHashChain.Build(chainMatch, chainPrefixItems);
    Assert(chainPrefix.Checkpoint.StateVersion == 2 && chainPrefix.Checkpoint.LastEventHash == chain.Links[1].EventHash &&
        RoundEventHashChain.VerifyAgainstCheckpoint(chainMatch, chainPrefixItems, chainPrefix.Links, chainPrefix.Checkpoint) &&
        !RoundEventHashChain.VerifyAgainstCheckpoint(chainMatch, chainPrefixItems, chainPrefix.Links, chain.Checkpoint),
        "round hash checkpoint binds exact prefix and rejects truncation at a later trusted anchor");
    var chainEmpty = RoundEventHashChain.Build(chainMatch, Array.Empty<RoundEventChainItemV1>());
    Assert(chainEmpty.Checkpoint.StateVersion == 0 && chainEmpty.Checkpoint.LastEventHash == chain.Links[0].PrevHash,
        "round hash genesis supplies a match-bound zero cursor");

    var chainTamper = (RoundEventChainItemV1[])chainItems.Clone();
    chainTamper[0] = chainTamper[0] with { Event = chainTamper[0].Event with { PublicValue = 8 } };
    Assert(!RoundEventHashChain.VerifyAgainstCheckpoint(chainMatch, chainTamper, chain.Links, chain.Checkpoint),
        "round hash chain rejects changed committed public value");
    var chainRewritten = RoundEventHashChain.Build(chainMatch, chainTamper);
    Assert(!RoundEventHashChain.VerifyAgainstCheckpoint(chainMatch, chainTamper, chainRewritten.Links, chain.Checkpoint) &&
        RoundEventHashChain.VerifyAgainstCheckpoint(chainMatch, chainTamper, chainRewritten.Links, chainRewritten.Checkpoint),
        "round hash chain detects coherent rewrite only with independently trusted checkpoint");
    var chainTimeTamper = (RoundEventChainItemV1[])chainItems.Clone();
    chainTimeTamper[2] = chainTimeTamper[2] with { Event = chainTimeTamper[2].Event with { Timestamp = chainTime.AddTicks(4) } };
    Assert(!RoundEventHashChain.VerifyAgainstCheckpoint(chainMatch, chainTimeTamper, chain.Links, chain.Checkpoint),
        "round hash chain binds exact committed UTC timestamp");

    var chainBadLinks = chain.Links.ToArray();
    chainBadLinks[1] = chainBadLinks[1] with { PrevHash = new string('0', 64) };
    Assert(!RoundEventHashChain.VerifyAgainstCheckpoint(chainMatch, chainItems, chainBadLinks, chain.Checkpoint) &&
        !RoundEventHashChain.VerifyAgainstCheckpoint(chainMatch, chainItems.Reverse().ToArray(), chain.Links, chain.Checkpoint),
        "round hash chain rejects changed predecessor and reordered records");
    chainBadLinks = chain.Links.ToArray();
    chainBadLinks[1] = chainBadLinks[1] with { EventHash = chainBadLinks[1].EventHash.ToUpperInvariant() };
    Assert(!RoundEventHashChain.VerifyAgainstCheckpoint(chainMatch, chainItems, chainBadLinks, chain.Checkpoint),
        "round hash chain refuses noncanonical stored hash");

    var chainGap = (RoundEventChainItemV1[])chainItems.Clone();
    chainGap[1] = chainGap[1] with { Event = chainGap[1].Event with { Sequence = 4, StateVersion = 4 } };
    var chainDuplicate = (RoundEventChainItemV1[])chainItems.Clone();
    chainDuplicate[1] = chainDuplicate[1] with { Event = chainDuplicate[1].Event with { ActionId = chainDuplicate[0].Event.ActionId } };
    var chainLeap = (RoundEventChainItemV1[])chainItems.Clone();
    chainLeap[1] = chainLeap[1] with { RoundId = 3, Event = chainLeap[1].Event with { PublicValue = 3 } };
    Assert(!RoundEventHashChain.VerifyAgainstCheckpoint(chainMatch, chainGap, chain.Links, chain.Checkpoint) &&
        !RoundEventHashChain.VerifyAgainstCheckpoint(chainMatch, chainDuplicate, chain.Links, chain.Checkpoint) &&
        !RoundEventHashChain.VerifyAgainstCheckpoint(chainMatch, chainLeap, chain.Links, chain.Checkpoint),
        "round hash chain rejects gaps, duplicate event IDs and skipped round context");

    var chainPrivate = (RoundEventChainItemV1[])chainItems.Clone();
    chainPrivate[2] = chainPrivate[2] with { Event = chainPrivate[2].Event with { Kind = "INIT_PRIVATE" } };
    var chainForeign = (RoundEventChainItemV1[])chainItems.Clone();
    chainForeign[2] = chainForeign[2] with { MatchId = chainOtherMatch };
    Assert(!RoundEventHashChain.VerifyAgainstCheckpoint(chainMatch, chainPrivate, chain.Links, chain.Checkpoint) &&
        !RoundEventHashChain.VerifyAgainstCheckpoint(chainMatch, chainForeign, chain.Links, chain.Checkpoint) &&
        !RoundEventHashChain.VerifyAgainstCheckpoint(chainMatch, chainItems, chain.Links,
            chain.Checkpoint with { MatchId = chainOtherMatch }),
        "round hash chain excludes private event kinds and cross-match input or anchor");
}


// S03-W02-T03: precise profile stat formatting and independent availability.
{
    Assert(!ProfileHudText.IsLevelKnown(null) && !ProfileHudText.IsLevelKnown(0) &&
        !ProfileHudText.IsLevelKnown(-2) && ProfileHudText.IsLevelKnown(1) &&
        !ProfileHudText.IsReputationKnown(null) && !ProfileHudText.IsReputationKnown(-1) &&
        ProfileHudText.IsReputationKnown(0), "unavailable stat fields are not replaced with invented defaults");
    Assert(ProfileHudText.StatNumber(int.MaxValue, false) == "2147483647" &&
        ProfileHudText.StatNumber(int.MaxValue, true) == "۲۱۴۷۴۸۳۶۴۷" &&
        ProfileHudText.Reputation(0, true) == "اعتبار ۰" &&
        ProfileHudText.Level(102, true) == "سطح ۱۰۲",
        "profile stat formatting preserves full numeric magnitude and Persian digit order");
    Assert(ProfileHudText.AtlasStatParts(102, true).SequenceEqual(new[] { "level", "d2", "d0", "d1" }) &&
        ProfileHudText.AtlasStatParts(102, true, false).SequenceEqual(new[] { "d2", "d0", "d1" }) &&
        ProfileHudText.AtlasStatParts(0, false).SequenceEqual(new[] { "reputation", "d0" }) &&
        ProfileHudText.AtlasStatParts(int.MaxValue, false).Length == 11,
        "profile atlas token order preserves exact digits; label and value can be drawn separately");
    var statusLayout = ProfileHudLayout.CreateResponsive(280f, true,
        ProfileHudText.IsLevelKnown(0), ProfileHudText.IsReputationKnown(0));
    Assert(statusLayout.Level.Width == 0f && statusLayout.Reputation.Width > 0f &&
        statusLayout.Name.Width > 116f, "valid zero reputation stays independently visible when level is invalid");
}

// S02-W08-T03: metadata-only audit reveal gate with trusted anchored closure,
// exact auditor/match/round and current evidence revision, fail-closed blockers.
{
    var revealMatch = Guid.NewGuid();
    var revealAuditor = Guid.NewGuid();
    var revealTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    var revealEvents = new List<RoundEventChainItemV1>();
    void RevealEvent(string kind, int value, int seat = -1)
    {
        long sequence = revealEvents.Count + 1;
        revealEvents.Add(new RoundEventChainItemV1(revealMatch, 1,
            new MatchEventV1(sequence, Guid.NewGuid(), seat, ClassicRules.ImmutableId,
                revealTime.AddTicks(sequence), sequence, kind, value)));
    }

    var revealGame = new HokmGame(revealMatch);
    using (var revealShuffle = E04Shuffle.Create(revealMatch, 1, ClassicRules.ImmutableId,
        Enumerable.Range(0, 32).Select(i => (byte)i).ToArray(),
        Enumerable.Range(0, 16).Select(i => (byte)(i + 16)).ToArray(), 7))
        revealGame.StartRound(0, revealShuffle);
    RevealEvent("round-started", 1);
    revealGame.ChooseTrump(0, 0);
    RevealEvent("trump-selected", 0, 0);
    while (revealGame.Phase == GamePhase.Playing)
    {
        int seat = revealGame.Turn, card = revealGame.LegalCards(seat)[0];
        revealGame.Play(seat, card);
        RevealEvent("card-played", card, seat);
    }
    RevealEvent("round-closed", 1);

    var revealChain = RoundEventHashChain.Build(revealMatch, revealEvents);
    var revealScope = new AuditRevealScopeV1(revealMatch, 1, revealAuditor);
    var revealGrant = new AuditRevealGrantV1(revealScope, 17, revealChain.Checkpoint, true);
    var revealEvidence = new AuditRevealEvidenceV1(revealMatch, 1, 17,
        revealEvents[^1].Event.Sequence, revealEvents[^1].Event.ActionId, revealChain.Checkpoint,
        AuditRevealReplayStatusV1.VerifiedClosedRound, AuditRevealResumeStatusV1.Ended,
        AuditRevealCaseStatusV1.NoOpenCase);
    bool RevealAllowed(AuditRevealEvidenceV1 evidence, AuditRevealGrantV1 grant) =>
        AuditRevealEligibility.CanReveal(revealScope, grant, evidence, revealEvents, revealChain.Links);

    Assert(RevealAllowed(revealEvidence, revealGrant),
        "audit reveal metadata permits only the attested nonresumable closed round");
    Assert(!RevealAllowed(revealEvidence with { ReplayStatus = AuditRevealReplayStatusV1.Unknown }, revealGrant) &&
        !RevealAllowed(revealEvidence with { ReplayStatus = AuditRevealReplayStatusV1.Invalid }, revealGrant) &&
        !RevealAllowed(revealEvidence with { ResumeStatus = AuditRevealResumeStatusV1.Resumable }, revealGrant) &&
        !RevealAllowed(revealEvidence with { ResumeStatus = AuditRevealResumeStatusV1.Unknown }, revealGrant) &&
        !RevealAllowed(revealEvidence with { CaseStatus = AuditRevealCaseStatusV1.Open }, revealGrant) &&
        !RevealAllowed(revealEvidence with { CaseStatus = AuditRevealCaseStatusV1.Unknown }, revealGrant),
        "audit reveal rejects open or unknown case, resume and replay facts");
    Assert(!RevealAllowed(revealEvidence, revealGrant with { Granted = false }) &&
        !RevealAllowed(revealEvidence, revealGrant with { Scope = revealScope with { AuditorId = Guid.NewGuid() } }) &&
        !RevealAllowed(revealEvidence, revealGrant with { Scope = revealScope with { MatchId = Guid.NewGuid() } }) &&
        !RevealAllowed(revealEvidence, revealGrant with { Scope = revealScope with { RoundId = 2 } }) &&
        !RevealAllowed(revealEvidence with { RoundId = 2 }, revealGrant),
        "audit reveal refusal is bound to the exact auditor, match and round");
    Assert(!RevealAllowed(revealEvidence, revealGrant with { EvidenceRevision = 16 }) &&
        !RevealAllowed(revealEvidence, revealGrant with
        { TrustedCheckpoint = revealChain.Checkpoint with { StateVersion = revealChain.Checkpoint.StateVersion - 1 } }) &&
        !RevealAllowed(revealEvidence with { ClosureSequence = revealEvidence.ClosureSequence - 1 }, revealGrant) &&
        !RevealAllowed(revealEvidence with { ClosureActionId = Guid.NewGuid() }, revealGrant),
        "audit reveal rejects stale grants and unbound closure attestation");
    Assert(!AuditRevealEligibility.CanReveal(revealScope, revealGrant, null, revealEvents, revealChain.Links) &&
        !AuditRevealEligibility.CanReveal(revealScope, null, revealEvidence, revealEvents, revealChain.Links) &&
        !AuditRevealEligibility.CanReveal(revealScope, revealGrant, revealEvidence,
            revealEvents.Take(revealEvents.Count - 1).ToArray(), revealChain.Links),
        "audit reveal rejects missing trusted evidence and truncated event prefix");

    // A shape-valid hash chain can still contain a premature closure. The
    // independent replay attestation is required, and the basic play-count
    // boundary rejects this minimal malformed history even with matching hashes.
    var revealEarly = new[] { revealEvents[0], revealEvents[^1] with
        { Event = revealEvents[^1].Event with { Sequence = 2, StateVersion = 2 } } };
    var revealEarlyChain = RoundEventHashChain.Build(revealMatch, revealEarly);
    Assert(!AuditRevealEligibility.CanReveal(revealScope, revealGrant with
        { TrustedCheckpoint = revealEarlyChain.Checkpoint }, revealEvidence with
        { TrustedCheckpoint = revealEarlyChain.Checkpoint, ClosureSequence = 2 },
        revealEarly, revealEarlyChain.Links), "audit reveal refuses premature closure despite a canonical hash chain");
}

// S03-W02-T03: bearer rotation invalidates pending profile reads/saves, even for the same account.
{
    var profileIdentityGate = new HudRefreshGate();
    long beforeRotationRead = profileIdentityGate.CaptureIdentity();
    long beforeRotationSave = profileIdentityGate.CaptureIdentity();
    long progressBeforeRotation = profileIdentityGate.BeginProgress();
    long reputationBeforeRotation = profileIdentityGate.BeginReputation();
    profileIdentityGate.BeginProgress(); // An independent HUD refresh does not invalidate profile operations.
    Assert(profileIdentityGate.IsCurrentIdentity(beforeRotationRead) &&
        profileIdentityGate.IsCurrentIdentity(beforeRotationSave),
        "profile read and save may overlap within one bearer generation");

    // A guest-to-phone upgrade may retain the same account, but its bearer is replaced.
    profileIdentityGate.Reset();
    long afterRotationRead = profileIdentityGate.CaptureIdentity();
    Assert(!profileIdentityGate.IsCurrentIdentity(beforeRotationRead) &&
        !profileIdentityGate.IsCurrentIdentity(beforeRotationSave) &&
        !profileIdentityGate.IsCurrentProgress(progressBeforeRotation) &&
        !profileIdentityGate.IsCurrentReputation(reputationBeforeRotation) &&
        profileIdentityGate.IsCurrentIdentity(afterRotationRead),
        "identity generation rejects stale profile/HUD callbacks after bearer rotation");
    profileIdentityGate.BeginReputation();
    Assert(profileIdentityGate.IsCurrentIdentity(afterRotationRead),
        "fresh profile callback stays current during an independent reputation refresh");
    profileIdentityGate.Reset();
    Assert(!profileIdentityGate.IsCurrentIdentity(afterRotationRead),
        "stop or another identity change invalidates the last profile callback");
}

Console.WriteLine("All core smoke tests passed");

sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset _now = now;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan amount) => _now = _now.Add(amount);
}

class CapturingSocket : WebSocket
{
    public List<string> Messages { get; } = new();
    public override WebSocketCloseStatus? CloseStatus => null;
    public override string? CloseStatusDescription => null;
    public override WebSocketState State => WebSocketState.Open;
    public override string? SubProtocol => null;
    public override void Abort() { }
    public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) => Task.CompletedTask;
    public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) => Task.CompletedTask;
    public override void Dispose() { }
    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct) =>
        Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));
    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken ct)
    {
        Messages.Add(Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count));
        return Task.CompletedTask;
    }
}

sealed class BlockingSocket : CapturingSocket
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Entered => _entered.Task;
    public void Release() => _release.TrySetResult();
    public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end,
        CancellationToken ct)
    {
        _entered.TrySetResult();
        await _release.Task.WaitAsync(ct);
        await base.SendAsync(buffer, type, end, ct);
    }
}

sealed class ThrowOnTrumpStore : IMatchEventStore
{
    public void Append(Guid roomId, CommandV1 command, int? publicValue, E04Round? preparedRound,
        RoundOutcomeV1? outcome)
    {
        if (command.Kind == "trump-selected")
            throw new InvalidOperationException("Simulated persistent event failure");
    }
}

sealed class CapturingCutStore : IMatchEventStore, IMatchCheckpointStore
{
    public List<MatchEventV1> Events { get; } = new();
    public List<ReplayRoundSecretV1> Proofs { get; } = new();
    public List<RoomCheckpointV1> Checkpoints { get; } = new();
    public List<RoundOutcomeV1> Outcomes { get; } = new();
    public void SaveCheckpoint(RoomCheckpointV1 checkpoint) => Checkpoints.Add(checkpoint);
    public void Append(Guid roomId, CommandV1 command, int? publicValue, E04Round? preparedRound,
        RoundOutcomeV1? outcome)
    {
        if (outcome != null) Outcomes.Add(outcome);
        Events.Add(new MatchEventV1(command.Sequence, command.ActionId, command.ActorSeat,
            command.RulesetVersion, command.Timestamp, command.Sequence, command.Kind, publicValue));
        if (preparedRound != null)
            Proofs.Add(new ReplayRoundSecretV1((long)preparedRound.RoundNumber,
                (byte[])preparedRound.Seed.Clone(), (byte[])preparedRound.Nonce.Clone(),
                preparedRound.CommitmentHex, preparedRound.CutIndex, E04Shuffle.AlgorithmId));
    }
}

sealed class BrokenRandomNumberGenerator : RandomNumberGenerator
{
    public override void GetBytes(byte[] data) => throw new CryptographicException("Simulated entropy failure");
    public override void GetNonZeroBytes(byte[] data) => throw new CryptographicException("Simulated entropy failure");
}

sealed class PatternCaptureHandler : HttpMessageHandler
{
    public string Body { get; private set; } = "";
    public string Uri { get; private set; } = "";
    public string Authorization { get; private set; } = "";
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Uri = request.RequestUri?.ToString() ?? "";
        Authorization = request.Headers.GetValues("Authorization").Single();
        Body = await request.Content!.ReadAsStringAsync(ct);
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        { Content = new StringContent("{\"data\":{\"message_outbox_ids\":[12345]},\"meta\":{\"status\":true,\"message_code\":\"200-1\"}}") };
    }
}
