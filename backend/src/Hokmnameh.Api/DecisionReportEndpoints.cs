using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Security.Cryptography;
using Hokmnameh.Core;
using Microsoft.AspNetCore.RateLimiting;
using Npgsql;

namespace Hokmnameh.Api;

internal static class DecisionReportEndpoints
{
    internal static void AddDecisionReports(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection("Hokm:DecisionReports");
        var revision = section["ApprovedRevision"] ?? "";
        var connectionString = configuration.GetConnectionString("Postgres");
        var auditKey = configuration["Hokm:AuditKeyBase64"];
        if (!bool.TryParse(section["Enabled"], out var enabled) || !enabled ||
            revision is not (DecisionReportStore.Model or DecisionReportStore.QualityModel or DecisionReportStore.CoachModel) ||
            string.IsNullOrWhiteSpace(connectionString) || string.IsNullOrWhiteSpace(auditKey))
            return;

        // Reports have their own bounded pool: queued analysis and proof
        // verification cannot exhaust the Npgsql pool used by room commands.
        var reportConnection = ReportPool(connectionString);
        services.AddSingleton(new DecisionReportStore(reportConnection, revision));
        services.AddSingleton(new DecisionReportReplay(reportConnection, auditKey, revision));
        services.AddHostedService<DecisionReportWorker>();
    }

    internal static string ReportPool(string connectionString)
    {
        var pool = new NpgsqlConnectionStringBuilder(connectionString);
        pool.ApplicationName = "hokmnameh-decision-reports";
        pool.MaxPoolSize = Math.Min(pool.MaxPoolSize, 4);
        pool.MinPoolSize = 0;
        pool.CommandTimeout = pool.CommandTimeout <= 0 ? 15 : Math.Min(pool.CommandTimeout, 15);
        return pool.ConnectionString;
    }

    internal static void MapDecisionReports(this RouteGroupBuilder api, IServiceProvider services)
    {
        if (services.GetService<DecisionReportStore>() is not { } store ||
            services.GetService<DecisionReportReplay>() is not { } replay)
            return;

        var reports = api.MapGroup("/api/v1/rooms/{matchId:guid}/decision-report")
            .RequireRateLimiting("authenticated-command");
        reports.MapGet("", (Guid matchId, HttpContext context, AuthService auth, CancellationToken ct) =>
            WithOwner(context, auth, ct, async owner =>
                await store.ReadAsync(matchId, owner, ct) is { } view ? Results.Ok(view) : Results.NotFound()));

        reports.MapPost("", (Guid matchId, HttpContext context, AuthService auth, CancellationToken ct) =>
            WithOwner(context, auth, ct, async owner =>
            {
                if (await store.ReadAsync(matchId, owner, ct) is { } existing)
                    return ToHttp(existing);
                if (await store.FindCandidateAsync(matchId, owner, ct) is not { } candidate)
                    return Results.NotFound();

                // A replay verifies finality before enqueue. Admission is limited
                // to one proof verifier per process and carries no evaluator work.
                switch (await replay.VerifyFinalityAsync(candidate, ct))
                {
                    case DecisionReportAdmission.Unavailable: return Results.NotFound();
                    case DecisionReportAdmission.Busy: return Results.StatusCode(StatusCodes.Status429TooManyRequests);
                }

                return (await store.EnqueueVerifiedAsync(candidate, ct)) switch
                {
                    DecisionReportAdmission.Accepted or DecisionReportAdmission.Exists =>
                        ToHttp(await store.ReadAsync(matchId, owner, ct)),
                    DecisionReportAdmission.Busy => Results.StatusCode(StatusCodes.Status429TooManyRequests),
                    _ => Results.NotFound()
                };
            }));
    }

    private static IResult ToHttp(SeatDecisionReport? view) => view switch
    {
        null => Results.NotFound(),
        { Status: "pending" } => Results.Accepted(value: view),
        _ => Results.Ok(view)
    };

    private static async Task<IResult> WithOwner(HttpContext context, AuthService auth, CancellationToken ct,
        Func<Guid, Task<IResult>> work)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        try
        {
            var identity = await auth.ValidateAsync(context.Request, ct);
            return identity != null ? await work(identity.AccountId) : Results.Unauthorized();
        }
        catch (NpgsqlException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
    }
}

