using System;
using System.Collections;
using System.Text;
using Hokmnameh.Core;
using UnityEngine;
using UnityEngine.Networking;

namespace Hokmnameh.Unity
{
    [Serializable] internal sealed class ResultReactionItem
    {
        public int seat;
        public string presetId;
    }

    [Serializable] internal sealed class ResultReactionView
    {
        public string revision;
        public int phase, ownSeat, remainingMilliseconds;
        public bool canChoose;
        public string ownChoice;
        public int[] mutedSeats, reportedSeats;
        public ResultReactionItem[] items;

        internal const int Choosing = 0, Released = 1, Closed = 2;
        internal static bool KnownPreset(string value) =>
            value is "gg" or "thanks" or "congrats" or "applause" or "handshake";

        internal bool IsValidFor(int seat)
        {
            if (revision != "table-reactions-v1" || ownSeat != seat || seat is < 0 or > 3 ||
                phase is < Choosing or > Closed || items == null || items.Length > 4 ||
                !ValidSeatList(mutedSeats, seat) || !ValidSeatList(reportedSeats, seat) ||
                (!string.IsNullOrEmpty(ownChoice) && !KnownPreset(ownChoice)) ||
                (canChoose && (phase != Choosing || !string.IsNullOrEmpty(ownChoice))))
                return false;
            if (phase == Closed)
                return remainingMilliseconds == 0 && items.Length == 0 && string.IsNullOrEmpty(ownChoice) &&
                    mutedSeats.Length == 0 && reportedSeats.Length == 0;
            if (remainingMilliseconds < 1 || remainingMilliseconds > (phase == Choosing ? 30000 : 120000))
                return false;
            if (phase == Choosing) return items.Length == 0 && reportedSeats.Length == 0;

            var lastSeat = -1;
            var hasOwnItem = false;
            foreach (var item in items)
            {
                if (item == null || item.seat <= lastSeat || item.seat > 3 || !KnownPreset(item.presetId) ||
                    Array.IndexOf(mutedSeats, item.seat) >= 0)
                    return false;
                lastSeat = item.seat;
                if (item.seat != seat) continue;
                if (item.presetId != ownChoice) return false;
                hasOwnItem = true;
            }
            return hasOwnItem == !string.IsNullOrEmpty(ownChoice);
        }

        private static bool ValidSeatList(int[] seats, int ownSeat)
        {
            if (seats == null || seats.Length > 3) return false;
            var last = -1;
            foreach (var seat in seats)
            {
                if (seat <= last || seat > 3 || seat == ownSeat) return false;
                last = seat;
            }
            return true;
        }
    }

    public sealed partial class OnlineClient
    {
        [Serializable] private sealed class ReactionChoiceBody { public string presetId; }
        [Serializable] private sealed class ReactionMuteBody { public bool muted; }
        [Serializable] private sealed class ReactionReportBody { public string reason; }

        private string _reactionCatalogRoom;
        private int _reactionScope = -1, _reactionRequestGeneration;
        private bool _reactionOpen, _reactionPending, _reactionUnavailable;
        private double _reactionRefreshAt, _reactionDeadline;
        private ResultReactionView _reactionView;

        internal bool ResultReactionsOpen => IsCurrentReactionRoom(_reactionScope) && _reactionOpen;
        internal bool ResultReactionsPending => ResultReactionsOpen && _reactionPending;
        internal bool ResultReactionsUnavailable => ResultReactionsOpen && _reactionUnavailable;
        internal ResultReactionView ResultReactions =>
            ResultReactionsOpen && _reactionView != null &&
            (_reactionView.phase == ResultReactionView.Closed || Time.realtimeSinceStartupAsDouble < _reactionDeadline)
                ? _reactionView : null;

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
            _reactionRequestGeneration++;
            _reactionOpen = open;
            _reactionPending = _reactionUnavailable = false;
            _reactionView = null;
            _reactionRefreshAt = 0;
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
            if (ResultReactions is { phase: ResultReactionView.Choosing, canChoose: true } &&
                ResultReactionView.KnownPreset(presetId))
                StartReactionRequest("POST", "/choice", JsonUtility.ToJson(new ReactionChoiceBody { presetId = presetId }));
        }

