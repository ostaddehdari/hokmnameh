#nullable disable
using System;
using System.Collections.Generic;

namespace Hokmnameh.Unity
{
    // Candidate driver-independent ownership contract for LOCAL per-screen art.
    // Unity/Addressables callers must run it on the main thread, attach their
    // owned handle before observing completion, and never cache the asset
    // beyond the screen. Bootstrap Resources remain independent.
    internal sealed class LocalScreenAssetLease<T> where T:class
    {
        internal sealed class Ticket
        {
            internal readonly string Key;
            internal readonly LocalScreenAssetLease<T> Owner;
            internal IDisposable Handle;
            internal bool Completed,Released,Cancelled;
            internal Ticket(LocalScreenAssetLease<T> owner,string key){Owner=owner;Key=key;}
        }
        private readonly HashSet<string> _allowed;
        private Ticket _current;
        internal LocalScreenAssetLease(IEnumerable<string> reviewedLocalKeys)
        {
            _allowed=new HashSet<string>(StringComparer.Ordinal);
            if(reviewedLocalKeys==null)throw new ArgumentNullException(nameof(reviewedLocalKeys));
            foreach(string key in reviewedLocalKeys)
            {
                if(!ValidKey(key)||!_allowed.Add(key))throw new ArgumentException("Local asset allowlist");
            }
        }
        private static bool ValidKey(string key)
        {
            if(string.IsNullOrEmpty(key)||key.Length>80||!key.StartsWith("hokm.local.",StringComparison.Ordinal)||
                key.EndsWith(".",StringComparison.Ordinal)||key.Contains(".."))return false;
            foreach(char c in key)if(!(c>='a'&&c<='z'||c>='0'&&c<='9'||c=='-'||c=='.'))return false;
            return true;
        }
        internal Ticket Begin(string key)
        {
            Close();
            if(key==null||!_allowed.Contains(key))return null;
            return _current=new Ticket(this,key);
        }
        private bool Current(Ticket ticket)=>ticket!=null&&ReferenceEquals(ticket,_current)&&!ticket.Cancelled;
        // Transfer one distinct owned handle from the provider. A stale
        // attachment releases immediately; duplicate delivery of the identical
        // handle cannot cause double release. Foreign tickets are not accepted.
        internal bool Attach(Ticket ticket,IDisposable handle)
        {
            if(handle==null)throw new ArgumentNullException(nameof(handle));
            if(ticket==null||!ReferenceEquals(ticket.Owner,this)){handle.Dispose();return false;}
            if(ticket.Handle!=null)
            {
                if(!ReferenceEquals(ticket.Handle,handle))handle.Dispose();
                return false;
            }
            ticket.Handle=handle;
            if(Current(ticket))return true;
            Release(ticket);return false;
        }
        internal bool Complete(Ticket ticket,T asset,Action<T> publish)
        {
            if(!Current(ticket)||ticket.Handle==null||ticket.Completed||ticket.Released)return false;
            ticket.Completed=true;
            if(asset==null||publish==null){Close();return false;}
            try{publish(asset);return true;}
            catch
            {
                if(Current(ticket))Close();
                throw;
            }
        }
        private static void Release(Ticket ticket)
        {
            if(ticket.Handle==null||ticket.Released)return;
            ticket.Released=true;ticket.Handle.Dispose();
        }
        internal void Close()
        {
            var old=_current;_current=null;
            if(old==null)return;
            old.Cancelled=true;Release(old);
        }
    }
}
