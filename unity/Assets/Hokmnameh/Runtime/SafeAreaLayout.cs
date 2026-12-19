using System;

namespace Hokmnameh.Unity
{
    public readonly struct SafeAreaFrame
    {
        public readonly float X, Y, Width, Height, Scale;
        public SafeAreaFrame(float x, float y, float width, float height, float scale)
        { X = x; Y = y; Width = width; Height = height; Scale = scale; }
    }

    public readonly struct SafeScreenBounds
    {
        public readonly float Left, Bottom, Right, Top;
        public SafeScreenBounds(float left, float bottom, float right, float top)
        { Left = left; Bottom = bottom; Right = right; Top = top; }
    }

    public static class SafeAreaLayout
    {
        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        // Accept an overlap with the current viewport during resizing. If Unity has not
        // supplied a usable safe rectangle, callers should skip the UI, not use unsafe edges.
        public static bool TryClip(float screenWidth, float screenHeight, float safeX, float safeY,
            float safeWidth, float safeHeight, out SafeScreenBounds bounds)
        {
            bounds = default;
            if (!Finite(screenWidth) || !Finite(screenHeight) || screenWidth < 1f || screenHeight < 1f ||
                !Finite(safeX) || !Finite(safeY) || !Finite(safeWidth) || !Finite(safeHeight) ||
                safeWidth < 1f || safeHeight < 1f)
                return false;

            float safeRight = safeX + safeWidth, safeTop = safeY + safeHeight;
            if (!Finite(safeRight) || !Finite(safeTop)) return false;
            float left = Math.Max(0f, safeX), bottom = Math.Max(0f, safeY);
            float right = Math.Min(screenWidth, safeRight), top = Math.Min(screenHeight, safeTop);
            if (right - left < 1f || top - bottom < 1f) return false;
            bounds = new SafeScreenBounds(left, bottom, right, top);
            return true;
        }

        public static bool TryCreate(float screenWidth, float screenHeight, float safeX, float safeY,
            float safeWidth, float safeHeight, out SafeAreaFrame frame)
        {
            frame = default;
            if (!TryClip(screenWidth, screenHeight, safeX, safeY, safeWidth, safeHeight, out var bounds))
                return false;
            frame = ToGuiFrame(screenHeight, bounds);
            return true;
        }

        // Keep clipping/physical geometry available to QA even when it is
        // too small for interaction. Game and menu presentation use this gate.
        public static bool TryCreateInteractive(float screenWidth, float screenHeight, float safeX, float safeY,
            float safeWidth, float safeHeight, float dpi, out SafeAreaFrame frame)
        {
            if (TryCreate(screenWidth, screenHeight, safeX, safeY, safeWidth, safeHeight, out frame)
                && HandGridPolicy.CanFitSingleTarget(frame, dpi)) return true;
            frame = default;
            return false;
        }

        // Retain the strict form for callers with prevalidated screen geometry.
        public static SafeAreaFrame Create(float screenWidth, float screenHeight, float safeX, float safeY,
            float safeWidth, float safeHeight)
        {
            if (!TryClip(screenWidth, screenHeight, safeX, safeY, safeWidth, safeHeight, out var bounds) ||
                safeWidth < 280 || safeHeight < 300 || bounds.Left != safeX || bounds.Bottom != safeY ||
                bounds.Right != safeX + safeWidth || bounds.Top != safeY + safeHeight)
                throw new ArgumentOutOfRangeException(nameof(safeWidth));
            return ToGuiFrame(screenHeight, bounds);
        }

        private static SafeAreaFrame ToGuiFrame(float screenHeight, SafeScreenBounds bounds)
        {
            float width = bounds.Right - bounds.Left, height = bounds.Top - bounds.Bottom;
            float scale = Math.Min(width / 540f, height / 950f);
            float contentWidth = Math.Min(width / scale - 36f, 720f);
            // Screen.safeArea uses bottom-left coordinates; IMGUI uses top-left coordinates.
            return new SafeAreaFrame(bounds.Left / scale + (width / scale - contentWidth) * .5f,
                (screenHeight - bounds.Top) / scale + 20f, contentWidth, height / scale - 40f, scale);
        }
    }
}
