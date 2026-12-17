using Npgsql;
using NpgsqlTypes;

namespace Hokmnameh.Api;

// Internal adapter only. Caller must already have a trusted, adjudicated result;
// no DI registration, public route, rating-policy activation or season bootstrap.
internal sealed class PostgresRankedRatingStore(string connectionString)
{
    public async Task<RankedRatingWriteDecision> ApplyAsync(RankedRatingReceipt receipt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        var rows = receipt.Rows;
        var first = rows[0];
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        try
        {
            // Match lock serializes retries, including differently named result receipts.
            await using (var match = new NpgsqlCommand("""
                SELECT started_at FROM recorded_matches
                WHERE id=@match AND game_mode='ranked' AND ended_at IS NOT NULL
                  AND winning_team IS NOT NULL AND audit_checksum IS NOT NULL
                FOR UPDATE
                """, c, tx))
            {
                match.Parameters.AddWithValue("match", first.MatchId);
                var started = await match.ExecuteScalarAsync(ct);
                if (started is not DateTime startTime ||
                    RankedSeasonPolicy.WindowContaining(new DateTimeOffset(startTime.ToUniversalTime())).Id != first.SeasonId)
                    return RankedRatingWriteDecision.Conflict;
            }

            // Receipt must match the exact four recorded account seats; human eligibility is upstream.
            var participants = new List<Guid>();
            await using (var cmd = new NpgsqlCommand("""
                SELECT account_id FROM match_participants WHERE match_id=@match ORDER BY seat FOR SHARE
                """, c, tx))
            {
                cmd.Parameters.AddWithValue("match", first.MatchId);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    if (reader.IsDBNull(0)) return RankedRatingWriteDecision.Conflict;
                    participants.Add(reader.GetGuid(0));
                }
            }
            if (participants.Count != 4 || !participants.ToHashSet().SetEquals(rows.Select(r => r.AccountId)))
                return RankedRatingWriteDecision.Conflict;

            await using (var season = new NpgsqlCommand("""
                SELECT season_id FROM ranked_rating_seasons_v1
                WHERE season_id=@season AND policy_version=@policy FOR SHARE
                """, c, tx))
            {
                season.Parameters.AddWithValue("season", first.SeasonId);
                season.Parameters.AddWithValue("policy", first.PolicyVersion);
                if (await season.ExecuteScalarAsync(ct) is null) return RankedRatingWriteDecision.Conflict;
            }

            bool hasBatch;
            await using (var cmd = new NpgsqlCommand(
                "SELECT match_id FROM ranked_rating_batches_v1 WHERE match_id=@match", c, tx))
            {
                cmd.Parameters.AddWithValue("match", first.MatchId);
                hasBatch = await cmd.ExecuteScalarAsync(ct) is not null;
            }
            var history = new List<RankedRatingHistoryRow>(4);
            await using (var cmd = new NpgsqlCommand("""
                SELECT match_id,result_id,account_id,season_id,policy_version,cups_before,cups_after
                FROM ranked_rating_history_v1 WHERE match_id=@match ORDER BY account_id
                """, c, tx))
            {
                cmd.Parameters.AddWithValue("match", first.MatchId);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                    history.Add(new(reader.GetGuid(0),reader.GetGuid(1),reader.GetGuid(2),reader.GetString(3),
                        reader.GetString(4),reader.GetInt32(5),reader.GetInt32(6)));
            }
            if (hasBatch || history.Count != 0)
                return hasBatch && receipt.CompareCommittedMatch(history) == RankedRatingWriteDecision.AlreadyRecorded
                    ? RankedRatingWriteDecision.AlreadyRecorded : RankedRatingWriteDecision.Conflict;

            var ladders = new List<RankedLadderState>(4);
            await using (var cmd = new NpgsqlCommand("""
                SELECT account_id,season_id,cups FROM ranked_rating_ladders_v1
                WHERE season_id=@season AND account_id=ANY(@ids) ORDER BY account_id FOR UPDATE
                """, c, tx))
            {
                cmd.Parameters.AddWithValue("season", first.SeasonId);
                cmd.Parameters.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, rows.Select(r=>r.AccountId).ToArray());
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                    ladders.Add(new(reader.GetGuid(0),reader.GetString(1),reader.GetInt32(2)));
            }
            if (receipt.CompareLockedState(history,ladders) != RankedRatingWriteDecision.InsertWholeBatch)
                return RankedRatingWriteDecision.Conflict;

            await using (var cmd = new NpgsqlCommand("""
                INSERT INTO ranked_rating_batches_v1(match_id,result_id,season_id,policy_version)
                VALUES (@match,@result,@season,@policy)
                """,c,tx))
            {
                BindBatch(cmd, first);
                if (await cmd.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("Expected one ranked batch");
            }
            foreach (var row in rows)
            {
                await using (var cmd = new NpgsqlCommand("""
                    INSERT INTO ranked_rating_history_v1(match_id,result_id,season_id,policy_version,account_id,cups_before,cups_after)
                    VALUES (@match,@result,@season,@policy,@account,@before,@after)
                    """,c,tx))
                {
                    BindBatch(cmd,row);
                    cmd.Parameters.AddWithValue("account",row.AccountId);
                    cmd.Parameters.AddWithValue("before",row.CupsBefore);
                    cmd.Parameters.AddWithValue("after",row.CupsAfter);
                    if(await cmd.ExecuteNonQueryAsync(ct)!=1) throw new InvalidOperationException("Expected one ranked history row");
                }
                await using (var cmd = new NpgsqlCommand("""
                    UPDATE ranked_rating_ladders_v1 SET cups=@after,version=version+1
                    WHERE season_id=@season AND account_id=@account AND cups=@before
                    """,c,tx))
                {
                    cmd.Parameters.AddWithValue("season",row.SeasonId);
                    cmd.Parameters.AddWithValue("account",row.AccountId);
                    cmd.Parameters.AddWithValue("before",row.CupsBefore);
                    cmd.Parameters.AddWithValue("after",row.CupsAfter);
                    if(await cmd.ExecuteNonQueryAsync(ct)!=1) throw new InvalidOperationException("Locked ranked ladder changed");
                }
            }
            await tx.CommitAsync(ct);
            return RankedRatingWriteDecision.InsertWholeBatch;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            // Transaction disposal rolls back all rows if another match reused result_id.
            return RankedRatingWriteDecision.Conflict;
        }
    }

    private static void BindBatch(NpgsqlCommand cmd, RankedRatingHistoryRow row)
    {
        cmd.Parameters.AddWithValue("match",row.MatchId);
        cmd.Parameters.AddWithValue("result",row.ResultId);
        cmd.Parameters.AddWithValue("season",row.SeasonId);
        cmd.Parameters.AddWithValue("policy",row.PolicyVersion);
    }
}
