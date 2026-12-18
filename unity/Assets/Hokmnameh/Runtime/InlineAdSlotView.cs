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
        private Graphic disclosureGraphic;
        private AspectRatioFitter aspect;
        private readonly InlineAdVisualLease lease = new InlineAdVisualLease();
        private void Awake() => ResetView();
        internal void Bind(RawImage image,RectTransform label,AspectRatioFitter fitter)
        {
            ResetView();banner=image;sponsorLabel=label;aspect=fitter;
            disclosureGraphic=label==null?null:label.GetComponentInChildren<Graphic>(true);ResetView();
        }
        internal void Invalidate() => ResetView();
        private bool BoundDisclosure()
        {
            return banner!=null&&sponsorLabel!=null&&disclosureGraphic!=null&&disclosureGraphic.enabled&&
                disclosureGraphic.color.a>0&&disclosureGraphic.transform.IsChildOf(sponsorLabel)&&
                (!(disclosureGraphic is RawImage raw)||raw.texture!=null)&&
                (!(disclosureGraphic is Text text)||!string.IsNullOrWhiteSpace(text.text))&&
                aspect!=null&&aspect.transform==banner.transform&&aspect.isActiveAndEnabled&&
                banner.gameObject.activeInHierarchy&&sponsorLabel.parent!=null&&sponsorLabel.parent.gameObject.activeInHierarchy&&
                banner.transform.IsChildOf(transform)&&sponsorLabel.IsChildOf(transform)&&
                !banner.transform.IsChildOf(sponsorLabel)&&!sponsorLabel.IsChildOf(banner.transform)&&
                sponsorLabel.rect.width>0&&sponsorLabel.rect.height>0;
        }
        private bool DisclosureActive()=>BoundDisclosure()&&sponsorLabel.gameObject.activeInHierarchy&&disclosureGraphic.isActiveAndEnabled;
        internal void SetContext(Surface surface, Guid? matchId, bool blockingInteraction)
        {
            if (!lease.Observe((InlineAdVisualLease.Surface)surface, matchId,
                isActiveAndEnabled && Application.isFocused && BoundDisclosure(), blockingInteraction, Time.realtimeSinceStartupAsDouble))
                Clear();
        }
        internal bool Present(Surface allowedSurface, Guid? matchId, Texture creative, TimeSpan remainingValidity)
        {
            Clear();
            if (!isActiveAndEnabled || !Application.isFocused || !BoundDisclosure() || creative == null ||
                creative.width<1||creative.height<1||creative.width>2048||creative.height>2048||
                (double)creative.width/creative.height<1.5d||(double)creative.width/creative.height>6d||
                !lease.Present((InlineAdVisualLease.Surface)allowedSurface,matchId,
                    remainingValidity.TotalSeconds,Time.realtimeSinceStartupAsDouble)) return false;
            banner.texture = creative;
            banner.raycastTarget = false;
            aspect.aspectRatio=(float)creative.width/creative.height;
            sponsorLabel.gameObject.SetActive(true);
            if(!DisclosureActive()){Clear();return false;}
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
            else if (!lease.Visible(Time.realtimeSinceStartupAsDouble)||!DisclosureActive()||banner.texture==null) Clear();
        }
        private void OnDisable() => ResetView();
        private void OnApplicationFocus(bool focused) { if (!focused) ResetView(); }
        private void OnApplicationPause(bool paused) { if (paused) ResetView(); }
    }
}
