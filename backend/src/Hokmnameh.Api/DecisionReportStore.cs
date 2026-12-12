using System.Data;
using System.Text.Json;
using Hokmnameh.Core;
using Npgsql;
using NpgsqlTypes;

namespace Hokmnameh.Api;

internal readonly record struct DecisionReportCandidate(DecisionReviewKey Key, Guid Owner, string Mode,
    DateTimeOffset TerminalAt);
internal readonly record struct DecisionReportLease(Guid Id, Guid Token, DecisionReviewKey Key, string Mode);
internal enum DecisionReportAdmission { Accepted, Exists, Unavailable, Busy }

// The report shape is allowlisted. Full observations exist only during the
// authority replay. Coach v3 persists only the member's two validated choices.
internal sealed record SeatDecisionReport(string ModelVersion, string ObservationVersion, string Status,
    DateTimeOffset ExpiresAt, int? Observed, int? Inspected, IReadOnlyList<DecisionReviewSummary>? Summaries);

internal sealed class DecisionReportStore(string connectionString, string modelVersion = DecisionReportStore.Model)
{
    internal const string Model = "classic-seat-baseline-report-v1";
    internal const string QualityModel = "classic-seat-quality-report-v2";
    internal const string CoachModel = "classic-seat-coach-report-v3";
    internal const int SequenceBudget = 2048;
    internal const int DecisionBudget = 8;
    private const int Capacity = 32;
    private const int OwnerCapacity = 2;
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    // Every reservation/read rechecks the owner and current authoritative
    // checkpoint. The latest round-closed event is only a candidate, not finality.
    private const string CandidateSql = """
        SELECT m.audit_sequence,p.seat,m.game_mode,e.happened_at
        FROM recorded_matches m
        JOIN accounts a ON a.id=@owner AND a.status='active'
        JOIN match_participants p ON p.match_id=m.id AND p.account_id=a.id
        JOIN match_room_checkpoints_v1 cp ON cp.match_id=m.id AND cp.state_version=m.audit_sequence
        JOIN match_events_v1 e ON e.match_id=m.id AND e.sequence=m.audit_sequence
        WHERE m.id=@match AND m.ruleset_version=@ruleset AND m.game_mode IN ('free','practice')
          AND cp.game_mode=m.game_mode AND cp.pending_round IS NULL
          AND CASE p.seat WHEN 0 THEN cp.seat0 WHEN 1 THEN cp.seat1
                          WHEN 2 THEN cp.seat2 WHEN 3 THEN cp.seat3 END = @owner
          AND e.kind='round-closed' AND e.actor_seat=-1 AND e.happened_at <= transaction_timestamp()
          AND e.happened_at > transaction_timestamp() - interval '7 days'
          AND m.audit_sequence BETWEEN 1 AND @sequenceBudget
          AND NOT EXISTS (SELECT 1 FROM match_participants duplicate
                          WHERE duplicate.match_id=m.id AND duplicate.account_id=@owner
                            AND duplicate.seat<>p.seat)
        """;

    internal async Task<DecisionReportCandidate?> FindCandidateAsync(Guid matchId, Guid owner, CancellationToken ct)
    {
        if (matchId == Guid.Empty || owner == Guid.Empty) return null;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        return await ReadCandidateAsync(connection, null, matchId, owner, ct);
    }

