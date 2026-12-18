using System;

namespace Hokmnameh.Unity
{
    // Presentation-only draft. It neither knows the deck nor confirms a cut.
    internal static class CutDraftPolicy
    {
        internal const int Initial=26;
        internal static bool CanEdit(string scope,bool authorityFreshAndPermitted,bool localCutter,bool uiEnabled)=>
            !string.IsNullOrWhiteSpace(scope)&&authorityFreshAndPermitted&&localCutter&&uiEnabled;
        internal static int Clamp(int index)=>Math.Max(1,Math.Min(51,index));
        internal static int FromGrip(double left,double right,double pointer,int previous)
        {
            if(double.IsNaN(left)||double.IsNaN(right)||double.IsNaN(pointer)||
                double.IsInfinity(left)||double.IsInfinity(right)||double.IsInfinity(pointer)||right<=left)
                return Clamp(previous);
            double fraction=Math.Max(0d,Math.Min(1d,(pointer-left)/(right-left)));
            return Clamp((int)Math.Round(1+50*fraction,MidpointRounding.ToEven));
        }
        internal static bool MaySend(string scope,bool authorityFreshAndPermitted,bool localCutter,bool uiEnabled,int draft)=>
            CanEdit(scope,authorityFreshAndPermitted,localCutter,uiEnabled)&&draft>=1&&draft<=51;
    }
}
