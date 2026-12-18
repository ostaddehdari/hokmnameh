using Hokmnameh.Unity;

internal static class UiDesignSystemSmoke
{
    public static void Run(Action<bool, string> assert)
    {
        foreach (uint background in new[] { UiDesignSystem.Ink, UiDesignSystem.Panel })
        foreach (uint foreground in new[] { UiDesignSystem.Paper, UiDesignSystem.Brass, UiDesignSystem.Muted })
            assert(UiDesignSystem.Contrast(foreground, background) >= 4.5, $"UI contrast {foreground:X6}/{background:X6}");

        foreach (uint cardBackground in new[] { UiDesignSystem.CardPaper, UiDesignSystem.UnavailableCardPaper })
        foreach (uint cardInk in new[] { UiDesignSystem.CardDarkInk, UiDesignSystem.CardRedInk })
            assert(UiDesignSystem.Contrast(cardInk, cardBackground) >= 4.5,
                $"actual card face contrast {cardInk:X6}/{cardBackground:X6}");

        int gridCases = 0;
        foreach (var screen in new[] { (W:320,H:568,Dpi:160f), (W:360,H:800,Dpi:160f),
            (W:720,H:1600,Dpi:320f), (W:1080,H:2400,Dpi:480f), (W:800,H:360,Dpi:160f),
            (W:540,H:960,Dpi:float.NaN), (W:540,H:960,Dpi:0f) })
        {
            assert(SafeAreaLayout.TryCreateInteractive(screen.W,screen.H,0,0,screen.W,screen.H,screen.Dpi,out var frame),
                "synthetic safe frame");
            for (int count=1;count<=13;count++)
            {
                var grid=HandGridPolicy.Create(frame,count,screen.Dpi);
                assert(grid.Columns>=1 && grid.Columns<=Math.Min(count,7) &&
                    grid.CardHeight*frame.Scale+0.01f>=grid.TargetPixels &&
                    ((frame.Width-28f)/grid.Columns-8f)*frame.Scale+0.01f>=grid.TargetPixels,
                    "synthetic hand fits reference touch geometry");
                foreach (bool rtl in new[]{false,true})
                {
                    var indexes=new List<int>();
                    for(int start=0;start<count;start+=grid.Columns)
                    for(int offset=0;offset<grid.Columns;offset++)
                    {
                        int index=HandGridPolicy.HandIndex(start,offset,grid.Columns,count,rtl);
                        if(index>=0) indexes.Add(index);
                    }
                    assert(indexes.OrderBy(x=>x).SequenceEqual(Enumerable.Range(0,count)),
                        "RTL/LTR grids have exactly one unique hit slot per real card");
                    gridCases++;
                }
            }
        }
        assert(gridCases==182,"182 synthetic hand geometry cases");
        Console.WriteLine("PASS: S06-W01-T02 exact card-face contrast and 182 DPI-aware RTL/LTR hand layout cases");

        // A nonempty rectangle is valid measurement data, but may be
        // physically impossible for even a single touch target.
        assert(SafeAreaLayout.TryCreate(360,800,0,0,12,800,out _) &&
            !SafeAreaLayout.TryCreateInteractive(360,800,0,0,12,800,160,out _) &&
            !SafeAreaLayout.TryCreateInteractive(360,800,0,0,360,12,160,out _),
            "positive slivers are measured but cannot expose touch controls");
        assert(SafeAreaLayout.TryCreateInteractive(360,800,0,0,100,800,160,out _) &&
            !SafeAreaLayout.TryCreateInteractive(360,800,0,0,100,800,640,out _) &&
            SafeAreaLayout.TryCreateInteractive(360,800,0,0,360,800,640,out _),
            "density changes can invalidate and recover interactive frame");
        assert(!HandGridPolicy.CanFitSingleTarget(new SafeAreaFrame(float.NaN,0,500,500,1),160) &&
            !HandGridPolicy.CanFitSingleTarget(new SafeAreaFrame(0,0,500,500,float.Epsilon),160) &&
            !HandGridPolicy.CanFitSingleTarget(new SafeAreaFrame(0,0,500,float.PositiveInfinity,1),160),
            "nonfinite or physically impossible frame cannot expose controls");
        assert(HandGridPolicy.TargetPixels(float.NaN)==48 && HandGridPolicy.TargetPixels(80)==48 &&
            HandGridPolicy.TargetPixels(640)==192,"same existing bounded DPI target/fallback");

        assert(LobbyPresentationPolicy.MetricLabels().SequenceEqual(new[] { "Cup", "League", "Coins", "Diamonds", "Missions" })
            && LobbyPresentationPolicy.UnknownValue == "—", "independent metric slots never imply fake zero balance");
        assert(LobbyPresentationPolicy.KeepSelection(true, true, true, true), "modal retains own active button");
        assert(!LobbyPresentationPolicy.KeepSelection(true, true, false, true), "modal rejects background selection");
        assert(!LobbyPresentationPolicy.KeepSelection(true, false, false, true), "modal rejects external selection");
        assert(!LobbyPresentationPolicy.KeepSelection(true, true, true, false), "modal rejects inactive button");
        assert(LobbyPresentationPolicy.KeepSelection(false, false, false, true), "non-modal respects other scene focus");
        assert(!LobbyPresentationPolicy.KeepSelection(false, true, false, false), "non-modal replaces disabled lobby selection");

        foreach(bool current in new[]{false,true})
        foreach(bool modal in new[]{false,true})
        foreach(bool controlVisible in new[]{false,true})
        {
            assert(LobbyPresentationPolicy.CanInvokeModalAction(current,modal,controlVisible)==(current&&modal&&controlVisible),
                "retired social/royal modal route cannot dispatch clicks even with unchanged query");
            foreach(bool interactable in new[]{false,true})
            foreach(bool reader in new[]{false,true})
                assert(LobbyPresentationPolicy.CanInvokeAccessibility(current,modal,controlVisible,interactable,reader)==
                    (current&&modal&&controlVisible&&interactable&&reader),"native action fenced on panel lifecycle, disabled control and reader");
        }
        Console.WriteLine("PASS: S09-W01-T03 shared modal accessibility and delayed input fences, 40 boundary cases");

        var state = new LobbySafeAreaState();
        assert(state.Refresh(360, 800, 0, 24, 360, 752, out var first, out var visible)
            && visible && first.Bottom == 24 && first.Top == 776, "first safe-area appears");
        assert(!state.Refresh(360, 800, 0, 24, 360, 752, out _, out visible)
            && visible, "unchanged safe area avoids layout rebuild");
        assert(state.Refresh(360, 800, 0, 40, 360, 720, out var cutout, out visible)
            && visible && cutout.Bottom == 40 && cutout.Top == 760, "system bars change without resize");
        assert(state.Refresh(360, 800, 0, 0, 0, 0, out _, out visible)
            && !visible, "invalid safe area hides interactions");
        assert(!state.Refresh(360, 800, 0, 0, 0, 0, out _, out visible)
            && !visible, "stable invalid area avoids rebuild");
        assert(state.Refresh(360, 800, 0, 40, 360, 720, out _, out visible)
            && visible, "recovery after invalid rectangle restores the canvas");
        assert(state.Refresh(800, 360, 22, 0, 756, 340, out var rotated, out visible)
            && visible && rotated.Left == 22 && rotated.Right == 778, "rotation repositions the safe area");
        assert(state.Refresh(800, 360, -5, -10, 820, 380, out var clipped, out visible)
            && visible && clipped.Left == 0 && clipped.Right == 800 && clipped.Bottom == 0 && clipped.Top == 360,
            "transient overlap clipped to viewport");
        assert(state.Refresh(800,360,0,0,100,300,out _,out visible,160) && visible,
            "small but nonempty viewport still fits a basic target at low DPI");
        assert(state.Refresh(800,360,0,0,100,300,out _,out visible,640) && !visible,
            "same-geometry DPI change hides impossible lobby controls");
        assert(!state.Refresh(800,360,0,0,100,300,out _,out visible,640) && !visible,
            "unchanged impossible geometry remains hidden");
        assert(state.Refresh(800,360,0,0,100,300,out _,out visible,160) && visible,
            "recovered DPI restores the same safe-area canvas");
        assert(state.Refresh(800,360,0,0,30,300,out _,out visible,160) && !visible,
            "positive safe-area sliver cannot enable lobby interaction");
        assert(state.Refresh(800,360,0,0,800,360,out _,out visible,160) && visible,
            "full viewport recovery restores controls");
        Console.WriteLine("PASS: S06-W01-T02 impossible touch geometry, density-only loss and safe recovery fences");
    }
}
