using System;

namespace Hokmnameh.Unity
{
    // Converts a fresh server-authorized artwork row to display text. A
    // hidden/expired view is cleared by the caller when changing profiles.
    internal static class RoyalShowcasePresentation
    {
        internal enum ContentKind { Fiction = 1, ReviewedHistorical = 2 }

        internal readonly struct Artwork
        {
            internal readonly string Title;
            internal readonly string AssetKey;
            internal readonly string Classification;

            internal Artwork(string title, string assetKey, string classification)
            {
                Title = title;
                AssetKey = assetKey;
                Classification = classification;
            }
        }

        internal static string Heading(bool rtl) => rtl ? "ویترین افتخارات" : "Showcase";
        internal static string HideLabel(bool rtl) => rtl ? "پنهان‌کردن ویترین" : "Hide showcase";

        internal static bool TryPresent(bool currentAuthorizedView, string title, string assetKey,
            ContentKind kind, bool rtl, out Artwork artwork)
        {
            artwork = default;
            if (!currentAuthorizedView || string.IsNullOrWhiteSpace(title) || title.Length > 160 ||
                !ValidAssetKey(assetKey)) return false;
            foreach (char character in title)
                // Preserve Persian joiners but reject hidden direction overrides/isolates.
                if (char.IsControl(character) || IsDirectionControl(character)) return false;

            string classification;
            switch (kind)
            {
                case ContentKind.Fiction:
                    classification = rtl ? "افسانه‌ای" : "Fiction";
                    break;
                case ContentKind.ReviewedHistorical:
                    classification = rtl ? "محتوای تاریخیِ بررسی‌شده" : "Reviewed historical content";
                    break;
                default:
                    return false;
            }

            artwork = new Artwork(title, assetKey, classification);
            return true;
        }

        private static bool IsDirectionControl(char character) =>
            character == '\u061c' || character == '\u200e' || character == '\u200f' ||
            (character >= '\u202a' && character <= '\u202e') ||
            (character >= '\u2066' && character <= '\u2069');

        private static bool ValidAssetKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Length > 128) return false;
            foreach (char character in key)
            {
                if ((character >= 'A' && character <= 'Z') || (character >= 'a' && character <= 'z') ||
                    (character >= '0' && character <= '9') || character == '_' || character == '-') continue;
                return false;
            }
            return true;
        }
    }
}
