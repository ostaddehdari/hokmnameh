using Npgsql;
namespace Hokmnameh.Api;

internal enum RoyalVictoryDecision { Recorded, Replay, Incomplete, NotEligible, Conflict }
internal sealed record RoyalVictoryView(long Count);

// Internal, reviewed ranked-win history. No balance, transfer, spend or cosmetic
// entitlement; no API/DI activation. Exact approved set, not today's catalog.
internal sealed class PostgresRoyalVictoryLedger(string connectionString)
{
    private static readonly string[] Required=["CROWN_GOLD_01","SEA","DESERT","FOREST"];
    internal RoyalPublicationDecision PublishPolicy(string revision,Guid approval,DateTimeOffset approvedAt,IReadOnlyList<RoyalContentRevision> members)
    {
        if(!SponsoredSkinSnapshot.ValidSkinId(revision)||approval==Guid.Empty||approvedAt==default||approvedAt.Offset!=TimeSpan.Zero||
            approvedAt.Ticks%10!=0||approvedAt>DateTimeOffset.UtcNow||members.Count!=4||
            !members.Select(x=>x.Id).Order(StringComparer.Ordinal).SequenceEqual(Required.Order(StringComparer.Ordinal))||
            members.Any(x=>!SponsoredSkinSnapshot.ValidSkinId(x.Revision)))return RoyalPublicationDecision.Conflict;
        using var c=Open();using var tx=c.BeginTransaction();
        using(var l=Cmd(c,tx,"SELECT pg_advisory_xact_lock(42008,9)"))l.ExecuteNonQuery();
        using(var old=Cmd(c,tx,"SELECT approval_id,approved_at FROM royal_victory_policies_v1 WHERE revision=@r",("r",revision)))
        {using var row=old.ExecuteReader();if(row.Read()){
            if(row.GetGuid(0)!=approval||row.GetFieldValue<DateTimeOffset>(1)!=approvedAt)return RoyalPublicationDecision.Conflict;
            row.Close();
            return Members(c,tx,revision).SequenceEqual(members.OrderBy(x=>x.Id,StringComparer.Ordinal))
                ?RoyalPublicationDecision.ExactReplay:RoyalPublicationDecision.Conflict;
        }}
        foreach(var member in members)
        {using var check=Cmd(c,tx,"SELECT EXISTS(SELECT 1 FROM royal_collection_registry_v1 WHERE collection_id=@id AND revision=@r)",("id",member.Id),("r",member.Revision));
            if(check.ExecuteScalar() is not true)return RoyalPublicationDecision.Conflict;}
        using(var ins=Cmd(c,tx,"INSERT INTO royal_victory_policies_v1(revision,approval_id,approved_at) VALUES(@r,@a,@at) ON CONFLICT DO NOTHING",
            ("r",revision),("a",approval),("at",approvedAt)))if(ins.ExecuteNonQuery()!=1)return RoyalPublicationDecision.Conflict;
        foreach(var member in members)
        {using var ins=Cmd(c,tx,"INSERT INTO royal_victory_policy_collections_v1(policy_revision,collection_id,collection_revision) VALUES(@r,@id,@v)",
            ("r",revision),("id",member.Id),("v",member.Revision));if(ins.ExecuteNonQuery()!=1)return RoyalPublicationDecision.Conflict;}
        tx.Commit();return RoyalPublicationDecision.InsertRevision;
    }

    internal RoyalVictoryDecision Record(Guid account,RoyalAdjudicatedMatch match,string participationPolicy,RoyalAwardReviewReceipt? receipt,string policy)
    {
        using var c=Open();using var tx=c.BeginTransaction();
        var result=RecordInTransaction(c,tx,account,match,participationPolicy,receipt,policy,false);
        if(result==RoyalVictoryDecision.Recorded)tx.Commit();
        return result;
    }

    internal static bool PolicyPublished(NpgsqlConnection c,NpgsqlTransaction tx,string policy,DateTimeOffset startedAt)
    {
        using var cmd=Cmd(c,tx,"SELECT EXISTS(SELECT 1 FROM royal_victory_policies_v1 WHERE revision=@r AND approved_at<=@at)",("r",policy),("at",startedAt));
        return cmd.ExecuteScalar() is true&&Members(c,tx,policy).Select(x=>x.Id).Order(StringComparer.Ordinal).SequenceEqual(Required.Order(StringComparer.Ordinal));
    }

