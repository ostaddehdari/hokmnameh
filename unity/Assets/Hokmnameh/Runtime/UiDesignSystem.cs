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
        public const uint CardPaper = 0xFAEFD5;
        public const uint UnavailableCardPaper = 0xA9B8B1;
        public const uint CardDarkInk = 0x162328;
        // Keep red rank and suit legible even on the muted, unavailable face.
        public const uint CardRedInk = 0x781A2C;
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

    public readonly struct HandGridLayout
    {
        public readonly int Columns;
        public readonly float CardHeight, TargetPixels;
        internal HandGridLayout(int columns, float cardHeight, float targetPixels)
        { Columns = columns; CardHeight = cardHeight; TargetPixels = targetPixels; }
    }

    // Shared geometry for the Unity hand. DPI is only an OS-reported estimate;
    // unknown or implausible values use a reference-pixel fallback, not a device claim.
    public static class HandGridPolicy
    {
        private const float Spacing = 8f, SideAllowance = 28f;
        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        public static float TargetPixels(float dpi)
        {
            float target = UiDesignSystem.MinimumTouchDp;
            if (Finite(dpi) && dpi >= 80f && dpi <= 640f)
                target = Math.Max(target, UiDesignSystem.MinimumTouchDp * dpi / 160f);
            return target;
        }

        // Necessary, not sufficient, for a usable device UI. Refuse an
        // interactive viewport that cannot hold even one physical hit target,
        // including the hand's existing horizontal scroll/gap allowance.
        public static bool CanFitSingleTarget(SafeAreaFrame frame, float dpi)
        {
            if (!Finite(frame.X) || !Finite(frame.Y) || !Finite(frame.Width) ||
                !Finite(frame.Height) || !Finite(frame.Scale) || frame.Scale <= 0f) return false;
            double target = TargetPixels(dpi);
            return (frame.Width - SideAllowance - Spacing) * (double)frame.Scale >= target
                && frame.Height * (double)frame.Scale >= target;
        }

        public static bool CanFitSingleTarget(SafeScreenBounds bounds, float dpi)
        {
            double target = TargetPixels(dpi);
            return Finite(bounds.Left) && Finite(bounds.Right) && Finite(bounds.Bottom) && Finite(bounds.Top)
                && (double)bounds.Right - bounds.Left >= target && (double)bounds.Top - bounds.Bottom >= target;
        }

        public static HandGridLayout Create(SafeAreaFrame frame, int count, float dpi)
        {
            float target = TargetPixels(dpi);
            if (!(frame.Scale > 0f) || float.IsInfinity(frame.Scale) ||
                !(frame.Width > 0f) || float.IsInfinity(frame.Width))
                return new HandGridLayout(1, 58f, target);
            float cell = Math.Max(56f, target / frame.Scale) + Spacing;
            int capacity = (int)Math.Max(1f, Math.Min(7f, Math.Floor((frame.Width - SideAllowance) / cell)));
            count = Math.Max(0, Math.Min(13, count));
            int rows = count > 0 ? (count + capacity - 1) / capacity : 1;
            int columns = Math.Max(1, (count + rows - 1) / rows);
            // The surrounding match screen scrolls vertically. Do not cap the
            // height below the target when a narrow/short viewport scales down.
            float height = Math.Max(58f, target / frame.Scale);
            return new HandGridLayout(columns, height, target);
        }

        public static int HandIndex(int start, int offset, int columns, int count, bool rightToLeft)
        {
            if (start < 0 || offset < 0 || columns < 1 || offset >= columns || count < 0) return -1;
            long index = (long)start + (rightToLeft ? columns - 1 - offset : offset);
            return index < count ? (int)index : -1;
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
            out SafeScreenBounds bounds, out bool visible, float dpi = 0f)
        {
            visible = SafeAreaLayout.TryClip(w, h, x, y, sw, sh, out bounds)
                && HandGridPolicy.CanFitSingleTarget(bounds, dpi);
            if (!visible) bounds = default;
            bool changed = !initialized || visible != valid || width != w || height != h
                || (visible && (bounds.Left != previous.Left || bounds.Right != previous.Right
                    || bounds.Bottom != previous.Bottom || bounds.Top != previous.Top));
            initialized = true; valid = visible; width = w; height = h; previous = bounds;
            return changed;
        }
    }
}
