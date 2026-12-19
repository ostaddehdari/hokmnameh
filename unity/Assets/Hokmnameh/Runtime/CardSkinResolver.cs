using UnityEngine;

namespace Hokmnameh.Unity
{
    internal readonly struct CardBackPalette
    {
        public readonly Color32 Edge, Field, Inlay;
        public readonly Texture2D Mark;
        public CardBackPalette(Color32 edge, Color32 field, Color32 inlay, Texture2D mark = null)
        { Edge = edge; Field = field; Inlay = inlay; Mark = mark; }
    }

    // Local, unbranded presentation only. No account, room, seed, card ID or random values.
    internal sealed class CardSkinResolver
    {
        private const string Preference = "Hokmnameh.CardBack";
        private readonly MatchStatusFa _labels = new MatchStatusFa("CardBackOptionsFa");
        private static readonly CardBackPalette Classic = new CardBackPalette(
            new Color32(239, 191, 107, 255), new Color32(32, 77, 76, 255), new Color32(146, 174, 151, 255));
        private static readonly CardBackPalette Lapis = new CardBackPalette(
            new Color32(221, 193, 139, 255), new Color32(37, 57, 110, 255), new Color32(167, 193, 244, 255));
        private int _choice;

        public CardBackPalette Back => _choice == 1 ? Lapis : Classic;
        internal bool HasCustomBack => _choice != 0;

        public void Load() => _choice = PlayerPrefs.GetInt(Preference, 0) == 1 ? 1 : 0;

        public void DrawOption(GUIStyle text, bool rtl)
        {
            var heading = GUILayoutUtility.GetRect(0f, 35f, GUILayout.ExpandWidth(true));
            var choices = GUILayoutUtility.GetRect(0f, 104f, GUILayout.ExpandWidth(true));
            if (Event.current.type == EventType.Repaint &&
                !(rtl && _labels.TryDraw(heading, text.normal.textColor, "heading")))
                GUI.Label(heading, "Card backs · On this device only", text);

            const float gap = 8f;
            float width = (choices.width - gap) * .5f;
            if (width <= 0f) return;
            DrawChoice(new Rect(rtl ? choices.center.x + gap * .5f : choices.x, choices.y,
                width, choices.height), 0, Classic, "classic", "Classic", text, rtl);
            DrawChoice(new Rect(rtl ? choices.x : choices.center.x + gap * .5f, choices.y,
                width, choices.height), 1, Lapis, "lapis", "Lapis", text, rtl);
        }

        private void DrawChoice(Rect area, int choice, CardBackPalette palette, string key, string name,
            GUIStyle text, bool rtl)
        {
            if (GUI.Button(area, GUIContent.none) && _choice != choice)
            {
                _choice = choice;
                PlayerPrefs.SetInt(Preference, choice);
                PlayerPrefs.Save();
            }
            if (Event.current.type != EventType.Repaint) return;

            CardBackPainter.Draw(new Rect(area.center.x - 16f, area.y + 7f, 32f, 44f), palette);
            var nameArea = new Rect(area.x, area.y + 52f, area.width, 23f);
            if (!(rtl && _labels.TryDraw(nameArea, text.normal.textColor, key)))
                GUI.Label(nameArea, name, text);
            if (_choice != choice) return;

            // Selection is signaled by a word as well as color.
            var selected = new Rect(area.x, area.y + 76f, area.width, 21f);
            if (!(rtl && _labels.TryDraw(selected, palette.Edge, "selected")))
                GUI.Label(selected, "Selected", text);
            var previous = GUI.color;
            GUI.color = palette.Edge;
            GUI.DrawTexture(new Rect(area.x + 7f, area.yMax - 5f, Mathf.Max(0f, area.width - 14f), 2f),
                Texture2D.whiteTexture);
            GUI.color = previous;
        }
    }

    // One small alpha mask shared by lobby headers and the uniform card backs.
    internal static class HokmOrnament
    {
        private static Texture2D _rosette;
        private static bool _loaded;
        public static Texture2D Rosette
        {
            get
            {
                if (!_loaded)
                {
                    _rosette = Resources.Load<Texture2D>("Hokmnameh/HokmRosette");
                    _loaded = true;
                }
                return _rosette;
            }
        }
    }

    internal static class CardBackPainter
    {
        // All callers draw the same back; the painter cannot tell one card from another.
        public static void Draw(Rect rect, CardBackPalette palette, bool wideDeck = false)
        {
            if (Event.current.type != EventType.Repaint || rect.width < 5f || rect.height < 5f) return;
            Color previous = GUI.color;
            Fill(rect, palette.Edge);
            Fill(new Rect(rect.x + 2, rect.y + 2, rect.width - 4, rect.height - 4), palette.Field);
            if (wideDeck && rect.width >= 24f)
                Fill(new Rect(rect.x + 9, rect.center.y - 1, rect.width - 18, 2), palette.Inlay);
            else if (rect.width >= 14f && rect.height >= 18f)
            {
                var inlay = palette.Mark != null ? palette.Mark : HokmOrnament.Rosette;
                if (inlay != null)
                {
                    float size = Mathf.Min(rect.width - 6f, rect.height * .44f);
                    GUI.color = palette.Mark != null ? Color.white : palette.Inlay;
                    GUI.DrawTexture(new Rect(rect.center.x - size / 2f, rect.center.y - size / 2f, size, size), inlay,
                        palette.Mark != null ? ScaleMode.ScaleToFit : ScaleMode.StretchToFill);
                }
                else
                {
                    Fill(new Rect(rect.center.x - 3, rect.center.y - 1, 6, 2), palette.Inlay);
                    Fill(new Rect(rect.center.x - 1, rect.center.y - 3, 2, 6), palette.Inlay);
                }
            }
            GUI.color = previous;
        }

        private static void Fill(Rect area, Color tint)
        {
            GUI.color = tint;
            GUI.DrawTexture(area, Texture2D.whiteTexture);
        }
    }
}
