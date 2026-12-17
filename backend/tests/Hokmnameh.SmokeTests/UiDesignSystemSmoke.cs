using Hokmnameh.Unity;

internal static class UiDesignSystemSmoke
{
    public static void Run(Action<bool, string> assert)
    {
        foreach (uint background in new[] { UiDesignSystem.Ink, UiDesignSystem.Panel })
        foreach (uint foreground in new[] { UiDesignSystem.Paper, UiDesignSystem.Brass, UiDesignSystem.Muted })
            assert(UiDesignSystem.Contrast(foreground, background) >= 4.5, $"UI contrast {foreground:X6}/{background:X6}");

        assert(LobbyPresentationPolicy.MetricLabels().SequenceEqual(new[] { "Cup", "League", "Coins", "Diamonds", "Missions" })
            && LobbyPresentationPolicy.UnknownValue == "—", "independent metric slots never imply fake zero balance");
        assert(LobbyPresentationPolicy.KeepSelection(true, true, true, true), "modal retains own active button");
        assert(!LobbyPresentationPolicy.KeepSelection(true, true, false, true), "modal rejects background selection");
        assert(!LobbyPresentationPolicy.KeepSelection(true, false, false, true), "modal rejects external selection");
        assert(!LobbyPresentationPolicy.KeepSelection(true, true, true, false), "modal rejects inactive button");
        assert(LobbyPresentationPolicy.KeepSelection(false, false, false, true), "non-modal respects other scene focus");
        assert(!LobbyPresentationPolicy.KeepSelection(false, true, false, false), "non-modal replaces disabled lobby selection");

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
    }
}
