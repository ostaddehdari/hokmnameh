using System;
using UnityEngine;

namespace Hokmnameh.Unity
{
    // The operator bundles this catalog with the scene after reviewing the art.
    // The match API supplies an opaque key; it cannot choose a URL, texture,
    // layout, font, action, or shader.
    [CreateAssetMenu(menuName = "Hokmnameh/Sponsored Skin Catalog")]
    public sealed class SponsoredSkinCatalog : ScriptableObject
    {
        [Serializable]
        private sealed class Entry
        {
            public string skinId;
            public Texture2D mark;
            public Color32 accent = new Color32(198, 164, 120, 255);
        }

        [SerializeField] private Entry[] entries = Array.Empty<Entry>();

        internal SponsoredSkinArtwork Resolve(string id)
        {
            if (!ValidSkinId(id) || entries == null) return null;
            Entry found = null;
            foreach (var entry in entries)
            {
                if (entry == null || !string.Equals(entry.skinId, id, StringComparison.Ordinal)) continue;
                if (found != null) return null;
                found = entry;
            }
            if (found == null || found.mark == null || found.mark.width > 512 || found.mark.height > 512)
                return null;
            var accent = found.accent;
            return new SponsoredSkinArtwork(found.mark, new Color32(accent.r, accent.g, accent.b, 255));
        }

        internal static bool ValidSkinId(string value)
        {
            if (value == null || value.Length is < 1 or > 64) return false;
            foreach (char c in value)
                if (c is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' or '.'))
                    return false;
            return true;
        }
    }

    internal sealed class SponsoredSkinArtwork
    {
        private readonly Texture2D _mark;
        private readonly Color32 _accent;

        internal SponsoredSkinArtwork(Texture2D mark, Color32 accent)
        { _mark = mark; _accent = accent; }

        internal CardBackPalette WithMark(CardBackPalette baseBack) =>
            new CardBackPalette(Color32.Lerp(baseBack.Edge, _accent, .4f), baseBack.Field, baseBack.Inlay, _mark);

        internal void DrawOuterCardTrim(Rect face)
        {
            // Trim is outside the actual card. Paper, rank, suit glyph and
            // winning/selected outlines all keep their original pixels.
            var old = GUI.color;
            GUI.color = _accent;
            GUI.DrawTexture(new Rect(face.x + 5f, face.yMax + 1f, face.width - 10f, 2f), Texture2D.whiteTexture);
            GUI.color = old;
        }

        internal void DrawFeltMark(Rect surface)
        {
            // Left rail only. On small tables the mark is omitted rather than
            // reducing the free area for the labels, cards or cut command.
            if (surface.width < 260f || surface.height < 120f) return;
            var old = GUI.color;
            GUI.color = new Color(1f, 1f, 1f, .52f);
            GUI.DrawTexture(new Rect(surface.x + 7f, surface.center.y - 9f, 38f, 18f), _mark, ScaleMode.ScaleToFit);
            GUI.color = old;
        }
    }

    internal sealed class SponsoredSkinPresentation
    {
        internal const string Revision = "sponsor-skin-presentation-v1";
        private readonly SponsoredSkinArtwork[] _seats;

        internal SponsoredSkinPresentation(SponsoredSkinArtwork[] seats) => _seats = seats;

        internal SponsoredSkinArtwork ForSeat(int seat) => seat is >= 0 and < 4 ? _seats[seat] : null;
    }
}
