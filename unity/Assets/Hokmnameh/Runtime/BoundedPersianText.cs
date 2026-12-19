using UnityEngine;
using UnityEngine.UI;

namespace Hokmnameh.Unity
{
    // Only the already-shaped, BMP visual run is single-line. Ordinary
    // fallback copy and static UI labels retain standard Text behaviour.
    // Inspect the actual generated layout at each canvas rebuild (including
    // a rect resize), not guessed dp or character width.
    internal sealed class BoundedPersianText : Text
    {
        private bool keepWholeRun;
        internal bool KeepWholeRun
        {
            get=>keepWholeRun;
            set
            {
                if(keepWholeRun==value)return;
                keepWholeRun=value;
                SetVerticesDirty();
            }
        }

        protected override void OnPopulateMesh(VertexHelper mesh)
        {
            if(!keepWholeRun){base.OnPopulateMesh(mesh);return;}
            mesh.Clear();
            if(font==null||string.IsNullOrEmpty(m_Text))return;
            base.OnPopulateMesh(mesh);
            if(WholeMesh(mesh,m_Text.Length))return;

            // Do not publish half a nickname, number or visually reversed
            // multi-line label. Render a distinct omission marker in the
            // same local font, without changing the registered Text value.
            // If even that cannot fit, keep the mesh empty.
            string original=m_Text;
            try
            {
                mesh.Clear();
                if(!font.HasCharacter('…'))return;
                m_Text="…";
                cachedTextGenerator.Invalidate();
                base.OnPopulateMesh(mesh);
                if(!WholeMesh(mesh,1))mesh.Clear();
            }
            finally
            {
                m_Text=original;
                cachedTextGenerator.Invalidate();
            }
        }

#if UNITY_EDITOR
        // Explicit editor-only preflight of the same mesh path as the
        // real Graphic. No alternate synthetic renderer or player hook.
        internal UIVertex[] CaptureQaVertices()
        {
            using(var mesh=new VertexHelper())
            {
                OnPopulateMesh(mesh);
                var vertices=new UIVertex[mesh.currentVertCount];
                for(int i=0;i<vertices.Length;i++)mesh.PopulateUIVertex(ref vertices[i],i);
                return vertices;
            }
        }
#endif

        private bool WholeMesh(VertexHelper mesh,int expected)
        {
            var rect=GetPixelAdjustedRect();
            bool inside=mesh.currentVertCount>0&&rect.width>0&&rect.height>0;
            var vertex=new UIVertex();
            // The pixel adjustment/rounding of a glyph may move an edge
            // slightly. No clipping against other graphics is claimed here.
            const float edgeTolerance=.5f;
            for(int i=0;inside&&i<mesh.currentVertCount;i++)
            {
                mesh.PopulateUIVertex(ref vertex,i);
                var pt=vertex.position;
                inside=pt.x>=rect.xMin-edgeTolerance&&pt.x<=rect.xMax+edgeTolerance&&
                    pt.y>=rect.yMin-edgeTolerance&&pt.y<=rect.yMax+edgeTolerance;
            }
            var run=cachedTextGenerator;
            return LegacyPersianLinePolicy.WholeRun(expected,run.characterCountVisible,run.lineCount,inside);
        }
    }
}
