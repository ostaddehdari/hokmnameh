#if UNITY_EDITOR
using System;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace Hokmnameh.Unity
{
    // Called only by the explicit QA Editor menu. Exercise actual imported
    // font and uGUI geometry with private temporary objects and synthetic
    // text, not a production screen or claimed visual/device acceptance.
    public static class S06PersianGeometryQa
    {
        private static void Need(bool condition,string code)
        {
            if(!condition)throw new InvalidOperationException(code);
        }

        private static bool SameGeometry(UIVertex[] a,UIVertex[] b)
        {
            if(a.Length==0||a.Length!=b.Length)return false;
            for(int i=0;i<a.Length;i++)
                if((a[i].position-b[i].position).sqrMagnitude>.0001f||
                    (a[i].uv0-b[i].uv0).sqrMagnitude>.0000001f)return false;
            return true;
        }

        public static int Run(Transform previewParent)
        {
            Need(previewParent!=null,"missing-preview-parent");
            var font=Resources.Load<Font>("Hokmnameh/HokmnamehLobbySans");
            Need(font!=null&&font.dynamic&&font.HasCharacter('…'),"local-font-unavailable");
            var node=new GameObject("S06 temporary geometry QA",typeof(RectTransform),typeof(CanvasRenderer));
            try
            {
                SceneManager.MoveGameObjectToScene(node,previewParent.gameObject.scene);
                node.transform.SetParent(previewParent,false);
                var label=node.AddComponent<BoundedPersianText>();
                label.alignment=TextAnchor.MiddleCenter;
                label.fontSize=24;
                label.resizeTextForBestFit=false;
                label.horizontalOverflow=HorizontalWrapMode.Wrap;
                label.verticalOverflow=VerticalWrapMode.Truncate;
                label.raycastTarget=false;
                var rect=(RectTransform)node.transform;
                rect.anchorMin=rect.anchorMax=new Vector2(.5f,.5f);
                rect.pivot=new Vector2(.5f,.5f);
                int cases=0;
                foreach(string logical in new[]{"بازیکن ایرانی ۱۲۳","۱۲۳٫۴٪"})
                {
                    LegacyPersianFont.Assign(label,font,FontStyle.Normal,logical);
                    Need(LegacyPersianVisual.TryShape(logical,out var candidate)&&label.KeepWholeRun&&
                        label.font==font&&label.text==candidate,"shaped-font-route");
                    string full=label.text;
                    // Request the whole glyph vocabulary before sampling UVs
                    // so switching to the marker does not itself introduce a
                    // new glyph to the dynamic font atlas.
                    font.RequestCharactersInTexture(full+"…",label.fontSize,FontStyle.Normal);
                    rect.sizeDelta=new Vector2(1024,128);
                    float fullWidth=label.preferredWidth;
                    float fullHeight=label.preferredHeight;
                    label.text="…";
                    float markerWidth=label.preferredWidth;
                    Need(fullWidth>markerWidth+12&&markerWidth>0&&fullHeight>0&&
                        !float.IsInfinity(fullWidth)&&!float.IsInfinity(fullHeight),"unexpected-font-metrics");
                    var wide=new Vector2(fullWidth+32,fullHeight+32);
                    // Use the real imported font metrics, not guessed pixel
                    // widths. Select a rect that holds the omission marker
                    // but not the complete visual line.
                    var narrow=new Vector2(markerWidth+8,fullHeight+12);
                    rect.sizeDelta=narrow;
                    var marker=label.CaptureQaVertices();
                    Need(marker.Length>0,"omission-marker-not-visible");
                    label.text=full;
                    rect.sizeDelta=wide;
                    var complete=label.CaptureQaVertices();
                    Need(complete.Length>marker.Length&&label.text==full,"complete-wide-line-not-visible");
                    rect.sizeDelta=narrow;
                    var omitted=label.CaptureQaVertices();
                    Need(SameGeometry(marker,omitted)&&label.text==full,"wrapped-or-partial-run-not-replaced");
                    rect.sizeDelta=Vector2.one;
                    Need(label.CaptureQaVertices().Length==0&&label.text==full,"unfittable-marker-not-hidden");
                    rect.sizeDelta=wide;
                    Need(SameGeometry(complete,label.CaptureQaVertices())&&label.text==full,"wide-line-not-restored");
                    cases++;
                }
                // A failed bounded Persian word routes to explicit approved
                // fallback. Ordinary text must no longer use the mesh fence.
                LegacyPersianFont.Assign(label,font,FontStyle.Normal,"علی\u200dرضا","Approved");
                rect.sizeDelta=new Vector2(240,64);
                Need(!label.KeepWholeRun&&label.text=="Approved"&&label.CaptureQaVertices().Length>0,
                    "approved-fallback-not-restored");
                return cases+1;
            }
            finally{UnityEngine.Object.DestroyImmediate(node);}
        }
    }
}
#endif
