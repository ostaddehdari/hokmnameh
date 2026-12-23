using Microsoft.AspNetCore.RateLimiting;
using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using System.Net.WebSockets;
using Hokmnameh.Api;
using Hokmnameh.Core;

// Operator-only container CLI. No replay or raw proof is exposed through HTTP/WS.
if (args is ["--verify-replay", var matchText])
{
    if (!Guid.TryParse(matchText, out var matchId)) throw new ArgumentException("Invalid match ID");
    var settings = new ConfigurationBuilder().AddEnvironmentVariables().Build();
    var store = new PostgresMatchStore(settings.GetConnectionString("Postgres") ?? "",
        settings["Hokm:AuditKeyBase64"] ?? "", "free");
    using var bundle = store.LoadReplay(matchId);
    var replay = MatchReplay.Rebuild(bundle);
    var snapshot = replay.Game.Snapshot(0);
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
    {
        format = ReplayBundleV1.Format, matchId,
        stateVersion = replay.StateVersion, closedRounds = replay.ClosedRounds,
        phase = snapshot.phase, round = snapshot.round, score = snapshot.matchPoints,
        commitment = snapshot.shuffleCommitment
    }));
    return;
}

// Operator-only proof verification. No HTTP/WS route or secret material in the report.
// A replay-verification success is not a reveal authorization or proof of finality.
if (args.Length > 0 && args[0] == "--verify-audit")
{
    AuditReplayVerificationV1 result;
    if (args.Length != 2 || !Guid.TryParse(args[1], out var auditMatchId) || auditMatchId == Guid.Empty)
        result = new(false, AuditReplayFailureV1.InvalidFormat, 0, 0, 0, false);
    else
    {
        try
        {
            var settings = new ConfigurationBuilder().AddEnvironmentVariables().Build();
            var store = new PostgresMatchStore(settings.GetConnectionString("Postgres") ?? "",
                settings["Hokm:AuditKeyBase64"] ?? "", "free");
            using var bundle = store.LoadReplay(auditMatchId);
            result = MatchReplay.VerifyAudit(bundle);
        }
        catch (Exception)
        {
            // Invalid config, expired/missing proof, authentication tag failure or
            // unavailable store all fail closed without propagating exception text.
            result = new(false, AuditReplayFailureV1.ProofUnavailableOrUnreadable, 0, 0, 0, false);
        }
    }
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
    {
        format = "hokmnameh-audit-verify-v1", verified = result.Verified,
        failure = result.Failure.ToString(), sequence = result.Sequence, round = result.Round,
        closedRounds = result.ClosedRounds, allRoundsClosed = result.AllRoundsClosed
    }));
    Environment.ExitCode = result.Verified ? 0 : 1;
    return;
}

// Operator-only aggregate snapshot. Normal HTTP hosting never calls this reader.
if (args.Length > 0 && args[0] == "--royal-health")
{
    var settings = new ConfigurationBuilder().AddEnvironmentVariables().Build();
    Environment.ExitCode = await RoyalOperationalHealthReader.RunAsync(args, settings);
    return;
}

static string RatePartition(HttpContext context) =>
    $"ip:{context.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";

static RateLimitPartition<string> FixedWindow(string key, int permits, TimeSpan window) =>
    RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
    {
        PermitLimit = permits,
        Window = window,
        QueueLimit = 0,
        AutoReplenishment = true
    });

static bool TryVersion(HttpRequest request, out long version)
{
    var tag = request.Headers.IfMatch.ToString();
    version = 0;
    return tag.Length >= 3 && tag[0] == '"' && tag[^1] == '"' &&
        long.TryParse(tag[1..^1], out version) && version > 0;
}

if (args is ["--beta-funnel-summary", ..])
{
    var settings = new ConfigurationBuilder().AddEnvironmentVariables().Build();
    Environment.ExitCode = await BetaFunnelEndpoints.RunSummaryAsync(args, settings);
    return;
}

if (args is ["--prune-identity-credentials", ..])
{
    var settings = new ConfigurationBuilder().AddEnvironmentVariables().Build();
    Environment.ExitCode = await IdentityCredentialRetention.RunAsync(args, settings);
    return;
}

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<AuthService>();
builder.Services.AddSingleton<IPhoneVerificationSender, DisabledPhoneVerificationSender>();
builder.Services.AddSingleton<DevPhoneAuth>();
builder.Services.AddSingleton<AdminPortal>();
builder.Services.AddSingleton<ShahHokmCredential>();
builder.Services.AddSingleton<ShahHokmPortal>();
builder.Services.AddSingleton<AdminSettingsStore>();
builder.Services.AddSingleton<SmsDeliveryJournal>();
builder.Services.AddHttpClient<IpPanelPatternSender>(client => client.Timeout = TimeSpan.FromSeconds(10))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<PhoneOtpAuth>();
builder.Services.AddSingleton(sp => new PlayerProfileService(sp.GetRequiredService<IConfiguration>()
    .GetConnectionString("Postgres") ?? throw new InvalidOperationException("PostgreSQL required")));
