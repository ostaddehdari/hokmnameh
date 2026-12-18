#nullable disable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Hokmnameh.Unity
{
    internal static class LocalAssetKeyPolicy
    {
        internal static bool Valid(string key)
        {
            if(string.IsNullOrEmpty(key)||key.Length>80||!key.StartsWith("hokm.local.",StringComparison.Ordinal)||
                key.EndsWith(".",StringComparison.Ordinal)||key.Contains(".."))return false;
            foreach(char c in key)if(!(c>='a'&&c<='z'||c>='0'&&c<='9'||c=='-'||c=='.'))return false;
            return true;
        }
    }

    // Each provider acquisition transfers a distinct one-shot handle object.
    // Weak keys retain the transfer fence without retaining abandoned assets.
    internal static class LocalScreenAssetHandleOwnership
    {
        private static readonly ConditionalWeakTable<IDisposable,object> Seen =
            new ConditionalWeakTable<IDisposable,object>();
        private static readonly object Marker = new object();
        internal static bool TryTransfer(IDisposable handle)
        {
            lock(Seen)
            {
                if(Seen.TryGetValue(handle,out _))return false;
                Seen.Add(handle,Marker);return true;
            }
        }
    }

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
                if(!LocalAssetKeyPolicy.Valid(key)||!_allowed.Add(key))throw new ArgumentException("Local asset allowlist");
            }
        }
        internal Ticket Begin(string key)
        {
            // Establish the next screen before releasing the old one: a
            // provider's Dispose can synchronously navigate again or close.
            // That newer navigation wins rather than leaking its handle.
            var old=_current;
            var next=key!=null&&_allowed.Contains(key)?new Ticket(this,key):null;
            _current=next;
            try{Retire(old);}
            catch
            {
                // A failed Dispose must not leave the caller with an
                // undisclosed current ticket. A nested navigation still wins.
                if(Current(next)){_current=null;next.Cancelled=true;}
                throw;
            }
            return Current(next)?next:null;
        }
        private bool Current(Ticket ticket)=>ticket!=null&&ReferenceEquals(ticket,_current)&&!ticket.Cancelled;
        // Transfer one distinct owned handle from the provider. A stale
        // attachment releases immediately; duplicate delivery of the identical
        // handle cannot cause double release. Foreign tickets are not accepted.
        internal bool Attach(Ticket ticket,IDisposable handle)
        {
            if(handle==null)throw new ArgumentNullException(nameof(handle));
            // Fence repeated delivery even after rejecting it, on another
            // ticket or through another lease instance. A handle object is
            // never a reusable acquisition, including after failed disposal.
            if(!LocalScreenAssetHandleOwnership.TryTransfer(handle))return false;
            if(ticket==null||!ReferenceEquals(ticket.Owner,this)||ticket.Handle!=null||ticket.Released||ticket.Cancelled)
            {handle.Dispose();return false;}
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
            catch(Exception publicationError)
            {
                if(Current(ticket))
                {
                    try{Close();}
                    catch(Exception releaseError){throw new AggregateException(publicationError,releaseError);}
                }
                throw;
            }
        }
        private static void Release(Ticket ticket)
        {
            if(ticket.Handle==null||ticket.Released)return;
            // Drop the strong handle reference even when Dispose throws.
            // Retired tickets surviving in provider callbacks cannot retain it.
            var handle=ticket.Handle;ticket.Handle=null;ticket.Released=true;
            handle.Dispose();
        }
        private static void Retire(Ticket old)
        {
            if(old==null)return;
            old.Cancelled=true;Release(old);
        }
        internal void Close()
        {
            var old=_current;_current=null;
            Retire(old);
        }
    }
}
