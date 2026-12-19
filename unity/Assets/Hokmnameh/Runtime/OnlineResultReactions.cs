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
        [Serializable] private sealed class ReactionChoiceBody { public string presetId; }
        [Serializable] private sealed class ReactionMuteBody { public bool muted; }
        [Serializable] private sealed class ReactionReportBody { public string reason; }

        private string _reactionCatalogRoom;
        private int _reactionScope = -1;
        private readonly ReactionAuthorityFence _reactionFence = new ReactionAuthorityFence();
        internal long ReactionPanelGeneration => _reactionFence.Generation;
        private bool _reactionOpen, _reactionPending, _reactionUnavailable;
        private double _reactionRefreshAt;
        private readonly ReactionWindowFence _reactionWindow = new ReactionWindowFence();
        private ResultReactionView _reactionView;

        internal bool ResultReactionsOpen => ReactionDeliveryEnabled && IsCurrentReactionRoom(_reactionScope) && _reactionOpen;
        internal bool ResultReactionsPending => ResultReactionsOpen && _reactionPending;
        internal bool ResultReactionsUnavailable => ResultReactionsOpen && _reactionUnavailable;
        internal ResultReactionView ResultReactions
        {
            get
            {
                if(!ResultReactionsOpen||_reactionView==null)return null;
                if(_reactionWindow.Visible(_reactionView.phase,Time.realtimeSinceStartupAsDouble))return _reactionView;
                if(_reactionWindow.ClockFault){_reactionView=null;_reactionUnavailable=true;}
                return null;
            }
        }

        internal void DiscoverResultReactions()
        {
            if (!IsCurrentReactionRoom(_roomGeneration) || _reactionCatalogRoom == _roomId) return;
            _reactionCatalogRoom = _roomId;
            LoadReactionPreview();
        }

        internal void ToggleResultReactions()
        {
            if (!ReactionDeliveryEnabled || !IsCurrentReactionRoom(_roomGeneration)) return;
            bool open = !ResultReactionsOpen;
            _reactionScope = _roomGeneration;
            _reactionFence.Invalidate();
            _reactionOpen = open;
            _reactionPending = _reactionUnavailable = false;
            _reactionView = null;
            _reactionRefreshAt = 0;
            _reactionWindow.Reset();
        }

        private void InvalidateReactionAuthority()
        {
            if (!_reactionPending && _reactionView == null && !_reactionUnavailable && _reactionRefreshAt == 0) return;
            _reactionFence.Invalidate();
            _reactionPending = _reactionUnavailable = false;
            _reactionView = null;
            _reactionRefreshAt = 0;
            _reactionWindow.Reset();
            // Preserve explicit open intent in this room only. Upon a fresh
            // authoritative snapshot, perform GET; never auto-repeat a write.
        }

        internal void TickResultReactions()
        {
            if (ResultReactionsOpen && !_reactionPending && !_reactionUnavailable &&
                _reactionView?.phase != ResultReactionView.Closed &&
                Time.realtimeSinceStartupAsDouble >= _reactionRefreshAt)
                StartReactionRequest("GET", "", null);
        }

        internal void RetryResultReactions()
        {
            if (!ResultReactionsUnavailable || _reactionPending) return;
            _reactionUnavailable = false;
            StartReactionRequest("GET", "", null);
        }

        internal void ChooseResultReaction(string presetId)
        {
            if (ResultReactionPanelPolicy.Choose(ResultReactions,presetId))
                StartReactionRequest("POST", "/choice", JsonUtility.ToJson(new ReactionChoiceBody { presetId = presetId }));
        }

        internal void MuteResultReaction(int seat, bool muted)
        {
            if (ResultReactionPanelPolicy.Mute(ResultReactions,seat))
                StartReactionRequest("PUT", "/mutes/" + seat, JsonUtility.ToJson(new ReactionMuteBody { muted = muted }));
        }

        internal void ReportResultReaction(int seat, string reason)
        {
            if (!ResultReactionPanelPolicy.Report(ResultReactions,seat,reason))
                return;
            StartReactionRequest("POST", "/reports/" + seat, JsonUtility.ToJson(new ReactionReportBody { reason = reason }));
        }

        private bool IsCurrentReactionRoom(int generation) =>
            !_stopped && !SessionRejected && generation == _roomGeneration && !string.IsNullOrEmpty(_token) &&
            State?.room is { started:true } room && State.game is { } game &&
            _roomSeat>=0&&_roomSeat<=3&&game.yourSeat==_roomSeat&&State.stateVersion>=1&&State.stateVersion==_lastAcceptedRoomVersion&&
            string.Equals(room.id, _roomId, StringComparison.OrdinalIgnoreCase) &&
            ResultReactionPanelPolicy.FinishedFree(room.mode,room.phase,game.phase,AwaitingRoomState);

        private void StartReactionRequest(string method, string suffix, string json)
        {
            if (!ResultReactionsOpen || _reactionPending || !ReactionDeliveryEnabled ||
                !Guid.TryParse(_roomId, out var match) || match == Guid.Empty ||
                !Uri.TryCreate(_baseUrl, UriKind.Absolute, out var uri) ||
                !string.IsNullOrEmpty(uri.UserInfo)||!string.IsNullOrEmpty(uri.Query)||!string.IsNullOrEmpty(uri.Fragment)||
                (uri.Scheme != Uri.UriSchemeHttps && !DevPhoneEndpointGuard.IsLocalDevelopmentUrl(_baseUrl)))
                return;
            _reactionPending = true;
            _runner.StartCoroutine(ReadOrWriteReaction(method,
                "/api/v1/rooms/" + match.ToString("D") + "/result-reactions" + suffix, json,
                _reactionFence.Generation, _hudRefresh.CaptureIdentity()));
        }

        private IEnumerator ReadOrWriteReaction(string method, string path, string json, long ticket, long identity)
        {
            var sentAt = Time.realtimeSinceStartupAsDouble;
            using (var request = new UnityWebRequest(_baseUrl + path, method))
            {
                var download=new BoundedReactionDownload();request.downloadHandler=download;
                if (json != null)
                {
                    request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(json));
                    request.SetRequestHeader("Content-Type", "application/json");
                }
                request.SetRequestHeader("Authorization", "Bearer " + _token);
                request.SetRequestHeader("Accept","application/json");
                request.redirectLimit = 0;
                request.timeout = 6;
                var transfer=request.SendWebRequest();
                while(!transfer.isDone)
                {
                    if(!_reactionFence.Accept(ticket,ResultReactionsOpen)||!_hudRefresh.IsCurrentIdentity(identity))
                    {request.Abort();if(_reactionFence.Accept(ticket,true))InvalidateReactionAuthority();yield break;}
                    yield return null;
                }
                if (_stopped || !_reactionFence.Accept(ticket, true) || !_hudRefresh.IsCurrentIdentity(identity)) yield break;
                _reactionPending = false;
                if (!_reactionFence.Accept(ticket, ResultReactionsOpen))
                { InvalidateReactionAuthority(); yield break; }
                if(request.responseCode==401){RejectRoomSession();yield break;}
                if (method != "GET" && request.responseCode is 204 or 409)
                {
                    _reactionView = null;
                    _reactionRefreshAt = 0;
                    yield break;
                }
                ResultReactionView incoming = null;
                if (method == "GET" && request.responseCode == 200 && request.result == UnityWebRequest.Result.Success)
                    incoming=download.Decode();
                var now = Time.realtimeSinceStartupAsDouble;
                if (incoming == null || !incoming.IsValidFor(_roomSeat) || !_reactionWindow.Accept(incoming,sentAt,now))
                {
                    _reactionView = null;
                    _reactionUnavailable = true;
                    yield break;
                }
                _reactionView = incoming;
                _reactionRefreshAt = incoming.phase == ResultReactionView.Choosing
                    ? Math.Max(now + .75d, _reactionWindow.Deadline)
                    : Math.Max(now + .75d, Math.Min(_reactionWindow.Deadline, now + 5d));
            }
        }

        // Same bounded, strict wire-decoding approach as the coach and sponsor
        // readers. Never buffer an unbounded server response or decode a partial body.
        private sealed class BoundedReactionDownload : DownloadHandlerScript
        {
            private const int MaxBytes = 4096;
            private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
            private readonly byte[] _body = new byte[MaxBytes];
            private int _size;
            private bool _rejected;

            internal BoundedReactionDownload() : base(new byte[1024]) { }

            protected override bool ReceiveData(byte[] data, int length)
            {
                if (_rejected || data == null || length < 0 || length > data.Length ||
                    length > _body.Length - _size)
                {
                    _rejected = true;
                    return false;
                }
                Buffer.BlockCopy(data, 0, _body, _size, length);
                _size += length;
                return true;
            }

            internal ResultReactionView Decode()
            {
                if (_rejected || _size == 0) return null;
                try
                {
                    var json = Utf8.GetString(_body, 0, _size);
                    return RealtimeEnvelope.TryResultReactionJson(json)
                        ? JsonUtility.FromJson<ResultReactionView>(json) : null;
                }
                catch (ArgumentException) { return null; }
            }
        }
    }
}

