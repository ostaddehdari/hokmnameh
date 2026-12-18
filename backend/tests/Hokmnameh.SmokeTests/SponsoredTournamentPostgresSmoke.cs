using Hokmnameh.Api;
using Microsoft.Extensions.Configuration;
using Npgsql;

internal static class SponsoredTournamentPostgresSmoke
{
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var cfg=new NpgsqlConnectionStringBuilder(cs);
        if(cfg.Database!="hokmnameh_ci"||cfg.Host is not("localhost" or "127.0.0.1"))return;
        await using var db=new NpgsqlConnection(cs);await db.OpenAsync();
        var ct=CancellationToken.None;var now=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var users=Enumerable.Range(0,13).Select(_=>Guid.NewGuid()).ToArray();
        var op=users[0];var reviewer=users[1];var attestor=users[2];var players=users[3..];
        for(int i=0;i<users.Length;i++)
        {
            var a=users[i];
            // Isolated test-only verified-status fields. No telephone number or usable credentials.
            Exec(db,"INSERT INTO accounts(id,is_guest,phone_verified_at) VALUES(@a,false,@now)",("a",a),("now",now));
            Exec(db,"INSERT INTO profiles(account_id,nickname,nickname_normalized,level) VALUES(@a,@n,@n,@level)",
                ("a",a),("n","tourney_"+a.ToString("N")[..10]),("level",i==11?1:8));
            Exec(db,"INSERT INTO player_reputation_v1(account_id,score) VALUES(@a,@score)",("a",a),("score",i==12?0:25));
        }
        var roles=new Dictionary<string,string?>{["OperatorAccounts:0"]=op.ToString("D"),["ReviewerAccounts:0"]=reviewer.ToString("D"),["AttestorAccounts:0"]=attestor.ToString("D")};
        var access=SponsorTournamentAccess.Read(new ConfigurationBuilder().AddInMemoryCollection(roles).Build())!;
        assert(access!=null,"disjoint fixture roles");
        var store=new SponsoredTournamentStore(cs,access!);
        assert(await store.ReadRoleAsync(op,ct)==SponsorStaffRole.Operator&&await store.ReadRoleAsync(players[0],ct)==null,"operator roles do not extend to ordinary verified users");
        var campaign=new SponsorCampaignDraft(new(Guid.NewGuid(),1),"Fixture only",now.AddMinutes(-15),now.AddHours(2),1000,"XXX");
        assert(await store.ProposeCampaignAsync(players[0],campaign,ct)==SponsorTournamentChange.Unauthorized&&
            await store.ProposeCampaignAsync(op,campaign,ct)==SponsorTournamentChange.Applied&&
            await store.ProposeCampaignAsync(op,campaign,ct)==SponsorTournamentChange.Replay&&
            await store.ProposeCampaignAsync(op,campaign with {BudgetMinor=2000},ct)==SponsorTournamentChange.Conflict&&
            await store.ApproveCampaignAsync(op,campaign.Key,ct)==SponsorTournamentChange.Unauthorized&&
            await store.ApproveCampaignAsync(reviewer,campaign.Key,ct)==SponsorTournamentChange.Applied,
            "operator proposes immutable campaign and independent reviewer approves");
        SponsoredTournamentDraft Draft(long budget,string? digest=null)=>new(new(Guid.NewGuid(),1),campaign.Key,
            "Fixture event","IR",now.AddMinutes(-2),now.AddMinutes(15),now.AddMinutes(20),now.AddMinutes(45),4,5,10,budget,digest);
        TournamentJurisdictionReview Review()=>new("IR",Guid.NewGuid().ToString("N")+Guid.NewGuid().ToString("N"),true,now.AddMinutes(60));
        async Task ProposeAndReview(SponsoredTournamentDraft d)
        {
            assert(await store.ProposeTournamentAsync(op,d,ct)==SponsorTournamentChange.Applied,"fixture event proposed");
            var review=Review();assert(await store.ReviewJurisdictionAsync(op,d.Key,review,ct)==SponsorTournamentChange.Unauthorized&&
                await store.ReviewJurisdictionAsync(reviewer,d.Key,review,ct)==SponsorTournamentChange.Applied&&
                await store.ReviewJurisdictionAsync(reviewer,d.Key,review,ct)==SponsorTournamentChange.Replay,"independent synthetic review receipt only");
        }
        var primary=Draft(600);assert(await store.ProposeTournamentAsync(op,primary,ct)==SponsorTournamentChange.Applied&&
            await store.PublishAsync(op,primary.Key,ct)==SponsorTournamentChange.ReviewRequired,"no publish without exact review");
        var review0=Review();assert(await store.ReviewJurisdictionAsync(reviewer,primary.Key,review0 with {Jurisdiction="XX"},ct)==SponsorTournamentChange.Invalid&&
            await store.ReviewJurisdictionAsync(reviewer,primary.Key,review0 with {ValidUntil=now.AddMinutes(30)},ct)==SponsorTournamentChange.Invalid&&
            await store.ReviewJurisdictionAsync(reviewer,primary.Key,review0,ct)==SponsorTournamentChange.Applied&&
            await store.PublishAsync(op,primary.Key,ct)==SponsorTournamentChange.Applied,"review jurisdiction and coverage must match");
        var competing1=Draft(400);var competing2=Draft(400);
        await ProposeAndReview(competing1);await ProposeAndReview(competing2);
        var race=await Task.WhenAll(store.PublishAsync(op,competing1.Key,ct),store.PublishAsync(op,competing2.Key,ct));
        assert(race.Count(x=>x==SponsorTournamentChange.Applied)==1&&race.Count(x=>x==SponsorTournamentChange.BudgetExceeded)==1,
            "concurrent separate events cannot exceed administrative campaign allocation");
        var prize=Draft(0,new string('a',64));await ProposeAndReview(prize);
        assert(await store.PublishAsync(op,prize.Key,ct)==SponsorTournamentChange.PrizePlanReviewOnly,"prize-bearing event remains review-only even with synthetic review");
        TournamentEligibilityReceipt Receipt(Guid a,bool age=true,bool region=true)=>new(Guid.NewGuid(),a,"IR",now.AddMinutes(30),age,region);
        assert((await store.RegisterAsync(players[0],primary.Key,ct)).Status=="AgeOrRegionNotVerified","default no eligibility");
        var original=Receipt(players[0]);
        assert(await store.RecordEligibilityAsync(attestor,primary.Key,original,ct)==SponsorTournamentChange.Applied&&
            await store.RecordEligibilityAsync(attestor,primary.Key,Receipt(players[0],false),ct)==SponsorTournamentChange.Applied&&
            await store.RecordEligibilityAsync(attestor,primary.Key,original,ct)==SponsorTournamentChange.Replay&&
            (await store.RegisterAsync(players[0],primary.Key,ct)).Status=="AgeOrRegionNotVerified","latest negative attestation cannot be undone by replay");
        for(int i=0;i<players.Length;i++)
            if(i!=0)assert(await store.RecordEligibilityAsync(attestor,primary.Key,Receipt(players[i]),ct)==SponsorTournamentChange.Applied,"fixture candidate eligibility");
        assert((await store.RegisterAsync(players[^2],primary.Key,ct)).Status=="LevelTooLow"&&
            (await store.RegisterAsync(players[^1],primary.Key,ct)).Status=="FairPlayCreditTooLow","level and reputation gates independent of money");
        var eligible=players.Skip(1).Take(7).ToArray();
        var attempts=await Task.WhenAll(eligible.Select(a=>store.RegisterAsync(a,primary.Key,ct)));
        assert(attempts.Count(x=>x.Status=="Registered")==4&&attempts.Count(x=>x.Status=="Full")==3,"four places under seven concurrent applicants");
        int win=Array.FindIndex(attempts,x=>x.Status=="Registered");var first=attempts[win];
        var retry=await store.RegisterAsync(eligible[win],primary.Key,ct);
        assert(retry.Status=="AlreadyRegistered"&&retry.RegistrationId==first.RegistrationId,"idempotent free receipt after capacity full");
        var publicView=(await store.ReadPublicAsync(ct)).Single(x=>x.Id==primary.Key.Id);
        var totals=(await store.ReadCampaignsAsync(ct)).Single(x=>x.Terms.Key==campaign.Key);
        assert(publicView.RegisteredPlayers==4&&totals.Approved&&totals.AllocatedBudgetMinor==1000&&totals.PublishedEvents==2&&totals.RegisteredPlayers==4,
            "public counts and management rollup match committed rows, no actual spend");
        assert(await store.WithdrawAsync(reviewer,primary.Key,ct)==SponsorTournamentChange.Applied&&
            (await store.ReadPublicAsync(ct)).All(x=>x.Id!=primary.Key.Id)&&
            (await store.RegisterAsync(eligible[win],primary.Key,ct)).RegistrationId==first.RegistrationId&&
            (await store.RegisterAsync(players[0],primary.Key,ct)).Status=="Withdrawn","withdrawal hides event, preserves receipt, denies new admissions");
        var admin=(await store.ReadTournamentsAsync(ct)).Single(x=>x.Terms.Key==primary.Key);
        assert(admin.Withdrawn&&admin.RegisteredPlayers==4&&admin.ReviewApproved==true,"operator historical aggregate preserved");
        await OperatorFunnelHttpSmoke.SponsorAsync(cs,op,reviewer,attestor,players[0],assert);
        Exec(db,"UPDATE accounts SET status='restricted' WHERE id=@a",("a",op));
        assert(await store.ReadRoleAsync(op,ct)==null&&await store.ProposeCampaignAsync(op,campaign with {Key=new(Guid.NewGuid(),1)},ct)==SponsorTournamentChange.Unauthorized,
            "inactive configured operator cannot mutate");
        Console.WriteLine("PASS: sponsored tournament PostgreSQL independent approval, free eligibility and capacity, budget and prize fence");
    }
    private static void Exec(NpgsqlConnection db,string sql,params (string Key,object Value)[] args)
    {using var cmd=new NpgsqlCommand(sql,db);foreach(var (key,value) in args)cmd.Parameters.AddWithValue(key,value);cmd.ExecuteNonQuery();}
}
