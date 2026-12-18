using System.Security.Cryptography;
using System.Text.Json;
using Hokmnameh.Api;
using Hokmnameh.Core;
using Npgsql;

internal static class PhaseRecoveryPostgresSmoke
{
    private enum Interrupt { None, Before, Inside, After }
    private sealed class InjectedLoss : Exception { }
    // Test-only storage adapter, never used by production. For Inside, an
    // intentionally invalid duplicate action on the second event aborts the
    // actual PostgreSQL transaction after the first SQL append.
    private sealed class InterruptingStore(PostgresMatchStore durable, Interrupt interrupt)
        : IMatchEventStore, IMatchTransitionStore
    {
        public void Append(Guid id, CommandV1 cmd, int? value, E04Round? proof, RoundOutcomeV1? outcome)
            => durable.Append(id,cmd,value,proof,outcome);
        public void SaveCheckpoint(RoomCheckpointV1 checkpoint)=>durable.SaveCheckpoint(checkpoint);
        public void SaveCheckpoint(RoomCheckpointV1 checkpoint,E04Round? pending)=>durable.SaveCheckpoint(checkpoint,pending);
        public void AppendTransition(Guid id,IReadOnlyList<TransitionEventV1> events,RoomCheckpointV1 checkpoint,E04Round? pending=null)
        {
            if(interrupt==Interrupt.Before)throw new InjectedLoss();
            if(interrupt==Interrupt.Inside)
            {
                if(events.Count<2)throw new InvalidOperationException("multi-event fault requires batch");
                var broken=events.ToArray();
                broken[1]=broken[1] with {Command=broken[1].Command with {ActionId=broken[0].Command.ActionId}};
                try{durable.AppendTransition(id,broken,checkpoint,pending);}
                catch(PostgresException e) when(e.SqlState=="23505"){throw new InjectedLoss();}
                throw new InvalidOperationException("injected uniqueness violation unexpectedly committed");
            }
            durable.AppendTransition(id,events,checkpoint,pending);
            if(interrupt==Interrupt.After)throw new InjectedLoss();
        }
    }

