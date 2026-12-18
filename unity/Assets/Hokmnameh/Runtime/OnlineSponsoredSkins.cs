using System;
using System.Collections;
using System.Text;
using Hokmnameh.Core;
using UnityEngine;
using UnityEngine.Networking;

namespace Hokmnameh.Unity
{
    public sealed partial class OnlineClient
    {
        private int _sponsorRoomGeneration = -1, _sponsorAttempts;
        private long _sponsorIdentity = -1;
        private double _sponsorNextAttempt;
        private bool _sponsorReadPending, _sponsorReadFinal;
        private readonly RoomProjectionFence _sponsorFence = new RoomProjectionFence();
        private SponsoredSkinCatalog _sponsorCatalog;
        private SponsoredSkinPresentation _sponsorPresentation;

        // A missing scene catalog means this build makes no sponsorship call.
        // There is no client-side impression/event upload.
        internal SponsoredSkinPresentation SponsorPresentation(SponsoredSkinCatalog catalog)
        {
            if (catalog == null || !CurrentSponsorMatch(_roomGeneration, _hudRefresh.CaptureIdentity(), out var match) ||
                !Uri.TryCreate(_baseUrl, UriKind.Absolute, out var uri) ||
                !string.IsNullOrEmpty(uri.UserInfo)||!string.IsNullOrEmpty(uri.Query)||!string.IsNullOrEmpty(uri.Fragment)||
                (uri.Scheme != Uri.UriSchemeHttps && !DevPhoneEndpointGuard.IsLocalDevelopmentUrl(_baseUrl)))
            { InvalidateSponsorAuthority();return null; }

            var identity = _hudRefresh.CaptureIdentity();
            if (_sponsorRoomGeneration != _roomGeneration || _sponsorIdentity != identity || _sponsorCatalog != catalog)
            {
                _sponsorFence.Invalidate();
                _sponsorRoomGeneration = _roomGeneration;
                _sponsorIdentity = identity;
                _sponsorCatalog = catalog;
                _sponsorReadPending = _sponsorReadFinal = false;
                _sponsorPresentation = null;
                _sponsorAttempts = 0;
                _sponsorNextAttempt = 0d;
            }
            if (!_sponsorReadPending && !_sponsorReadFinal && _sponsorAttempts < 2 &&
                Time.realtimeSinceStartupAsDouble >= _sponsorNextAttempt)
            {
                _sponsorReadPending = true;
                _sponsorAttempts++;
                _runner.StartCoroutine(ReadSponsorPresentation(match, _roomGeneration, identity, catalog, _sponsorFence.Generation));
            }
            return _sponsorPresentation;
        }

        private void InvalidateSponsorAuthority()
        {
            if (!_sponsorReadPending && !_sponsorReadFinal && _sponsorPresentation == null && _sponsorAttempts == 0) return;
            _sponsorFence.Invalidate();
            _sponsorReadPending = _sponsorReadFinal = false;
            _sponsorPresentation = null;
            _sponsorAttempts = 0;
            _sponsorNextAttempt = 0d;
            // Read-only: once room authority is restored, require a new GET.
        }

        private bool CurrentSponsorMatch(int generation, long identity, out Guid match)
        {
            match = Guid.Empty;
            return !_stopped && !SessionRejected && generation == _roomGeneration && _hudRefresh.IsCurrentIdentity(identity) &&
                !string.IsNullOrEmpty(_token) && !AwaitingRoomState &&
                State?.room is { started: true, mode: "free" or "ranked" } room &&
                State.game != null && _roomSeat>=0&&_roomSeat<=3&&State.game.yourSeat==_roomSeat&&
                State.stateVersion==_lastAcceptedRoomVersion&&State.stateVersion>=1&&State.game.phase != (int)GamePhase.Finished && room.phase != (int)GamePhase.Finished &&
                string.Equals(room.id, _roomId, StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParse(_roomId, out match) && match != Guid.Empty;
        }

        private IEnumerator ReadSponsorPresentation(Guid match, int generation, long identity, SponsoredSkinCatalog catalog, long ticket)
        {
            var path = "/api/v1/rooms/" + match.ToString("D") + "/sponsor-skins";
            using (var request = new UnityWebRequest(_baseUrl + path,"GET"))
            {
                var download=new BoundedSponsorDownload();request.downloadHandler=download;
                request.SetRequestHeader("Authorization", "Bearer " + _token);
                request.SetRequestHeader("Accept","application/json");
                request.redirectLimit = 0;
                request.timeout = 6;
                var transfer=request.SendWebRequest();
                while(!transfer.isDone)
                {
                    if(!_sponsorFence.Accept(ticket,true)||!CurrentSponsorMatch(generation,identity,out var active)||active!=match||catalog!=_sponsorCatalog)
                    {
                        request.Abort();
                        // Authority may disappear and return between paint
                        // events. Release only this request's pending latch;
                        // an older coroutine cannot cancel a newer ticket.
                        if(_sponsorFence.Accept(ticket,true))InvalidateSponsorAuthority();
                        yield break;
                    }
                    yield return null;
                }
                if (_stopped || !_sponsorFence.Accept(ticket, true) || generation != _sponsorRoomGeneration || identity != _sponsorIdentity ||
                    catalog != _sponsorCatalog) yield break;
                _sponsorReadPending = false;
                if (!CurrentSponsorMatch(generation, identity, out var current) || current != match)
                { InvalidateSponsorAuthority(); yield break; }
                if(request.responseCode==401){RejectRoomSession();yield break;}
                if (request.responseCode == 0 || request.responseCode == 429 || request.responseCode == 503)
                {
                    _sponsorNextAttempt = Time.realtimeSinceStartupAsDouble + 5d;
                    yield break;
                }
                _sponsorReadFinal = true;
                if (request.responseCode != 200 || request.result != UnityWebRequest.Result.Success) yield break;
                SponsorView view = download.Decode();
                if (view == null || !view.ValidFor(match)) yield break;

                var art = new SponsoredSkinArtwork[4];
                foreach (var slot in view.slots) art[slot.seat] = catalog.Resolve(slot.skinId);
                _sponsorPresentation = new SponsoredSkinPresentation(art);
            }
        }
        private sealed class BoundedSponsorDownload:DownloadHandlerScript
        {
            private static readonly UTF8Encoding Utf8=new UTF8Encoding(false,true);
            private readonly byte[] body=new byte[2048];
            private int size;
            internal BoundedSponsorDownload():base(new byte[1024]){}
            protected override bool ReceiveData(byte[] data,int length)
            {
                if(data==null||length<0||length>data.Length||length>body.Length-size)return false;
                Buffer.BlockCopy(data,0,body,size,length);size+=length;return true;
            }
            internal SponsorView Decode()
            {
                try
                {
                    var json=Utf8.GetString(body,0,size);
                    return RealtimeEnvelope.TrySponsorSkinJson(json)?JsonUtility.FromJson<SponsorView>(json):null;
                }
                catch(ArgumentException){return null;}
            }
        }
    }
}
