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
        private GUIStyle _rtlStyle, _ltrStyle, _persianRtlStyle, _persianLtrStyle;

        public void Draw(Rect frame, string value, bool rtl, MatchStatusFa labels)
        {
            GUI.Box(frame, GUIContent.none);
            if (rtl && string.IsNullOrWhiteSpace(value) &&
                labels.TryDraw(frame, GUI.skin.label.normal.textColor, "guest")) return;
            _rtlStyle ??= CreateStyle(TextAnchor.MiddleRight);
            _ltrStyle ??= CreateStyle(TextAnchor.MiddleLeft);
            // A nickname is logical user data. The visual adapter is limited
            // to supported single-line Persian words; never truncate a visual
            // glyph run into another apparent name.
            var style = rtl ? _rtlStyle : _ltrStyle;
            var full = ProfileHudText.Nickname(value, rtl);
            if(!DisplayLabelPolicy.IsSafe(full,64))full=LobbyPresentationPolicy.UnknownValue;
            if(LegacyPersianVisual.NeedsFont(full))
            {
                if(!LegacyPersianFont.TryVisual(full,out var visual,out var font,64))
                {
                    GUI.Label(frame,new GUIContent(LobbyPresentationPolicy.UnknownValue,full),style);
                    return;
                }
                _persianRtlStyle ??= CreateStyle(TextAnchor.MiddleRight);
                _persianLtrStyle ??= CreateStyle(TextAnchor.MiddleLeft);
                var shaped=rtl?_persianRtlStyle:_persianLtrStyle;
                shaped.font=font;
                var content=new GUIContent(visual,full);
                for(int size=17;size>=10;size--)
                {
                    shaped.fontSize=size;
                    var measured=shaped.CalcSize(content);
                    if(measured.x<=frame.width&&measured.y<=frame.height)
                    {GUI.Label(frame,content,shaped);return;}
                }
                GUI.Label(frame,new GUIContent("…",full),style);
                return;
            }
            var display = ProfileHudText.FitNickname(full, rtl,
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
            if (!(level ? ProfileHudText.IsLevelKnown(value) : ProfileHudText.IsReputationKnown(value))) return;

            _style ??= new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleCenter,
                fontSize = 16,
                padding = new RectOffset(1, 1, 0, 0),
                clipping = TextClipping.Clip,
                richText = false,
                wordWrap = false
            };
            string full = level ? ProfileHudText.Level(value, rtl) : ProfileHudText.Reputation(value, rtl);
            GUI.Label(frame, new GUIContent("", full), GUIStyle.none);

            // Keep pre-shaped Persian tokens when they have room. If the
            // complete label would be too tiny, separate the label and value.
            Color tint = GUI.skin.label.normal.textColor;
            if (rtl && labels.TryDrawAtLeast(frame, tint, .36f, ProfileHudText.AtlasStatParts(value, level))) return;
            if (!rtl && DrawFitted(frame, full, full, 16, 12)) return;

            float rowHeight = Math.Min(26f, (frame.height - 4f) / 2f);
            var labelFrame = new Rect(frame.x + 2f, frame.center.y - rowHeight, frame.width - 4f, rowHeight);
            var numberFrame = new Rect(labelFrame.x, frame.center.y, labelFrame.width, rowHeight);
            string label = ProfileHudText.StatLabel(level, rtl);
            string number = ProfileHudText.StatNumber(value, rtl);
            if (!(rtl && labels.TryDraw(labelFrame, tint, _label)))
                DrawFitted(labelFrame, label, full, 14, 9);
            if (rtl && labels.TryDrawAtLeast(numberFrame, tint, .30f,
                    ProfileHudText.AtlasStatParts(value, level, false))) return;
            if (!DrawFitted(numberFrame, number, full, 16, 9))
                DrawFitted(numberFrame, "…", full, 14, 9); // Never display a misleading partial number.
        }

        private bool DrawFitted(Rect frame, string text, string full, int largest, int smallest)
        {
            _style.font=GUI.skin.label.font;
            if(LegacyPersianVisual.NeedsFont(text))
            {
                if(!LegacyPersianFont.TryVisual(text,out var visual,out var font))return false;
                text=visual;_style.font=font;
            }
            var content = new GUIContent(text, full);
            for (int size = largest; size >= smallest; size--)
            {
                _style.fontSize = size;
                var measured = _style.CalcSize(content);
                if (measured.x > frame.width || measured.y > frame.height) continue;
                GUI.Label(frame, content, _style);
                return true;
            }
            return false;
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
            bool showLevel = ProfileHudText.IsLevelKnown(level);
            bool showReputation = ProfileHudText.IsReputationKnown(reputation);
            var layout=ProfileHudLayout.CreateResponsive(area.width,rtl,showLevel,showReputation);
            Rect At(HudRect r) => new Rect(area.x+r.X,area.y+r.Y,r.Width,r.Height);
            var number=StarterAvatarId.ParseOrDefault(avatarId);
            _avatar.Draw(At(layout.Avatar),number);
            _name.Draw(At(layout.Name),nickname,rtl,_labels);
            if (showLevel && level is int knownLevel) _level.Draw(At(layout.Level),knownLevel,rtl,_labels);
            if (showReputation && reputation is int knownReputation) _reputation.Draw(At(layout.Reputation),knownReputation,rtl,_labels);
        }
    }
}
