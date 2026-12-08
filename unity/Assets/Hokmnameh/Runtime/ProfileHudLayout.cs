using System;

namespace Hokmnameh.Unity
{
    // Engine-independent layout. Visual RTL changes order, while text shaping belongs to the UI renderer.
    public readonly struct HudRect
    {
        public readonly float X, Y, Width, Height;
        public HudRect(float x, float y, float width, float height)
        { X=x; Y=y; Width=width; Height=height; }
    }

    public readonly struct ProfileHudLayout
    {
        public readonly HudRect Avatar, Name, Level, Reputation;
        private ProfileHudLayout(HudRect avatar,HudRect name,HudRect level,HudRect reputation)
        { Avatar=avatar; Name=name; Level=level; Reputation=reputation; }

        // Keep the avatar and nickname in the reading direction and reserve a
        // single column for the two independent stats on constrained headers.
        // Both rows fit in the existing 68px HUD, so no extra table height is used.
        public static ProfileHudLayout CreateResponsive(float width, bool rtl, bool showLevel, bool showReputation)
        {
            if (width < 280 || float.IsNaN(width) || float.IsInfinity(width))
                throw new ArgumentOutOfRangeException(nameof(width));

            if (!showLevel || !showReputation || width >= 520)
                return Create(width, rtl, showLevel, showReputation);

            const float height = 68, avatarWidth = 68, statWidth = 84, gap = 6;
            const float rowHeight = (height-gap)/2;
            float nameWidth = width-avatarWidth-statWidth-2*gap;
            HudRect At(float x, float y, float w, float h) =>
                new HudRect(rtl ? width-x-w : x, y, w, h);

            float statX = width-statWidth;
            return new ProfileHudLayout(
                At(0, 0, avatarWidth, height),
                At(avatarWidth+gap, 0, nameWidth, height),
                At(statX, 0, statWidth, rowHeight),
                At(statX, rowHeight+gap, statWidth, rowHeight));
        }

        public static ProfileHudLayout Create(float width, bool rtl) => Create(width, rtl, true, true);

        public static ProfileHudLayout Create(float width, bool rtl, bool showLevel, bool showReputation)
        {
            if (width < 280 || float.IsNaN(width) || float.IsInfinity(width))
                throw new ArgumentOutOfRangeException(nameof(width));

            const float gap = 6, height = 68, avatarWidth = 68, levelWidth = 64, reputationWidth = 72;
            float nameWidth = width - avatarWidth - gap
                - (showLevel ? levelWidth + gap : 0)
                - (showReputation ? reputationWidth + gap : 0);
            float cursor = rtl ? width : 0;
            HudRect Take(float size)
            {
                if (rtl) cursor -= size;
                var rect = new HudRect(cursor, 0, size, height);
                cursor += rtl ? -gap : size + gap;
                return rect;
            }

            var avatar = Take(avatarWidth);
            var name = Take(nameWidth);
            var level = showLevel ? Take(levelWidth) : default;
            var reputation = showReputation ? Take(reputationWidth) : default;
            return new ProfileHudLayout(avatar, name, level, reputation);
        }
    }
}
