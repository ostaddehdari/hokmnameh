using System;
using UnityEngine;
using UnityEngine.UI;

namespace Hokmnameh.Unity
{
    public sealed partial class PlayerLobbyView
    {
        private readonly LobbyInlineAdRoute _inlineRoute=new LobbyInlineAdRoute();
        private InlineAdSlotView _inlineEn,_inlineFa;
        private Guid _inlineAccountScope,_inlineEpoch;
        private bool _inlinePaused;
        // Only Launcher can supply an opaque authenticated development-session
        // epoch. No account ID, bearer, creative fetch or impression is stored here.
        internal void SetInlineAccountScope(Guid scope)
        {
            if(_inlineAccountScope==scope)return;
            ResetInlineRoute();_inlineAccountScope=scope;
        }

        private void BuildInlineReservation(RectTransform home,bool persian)
        {
            var root=Place(home,"Reserved inline sponsor area",persian ? .05f : .52f,.154f,persian ? .48f : .95f,.254f);
            var label=Place(root,"Sponsor disclosure",.03f,.72f,.97f,1f);
            Label(label,"Sponsored",Muted,19);
            var frame=Place(root,"Reserved creative boundary",.03f,.03f,.97f,.70f);
            var child=Place(frame,"Noninteractive creative",0,0,1,1);
            var image=child.gameObject.AddComponent<RawImage>();
            image.raycastTarget=false;
            var fit=child.gameObject.AddComponent<AspectRatioFitter>();
            fit.aspectMode=AspectRatioFitter.AspectMode.FitInParent;
            var slot=root.gameObject.AddComponent<InlineAdSlotView>();
            slot.Bind(image,label,fit);
            if(persian)_inlineFa=slot;else _inlineEn=slot;
        }

        private InlineAdSlotView ActiveInlineSlot=>_persian?_inlineFa:_inlineEn;
        private bool InlineSafe()
        {
            var slot=ActiveInlineSlot;
            var area=Screen.safeArea;
            return isActiveAndEnabled&&!_inlinePaused&&Application.isFocused&&
                _safe!=null&&_safe.gameObject.activeInHierarchy&&!_academyOpen&&_overlay==LobbyOverlay.None&&
                slot!=null&&slot.isActiveAndEnabled&&
                LobbyInlineAdRoute.FitsViewport(Screen.width,Screen.height,area.x,area.y,area.width,area.height);
        }
        private void ResetInlineRoute()
        {
            _inlineRoute.Reset();_inlineEpoch=Guid.Empty;
            _inlineEn?.Invalidate();_inlineFa?.Invalidate();
        }
        private void RefreshInlineRoute()
        {
            if(!InlineSafe()||_inlineAccountScope==Guid.Empty){if(_inlineEpoch!=Guid.Empty)ResetInlineRoute();return;}
            double now=Time.realtimeSinceStartupAsDouble;
            Guid epoch=_inlineRoute.Observe(_inlineAccountScope,true,_persian,now);
            if(epoch!=_inlineEpoch)
            {
                _inlineEn?.Invalidate();_inlineFa?.Invalidate();_inlineEpoch=epoch;
            }
            if(epoch!=Guid.Empty)ActiveInlineSlot.SetContext(InlineAdSlotView.Surface.Lobby,null,false);
        }
        // ONLY for a future authorized creative delivery bridge. The bridge
        // must capture a single-use ticket before requesting and verify creative/authorization/consent
        // against its authoritative response. Nothing calls these in distribution.
        internal Guid CaptureInlinePlacementEpoch()
        {
            // Reconcile geometry before an off-frame delivery/request. The
            // normal safe-area hook rotates the route on any geometry/DPI change.
            ApplySafeArea();
            bool safe=InlineSafe()&&_inlineAccountScope!=Guid.Empty;
            Guid ticket=_inlineRoute.Issue(Time.realtimeSinceStartupAsDouble,safe);
            if(!safe)ResetInlineRoute();
            return ticket;
        }
        internal bool PresentInlinePlacement(Guid ticket,Texture approvedCreative,TimeSpan validity)
        {
            ApplySafeArea();
            bool safe=InlineSafe()&&_inlineAccountScope!=Guid.Empty;
            bool consumed=_inlineRoute.TryConsume(ticket,Time.realtimeSinceStartupAsDouble,safe);
            if(!safe){ResetInlineRoute();return false;}
            return consumed&&ActiveInlineSlot.Present(InlineAdSlotView.Surface.Lobby,null,approvedCreative,validity);
        }

        private void OnApplicationFocus(bool focused){ResetInlineRoute();}
        private void OnApplicationPause(bool paused){_inlinePaused=paused;ResetInlineRoute();}
        private void OnDisable()
        {
            ResetInlineRoute();
#if UNITY_EDITOR
            if(_overlay==LobbyOverlay.RoyalRehearsal)CloseDashboard(false);
#endif
        }
    }
}
