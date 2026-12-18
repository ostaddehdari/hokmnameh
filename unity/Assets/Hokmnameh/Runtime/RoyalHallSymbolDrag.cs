using System;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace Hokmnameh.Unity
{
    // Runtime (not an Editor rehearsal). The only effect of dropping is the
    // same local sequence append as tapping; never network or wallet mutation.
    public sealed class RoyalHallSymbolDrag:MonoBehaviour,IBeginDragHandler,IDragHandler,IEndDragHandler
    {
        private RectTransform _target,_layer,_ghost;
        private Action _append;
        private readonly RoyalHallDragFence _fence=new RoyalHallDragFence();
        internal void Bind(RectTransform target,RectTransform layer,Action append)
        {_target=target;_layer=layer;_append=append;}
        private bool CanDrag()=>isActiveAndEnabled&&TryGetComponent<Button>(out var button)&&button.IsInteractable();
        public void OnBeginDrag(PointerEventData e)
        {
            if(!CanDrag()||_target==null||!_target.gameObject.activeInHierarchy||_layer==null||
                _append==null||e==null||!_fence.Begin(e.pointerId,e.button==PointerEventData.InputButton.Left))return;
            // Unity's Button and drag handler share a GameObject; do not also fire the tap on drop.
            e.eligibleForClick=false;
            _ghost=new GameObject("Symbol drag preview",typeof(RectTransform),typeof(Image),typeof(CanvasGroup)).GetComponent<RectTransform>();
            _ghost.SetParent(_layer,false);_ghost.SetAsLastSibling();
            _ghost.sizeDelta=((RectTransform)transform).rect.size;
            _ghost.GetComponent<Image>().color=new Color(.3f,.25f,.15f,.95f);
            _ghost.GetComponent<CanvasGroup>().blocksRaycasts=false;
            var title=transform.Find("Action text");
            if(title!=null)
            {
                var copy=Instantiate(title.gameObject,_ghost,false);
                foreach(var graphic in copy.GetComponentsInChildren<Graphic>(true))graphic.raycastTarget=false;
            }
            OnDrag(e);
        }
        public void OnDrag(PointerEventData e)
        {
            if(e==null||!_fence.Owns(e.pointerId))return;
            if(!CanDrag()||_target==null||!_target.gameObject.activeInHierarchy||
                _layer==null||!_layer.gameObject.activeInHierarchy||_ghost==null)
            {Cleanup();return;}
            if(RectTransformUtility.ScreenPointToLocalPointInRectangle(_layer,e.position,e.pressEventCamera,out var pos))
                _ghost.localPosition=pos;
        }
        public void OnEndDrag(PointerEventData e)
        {
            if(e==null||!_fence.Owns(e.pointerId))return;
            bool inside=CanDrag()&&_ghost!=null&&_target!=null&&_target.gameObject.activeInHierarchy&&
                RectTransformUtility.RectangleContainsScreenPoint(_target,e.position,e.pressEventCamera);
            bool accepted=_fence.End(e.pointerId,inside);
            Cleanup();if(accepted)_append?.Invoke();
        }
        private void Cleanup(){_fence.Cancel();if(_ghost!=null){_ghost.gameObject.SetActive(false);Destroy(_ghost.gameObject);}_ghost=null;}
        private void OnDisable()=>Cleanup();
        private void OnApplicationFocus(bool focused){if(!focused)Cleanup();}
        private void OnApplicationPause(bool paused){if(paused)Cleanup();}
    }
}
