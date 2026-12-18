using System.Security.Cryptography;
using System.Text.Json;
using Hokmnameh.Api;
using Hokmnameh.Core;
using Npgsql;

internal static class DecisionReportPostgresSmoke
{
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var cfg=new NpgsqlConnectionStringBuilder(cs);
        if(cfg.Database!="hokmnameh_ci"||cfg.Host is not("localhost" or "127.0.0.1"))return;
        var ct=CancellationToken.None;
        await using var db=new NpgsqlConnection(cs);await db.OpenAsync();
        var accounts=Enumerable.Range(0,5).Select(_=>Guid.NewGuid()).ToArray();
        foreach(var a in accounts)Exec(db,"INSERT INTO accounts(id) VALUES(@a)",("a",a));
        var now=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        byte[] fixtureKey=RandomNumberGenerator.GetBytes(32);
        try
        {
            // Rehearsal of an old-compatible persisted stream, not a new actor
            // transaction/chain proof. Complete rule replay uses real, encrypted
            // synthetic E-04 rounds. No user data, key or raw observation logged.
            var key64=Convert.ToBase64String(fixtureKey);
            var expected=new List<ReviewedDecisionV2>();
            using var terminal=DecisionGoldenScenarios.Replay(true,expected,Guid.NewGuid(),now.AddHours(-1));
            using var active=DecisionGoldenScenarios.Replay(false,new(),Guid.NewGuid(),now.AddHours(-1));
            Seed(db,terminal,accounts,fixtureKey,true);Seed(db,active,accounts,fixtureKey,false);
            // Exercise the actual encrypted, complete-replay reaction gate,
            // not a directly inserted terminal reaction-window snapshot.
            var delivery=new TableReactionDelivery(cs,new TableReactionReleasePolicy(
                TableReactionReleasePolicy.Current,true,30,120));
            var reactionAuthority=new PostgresMatchStore(cs,key64,"free");
            assert(!delivery.IsRecentCandidate(active.MatchId,accounts[0])&&
                delivery.OpenFreeResult(active.MatchId,reactionAuthority)==TableReactionResult.Unavailable&&
                delivery.OpenFreeResult(terminal.MatchId,reactionAuthority)==TableReactionResult.Closed,
                "active replay and stale complete replay cannot open a release window");
            var freshId=Guid.NewGuid();
            using var sizing=DecisionGoldenScenarios.Replay(true,new(),freshId,now.AddHours(-1));
            var freshAt=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            using var fresh=DecisionGoldenScenarios.Replay(true,new(),freshId,freshAt.AddSeconds(-sizing.AuditSequence-2));
            Seed(db,fresh,accounts,fixtureKey,true);
            assert(delivery.IsRecentCandidate(fresh.MatchId,accounts[0])&&
                !delivery.IsRecentCandidate(fresh.MatchId,accounts[4]),"recent candidate account and terminal gate");
            var opened=await Task.WhenAll(Task.Run(()=>delivery.OpenFreeResult(fresh.MatchId,reactionAuthority)),
                Task.Run(()=>delivery.OpenFreeResult(fresh.MatchId,reactionAuthority)));
            assert(opened.Count(x=>x==TableReactionResult.Accepted)==1&&opened.Count(x=>x==TableReactionResult.Replay)==1,
                "complete authenticated E04 replay produces exactly one immutable window");
            assert(delivery.Choose(fresh.MatchId,accounts[0],"gg")==TableReactionResult.Accepted&&
                delivery.Choose(fresh.MatchId,accounts[0],"thanks")==TableReactionResult.Conflict&&
                delivery.Read(fresh.MatchId,accounts[4])==null,"real complete replay window allows only original member's immutable choice");
            var hidden=delivery.Read(fresh.MatchId,accounts[1]);
            assert(hidden is {Phase:TableReactionPhase.Choosing,OwnChoice:null,CanChoose:true}&&hidden.Items.Count==0,
                "real complete replay window hides other sends before shared release");
            using(var window=new NpgsqlCommand("""
                SELECT terminal_sequence,terminal_at,release_at,expires_at
                FROM table_reaction_windows_v1 WHERE match_id=@m
                """,db))
            {
                window.Parameters.AddWithValue("m",fresh.MatchId);
                using var row=window.ExecuteReader();
                assert(row.Read()&&row.GetInt64(0)==fresh.AuditSequence&&
                    row.GetFieldValue<DateTimeOffset>(1)==fresh.Events[^1].Timestamp&&
                    row.GetFieldValue<DateTimeOffset>(2)==fresh.Events[^1].Timestamp.AddSeconds(30)&&
                    row.GetFieldValue<DateTimeOffset>(3)==fresh.Events[^1].Timestamp.AddSeconds(150)&&!row.Read(),
                    "exact immutable terminal-based timing, no first-request or click-time release");
            }
            Console.WriteLine("PASS: S09-W03-T02 real encrypted complete E04 replay opens one terminal reaction window, inactive/stale rejected and peer choice hidden");
            var baseline=new DecisionReportStore(cs);
            var baseReplay=new DecisionReportReplay(cs,key64,DecisionReportStore.Model);
            assert(await baseline.FindCandidateAsync(active.MatchId,accounts[0],ct)==null&&
                await baseline.ReadAsync(active.MatchId,accounts[0],ct)==null&&
                await baseline.FindCandidateAsync(terminal.MatchId,accounts[4],ct)==null,"live and nonparticipant report discovery denied");
            var candidate=(await baseline.FindCandidateAsync(terminal.MatchId,accounts[0],ct))??throw new InvalidOperationException("fixture terminal candidate missing");
            assert(candidate.Key.Seat==0&&candidate.Key.FinalSequence==terminal.AuditSequence&&
                await baseReplay.VerifyFinalityAsync(candidate,ct)==DecisionReportAdmission.Accepted&&
                await baseReplay.VerifyFinalityAsync(candidate with {TerminalAt=candidate.TerminalAt.AddSeconds(-1)},ct)==DecisionReportAdmission.Unavailable,
                "actual encrypted finalized replay and exact terminal timestamp checked");
            var authorityStore=new PostgresMatchStore(cs,key64,"free");
            using(var reloaded=authorityStore.LoadDecisionReplay(terminal.MatchId,terminal.AuditSequence,2048))
            {
                var observations=MatchReplay.ObserveFinishedMatch(reloaded,0);
                assert(observations.Count==expected.Count&&observations.Zip(expected).All(pair=>
                    pair.First.ChosenValue==pair.Second.ChosenValue&&pair.First.Observation.BeforeSequence==pair.Second.Observation.BeforeSequence&&
                    pair.First.Observation.Hand.SequenceEqual(pair.Second.Observation.Hand)&&
                    pair.First.Observation.LegalChoices.SequenceEqual(pair.Second.Observation.LegalChoices)&&
                    pair.First.Observation.EarlierRoundPlays.SequenceEqual(pair.Second.Observation.EarlierRoundPlays)),
                    "reload proof yields only exact own pre-decision hand/legal choices and preceding public plays");
            }
            assert(await baseline.EnqueueVerifiedAsync(candidate with {Key=candidate.Key with {Seat=2}},ct)==DecisionReportAdmission.Unavailable,
                "server-resolved seat cannot be changed at enqueue");
            var admit=await Task.WhenAll(baseline.EnqueueVerifiedAsync(candidate,ct),baseline.EnqueueVerifiedAsync(candidate,ct));
            assert(admit.Count(x=>x==DecisionReportAdmission.Accepted)==1&&admit.Count(x=>x==DecisionReportAdmission.Exists)==1,
                "concurrent same report creates one durable job");
            var quality=new DecisionReportStore(cs,DecisionReportStore.QualityModel);
            var coach=new DecisionReportStore(cs,DecisionReportStore.CoachModel);
            assert(await quality.EnqueueVerifiedAsync(candidate,ct)==DecisionReportAdmission.Accepted&&
                await coach.EnqueueVerifiedAsync(candidate,ct)==DecisionReportAdmission.Busy,"per-owner bounded pending queue across models");
            assert((await baseline.ReadAsync(terminal.MatchId,accounts[0],ct))?.Status=="pending"&&
                await baseline.ReadAsync(terminal.MatchId,accounts[1],ct)==null&&await baseline.ReadAsync(terminal.MatchId,accounts[4],ct)==null,
                "private pending report only owner");
            var claims=await Task.WhenAll(baseline.ClaimAsync(ct),baseline.ClaimAsync(ct));
            assert(claims.Count(x=>x.HasValue)==1,"one lease across concurrent worker claims");
            var stale=claims.Single(x=>x.HasValue)!.Value;
            Exec(db,"UPDATE decision_report_jobs_v1 SET lease_until=clock_timestamp()-interval '1 second' WHERE id=@id",("id",stale.Id));
            var lease=(await baseline.ClaimAsync(ct))??throw new InvalidOperationException("reclaim");
            assert(lease.Id==stale.Id&&lease.Token!=stale.Token,"expired lease recovered with different claim token");
            await baseline.FinishAsync(stale,null,ct);
            assert((await baseline.ReadAsync(terminal.MatchId,accounts[0],ct))?.Status=="pending","stale worker cannot finish reclaimed job");
            using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var baselineResult=baseReplay.Evaluate(lease,budget.Token);
            assert(baselineResult is {Outcome:ReviewOutcome.Evaluated,Summaries.Count:>0}&&baselineResult.Summaries.All(x=>x.Quality==null),
                "actual baseline worker evaluates verified terminal replay");
            await baseline.FinishAsync(lease,baselineResult,ct);
            await baseline.FinishAsync(lease,baselineResult,ct);
            var baseView=await baseline.ReadAsync(terminal.MatchId,accounts[0],ct);
            assert(baseView is {Status:"ready",Summaries.Count:>0}&&
                await baseline.ReadAsync(terminal.MatchId,accounts[4],ct)==null,"exact lease persists one private result");
            assert(await coach.EnqueueVerifiedAsync(candidate,ct)==DecisionReportAdmission.Accepted,"completed job releases bounded owner capacity");
            async Task<SeatDecisionReport> RunPaired(DecisionReportStore store,string revision)
            {
                var worker=new DecisionReportReplay(cs,key64,revision);
                var l=(await store.ClaimAsync(ct))??throw new InvalidOperationException("paired lease");
                using var workBudget=new CancellationTokenSource(TimeSpan.FromSeconds(90));
                var result=worker.Evaluate(l,workBudget.Token);
                assert(result is {Outcome:ReviewOutcome.Evaluated,Summaries.Count:>0},"actual paired worker evaluates proof-backed seat");
                await store.FinishAsync(l,result,ct);
                return (await store.ReadAsync(terminal.MatchId,accounts[0],ct))??throw new InvalidOperationException("paired report missing");
            }
            var q=await RunPaired(quality,DecisionReportStore.QualityModel);
            var c=await RunPaired(coach,DecisionReportStore.CoachModel);
            assert(q is {Status:"ready",Summaries.Count:>0}&&c is {Status:"ready",Summaries.Count:>0}&&
                q.Summaries.Count==c.Summaries.Count&&q.Summaries.Select(x=>x.BeforeSequence).SequenceEqual(c.Summaries.Select(x=>x.BeforeSequence)),
                "quality and coach model versions persisted as separate bounded reports");
            static bool Within(DecisionInterval v,double lo,double hi)=>v.Lower>=lo&&v.Upper<=hi&&v.Estimate>=v.Lower&&v.Estimate<=v.Upper;
            foreach(var pair in q.Summaries!.Zip(c.Summaries!))
            {
                var entry=pair.First.Quality??throw new InvalidOperationException("missing quality");
                var coached=pair.Second.Quality??throw new InvalidOperationException("missing coach quality");
                var observed=expected.Single(x=>x.Observation.BeforeSequence==entry.BeforeSequence);
                var options=observed.Observation.LegalChoices.Order().ToArray();
                var best=entry.Options.Single(x=>x.Best);var chosen=entry.Options.Single(x=>x.Chosen);
                assert(entry.Samples==128&&entry.Options.Count==options.Length&&entry.Options.Select(x=>x.Ordinal).SequenceEqual(Enumerable.Range(0,options.Length))&&
                    entry.Options.All(x=>Within(x.WinRate,0,1))&&options[chosen.Ordinal]==observed.ChosenValue&&
                    Within(entry.Headroom,0,1)&&Math.Abs(entry.Headroom.Estimate-(best.WinRate.Estimate-chosen.WinRate.Estimate))<1e-10&&
                    (options.Length!=1||entry.Headroom.Estimate==0),"legal option ordinals, common worlds, paired gap and confidence interval");
                assert(entry.Horizon==(entry.Kind==DecisionKindV1.SelectTrump?DecisionQualityHorizon.Match:DecisionQualityHorizon.Round)&&
                    Within(entry.Sensitivity.HiddenDealVariation,0,.5)&&Within(entry.Sensitivity.OwnContinuationDelta,-1,1)&&
                    Within(entry.Sensitivity.PartnerContinuationDelta,-1,1),"round/match horizon and separate bounded sensitivity measures");
                assert(entry.Coach==null&&coached.Coach is { } advice&&advice.SelectedValue==observed.ChosenValue&&
                    advice.ModelBestValue==options[best.Ordinal]&&entry.Options.SequenceEqual(coached.Options)&&entry.Sensitivity==coached.Sensitivity,
                    "coach adds only two validated own choices without changing deterministic simulation");
            }
            // A controlled fixture explicitly confirms both horizons even if the
            // evaluated seat did not become hakem in every recorded match.
            var syntheticTrump=new ReviewedDecisionV2(new(6,0,7,0,DecisionKindV1.SelectTrump,null,6,6,[0,1,12,14,27],[0,1,2,3],[]),0);
            var tr=DecisionQualityReport.Evaluate(syntheticTrump,ct,includeCoach:true);
            assert(tr is {Horizon:DecisionQualityHorizon.Match,Options.Count:4,Coach.Tip:DecisionCoachTip.ChooseTrump}&&
                tr.Options.All(o=>Within(o.WinRate,0,1)),"four trump candidates use match-win horizon and uncertainty");
            var json=JsonSerializer.Serialize(c,new JsonSerializerOptions(JsonSerializerDefaults.Web));
            using(var doc=JsonDocument.Parse(json))
            {
                var banned=new HashSet<string>(StringComparer.OrdinalIgnoreCase){"hand","hands","opponentHands","seed","nonce","deck","proof","proofs","actualWinner","ownerId","finalScore","earlierRoundPlays","legalChoices"};
                bool safe=Walk(doc.RootElement,banned);
                assert(safe&&json.Length<40000,"private coach allowlisted summary excludes proof, raw observations and outcome");
            }
            Exec(db,"UPDATE accounts SET status='restricted' WHERE id=@a",("a",accounts[0]));
            assert(await coach.ReadAsync(terminal.MatchId,accounts[0],ct)==null,"report disappears when owner restricted");
            Exec(db,"UPDATE accounts SET status='active' WHERE id=@a",("a",accounts[0]));
            Exec(db,"UPDATE decision_report_jobs_v1 SET created_at=clock_timestamp()-interval '2 days',expires_at=clock_timestamp()-interval '1 second' WHERE match_id=@m",("m",terminal.MatchId));
            assert(await coach.ReadAsync(terminal.MatchId,accounts[0],ct)==null,"expired private report unreachable before purge");
            await coach.PruneAsync(ct);
            using var count=new NpgsqlCommand("SELECT count(*) FROM decision_report_jobs_v1 WHERE match_id=@m",db);
            count.Parameters.AddWithValue("m",terminal.MatchId);
            assert((long)count.ExecuteScalar()! == 0,"expired durable jobs and results pruned by cascade");
            Console.WriteLine("PASS: decision report PostgreSQL encrypted synthetic replay, private ACL, lease and retention, quality and coach model versions");
            await DecisionReportHostSmoke.RunAsync(cs,key64,terminal.MatchId,accounts,assert);
        }
        finally{CryptographicOperations.ZeroMemory(fixtureKey);}
    }
    private static bool Walk(JsonElement e,HashSet<string> banned)=>
        e.ValueKind switch
        {JsonValueKind.Object=>e.EnumerateObject().All(p=>!banned.Contains(p.Name)&&Walk(p.Value,banned)),
         JsonValueKind.Array=>e.EnumerateArray().All(x=>Walk(x,banned)),_=>true};
    private static void Seed(NpgsqlConnection db,ReplayBundleV1 bundle,Guid[] accounts,byte[] key,bool finished)
    {
        var start=bundle.Events[0].Timestamp.AddSeconds(-1);var end=bundle.Events[^1].Timestamp;
        Exec(db,"""
            INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at,ended_at,audit_sequence)
            VALUES(@m,@rules,'free',@start,CASE WHEN @finished THEN @end ELSE NULL END,@seq)
            """,("m",bundle.MatchId),("rules",bundle.Ruleset),("start",start),("end",end),("finished",finished),("seq",bundle.AuditSequence));
        for(short s=0;s<4;s++)Exec(db,"INSERT INTO match_participants(match_id,seat,account_id) VALUES(@m,@s,@a)",
            ("m",bundle.MatchId),("s",s),("a",accounts[s]));
        foreach(var e in bundle.Events)
            Exec(db,"""
                INSERT INTO match_events_v1(match_id,sequence,action_id,actor_seat,ruleset_version,happened_at,state_version,kind,public_value)
                VALUES(@m,@seq,@id,@seat,@rules,@at,@seq,@kind,@value)
                """,("m",bundle.MatchId),("seq",e.Sequence),("id",e.ActionId),("seat",(short)e.ActorSeat),("rules",bundle.Ruleset),
                ("at",e.Timestamp),("kind",e.Kind),("value",e.PublicValue??0));
        foreach(var proof in bundle.Rounds)
        {
            byte[] plain=new byte[48],nonce=RandomNumberGenerator.GetBytes(12),cipher=new byte[48],tag=new byte[16];
            try
            {
                proof.Seed.CopyTo(plain,0);proof.Nonce.CopyTo(plain,32);
                using var aes=new AesGcm(key,16);
                aes.Encrypt(nonce,plain,cipher,tag,PostgresMatchStore.AssociatedData(bundle.MatchId,(ulong)proof.Round,proof.Commitment));
                Exec(db,"""
                    INSERT INTO round_proofs_v1(match_id,round_number,shuffle_algorithm_id,commitment_hex,cut_index,encryption_nonce,ciphertext,auth_tag,expires_at)
                    VALUES(@m,@r,@alg,@commit,@cut,@nonce,@cipher,@tag,clock_timestamp()+interval '1 day')
                    """,("m",bundle.MatchId),("r",proof.Round),("alg",proof.Algorithm),("commit",proof.Commitment),("cut",(short)proof.Cut),("nonce",nonce),("cipher",cipher),("tag",tag));
            }
            finally{CryptographicOperations.ZeroMemory(plain);}
        }
        Exec(db,"""
            INSERT INTO match_room_checkpoints_v1(match_id,state_version,invite_code,game_mode,requires_cut,seat0,seat1,seat2,seat3,turn_deadline)
            VALUES(@m,@seq,@invite,'free',false,@a,@b,@c,@d,clock_timestamp())
            """,("m",bundle.MatchId),("seq",bundle.AuditSequence),("invite",bundle.MatchId.ToString("N")[..8]),
            ("a",accounts[0]),("b",accounts[1]),("c",accounts[2]),("d",accounts[3]));
    }
    private static void Exec(NpgsqlConnection db,string sql,params (string Key,object Value)[] args)
    {using var cmd=new NpgsqlCommand(sql,db);foreach(var (key,value) in args)cmd.Parameters.AddWithValue(key,value);cmd.ExecuteNonQuery();}
}
