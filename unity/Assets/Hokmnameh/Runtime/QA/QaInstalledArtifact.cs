using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Hokmnameh.Unity
{
    // QA only: compare a platform-provided standalone APK file with an
    // operator-pinned digest. This is not package signing or split attestation.
    internal static class QaInstalledArtifact
    {
        private const long MaxBytes = 1024L * 1024 * 1024;
        internal static bool Matches(string path,string expected)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(expected) || expected.Length!=64 ||
                !path.EndsWith(".apk",StringComparison.OrdinalIgnoreCase)) return false;
            foreach(char c in expected)
                if (!(c>='0'&&c<='9'||c>='a'&&c<='f')) return false;
            try
            {
                var info=new FileInfo(path);
                if (!info.Exists || info.Length<=0 || info.Length>MaxBytes) return false;
                long size=info.Length;DateTime modified=info.LastWriteTimeUtc;
                using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.SequentialScan);
                if(file.Length!=size)return false;
                using var hash=SHA256.Create();
                var buffer=new byte[65536]; long read=0;
                for(int count;(count=file.Read(buffer,0,buffer.Length))>0;)
                {
                    read+=count;if(read>size)return false;
                    hash.TransformBlock(buffer,0,count,buffer,0);
                }
                hash.TransformFinalBlock(Array.Empty<byte>(),0,0);
                if(read!=size||hash.Hash==null)return false;
                var bytes=hash.Hash;
                info.Refresh();
                if(file.Position!=size||file.Length!=size||!info.Exists||info.Length!=size||info.LastWriteTimeUtc!=modified)return false;
                var hex=new StringBuilder(64);
                foreach(byte value in bytes)hex.Append(value.ToString("x2",System.Globalization.CultureInfo.InvariantCulture));
                return string.Equals(hex.ToString(),expected,StringComparison.Ordinal);
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (ArgumentException) { return false; }
            catch (NotSupportedException) { return false; }
            catch (CryptographicException) { return false; }
        }
    }
}
