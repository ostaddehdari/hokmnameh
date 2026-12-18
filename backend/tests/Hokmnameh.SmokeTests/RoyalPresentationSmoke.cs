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
