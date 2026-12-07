using UnityEngine;

namespace Hokmnameh.Unity
{
    internal readonly struct CardBackPalette
    {
        public readonly Color32 Edge, Field, Inlay;
        public CardBackPalette(Color32 edge, Color32 field, Color32 inlay)
        { Edge = edge; Field = field; Inlay = inlay; }
    }

    // Local, unbranded presentation only. No account, room, seed, card ID or random values.
    internal sealed class CardSkinResolver
    {
        private const string Preference = "Hokmnameh.CardBack";
        private static readonly string[] Names = { "Classic", "Lapis" };
        private static readonly CardBackPalette Classic = new CardBackPalette(
            new Color32(239, 191, 107, 255), new Color32(32, 77, 76, 255), new Color32(146, 174, 151, 255));
        private static readonly CardBackPalette Lapis = new CardBackPalette(
            new Color32(221, 193, 139, 255), new Color32(37, 57, 110, 255), new Color32(167, 193, 244, 255));
        private int _choice;

        public CardBackPalette Back => _choice == 1 ? Lapis : Classic;

        public void Load() => _choice = PlayerPrefs.GetInt(Preference, 0) == 1 ? 1 : 0;

        public void DrawOption(GUIStyle text)
        {
            GUILayout.Label("Card backs · On this device only", text, GUILayout.Height(29));
            int next = GUILayout.Toolbar(_choice, Names, GUILayout.Height(42));
            if (next != _choice && next >= 0 && next < Names.Length)
            {
                _choice = next;
                PlayerPrefs.SetInt(Preference, _choice);
                PlayerPrefs.Save();
            }
            var preview = GUILayoutUtility.GetRect(0f, 62f, GUILayout.ExpandWidth(true));
            CardBackPainter.Draw(new Rect(preview.center.x - 19, preview.center.y - 27, 38, 54), Back);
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
                var inlay = HokmOrnament.Rosette;
                if (inlay != null)
                {
                    float size = Mathf.Min(rect.width - 6f, rect.height * .44f);
                    GUI.color = palette.Inlay;
                    GUI.DrawTexture(new Rect(rect.center.x - size / 2f, rect.center.y - size / 2f, size, size), inlay);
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