    private static async Task<DecisionReportCandidate?> ReadCandidateAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, Guid matchId, Guid owner, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(CandidateSql, connection, transaction);
        cmd.Parameters.AddWithValue("match", matchId);
        cmd.Parameters.AddWithValue("owner", owner);
        cmd.Parameters.AddWithValue("ruleset", ClassicRules.ImmutableId);
        cmd.Parameters.AddWithValue("sequenceBudget", SequenceBudget);
        await using var rows = await cmd.ExecuteReaderAsync(ct);
        if (!await rows.ReadAsync(ct)) return null;
        var found = new DecisionReportCandidate(new(matchId, rows.GetInt16(1), rows.GetInt64(0)), owner,
            rows.GetString(2), rows.GetFieldValue<DateTimeOffset>(3));
        return await rows.ReadAsync(ct) ? null : found;
    }

    // Only the coordinator may pass a candidate after proof-backed finished replay.
    // The global short reservation lock bounds capacity across API processes.
    internal async Task<DecisionReportAdmission> EnqueueVerifiedAsync(DecisionReportCandidate verified, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using (var limitGuard = new NpgsqlCommand("SELECT pg_advisory_xact_lock(7220183436770011)", connection, tx))
            await limitGuard.ExecuteNonQueryAsync(ct);

        // Writers of room events, checkpoints and participant rows already
        // serialize on this same match row. Revalidate under that lock.
        await using (var guard = new NpgsqlCommand("SELECT audit_sequence FROM recorded_matches WHERE id=@match FOR UPDATE", connection, tx))
        {
            guard.Parameters.AddWithValue("match", verified.Key.MatchId);
            if (await guard.ExecuteScalarAsync(ct) is not long seq || seq != verified.Key.FinalSequence)
                return DecisionReportAdmission.Unavailable;
        }
        var current = await ReadCandidateAsync(connection, tx, verified.Key.MatchId, verified.Owner, ct);
        if (current != verified) return DecisionReportAdmission.Unavailable;
        await using (var model = new NpgsqlCommand("""
            SELECT 1 FROM decision_report_models_v1 WHERE model_version=@model AND observation_version=@observation
              AND card_model=@card AND trump_model=@trump AND decision_budget=@budget
            """, connection, tx))
        {
            model.Parameters.AddWithValue("model", modelVersion);
            model.Parameters.AddWithValue("observation", DecisionObservationV2.Format);
            model.Parameters.AddWithValue("card", CardDecisionBaseline.Version);
            model.Parameters.AddWithValue("trump", TrumpDecisionBaseline.Version);
            model.Parameters.AddWithValue("budget", DecisionBudget);
            if (await model.ExecuteScalarAsync(ct) is not int) return DecisionReportAdmission.Unavailable;
        }
        await using (var exists = new NpgsqlCommand("""
            SELECT owner_id FROM decision_report_jobs_v1 WHERE match_id=@match AND seat=@seat AND model_version=@model
            """, connection, tx))
        {
            exists.Parameters.AddWithValue("match", verified.Key.MatchId);
            exists.Parameters.AddWithValue("seat", (short)verified.Key.Seat);
            exists.Parameters.AddWithValue("model", modelVersion);
            if (await exists.ExecuteScalarAsync(ct) is Guid owner)
                return owner == verified.Owner ? DecisionReportAdmission.Exists : DecisionReportAdmission.Unavailable;
        }
        await using (var count = new NpgsqlCommand("""
            SELECT count(*), count(*) FILTER (WHERE owner_id=@owner)
            FROM decision_report_jobs_v1 WHERE status IN ('queued','running')
              AND expires_at>transaction_timestamp()
              AND (attempts < 3 OR lease_until > transaction_timestamp())
            """, connection, tx))
        {
            count.Parameters.AddWithValue("owner", verified.Owner);
            await using var rows = await count.ExecuteReaderAsync(ct);
            if (!await rows.ReadAsync(ct) || rows.GetInt64(0) >= Capacity || rows.GetInt64(1) >= OwnerCapacity)
                return DecisionReportAdmission.Busy;
        }

        await using var insert = new NpgsqlCommand("""
            INSERT INTO decision_report_jobs_v1(id,match_id,owner_id,seat,game_mode,final_sequence,model_version,expires_at)
            VALUES(@id,@match,@owner,@seat,@mode,@sequence,@model,@expiry)
            """, connection, tx);
        insert.Parameters.AddWithValue("id", Guid.NewGuid());
        insert.Parameters.AddWithValue("match", verified.Key.MatchId);
        insert.Parameters.AddWithValue("owner", verified.Owner);
        insert.Parameters.AddWithValue("seat", (short)verified.Key.Seat);
        insert.Parameters.AddWithValue("mode", verified.Mode);
        insert.Parameters.AddWithValue("sequence", verified.Key.FinalSequence);
        insert.Parameters.AddWithValue("model", modelVersion);
        insert.Parameters.AddWithValue("expiry", verified.TerminalAt.AddDays(7));
        if (await insert.ExecuteNonQueryAsync(ct) != 1) return DecisionReportAdmission.Unavailable;
        await tx.CommitAsync(ct);
        return DecisionReportAdmission.Accepted;
    }

    internal async Task<SeatDecisionReport?> ReadAsync(Guid matchId, Guid owner, CancellationToken ct)
    {
        if (matchId == Guid.Empty || owner == Guid.Empty) return null;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT CASE WHEN j.status='running' AND j.attempts=3 AND j.lease_until<=transaction_timestamp()
                        THEN 'unavailable' ELSE j.status END,
                   r.observed,r.inspected,r.summaries::text,j.expires_at,j.final_sequence,j.seat
            FROM decision_report_jobs_v1 j
            JOIN accounts a ON a.id=j.owner_id AND a.status='active'
            JOIN match_participants p ON p.match_id=j.match_id AND p.seat=j.seat AND p.account_id=j.owner_id
            JOIN recorded_matches m ON m.id=j.match_id AND m.audit_sequence=j.final_sequence
            JOIN match_room_checkpoints_v1 cp ON cp.match_id=m.id AND cp.state_version=m.audit_sequence
            LEFT JOIN decision_report_results_v1 r ON r.job_id=j.id
            WHERE j.match_id=@match AND j.owner_id=@owner AND j.model_version=@model
              AND j.game_mode=m.game_mode AND cp.game_mode=m.game_mode AND cp.pending_round IS NULL
              AND CASE p.seat WHEN 0 THEN cp.seat0 WHEN 1 THEN cp.seat1
                              WHEN 2 THEN cp.seat2 WHEN 3 THEN cp.seat3 END = j.owner_id
              AND j.expires_at>transaction_timestamp()
              AND NOT EXISTS (SELECT 1 FROM match_participants duplicate
                              WHERE duplicate.match_id=j.match_id AND duplicate.account_id=j.owner_id
                                AND duplicate.seat<>j.seat)
            """, connection);
        cmd.Parameters.AddWithValue("match", matchId);
        cmd.Parameters.AddWithValue("owner", owner);
        cmd.Parameters.AddWithValue("model", modelVersion);
        await using var rows = await cmd.ExecuteReaderAsync(ct);
        if (!await rows.ReadAsync(ct)) return null;
        var status = rows.GetString(0);
        var expiry = rows.GetFieldValue<DateTimeOffset>(4);
        var unavailable = new SeatDecisionReport(modelVersion, DecisionObservationV2.Format, "unavailable", expiry, null, null, null);
        if (status is "queued" or "running")
            return new(modelVersion, DecisionObservationV2.Format, "pending", expiry, null, null, null);
        if (status != "done" || rows.IsDBNull(1) || rows.IsDBNull(2) || rows.IsDBNull(3)) return unavailable;
        DecisionReviewSummary[]? summaries;
        try { summaries = JsonSerializer.Deserialize<DecisionReviewSummary[]>(rows.GetString(3), Wire); }
        catch (JsonException) { return unavailable; }
        var key = new DecisionReviewKey(matchId, rows.GetInt16(6), rows.GetInt64(5));
        var observed = rows.GetInt32(1);
        var inspected = rows.GetInt32(2);
        if (!Valid(key, observed, inspected, summaries)) return unavailable;
        return new(modelVersion, DecisionObservationV2.Format, "ready", expiry, observed, inspected, summaries);
    }

    internal async Task<DecisionReportLease?> ClaimAsync(CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        var token = Guid.NewGuid();
        await using var cmd = new NpgsqlCommand("""
            WITH candidate AS (
                SELECT j.id FROM decision_report_jobs_v1 j
                JOIN accounts a ON a.id=j.owner_id AND a.status='active'
                JOIN match_participants p ON p.match_id=j.match_id AND p.seat=j.seat AND p.account_id=j.owner_id
                JOIN recorded_matches m ON m.id=j.match_id AND m.audit_sequence=j.final_sequence
                JOIN match_room_checkpoints_v1 cp ON cp.match_id=m.id AND cp.state_version=m.audit_sequence
                WHERE j.model_version=@model AND j.attempts<3
                  AND j.game_mode=m.game_mode AND cp.game_mode=m.game_mode AND cp.pending_round IS NULL
                  AND CASE p.seat WHEN 0 THEN cp.seat0 WHEN 1 THEN cp.seat1
                                  WHEN 2 THEN cp.seat2 WHEN 3 THEN cp.seat3 END = j.owner_id
                  AND j.expires_at>transaction_timestamp()
                  AND (j.status='queued' OR (j.status='running' AND j.lease_until<=transaction_timestamp()))
                  AND NOT EXISTS (SELECT 1 FROM match_participants duplicate
                                  WHERE duplicate.match_id=j.match_id AND duplicate.account_id=j.owner_id
                                    AND duplicate.seat<>j.seat)
                ORDER BY j.created_at,j.id LIMIT 1 FOR UPDATE OF j SKIP LOCKED
            )
            UPDATE decision_report_jobs_v1 j SET status='running',attempts=j.attempts+1,
                claim_token=@token,lease_until=transaction_timestamp()+interval '2 minutes'
            FROM candidate WHERE candidate.id=j.id
            RETURNING j.id,j.match_id,j.seat,j.final_sequence,j.game_mode
            """, connection);
        cmd.Parameters.AddWithValue("model", modelVersion);
        cmd.Parameters.AddWithValue("token", token);
        await using var rows = await cmd.ExecuteReaderAsync(ct);
        return await rows.ReadAsync(ct)
            ? new(rows.GetGuid(0), token, new(rows.GetGuid(1), rows.GetInt16(2), rows.GetInt64(3)), rows.GetString(4))
            : null;
    }

    internal async Task FinishAsync(DecisionReportLease lease, DecisionReviewResult? result, CancellationToken ct)
    {
        bool valid = result is { Outcome: ReviewOutcome.Evaluated } && result.Key == lease.Key &&
            Valid(lease.Key, result.Observed, result.Inspected, result.Summaries);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using var update = new NpgsqlCommand("""
            UPDATE decision_report_jobs_v1 j SET status=@status,claim_token=NULL,lease_until=NULL
            WHERE j.id=@id AND j.status='running' AND j.claim_token=@token AND j.model_version=@model
                AND j.match_id=@match AND j.seat=@seat AND j.final_sequence=@sequence
                AND j.lease_until>transaction_timestamp() AND j.expires_at>transaction_timestamp()
                AND EXISTS (SELECT 1 FROM recorded_matches m WHERE m.id=j.match_id AND m.audit_sequence=j.final_sequence)
            """, connection, tx);
        update.Parameters.AddWithValue("id", lease.Id);
        update.Parameters.AddWithValue("token", lease.Token);
        update.Parameters.AddWithValue("model", modelVersion);
        update.Parameters.AddWithValue("match", lease.Key.MatchId);
        update.Parameters.AddWithValue("seat", (short)lease.Key.Seat);
        update.Parameters.AddWithValue("sequence", lease.Key.FinalSequence);
        update.Parameters.AddWithValue("status", valid ? "done" : "unavailable");
        if (await update.ExecuteNonQueryAsync(ct) != 1) return;
        if (valid && result is not null)
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO decision_report_results_v1(job_id,observed,inspected,summaries)
                VALUES(@id,@observed,@inspected,@summary)
                """, connection, tx);
            insert.Parameters.AddWithValue("id", lease.Id);
            insert.Parameters.AddWithValue("observed", result.Observed);
            insert.Parameters.AddWithValue("inspected", result.Inspected);
            insert.Parameters.Add("summary", NpgsqlDbType.Jsonb).Value = JsonSerializer.Serialize(result.Summaries, Wire);
            if (await insert.ExecuteNonQueryAsync(ct) != 1) return;
        }
        await tx.CommitAsync(ct);
    }

    internal async Task PruneAsync(CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            WITH expired AS (
                SELECT id FROM decision_report_jobs_v1 WHERE expires_at<=transaction_timestamp()
                ORDER BY expires_at,id LIMIT 64 FOR UPDATE SKIP LOCKED
            )
            DELETE FROM decision_report_jobs_v1 j USING expired WHERE j.id=expired.id
            """, connection);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private bool Valid(DecisionReviewKey key, int observed, int inspected, IReadOnlyList<DecisionReviewSummary>? rows)
    {
        if (observed < 0 || observed >= key.FinalSequence || inspected < 0 || inspected > DecisionBudget ||
            inspected > observed || rows is null || rows.Count > inspected)
            return false;
        long previous = 0;
        foreach (var row in rows)
        {
            var model = row.Kind switch
            {
                DecisionKindV1.PlayCard => CardDecisionBaseline.Version,
                DecisionKindV1.SelectTrump => TrumpDecisionBaseline.Version,
                _ => null
            };
            if (model is null || row.Model != model || row.BeforeSequence <= previous ||
                row.BeforeSequence >= key.FinalSequence || row.Round is < 1 or > 13 ||
                row.Samples != 128 || !Probability(row.ChosenEstimate) || !Probability(row.BestEstimate) ||
                !Probability(row.ChosenLower) || !Probability(row.ChosenUpper) ||
                row.ChosenLower > row.ChosenEstimate || row.ChosenUpper < row.ChosenEstimate ||
                row.BestEstimate < row.ChosenEstimate ||
                (modelVersion is QualityModel or CoachModel ? !ValidQuality(row) : row.Quality is not null))
                return false;
            previous = row.BeforeSequence;
        }
        return true;
    }

    private bool ValidQuality(DecisionReviewSummary row)
    {
        var item = row.Quality;
        if (item is null || item.BeforeSequence != row.BeforeSequence || item.Round != row.Round ||
            item.Kind != row.Kind || item.Samples != row.Samples || item.Model != row.Model ||
            item.Options is not { Count: >= 1 and <= 13 })
            return false;
        if (row.Kind == DecisionKindV1.SelectTrump
                ? item.Horizon != DecisionQualityHorizon.Match || item.Options.Count != 4
                : item.Horizon != DecisionQualityHorizon.Round)
            return false;

        int chosenOrdinal = -1, bestOrdinal = -1;
        for (int i = 0; i < item.Options.Count; i++)
        {
            var option = item.Options[i];
            if (option.Ordinal != i || !InRange(option.WinRate, 0, 1) ||
                option.WinRate.Estimate > row.BestEstimate)
                return false;
            if (option.Chosen)
            {
                if (chosenOrdinal >= 0) return false;
                chosenOrdinal = option.Ordinal;
                if (option.WinRate != new DecisionInterval(row.ChosenEstimate, row.ChosenLower, row.ChosenUpper))
                    return false;
            }
            if (option.Best)
            {
                if (bestOrdinal >= 0) return false;
                bestOrdinal = option.Ordinal;
                if (option.WinRate.Estimate != row.BestEstimate) return false;
            }
        }
        return chosenOrdinal >= 0 && bestOrdinal >= 0 &&
            (modelVersion == CoachModel
                ? ValidCoach(item, chosenOrdinal, bestOrdinal)
                : item.Coach is null) &&
            InRange(item.Headroom, 0, 1) &&
            Math.Abs(item.Headroom.Estimate - (row.BestEstimate - row.ChosenEstimate)) <= 1e-12 &&
            InRange(item.Sensitivity.HiddenDealVariation, 0, 0.5) &&
            InRange(item.Sensitivity.OwnContinuationDelta, -1, 1) &&
            InRange(item.Sensitivity.PartnerContinuationDelta, -1, 1);
    }

    private static bool ValidCoach(DecisionQualityEntry item, int chosenOrdinal, int bestOrdinal)
    {
        if (item.Coach is not { } coach) return false;
        if (item.Kind == DecisionKindV1.SelectTrump)
            return coach.Tip == DecisionCoachTip.ChooseTrump &&
                coach.SelectedValue == chosenOrdinal && coach.ModelBestValue == bestOrdinal;
        if (coach.SelectedValue is < 0 or >= 52 || coach.ModelBestValue is < 0 or >= 52 ||
            coach.SelectedValue.CompareTo(coach.ModelBestValue) != chosenOrdinal.CompareTo(bestOrdinal))
            return false;
        return coach.Tip switch
        {
            DecisionCoachTip.OnlyLegalCard => item.Options.Count == 1,
            DecisionCoachTip.OpeningLead or DecisionCoachTip.VoidInSuit => item.Options.Count > 1,
            DecisionCoachTip.FollowSuit => item.Options.Count > 1 &&
                HokmGame.SuitOf(coach.SelectedValue) == HokmGame.SuitOf(coach.ModelBestValue),
            _ => false
        };
    }

    private static bool InRange(DecisionInterval interval, double min, double max) =>
        interval.Lower >= min && interval.Upper <= max &&
        interval.Lower <= interval.Estimate && interval.Estimate <= interval.Upper;

    private static bool Probability(double value) => value is >= 0 and <= 1;
}
