using Hokmnameh.Unity;
using Kind = Hokmnameh.Unity.RoyalShowcasePresentation.ContentKind;

internal static class RoyalPresentationSmoke
{
    internal static void Run(Action<bool, string> assert)
    {
        assert(!RoyalShowcasePresentation.TryPresent(false, "Hidden", "asset", Kind.Fiction, true, out var hidden)
            && hidden.Title == null && hidden.AssetKey == null, "private or stale showcase exposes no artwork fields");
        assert(RoyalShowcasePresentation.TryPresent(true, "تاج‌شکسته", "crown_v1", Kind.Fiction, true, out var fa)
            && fa.Title == "تاج‌شکسته" && fa.Classification == "افسانه‌ای", "Persian joiner preserved and fiction identified");
        assert(RoyalShowcasePresentation.TryPresent(true, "Reviewed title", "portrait-v2", Kind.ReviewedHistorical, false, out var en)
            && en.Classification == "Reviewed historical content", "historical classification is explicit");
        assert(!RoyalShowcasePresentation.TryPresent(true, "Hidden\u202e title", "asset", Kind.Fiction, false, out _), "bidirectional override rejected");
        assert(!RoyalShowcasePresentation.TryPresent(true, "Hidden\u2066 title", "asset", Kind.Fiction, false, out _), "direction isolate rejected");
        assert(!RoyalShowcasePresentation.TryPresent(true, "Title", "../private", Kind.Fiction, true, out _)
            && !RoyalShowcasePresentation.TryPresent(true, "Title", "https://host/image", Kind.Fiction, true, out _)
            && !RoyalShowcasePresentation.TryPresent(true, "Title", "asset", (Kind)99, true, out _), "unsafe asset keys and unreviewed classifications fail closed");
        foreach(string good in new[]{"تاج‌شکسته","نام\u200dبازیکن","Player 🃏","نام ۱۲","Cafe\u0301","بازیکن 👩\u200d💻","نام\u200cبازیکن"})
            assert(DisplayLabelPolicy.IsSafe(good,64)&&SocialPlayerData.SafeLabel(good,64),"safe Unicode preserved across presentation layers");
        foreach(string invalidLabel in new[]{"<title>","Hidden\u202e","Hidden\u2067","Hidden\u200f","Hidden\u061c","Hidden\u2028",
            "Hidden\u200b","Broken\ud800","Broken\udc00","Line\nBreak"," ","\u200c","\u200d","\u0301","\u064e","\u2800","\u3164","\u115f\u1160","\uffa0",
            " \u0301\u2800 ","\u200cبازیکن","بازیکن\u200d","نام \u200cبازیکن","نام\u200d بازیکن","نام\u200c\u200dبازیکن"})
            assert(!DisplayLabelPolicy.IsSafe(invalidLabel,64)&&!SocialPlayerData.SafeLabel(invalidLabel,64)&&
                !RoyalShowcasePresentation.TryPresent(true,invalidLabel,"asset",Kind.Fiction,true,out _),"ambiguous native/peer/royal label rejected");
        Console.WriteLine("PASS: S06-W01-T02 shared visual and accessible labels require visible content and contextual joiners");
        foreach(var pair in new[]{(Decomposed:"\u0627\u0653",Composed:"\u0622"),
            (Decomposed:"\u0627\u0654",Composed:"\u0623"),(Decomposed:"\u0627\u0655",Composed:"\u0625"),
            (Decomposed:"\u0648\u0654",Composed:"\u0624"),(Decomposed:"\u064a\u0654",Composed:"\u0626")})
        {
            foreach(string prefix in new[]{"","ب","نام "})
                assert(LegacyPersianVisual.NeedsFont(prefix+pair.Decomposed)&&
                    LegacyPersianVisual.TryShape(prefix+pair.Decomposed,out var decomp)&&
                    LegacyPersianVisual.TryShape(prefix+pair.Composed,out var comp)&&decomp==comp,
                    "canonical equivalent Arabic forms use identical bounded glyphs");
        }
        foreach(string input in new[]{"\u0870","\u089f","\U00010ec2","\U0001ee00","نام \U0001ee01","ب\u064e","\ud800","\udc00"})
            assert(LegacyPersianVisual.NeedsFont(input)&&!LegacyPersianVisual.TryShape(input,out _),
                "unsupported Arabic blocks, unhandled marks and malformed UTF-16 require unknown/approved fallback");
        assert(LegacyPersianVisual.TryShape("رئیس مسئول",out var hamzaWords)&&hamzaWords.Length=="رئیس مسئول".Length,
            "common Persian title and responsibility words with HAMZA ON YEH are supported");
        assert(!LegacyPersianVisual.NeedsFont("Player 123")&&!LegacyPersianVisual.NeedsFont("Player 🃏")&&
            !LegacyPersianVisual.TryShape("\u0627\u0654",out _,1),
            "supplementary non-Arabic text preserved and original logical length enforced");
        Console.WriteLine("PASS: S06-W01-T01 canonical Arabic composition and unsupported-script fallback routing");
        foreach(string value in new[]{"Archive unavailable","Read-only archive","Cached archive · read-only","No past season progress",
            "Showcase consent active","Showcase hidden","Selected","Not selected","No published collection","Progress and rewards are not live",
            "Current focus","Set as focus","Claim cosmetic","Remove artwork","Select and authorize artwork","Hide showcase",
            "Next","Solved","Locked","Restored","In progress","Available","Unavailable","ExistingProgressOnly",
            "ExistingProgressMayContinue","Open","Permanent","Seasonal","Active","Paused","Archived","Avatar","CardBack","Table",
            "Frame","Emote","Title","Badge"})
            assert(LegacyPersianVisual.TryShape(RoyalUiWords.Persian(value),out _),"known Royal logical status fits bounded shaping grammar");
        foreach(string value in new[]{"Royal Legacy","The Broken Crown","Hall of Forgotten Kings","Showcase","Season archive","Secret room",
            "Fiction","Back","Back to story preview","Restore the Crown and all three portraits","View puzzle result",
            "Choose symbols in order, or drag to the sequence","Root","Wave","Wind","Empty","Clear sequence","Hide clue",
            "Free clue","Check sequence","Sequence did not match","Try again without spending pieces or coins","Return to Hall"})
            assert(LegacyPersianVisual.TryShape(RoyalUiWords.Persian(value),out _),"atlas-independent logical puzzle and gallery labels shape");
        foreach(bool pieces in new[]{true,false})
        for(int total=1;total<=64;total++)
            assert(LegacyPersianVisual.TryShape(RoyalUiWords.Pager(total,total,pieces,true),out _)&&
                RoyalUiWords.Pager(total,total,pieces,false).EndsWith(total+" / "+total),"localized exact bounded pager");
        assert(RoyalUiWords.Pager(0,1,true,true)==LobbyPresentationPolicy.UnknownValue&&
            RoyalUiWords.Pager(65,65,false,true)==LobbyPresentationPolicy.UnknownValue&&
            RoyalUiWords.Pager(2,1,false,true)==LobbyPresentationPolicy.UnknownValue&&
            RoyalUiWords.SlotOwnership(65,true,true)==LobbyPresentationPolicy.UnknownValue&&
            RoyalUiWords.SlotOwnership(2,true,true)=="قطعه ۲ موجود"&&
            LegacyPersianVisual.TryShape(RoyalUiWords.SlotOwnership(64,false,true),out _),
            "invalid pager/slot cannot fabricate position; Persian spoken ownership retains exact index");
        var claimLabels=new[]{"Unavailable","Entitled","Pending","Claimed"}.Select(RoyalUiWords.ClaimPersian).ToArray();
        assert(claimLabels.Distinct().Count()==4&&claimLabels.All(x=>LegacyPersianVisual.TryShape(x,out _))&&
            RoyalUiWords.ClaimPersian("Pending")!="جایزه ظاهری دریافت شده"&&RoyalUiWords.ClaimPersian("Spoof")==null&&
            RoyalUiWords.Persian("Spoof")==null,"all four claim states distinct without inferring grant or unknown code");
        for(int count=0;count<=12;count++)
            assert(LegacyPersianVisual.TryShape(RoyalUiWords.SelectedCount(count,true),out _),"showcase count uses logical Persian digits");
        assert(RoyalUiWords.SelectedCount(-1,true)==LobbyPresentationPolicy.UnknownValue&&
            RoyalUiWords.SelectedCount(13,false)==LobbyPresentationPolicy.UnknownValue,"invalid showcase count stays unknown");
        for(int bits=0;bits<64;bits++)
            assert(RoyalPanelInputPolicy.CanInvokeAccountMutation((bits&1)!=0,(bits&2)!=0,(bits&4)!=0,(bits&8)!=0,
                (bits&16)!=0,(bits&32)!=0)==(bits==63),"exact account, modal, pane and button required for mutation");
        var atlasNames=new Dictionary<string,string>{{"Back","Atlas back"},{"LegacyClue","سرنخ ثابت"}};
        assert(RoyalUiWords.ResolveLabel("Back",null,true,false,atlasNames)=="بازگشت"&&
            RoyalUiWords.ResolveLabel("LegacyClue",null,true,false,atlasNames)=="سرنخ ثابت",
            "fixed Royal controls retain logical and atlas-name translation");
        foreach(string value in new[]{"Back","Solved","Locked","LegacyClue"})
        {
            assert(RoyalUiWords.ResolveLabel(value,null,true,true,atlasNames)==value&&
                RoyalUiWords.ResolveLabel(value,"نام مصوب",true,true,atlasNames)=="نام مصوب"&&
                RoyalUiWords.ResolveLabel("عنوان",value,true,true,atlasNames)==value&&
                RoyalUiWords.ResolveLabel(value,null,false,true,atlasNames)==value&&
                !LobbyPresentationPolicy.CanUseUiLabelAtlas(true,true),
                "literal server title or clue and its explicit logical translation cannot become fixed UI text");
        }
        Console.WriteLine("PASS: S06-W06-T01/T02/T04/T05 literal Royal title and clue cannot alias fixed UI or spoken labels; synthetic only");
        Console.WriteLine("PASS: Royal claim/access/showcase localized status grammar and exact account mutation fence (64 cases)");
        var collection=new RoyalPlayerCollectionSample{collectionId="CROWN_GOLD_01",revision="r1",titleFa="تاج‌شکسته",
            titleEn="Broken Crown",classificationFa="افسانه‌ای",classificationEn="Fiction",artworkKey="crown",rewardKind="Avatar",
            rewardAsset="avatar-01",lifecycle="Active",period="Permanent",access="Open",pieces=new[]{"p1","p2"},ownedPieces=new[]{"p1"},
            claimStatus="Unavailable",canSelect=true};
        assert(collection.Valid()&&collection.Progress(true)=="۱ / ۲","canonical own partial collection");
        assert(RoyalUiWords.Availability(collection,true)=="همیشگی · فعال · باز"&&
            LegacyPersianVisual.TryShape(RoyalUiWords.Availability(collection,true),out _)&&
            RoyalUiWords.Availability(collection,false)=="Permanent · Active · Open",
            "canonical collection availability uses Persian status without guessing season");
        collection.seasonId="";assert(RoyalUiWords.Availability(collection,true)=="همیشگی · فعال · باز","empty optional permanent season uses lifecycle");
        collection.seasonId="season-x";assert(!collection.Valid(),"Permanent cannot wear Seasonal schedule");
        collection.period="Seasonal";assert(collection.Valid(),"canonical seasonal identity");
        assert(RoyalUiWords.Availability(collection,true)=="فصلی · season-x · باز"&&
            LegacyPersianVisual.TryShape(RoyalUiWords.Availability(collection,true),out _),
            "season ID remains exact and surrounding access labels localized");
        Console.WriteLine("PASS: S06-W06-T01/T02/T04/T05 Royal logical Persian fallback labels, bounded pager, state and spoken ownership; synthetic");
        collection.ownedPieces=new[]{"p2","p1"};assert(!collection.Valid(),"own piece list must follow published canonical slot order");
        collection.ownedPieces=new[]{"p1","p2"};collection.completed=collection.entitled=true;collection.claimStatus="Entitled";
        assert(collection.Valid()&&collection.CanClaim,"exact complete collection may request existing entitlement");
        collection.ownedPieces=new[]{"p1"};assert(collection.Valid()&&!collection.CanClaim,"historical entitlement after compensation cannot unlock claim");
        collection.titleEn="Spoof\u200f";assert(!collection.Valid(),"malformed approved metadata not rendered");
        var hall=new RoyalHallSample{puzzleId="puzzle",revision="r1",status="Available",hintFa="راهنمای رایگان",
            hintEn="Free clue",rewardStatus="Unavailable",completed=4,clues=3,symbols=new[]{"Root","Wave","Wind"}};
        assert(hall.Valid(),"exact valid Hall clue preserved");
        var hallScope=Guid.NewGuid();var hallOtherScope=Guid.NewGuid();
        var hallFence=new RoyalHallSolvedFence();
        var solvedReceipt=new RoyalHallAttemptSample{puzzleId="puzzle",revision="r1",status="Solved"};
        var incorrectReceipt=new RoyalHallAttemptSample{puzzleId="puzzle",revision="r1",status="Incorrect"};
        hallFence.SetScope(hallScope);hallFence.Observe("owner",hall);
        assert(!hallFence.Record(hallOtherScope,"owner",hall,solvedReceipt)&&
            !hallFence.Record(hallScope,"other",hall,solvedReceipt)&&
            !hallFence.Record(hallScope,"owner",hall,incorrectReceipt),"foreign scope/owner or incorrect receipt cannot latch");
        assert(hallFence.Record(hallScope,"owner",hall,solvedReceipt)&&hallFence.Pending("owner",hall),
            "terminal command awaits authoritative solved snapshot");
        hallFence.Observe(null,null);hallFence.Observe("owner",null);hallFence.Observe("owner",hall);
        assert(hallFence.Pending("owner",hall),"stale Available and transient absence cannot reopen a solved attempt");
        var solvedHall=new RoyalHallSample{puzzleId="puzzle",revision="r1",status="Solved",rewardStatus="Pending",
            symbols=Array.Empty<string>(),completed=4,clues=3};
        hallFence.Observe("owner",solvedHall);assert(!hallFence.Pending("owner",solvedHall),"authoritative solved snapshot is displayed normally");
        hallFence.Observe("owner",hall);assert(hallFence.Pending("owner",hall),"same immutable solved puzzle cannot regress to editable Available");
        assert(hallFence.Record(hallScope,"owner",hall,solvedReceipt),"duplicate receipt remains sealed");
        hallFence.SetScope(Guid.Empty);hallFence.SetScope(hallOtherScope);hallFence.Observe("owner",hall);
        assert(!hallFence.Pending("owner",hall)&&!hallFence.Record(hallScope,"owner",hall,solvedReceipt),
            "logout and same-owner new bearer cannot inherit or replay old receipt");
        assert(hallFence.Record(hallOtherScope,"owner",hall,solvedReceipt),"new session independently records receipt");
        var newHall=new RoyalHallSample{puzzleId="puzzle",revision="r2",status="Available",hintFa="راهنمای رایگان",
            hintEn="Free clue",rewardStatus="Unavailable",completed=4,clues=3,symbols=new[]{"Root","Wave","Wind"}};
        hallFence.Observe("owner",newHall);
        assert(!hallFence.Pending("owner",newHall)&&!hallFence.Record(hallOtherScope,"owner",hall,solvedReceipt),
            "new exact puzzle revision cannot inherit or accept old pending receipt");
        // A newly published key must not clear the old exact solved key.
        // If a stale revision is observed again it must remain non-editable.
        hallFence.Observe("owner",hall);
        assert(hallFence.Pending("owner",hall),"return to previously solved immutable key remains fenced");
        hallFence.Observe("owner",newHall);
        assert(!hallFence.Pending("owner",newHall),"new key remains independent of old terminal receipt");
        hallFence.Observe("other",hall);
        assert(!hallFence.Pending("other",hall),"different account does not inherit held exact solved key");
        // Bound memory without eviction. Saturation cannot fabricate solved
        // rewards; it only blocks editing of an Available view until reset.
        for(int i=0;i<65;i++)
        {
            var terminal=new RoyalHallSample{puzzleId="synthetic-puzzle",revision="r"+i,status="Solved",
                rewardStatus="Pending",symbols=Array.Empty<string>(),completed=4,clues=3};
            hallFence.Observe("other",terminal);
            assert(!hallFence.Pending("other",terminal),"authoritative solved view is not masked as pending");
        }
        hallFence.Observe("other",newHall);
        assert(hallFence.Pending("other",newHall),"saturation fails closed without evicting older solved keys");
        hallFence.SetScope(Guid.NewGuid());hallFence.Observe("other",newHall);
        assert(!hallFence.Pending("other",newHall),"new authenticated scope clears bounded local fence");
        Console.WriteLine("PASS: S06-W06-T05 exact solved puzzle keys survive intervening revisions with bounded fail-closed storage; synthetic only");
        Console.WriteLine("PASS: S06-W06-T05 Hall terminal attempt fence across stale Available, refresh and authenticated scope");
        hall.hintFa="راهنما\u2066";assert(!hall.Valid(),"spoofing clue fails display validation");
        Console.WriteLine("PASS: S06-W06-T01/T02/T04/T05 and S09-W01-T03 canonical Royal slot/schedule and shared Persian/social display-label fences");

        // An actual account-level view must distinguish a past season from
        // paused/current/permanent data, using only the verified server clock.
        var actor=Guid.NewGuid();var stranger=Guid.NewGuid();
        RoyalPlayerCollectionSample Season(string id,string season,string period="Seasonal",string access="ExistingProgressOnly",bool own=true)
            =>new(){collectionId=id,revision="v1",titleFa="اثر",titleEn="Artwork",classificationFa="افسانه‌ای",
                classificationEn="Fiction",artworkKey="art",rewardKind="Avatar",rewardAsset="avatar",lifecycle="Active",
                period=period,seasonId=season,access=access,pieces=new[]{"p1","p2"},ownedPieces=own?new[]{"p1"}:Array.Empty<string>(),
                claimStatus="Unavailable",canSelect=access=="Open"||access=="ExistingProgressMayContinue"};
        var prior=Season("prior","2026-Q2");var earlier=Season("earlier","2025-Q4",access:"ExistingProgressMayContinue");
        var active=Season("active","2026-Q3");var future=Season("future","2026-Q4");
        var permanent=Season("permanent",null!,"Permanent");var malformed=Season("bad","2026-Q5");
        var openPast=Season("open-past","2026-Q1",access:"Open");var noProgress=Season("empty","2026-Q1",own:false);
        var source=new LobbyAccountSample{schemaVersion=1,accountId=actor.ToString(),serverTime="2026-08-01T00:00:00Z",
            nickname="fixture",level=1,royal=new RoyalPlayerSample{schemaVersion=1,collections=new[]{
                prior,earlier,active,future,permanent,malformed,openPast,noProgress}}};
        var archive=new RoyalArchiveCache();archive.Accept(actor,source);var saved=archive.Read(actor);
        assert(saved!=null&&saved.Entries.Count==2&&saved.Entries[0].CollectionId=="prior"&&
            saved.Entries[1].CollectionId=="earlier"&&saved.Entries[0].Progress(true)=="۱ / ۲",
            "archive only contains canonical past seasonal own progress in descending quarter order");
        assert(archive.Read(stranger)==null&&archive.Read(Guid.Empty)==null,"archive never crosses authenticated actor");
        prior.ownedPieces=new[]{"p1","p2"};prior.titleEn="changed";
        assert(saved!.Entries[0].Owned==1&&saved.Entries[0].TitleEn=="Artwork","cached archive is detached from mutable account DTO");
        assert(ReferenceEquals(saved,archive.Read(actor)),"offline read-only cache retains same observed projection");
        archive.Accept(stranger,source);
        assert(archive.Read(actor)==null&&archive.Read(stranger)==null,"mismatched account snapshot clears archive");
        archive.Accept(actor,source);archive.Clear();assert(archive.Read(actor)==null,"logout/endpoint/hide cache clear");
        Console.WriteLine("PASS: S06-W06-T04 own past-season archive exact server quarter, detached read-only offline cache and identity fence");

        assert(LobbyPresentationPolicy.MotionPreviewFraction(0,0,.9)==1f&&
            LobbyPresentationPolicy.MotionPreviewFraction(2,.45,.9)==.5f&&
            LobbyPresentationPolicy.MotionPreviewFraction(2,.9,.9)==1f&&
            LobbyPresentationPolicy.MotionPreviewFraction(99,0,.9)==1f&&
            LobbyPresentationPolicy.MotionPreviewFraction(2,double.NaN,.9)==1f&&
            LobbyPresentationPolicy.MotionPreviewFraction(1,-1,.9)==1f,
            "decorative Crown preview immediately finishes on reduced motion, invalid settings or clocks");
        Console.WriteLine("PASS: S08-W03-T02 Crown preview reduced-motion and clock fail-closed policy");

        int accessCases=0;
        foreach(bool scope in new[]{false,true})
        foreach(bool modal in new[]{false,true})
        foreach(bool visible in new[]{false,true})
        foreach(bool enabled in new[]{false,true})
        foreach(bool assistive in new[]{false,true})
        {
            assert(LobbyPresentationPolicy.CanInvokeAccessibility(scope,modal,visible,enabled,assistive)==
                (scope&&modal&&visible&&enabled&&assistive),"stale/hidden/disabled native accessibility action denied");
            accessCases++;
        }
        assert(accessCases==32&&RoyalPanelInputPolicy.VisualColumn(0,true)==2&&
            RoyalPanelInputPolicy.VisualColumn(2,true)==0&&RoyalPanelInputPolicy.VisualColumn(0,false)==0&&
            RoyalPanelInputPolicy.VisualColumn(3,true)==-1&&
            RoyalPanelInputPolicy.SlotLabel(0,"Root",true)=="خانه ۱: ریشه"&&
            RoyalPanelInputPolicy.SlotLabel(2,"Wave",false)=="Slot 3: Wave"&&
            RoyalPanelInputPolicy.SlotLabel(1,"wrong",true)=="خانه ۲: خالی","RTL spatial and spoken order");
        assert(UiDesignSystem.Contrast(UiDesignSystem.Ink,UiDesignSystem.Brass)>=4.5&&
            UiDesignSystem.Contrast(UiDesignSystem.Ink,UiDesignSystem.Muted)>=4.5,"puzzle slot foreground contrast");
        int puzzleCases=0;
        foreach(bool same in new[]{false,true})foreach(bool mode in new[]{false,true})
        foreach(bool pane in new[]{false,true})foreach(bool enabled in new[]{false,true})
        {
            assert(RoyalPanelInputPolicy.CanInvokeAction(same,mode,pane,enabled)==(same&&mode&&pane&&enabled),
                "rebuilt or disabled Royal puzzle callback cannot change sequence or submit");
            puzzleCases++;
        }
        assert(puzzleCases==16,"complete puzzle callback matrix");
        Console.WriteLine("PASS: Royal live puzzle callback hierarchy and interactability fence (headless)");
        var drag=new RoyalHallDragFence();
        assert(!drag.Begin(19,false)&&drag.Begin(7,true)&&!drag.Begin(8,true)&&
            !drag.Owns(8)&&!drag.End(8,true)&&drag.Owns(7)&&drag.End(7,true)&&!drag.End(7,true),
            "single physical pointer owns a local draft and commits at most once");
        assert(drag.Begin(9,true)&&!drag.End(9,false)&&!drag.Owns(9)&&drag.Begin(9,true),
            "outside drop is inert and next interaction can start");
        drag.Cancel();
        assert(!drag.End(9,true)&&!drag.Owns(9)&&drag.Begin(-1,true)&&drag.End(-1,true),
            "cancelled pending pointer is fenced; mouse pointer remains supported");
        Console.WriteLine("PASS: S06-W06-T04/T05 32 native accessibility policy cases, RTL slot order and multi-pointer drag fence");

        var unknown = SocialLeaderboardPresentation.ForRow(false, 1, 200, 10, 20, 50, true);
        assert(unknown.Rank == "—" && unknown.Cups == "—" && unknown.Wins == "—" && unknown.Played == "—" && unknown.WinRate == "—", "stale social projection masks all metrics");
        var zero = SocialLeaderboardPresentation.ForRow(true, 1, 0, 0, 0, null, false);
        assert(zero.Rank == "1" && zero.Cups == "0" && zero.WinRate == "—", "verified zero differs from unknown rate");
        var valid = SocialLeaderboardPresentation.ForRow(true, 2, 100, 1, 3, 33.3m, true);
        assert(valid.Rank == "۲" && valid.WinRate == "۳۳٫۳٪", "Persian numbers and percentage display correctly");
        var invalid = SocialLeaderboardPresentation.ForRow(true, 2, 100, 4, 3, 100, false);
        assert(invalid.Rank == "—" && invalid.WinRate == "—", "inconsistent score sample suppressed");
    }
}
