using System;
using UnityEngine;
using UnityEngine.UI;

namespace Hokmnameh.Unity
{
    // Attach to an already reserved, sponsor-labelled banner area, outside gameplay.
    // The navigation controller must update SetContext on every surface transition.
    // Visibility on this view never produces an impression receipt.
    [DisallowMultipleComponent]
    public sealed class InlineAdSlotView : MonoBehaviour
    {
        internal enum Surface { Unavailable, Lobby, TournamentDirectory, CompletedResults }

        [SerializeField] private RawImage banner;
        private Surface currentSurface;
        private Guid? currentMatch;
        private bool inputBlocked;
        private double deadline;

        private void Awake() => Clear();

        internal void SetContext(Surface surface, Guid? matchId, bool blockingInteraction)
        {
            if (surface != currentSurface || matchId != currentMatch || blockingInteraction)
                Clear();

            currentSurface = surface;
            currentMatch = matchId;
            inputBlocked = blockingInteraction;
        }

        internal bool Present(Surface allowedSurface, Guid? matchId, Texture creative,
            TimeSpan remainingValidity)
        {
            Clear();
            if (!isActiveAndEnabled || !Application.isFocused || banner == null || creative == null ||
                inputBlocked || currentSurface != allowedSurface || currentMatch != matchId ||
                !ValidScope(allowedSurface, matchId) || remainingValidity <= TimeSpan.Zero ||
                remainingValidity > TimeSpan.FromMinutes(2))
                return false;

            // Reserved layout accepts a texture only and never intercepts touches.
            // No browser, popup, fullscreen layer, input lock, or ad SDK is started.
            banner.texture = creative;
            banner.raycastTarget = false;
            banner.enabled = true;
            deadline = Time.realtimeSinceStartupAsDouble + remainingValidity.TotalSeconds;
            return true;
        }

        internal void Clear()
        {
            deadline = 0d;
            if (banner == null) return;
            banner.raycastTarget = false;
            banner.enabled = false;
            banner.texture = null;
        }

        private void LateUpdate()
        {
            if (deadline > 0d && Time.realtimeSinceStartupAsDouble >= deadline) Clear();
        }

        private void OnDisable() => Clear();

        private void OnApplicationFocus(bool focused)
        {
            if (!focused) Clear();
        }

        private void OnApplicationPause(bool paused)
        {
            if (paused) Clear();
        }

        private static bool ValidScope(Surface surface, Guid? matchId)
        {
            switch (surface)
            {
                case Surface.Lobby:
                case Surface.TournamentDirectory:
                    return !matchId.HasValue;
                case Surface.CompletedResults:
                    return matchId.HasValue && matchId.Value != Guid.Empty;
                default:
                    return false;
            }
        }
    }
}
