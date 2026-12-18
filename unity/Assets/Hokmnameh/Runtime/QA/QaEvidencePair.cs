using System;
using System.IO;
using System.Security.Cryptography;

namespace Hokmnameh.Unity
{
    // Development capture only: preserve earlier exports and publish the
    // S13 receipt and its exact S06 sidecar together. Not an attestation.
    internal static class QaEvidencePair
    {
        private const int MaxReceiptBytes=32*1024;
        internal static string Write(string localRoot,string alias,byte[] receipt,Func<string,byte[]> buildProfile)
        {
            if(string.IsNullOrEmpty(localRoot)||(alias!="device-a"&&alias!="device-b"&&alias!="device-c"&&alias!="device-d")||
                receipt==null||receipt.Length==0||receipt.Length>MaxReceiptBytes||buildProfile==null)
                throw new ArgumentException("Invalid QA evidence pair");
            // Own the receipt bytes before asking the sidecar builder to bind
            // them; it cannot change the exact bytes that will be published.
            byte[] capture=(byte[])receipt.Clone();
            string sha;
            using(var digest=SHA256.Create())
                sha=BitConverter.ToString(digest.ComputeHash(capture)).Replace("-","").ToLowerInvariant();
            byte[] profile=buildProfile(sha);
            if(profile==null||profile.Length==0||profile.Length>MaxReceiptBytes)
                throw new ArgumentException("Invalid QA profile");
            var root=Path.Combine(localRoot,"hokm-qa-evidence");
            Directory.CreateDirectory(root);
            string id=alias+"-"+Guid.NewGuid().ToString("N");
            string staging=Path.Combine(root,id+".partial"),completed=Path.Combine(root,id);
            // Never reuse a previous path or delete an old sample. CreateNew
            // also refuses a pre-existing filename in the staging directory.
            if(Directory.Exists(staging)||File.Exists(staging)||Directory.Exists(completed)||File.Exists(completed))
                throw new IOException("QA export path collision");
            Directory.CreateDirectory(staging);
            WriteNew(Path.Combine(staging,"hokm-qa-"+alias+".json"),capture);
            WriteNew(Path.Combine(staging,"hokm-qa-ui-"+alias+".json"),profile);
            // Same-parent move exposes a pair only after both files closed.
            // Any failed storage write/rename leaves a non-final .partial
            // folder, never silently overwrites another export.
            Directory.Move(staging,completed);
            return completed;
        }

        private static void WriteNew(string path,byte[] bytes)
        {
            using(var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                file.Write(bytes,0,bytes.Length);
        }
    }
}
