using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Hokmnameh.Api;

// The temporary 12345 step is never sufficient on its own. A separate, high-entropy
// server-only access secret must be provisioned before the public admin login works.
public sealed class AdminPortal(IConfiguration config, IpPanelPatternSender sender)
{
    private sealed record Session(string Csrf, DateTimeOffset ExpiresAt);
    private sealed record Challenge(byte[] CodeHash, DateTimeOffset ExpiresAt, int Attempts);
    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly ConcurrentDictionary<string, Challenge> _challenges = new();
    private readonly string _accessSecret = config["Hokm:Admin:AccessSecret"] ?? "";
    private const string Cookie = "hokm_admin";
    private const string Prefix = "/hokmnameh/modirhokm/";
    public bool Configured => _accessSecret.Length >= 32;

    public void Map(WebApplication app)
    {
        app.MapGet(Prefix, async (HttpContext context, AdminSettingsStore store, CancellationToken ct) =>
        {
            Headers(context.Response);
            if (!TrySession(context.Request, out var session))
                return Results.Content(Page(LoginForm(Configured, await store.SmsReadyAsync(ct))), "text/html; charset=utf-8");
            var settings = await store.ReadAsync(ct);
            return Results.Content(Page(SettingsForm(settings, session.Csrf)), "text/html; charset=utf-8");
        });
        app.MapPost(Prefix + "login", async (HttpContext context, AdminSettingsStore store, CancellationToken ct) =>
        {
            Headers(context.Response);
            if (!Configured) return Results.StatusCode(503);
            var form = await context.Request.ReadFormAsync(ct);
            var candidate = form["secret"].ToString();
            var code = form["code"].ToString();
            if (await store.SmsReadyAsync(ct)) return Results.StatusCode(409);
            if (!CryptographicOperations.FixedTimeEquals(
                    SHA256.HashData(Encoding.UTF8.GetBytes(_accessSecret)),
                    SHA256.HashData(Encoding.UTF8.GetBytes(candidate))) || code != "12345")
                return Results.Content(Page(LoginForm(true, false, "اطلاعات ورود نامعتبر است.")),
                    "text/html; charset=utf-8", statusCode:401);
            SignIn(context);
            return Results.Redirect(Prefix);
        }).RequireRateLimiting("admin-login");
        app.MapPost(Prefix + "otp-request", async (HttpContext context, AdminSettingsStore store,
            CancellationToken ct) =>
        {
            Headers(context.Response);
            if (!Configured) return Results.StatusCode(503);
            var form = await context.Request.ReadFormAsync(ct);
            var candidate = form["secret"].ToString();
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(_accessSecret)),
                    SHA256.HashData(Encoding.UTF8.GetBytes(candidate)))) return Results.Unauthorized();
            var settings = await store.DeliveryAsync(ct);
            if (settings is null) return Results.StatusCode(409);
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
            var digest = HashCode(token, code);
            try { await sender.SendWithSettingsAsync(settings, code, ct); }
            catch (Exception e) when (e is HttpRequestException or InvalidOperationException)
            { return Results.StatusCode(503); }
            _challenges[Hash(token)] = new Challenge(digest, DateTimeOffset.UtcNow.AddMinutes(5), 0);
            context.Response.Cookies.Append("hokm_admin_challenge", token, SessionCookie(TimeSpan.FromMinutes(5)));
            return Results.Content(Page(OtpForm()), "text/html; charset=utf-8");
        }).RequireRateLimiting("admin-login");
        app.MapPost(Prefix + "otp-verify", async (HttpContext context, AdminSettingsStore store, CancellationToken ct) =>
        {
            Headers(context.Response);
            if (!await store.SmsReadyAsync(ct)) return Results.StatusCode(409);
            if (!context.Request.Cookies.TryGetValue("hokm_admin_challenge", out var token) || token.Length != 64 ||
                !_challenges.TryGetValue(Hash(token), out var challenge)) return Results.Unauthorized();
            if (challenge.ExpiresAt <= DateTimeOffset.UtcNow || challenge.Attempts >= 5)
            { _challenges.TryRemove(Hash(token), out _); return Results.Unauthorized(); }
            _challenges[Hash(token)] = challenge with { Attempts = challenge.Attempts + 1 };
            var form = await context.Request.ReadFormAsync(ct);
            var code = form["code"].ToString();
            if (!Regex.IsMatch(code, "^[0-9]{6}$") ||
                !CryptographicOperations.FixedTimeEquals(challenge.CodeHash, HashCode(token, code)))
                return Results.Content(Page(OtpForm("کد نامعتبر است.")), "text/html; charset=utf-8", statusCode:401);
            _challenges.TryRemove(Hash(token), out _);
            context.Response.Cookies.Delete("hokm_admin_challenge", new CookieOptions { Path = Prefix, Secure = true });
            SignIn(context);
            return Results.Redirect(Prefix);
        }).RequireRateLimiting("admin-login");
        app.MapPost(Prefix + "settings", async (HttpContext context, AdminSettingsStore store,
            CancellationToken ct) =>
        {
            Headers(context.Response);
            if (!TrySession(context.Request, out var session)) return Results.Unauthorized();
            var form = await context.Request.ReadFormAsync(ct);
            if (!SameCsrf(session.Csrf, form["csrf"].ToString())) return Results.StatusCode(403);
            try
            {
                await store.SaveAsync(form["apiKey"].ToString(), form["fromNumber"].ToString(),
                    form["patternCode"].ToString(), form["codeVariable"].ToString(),
                    form["adminPhone"].ToString(), ct);
                return Results.Redirect(Prefix);
            }
            catch (ArgumentException)
            { return Results.BadRequest("تنظیمات نامعتبر است."); }
        }).RequireRateLimiting("admin-write");
        app.MapPost(Prefix + "logout", async (HttpContext context, CancellationToken ct) =>
        {
            Headers(context.Response);
            if (!TrySession(context.Request, out var session)) return Results.Unauthorized();
            var form = await context.Request.ReadFormAsync(ct);
            if (!SameCsrf(session.Csrf, form["csrf"].ToString())) return Results.StatusCode(403);
            _sessions.TryRemove(Hash(context.Request.Cookies[Cookie] ?? ""), out _);
            context.Response.Cookies.Delete(Cookie, new CookieOptions { Path = Prefix, Secure = true });
            return Results.Redirect(Prefix);
        });
    }

    private bool TrySession(HttpRequest request, out Session session)
    {
        session = null!;
        if (!Configured || !request.Cookies.TryGetValue(Cookie, out var token) ||
            token.Length != 64 || !_sessions.TryGetValue(Hash(token), out var found)) return false;
        if (found.ExpiresAt <= DateTimeOffset.UtcNow)
        { _sessions.TryRemove(Hash(token), out _); return false; }
        session = found;
        return true;
    }
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static byte[] HashCode(string token, string code) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(token + ":" + code));
    private static CookieOptions SessionCookie(TimeSpan lifetime) => new()
    { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = Prefix,
      MaxAge = lifetime, IsEssential = true };
    private void SignIn(HttpContext context)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _sessions[Hash(token)] = new Session(Convert.ToHexString(RandomNumberGenerator.GetBytes(24)),
            DateTimeOffset.UtcNow.AddMinutes(30));
        context.Response.Cookies.Append(Cookie, token, SessionCookie(TimeSpan.FromMinutes(30)));
    }
    private static bool SameCsrf(string expected, string supplied) =>
        expected.Length == supplied.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(supplied));
    private static void Headers(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["Content-Security-Policy"] =
            "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
    }
    private static string H(string? text) => WebUtility.HtmlEncode(text ?? "");
    private static string LoginForm(bool configured, bool smsReady, string error = "") =>
        $"<h1>مدیریت حکمنامه</h1><p>ورود مدیر برای تنظیمات پیامک IPPanel</p>" +
        (configured ? $"<p class='error'>{H(error)}</p><form method='post' action='{Prefix}{(smsReady ? "otp-request" : "login")}'>" +
            "<label>کلید محرمانهٔ مدیر<input name='secret' type='password' autocomplete='current-password' required minlength='32'></label>" +
            (smsReady ? "<p>کد یک‌بارمصرف به شمارهٔ مدیر ارسال می‌شود.</p>" :
                "<label>کد موقت ورود<input name='code' inputmode='numeric' pattern='[0-9]{5}' required></label>") +
            "<button type='submit'>ورود</button></form>" :
            "<p class='error'>کلید محرمانهٔ مدیر هنوز روی سرور تنظیم نشده؛ ورود غیرفعال است.</p>");
    private static string OtpForm(string error = "") =>
        $"<h1>تأیید ورود مدیر</h1><p class='error'>{H(error)}</p><form method='post' action='{Prefix}otp-verify'>" +
        "<label>کد پیامکی<input name='code' inputmode='numeric' pattern='[0-9]{6}' autocomplete='one-time-code' required></label>" +
        "<button type='submit'>تأیید</button></form>";
    private static string SettingsForm(AdminSettings settings, string csrf) =>
        "<h1>تنظیمات پیامک حکمنامه</h1><p>ارسال OTP واقعی تا تکمیل و تأیید سرویس چالش غیرفعال است.</p>" +
        $"<form method='post' action='{Prefix}settings'><input type='hidden' name='csrf' value='{H(csrf)}'>" +
        $"<label>کلید API <small>{(settings.HasApiKey ? "ثبت شده؛ برای حفظ، خالی بگذارید" : "هنوز ثبت نشده")}</small><input name='apiKey' type='password' autocomplete='off'></label>" +
        $"<label>شمارهٔ فرستنده<input name='fromNumber' value='{H(settings.FromNumber)}' required></label>" +
        $"<label>کد پترن<input name='patternCode' value='{H(settings.PatternCode)}' required></label>" +
        $"<label>نام متغیر کد<input name='codeVariable' value='{H(settings.CodeVariable)}' required></label>" +
        $"<label>شمارهٔ مدیر برای OTP<input name='adminPhone' type='tel' value='{H(settings.AdminPhone)}' placeholder='+989...' ></label>" +
        "<button type='submit'>ذخیرهٔ امن تنظیمات</button></form>" +
        $"<form method='post' action='{Prefix}logout'><input type='hidden' name='csrf' value='{H(csrf)}'><button class='secondary'>خروج</button></form>";
    private static string Page(string body) =>
        "<!doctype html><html lang='fa' dir='rtl'><head><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'>" +
        "<title>مدیریت حکمنامه</title><style>body{margin:0;min-height:100vh;display:grid;place-items:center;background:#101a2d;color:#f7f1df;font:16px/1.9 Tahoma,Arial,sans-serif}" +
        "main{width:min(560px,92vw);padding:30px;background:#1b2b42;border:1px solid #e7bf715c;border-radius:20px}h1{color:#e7bf71}label{display:block;margin:18px 0}" +
        "input{display:block;width:100%;box-sizing:border-box;padding:12px;border:1px solid #8a9aad;border-radius:9px;background:#f7f7f7;color:#111;font:inherit}" +
        "button{padding:12px 22px;border:0;border-radius:9px;background:#e7bf71;color:#18263a;font:inherit;cursor:pointer}.secondary{margin-top:20px;background:#8093a7}" +
        ".error{color:#ffb6a8}small{display:block;color:#b9c5d1}</style></head><body><main>" + body + "</main></body></html>";
}

