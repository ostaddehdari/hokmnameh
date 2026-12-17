using System;

namespace Hokmnameh.Unity
{
    // UI-only design tokens. No game state, reward data, commands or RNG.
    public static class UiDesignSystem
    {
        public const uint Ink = 0x0C181B;
        public const uint Panel = 0x183233;
        public const uint Brass = 0xF1CA7E;
        public const uint Paper = 0xF8F2E2;
        public const uint Muted = 0xB3C9CA;
        public const int ReferenceWidth = 640;
        public const int ReferenceHeight = 960;
        // Provisional profiling targets, NOT measured device outcomes.
        public const int LowEndTargetFps = 30;
        public const int StandardTargetFps = 60;
        public const int LowEndUiBatches = 40;
        public const int StandardUiBatches = 60;
        public const int LowEndUiTextureMiB = 16;
        public const int StandardUiTextureMiB = 32;
        public const int MinimumTouchDp = 48;

        public static double Contrast(uint foreground, uint background)
        {
            double a = Luminance(foreground), b = Luminance(background);
            return (Math.Max(a, b) + .05) / (Math.Min(a, b) + .05);
        }

        private static double Luminance(uint rgb)
        {
            double Channel(uint value)
            {
                double x = value / 255.0;
                return x <= .04045 ? x / 12.92 : Math.Pow((x + .055) / 1.055, 2.4);
            }
            return .2126 * Channel((rgb >> 16) & 255)
                 + .7152 * Channel((rgb >> 8) & 255)
                 + .0722 * Channel(rgb & 255);
        }
    }

    // Fail-closed geometry cache: a cutout change can occur at identical viewport size.
    // A first, invalid, changed or recovered rectangle must be applied to the canvas.
    public sealed class LobbySafeAreaState
    {
        private bool initialized;
        private bool valid;
        private SafeScreenBounds previous;
        private int width, height;

        public bool Refresh(int w, int h, float x, float y, float sw, float sh,
            out SafeScreenBounds bounds, out bool visible)
        {
            visible = SafeAreaLayout.TryClip(w, h, x, y, sw, sh, out bounds);
            bool changed = !initialized || visible != valid || width != w || height != h
                || (visible && (bounds.Left != previous.Left || bounds.Right != previous.Right
                    || bounds.Bottom != previous.Bottom || bounds.Top != previous.Top));
            initialized = true; valid = visible; width = w; height = h; previous = bounds;
            return changed;
        }
    }
}
