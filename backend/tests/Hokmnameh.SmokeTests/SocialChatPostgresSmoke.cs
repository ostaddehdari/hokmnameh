using System.Security.Cryptography;
using Hokmnameh.Api;
using Npgsql;

internal static class SocialChatPostgresSmoke
{
    private sealed class Clock(DateTimeOffset now):TimeProvider
    {public DateTimeOffset Current=now;public override DateTimeOffset GetUtcNow()=>Current;}
    private sealed class Authority(SocialChatPolicy policy,SocialChatEvidenceKey key,Guid reviewer,Guid resolver):ISocialChatAuthority
    {
        public bool Enabled=true,KeyPresent=true;
        public SocialChatPolicy? ActivePolicy()=>Enabled?policy:null;
        public SocialChatEvidenceKey? CurrentKey()=>KeyPresent?key:null;
        public SocialChatEvidenceKey? FindKey(string id)=>KeyPresent&&key.Id==id?key:null;
        public bool HasStaffPermission(Guid actor,SocialChatStaffPermission permission)=>actor==reviewer&&permission is
            (SocialChatStaffPermission.ReadEvidence or SocialChatStaffPermission.Decide or SocialChatStaffPermission.Retention or SocialChatStaffPermission.LegalErasure)||
            actor==resolver&&permission is (SocialChatStaffPermission.ReadEvidence or SocialChatStaffPermission.ResolveAppeal);
    }
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var config=new NpgsqlConnectionStringBuilder(cs);
        if(config.Database!="hokmnameh_ci"||config.Host is not("localhost" or "127.0.0.1"))return;
        var start=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());var clock=new Clock(start);
        // Synthetic markers, not a real banned-word list or user corpus.
        var policy=new SocialChatPolicy("fixture-chat-v1",true,200,TimeSpan.FromMinutes(10),30,3,TimeSpan.FromHours(1),
            TimeSpan.FromDays(2),TimeSpan.FromDays(1),TimeSpan.FromDays(1),TimeSpan.FromMinutes(5),TimeSpan.FromMinutes(10),
            [new("fixture-marker","کد آزمایشی",SocialChatRuleKind.Abuse),new("fixture-mixed","fixturebad",SocialChatRuleKind.Harassment)]);
        var samples=new SocialChatLabeledExample[]{
            new("ک د د آ ز م ا ی ش ی",true,0,0),new("f i i x t u r e b a d",true,0,0),
            new("f۱xture b۴d",true,0,0),new("f1xture b4d",true,0,0),
            new("fixturebadge",false,0,0),new("سلام دوستان",false,0,0),
            new("پیام تکراری",true,3,3),new("پیام نمونه",true,30,0),
            new("پیام نمونه",false,2,1),new("   ",false,0,0),new("نمونه",false,0,1)};
        var edge=SocialChatQualityAssessment.Evaluate(policy,samples);
        assert(edge is {TruePositive:6,FalsePositive:0,TrueNegative:3,FalseNegative:0,Invalid:2},
            "synthetic spaced-stretch, digit equivalence, whole-word boundary, harassment/flood and invalid corpus");
        var empty=SocialChatQualityAssessment.Evaluate(policy,[]);
        assert(empty.FalsePositiveRate==null&&empty.FalseNegativeRate==null,"no labeled denominator produces unavailable rates");
        var key=new SocialChatEvidenceKey("fixture-key",RandomNumberGenerator.GetBytes(32),RandomNumberGenerator.GetBytes(32));
        var mid=Guid.NewGuid();var sa=Guid.NewGuid();var ra=Guid.NewGuid();
        var encrypted=key.Encrypt(mid,sa,ra,"synthetic evidence");
        assert(key.Decrypt(mid,sa,ra,encrypted)=="synthetic evidence"&&
            key.Decrypt(mid,ra,sa,encrypted)==null&&key.Decrypt(Guid.NewGuid(),sa,ra,encrypted)==null,
            "case evidence authenticated against message and participant identity");
        var tampered=(byte[])encrypted.Clone();tampered[^1]^=1;
        assert(key.Decrypt(mid,sa,ra,tampered)==null,"tampered evidence unavailable");
        var accounts=Enumerable.Range(0,5).Select(_=>Guid.NewGuid()).ToArray();
        var sender=accounts[0];var recipient=accounts[1];var outsider=accounts[2];var reviewer=accounts[3];var resolver=accounts[4];
        var authority=new Authority(policy,key,reviewer,resolver);var chat=new SocialChatStore(cs,authority,clock);
        var profiles=new SocialProfileStore(cs);var ct=CancellationToken.None;
        using var db=new NpgsqlConnection(cs);db.Open();
        foreach(var account in accounts){using var insert=new NpgsqlCommand("INSERT INTO accounts(id) VALUES(@a)",db);
            insert.Parameters.AddWithValue("a",account);insert.ExecuteNonQuery();}
        await profiles.EnsureOwnSettingsAsync(sender,ct);await profiles.EnsureOwnSettingsAsync(recipient,ct);
        await profiles.ChangePrivacyAsync(recipient,1,SocialVisibility.FriendsOnly,true,false,SocialRegionDisclosure.None,ct);
        assert((await chat.SendAsync(sender,recipient,Guid.NewGuid(),"پیام نمونه",ct)).Status==SocialChatSendStatus.Unavailable,
            "no chat before recipient consent");
        assert(await profiles.ApplyFriendActionAsync(sender,recipient,0,SocialFriendAction.Request,ct)==SocialFriendStatus.Proposed&&
            await profiles.ApplyFriendActionAsync(recipient,sender,1,SocialFriendAction.Accept,ct)==SocialFriendStatus.Proposed,"consented chat friendship");
        string benign1="پیام نمونه یک",benign2="پیام نمونه دو",marker="ك د د ا ز م ا ي ش ي";
        var request=Guid.NewGuid();
        var delivered=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>chat.SendAsync(sender,recipient,request,benign1,ct)));
        assert(delivered.All(x=>x.Status==SocialChatSendStatus.Accepted)&&delivered.Select(x=>x.MessageId).Distinct().Count()==1,
            "same chat request concurrently stores one accepted message");
        assert((await chat.SendAsync(sender,recipient,request,benign2,ct)).Status==SocialChatSendStatus.Conflict,"changed text same request refused");
        var second=await chat.SendAsync(sender,recipient,Guid.NewGuid(),benign2,ct);
        var rejected=await chat.SendAsync(sender,recipient,Guid.NewGuid(),marker,ct);
        var mixed=await chat.SendAsync(sender,recipient,Guid.NewGuid(),"f۱xture b۴d",ct);
        assert(rejected.Status==SocialChatSendStatus.Rejected&&mixed.Status==SocialChatSendStatus.Rejected,"spaced Arabic/Persian letters and mixed substitutions filtered before delivery");
        var inbox=await chat.ReadInboxAsync(recipient,sender,start.AddSeconds(-1),Guid.Empty,50,ct);
        assert(inbox.Count==2&&inbox.Select(x=>x.MessageId).Contains(delivered[0].MessageId!.Value)&&
            inbox.Select(x=>x.MessageId).Contains(second.MessageId!.Value),"only accepted messages delivered");
        authority.KeyPresent=false;
        assert((await chat.ReadInboxAsync(recipient,sender,start.AddSeconds(-1),Guid.Empty,50,ct)).Count==0,"offline key never exposes plaintext");
        authority.KeyPresent=true;
        var falseCase=await chat.OpenCaseAsync(sender,rejected.MessageId!.Value,SocialChatCaseReason.IncorrectFilter,ct);
        var falseId=falseCase??throw new InvalidOperationException("Missing filter fixture case");
        assert(falseCase.HasValue&&await chat.OpenCaseAsync(outsider,rejected.MessageId!.Value,SocialChatCaseReason.IncorrectFilter,ct)==null&&
            await chat.ReadEvidenceAsync(outsider,falseId,ct)==null&&
            (await chat.ReadEvidenceAsync(reviewer,falseId,ct))?.Evidence==marker,"only authorized nonparticipant staff reads encrypted evidence");
        assert(await chat.DecideAsync(reviewer,falseId,1,false,ct)&&
            (await chat.ReadOwnCaseAsync(sender,falseId,ct))?.State==SocialChatCaseState.Dismissed,"incorrect-filter review without sanction");
        var firstCase=await chat.OpenCaseAsync(recipient,delivered[0].MessageId!.Value,SocialChatCaseReason.Harassment,ct);
        var secondCase=await chat.OpenCaseAsync(recipient,second.MessageId!.Value,SocialChatCaseReason.Abuse,ct);
        var firstId=firstCase??throw new InvalidOperationException("Missing first report fixture case");
        var secondId=secondCase??throw new InvalidOperationException("Missing second report fixture case");
        assert(firstCase.HasValue&&secondCase.HasValue&&await chat.OpenCaseAsync(recipient,second.MessageId!.Value,SocialChatCaseReason.Abuse,ct)==secondCase&&
            await chat.OpenCaseAsync(outsider,second.MessageId!.Value,SocialChatCaseReason.Abuse,ct)==null,"report only recipient and exact replay");
        assert(!await chat.DecideAsync(outsider,firstId,1,true,ct)&&
            await chat.DecideAsync(reviewer,firstId,1,true,ct)&&
            !await chat.DecideAsync(reviewer,firstId,1,true,ct)&&
            !await chat.DecideAsync(resolver,firstId,2,true,ct)&&
            (await chat.ReadOwnCaseAsync(sender,firstId,ct))?.SanctionTier==1,"first reviewed finding warning");
        assert(await chat.DecideAsync(reviewer,secondId,1,true,ct)&&
            (await chat.ReadOwnCaseAsync(sender,secondId,ct)) is {SanctionTier:2,ChatRestrictedUntil:not null}&&
            (await chat.ReadOwnCaseAsync(recipient,secondId,ct))?.SanctionTier==null&&
            (await chat.SendAsync(sender,recipient,Guid.NewGuid(),"پیام نمونه سه",ct)).Status==SocialChatSendStatus.Unavailable,
            "second confirmed finding restricts sender; reporter does not see sanction detail");
        assert(!await chat.AppealAsync(recipient,secondId,2,ct)&&await chat.AppealAsync(sender,secondId,2,ct)&&
            !await chat.ResolveAppealAsync(reviewer,secondId,3,false,ct)&&
            await chat.ResolveAppealAsync(resolver,secondId,3,false,ct)&&
            (await chat.ReadOwnCaseAsync(sender,secondId,ct)) is {State:SocialChatCaseState.Overturned,SanctionTier:null},
            "own-account appeal, independent resolution and lifting sanction");
        var again=await chat.SendAsync(sender,recipient,Guid.NewGuid(),"پیام نمونه سه",ct);
        assert(again.Status==SocialChatSendStatus.Accepted,"after overturned restriction chat available");
        assert(await profiles.ApplyFriendActionAsync(recipient,sender,2,SocialFriendAction.Block,ct)==SocialFriendStatus.Proposed&&
            (await chat.ReadInboxAsync(recipient,sender,start.AddSeconds(-1),Guid.Empty,50,ct)).Count==0,"block hides inbox");
        var quality=SocialChatQualityAssessment.Evaluate(policy,[
            new(marker,true,0,0),new("f1xture b4d",false,0,0),new("پیام سالم",false,0,0),new("ناشناخته",true,0,0)]);
        assert(quality is {TruePositive:1,FalsePositive:1,TrueNegative:1,FalseNegative:1}&&quality.FalsePositiveRate==0.5&&quality.FalseNegativeRate==0.5,
            "offline labeled synthetic confusion matrix, not an estimate of production quality");
        clock.Current=start.AddHours(2);
        assert(await chat.PruneAsync(outsider,100,ct)==0&&await chat.PruneAsync(reviewer,100,ct)==2&&
            await chat.ReadEvidenceAsync(reviewer,firstId,ct)!=null,"retention removes expired no-case evidence but preserves review window");
        assert(await chat.EraseDeletedAccountAsync(reviewer,sender,100,ct)==0,"active account cannot enter legal erasure sweep");
        using(var delete=new NpgsqlCommand("UPDATE accounts SET status='deleted' WHERE id=@a",db))
        {delete.Parameters.AddWithValue("a",sender);delete.ExecuteNonQuery();}
        assert(await chat.EraseDeletedAccountAsync(outsider,sender,100,ct)==0&&
            await chat.EraseDeletedAccountAsync(reviewer,sender,100,ct)==3&&
            await chat.EraseDeletedAccountAsync(reviewer,sender,100,ct)==0,"authorized deleted-account bounded erasure and idempotent sweep");
    }
}
