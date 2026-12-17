using UnityEngine;

namespace Hokmnameh.Unity
{
    // The QR contains only a plain local address, never a seat secret or URL.
    internal static class LanAddressQr
    {
        internal static Texture2D Create(string address)
        {
            var dark = LanAddressQrMatrix.Create(address);
            if (dark == null) return null;
            const int Size = LanAddressQrMatrix.Size;
            const int Quiet = LanAddressQrMatrix.Quiet;
            const int Edge = Size + 2 * Quiet;
            var blackPixel = new Color32(0, 0, 0, 255);
            var whitePixel = new Color32(255, 255, 255, 255);
            var pixels = new Color32[Edge * Edge];
            for (int y = 0; y < Edge; ++y)
                for (int x = 0; x < Edge; ++x)
                    pixels[(Edge - 1 - y) * Edge + x] =
                        x >= Quiet && x < Quiet + Size && y >= Quiet && y < Quiet + Size &&
                        dark[x - Quiet, y - Quiet] ? blackPixel : whitePixel;
            var texture = new Texture2D(Edge, Edge, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };
            texture.SetPixels32(pixels);
            texture.Apply(false, true);
            return texture;
        }

    }
}