    internal static RoyalVictoryDecision RecordInTransaction(NpgsqlConnection c,NpgsqlTransaction tx,Guid account,
        RoyalAdjudicatedMatch match,string participationPolicy,RoyalAwardReviewReceipt? receipt,string policy,bool coordinated)
    {
        // NoFocus is returned only after all ranked final-win and participation eligibility checks pass.
        if(RoyalLegacyAwards.Plan(account,match,null,null,[],null).Status!=RoyalAwardStatus.NoFocus||
            RoyalAwardReviewGate.Evaluate(account,match,participationPolicy,receipt)!=RoyalReviewGateStatus.Clear)
            return RoyalVictoryDecision.NotEligible;
        using(var lockMatch=Cmd(c,tx,"SELECT id FROM recorded_matches WHERE id=@m FOR UPDATE",("m",match.MatchId)))
            if(lockMatch.ExecuteScalar() is not Guid)return RoyalVictoryDecision.Conflict;
        using(var lockAccount=Cmd(c,tx,"SELECT id FROM accounts WHERE id=@a AND status='active' FOR UPDATE",("a",account)))
            if(lockAccount.ExecuteScalar() is not Guid)return RoyalVictoryDecision.Conflict;
        if(!RankedTerminalProducer.MatchesResult(c,tx,match,bot:false)||!RoyalAwardLedger.MatchesRecordedRoster(c,tx,match)||!PolicyPublished(c,tx,policy,match.StartedAt))return RoyalVictoryDecision.Conflict;
        if(!coordinated)
        {
            using var settled=Cmd(c,tx,"SELECT EXISTS(SELECT 1 FROM ranked_settlement_batches_v1 WHERE match_id=@m)",("m",match.MatchId));
            if(settled.ExecuteScalar() is true)return RoyalVictoryDecision.Conflict;
        }
        using(var prior=Cmd(c,tx,"SELECT result_id,policy_revision FROM royal_victory_records_v1 WHERE match_id=@m AND account_id=@a",("m",match.MatchId),("a",account)))
        {using var row=prior.ExecuteReader();if(row.Read())return row.GetGuid(0)==match.ResultId&&row.GetString(1)==policy?
            RoyalVictoryDecision.Replay:RoyalVictoryDecision.Conflict;}
        using(var collision=Cmd(c,tx,"""
            SELECT EXISTS(SELECT 1 FROM royal_piece_awards_v1 WHERE match_id=@m AND account_id=@a)
             OR EXISTS(SELECT 1 FROM royal_award_results_v1 WHERE match_id=@m AND result_id<>@result)
             OR EXISTS(SELECT 1 FROM royal_victory_records_v1 WHERE match_id=@m AND result_id<>@result)
            """,("m",match.MatchId),("a",account),("result",match.ResultId)))
            if(collision.ExecuteScalar() is true)return RoyalVictoryDecision.Conflict;
        using(var snapshot=Cmd(c,tx,"SELECT count(*)=4 FROM royal_match_focus_v1 WHERE match_id=@m",("m",match.MatchId)))
            if(snapshot.ExecuteScalar() is not true)return RoyalVictoryDecision.Conflict;
        var members=Members(c,tx,policy);
        if(members.Length!=4||!members.Select(x=>x.Id).Order(StringComparer.Ordinal).SequenceEqual(Required.Order(StringComparer.Ordinal)))
            return RoyalVictoryDecision.Conflict;
        foreach(var member in members)
        {
            string[] pieces;
            using(var read=Cmd(c,tx,"""
                SELECT r.pieces,a.lifecycle_status FROM royal_collection_registry_v1 r JOIN royal_content_availability_v1 a ON (r.collection_id,r.revision)=(a.collection_id,a.collection_revision)
                WHERE r.collection_id=@id AND r.revision=@v FOR SHARE OF a
                """,("id",member.Id),("v",member.Revision)))
            {using var row=read.ExecuteReader();if(!row.Read()||row.GetInt16(1)!=(short)RoyalContentStatus.Active)return RoyalVictoryDecision.Incomplete;pieces=row.GetFieldValue<string[]>(0);}
            var owned=RoyalAwardLedger.ReadActivePieces(c,tx,account,member.Id,member.Revision);
            if(!owned.Order(StringComparer.Ordinal).SequenceEqual(pieces.Order(StringComparer.Ordinal)))return RoyalVictoryDecision.Incomplete;
        }
        using(var add=Cmd(c,tx,"INSERT INTO royal_victory_records_v1(match_id,account_id,result_id,policy_revision) VALUES(@m,@a,@result,@p)",
            ("m",match.MatchId),("a",account),("result",match.ResultId),("p",policy)))
            if(add.ExecuteNonQuery()!=1)return RoyalVictoryDecision.Conflict;
        return RoyalVictoryDecision.Recorded;
    }

    internal RoyalVictoryView ReadAuthorized(Guid account)
    {
        using var c=Open();using var cmd=new NpgsqlCommand("SELECT count(*) FROM royal_victory_records_v1 WHERE account_id=@a",c);
        cmd.Parameters.AddWithValue("a",account);return new((long)cmd.ExecuteScalar()!);
    }

    private static RoyalContentRevision[] Members(NpgsqlConnection c,NpgsqlTransaction tx,string policy)
    {
        using var read=Cmd(c,tx,"SELECT collection_id,collection_revision FROM royal_victory_policy_collections_v1 WHERE policy_revision=@r",("r",policy));
        using var row=read.ExecuteReader();var list=new List<RoyalContentRevision>();while(row.Read())list.Add(new(row.GetString(0),row.GetString(1)));
        return list.OrderBy(x=>x.Id,StringComparer.Ordinal).ToArray();
    }
    private NpgsqlConnection Open(){var c=new NpgsqlConnection(connectionString);c.Open();return c;}
    private static NpgsqlCommand Cmd(NpgsqlConnection c,NpgsqlTransaction tx,string sql,params (string Name,object Value)[] args)
    {var cmd=new NpgsqlCommand(sql,c,tx);foreach(var a in args)cmd.Parameters.AddWithValue(a.Name,a.Value);return cmd;}
}