        internal void MuteResultReaction(int seat, bool muted)
        {
            if (ResultReactions is { phase: ResultReactionView.Released } view &&
                seat is >= 0 and <= 3 && seat != view.ownSeat)
                StartReactionRequest("PUT", "/mutes/" + seat, JsonUtility.ToJson(new ReactionMuteBody { muted = muted }));
        }

        internal void ReportResultReaction(int seat, string reason)
        {
            if (ResultReactions is not { phase: ResultReactionView.Released } view || seat == view.ownSeat ||
                Array.IndexOf(view.reportedSeats, seat) >= 0 || !Array.Exists(view.items, item => item.seat == seat) ||
                reason is not ("harassment" or "suspected-signaling" or "other-policy"))
                return;
            StartReactionRequest("POST", "/reports/" + seat, JsonUtility.ToJson(new ReactionReportBody { reason = reason }));
        }

        private bool IsCurrentReactionRoom(int generation) =>
            !_stopped && generation == _roomGeneration && !string.IsNullOrEmpty(_token) &&
            !AwaitingRoomState && State?.room is { mode: "free", phase: (int)GamePhase.Finished } room &&
            string.Equals(room.id, _roomId, StringComparison.OrdinalIgnoreCase) &&
            State.game?.phase == (int)GamePhase.Finished;

        private void StartReactionRequest(string method, string suffix, string json)
        {
            if (!ResultReactionsOpen || _reactionPending || !ReactionDeliveryEnabled ||
                !Guid.TryParse(_roomId, out var match) || match == Guid.Empty ||
                !Uri.TryCreate(_baseUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && !DevPhoneEndpointGuard.IsLocalDevelopmentUrl(_baseUrl)))
                return;
            _reactionPending = true;
            _runner.StartCoroutine(ReadOrWriteReaction(method,
                "/api/v1/rooms/" + match.ToString("D") + "/result-reactions" + suffix, json,
                _reactionRequestGeneration, _hudRefresh.CaptureIdentity()));
        }

        private IEnumerator ReadOrWriteReaction(string method, string path, string json, int ticket, long identity)
        {
            var sentAt = Time.realtimeSinceStartupAsDouble;
            using (var request = new UnityWebRequest(_baseUrl + path, method))
            {
                request.downloadHandler = new DownloadHandlerBuffer();
                if (json != null)
                {
                    request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(json));
                    request.SetRequestHeader("Content-Type", "application/json");
                }
                request.SetRequestHeader("Authorization", "Bearer " + _token);
                request.redirectLimit = 0;
                request.timeout = 6;
                yield return request.SendWebRequest();
                if (_stopped || ticket != _reactionRequestGeneration || !_hudRefresh.IsCurrentIdentity(identity)) yield break;
                _reactionPending = false;
                if (!ResultReactionsOpen) yield break;
                if (method != "GET" && request.responseCode is 204 or 409)
                {
                    _reactionView = null;
                    _reactionRefreshAt = 0;
                    yield break;
                }
                ResultReactionView incoming = null;
                if (method == "GET" && request.responseCode == 200 && request.downloadedBytes <= 4096)
                {
                    try { incoming = JsonUtility.FromJson<ResultReactionView>(request.downloadHandler.text); }
                    catch (ArgumentException) { }
                }
                if (incoming == null || !incoming.IsValidFor(_roomSeat))
                {
                    _reactionView = null;
                    _reactionUnavailable = true;
                    yield break;
                }
                _reactionView = incoming;
                _reactionDeadline = sentAt + incoming.remainingMilliseconds / 1000d;
                var now = Time.realtimeSinceStartupAsDouble;
                _reactionRefreshAt = incoming.phase == ResultReactionView.Choosing
                    ? Math.Max(now + .75d, _reactionDeadline)
                    : Math.Max(now + .75d, Math.Min(_reactionDeadline, now + 5d));
            }
        }
    }
}