builder.Services.AddSingleton(sp => new XpLedger(sp.GetRequiredService<IConfiguration>()
    .GetConnectionString("Postgres") ?? throw new InvalidOperationException("PostgreSQL required")));
builder.Services.AddSingleton(sp => new AcademyProgress(sp.GetRequiredService<IConfiguration>()
    .GetConnectionString("Postgres") ?? throw new InvalidOperationException("PostgreSQL required")));
builder.Services.AddSingleton(sp => new BehaviorReview(sp.GetRequiredService<IConfiguration>()
    .GetConnectionString("Postgres") ?? throw new InvalidOperationException("PostgreSQL required")));
builder.Services.AddSingleton<RoomDirectory>();
builder.Services.AddRankedSessionAllocator();
builder.Services.AddHostedService<MatchTicker>();
if (builder.Environment.IsDevelopment())
{
    builder.Services.AddSingleton<ArenaRollout>();
    builder.Services.AddSingleton<ArenaBalanceMetrics>();
    builder.Services.AddSingleton(services => new ArenaOnline(TimeProvider.System,
        services.GetRequiredService<ArenaRollout>(), services.GetRequiredService<ArenaBalanceMetrics>()));
    builder.Services.AddHostedService<ArenaOnline>(services => services.GetRequiredService<ArenaOnline>());
}
builder.Services.AddHealthChecks();
builder.Services.AddOpenApi("v1");
builder.Services.ConfigureHttpJsonOptions(opts => opts.SerializerOptions.IncludeFields = true);
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    // Only proxy traffic from the local Nginx frontend. Never trust arbitrary client XFF.
    options.KnownProxies.Add(IPAddress.Loopback);
});
builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy("auth-guest", context =>
        FixedWindow(RatePartition(context), 10, TimeSpan.FromMinutes(5)));
    options.AddPolicy("auth-phone-dev-request", context =>
        FixedWindow(RatePartition(context), 5, TimeSpan.FromMinutes(5)));
    options.AddPolicy("auth-phone-dev-verify", context =>
        FixedWindow(RatePartition(context), 5, TimeSpan.FromMinutes(5)));
    options.AddPolicy("auth-phone-otp-request", context =>
        FixedWindow(RatePartition(context), 5, TimeSpan.FromMinutes(5)));
    options.AddPolicy("auth-phone-otp-verify", context =>
        FixedWindow(RatePartition(context), 10, TimeSpan.FromMinutes(5)));
    options.AddPolicy("authenticated-command", context =>
        FixedWindow(RatePartition(context), 120, TimeSpan.FromMinutes(1)));
    options.AddPolicy("social-write", context =>
        FixedWindow(RatePartition(context), 20, TimeSpan.FromMinutes(1)));
    options.AddPolicy("arena-command", context =>
        FixedWindow(RatePartition(context), 240, TimeSpan.FromMinutes(1)));
    options.AddPolicy("websocket-connect", context =>
        FixedWindow(RatePartition(context), 20, TimeSpan.FromMinutes(1)));
    options.AddPolicy("admin-login", context =>
        FixedWindow(RatePartition(context), 5, TimeSpan.FromMinutes(15)));
    options.AddPolicy("shah-admin-login", context =>
        FixedWindow(RatePartition(context), 5, TimeSpan.FromMinutes(15)));
    options.AddPolicy("shah-admin-write", context =>
        FixedWindow(RatePartition(context), 10, TimeSpan.FromMinutes(15)));
    options.AddPolicy("admin-write", context =>
        FixedWindow(RatePartition(context), 10, TimeSpan.FromMinutes(15)));
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.ContentType = "application/problem+json";
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            context.HttpContext.Response.Headers["Retry-After"] =
                Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
        }
        await context.HttpContext.Response.WriteAsJsonAsync(new
        {
            type = "https://www.rfc-editor.org/rfc/rfc6585#section-4",
            title = "Too many requests",
            status = StatusCodes.Status429TooManyRequests
        }, cancellationToken);
    };
});
builder.Services.AddDecisionReports(builder.Configuration);
builder.AddDevelopmentRoyalOperations();
var app = builder.Build();
app.Services.GetRequiredService<AdminPortal>().Map(app);
app.Services.GetRequiredService<ShahHokmPortal>().Map(app);
app.UseForwardedHeaders();
app.UseHokmOperationalTelemetry();
app.UseHokmReleaseCompatibility();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
app.UseRateLimiter();
if (app.Configuration.GetValue<bool>("Hokm:EnableSwagger"))
{
    app.MapOpenApi("/hokmnameh/swagger/{documentName}/swagger.json");
    app.UseSwaggerUI(options =>
    {
        options.RoutePrefix = "hokmnameh/swagger";
        options.SwaggerEndpoint("/hokmnameh/swagger/v1/swagger.json", "Hokmnameh API");
    });
}
var api = app.MapGroup("/hokmnameh");
api.MapDevelopmentBetaFunnel(app);
api.MapDevelopmentSocialProfiles(app);
api.MapDevelopmentLobbySnapshot(app);
api.MapDevelopmentSocialClubs(app);
api.MapDevelopmentSocialLeaderboard(app);
api.MapDevelopmentArena(app);
api.MapDevelopmentRoyalFocus(app);
api.MapDevelopmentRoyalPlayer(app);
api.MapDevelopmentRoyalHallPlayer(app);
api.MapDevelopmentRoyalVictory(app);
api.MapDevelopmentRoyalEquipment(app);
api.MapDevelopmentRoyalOperations(app);
api.MapDevelopmentRoyalShowcase(app);
api.MapDevelopmentRankedNetworkProbe(app);
api.MapDevelopmentRankedQueue(app);
api.MapDevelopmentRankedPolicy(app);
api.MapDevelopmentRankedIntegrity(app);
api.MapDevelopmentRankedRecovery(app);
api.MapDevelopmentRankedStart(app);
api.MapSponsoredSkinPresentation(app.Configuration);
api.MapDecisionReports(app.Services);
if (api.MapSponsoredTournaments(app.Configuration))
    api.MapSponsorshipOperatorPage();
