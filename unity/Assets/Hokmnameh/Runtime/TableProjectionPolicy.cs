using System;

namespace Hokmnameh.Unity
{
    // Engine-independent visual geometry. Never a card/turn/hit-test authority.
    internal static class TableProjectionPolicy
    {
        internal const float ElevationDegrees=75f;
        private static readonly float Depth=.65f*(float)Math.Cos(ElevationDegrees*Math.PI/180d);
        internal static readonly float Foreshortening=(float)Math.Sin(ElevationDegrees*Math.PI/180d);
        internal static float WidthAt(float depth)=>(1f-Depth)/(1f-Depth*(2f*depth-1f));
        internal static (float X,float Y) Project(float centerX,float centerY,float width,float height,float x,float y)=>
            (centerX+(x-.5f)*width*WidthAt(y),centerY+(y-.5f)*height*Foreshortening);
    }
}
