using System;
using UnityEngine;

namespace Hokmnameh.Unity
{
    internal sealed class AvatarBadge
    {
        public void Draw(Rect frame, int avatar)
        {
            GUI.Box(frame, GUIContent.none);
            GUI.DrawTexture(new Rect(frame.x+5,frame.y+5,frame.width-10,frame.height-10),
                StarterAvatarPreview.Get(avatar),ScaleMode.ScaleToFit,true);
        }
    }
    internal sealed class NameBadge
    {
        private GUIStyle _rtlStyle, _ltrStyle;

        public void Draw(Rect frame, string value, bool rtl, MatchStatusFa labels)
        {
            GUI.Box(frame, GUIContent.none);
            if (rtl && string.IsNullOrWhiteSpace(value) &&
                labels.TryDraw(frame, GUI.skin.label.normal.textColor, "guest")) return;
            _rtlStyle ??= CreateStyle(TextAnchor.MiddleRight);
            _ltrStyle ??= CreateStyle(TextAnchor.MiddleLeft);
            // Nicknames are user data, not translated or reversed in the HUD.
            var style = rtl ? _rtlStyle : _ltrStyle;
            var full = ProfileHudText.Nickname(value, rtl);
            var display = ProfileHudText.FitNickname(value, rtl,
                text => style.CalcSize(new GUIContent(text)).x <= frame.width);
            GUI.Label(frame, new GUIContent(display, full), style);
        }

        private static GUIStyle CreateStyle(TextAnchor anchor) => new GUIStyle(GUI.skin.label)
        {
            alignment = anchor,
            fontSize = 17,
            padding = new RectOffset(8, 8, 2, 2),
            clipping = TextClipping.Clip,
            richText = false
        };
    }

    internal sealed class ProfileStatBadge
    {
        private readonly string _label;
        private GUIStyle _style;

        public ProfileStatBadge(string label) { _label = label; }

        public void Draw(Rect frame, int value, bool rtl, MatchStatusFa labels)
        {
            GUI.Box(frame, GUIContent.none);
            bool level = _label == "level";
            int display = Math.Max(level ? 1 : 0, value);
            if (rtl)
            {
                string digits = display.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var parts = new string[digits.Length + 1];
                parts[0] = _label;
                for (int i = 0; i < digits.Length; i++) parts[i + 1] = "d" + digits[digits.Length - 1 - i];
                if (labels.TryDraw(frame, GUI.skin.label.normal.textColor, parts)) return;
            }
            _style ??= new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontSize = 16 };
            GUI.Label(frame, level ? ProfileHudText.Level(display, false) : ProfileHudText.Reputation(display, false), _style);
        }
    }

    // One reusable row for lobby and play. The four badges have independent data sources.
    internal sealed class PlayerHeader
    {
        private readonly AvatarBadge _avatar=new AvatarBadge();
        private readonly NameBadge _name=new NameBadge();
        private readonly ProfileStatBadge _level = new ProfileStatBadge("level");
        private readonly ProfileStatBadge _reputation = new ProfileStatBadge("reputation");
        private readonly MatchStatusFa _labels = new MatchStatusFa("ProfileHudFa", 2f);

        public void Draw(string nickname,string avatarId,int? level,int? reputation,bool rtl)
        {
            var area=GUILayoutUtility.GetRect(0,68,GUILayout.ExpandWidth(true));
            if (Event.current.type != EventType.Repaint || area.width < 280) return;
            var layout=ProfileHudLayout.CreateResponsive(area.width,rtl,level.HasValue,reputation.HasValue);
            Rect At(HudRect r) => new Rect(area.x+r.X,area.y+r.Y,r.Width,r.Height);
            var number=StarterAvatarId.ParseOrDefault(avatarId);
            _avatar.Draw(At(layout.Avatar),number);
            _name.Draw(At(layout.Name),nickname,rtl,_labels);
            if (level is int knownLevel) _level.Draw(At(layout.Level),knownLevel,rtl,_labels);
            if (reputation is int knownReputation) _reputation.Draw(At(layout.Reputation),knownReputation,rtl,_labels);
        }
    }
}