using var landingStream = typeof(AuthService).Assembly.GetManifestResourceStream("Hokmnameh.Api.Landing")
    ?? throw new InvalidOperationException("Landing resource missing from API image");
using var landingReader = new StreamReader(landingStream);
var landingHtml = landingReader.ReadToEnd();
api.MapGet("/", () => Results.Content(landingHtml, "text/html; charset=utf-8"));
api.MapGet("/health/live", () => Results.Ok(new { status = "live", service = "hokmnameh-api", version = "0.1.0" }));
api.MapGet("/health/ready", async (AuthService auth, CancellationToken ct) =>
    await auth.ReadyAsync(ct) ? Results.Ok(new { status = "ready" }) : Results.StatusCode(503));

api.MapPost("/api/v1/identity/guest", async (HttpRequest request, AuthService auth, CancellationToken ct) =>
{
    var guest = await auth.CreateGuestAsync(request, ct);
    return Results.Created("/hokmnameh/api/v1/identity/me", guest);
}).RequireRateLimiting("auth-guest");

// Never register the fixed-code routes in Production, even if the flag is accidentally set.
if (DevPhoneAuth.IsEnabled(app.Environment.EnvironmentName,
    app.Configuration.GetValue<bool>("Hokm:EnableFakePhoneLogin")))
{
    api.MapPost("/api/v1/identity/dev-phone/request", async (HttpContext context,
        DevPhoneRequest body, AuthService auth, DevPhoneAuth phone, CancellationToken ct) =>
    {
        if (context.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote))
            return Results.NotFound();
        try
        {
            var guest = await auth.ValidateAsync(context.Request, ct);
            return Results.Ok(await phone.RequestAsync(body.Phone, guest?.AccountId, ct));
        }
        catch (DevPhoneException e) { return Results.Problem(title: e.Code, statusCode: e.Status); }
        catch (Npgsql.PostgresException e) when (e.SqlState == "23505")
        { return Results.Conflict(new { error = "phone_conflict" }); }
    }).RequireRateLimiting("auth-phone-dev-request");

    api.MapPost("/api/v1/identity/dev-phone/verify", async (HttpContext context,
        DevPhoneVerify body, DevPhoneAuth phone, CancellationToken ct) =>
    {
        if (context.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote))
            return Results.NotFound();
        try { return Results.Ok(await phone.VerifyAsync(body, ct)); }
        catch (DevPhoneException e) { return Results.Problem(title: e.Code, statusCode: e.Status); }
        catch (Npgsql.PostgresException e) when (e.SqlState == "23505")
        { return Results.Conflict(new { error = "phone_conflict" }); }
    }).RequireRateLimiting("auth-phone-dev-verify");
}