public sealed record AdminSettings(bool HasApiKey, string FromNumber, string PatternCode,
    string CodeVariable, string AdminPhone);

public sealed class AdminSettingsStore(IConfiguration config)
{
    private readonly string _connectionString = config.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("PostgreSQL required");
    private readonly string _auditKey = config["Hokm:AuditKeyBase64"] ?? "";
    private byte[] Key()
    {
        byte[] audit;
        try { audit = Convert.FromBase64String(_auditKey); }
        catch (FormatException) { throw new InvalidOperationException("Audit key is invalid"); }
        if (audit.Length != 32) throw new InvalidOperationException("Audit key is invalid");
        return HMACSHA256.HashData(audit, Encoding.UTF8.GetBytes("hokm-admin-ip-panel-settings-v1"));
    }
    public async Task<AdminSettings> ReadAsync(CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(_connectionString);
        await c.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(
            "SELECT from_number,pattern_code,code_variable,admin_phone FROM admin_ip_panel_settings_v1 WHERE id=1", c);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new AdminSettings(true,reader.GetString(0),reader.GetString(1),reader.GetString(2),reader.GetString(3)) :
            new AdminSettings(false,"","","","");
    }
    public async Task<bool> SmsReadyAsync(CancellationToken ct)
    {
        var value = await ReadAsync(ct);
        return value.HasApiKey && !string.IsNullOrEmpty(value.AdminPhone);
    }
    public async Task<AdminDeliverySettings?> DeliveryAsync(CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(_connectionString);
        await c.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(
            "SELECT api_key_cipher,api_key_nonce,from_number,pattern_code,code_variable,admin_phone FROM admin_ip_panel_settings_v1 WHERE id=1", c);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct) || string.IsNullOrEmpty(reader.GetString(5))) return null;
        var cipher = reader.GetFieldValue<byte[]>(0);
        var nonce = reader.GetFieldValue<byte[]>(1);
        var length = cipher.Length - 16;
        if (length <= 0) throw new InvalidOperationException("Invalid encrypted settings");
        var plain = new byte[length];
        using (var aes = new AesGcm(Key(),16))
            aes.Decrypt(nonce,cipher.AsSpan(0,length),cipher.AsSpan(length,16),plain);
        var apiKey = Encoding.UTF8.GetString(plain);
        CryptographicOperations.ZeroMemory(plain);
        return new AdminDeliverySettings(apiKey,reader.GetString(2),reader.GetString(3),reader.GetString(4),reader.GetString(5));
    }
    public async Task SaveAsync(string apiKey, string from, string pattern, string variable,
        string adminPhone, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(from) || from.Length > 32 ||
            string.IsNullOrWhiteSpace(pattern) || pattern.Length > 128 ||
            !Regex.IsMatch(variable, @"^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.CultureInvariant) ||
            apiKey.Length > 512 ||
            (adminPhone.Length > 0 && !Regex.IsMatch(adminPhone, @"^\+[1-9][0-9]{7,14}$")))
            throw new ArgumentException("Invalid settings");
        await using var c = new NpgsqlConnection(_connectionString);
        await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        byte[]? cipher = null, nonce = null;
        if (string.IsNullOrEmpty(apiKey))
        {
            await using var read = new NpgsqlCommand(
                "SELECT api_key_cipher,api_key_nonce FROM admin_ip_panel_settings_v1 WHERE id=1 FOR UPDATE", c, tx);
            await using var reader = await read.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct)) { cipher = reader.GetFieldValue<byte[]>(0); nonce = reader.GetFieldValue<byte[]>(1); }
        }
        else
        {
            nonce = RandomNumberGenerator.GetBytes(12);
            var plain = Encoding.UTF8.GetBytes(apiKey);
            cipher = new byte[plain.Length+16];
            using var aes = new AesGcm(Key(),16);
            aes.Encrypt(nonce,plain,cipher.AsSpan(0,plain.Length),cipher.AsSpan(plain.Length,16));
            CryptographicOperations.ZeroMemory(plain);
        }
        if (cipher == null || nonce == null) throw new ArgumentException("API key is required");
        await using var write = new NpgsqlCommand("""
            INSERT INTO admin_ip_panel_settings_v1(id,api_key_cipher,api_key_nonce,from_number,pattern_code,code_variable,admin_phone)
            VALUES (1,@cipher,@nonce,@from,@pattern,@variable,@phone)
            ON CONFLICT(id) DO UPDATE SET api_key_cipher=@cipher,api_key_nonce=@nonce,
              from_number=@from,pattern_code=@pattern,code_variable=@variable,admin_phone=@phone,updated_at=now()
            """, c, tx);
        write.Parameters.AddWithValue("cipher",cipher);write.Parameters.AddWithValue("nonce",nonce);
        write.Parameters.AddWithValue("from",from);write.Parameters.AddWithValue("pattern",pattern);
        write.Parameters.AddWithValue("variable",variable);
        write.Parameters.AddWithValue("phone",adminPhone);
        await write.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }
}
