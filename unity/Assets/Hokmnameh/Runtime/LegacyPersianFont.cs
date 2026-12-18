using UnityEngine;
using UnityEngine.UI;

namespace Hokmnameh.Unity
{
    internal static class LegacyPersianFont
    {
        private static Font _font;
        private static bool _attempted;
        internal static bool TryVisual(string logical,out string visual,out Font font,int limit=128)
        {
            font=null;visual=null;
            if(!LegacyPersianVisual.NeedsFont(logical)||!LegacyPersianVisual.TryShape(logical,out var candidate,limit))return false;
            if(!_attempted){_attempted=true;_font=Resources.Load<Font>("Hokmnameh/HokmnamehLobbySans");}
            if(_font==null)return false;
            foreach(char c in candidate)if(!_font.HasCharacter(c))return false;
            visual=candidate;font=_font;return true;
        }

        // No rich text, no mutation of the model, no OS-font dependency for
        // supported Persian labels. Unknown remains distinct from a real value.
        internal static void Assign(Text text,Font fallback,FontStyle fallbackStyle,string logical,string approvedFallback=null,int limit=128)
        {
            text.supportRichText=false;
            var bounded=text as BoundedPersianText;
            if(TryVisual(logical,out var visual,out var font,limit)&&bounded!=null)
            {bounded.KeepWholeRun=true;text.font=font;text.fontStyle=FontStyle.Normal;text.text=visual;return;}
            if(bounded!=null)bounded.KeepWholeRun=false;
            text.font=fallback;text.fontStyle=fallbackStyle;
            text.text=LegacyPersianVisual.NeedsFont(logical)?approvedFallback??LobbyPresentationPolicy.UnknownValue:logical;
        }
    }
}