api.MapPost("/api/v1/identity/phone/request", async (HttpContext context,
    DevPhoneRequest body, PhoneOtpAuth phone, CancellationToken ct) =>
{
    context.Response.Headers.CacheControl = "private, no-store";
    try
    {
        return Results.Ok(await phone.RequestForClientAsync(body.Phone, context.Request, ct));
    }
    catch (DevPhoneException e) { return Results.Problem(title: e.Code, statusCode: e.Status); }
    catch (Npgsql.PostgresException e) when (e.SqlState == "23505")
    { return Results.Conflict(new { error = "phone_conflict" }); }
}).RequireRateLimiting("auth-phone-otp-request");

api.MapPost("/api/v1/identity/phone/verify", async (HttpRequest request, DevPhoneVerify body,
    PhoneOtpAuth phone, CancellationToken ct) =>
{
    request.HttpContext.Response.Headers.CacheControl = "private, no-store";
    try { return Results.Ok(await phone.VerifyForClientAsync(body, request, ct)); }
    catch (DevPhoneException e) { return Results.Problem(title: e.Code, statusCode: e.Status); }
    catch (Npgsql.PostgresException e) when (e.SqlState == "23505")
    { return Results.Conflict(new { error = "phone_conflict" }); }
}).RequireRateLimiting("auth-phone-otp-verify");

api.MapGet("/api/v1/identity/me", async (HttpRequest req, AuthService auth, CancellationToken ct) =>
{
    req.HttpContext.Response.Headers.CacheControl = "private, no-store";
    var identity = await auth.ValidateAsync(req, ct);
    return identity == null ? Results.Unauthorized() : Results.Ok(identity);
}).RequireRateLimiting("authenticated-command");

api.MapPost("/api/v1/identity/logout", async (HttpRequest req, AuthService auth, CancellationToken ct) =>
    await auth.LogoutAsync(req, ct) ? Results.NoContent() : Results.Unauthorized())
    .RequireRateLimiting("authenticated-command");

api.MapGet("/api/v1/identity/sessions", async (HttpRequest req, AuthService auth, CancellationToken ct) =>
{
    req.HttpContext.Response.Headers.CacheControl = "private, no-store";
    var identity = await auth.ValidateAsync(req, ct);
    if (identity == null) return Results.Unauthorized();
    var sessions = await auth.ListSessionsAsync(identity.AccountId, req, ct);
    return sessions == null ? Results.Unauthorized() : Results.Ok(sessions);
}).RequireRateLimiting("authenticated-command");

api.MapDelete("/api/v1/identity/sessions/{sessionId:guid}", async (Guid sessionId,
    HttpRequest req, AuthService auth, CancellationToken ct) =>
{
    var identity = await auth.ValidateAsync(req, ct);
    if (identity == null) return Results.Unauthorized();
    return (await auth.RevokeSessionAsync(identity.AccountId, sessionId, req, ct)) switch
    {
        SessionRevokeResult.Revoked => Results.NoContent(),
        SessionRevokeResult.NotFound => Results.NotFound(),
        _ => Results.Unauthorized()
    };
}).RequireRateLimiting("authenticated-command");

api.MapGet("/api/v1/catalog/cosmetics", () =>
    TypedResults.Ok(CosmeticCatalog.Starter.AvailableAt(DateTimeOffset.UtcNow)));

var tableReactionsEnabled = api.MapTableReactionResults(builder.Configuration);
api.MapGet("/api/v1/catalog/table-reactions", () =>
    TypedResults.Ok(TableReactionCatalog.View with { DeliveryEnabled = tableReactionsEnabled }));

api.MapGet("/api/v1/profile/progress", async (HttpRequest req, AuthService auth,
    XpLedger progress, CancellationToken ct) =>
{
    var identity = await auth.ValidateAsync(req, ct);
    if (identity == null) return Results.Unauthorized();
    var value = await progress.ReadAsync(identity.AccountId, ct);
    return value == null ? Results.NotFound() : Results.Ok(value);
}).RequireRateLimiting("authenticated-command");

api.MapGet("/api/v1/academy/progress", async (HttpRequest req, AuthService auth,
    AcademyProgress academy, CancellationToken ct) =>
{
    var identity = await auth.ValidateAsync(req, ct);
    if (identity == null) return Results.Unauthorized();
    return Results.Ok(await academy.ReadAsync(identity.AccountId, ct));
}).RequireRateLimiting("authenticated-command");

api.MapGet("/api/v1/academy/recent-rounds", async (HttpContext context, AuthService auth,
    AcademyProgress academy, CancellationToken ct) =>
{
    context.Response.Headers.CacheControl = "private, no-store";
    var identity = await auth.ValidateAsync(context.Request, ct);
    if (identity == null) return Results.Unauthorized();
    return Results.Ok(await academy.ReadRecentRoundsAsync(identity.AccountId, ct));
}).RequireRateLimiting("authenticated-command");

