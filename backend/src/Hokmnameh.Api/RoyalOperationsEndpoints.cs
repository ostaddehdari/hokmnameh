using System.Net;
using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Hokmnameh.Api;

internal sealed record RoyalOperationsPilot(RoyalOperationsRuntime? Runtime,IRoyalOperationsAuthority? Authority,TimeSpan Interval);
internal static class RoyalOperationsEndpoints
{
    internal const string AdminPath="/hokmnameh/modirhokm/royal-operations";
    internal sealed record Change(Guid? EvidenceId,string? CollectionId,string? Revision,long? ExpectedVersion,string? Target,string? Reason);
    internal static void AddDevelopmentRoyalOperations(this WebApplicationBuilder builder)
    {
        if(!builder.Environment.IsDevelopment()||!builder.Configuration.GetValue<bool>("Hokm:Royal:DevelopmentOperationsEnabled"))return;
        builder.Services.AddSingleton(sp=>
        {
            var authority=sp.GetService<IRoyalOperationsAuthority>();
            var interval=builder.Configuration.GetValue<int?>("Hokm:Royal:DevelopmentOperationsIntervalSeconds")??15;
            if(authority==null||interval is <1 or >300||
                builder.Configuration.GetConnectionString("Postgres") is not {Length:>0} database)return new RoyalOperationsPilot(null,null,TimeSpan.FromSeconds(15));
            var warning=builder.Configuration.GetValue<int?>("Hokm:Royal:DevelopmentWarningAgeSeconds");
            if(warning is <=0 or >604800)return new RoyalOperationsPilot(null,null,TimeSpan.FromSeconds(15));
            var cs=new NpgsqlConnectionStringBuilder(database){Timeout=4,CommandTimeout=5,MaxPoolSize=8,
                ApplicationName="hokm-royal-operations-dev"}.ConnectionString;
            return new RoyalOperationsPilot(new(cs,authority,sp.GetService<TimeProvider>()??TimeProvider.System,warning),authority,TimeSpan.FromSeconds(interval));
        });
        builder.Services.AddHostedService(sp=>{var pilot=sp.GetRequiredService<RoyalOperationsPilot>();
            return new RoyalOperationsHostedService(pilot.Runtime,pilot.Interval);});
    }
    internal static bool MapDevelopmentRoyalOperations(this RouteGroupBuilder api,WebApplication app)
    {
        if(!app.Environment.IsDevelopment()||app.Services.GetService<RoyalOperationsPilot>() is not { Runtime:{ } runtime,Authority:{ } authority })return false;
        var routes=api.MapGroup("/api/v1/royal/operations/pilot").RequireRateLimiting("authenticated-command");
        routes.MapGet("/notifications",(long? after,int? limit,HttpContext ctx,AuthService auth,CancellationToken ct)=>
            Run(ctx,auth,ct,actor=>
            {
                if((after??0)<0||(limit??50) is <1 or >100)return Task.FromResult(Results.BadRequest(new{code="invalid_cursor"}));
                var rows=runtime.Feed.Read(after??0,limit??50);
                return Task.FromResult(Results.Ok(new{items=rows,next=rows.Count==0?(after??0):rows[^1].Sequence}));
            }));
        routes.MapGet("/staff/monitor",(HttpContext ctx,AuthService auth,CancellationToken ct)=>Run(ctx,auth,ct,async actor=>
            await authority.IsAdminAsync(actor,ct)?Results.Ok(runtime.Report()):Results.StatusCode(403)));
        routes.MapGet("/staff/health",(string? start,string? end,HttpContext ctx,AuthService auth,CancellationToken ct)=>Run(ctx,auth,ct,async actor=>
        {
            if(!await authority.IsAdminAsync(actor,ct))return Results.StatusCode(403);
            if(!TryWindow(start,end,out var window))return Results.BadRequest(new{code="invalid_closed_utc_window"});
            return await runtime.HealthAsync(window,ct) is { } report?Results.Ok(report):Results.StatusCode(503);
        }));
        routes.MapPost("/staff/availability",(Change input,HttpContext ctx,AuthService auth,CancellationToken ct)=>Run(ctx,auth,ct,async actor=>
        {
            if(!await authority.IsAdminAsync(actor,ct))return Results.StatusCode(403);
            RoyalContentStatus? target=input.Target switch{"active"=>RoyalContentStatus.Active,"paused"=>RoyalContentStatus.Paused,
                "archived"=>RoyalContentStatus.Archived,_=>null};
            if(input.EvidenceId is not Guid evidence||evidence==Guid.Empty||input.CollectionId is not {Length:>0 and <=128} id||
                input.Revision is not {Length:>0 and <=128} revision||input.ExpectedVersion is not long version||version<=0||
                target is not RoyalContentStatus status||string.IsNullOrWhiteSpace(input.Reason)||input.Reason.Length>500)return Results.BadRequest();
            var result=runtime.Registry.ChangeAvailability(new(id,revision),actor,evidence,input.Reason,version,status);
            return Results.Json(new{status=result.Status.ToString(),current=result.Availability},statusCode:result.Status switch
                {RoyalContentChangeStatus.Proposed or RoyalContentChangeStatus.Replay=>200,RoyalContentChangeStatus.Disallowed=>422,_=>409});
        }));
        return true;
    }
    // The traditional admin portal can view aggregate health only; mutation
    // uses an independently authenticated staff account with authority above.
    internal static bool MapAdminView(WebApplication app,Func<HttpRequest,bool> isAdmin)
    {
        if(!app.Environment.IsDevelopment()||app.Services.GetService<RoyalOperationsPilot>()?.Runtime is not { } runtime)return false;
        app.MapGet(AdminPath,async (HttpContext ctx,CancellationToken ct)=>
        {
            ctx.Response.Headers.CacheControl="private, no-store";ctx.Response.Headers["X-Content-Type-Options"]="nosniff";
            ctx.Response.Headers["Content-Security-Policy"]="default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; frame-ancestors 'none'";
            if(!isAdmin(ctx.Request))return Results.Unauthorized();
            if(!TryWindow(ctx.Request.Query["start"].FirstOrDefault(),ctx.Request.Query["end"].FirstOrDefault(),out var window))return Results.BadRequest();
            try
            {
                var r=runtime.Report();var health=await runtime.HealthAsync(window,ct);
                string H(object? x)=>WebUtility.HtmlEncode(x?.ToString()??"—");
                string Rate(double? x)=>x is double value?(value*100).ToString("0.0",CultureInfo.InvariantCulture)+"%":"نامعلوم";
                string Metrics()=>health is not { } h?"<p>گزارش این بازه در دسترس نیست.</p>":
                    "<h2>سلامت اعطا و Claim</h2><p>بازه UTC: "+H(window.StartInclusive.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture))+
                    " تا پیش از "+H(window.EndExclusive.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture))+"</p>"+
                    "<table><tr><th>شاخص</th><th>صورت / مخرج</th><th>نرخ</th></tr>"+
                    Metric("دقت اعطا",h.Review?.ConfirmedAccurateAwards,h.Review?.ReviewedAwards,h.AwardAccuracy)+
                    Metric("تکمیل Claim",h.Counts.ClaimsSettled,h.Counts.Claims,h.ClaimCompletionRate)+
                    Metric("توقف بررسی",h.Review?.ReviewHeldClaims,h.Review?.EvaluatedClaims,h.ReviewHoldRate)+
                    Metric("پوشش بازخورد",h.Notifications?.FeedbackResponses,h.Notifications?.ConsentedDeliveries,h.NotificationFeedbackCoverage)+
                    Metric("بیزاری از اعلان",h.Notifications?.AnnoyedResponses,h.Notifications?.FeedbackResponses,h.NotificationAnnoyanceRate)+
                    "</table><p>نامعلوم به معنی فقدان مخرج یا شواهد معتبر است، نه نرخ صفر.</p>";
                string Metric(string label,long? n,long? d,double? rate)=>"<tr><td>"+H(label)+"</td><td>"+H(n)+
                    " / "+H(d)+"</td><td>"+Rate(rate)+"</td></tr>";
                return Results.Content("<!doctype html><html lang='fa' dir='rtl'><meta charset='utf-8'><title>پایش Royal</title>"+
                    "<style>body{background:#101a2d;color:#f7f1df;font:16px/1.8 Tahoma;padding:32px}main{max-width:720px;margin:auto}h1,a{color:#e7bf71}td,th{padding:10px;border-bottom:1px solid #576479}</style>"+
                    "<main><a href='/hokmnameh/modirhokm/'>بازگشت</a><h1>پایش آزمایشی Royal</h1><p>وضعیت: "+H(r.AlertState)+
                    "</p><table><tr><th>صف</th><th>باقی‌مانده</th><th>قدیمی‌ترین</th></tr>"+
                    Row("پاداش",r.Backlog.Awards)+Row("تحویل دارایی",r.Backlog.Grants)+Row("اعلان",r.Backlog.Notices)+
                    "</table><p>آخرین چرخه: "+H(r.LastCycle?.At)+" | خطا: "+H(r.LastCycle?.Errors)+" | تعارض: "+H(r.LastCycle?.Conflicts)+
                    "</p><p>اعلان با رجیستری ناموجود: "+r.Backlog.UnpublishedRegistryNotices+"</p><p>آستانهٔ هشدار (ثانیه): "+H(r.WarningAgeSeconds)+
                    "</p><p>اعلان‌ها در خوراک درون‌برنامه‌ای منتشر می‌شوند؛ ارسال بیرونی یا مشاهده توسط کاربر تضمین نشده است.</p>"+Metrics()+"</main></html>","text/html; charset=utf-8");
                string Row(string label,RoyalQueueDepth d)=>"<tr><td>"+H(label)+"</td><td>"+d.Pending+"</td><td>"+H(d.Oldest)+"</td></tr>";
            }catch(NpgsqlException){return Results.StatusCode(503);}
        }).RequireRateLimiting("authenticated-command");
        return true;
    }
    private static bool TryWindow(string? start,string? end,out RoyalHealthWindow window)
    {
        var today=DateOnly.FromDateTime(DateTime.UtcNow);window=new(today.AddDays(-1),today);
        if(start==null&&end==null)return true;
        if(!DateOnly.TryParseExact(start,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var first)||
            !DateOnly.TryParseExact(end,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var last))return false;
        window=new(first,last);return window.Valid&&last<=today;
    }
    private static async Task<IResult> Run(HttpContext ctx,AuthService auth,CancellationToken ct,Func<Guid,Task<IResult>> action)
    {
        ctx.Response.Headers.CacheControl="private, no-store";
        try
        {
            var identity=await auth.ValidateAsync(ctx.Request,ct);
            return identity==null?Results.Unauthorized():await action(identity.AccountId);
        }catch(NpgsqlException){return Results.StatusCode(503);}
    }
}
