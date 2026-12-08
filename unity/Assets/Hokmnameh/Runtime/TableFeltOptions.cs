using UnityEngine;

namespace Hokmnameh.Unity
{
    internal enum TableFeltTheme { Green, Lapis }

    internal readonly struct TableFeltPalette
    {
        public readonly Color32 Rim, Accent, Border, Far, Near;

        public TableFeltPalette(Color32 rim, Color32 accent, Color32 border, Color32 far, Color32 near)
        { Rim = rim; Accent = accent; Border = border; Far = far; Near = near; }
    }

    // Device-only table surface, independent of card back and account state.
    internal sealed class TableFeltOptions
    {
        private const string Preference = "Hokmnameh.TableFelt";
        private static readonly TableFeltPalette Green = new TableFeltPalette(
            new Color32(102, 69, 49, 255), new Color32(181, 139, 86, 255),
            new Color32(28, 62, 57, 255), new Color32(21, 64, 59, 255), new Color32(31, 79, 67, 255));
        private static readonly TableFeltPalette Lapis = new TableFeltPalette(
            new Color32(71, 61, 58, 255), new Color32(176, 150, 103, 255),
            new Color32(34, 52, 86, 255), new Color32(23, 45, 80, 255), new Color32(33, 59, 98, 255));

        private readonly MatchStatusFa _labels = new MatchStatusFa("TableFeltOptionsFa");
        public TableFeltTheme Current { get; private set; }

        public void Load() =>
            Current = PlayerPrefs.GetString(Preference, "green") == "lapis" ? TableFeltTheme.Lapis : TableFeltTheme.Green;

        public static TableFeltPalette Palette(TableFeltTheme theme) => theme == TableFeltTheme.Lapis ? Lapis : Green;

        public void DrawOption(GUIStyle text, bool rtl)
        {
            var title = GUILayoutUtility.GetRect(0f, 35f, GUILayout.ExpandWidth(true));
            Label(title, "heading", "Table color · On this device only", text, rtl, text.normal.textColor);
            GUILayout.BeginHorizontal();
            DrawChoice(rtl ? TableFeltTheme.Lapis : TableFeltTheme.Green, text, rtl);
            DrawChoice(rtl ? TableFeltTheme.Green : TableFeltTheme.Lapis, text, rtl);
            GUILayout.EndHorizontal();
        }

        private void DrawChoice(TableFeltTheme theme, GUIStyle text, bool rtl)
        {
            string key = theme == TableFeltTheme.Lapis ? "lapis" : "green";
            var area = GUILayoutUtility.GetRect(0f, 83f, GUILayout.ExpandWidth(true));
            if (GUI.Button(area, GUIContent.none) && Current != theme)
            {
                Current = theme;
                PlayerPrefs.SetString(Preference, key);
                PlayerPrefs.Save();
            }
            if (Event.current.type != EventType.Repaint || area.width < 18f) return;
            var palette = Palette(theme);
            float width = Mathf.Min(70f, area.width - 12f);
            var swatch = new Rect(area.center.x - width * .5f, area.y + 7f, width, 22f);
            var old = GUI.color;
            GUI.color = palette.Accent;
            GUI.DrawTexture(swatch, Texture2D.whiteTexture);
            GUI.color = palette.Near;
            GUI.DrawTexture(new Rect(swatch.x + 2, swatch.y + 2, swatch.width - 4, swatch.height - 4), Texture2D.whiteTexture);
            GUI.color = old;

            Label(new Rect(area.x, area.y + 34f, area.width, 22f), key,
                theme == TableFeltTheme.Lapis ? "Lapis" : "Green", text, rtl, text.normal.textColor);
            if (Current == theme)
                Label(new Rect(area.x, area.y + 57f, area.width, 20f), "selected", "Selected", text, rtl, palette.Accent);
        }

        private void Label(Rect area, string key, string english, GUIStyle text, bool rtl, Color tint)
        {
            if (Event.current.type != EventType.Repaint) return;
            if (!(rtl && _labels.TryDraw(area, tint, key))) GUI.Label(area, english, text);
        }
    }
}