api.MapPost("/api/v1/academy/starter-credit/claim", async (HttpRequest req, AuthService auth,
    AcademyProgress academy, CancellationToken ct) =>
{
    var identity = await auth.ValidateAsync(req, ct);
    if (identity == null) return Results.Unauthorized();
    var progress = await academy.ClaimAsync(identity.AccountId, ct);
    return progress.StarterClaimed ? Results.Ok(progress) : Results.Conflict(progress);
}).RequireRateLimiting("authenticated-command");

api.MapGet("/api/v1/profile", async (HttpContext context, AuthService auth,
    PlayerProfileService profiles, CancellationToken ct) =>
{
    var identity = await auth.ValidateAsync(context.Request, ct);
    if (identity == null) return Results.Unauthorized();
    var profile = await profiles.ReadAsync(identity.AccountId, ct);
    if (profile == null) return Results.NotFound();
    context.Response.Headers.ETag = $"\"{profile.Version}:{profile.NicknameVersion}\"";
    return Results.Ok(profile);
}).RequireRateLimiting("authenticated-command");

api.MapPut("/api/v1/profile", async (HttpContext context, UpdatePlayerProfileRequest body,
    AuthService auth, PlayerProfileService profiles, CancellationToken ct) =>
{
    var identity = await auth.ValidateAsync(context.Request, ct);
    if (identity == null) return Results.Unauthorized();
    var etag = context.Request.Headers.IfMatch.ToString();
    if (string.IsNullOrEmpty(etag)) return Results.StatusCode(428);
    var parts = etag.Trim('"').Split(':');
    if (etag.Length < 5 || etag[0] != '"' || etag[^1] != '"' || parts.Length != 2 ||
        !long.TryParse(parts[0], out var expected) || expected < 1 ||
        !long.TryParse(parts[1], out var nicknameVersion) || nicknameVersion < 1)
        return Results.BadRequest(new { error = "invalid_if_match" });
    try
    {
        var result = await profiles.UpdateAsync(identity.AccountId, expected, nicknameVersion, body, ct);
        if (result == null) return Results.StatusCode(412);
        context.Response.Headers.ETag = $"\"{result.Version}:{result.NicknameVersion}\"";
        return Results.Ok(result);
    }
    catch (ArgumentException) { return Results.BadRequest(new { error = "invalid_profile" }); }
    catch (Npgsql.NpgsqlException e) when (e.SqlState == "23505")
    { return Results.Conflict(new { error = "nickname_taken" }); }
}).RequireRateLimiting("authenticated-command");

api.MapGet("/api/v1/profile/nickname", async (HttpContext context, AuthService auth,
    PlayerProfileService profiles, CancellationToken ct) =>
{
    var identity = await auth.ValidateAsync(context.Request,ct);
    if (identity == null) return Results.Unauthorized();
    var value=await profiles.ReadNicknameAsync(identity.AccountId,ct);
    if (value == null) return Results.NotFound();
    context.Response.Headers.ETag=$"\"{value.Version}\"";
    return Results.Ok(value);
}).RequireRateLimiting("authenticated-command");

api.MapPut("/api/v1/profile/nickname", async (HttpContext context, UpdateNicknameRequest body,
    AuthService auth, PlayerProfileService profiles, CancellationToken ct) =>
{
    var identity=await auth.ValidateAsync(context.Request,ct);
    if (identity == null) return Results.Unauthorized();
    if (string.IsNullOrEmpty(context.Request.Headers.IfMatch)) return Results.StatusCode(428);
    if (!TryVersion(context.Request,out var version)) return Results.BadRequest(new { error="invalid_if_match" });
    try
    {
        var value=await profiles.UpdateNicknameAsync(identity.AccountId,version,body.Nickname,ct);
        if (value == null) return Results.StatusCode(412);
        context.Response.Headers.ETag=$"\"{value.Version}\"";
        return Results.Ok(value);
    }
    catch (ArgumentException) { return Results.BadRequest(new { error="invalid_nickname" }); }
    catch (Npgsql.NpgsqlException e) when (e.SqlState == "23505")
    { return Results.Conflict(new { error="nickname_taken" }); }
}).RequireRateLimiting("authenticated-command");

api.MapGet("/api/v1/profile/avatar", async (HttpContext context, AuthService auth,
    PlayerProfileService profiles, CancellationToken ct) =>
{
    var identity=await auth.ValidateAsync(context.Request,ct);
    if (identity == null) return Results.Unauthorized();
    var value=await profiles.ReadAvatarAsync(identity.AccountId,ct);
    if (value == null) return Results.NotFound();
    context.Response.Headers.ETag=$"\"{value.Version}\"";
    return Results.Ok(value);
}).RequireRateLimiting("authenticated-command");

