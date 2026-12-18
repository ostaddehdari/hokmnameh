using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Hokmnameh.Api;

internal static class RankedDashboardEndpoints
{
    internal const string Path="/hokmnameh/modirhokm/ranked-kpi";
    internal static bool Map(WebApplication app,Func<HttpRequest,bool> isAdmin)
    {
        if(!app.Environment.IsDevelopment()||!app.Configuration.GetValue<bool>("Hokm:Ranked:DevelopmentDashboardEnabled")||
            app.Configuration.GetConnectionString("Postgres") is not {Length:>0} database)return false;
        var store=new PostgresRankedKpiStore(new NpgsqlConnectionStringBuilder(database)
            {Timeout=4,CommandTimeout=8,MaxPoolSize=6,ApplicationName="hokm-ranked-dashboard-development"}.ConnectionString);
        var clock=app.Services.GetService<TimeProvider>()??TimeProvider.System;
        app.MapGet(Path,(HttpContext ctx,int? hours,CancellationToken ct)=>Read(ctx,hours,false,ct)).RequireRateLimiting("authenticated-command");
        app.MapGet(Path+"/data",(HttpContext ctx,int? hours,CancellationToken ct)=>Read(ctx,hours,true,ct)).RequireRateLimiting("authenticated-command");
        return true;

        async Task<IResult> Read(HttpContext ctx,int? hours,bool json,CancellationToken ct)
        {
            ctx.Response.Headers.CacheControl="private, no-store";
            ctx.Response.Headers["X-Content-Type-Options"]="nosniff";
            ctx.Response.Headers["Content-Security-Policy"]="default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
            if(!isAdmin(ctx.Request))return Results.Unauthorized();
            if((hours??24) is not(1 or 24 or 168))return Results.BadRequest(new{code="invalid_window"});
            var until=clock.GetUtcNow().ToUniversalTime();
            try
            {
                var report=await store.ReadAsync(until.AddHours(-(hours??24)),until,ct);
                return json?Results.Ok(report):Results.Content(Render(report),"text/html; charset=utf-8");
            }
            catch(RankedDashboardWindowTooLargeException){return Results.Json(new{code="window_too_large"},statusCode:422);}
            catch(RankedDashboardReceiptInvalidException){return Results.Json(new{code="telemetry_invalid"},statusCode:503);}
            catch(NpgsqlException){return Results.Json(new{code="telemetry_unavailable"},statusCode:503);}
        }
    }

    internal static string Render(RankedDashboardReport report)
    {
        static string H(object? value)=>WebUtility.HtmlEncode(Convert.ToString(value,CultureInfo.InvariantCulture)??"");
        static string N(double? value)=>value?.ToString("0.##",CultureInfo.InvariantCulture)??"—";
        static string P(double? value)=>value.HasValue?N(value*100)+"٪":"—";
        var html=new StringBuilder("<!doctype html><html lang='fa' dir='rtl'><head><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'><title>شاخص‌های رنک</title><style>body{background:#101a2d;color:#f7f1df;font:16px/1.8 Tahoma,Arial,sans-serif;margin:0;padding:24px}main{max-width:1200px;margin:auto}h1,h2,a{color:#e7bf71}a{margin-left:18px}.panel{overflow:auto;border:1px solid #e7bf7155;border-radius:12px;background:#1b2b42;padding:16px;margin:20px 0}table{border-collapse:collapse;width:100%;white-space:nowrap}th,td{padding:10px;text-align:center;border-bottom:1px solid #576479}small{color:#b9c5d1}</style></head><body><main><a href='/hokmnameh/modirhokm/'>بازگشت به مدیریت</a><h1>داشبورد آزمایشی رنک</h1><nav><a href='?hours=1'>۱ ساعت</a><a href='?hours=24'>۲۴ ساعت</a><a href='?hours=168'>۷ روز</a></nav><p>بازه UTC: ");
        html.Append(H(report.From.ToString("u"))).Append(" تا ").Append(H(report.Until.ToString("u")))
            .Append("</p><p>منبع: رسیدهای ثبت‌شدهٔ مجاز؛ داده‌های زنده یا پوشش کامل تضمین نشده است. — یعنی مخرج یا داده موجود نیست.</p>");
        html.Append("<section class='panel'><h2>صف مسابقه</h2><p>تعداد رسید: ").Append(report.QueueReceipts)
            .Append("</p><table><thead><tr><th>نوع</th><th>منطقه</th><th>لیگ</th><th>عرضه</th><th>تخصیص‌یافته</th><th>بدون تخصیص</th><th>P50 انتظار (ثانیه)</th><th>P95 انتظار (ثانیه)</th><th>Mixed</th><th>پذیرش Ready</th><th>P50 احتمال برتری</th><th>P95 احتمال برتری</th></tr></thead><tbody>");
        if(report.Queue.Count==0)html.Append("<tr><td colspan='12'>داده ثبت نشده است.</td></tr>");
        foreach(var q in report.Queue)
            html.Append("<tr><td>").Append(H(q.QueueType)).Append("</td><td>").Append(H(q.Region)).Append("</td><td>").Append(H(q.League))
                .Append("</td><td>").Append(q.Offered).Append("</td><td>").Append(q.Matched).Append("</td><td>").Append(q.Unmatched)
                .Append("</td><td>").Append(N(q.MatchedWaitP50Seconds)).Append("</td><td>").Append(N(q.MatchedWaitP95Seconds))
                .Append("</td><td>").Append(P(q.MixedTicketShare)).Append("</td><td>").Append(P(q.ReadyAcceptanceRate))
                .Append("</td><td>").Append(P(q.FavoredSideP50)).Append("</td><td>").Append(P(q.FavoredSideP95)).Append("</td></tr>");
        html.Append("</tbody></table></section><section class='panel'><h2>کالیبراسیون پیش‌بینی</h2><p>تعداد رسید: ").Append(report.CalibrationReceipts)
             .Append(" · قدیمی بدون نسخه (خارج از محاسبه): ").Append(report.UnversionedCalibrationReceipts)
            .Append("</p><table><thead><tr><th>نسخه سیاست</th><th>نسخه مدل</th><th>ترکیب</th><th>بازه مهارت</th><th>بازه احتمال</th><th>نمونه</th><th>پیش‌بینی</th><th>برد واقعی تیم صفر</th><th>امتیاز Brier</th></tr></thead><tbody>");
        if(report.Calibration.Count==0)html.Append("<tr><td colspan='9'>داده نسخه‌دار ثبت نشده است.</td></tr>");
        foreach(var c in report.Calibration)
            html.Append("<tr><td>").Append(H(c.PolicyVersion)).Append("</td><td>").Append(H(c.ModelVersion)).Append("</td><td>").Append(H(c.Kind)).Append("</td><td>").Append(H(c.SkillBand)).Append("</td><td>").Append(c.ProbabilityBin*10).Append("–").Append((c.ProbabilityBin+1)*10)
                .Append("٪</td><td>").Append(c.Samples).Append("</td><td>").Append(P(c.MeanPrediction))
                .Append("</td><td>").Append(P(c.ActualTeam0WinRate)).Append("</td><td>").Append(N(c.BrierScore)).Append("</td></tr>");
        return html.Append("</tbody></table></section></main></body></html>").ToString();
    }
}
