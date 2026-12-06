using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Hokmnameh.Unity
{
    // Per-seat 128-bit pairing codes are independent. A player must receive only their own code.
    // Fresh nonces bind each connection; separate direction keys prevent reflection. Every frame
    // is encrypted (AES-CBC/PKCS7), then authenticated (HMAC-SHA256), including its sequence.
    // This is an isolated LAN protocol, not an online account/reward credential.
    internal sealed class LanSecureChannel
    {
        private const string Protocol = "HKM-LAN/2";
        internal const int MaxPayload = 8192;
        private const int MaxFrame = 12000;
        private readonly StreamReader _reader;
        private readonly StreamWriter _writer;
        private readonly byte[] _sendEnc, _sendMac, _receiveEnc, _receiveMac;
        private long _sendSequence, _receiveSequence;

        private LanSecureChannel(StreamReader reader, StreamWriter writer,
            byte[] secret, byte[] hostNonce, byte[] clientNonce, bool host)
        {
            _reader = reader; _writer = writer;
            string outgoing = host ? "host-to-client" : "client-to-host";
            string incoming = host ? "client-to-host" : "host-to-client";
            _sendEnc = Derive(secret, outgoing + "-enc", hostNonce, clientNonce);
            _sendMac = Derive(secret, outgoing + "-mac", hostNonce, clientNonce);
            _receiveEnc = Derive(secret, incoming + "-enc", hostNonce, clientNonce);
            _receiveMac = Derive(secret, incoming + "-mac", hostNonce, clientNonce);
        }

        internal static byte[] NewSecret()
        {
            var bytes = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return bytes;
        }
        internal static string FormatCode(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "");
        internal static bool TryParseCode(string text, out byte[] bytes)
        {
            bytes = Array.Empty<byte>();
            if (string.IsNullOrWhiteSpace(text)) return false;
            text = text.Trim().Replace("-", "").Replace(" ", "");
            if (text.Length != 32) return false;
            var candidate = new byte[16];
            for (int i = 0; i < candidate.Length; i++)
            {
                int a = Hex(text[2 * i]), b = Hex(text[2 * i + 1]);
                if (a < 0 || b < 0) return false;
                candidate[i] = (byte)((a << 4) | b);
            }
            bytes = candidate;
            return true;
        }
        private static int Hex(char c) => c >= '0' && c <= '9' ? c - '0' :
            c >= 'A' && c <= 'F' ? c - 'A' + 10 : c >= 'a' && c <= 'f' ? c - 'a' + 10 : -1;

        internal static LanSecureChannel Accept(Stream stream, byte[][] seatSecrets, out int seat)
        {
            var reader = NewReader(stream);
            var writer = NewWriter(stream);
            byte[] hostNonce = NewSecret();
            writer.WriteLine(Protocol + " " + Convert.ToBase64String(hostNonce));
            var fields = ReadLine(reader, 160).Split(' ');
            if (fields.Length != 3 || fields[0] != "JOIN") throw new IOException("Pairing failed");
            byte[] clientNonce = Decode(fields[1], 16);
            byte[] proof = Decode(fields[2], 32);
            int assigned = -1;
            for (int candidate = 1; candidate <= 3; candidate++)
            {
                if (Equal(proof, Derive(seatSecrets[candidate], "client-proof", hostNonce, clientNonce)))
                    assigned = candidate;
            }
            if (assigned < 1) throw new IOException("Pairing failed");
            seat = assigned;
            return new LanSecureChannel(reader, writer, seatSecrets[seat], hostNonce, clientNonce, true);
        }

        internal static LanSecureChannel Connect(Stream stream, byte[] secret)
        {
            var reader = NewReader(stream);
            var writer = NewWriter(stream);
            var fields = ReadLine(reader, 80).Split(' ');
            if (fields.Length != 2 || fields[0] != Protocol) throw new IOException("Incompatible LAN protocol");
            byte[] hostNonce = Decode(fields[1], 16), clientNonce = NewSecret();
            writer.WriteLine("JOIN " + Convert.ToBase64String(clientNonce) + " " +
                Convert.ToBase64String(Derive(secret, "client-proof", hostNonce, clientNonce)));
            return new LanSecureChannel(reader, writer, secret, hostNonce, clientNonce, false);
        }

        private static StreamReader NewReader(Stream stream) => new StreamReader(stream, new UTF8Encoding(false, true), false, 1024, true);
        private static StreamWriter NewWriter(Stream stream) => new StreamWriter(stream, new UTF8Encoding(false), 1024, true) { AutoFlush = true, NewLine = "\n" };
        private static string ReadLine(StreamReader reader, int max)
        {
            var line = new StringBuilder();
            while (true)
            {
                int next = reader.Read();
                if (next < 0) throw new EndOfStreamException();
                if (next == '\n') return line.ToString();
                if (next < 32 || next > 126 || line.Length >= max) throw new IOException("Invalid LAN frame");
                line.Append((char)next);
            }
        }
        private static byte[] Decode(string text, int size)
        {
            byte[] bytes;
            try { bytes = Convert.FromBase64String(text); }
            catch (FormatException) { throw new IOException("Invalid LAN frame"); }
            if (bytes.Length != size) throw new IOException("Invalid LAN frame");
            return bytes;
        }
        private static byte[] Derive(byte[] key, string label, byte[] hostNonce, byte[] clientNonce)
        {
            byte[] context = Encoding.ASCII.GetBytes(Protocol + ":" + label + ":");
            byte[] input = new byte[context.Length + hostNonce.Length + clientNonce.Length];
            Buffer.BlockCopy(context, 0, input, 0, context.Length);
            Buffer.BlockCopy(hostNonce, 0, input, context.Length, hostNonce.Length);
            Buffer.BlockCopy(clientNonce, 0, input, context.Length + hostNonce.Length, clientNonce.Length);
            using (var hmac = new HMACSHA256(key)) return hmac.ComputeHash(input);
        }
        private static bool Equal(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            int difference = 0;
            for (int i = 0; i < a.Length; i++) difference |= a[i] ^ b[i];
            return difference == 0;
        }
        private static byte[] Mac(byte[] key, byte[] bytes, int count)
        { using (var hmac = new HMACSHA256(key)) return hmac.ComputeHash(bytes, 0, count); }
        private static void PutSequence(byte[] frame, long sequence)
        { for (int i = 7; i >= 0; i--) { frame[i] = (byte)sequence; sequence >>= 8; } }

        // One reader + one writer worker per connection, never parallel writers.
        internal void Write(string json)
        {
            byte[] plain = Encoding.UTF8.GetBytes(json);
            if (plain.Length > MaxPayload || _sendSequence == long.MaxValue) throw new IOException("LAN frame too large");
            byte[] iv = NewSecret(), cipher;
            using (var aes = Aes.Create())
            {
                aes.Key = _sendEnc; aes.IV = iv; aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;
                using (var transform = aes.CreateEncryptor()) cipher = transform.TransformFinalBlock(plain, 0, plain.Length);
            }
            var frame = new byte[8 + iv.Length + cipher.Length + 32];
            PutSequence(frame, ++_sendSequence);
            Buffer.BlockCopy(iv, 0, frame, 8, iv.Length);
            Buffer.BlockCopy(cipher, 0, frame, 24, cipher.Length);
            var mac = Mac(_sendMac, frame, frame.Length - 32);
            Buffer.BlockCopy(mac, 0, frame, frame.Length - 32, 32);
            _writer.WriteLine(Convert.ToBase64String(frame));
        }

        internal string Read()
        {
            byte[] frame;
            try { frame = Convert.FromBase64String(ReadLine(_reader, MaxFrame)); }
            catch (FormatException) { throw new IOException("Invalid LAN frame"); }
            int cipherLength = frame.Length - 56;
            if (cipherLength < 16 || cipherLength > MaxPayload + 16 || cipherLength % 16 != 0 ||
                _receiveSequence == long.MaxValue) throw new IOException("Invalid LAN frame");
            byte[] tag = new byte[32];
            Buffer.BlockCopy(frame, frame.Length - 32, tag, 0, 32);
            if (!Equal(tag, Mac(_receiveMac, frame, frame.Length - 32))) throw new IOException("Authentication failed");
            var expected = new byte[8]; PutSequence(expected, _receiveSequence + 1);
            var sequence = new byte[8]; Buffer.BlockCopy(frame, 0, sequence, 0, 8);
            if (!Equal(sequence, expected)) throw new IOException("Repeated or out-of-order LAN frame");
            byte[] plain;
            using (var aes = Aes.Create())
            {
                byte[] iv = new byte[16]; Buffer.BlockCopy(frame, 8, iv, 0, iv.Length);
                aes.Key = _receiveEnc; aes.IV = iv; aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;
                using (var transform = aes.CreateDecryptor()) plain = transform.TransformFinalBlock(frame, 24, cipherLength);
            }
            if (plain.Length > MaxPayload) throw new IOException("LAN frame too large");
            _receiveSequence++;
            return new UTF8Encoding(false, true).GetString(plain);
        }
    }
}