api.MapPut("/api/v1/profile/avatar", async (HttpContext context, UpdateAvatarRequest body,
    AuthService auth, PlayerProfileService profiles, CancellationToken ct) =>
{
    var identity=await auth.ValidateAsync(context.Request,ct);
    if (identity == null) return Results.Unauthorized();
    if (string.IsNullOrEmpty(context.Request.Headers.IfMatch)) return Results.StatusCode(428);
    if (!TryVersion(context.Request,out var version)) return Results.BadRequest(new { error="invalid_if_match" });
    try
    {
        var value=await profiles.UpdateAvatarAsync(identity.AccountId,version,body.AvatarId,ct);
        if (value == null) return Results.StatusCode(412);
        context.Response.Headers.ETag=$"\"{value.Version}\"";
        return Results.Ok(value);
    }
    catch (ArgumentException) { return Results.BadRequest(new { error="invalid_avatar" }); }
}).RequireRateLimiting("authenticated-command");

api.MapGet("/api/v1/profile/reputation", async (HttpContext context, AuthService auth,
    PlayerProfileService profiles, CancellationToken ct) =>
{
    var identity=await auth.ValidateAsync(context.Request,ct);
    if (identity == null) return Results.Unauthorized();
    var value=await profiles.ReadReputationAsync(identity.AccountId,ct);
    if (value == null) return Results.NotFound();
    context.Response.Headers.ETag=$"\"{value.Version}\"";
    return Results.Ok(value);
}).RequireRateLimiting("authenticated-command");

api.MapGet("/api/v1/profile/league", async (HttpContext context, AuthService auth,
    PlayerProfileService profiles, CancellationToken ct) =>
{
    var identity=await auth.ValidateAsync(context.Request,ct);
    if (identity == null) return Results.Unauthorized();
    var value=await profiles.ReadLeagueAsync(identity.AccountId,ct);
    if (value == null) return Results.NotFound();
    context.Response.Headers.ETag=$"\"{value.Version}\"";
    return Results.Ok(value);
}).RequireRateLimiting("authenticated-command");

api.MapGet("/api/v1/behavior/review", async (HttpRequest req, AuthService auth, BehaviorReview review, CancellationToken ct) =>
{
    var identity = await auth.ValidateAsync(req,ct);
    return identity == null ? Results.Unauthorized() : Results.Ok(await review.ReadAsync(identity.AccountId,ct));
}).RequireRateLimiting("authenticated-command");

api.MapPost("/api/v1/behavior/appeals/{matchId:guid}/{sequence:long}", async (Guid matchId, long sequence,
    BehaviorAppealRequest body, HttpRequest req, AuthService auth, BehaviorReview review, CancellationToken ct) =>
{
    var identity = await auth.ValidateAsync(req,ct);
    if (identity == null) return Results.Unauthorized();
    if (body.Reason is not ("connection" or "accidental" or "other")) return Results.BadRequest();
    return await review.AppealAsync(identity.AccountId,matchId,sequence,body.Reason,ct) ? Results.NoContent() : Results.NotFound();
}).RequireRateLimiting("authenticated-command");

api.MapPost("/api/v1/rooms", async (HttpRequest req, CreateRoomRequest body, AuthService auth,
    RoomDirectory rooms, CancellationToken ct) =>
{
    var identity = await auth.ValidateAsync(req, ct);
    if (identity == null) return Results.Unauthorized();
    var room = rooms.Create(identity.AccountId, (body.Mode ?? "free").ToLowerInvariant(), practiceDifficulty: body.PracticeDifficulty);
    return Results.Created($"/hokmnameh/api/v1/rooms/{room.Id}", new JoinRoomResponse(room.View(), 0));
}).RequireRateLimiting("authenticated-command");

// E-04 cut rooms are opt-in under v2, preserving the v1 immediate-deal prototype.
api.MapPost("/api/v2/rooms", async (HttpRequest req, CreateRoomRequest body, AuthService auth,
    RoomDirectory rooms, CancellationToken ct) =>
{
    var identity = await auth.ValidateAsync(req, ct);
    if (identity == null) return Results.Unauthorized();
    var room = rooms.Create(identity.AccountId, (body.Mode ?? "free").ToLowerInvariant(), requireCut: true, practiceDifficulty: body.PracticeDifficulty);
    return Results.Created($"/hokmnameh/api/v1/rooms/{room.Id}", new JoinRoomResponse(room.View(), 0));
}).RequireRateLimiting("authenticated-command");

api.MapPost("/api/v2/rooms/{roomId:guid}/cut", async (Guid roomId, CutCardRequest body,
    HttpRequest req, AuthService auth, RoomDirectory rooms, CancellationToken ct) =>
{
    req.HttpContext.Response.Headers.CacheControl = "no-store";
    var identity = await auth.ValidateAsync(req, ct);
    if (identity == null) return Results.Unauthorized();
    var room = rooms.Get(roomId);
    var command = room.Cut(identity.AccountId, body);
    if (command.Replayed) req.HttpContext.Response.Headers["X-Hokm-Command-Replayed"] = "true";
    else await room.BroadcastAsync(ct);
    return Results.Ok(command.State);
}).RequireRateLimiting("authenticated-command");

