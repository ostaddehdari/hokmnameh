using System;
namespace Hokmnameh.Unity
{
    // Exact participant-only projection: no URLs, layout, actions or art uploads.
#pragma warning disable CS0649, CS8618
    [Serializable] internal sealed class SponsorSlot { public int seat; public string skinId; }
    [Serializable] internal sealed class SponsorView
    {
        public string revision;
        public string matchId;
        public SponsorSlot[] slots;
        internal const string Revision = "sponsor-skin-presentation-v1";
        internal bool ValidFor(Guid expected)
        {
            if (expected==Guid.Empty || revision!=Revision || !Guid.TryParseExact(matchId,"D",out var actual) ||
                actual!=expected || slots==null || slots.Length>4) return false;
            var prior=-1;
            foreach(var slot in slots)
            {
                if(slot==null || slot.seat<=prior || slot.seat>3 || !ValidSkinId(slot.skinId)) return false;
                prior=slot.seat;
            }
            return true;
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
#pragma warning restore CS0649, CS8618
}
