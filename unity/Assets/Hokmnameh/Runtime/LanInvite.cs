#nullable enable
using System;
using System.Net;

namespace Hokmnameh.Unity
{
    // A local, human-shared clipboard envelope. It is not a link, online
    // token, discovery broadcast, transport message or a network command.
    internal static class LanInvite
    {
        private const string Prefix = "HKM-LAN1";
        private const int MaxTextLength = 96;

        internal static string AsciiDigits(string? input)
        {
            if (string.IsNullOrEmpty(input)) return "";
            char[]? chars = null;
            for (int i = 0; i < input.Length; i++)
            {
                char c = input[i];
                int digit = c >= '۰' && c <= '۹' ? c - '۰' :
                    c >= '٠' && c <= '٩' ? c - '٠' : -1;
                if (digit < 0) continue;
                chars ??= input.ToCharArray();
                chars[i] = (char)('0' + digit);
            }
            return chars == null ? input : new string(chars);
        }

        internal static bool TryAddress(string value, out string normalized)
        {
            normalized = "";
            if (!IPAddress.TryParse(value, out var address) || address == null ||
                !LanWire.IsLocalAddress(address) || IPAddress.IsLoopback(address)) return false;
            // Reject shorthand, noncanonical addresses and anything other than
            // the dotted-quad format shown by the host's address inventory.
            if (!string.Equals(address.ToString(), value, StringComparison.Ordinal)) return false;
            normalized = value;
            return true;
        }

        private static bool TryCode(string value, out string code)
        {
            code = "";
            if (value.Length != 32 || !LanSecureChannel.TryParseCode(value, out var secret)) return false;
            try { code = LanSecureChannel.FormatCode(secret); return true; }
            finally { Array.Clear(secret, 0, secret.Length); }
        }

        internal static bool TryBuild(string address, string seatCode, out string invite)
        {
            invite = "";
            if (!TryAddress(address, out var ip) || !TryCode(seatCode, out var code)) return false;
            invite = Prefix + "|" + ip + "|" + code;
            return true;
        }

        internal static bool TryParse(string? input, out string address, out string seatCode)
        {
            address = seatCode = "";
            if (string.IsNullOrWhiteSpace(input) || input.Length > MaxTextLength) return false;
            string[] parts = AsciiDigits(input.Trim()).Split('|');
            if (parts.Length != 3 || !string.Equals(parts[0], Prefix, StringComparison.Ordinal) ||
                !TryAddress(parts[1], out var ip) || !TryCode(parts[2], out var code)) return false;
            address = ip; seatCode = code;
            return true;
        }
    }
}