api.MapPost("/api/v1/rooms/join/{code}", async (string code, HttpRequest req, AuthService auth,
    RoomDirectory rooms, CancellationToken ct) =>
{
    var identity = await auth.ValidateAsync(req, ct);
    if (identity == null) return Results.Unauthorized();
    var room = rooms.GetByCode(code);
    var joined = room.Join(identity.AccountId);
    await room.BroadcastAsync(ct);
    return Results.Ok(joined);
}).RequireRateLimiting("authenticated-command");

// The original authenticated read is also the resume endpoint. The optional
// cursor is not a credential or a request for historical private cards; it only
// rejects a snapshot older than the last version observed by this member.
api.MapGet("/api/v1/rooms/{roomId:guid}", async (Guid roomId, long? afterStateVersion,
    HttpRequest req, AuthService auth, RoomDirectory rooms, CancellationToken ct) =>
{
    req.HttpContext.Response.Headers.CacheControl = "no-store";
    var identity = await auth.ValidateAsync(req, ct);
    if (identity == null) return Results.Unauthorized();
    if (afterStateVersion is < -1) return Results.BadRequest(new { code = "invalid_resume_cursor" });
    var room = rooms.Get(roomId);
    return Results.Ok(afterStateVersion is { } cursor
        ? room.Resume(identity.AccountId, cursor)
        : room.State(identity.AccountId));
}).RequireRateLimiting("authenticated-command");

// Explicit departure is a game command, not inferred from a socket disconnect.
api.MapPost("/api/v2/rooms/{roomId:guid}/leave", async (Guid roomId, SeatControlRequest body, HttpRequest req,
    AuthService auth, RoomDirectory rooms, CancellationToken ct) =>
{
    var identity = await auth.ValidateAsync(req, ct);
    if (identity == null) return Results.Unauthorized();
    var room = rooms.Get(roomId);
    room.Leave(identity.AccountId, body);
    await room.BroadcastAsync(ct);
    return Results.Ok(room.State(identity.AccountId));
}).RequireRateLimiting("authenticated-command");

api.MapPost("/api/v2/rooms/{roomId:guid}/reclaim", async (Guid roomId, SeatControlRequest body, HttpRequest req,
    AuthService auth, RoomDirectory rooms, CancellationToken ct) =>
{
    var identity = await auth.ValidateAsync(req, ct);
    if (identity == null) return Results.Unauthorized();
    var room = rooms.Get(roomId);
    room.Reclaim(identity.AccountId, body);
    await room.BroadcastAsync(ct);
    return Results.Ok(room.State(identity.AccountId));
}).RequireRateLimiting("authenticated-command");

api.MapPost("/api/v1/rooms/{roomId:guid}/trump", async (Guid roomId, SetTrumpRequest body,
    HttpRequest req, AuthService auth, RoomDirectory rooms, CancellationToken ct) =>
{
    var identity = await auth.ValidateAsync(req, ct);
    if (identity == null) return Results.Unauthorized();
    var room = rooms.Get(roomId);
    room.ChooseTrump(identity.AccountId, body.Suit);
    await room.BroadcastAsync(ct);
    return Results.Ok(room.State(identity.AccountId));
}).RequireRateLimiting("authenticated-command");

api.MapPost("/api/v1/rooms/{roomId:guid}/play", async (Guid roomId, PlayCardRequest body,
    HttpRequest req, AuthService auth, RoomDirectory rooms, CancellationToken ct) =>
{
    var identity = await auth.ValidateAsync(req, ct);
    if (identity == null) return Results.Unauthorized();
    var room = rooms.Get(roomId);
    var committed = room.Play(identity.AccountId, body.Card);
    await room.BroadcastAsync(ct);
    return Results.Ok(committed);
}).RequireRateLimiting("authenticated-command");

// Versioned commands share the room authority with v1. A previously committed
// trump selection can be acknowledged without applying the command again.
api.MapPost("/api/v2/rooms/{roomId:guid}/trump", async (Guid roomId, VersionedTrumpRequest body,
    HttpRequest req, AuthService auth, RoomDirectory rooms, CancellationToken ct) =>
{
    req.HttpContext.Response.Headers.CacheControl = "no-store";
    var identity = await auth.ValidateAsync(req, ct);
    if (identity == null) return Results.Unauthorized();
    var room = rooms.Get(roomId);
    var command = room.ChooseTrump(identity.AccountId, body);
    if (command.Replayed) req.HttpContext.Response.Headers["X-Hokm-Command-Replayed"] = "true";
    else await room.BroadcastAsync(ct);
    return Results.Ok(command.State);
}).RequireRateLimiting("authenticated-command");

