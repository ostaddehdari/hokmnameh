using System;
using UnityEngine;
using UnityEngine.UI;
namespace Hokmnameh.Unity
{
    // Attach to an already reserved, sponsor-labelled banner area, outside gameplay.
    // Navigation must supply a fresh observation every frame; no observation is default-off.
    // Visibility on this view never produces an impression receipt.
    [DisallowMultipleComponent]
    public sealed class InlineAdSlotView : MonoBehaviour
    {
        internal enum Surface { Unavailable, Lobby, TournamentDirectory, CompletedResults }
        [SerializeField] private RawImage banner;
        private RectTransform sponsorLabel;
        private AspectRatioFitter aspect;
        private readonly InlineAdVisualLease lease = new InlineAdVisualLease();
        private void Awake() => ResetView();
        internal void Bind(RawImage image,RectTransform label,AspectRatioFitter fitter)
        {
            ResetView();banner=image;sponsorLabel=label;aspect=fitter;ResetView();
        }
        internal void Invalidate() => ResetView();
        internal void SetContext(Surface surface, Guid? matchId, bool blockingInteraction)
        {
            if (!lease.Observe((InlineAdVisualLease.Surface)surface, matchId,
                isActiveAndEnabled && Application.isFocused, blockingInteraction, Time.realtimeSinceStartupAsDouble))
                Clear();
        }
        internal bool Present(Surface allowedSurface, Guid? matchId, Texture creative, TimeSpan remainingValidity)
        {
            Clear();
            if (!isActiveAndEnabled || !Application.isFocused || banner == null || creative == null ||
                creative.width<1||creative.height<1||creative.width>2048||creative.height>2048||
                (double)creative.width/creative.height<1.5d||(double)creative.width/creative.height>6d||
                !lease.Present((InlineAdVisualLease.Surface)allowedSurface,matchId,
                    remainingValidity.TotalSeconds,Time.realtimeSinceStartupAsDouble)) return false;
            banner.texture = creative;
            banner.raycastTarget = false;
            if(aspect!=null)aspect.aspectRatio=(float)creative.width/creative.height;
            if(sponsorLabel!=null)sponsorLabel.gameObject.SetActive(true);
            banner.enabled = true;
            return true;
        }
        internal void Clear()
        {
            lease.Clear();
            if(sponsorLabel!=null)sponsorLabel.gameObject.SetActive(false);
            if (banner == null) return;
            banner.raycastTarget = false;
            banner.enabled = false;
            banner.texture = null;
        }
        private void ResetView() { lease.Reset(); Clear(); }
        private void LateUpdate()
        {
            if (!Application.isFocused) ResetView();
            else if (!lease.Visible(Time.realtimeSinceStartupAsDouble)) Clear();
        }
        private void OnDisable() => ResetView();
        private void OnApplicationFocus(bool focused) { if (!focused) ResetView(); }
        private void OnApplicationPause(bool paused) { if (paused) ResetView(); }
    }
}
