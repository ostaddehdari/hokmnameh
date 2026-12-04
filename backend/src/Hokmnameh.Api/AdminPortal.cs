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
public sealed class AdminPortal(IConfiguration config)
{
    private sealed record Session(string Csrf, DateTimeOffset ExpiresAt);
    private readonly ConcurrentDictionary<string, Session> _sessions = new();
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
                return Results.Content(Page(LoginForm(Configured)), "text/html; charset=utf-8");
            var settings = await store.ReadAsync(ct);
            return Results.Content(Page(SettingsForm(settings, session.Csrf)), "text/html; charset=utf-8");
        });
        app.MapPost(Prefix + "login", async (HttpContext context, CancellationToken ct) =>
        {
            Headers(context.Response);
            if (!Configured) return Results.StatusCode(503);
            var form = await context.Request.ReadFormAsync(ct);
            var candidate = form["secret"].ToString();
            var code = form["code"].ToString();
            if (!CryptographicOperations.FixedTimeEquals(
                    SHA256.HashData(Encoding.UTF8.GetBytes(_accessSecret)),
                    SHA256.HashData(Encoding.UTF8.GetBytes(candidate))) || code != "12345")
                return Results.Content(Page(LoginForm(true, "اطلاعات ورود نامعتبر است.")),
                    "text/html; charset=utf-8", statusCode:401);
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var key = Hash(token);
            _sessions[key] = new Session(Convert.ToHexString(RandomNumberGenerator.GetBytes(24)),
                DateTimeOffset.UtcNow.AddMinutes(30));
            context.Response.Cookies.Append(Cookie, token, new CookieOptions
            {
                HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict,
                Path = Prefix, MaxAge = TimeSpan.FromMinutes(30), IsEssential = true
            });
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
                    form["patternCode"].ToString(), form["codeVariable"].ToString(), ct);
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
    private static string LoginForm(bool configured, string error = "") =>
        $"<h1>مدیریت حکمنامه</h1><p>ورود مدیر برای تنظیمات پیامک IPPanel</p>" +
        (configured ? $"<p class='error'>{H(error)}</p><form method='post' action='{Prefix}login'>" +
            "<label>کلید محرمانهٔ مدیر<input name='secret' type='password' autocomplete='current-password' required minlength='32'></label>" +
            "<label>کد موقت ورود<input name='code' inputmode='numeric' pattern='[0-9]{5}' required></label>" +
            "<button type='submit'>ورود</button></form>" :
            "<p class='error'>کلید محرمانهٔ مدیر هنوز روی سرور تنظیم نشده؛ ورود غیرفعال است.</p>");
    private static string SettingsForm(AdminSettings settings, string csrf) =>
        "<h1>تنظیمات پیامک حکمنامه</h1><p>ارسال OTP واقعی تا تکمیل و تأیید سرویس چالش غیرفعال است.</p>" +
        $"<form method='post' action='{Prefix}settings'><input type='hidden' name='csrf' value='{H(csrf)}'>" +
        $"<label>کلید API <small>{(settings.HasApiKey ? "ثبت شده؛ برای حفظ، خالی بگذارید" : "هنوز ثبت نشده")}</small><input name='apiKey' type='password' autocomplete='off'></label>" +
        $"<label>شمارهٔ فرستنده<input name='fromNumber' value='{H(settings.FromNumber)}' required></label>" +
        $"<label>کد پترن<input name='patternCode' value='{H(settings.PatternCode)}' required></label>" +
        $"<label>نام متغیر کد<input name='codeVariable' value='{H(settings.CodeVariable)}' required></label>" +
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

public sealed record AdminSettings(bool HasApiKey, string FromNumber, string PatternCode, string CodeVariable);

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
            "SELECT from_number,pattern_code,code_variable FROM admin_ip_panel_settings_v1 WHERE id=1", c);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new AdminSettings(true,reader.GetString(0),reader.GetString(1),reader.GetString(2)) :
            new AdminSettings(false,"","","");
    }
    public async Task SaveAsync(string apiKey, string from, string pattern, string variable, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(from) || from.Length > 32 ||
            string.IsNullOrWhiteSpace(pattern) || pattern.Length > 128 ||
            !Regex.IsMatch(variable, @"^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.CultureInvariant) ||
            apiKey.Length > 512) throw new ArgumentException("Invalid settings");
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
            INSERT INTO admin_ip_panel_settings_v1(id,api_key_cipher,api_key_nonce,from_number,pattern_code,code_variable)
            VALUES (1,@cipher,@nonce,@from,@pattern,@variable)
            ON CONFLICT(id) DO UPDATE SET api_key_cipher=@cipher,api_key_nonce=@nonce,
              from_number=@from,pattern_code=@pattern,code_variable=@variable,updated_at=now()
            """, c, tx);
        write.Parameters.AddWithValue("cipher",cipher);write.Parameters.AddWithValue("nonce",nonce);
        write.Parameters.AddWithValue("from",from);write.Parameters.AddWithValue("pattern",pattern);
        write.Parameters.AddWithValue("variable",variable);
        await write.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }
}