api.MapPost("/api/v2/rooms/{roomId:guid}/play", async (Guid roomId, VersionedPlayRequest body,
    HttpRequest req, AuthService auth, RoomDirectory rooms, CancellationToken ct) =>
{
    var identity = await auth.ValidateAsync(req, ct);
    if (identity == null) return Results.Unauthorized();
    var room = rooms.Get(roomId);
    var committed = room.Play(identity.AccountId, body);
    await room.BroadcastAsync(ct);
    return Results.Ok(committed);
}).RequireRateLimiting("authenticated-command");

api.MapGet("/ws/rooms/{roomId:guid}", async (Guid roomId, HttpContext context, AuthService auth,
    RoomDirectory rooms, CancellationToken ct) =>
{
    if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
    var identity = await auth.ValidateAsync(context.Request, ct);
    if (identity == null) { context.Response.StatusCode = 401; return; }
    GameRoom room;
    try { room = rooms.Get(roomId); }
    catch (KeyNotFoundException) { context.Response.StatusCode = 404; return; }
    var seat = room.SeatOf(identity.AccountId);
    if (!seat.HasValue) { context.Response.StatusCode = 403; return; }
    var sessionCheck = auth.BindSocketSession(context.Request, identity.AccountId);
    if (sessionCheck == null) { context.Response.StatusCode = 401; return; }

    using var socket = new SessionBoundWebSocket(await context.WebSockets.AcceptWebSocketAsync(),
        sessionCheck, context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Hokmnameh.SocketAuthorization"));
    using var monitorStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
    var monitor = socket.MonitorAsync(monitorStop.Token);
    var connectionId = Guid.NewGuid();
    try
    {
        room.RegisterSocket(connectionId, socket, identity.AccountId);
        await room.BroadcastAsync(ct);
        // Mutations only via authenticated HTTP commands; client ping and state ACK are control frames.
        var buffer = new byte[1024];
        while (socket.State == WebSocketState.Open)
        {
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            if (result.MessageType == WebSocketMessageType.Close) break;
            if (result.MessageType != WebSocketMessageType.Text || !result.EndOfMessage || result.Count > 1024) break;
            try
            {
                using var frame = System.Text.Json.JsonDocument.Parse(buffer.AsMemory(0, result.Count));
                var root = frame.RootElement;
                if (root.ValueKind != System.Text.Json.JsonValueKind.Object ||
                    !root.TryGetProperty("type", out var kind) || kind.ValueKind != System.Text.Json.JsonValueKind.String) break;
                if (kind.GetString() == "ack" && root.TryGetProperty("stateVersion", out var version) &&
                    version.ValueKind == System.Text.Json.JsonValueKind.Number && version.TryGetInt64(out var number)) room.Acknowledge(connectionId, number);
                else if (kind.GetString() == "ping") await room.PongAsync(connectionId, ct);
                else break;
            }
            catch (System.Text.Json.JsonException) { break; }
        }
    }
    catch (WebSocketException) { }
    catch (OperationCanceledException) { }
    finally
    {
        room.RemoveSocket(connectionId);
        monitorStop.Cancel();
        await monitor;
        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", closeTimeout.Token); }
            catch (WebSocketException) { socket.Abort(); }
            catch (OperationCanceledException) { socket.Abort(); }
        }
    }
}).RequireRateLimiting("websocket-connect");

// Explicit problem responses without leaking stack traces.
app.Use(async (ctx, next) =>
{
    try { await next(); }
    catch (CutCommandException e)
    {
        if (!ctx.Response.HasStarted)
        {
            ctx.Response.StatusCode = e.StatusCode;
            ctx.Response.ContentType = "application/problem+json";
            await ctx.Response.WriteAsync(System.Text.Json.JsonSerializer.Serialize(new
            {
                type = "https://srun.ir/hokmnameh/problems/room-command",
                title = "Room command rejected", status = e.StatusCode, code = e.Code,
                snapshotRequired = e.Code is "stale_cut_state" or "stale_state"
            }));
        }
    }
    catch (GameRuleException e)
    {
        if (!ctx.Response.HasStarted) { ctx.Response.StatusCode = 400; await ctx.Response.WriteAsJsonAsync(new { error = e.Message }); }
    }
    catch (KeyNotFoundException)
    {
        if (!ctx.Response.HasStarted) { ctx.Response.StatusCode = 404; await ctx.Response.WriteAsJsonAsync(new { error = "Not found" }); }
    }
});
app.Run();