    internal static void Run(string database,Action<bool,string> assert)
    {
        var parsed=new NpgsqlConnectionStringBuilder(database);
        if(parsed.Database!="hokmnameh_ci"||parsed.Host is not ("localhost" or "127.0.0.1"))
            throw new InvalidOperationException("Phase fixture requires isolated loopback CI database");
        byte[] key=RandomNumberGenerator.GetBytes(32);
        try
        {
            using var db=new NpgsqlConnection(database);db.Open();
            var accounts=Enumerable.Range(0,4).Select(_=>Guid.NewGuid()).ToArray();
            foreach(var a in accounts)
            {
                using var cmd=new NpgsqlCommand("INSERT INTO accounts(id) VALUES(@a)",db);
                cmd.Parameters.AddWithValue("a",a);cmd.ExecuteNonQuery();
            }
            void Test(bool fallback)
            {
                var id=Guid.NewGuid();
                var clock=new ManualTimeProvider(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
                PostgresMatchStore Store()=>new(database,Convert.ToBase64String(key),"free");
                var room=new GameRoom(id,id.ToString("N")[..8].ToUpperInvariant(),"free",accounts[0],30,
                    ClassicRules.ImmutableId,clock,Store(),requireCut:true);
                for(int i=1;i<4;i++)room.Join(accounts[i]);

                GameRoom Recover(Interrupt interrupt=Interrupt.None)
                {
                    var store=Store();
                    var loaded=store.LoadRecovery(id)??throw new InvalidOperationException("missing recovery");
                    using var bundle=loaded.Bundle;
                    return GameRoom.RestoreConsistent(loaded.Checkpoint,bundle,new InterruptingStore(store,interrupt),30,loaded.Pending,clock);
                }
                (long version,string commitment,int cut,DateTimeOffset deadline) ReadPending()
                {
                    var loaded=Store().LoadRecovery(id)??throw new InvalidOperationException("missing pending");
                    using var bundle=loaded.Bundle;using var pending=loaded.Pending??throw new InvalidOperationException("pending proof absent");
                    return (loaded.Checkpoint.StateVersion,pending.CommitmentHex,pending.CutIndex,loaded.Checkpoint.TurnDeadline);
                }
                // S02-W08-T01: test the real persisted envelopes, not only AES
                // against a standalone buffer. Every write below is scoped to
                // the disposable fixture's newly created match.
                void RefusesRecovery(PostgresMatchStore candidate,string label)
                {
                    bool refused=false;
                    try
                    {
                        var found=candidate.LoadRecovery(id);
                        if(found is {} value){value.Pending?.Dispose();value.Bundle.Dispose();}
                    }
                    catch(CryptographicException){refused=true;}
                    assert(refused,label);
                }
                void CheckSealedEnvelope(bool isPending)
                {
                    var loaded=Store().LoadRecovery(id)??throw new InvalidOperationException("missing sealed fixture");
                    using var bundle=loaded.Bundle;
                    using var pending=loaded.Pending;
                    var seed=isPending?pending!.Seed:bundle.Rounds.Single().Seed;
                    var rawNonce=isPending?pending!.Nonce:bundle.Rounds.Single().Nonce;
                    var sql=isPending
                        ?"SELECT pending_nonce,pending_ciphertext,pending_tag FROM match_room_checkpoints_v1 WHERE match_id=@m"
                        :"SELECT encryption_nonce,ciphertext,auth_tag FROM round_proofs_v1 WHERE match_id=@m AND round_number=1";
                    using(var q=new NpgsqlCommand(sql,db))
                    {
                        q.Parameters.AddWithValue("m",id);
                        using var row=q.ExecuteReader();
                        assert(row.Read(),"sealed fixture row exists");
                        var nonce=row.GetFieldValue<byte[]>(0);var cipher=row.GetFieldValue<byte[]>(1);var tag=row.GetFieldValue<byte[]>(2);
                        assert(nonce.Length==12&&cipher.Length==48&&tag.Length==16&&
                            cipher.AsSpan().IndexOf(seed)<0&&cipher.AsSpan().IndexOf(rawNonce)<0,
                            "persisted envelope is bounded and contains no raw seed or shuffle nonce");
                    }
                    var wrongKey=(byte[])key.Clone();wrongKey[0]^=1;
                    try{RefusesRecovery(new PostgresMatchStore(database,Convert.ToBase64String(wrongKey),"free"),
                        "actual sealed recovery rejects a different audit key");}
                    finally{CryptographicOperations.ZeroMemory(wrongKey);}
                    // Flip one authentication-tag bit twice; restore even on assertion failure.
                    var flip=isPending
                        ?"UPDATE match_room_checkpoints_v1 SET pending_tag=set_byte(pending_tag,0,get_byte(pending_tag,0) # 1) WHERE match_id=@m"
                        :"UPDATE round_proofs_v1 SET auth_tag=set_byte(auth_tag,0,get_byte(auth_tag,0) # 1) WHERE match_id=@m AND round_number=1";
                    void Flip()
                    {
                        using var q=new NpgsqlCommand(flip,db);q.Parameters.AddWithValue("m",id);
                        assert(q.ExecuteNonQuery()==1,"tamper confined to one synthetic row");
                    }
                    Flip();
                    try{RefusesRecovery(Store(),"actual sealed recovery rejects modified authentication tag");}
                    finally{Flip();}
                    var restored=Store().LoadRecovery(id)??throw new InvalidOperationException("restored fixture missing");
                    using var restoredBundle=restored.Bundle;using var restoredPending=restored.Pending;
                    assert(isPending?restoredPending!=null:restoredBundle.Rounds.Count==1,
                        "original encrypted row remains recoverable after negative test");
                }
                using(var schema=new NpgsqlCommand("""
                    SELECT NOT EXISTS(SELECT 1 FROM information_schema.columns
                     WHERE table_schema='public' AND table_name IN
                       ('round_proofs_v1','match_room_checkpoints_v1','match_events_v1')
                       AND lower(column_name) ~ '(^|_)(seed|deck|hand)(_|$)')
                    """,db))
                    assert(schema.ExecuteScalar() is true,"round store and event schema contain no plaintext seed, deck or hand columns");
                CheckSealedEnvelope(true);
                var initial=ReadPending();
                var chosen=fallback?initial.cut:17;
                var cutAction=new CutCardRequest(chosen,Guid.NewGuid(),0);
                var expected=new HokmGame(id);
                var start=Store().LoadRecovery(id)!.Value;
                using(var bundle=start.Bundle)
                using(var pending=start.Pending!)
                using(var prepared=E04Shuffle.Create(id,pending.RoundNumber,ClassicRules.ImmutableId,pending.Seed,pending.Nonce,chosen))
                    expected.StartRound(0,prepared);
                room.DisconnectActorSockets();
                room=Recover();
                assert(ReadPending()==initial,"sealed pending CUT recovery retains commitment, deterministic cut and deadline");
                using(var pendingView=JsonDocument.Parse(JsonSerializer.Serialize(room.State(accounts[3]),JsonOptions.Default)))
                    assert(pendingView.RootElement.GetProperty("game").ValueKind==JsonValueKind.Null,"recovered pending CUT exposes no hand");
                if(fallback)clock.Advance(TimeSpan.FromSeconds(8));
                void Cut(GameRoom target)
                {
                    if(fallback){if(!target.Tick())throw new InvalidOperationException("expected cut timeout");}
                    else target.Cut(accounts[3],cutAction);
                }
                void Loss(Interrupt point,Action<GameRoom> command)
                {
                    room.DisconnectActorSockets();room=Recover(point);
                    bool interrupted=false;
                    try{command(room);}catch(InjectedLoss){interrupted=true;}
                    assert(interrupted,"injected authority interruption observed");
                    bool quarantined=false;
                    try{_ = room.State(accounts[0]);}catch(InvalidOperationException){quarantined=true;}
                    assert(quarantined,"failed authority is fail-stopped");
                    room.DisconnectActorSockets();room=Recover();
                }
                void Check(long version,string[] kinds)
                {
                    var loaded=Store().LoadRecovery(id)??throw new InvalidOperationException("missing checkpoint");
                    using var bundle=loaded.Bundle;using var pending=loaded.Pending;
                    var replay=MatchReplay.Rebuild(bundle);
                    assert(loaded.Checkpoint.StateVersion==version&&bundle.AuditSequence==version&&
                        bundle.Events.Select(e=>e.Sequence).SequenceEqual(Enumerable.Range(1,(int)version).Select(x=>(long)x))&&
                        bundle.Events.Select(e=>e.Kind).SequenceEqual(kinds)&&
                        bundle.Events.Select(e=>e.ActionId).Distinct().Count()==version&&
                        bundle.Rounds.Count==1&&bundle.Rounds[0].Commitment==initial.commitment&&bundle.Rounds[0].Cut==chosen&&pending==null,
                        "checkpoint, event order, single proof and unchanged commitment/cut agree");
                    assert(MatchReplay.VerifyAudit(bundle).Verified,"durable recovered transcript passes proof verification");
                    for(int seat=0;seat<4;seat++)
                    {
                        var own=expected.Snapshot(seat);var reloaded=replay.Game.Snapshot(seat);
                        using var view=JsonDocument.Parse(JsonSerializer.Serialize(room.State(accounts[seat]),JsonOptions.Default));
                        var game=view.RootElement.GetProperty("game");
                        var cards=game.GetProperty("hand").EnumerateArray().Select(x=>x.GetInt32());
                        assert(own.hand.SequenceEqual(reloaded.hand)&&own.hand.SequenceEqual(cards)&&
                            own.dealCursor==game.GetProperty("dealCursor").GetInt32()&&
                            own.turn==game.GetProperty("turn").GetInt32()&&own.trump==game.GetProperty("trump").GetInt32()&&
                            view.RootElement.GetProperty("stateVersion").GetInt64()==version,"each seat retains exact own hand, cursor, turn and trump across reload");
                    }
                }

                Loss(Interrupt.Before,Cut);
                assert(ReadPending()==initial,"CUT before commit has no event or new seed");
                Loss(Interrupt.Inside,Cut);
                assert(ReadPending()==initial,"CUT partial SQL insertion rolled back with sealed proof intact");
                Loss(Interrupt.After,Cut);
                string[] cutKinds=[fallback?"cut-fallback":"cut-selected","round-started","deal-initial"];
                Check(3,cutKinds);
                CheckSealedEnvelope(false);
                using(var actual=Store().LoadReplay(id))
                {
                    var proof=actual.Rounds.Single();
                    AuditReplayVerificationV1 Tamper(bool seed)
                    {
                        var modified=(byte[])proof.Seed.Clone();
                        if(seed)modified[0]^=1;
                        using var bad=new ReplayBundleV1(id,actual.Ruleset,actual.AuditSequence,actual.Events,
                            [new ReplayRoundSecretV1(proof.Round,modified,(byte[])proof.Nonce.Clone(),proof.Commitment,
                                seed?proof.Cut:proof.Cut==51?1:proof.Cut+1,proof.Algorithm)]);
                        return MatchReplay.VerifyAudit(bad);
                    }
                    var seedFailure=Tamper(true);var cutFailure=Tamper(false);
                    assert(!seedFailure.Verified&&seedFailure.Failure==AuditReplayFailureV1.CommitmentMismatch&&seedFailure.Sequence==2&&
                        !cutFailure.Verified&&cutFailure.Failure==AuditReplayFailureV1.RecordedCutMismatch&&cutFailure.Sequence==2,
                        "S02-W08-T04 redacted audit identifies seed and cut tamper at proof event");
                    using var json=JsonDocument.Parse(JsonSerializer.Serialize(seedFailure,JsonOptions.Default));
                    assert(json.RootElement.EnumerateObject().All(p=>new[]{"verified","failure","sequence","round","closedRounds","allRoundsClosed"}.Contains(p.Name)),
                        "audit failure report exposes only approved metadata");
                }
                if(!fallback)assert(room.Cut(accounts[3],cutAction).Replayed,"lost CUT reply replays original receipt");
                else assert(!room.Tick(),"committed CUT timeout is not applied twice");

                var suit=fallback?HokmBot.PickTrump(expected.Snapshot(0)):2;
                var trump=new VersionedTrumpRequest(suit,Guid.NewGuid(),3);
                if(fallback)clock.Advance(TimeSpan.FromSeconds(20));
                void Trump(GameRoom target)
                {
                    if(fallback){if(!target.Tick())throw new InvalidOperationException("expected trump timeout");}
                    else target.ChooseTrump(accounts[0],trump);
                }
                Loss(Interrupt.Before,Trump);Check(3,cutKinds);
                Loss(Interrupt.Inside,Trump);Check(3,cutKinds);
                Loss(Interrupt.After,Trump);
                expected.SelectTrump(0,suit);expected.AdvanceDeal();expected.AdvanceDeal();
                var dealKinds=cutKinds.Concat(new[]{fallback?"trump-staged-fallback":"trump-staged","deal-second","deal-final"}).ToArray();
                Check(6,dealKinds);
                assert(Enumerable.Range(0,4).SelectMany(i=>expected.Snapshot(i).hand).Distinct().Count()==52,
                    "all 52 cards conserved after staged HOKM/DEAL recovery");
                if(!fallback)
                    assert(room.ChooseTrump(accounts[0],trump).Replayed,"lost HOKM reply replays original receipt");
                else assert(!room.Tick(),"committed HOKM timeout is not applied twice");

                clock.Advance(TimeSpan.FromSeconds(30));
                var seatOnTurn=expected.Turn;var auto=HokmBot.ChooseCard(expected,seatOnTurn,HokmBot.Intermediate);
                void Timeout(GameRoom target){if(!target.Tick())throw new InvalidOperationException("expected play timeout");}
                Loss(Interrupt.Before,Timeout);Check(6,dealKinds);
                Loss(Interrupt.After,Timeout);expected.Play(seatOnTurn,auto);
                Check(7,dealKinds.Concat(new[]{"card-auto-played"}).ToArray());
                assert(!room.Tick(),"committed timeout is not applied again at same clock");
                room.DisconnectActorSockets();
            }
            Test(false);Test(true);
            Console.WriteLine("PASS: S02-W08-T01 real pending and durable AES-GCM envelopes, wrong-key and tag-tamper rejection; no raw seed/deck/hand columns");
            Console.WriteLine("PASS: S04-W04-T04 durable CUT HOKM DEAL Timeout precommit/partial SQL/postcommit interruption; fixed deck, exact hands and ordered events");
        }
        finally{CryptographicOperations.ZeroMemory(key);}
    }
}
