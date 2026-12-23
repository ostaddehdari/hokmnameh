using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Npgsql;

namespace Hokmnameh.Api;

// A separate operator-only credential; the password is a generated 256-bit
// random value (64 hex chars), never an SMS code or a player credential.
public sealed class ShahHokmCredential(IConfiguration config)
{
    private readonly string _username = config["Hokm:ShahHokm:Username"] ?? "";
    private readonly string _hash = config["Hokm:ShahHokm:PasswordSha256"] ?? "";
    public bool Configured => Regex.IsMatch(_username, @"\A[A-Za-z0-9_-]{3,32}\z") &&
        Regex.IsMatch(_hash, @"\A[0-9a-fA-F]{64}\z");
    public bool Verify(string username, string password)
    {
        if (!Configured || !Regex.IsMatch(password, @"\A[0-9a-f]{64}\z") || username.Length > 32)
            return false;
        var validPassword = CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(_hash), SHA256.HashData(Encoding.UTF8.GetBytes(password)));
        return validPassword && string.Equals(username, _username, StringComparison.Ordinal);
    }
}

public sealed class ShahHokmPortal(ShahHokmCredential credential, SmsDeliveryJournal journal)
{
    public const string Path = "/hokmnameh/shahhokm";
    private const string Cookie = "__Secure-hokm_shah";
    private sealed record Session(string Csrf, DateTimeOffset Expires);
    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    private static string H(string? s) => WebUtility.HtmlEncode(s ?? "");
    private static CookieOptions CookieSettings() => new()
    {
        HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict,
        Path = Path, MaxAge = TimeSpan.FromMinutes(30), IsEssential = true
    };
    private bool TrySession(HttpContext ctx, out Session session)
    {
        session = null!;
        if (!credential.Configured || !ctx.Request.Cookies.TryGetValue(Cookie, out var token) ||
            token.Length != 64 || !_sessions.TryGetValue(Hash(token), out var s)) return false;
        if (s.Expires <= DateTimeOffset.UtcNow)
        {
            _sessions.TryRemove(Hash(token), out _);
            return false;
        }
        session = s;
        return true;
    }
    private static bool CsrfMatches(string expected, string given) =>
        expected.Length == given.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(given));
    private static void Headers(HttpResponse response)
    {
        response.Headers.CacheControl = "private, no-store";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["Content-Security-Policy"] =
            "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
    }
    public void Map(WebApplication app)
    {
        app.MapGet(Path, async (HttpContext ctx, AdminSettingsStore store, CancellationToken ct) =>
        {
            Headers(ctx.Response);
            if (!TrySession(ctx, out var session))
                return Html(Login(credential.Configured), credential.Configured ? 200 : 503);
            try
            {
                var settings = await store.ReadAsync(ct);
                bool ready;
                try { ready = await store.ProviderAsync(ct) is not null; }
                catch (Exception ex) when (ex is CryptographicException or InvalidOperationException)
                { ready = false; }
                return Html(Dashboard(settings, ready, session.Csrf) + SmsLab(settings, ready, session.Csrf, journal.Snapshot()));
            }
            catch (NpgsqlException)
            {
                return Html("<h1>داشبورد حکم‌نامه</h1><p class='warn'>اتصال پایگاه داده در دسترس نیست.</p>" +
                    LogoutForm(session.Csrf), 503);
            }
        }).ExcludeFromDescription();
        app.MapPost(Path + "/login", async (HttpContext ctx, CancellationToken ct) =>
        {
            Headers(ctx.Response);
            if (!credential.Configured) return Html(Login(false), 503);
            if (!ctx.Request.HasFormContentType) return Results.BadRequest();
            var form = await ctx.Request.ReadFormAsync(ct);
            if (!credential.Verify(form["username"].ToString(), form["password"].ToString()))
                return Html(Login(true, "نام کاربری یا رمز عبور نادرست است."), 401);
            foreach (var pair in _sessions)
                if (pair.Value.Expires <= DateTimeOffset.UtcNow)
                    _sessions.TryRemove(pair.Key, out _);
            if (TrySession(ctx, out _)) _sessions.TryRemove(Hash(ctx.Request.Cookies[Cookie]!), out _);
            if (_sessions.Count >= 64) return Html(Login(true, "ظرفیت نشست تکمیل است؛ کمی بعد تلاش کنید."), 503);
            var token = NewToken();
            _sessions[Hash(token)] = new Session(NewToken(), DateTimeOffset.UtcNow.AddMinutes(30));
            ctx.Response.Cookies.Append(Cookie, token, CookieSettings());
            return Results.Redirect(Path);
        }).RequireRateLimiting("shah-admin-login").ExcludeFromDescription();
        app.MapPost(Path + "/settings", async (HttpContext ctx, AdminSettingsStore store, CancellationToken ct) =>
        {
            Headers(ctx.Response);
            if (!TrySession(ctx, out var session)) return Results.Unauthorized();
            if (!ctx.Request.HasFormContentType) return Results.BadRequest();
            var form = await ctx.Request.ReadFormAsync(ct);
            if (!CsrfMatches(session.Csrf, form["csrf"].ToString())) return Results.StatusCode(403);
            try
            {
                await store.SaveAsync(form["apiKey"].ToString().Trim(), form["fromNumber"].ToString().Trim(),
                    form["patternCode"].ToString().Trim(), form["codeVariable"].ToString().Trim(),
                    form["adminPhone"].ToString().Trim(), ct);
                return Results.Redirect(Path);
            }
            catch (ArgumentException) { return Html("<h1>تنظیمات نامعتبر است</h1><p>مقادیر پترن و کلید API را بررسی کنید.</p>" + Back(), 400); }
            catch (Exception ex) when (ex is NpgsqlException or CryptographicException or InvalidOperationException)
            { return Html("<h1>ذخیره انجام نشد</h1><p>اتصال پایگاه داده یا پیکربندی رمزنگاری را بررسی کنید.</p>" + Back(), 503); }
        }).RequireRateLimiting("shah-admin-write").ExcludeFromDescription();
        app.MapPost(Path + "/sms-test", async (HttpContext ctx, AdminSettingsStore store,
            IpPanelPatternSender sender, CancellationToken ct) =>
        {
            Headers(ctx.Response);
            if (!TrySession(ctx, out var session)) return Results.Unauthorized();
            if (!ctx.Request.HasFormContentType) return Results.BadRequest();
            var form = await ctx.Request.ReadFormAsync(ct);
            if (!CsrfMatches(session.Csrf, form["csrf"].ToString())) return Results.StatusCode(403);
            if (form["consent"].ToString() != "yes") return Results.BadRequest();
            AdminDeliverySettings? provider;
            try { provider = await store.ProviderAsync(ct); }
            catch (Exception ex) when (ex is NpgsqlException or CryptographicException or InvalidOperationException)
            {
                journal.Record(new SmsDeliveryEntry(DateTimeOffset.UtcNow, "test",
                    ex is NpgsqlException ? "settings_database_unavailable" : "settings_unreadable"));
                return Html("<h1>تنظیمات پیامک قابل خواندن نیست.</h1>" + Back(), 503);
            }
            if (provider is null || string.IsNullOrEmpty(provider.AdminPhone))
                return Html("<h1>پیکربندی پیامک و شماره مدیر را ابتدا ذخیره کنید.</h1>" + Back(), 400);
            if (!journal.TryBeginTest())
                return Html("<h1>محدودیت ارسال آزمایشی؛ بعداً تلاش کنید.</h1>" + Back(), 429);
            try
            {
                await sender.SendTestAsync(provider, RandomNumberGenerator.GetInt32(100000, 1000000).ToString(), ct);
            }
            catch (InvalidOperationException)
            { return Html("<h1>ارسال آزمایشی ناموفق بود</h1><p>جزئیات امن پاسخ سرویس‌دهنده در آزمایشگاه پیامک ثبت شد.</p>" + Back(), 503); }
            return Results.Redirect(Path);
        }).RequireRateLimiting("shah-admin-write").ExcludeFromDescription();
        app.MapPost(Path + "/logout", async (HttpContext ctx, CancellationToken ct) =>
        {
            Headers(ctx.Response);
            if (!TrySession(ctx, out var s)) return Results.Unauthorized();
            if (!ctx.Request.HasFormContentType) return Results.BadRequest();
            var form = await ctx.Request.ReadFormAsync(ct);
            if (!CsrfMatches(s.Csrf, form["csrf"].ToString())) return Results.StatusCode(403);
            _sessions.TryRemove(Hash(ctx.Request.Cookies[Cookie]!), out _);
            ctx.Response.Cookies.Delete(Cookie, CookieSettings());
            return Results.Redirect(Path);
        }).RequireRateLimiting("shah-admin-write").ExcludeFromDescription();
    }

    private static string Login(bool configured, string error = "") =>
        "<h1>ورود به مدیریت حکم‌نامه</h1><p>پنل اختصاصی اپراتور سرور</p>" +
        (configured ? $"<p class='warn'>{H(error)}</p><form method='post' action='{Path}/login'>" +
          "<label>نام کاربری<input name='username' dir='ltr' autocomplete='username' required maxlength='32'></label>" +
          "<label>رمز عبور<input name='password' dir='ltr' type='password' autocomplete='current-password' required maxlength='64'></label>" +
          "<button>ورود به داشبورد</button></form>" :
          "<p class='warn'>حساب مدیر هنوز روی سرور فعال نشده است.</p>");
    private static string Back() => $"<p><a href='{Path}'>بازگشت به داشبورد</a></p>";
    private static string LogoutForm(string csrf) =>
        $"<form method='post' action='{Path}/logout'><input type='hidden' name='csrf' value='{H(csrf)}'><button class='secondary'>خروج امن</button></form>";
    private static string Dashboard(AdminSettings s, bool ready, string csrf) =>
        "<h1>داشبورد مدیریت حکم‌نامه</h1><div class='tiles'>" +
        $"<section><small>پایگاه داده</small><strong class='ok'>متصل</strong></section><section><small>پیکربندی پیامک</small><strong class='{(ready ? "ok" : "warn")}'>{(ready ? "آماده برای درخواست" : "ناقص یا غیرقابل خواندن")}</strong></section></div>" +
        $"<p>{(s.HasApiKey ? "منبع: تنظیمات ذخیره‌شدهٔ مدیریت." : ready ? "منبع: متغیرهای محیطی سرور." : "کلید و پترن IPPanel هنوز تنظیم نشده‌اند.")} آماده بودن پیکربندی به معنای تحویل موفق پیامک نیست.</p>" +
        "<h2>تنظیمات پیامک و احراز هویت بازیکنان</h2>" +
        $"<form method='post' action='{Path}/settings'><input type='hidden' name='csrf' value='{H(csrf)}'>" +
        $"<label>کلید API <small>{(s.HasApiKey ? "ثبت شده؛ برای حفظ کلید قبلی خالی بگذارید." : "برای ذخیره در داشبورد وارد کردن کلید لازم است.")}</small><input name='apiKey' type='password' dir='ltr' autocomplete='off' maxlength='512'></label>" +
        $"<label>شماره فرستنده<input name='fromNumber' dir='ltr' value='{H(s.FromNumber)}' required maxlength='32'></label>" +
        $"<label>شناسه پترن<input name='patternCode' dir='ltr' value='{H(s.PatternCode)}' required maxlength='128'></label>" +
        $"<label>نام متغیر کد<input name='codeVariable' dir='ltr' value='{H(s.CodeVariable)}' required maxlength='64'></label>" +
        $"<label>شماره مدیر (اختیاری برای ورود پیامکی پنل قدیمی)<input name='adminPhone' dir='ltr' type='tel' value='{H(s.AdminPhone)}' placeholder='+989...' maxlength='16'></label>" +
        "<button>ذخیره تنظیمات</button></form>" +
        "<p><a href='/hokmnameh/health/live'>سلامت API</a> · <a href='/hokmnameh/health/ready'>آمادگی API</a></p>" + LogoutForm(csrf);
    private static string SmsLab(AdminSettings s, bool ready, string csrf, SmsDeliveryEntry[] entries)
    {
        var html = new StringBuilder("<h2>آزمایشگاه پیامک</h2><p>ارسال آزمایشی فقط به شماره مدیر ذخیره‌شده انجام می‌شود. کد آزمایشی برای ورود معتبر نیست و هزینه پیامک ممکن است کسر شود.</p>");
        if (ready && !string.IsNullOrEmpty(s.AdminPhone))
            html.Append($"<form method='post' action='{Path}/sms-test'><input type='hidden' name='csrf' value='{H(csrf)}'><label><input type='checkbox' name='consent' value='yes' required style='display:inline;width:auto'> مجاز به دریافت پیامک آزمایشی هستم</label><button>ارسال پیامک آزمایشی</button></form>");
        else html.Append("<p class='warn'>برای آزمایش، شماره مدیر و تنظیمات معتبر پیامک را ذخیره کنید.</p>");
        html.Append("<h2>آخرین درخواست‌های پیامک</h2><p>حداکثر ۱۰۰ رخداد از زمان شروع سرویس؛ پذیرش IPPanel به معنی تحویل به گوشی نیست. هیچ شماره، کلید یا کد OTP ذخیره نمی‌شود.</p>");
        if (entries.Length == 0) html.Append("<p>هنوز رخدادی ثبت نشده است.</p>");
        foreach (var e in entries)
            html.Append($"<section style='border-top:1px solid #39516b;padding:10px 0'><small dir='ltr'>{H(e.At.ToString("u"))} · {H(e.Purpose)}</small><strong>{H(OutcomeLabel(e.Outcome))}</strong><small dir='ltr'>{H(e.Outcome)} · HTTP {H(e.HttpStatus?.ToString() ?? "—")} · IPPanel {H(e.ProviderCode ?? "—")} · Outbox {H(e.OutboxId?.ToString() ?? "—")}</small></section>");
        return html.ToString();
    }
    private static string OutcomeLabel(string outcome) => outcome switch
    {
        "provider_accepted_not_delivered" => "پذیرش توسط IPPanel؛ تحویل تأیید نشده",
        "settings_missing" => "پیکربندی ناقص",
        "settings_unreadable" => "پیکربندی رمزگذاری‌شده قابل خواندن نیست",
        "settings_database_unavailable" => "دسترسی به پایگاه داده تنظیمات ممکن نیست",
        "settings_or_input_invalid" => "ساختار شماره فرستنده یا تنظیمات نامعتبر",
        "provider_auth_rejected" => "کلید یا مجوز سرویس‌دهنده رد شد",
        "provider_request_rejected" => "درخواست، شماره فرستنده یا پترن رد شد",
        "provider_credit_required" => "اعتبار حساب سرویس‌دهنده کافی نیست",
        "provider_rate_limited" => "محدودیت نرخ سرویس‌دهنده",
        "provider_unavailable" => "سرویس‌دهنده در دسترس نیست",
        "provider_rejected" => "سرویس‌دهنده ارسال را رد کرد",
        "dns_failure" => "خطای DNS",
        "tls_failure" => "خطای TLS",
        "connection_failure" => "خطای اتصال شبکه",
        "provider_timeout" => "اتمام مهلت پاسخ سرویس‌دهنده",
        "invalid_provider_response" => "پاسخ نامعتبر یا بدون شناسه ارسال",
        _ => "خطا یا نتیجه نامشخص"
    };
    private static IResult Html(string body, int status = 200) => Results.Content(
        "<!doctype html><html lang='fa' dir='rtl'><head><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'><title>شاه حکم | مدیریت حکم‌نامه</title>" +
        "<style>*{box-sizing:border-box}body{margin:0;min-height:100vh;background:radial-gradient(ellipse at top,#253b5a,#0d1527 65%);color:#f7f2df;font:16px/1.85 Tahoma,Arial,sans-serif;padding:24px}main{max-width:720px;margin:24px auto;background:#17263f;border:2px solid #c3a062;border-radius:22px;padding:clamp(20px,4vw,40px);box-shadow:0 16px 60px #0006}header{color:#e9c57b;border-bottom:1px solid #a98d58;padding-bottom:10px;font-size:14px}h1,h2,a{color:#ebc980}h1{font-size:26px;margin:18px 0 8px}h2{font-size:19px}label{display:block;margin:16px 0}input{display:block;width:100%;margin-top:6px;padding:12px;background:#0e1b31;border:1px solid #64748e;border-radius:8px;color:#fff;font:inherit}button{padding:12px 22px;background:#e9c57b;color:#152136;font:inherit;font-weight:bold;border:0;border-radius:9px;cursor:pointer}.secondary{background:#344761;color:#fff}.tiles{display:grid;grid-template-columns:repeat(auto-fit,minmax(160px,1fr));gap:10px}.tiles section{background:#101d33;border:1px solid #39516b;padding:14px;border-radius:10px}.tiles strong,small{display:block}.ok{color:#8ee4a4}.warn{color:#ffbf9c}small{color:#b5c4d5}a{margin-left:12px}</style></head><body><main><header>♠ حکم‌نامه | مدیریت سرور</header>" + body + "</main></body></html>",
        "text/html; charset=utf-8", statusCode: status);
}
