using Hokmnameh.Core;
using UnityEngine;

namespace Hokmnameh.Unity
{
    // Draws only a card already visible to the caller. The face is a pure view
    // of the authoritative card ID; it cannot change the deck or turn state.
    internal sealed class ClassicCardFace
    {
        private const int Size = 32;
        private static readonly string[] Ranks =
            { "2", "3", "4", "5", "6", "7", "8", "9", "10", "J", "Q", "K", "A" };
        private readonly Texture2D[] _symbols = new Texture2D[4];

        internal void Draw(Rect area, int card, GUIStyle dark, GUIStyle red)
        {
            if ((uint)card >= 52u || area.width < 8f || area.height < 8f) return;
            int suit = HokmGame.SuitOf(card);
            var style = suit == (int)Suit.Hearts || suit == (int)Suit.Diamonds ? red : dark;
            bool stacked = area.width < 52f && area.height >= 44f;
            float iconSize = Mathf.Clamp(Mathf.Min(area.width * .41f, area.height * .45f), 5f, 19f);
            Rect rank, symbol;
            if (stacked)
            {
                rank = new Rect(area.x, area.y + 2f, area.width, area.height - iconSize - 7f);
                symbol = new Rect(area.center.x - iconSize * .5f, area.yMax - iconSize - 4f, iconSize, iconSize);
            }
            else
            {
                float group = Mathf.Min(50f, area.width);
                float left = area.center.x - group * .5f;
                rank = new Rect(left, area.y, group - iconSize - 2f, area.height);
                symbol = new Rect(left + group - iconSize, area.center.y - iconSize * .5f, iconSize, iconSize);
            }
            GUI.Label(rank, Ranks[HokmGame.RankOf(card) - 2], style);
            DrawSymbol(symbol, suit, style.normal.textColor);
        }

        internal void DrawSymbol(Rect symbol, int suit, Color tint)
        {
            if ((uint)suit >= (uint)_symbols.Length || symbol.width < 5f || symbol.height < 5f) return;
            var texture = _symbols[suit];
            if (texture == null) _symbols[suit] = texture = BuildSymbol((Suit)suit);
            Color old = GUI.color;
            GUI.color = tint;
            GUI.DrawTexture(symbol, texture);
            GUI.color = old;
        }

        internal void Release()
        {
            for (int i = 0; i < _symbols.Length; i++)
            {
                if (_symbols[i] != null) Object.Destroy(_symbols[i]);
                _symbols[i] = null;
            }
        }

        private static Texture2D BuildSymbol(Suit suit)
        {
            var pixels = new Color32[Size * Size];
            for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
            {
                int covered = 0;
                for (int sy = 0; sy < 2; sy++)
                for (int sx = 0; sx < 2; sx++)
                {
                    float u = (x + .25f + sx * .5f) * 2f / Size - 1f;
                    float v = (y + .25f + sy * .5f) * 2f / Size - 1f;
                    if (Inside(suit, u, v)) covered++;
                }
                pixels[y * Size + x] = new Color32(255, 255, 255, (byte)(covered * 255 / 4));
            }
            var texture = new Texture2D(Size, Size, TextureFormat.RGBA32, false)
            {
                name = "Hokm face " + suit,
                hideFlags = HideFlags.HideAndDontSave,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp
            };
            texture.SetPixels32(pixels);
            texture.Apply(false, true);
            return texture;
        }

        private static bool Inside(Suit suit, float x, float y)
        {
            float ax = Mathf.Abs(x);
            bool stem = y >= -.88f && y < -.1f &&
                ax <= Mathf.Lerp(.27f, .1f, (y + .88f) / .78f);
            switch (suit)
            {
                case Suit.Diamonds: return ax * 1.12f + Mathf.Abs(y) <= .84f;
                case Suit.Hearts: return Heart(ax, y);
                case Suit.Spades: return Heart(ax, -y - .11f) || stem;
                case Suit.Clubs: return Circle(x, y - .42f, .36f) ||
                    Circle(ax - .39f, y + .09f, .36f) || stem;
                default: return false;
            }
        }

        private static bool Heart(float absX, float y) =>
            Circle(absX - .34f, y - .29f, .37f) ||
            (y <= .28f && y >= -.8f && absX <= (y + .8f) * .63f);

        private static bool Circle(float x, float y, float radius) => x * x + y * y <= radius * radius;
    }
}
