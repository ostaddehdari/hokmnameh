using System;
using UnityEngine;

namespace Hokmnameh.Unity
{
    // Bounded QR Model 2: version 1, level L, byte mode, mask 0.
    // The address is plain text, never an invitation or a clickable URL.
    internal static class LanAddressQr
    {
        private const int Size = 21;
        private const int Quiet = 4;
        private const int DataCount = 19;
        private const int ParityCount = 7;

        internal static Texture2D Create(string address)
        {
            if (string.IsNullOrEmpty(address) || address.Length > 15 ||
                !LanInvite.TryAddress(address, out _))
                return null;

            var codewords = new byte[DataCount + ParityCount];
            int offset = 0;
            void Write(int value, int width)
            {
                for (int i = width - 1; i >= 0; --i, ++offset)
                    codewords[offset >> 3] |= (byte)(((value >> i) & 1) << (7 - (offset & 7)));
            }
            Write(4, 4); // byte mode
            Write(address.Length, 8);
            foreach (char c in address) Write(c, 8);
            Write(0, 4);
            for (int i = offset / 8, pad = 0; i < DataCount; ++i, ++pad)
                codewords[i] = (byte)((pad & 1) == 0 ? 0xEC : 0x11);
            WriteParity(codewords);

            var dark = new bool[Size, Size];
            var reserved = new bool[Size, Size];
            void Set(int x, int y, bool black)
            {
                dark[x, y] = black;
                reserved[x, y] = true;
            }
            for (int i = 0; i < Size; ++i)
            {
                Set(6, i, (i & 1) == 0);
                Set(i, 6, (i & 1) == 0);
            }
            void Finder(int cx, int cy)
            {
                for (int dy = -4; dy <= 4; ++dy)
                    for (int dx = -4; dx <= 4; ++dx)
                    {
                        int x = cx + dx, y = cy + dy;
                        if (x < 0 || y < 0 || x >= Size || y >= Size) continue;
                        int d = Math.Max(Math.Abs(dx), Math.Abs(dy));
                        Set(x, y, d != 2 && d != 4);
                    }
            }
            Finder(3, 3);
            Finder(Size - 4, 3);
            Finder(3, Size - 4);

            // BCH format word for level L / mask 0, including the format XOR mask.
            bool FormatBit(int i) => ((0x77C4 >> i) & 1) != 0;
            for (int i = 0; i < 6; ++i) Set(8, i, FormatBit(i));
            Set(8, 7, FormatBit(6));
            Set(8, 8, FormatBit(7));
            Set(7, 8, FormatBit(8));
            for (int i = 9; i < 15; ++i) Set(14 - i, 8, FormatBit(i));
            for (int i = 0; i < 8; ++i) Set(Size - 1 - i, 8, FormatBit(i));
            for (int i = 8; i < 15; ++i) Set(8, Size - 15 + i, FormatBit(i));
            Set(8, Size - 8, true);

            int bit = 0;
            for (int right = Size - 1; right >= 1; right -= 2)
            {
                if (right == 6) right = 5;
                bool upward = ((right + 1) & 2) == 0;
                for (int row = 0; row < Size; ++row)
                    for (int col = 0; col < 2; ++col)
                    {
                        int x = right - col, y = upward ? Size - 1 - row : row;
                        if (reserved[x, y]) continue;
                        bool value = ((codewords[bit >> 3] >> (7 - (bit & 7))) & 1) != 0;
                        dark[x, y] = value ^ (((x + y) & 1) == 0);
                        ++bit;
                    }
            }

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

        // QR's degree-7 Reed–Solomon generator over GF(256), roots alpha^0..6.
        private static void WriteParity(byte[] words)
        {
            var divisor = new byte[ParityCount];
            divisor[ParityCount - 1] = 1;
            byte root = 1;
            for (int i = 0; i < ParityCount; ++i)
            {
                for (int j = 0; j < ParityCount; ++j)
                {
                    divisor[j] = Multiply(divisor[j], root);
                    if (j + 1 < ParityCount) divisor[j] ^= divisor[j + 1];
                }
                root = Multiply(root, 2);
            }
            for (int i = 0; i < DataCount; ++i)
            {
                byte factor = (byte)(words[i] ^ words[DataCount]);
                for (int j = 0; j < ParityCount; ++j)
                {
                    byte next = j + 1 < ParityCount ? words[DataCount + j + 1] : (byte)0;
                    words[DataCount + j] = (byte)(next ^ Multiply(divisor[j], factor));
                }
            }
        }

        private static byte Multiply(byte a, byte b)
        {
            int product = 0;
            for (int bit = 7; bit >= 0; --bit)
            {
                product = (product << 1) ^ ((product >> 7) * 0x11D);
                if (((b >> bit) & 1) != 0) product ^= a;
            }
            return (byte)product;
        }
    }
}
