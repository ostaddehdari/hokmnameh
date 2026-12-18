using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Hokmnameh.Api;
internal sealed record RoyalParticipationPolicy(string Version,int MinimumBasisPoints,Guid ApprovalId,DateTimeOffset ApprovedAt);
internal sealed record RoyalParticipationSeat(Guid AccountId,int HumanActions,int EligibleActions,bool DeliberateLeave);
internal sealed record RoyalParticipationProof(Guid MatchId,Guid ResultId,Guid EvidenceId,string PolicyVersion,long AuditSequence,string AuditChecksum,RoyalParticipationSeat[] Seats);
internal interface IRoyalParticipationAuthority
{
    Task<bool> VerifyPolicyAsync(RoyalParticipationPolicy policy,CancellationToken ct);
    // Must verify complete authoritative human/eligible opportunities, explicit
    // leave and terminal audit. Actor seat alone cannot establish human play.
    Task<bool> VerifyProofAsync(RoyalParticipationProof proof,CancellationToken ct);
}
internal sealed class RoyalParticipationStore(string cs,IRoyalParticipationAuthority authority)
{
    internal static bool Qualifies(RoyalParticipationSeat s,int bps)=>bps is >=1 and <=10000&&
        s.EligibleActions is >0 and <=1000000&&s.HumanActions>=0&&s.HumanActions<=s.EligibleActions&&
        !s.DeliberateLeave&&(long)s.HumanActions*10000>=(long)s.EligibleActions*bps;
    private static bool Valid(string s)=>!string.IsNullOrWhiteSpace(s)&&s.Length<=128;
    private static bool Valid(RoyalParticipationProof p)=>p.MatchId!=Guid.Empty&&p.ResultId!=Guid.Empty&&p.EvidenceId!=Guid.Empty&&
        Valid(p.PolicyVersion)&&p.AuditSequence>0&&Valid(p.AuditChecksum)&&p.Seats is {Length:4}&&
        p.Seats.All(s=>s!=null&&s.AccountId!=Guid.Empty&&s.EligibleActions is >0 and <=1000000&&s.HumanActions>=0&&s.HumanActions<=s.EligibleActions)&&
        p.Seats.Select(x=>x.AccountId).Distinct().Count()==4;
    internal async Task<RoyalPublicationDecision> PublishAsync(RoyalParticipationPolicy p,CancellationToken ct=default)
    {
        if(!Valid(p.Version)||p.MinimumBasisPoints is <1 or >10000||p.ApprovalId==Guid.Empty||p.ApprovedAt.Offset!=TimeSpan.Zero||
            p.ApprovedAt.Ticks%10!=0||p.ApprovedAt>DateTimeOffset.UtcNow||!await authority.VerifyPolicyAsync(p,ct))return RoyalPublicationDecision.Conflict;
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync(ct);await using var tx=await c.BeginTransactionAsync(ct);
        await using var add=new NpgsqlCommand("""
            INSERT INTO royal_participation_policies_v1(version,minimum_basis_points,approval_id,approved_at)
            VALUES(@v,@b,@id,@at) ON CONFLICT DO NOTHING
            """,c,tx);Bind(add);
        if(await add.ExecuteNonQueryAsync(ct)==1){await tx.CommitAsync(ct);return RoyalPublicationDecision.InsertRevision;}
        await using var prior=new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM royal_participation_policies_v1 WHERE version=@v AND minimum_basis_points=@b
                AND approval_id=@id AND approved_at=@at)
            """,c,tx);Bind(prior);
        return await prior.ExecuteScalarAsync(ct) is true?RoyalPublicationDecision.ExactReplay:RoyalPublicationDecision.Conflict;
        void Bind(NpgsqlCommand cmd){cmd.Parameters.AddWithValue("v",p.Version);cmd.Parameters.AddWithValue("b",p.MinimumBasisPoints);
            cmd.Parameters.AddWithValue("id",p.ApprovalId);cmd.Parameters.AddWithValue("at",p.ApprovedAt);}
    }
    internal async Task<RoyalPublicationDecision> RecordAsync(RoyalParticipationProof p,CancellationToken ct=default)
    {
        if(!Valid(p)||!await authority.VerifyProofAsync(p,ct))return RoyalPublicationDecision.Conflict;
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync(ct);await using var tx=await c.BeginTransactionAsync(ct);
        var decision=await RecordVerifiedInTransactionAsync(c,tx,p,ct);
        if(decision==RoyalPublicationDecision.InsertRevision)await tx.CommitAsync(ct);
        return decision;
    }
    // Only the trusted replay producer, after verified terminal provenance and explicit final approval, may call this adapter.
    internal static async Task<RoyalPublicationDecision> RecordVerifiedInTransactionAsync(NpgsqlConnection c,NpgsqlTransaction tx,RoyalParticipationProof p,CancellationToken ct)
    {
        if(!Valid(p))return RoyalPublicationDecision.Conflict;
        p=p with{Seats=p.Seats.OrderBy(x=>x.AccountId).ToArray()};
        string json=JsonSerializer.Serialize(p);var hash=SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json));
        await using(var guard=new NpgsqlCommand("""
            SELECT m.id FROM recorded_matches m JOIN royal_participation_policies_v1 v ON v.version=@policy AND v.approved_at<=m.started_at
            WHERE m.id=@m AND m.game_mode='ranked' AND m.ended_at IS NOT NULL AND m.audit_sequence=@seq AND m.audit_checksum=@checksum
              AND (SELECT count(*) FROM match_participants WHERE match_id=m.id)=4
              AND (SELECT count(DISTINCT account_id) FROM match_participants WHERE match_id=m.id AND account_id=ANY(@accounts))=4
            FOR UPDATE OF m
            """,c,tx))
        {
            guard.Parameters.AddWithValue("policy",p.PolicyVersion);guard.Parameters.AddWithValue("m",p.MatchId);
            guard.Parameters.AddWithValue("seq",p.AuditSequence);guard.Parameters.AddWithValue("checksum",p.AuditChecksum);
            guard.Parameters.AddWithValue("accounts",p.Seats.Select(x=>x.AccountId).ToArray());
            if(await guard.ExecuteScalarAsync(ct)==null)return RoyalPublicationDecision.Conflict;
        }
        await using(var add=new NpgsqlCommand("""
            INSERT INTO royal_participation_receipts_v1(match_id,result_id,evidence_id,policy_version,audit_sequence,audit_checksum,body,body_sha256)
            VALUES(@m,@r,@e,@v,@seq,@checksum,@body,@hash) ON CONFLICT DO NOTHING
            """,c,tx))
        {
            add.Parameters.AddWithValue("m",p.MatchId);add.Parameters.AddWithValue("r",p.ResultId);add.Parameters.AddWithValue("e",p.EvidenceId);
            add.Parameters.AddWithValue("v",p.PolicyVersion);add.Parameters.AddWithValue("seq",p.AuditSequence);
            add.Parameters.AddWithValue("checksum",p.AuditChecksum);add.Parameters.Add("body",NpgsqlDbType.Jsonb).Value=json;add.Parameters.AddWithValue("hash",hash);
            if(await add.ExecuteNonQueryAsync(ct)==1)return RoyalPublicationDecision.InsertRevision;
        }
        await using var prior=new NpgsqlCommand("SELECT body_sha256 FROM royal_participation_receipts_v1 WHERE match_id=@m",c,tx);
        prior.Parameters.AddWithValue("m",p.MatchId);
        return await prior.ExecuteScalarAsync(ct) is byte[] old&&CryptographicOperations.FixedTimeEquals(old,hash)?
            RoyalPublicationDecision.ExactReplay:RoyalPublicationDecision.Conflict;
    }
    internal static async Task<bool> MatchesAsync(NpgsqlConnection c,NpgsqlTransaction tx,RoyalAdjudicatedMatch result,string policy,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand("""
            SELECT p.body::text,v.minimum_basis_points,p.body_sha256 FROM royal_participation_receipts_v1 p
            JOIN royal_participation_policies_v1 v ON v.version=p.policy_version
            JOIN recorded_matches m ON m.id=p.match_id AND m.audit_sequence=p.audit_sequence AND m.audit_checksum=p.audit_checksum
            WHERE p.match_id=@m AND p.result_id=@r AND p.policy_version=@v AND v.approved_at<=m.started_at
            """,c,tx);
        cmd.Parameters.AddWithValue("m",result.MatchId);cmd.Parameters.AddWithValue("r",result.ResultId);cmd.Parameters.AddWithValue("v",policy);
        await using var row=await cmd.ExecuteReaderAsync(ct);if(!await row.ReadAsync(ct))return false;
        var proof=JsonSerializer.Deserialize<RoyalParticipationProof>(row.GetString(0));if(proof==null||!Valid(proof)||proof.MatchId!=result.MatchId||
            proof.ResultId!=result.ResultId||proof.PolicyVersion!=policy)return false;
        var digest=SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(proof));
        if(!CryptographicOperations.FixedTimeEquals(digest,row.GetFieldValue<byte[]>(2)))return false;
        int bps=row.GetInt32(1);
        return result.Seats.All(s=>proof.Seats.SingleOrDefault(x=>x.AccountId==s.AccountId) is { } fact&&
            fact.DeliberateLeave==s.DeliberateLeave&&Qualifies(fact,bps)==s.ParticipationApproved);
    }
}
