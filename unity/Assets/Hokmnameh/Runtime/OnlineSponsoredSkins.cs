using System;
using System.Collections;
using Hokmnameh.Core;
using UnityEngine;
using UnityEngine.Networking;

namespace Hokmnameh.Unity
{
    public sealed partial class OnlineClient
    {
        [Serializable] private sealed class SponsorSlot { public int seat; public string skinId; }
        [Serializable] private sealed class SponsorView
        {
            public string revision;
            public string matchId;
            public SponsorSlot[] slots;
        }

        private int _sponsorRoomGeneration = -1, _sponsorAttempts;
        private long _sponsorIdentity = -1;
        private double _sponsorNextAttempt;
        private bool _sponsorReadPending, _sponsorReadFinal;
        private SponsoredSkinCatalog _sponsorCatalog;
        private SponsoredSkinPresentation _sponsorPresentation;

        // A missing scene catalog means this build makes no sponsorship call.
        // There is no client-side impression/event upload.
        internal SponsoredSkinPresentation SponsorPresentation(SponsoredSkinCatalog catalog)
        {
            if (catalog == null || !CurrentSponsorMatch(_roomGeneration, _hudRefresh.CaptureIdentity(), out var match) ||
                !Uri.TryCreate(_baseUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && !DevPhoneEndpointGuard.IsLocalDevelopmentUrl(_baseUrl)))
                return null;

            var identity = _hudRefresh.CaptureIdentity();
            if (_sponsorRoomGeneration != _roomGeneration || _sponsorIdentity != identity || _sponsorCatalog != catalog)
            {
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
                _runner.StartCoroutine(ReadSponsorPresentation(match, _roomGeneration, identity, catalog));
            }
            return _sponsorPresentation;
        }

        private bool CurrentSponsorMatch(int generation, long identity, out Guid match)
        {
            match = Guid.Empty;
            return !_stopped && generation == _roomGeneration && _hudRefresh.IsCurrentIdentity(identity) &&
                !string.IsNullOrEmpty(_token) && !AwaitingRoomState &&
                State?.room is { started: true, mode: "free" or "ranked" } room &&
                State.game != null && State.game.phase != (int)GamePhase.Finished && room.phase != (int)GamePhase.Finished &&
                string.Equals(room.id, _roomId, StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParse(_roomId, out match) && match != Guid.Empty;
        }

        private IEnumerator ReadSponsorPresentation(Guid match, int generation, long identity, SponsoredSkinCatalog catalog)
        {
            var path = "/api/v1/rooms/" + match.ToString("D") + "/sponsor-skins";
            using (var request = UnityWebRequest.Get(_baseUrl + path))
            {
                request.SetRequestHeader("Authorization", "Bearer " + _token);
                request.redirectLimit = 0;
                request.timeout = 6;
                yield return request.SendWebRequest();
                if (_stopped || generation != _sponsorRoomGeneration || identity != _sponsorIdentity ||
                    catalog != _sponsorCatalog) yield break;
                _sponsorReadPending = false;
                if (!CurrentSponsorMatch(generation, identity, out var current) || current != match) yield break;
                if (request.responseCode == 0 || request.responseCode == 503)
                {
                    _sponsorNextAttempt = Time.realtimeSinceStartupAsDouble + 5d;
                    yield break;
                }
                _sponsorReadFinal = true;
                if (request.responseCode != 200 || request.downloadedBytes > 2048) yield break;
                SponsorView view = null;
                try { view = JsonUtility.FromJson<SponsorView>(request.downloadHandler.text); }
                catch (ArgumentException) { }
                if (view == null || view.revision != SponsoredSkinPresentation.Revision ||
                    !Guid.TryParse(view.matchId, out var bound) || bound != match ||
                    view.slots == null || view.slots.Length > 4) yield break;

                var art = new SponsoredSkinArtwork[4];
                var previous = -1;
                foreach (var slot in view.slots)
                {
                    if (slot == null || slot.seat <= previous || slot.seat > 3 || !SponsoredSkinCatalog.ValidSkinId(slot.skinId))
                        yield break;
                    previous = slot.seat;
                    art[slot.seat] = catalog.Resolve(slot.skinId);
                }
                _sponsorPresentation = new SponsoredSkinPresentation(art);
            }
        }
    }
}
