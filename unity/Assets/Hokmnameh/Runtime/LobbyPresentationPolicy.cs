using System.Globalization;
using System.Collections.Generic;

namespace Hokmnameh.Unity
{
    // Display-only text contract across own profile, approved Royal metadata
    // and public social projections. Preserve Persian joiners and valid Unicode
    // scalar pairs; hide invisible direction overrides, malformed fragments,
    // line breaks and markup instead of allowing ambiguous visual/spoken labels.
    internal static class DisplayLabelPolicy
    {
        internal static bool IsSafe(string value,int limit)
        {
            if(string.IsNullOrWhiteSpace(value)||limit<1||value.Length>limit)return false;
            bool visibleBase=false;
            for(int i=0;i<value.Length;i++)
            {
                char c=value[i];
                if(c=='<'||c=='>'||char.IsControl(c)||c=='\u2028'||c=='\u2029')return false;
                if(char.IsLowSurrogate(c))return false;
                if(char.IsHighSurrogate(c)&&(i+1>=value.Length||!char.IsLowSurrogate(value[i+1])))return false;
                UnicodeCategory category=CharUnicodeInfo.GetUnicodeCategory(value,i);
                if(c=='\u200c'||c=='\u200d')
                {
                    if(i==0||i==value.Length-1||char.IsWhiteSpace(value[i-1])||char.IsWhiteSpace(value[i+1])||
                       value[i-1]=='\u200c'||value[i-1]=='\u200d'||value[i+1]=='\u200c'||value[i+1]=='\u200d')return false;
                }
                else if(category==UnicodeCategory.Format)return false;
                // Known blank glyphs are not visible content, even when classified as letters/symbols.
                // Keep combining marks, internal joiners and supplementary symbols in actual labels.
                else if(c!='\u115f'&&c!='\u1160'&&c!='\u2800'&&c!='\u3164'&&c!='\uffa0'&&
                        category!=UnicodeCategory.NonSpacingMark&&category!=UnicodeCategory.SpacingCombiningMark&&
                        category!=UnicodeCategory.EnclosingMark&&category!=UnicodeCategory.SpaceSeparator&&
                        category!=UnicodeCategory.OtherNotAssigned&&category!=UnicodeCategory.PrivateUse)
                    visibleBase=true;
                if(char.IsHighSurrogate(c))i++;
            }
            return visibleBase;
        }
    }

    public static class LobbyPresentationPolicy
    {
        public const string UnknownValue = "—";
        public static string[] MetricLabels() => new[] { "Cup", "League", "Coins", "Diamonds", "Missions" };

        // A server-owned display value is never a localization key, even if it
        // spells the same word as a fixed label (e.g. a nickname of 'Blocked').
        internal static bool CanUseUiLabelAtlas(bool persian,bool literal)=>persian&&!literal;
        internal static string ResolveUiLabel(string value,bool persian,bool literal,IReadOnlyDictionary<string,string> translations)
            =>CanUseUiLabelAtlas(persian,literal)&&translations!=null&&translations.TryGetValue(value,out var translated)?translated:value;

        // Preserve external selection only when no modal owns keyboard focus.
        // When a modal is open, neither a background button nor any external
        // event-system control can retain selection.
        public static bool KeepSelection(bool modalOpen, bool insideLobby, bool insideActiveModal, bool interactable)
            => modalOpen ? insideActiveModal && interactable : !insideLobby || interactable;

        // A native callback can race modal recreation or the OS safe-area state.
        public static bool CanInvokeAccessibility(bool currentHierarchy, bool activeModal, bool activeControl,
            bool interactable, bool assistiveActive) =>
            currentHierarchy && activeModal && activeControl && interactable && assistiveActive;

        // Decorative previews snap to the completed state on reduced motion,
        // invalid preferences or clock anomalies. No gameplay authority here.
        public static float MotionPreviewFraction(int preference, double elapsed, double duration)
        {
            if (DealAnimationTimeline.NormalizeSpeed(preference)==0 ||
                double.IsNaN(elapsed) || double.IsInfinity(elapsed) || elapsed < 0 ||
                double.IsNaN(duration) || double.IsInfinity(duration) || duration <= 0) return 1f;
            return elapsed >= duration ? 1f : (float)(elapsed / duration);
        }

        // All social input paths, including delayed native text-input notifications,
        // must still belong to the same rendered query AND data object.
        public static bool CanInvokeSocialControl(bool currentHierarchy, bool activeModal, bool activeControl,
            bool interactable, bool sameQuery, bool sameData) =>
            currentHierarchy && activeModal && activeControl && interactable && sameQuery && sameData;

        public static bool CanInvokeModalAction(bool currentHierarchy, bool activeModal, bool activeControl) =>
            currentHierarchy && activeModal && activeControl;
    }
}
