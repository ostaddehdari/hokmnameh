using Npgsql;

internal static class MatchSchemaSmoke
{
    internal static async Task RunAsync(string database,Guid match,Guid account)
    {
        var settings=new NpgsqlConnectionStringBuilder(database);
        if(settings.Host!="127.0.0.1" || settings.Port!=15432 || settings.Database!="hokmnameh_ci" ||
            settings.Username!="hokm_ci") throw new InvalidOperationException("Match schema smoke requires disposable CI.");
        await using var db=new NpgsqlConnection(database);
        await db.OpenAsync();
        // The source match is a real completed practice round from the adjacent
        // test. Reject invalid duplicate inserts rather than altering its audit.
        async Task Reject(string sql,string expected,string name)
        {
            await using var command=new NpgsqlCommand(sql,db);
            command.Parameters.AddWithValue("match",match);
            command.Parameters.AddWithValue("account",account);
            try { await command.ExecuteNonQueryAsync(); }
            catch(PostgresException e) when(e.SqlState==expected)
            { Console.WriteLine("PASS: "+name); return; }
            throw new Exception("FAILED: "+name);
        }
        await Reject("""
            INSERT INTO match_events_v1(match_id,sequence,action_id,actor_seat,ruleset_version,
                happened_at,state_version,kind,public_value)
            SELECT match_id,sequence,gen_random_uuid(),actor_seat,ruleset_version,
                happened_at,state_version,kind,public_value
            FROM match_events_v1 WHERE match_id=@match ORDER BY sequence LIMIT 1
            """,PostgresErrorCodes.UniqueViolation,"match event sequence is unique per match");
        await Reject("""
            INSERT INTO match_events_v1(match_id,sequence,action_id,actor_seat,ruleset_version,
                happened_at,state_version,kind,public_value)
            SELECT match_id,sequence+100000,action_id,actor_seat,ruleset_version,
                happened_at,state_version+100000,kind,public_value
            FROM match_events_v1 WHERE match_id=@match ORDER BY sequence LIMIT 1
            """,PostgresErrorCodes.UniqueViolation,"match event action id is idempotent per match");
        await Reject("""
            INSERT INTO match_events_v1(match_id,sequence,action_id,actor_seat,ruleset_version,
                happened_at,state_version,kind,public_value)
            SELECT match_id,sequence+100000,gen_random_uuid(),actor_seat,ruleset_version,
                happened_at,state_version,kind,public_value
            FROM match_events_v1 WHERE match_id=@match ORDER BY sequence LIMIT 1
            """,PostgresErrorCodes.CheckViolation,"event state version cannot differ from sequence");
        await Reject("""
            INSERT INTO match_participants(match_id,account_id,seat) VALUES (@match,@account,0)
            """,PostgresErrorCodes.UniqueViolation,"participant seat is unique per match");
        await Reject("""
            INSERT INTO match_room_checkpoints_v1(match_id,state_version,invite_code,game_mode,
                requires_cut,seat0,turn_deadline)
            SELECT match_id,state_version,invite_code,game_mode,requires_cut,seat0,turn_deadline
            FROM match_room_checkpoints_v1 WHERE match_id=@match
            """,PostgresErrorCodes.UniqueViolation,"one checkpoint per match");
        await Reject("""
            UPDATE match_room_checkpoints_v1 SET state_version=-1 WHERE match_id=@match
            """,PostgresErrorCodes.CheckViolation,"checkpoint cannot have negative version");
        await using var verify=new NpgsqlCommand("""
            SELECT m.audit_sequence,c.state_version,h.state_version,
                (SELECT count(*) FROM match_events_v1 e WHERE e.match_id=m.id),
                (SELECT count(*) FROM match_event_chain_links_v1 l WHERE l.match_id=m.id),
                EXISTS(SELECT 1 FROM pg_index i
                    WHERE i.indrelid='match_events_v1'::regclass AND i.indisunique
                      AND i.indisvalid AND i.indnkeyatts=2
                      AND pg_get_indexdef(i.indexrelid,1,true)='match_id'
                      AND pg_get_indexdef(i.indexrelid,2,true)='sequence'),
                EXISTS(SELECT 1 FROM pg_index i
                    WHERE i.indrelid='match_events_v1'::regclass AND i.indisunique
                      AND i.indisvalid AND i.indnkeyatts=2
                      AND pg_get_indexdef(i.indexrelid,1,true)='match_id'
                      AND pg_get_indexdef(i.indexrelid,2,true)='action_id')
            FROM recorded_matches m
            JOIN match_room_checkpoints_v1 c ON c.match_id=m.id
            JOIN match_event_chain_heads_v1 h ON h.match_id=m.id
            WHERE m.id=@match
            """,db);
        verify.Parameters.AddWithValue("match",match);
        await using var row=await verify.ExecuteReaderAsync();
        if(!await row.ReadAsync() || row.GetInt64(0)<=0 ||
            row.GetInt64(1)!=row.GetInt64(0) || row.GetInt64(2)!=row.GetInt64(0) ||
            row.GetInt64(3)!=row.GetInt64(0) || row.GetInt64(4)!=row.GetInt64(0) ||
            !row.GetBoolean(5) || !row.GetBoolean(6))
            throw new Exception("FAILED: durable event/checkpoint/head consistency and valid unique indexes");
        Console.WriteLine("PASS: S04-W01-T03 match schema rejects duplicate actions/sequences/seats/checkpoints; index order and durable versions verified");
    }
}