internal sealed class DecisionReportReplay(string connectionString, string auditKey, string revision)
{
    private readonly PostgresMatchStore _free = new(connectionString, auditKey, "free");
    private readonly PostgresMatchStore _practice = new(connectionString, auditKey, "practice");
    private readonly SemaphoreSlim _admission = new(1, 1);

    internal async Task<DecisionReportAdmission> VerifyFinalityAsync(DecisionReportCandidate candidate, CancellationToken ct)
    {
        if (!await _admission.WaitAsync(0, ct)) return DecisionReportAdmission.Busy;
        try
        {
            return await Task.Run(() =>
            {
                using var replay = Load(candidate.Mode, candidate.Key.MatchId, candidate.Key.FinalSequence);
                var result = MatchReplay.Rebuild(replay);
                return result.Game.Phase == GamePhase.Finished && result.ClosedRounds == result.Game.Round &&
                    replay.Events.LastOrDefault() is { Kind: "round-closed", ActorSeat: -1 } last &&
                    last.Sequence == candidate.Key.FinalSequence && last.Timestamp == candidate.TerminalAt
                    ? DecisionReportAdmission.Accepted : DecisionReportAdmission.Unavailable;
            }, ct);
        }
        catch (Exception e) when (IsRejectedProof(e)) { return DecisionReportAdmission.Unavailable; }
        finally { _admission.Release(); }
    }

    internal DecisionReviewResult? Evaluate(DecisionReportLease lease, CancellationToken ct)
    {
        try
        {
            ReplayBundleV1 LoadPinned(Guid id, long sequence) => Load(lease.Mode, id, sequence);
            if (revision == DecisionReportStore.Model)
                return DecisionReviewQueue.Evaluate(lease.Key, LoadPinned, DecisionReportStore.DecisionBudget, ct);

            var report = DecisionQualityReport.EvaluateFinished(lease.Key, LoadPinned, ct,
                includeCoach: revision == DecisionReportStore.CoachModel);
            if (report is null) return null;
            var summaries = report.Decisions.Select(quality =>
            {
                var chosen = quality.Options.Single(option => option.Chosen).WinRate;
                var best = quality.Options.Single(option => option.Best).WinRate;
                return new DecisionReviewSummary(quality.BeforeSequence, quality.Round, quality.Kind,
                    quality.Model, quality.Samples, chosen.Estimate, best.Estimate, chosen.Lower, chosen.Upper, quality);
            }).ToArray();
            return new(lease.Key, ReviewOutcome.Evaluated, report.Observed, report.Inspected, summaries);
        }
        catch (Exception e) when (IsRejectedProof(e)) { return null; }
    }

    private ReplayBundleV1 Load(string mode, Guid matchId, long sequence) =>
        (mode switch
        {
            "free" => _free,
            "practice" => _practice,
            _ => throw new GameRuleException("Unsupported decision report mode")
        }).LoadDecisionReplay(matchId, sequence, DecisionReportStore.SequenceBudget);

    private static bool IsRejectedProof(Exception e) => e is GameRuleException or CryptographicException or
        OverflowException or ArgumentException or InvalidOperationException;
}

internal sealed class DecisionReportWorker(DecisionReportStore store, DecisionReportReplay replay,
    ILogger<DecisionReportWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        long? pruned = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (pruned is not { } previous || Stopwatch.GetElapsedTime(previous) >= TimeSpan.FromMinutes(1))
                {
                    await store.PruneAsync(stoppingToken);
                    pruned = Stopwatch.GetTimestamp();
                }

                if (await store.ClaimAsync(stoppingToken) is { } lease)
                {
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    budget.CancelAfter(TimeSpan.FromSeconds(90));
                    DecisionReviewResult? value = null;
                    try
                    {
                        // One bounded worker lease per host; run synchronous
                        // CPU evaluation on a dedicated background thread,
                        // rather than occupying request thread-pool capacity.
                        value = await Task.Factory.StartNew(() => replay.Evaluate(lease, budget.Token),
                            budget.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    }
                    catch (OperationCanceledException) when (budget.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
                    {
                        logger.LogWarning("Decision report exceeded its processing budget.");
                    }
                    await store.FinishAsync(lease, value, stoppingToken);
                    continue;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception)
            {
                // Storage failures keep the existing token fenced until the lease
                // expires. Do not retain provider details or replay exceptions.
                logger.LogWarning("Decision report worker operation failed.");
            }
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }
    }
}
