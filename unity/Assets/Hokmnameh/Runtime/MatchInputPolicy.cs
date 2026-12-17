using System;
using Hokmnameh.Core;

namespace Hokmnameh.Unity
{
    internal static class MatchInputPolicy
    {
        internal static bool CanAct(GamePhase current, GamePhase required, int actor, int viewer,
            bool fresh, bool permitted, bool uiEnabled) => fresh && permitted && uiEnabled &&
            current == required && viewer >= 0 && viewer < 4 && actor == viewer;

        internal static bool CanConfirm(bool canPlay, int card, int[] legal) =>
            canPlay && card >= 0 && card < 52 && legal != null && Array.IndexOf(legal, card) >= 0;
    }
}
