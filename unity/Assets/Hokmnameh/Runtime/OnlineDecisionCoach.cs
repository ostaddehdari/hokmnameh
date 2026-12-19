using System;
using System.Collections;
using System.Text;
using Hokmnameh.Core;
using UnityEngine;
using UnityEngine.Networking;

namespace Hokmnameh.Unity
{
    internal enum DecisionCoachState { Closed, Loading, Pending, Ready, Retry, Unavailable }

    public sealed partial class OnlineClient
    {
        private const int CoachPollLimit = 10;
        private const int CoachOpenAttempts = 2;
        private const double CoachRetrySeconds = 5d;

        private readonly struct CoachScope
        {
            internal readonly Guid MatchId;
            internal readonly int RoomGeneration, Seat;
            internal readonly long Identity, TerminalVersion, AuthorityGeneration;

            internal CoachScope(Guid match, int roomGeneration, long identity, long version, int seat, long authorityGeneration)
            {
                MatchId = match;
                RoomGeneration = roomGeneration;
                Identity = identity;
                TerminalVersion = version;
                Seat = seat;
                AuthorityGeneration = authorityGeneration;
            }

            internal bool SameAs(CoachScope other) => MatchId == other.MatchId && RoomGeneration == other.RoomGeneration &&
                Identity == other.Identity && TerminalVersion == other.TerminalVersion && Seat == other.Seat &&
                RoomProjectionFence.Matches(AuthorityGeneration, other.AuthorityGeneration, true);
        }

        private CoachScope _coachScope;
        private int _coachTicket, _coachAttempts;
        private bool _coachJobAccepted;
        private double _coachRetryAfter;
        private CoachReport _coachReport;
        private readonly CoachReportLifetime _coachLifetime=new CoachReportLifetime();
        private DecisionCoachState _coachState;

        internal bool CanOpenDecisionCoach => TryCoachScope(out _);
        internal DecisionCoachState CoachState
        {
            get
            {
                if (!IsCoachScopeCurrent(_coachScope))
                {
                    if(_coachReport!=null)ClearCoachCache();
                    return DecisionCoachState.Closed;
                }
                // Also retire expired payloads while the panel is closed.
                if(_coachReport!=null)CoachCacheCurrent();
                if(_coachState==DecisionCoachState.Ready&&_coachReport==null)
                    _coachState=DecisionCoachState.Unavailable;
                return _coachState;
            }
        }
        internal CoachReport DecisionCoachReport => CoachState == DecisionCoachState.Ready ? _coachReport : null;
        private bool CoachCacheCurrent()
        {
            if(_coachReport!=null&&_coachLifetime.Current(DateTimeOffset.UtcNow,Time.realtimeSinceStartupAsDouble))return true;
            ClearCoachCache();return false;
        }
        private void ClearCoachCache(){_coachReport=null;_coachLifetime.Reset();}
        internal bool CanRetryDecisionCoach => CoachState == DecisionCoachState.Retry &&
            _coachAttempts < CoachOpenAttempts && Time.realtimeSinceStartupAsDouble >= _coachRetryAfter;

        // Only an explicit click after a fresh terminal authority snapshot
        // starts a request. The session and cursor fence is local presentation,
        // while the server independently authorizes the original member.
        internal void OpenDecisionCoach()
        {
            if (!TryCoachScope(out var scope)) return;
            if (!_coachScope.SameAs(scope))
            {
                ResetDecisionCoach();
                _coachScope = scope;
            }
            else if (CoachState is DecisionCoachState.Loading or DecisionCoachState.Pending or DecisionCoachState.Ready)
                return;
            if (CoachCacheCurrent())
            {
                _coachState = DecisionCoachState.Ready;
                return;
            }
            BeginCoachRequest(scope);
        }

        internal void RetryDecisionCoach()
        {
            if (CanRetryDecisionCoach) BeginCoachRequest(_coachScope);
        }

        internal void CloseDecisionCoach()
        {
            _coachTicket++;
            _coachState = DecisionCoachState.Closed;
        }

        internal void ResetDecisionCoach()
        {
            CloseDecisionCoach();
            _coachScope = default;
            ClearCoachCache();
            _coachAttempts = 0;
            _coachJobAccepted = false;
            _coachRetryAfter = 0d;
        }

        private void InvalidateCoachAuthority()
        {
            // A ready or in-flight report is no longer an authorized projection
            // after loss. Require an explicit open on the next fresh terminal state.
            if (_coachScope.MatchId != Guid.Empty || _coachState != DecisionCoachState.Closed || _coachReport != null)
                ResetDecisionCoach();
        }

        private bool TryCoachScope(out CoachScope scope)
        {
            scope = default;
            if (_stopped || SessionRejected || string.IsNullOrEmpty(_token) || AwaitingRoomState ||
                State?.room is not { } room || State.game == null ||
                !CoachPresentation.FinishedScope(room.mode,room.started,room.phase,State.game.phase,
                    _roomSeat,State.game.yourSeat,State.stateVersion,_lastAcceptedRoomVersion,AwaitingRoomState) ||
                !string.Equals(room.id, _roomId, StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParse(_roomId, out var match) || match == Guid.Empty ||
                !Uri.TryCreate(_baseUrl, UriKind.Absolute, out var uri) ||
                !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) ||
                (uri.Scheme != Uri.UriSchemeHttps && !DevPhoneEndpointGuard.IsLocalDevelopmentUrl(_baseUrl)))
                return false;
            scope = new CoachScope(match, _roomGeneration, _hudRefresh.CaptureIdentity(), State.stateVersion, _roomSeat, DealPresentationEpoch);
            return true;
        }

        private bool IsCoachScopeCurrent(CoachScope scope) => TryCoachScope(out var current) && current.SameAs(scope);
        private bool IsCoachTicketCurrent(CoachScope scope, int ticket) =>
            ticket == _coachTicket && _coachScope.SameAs(scope) && IsCoachScopeCurrent(scope);

        private void BeginCoachRequest(CoachScope scope)
        {
            if (!IsCoachScopeCurrent(scope)) return;
            if (_coachAttempts >= CoachOpenAttempts)
            {
                _coachState = DecisionCoachState.Unavailable;
                return;
            }
            if (Time.realtimeSinceStartupAsDouble < _coachRetryAfter)
            {
                _coachState = DecisionCoachState.Retry;
                return;
            }
            _coachAttempts++;
            ClearCoachCache();
            _coachState = DecisionCoachState.Loading;
            _runner.StartCoroutine(LoadDecisionCoach(scope, ++_coachTicket));
        }

        private IEnumerator LoadDecisionCoach(CoachScope scope, int ticket)
        {
            const string post = "POST";
            const string get = "GET";
            var method = _coachJobAccepted ? get : post;
            var url = _baseUrl + "/api/v1/rooms/" + scope.MatchId.ToString("D") + "/decision-report";
            for (int round = 0; round <= CoachPollLimit; round++)
            {
                if (!IsCoachTicketCurrent(scope, ticket)) { MarkCoachRetry(ticket); yield break; }
                using (var request = new UnityWebRequest(url, method))
                {
                    var download = new BoundedCoachDownload();
                    request.downloadHandler = download;
                    request.SetRequestHeader("Authorization", "Bearer " + _token);
                    request.SetRequestHeader("Accept", "application/json");
                    request.redirectLimit = 0;
                    request.timeout = 6;
                    var transfer = request.SendWebRequest();
                    while (!transfer.isDone)
                    {
                        if (!IsCoachTicketCurrent(scope, ticket))
                        {
                            request.Abort();
                            MarkCoachRetry(ticket);
                            yield break;
                        }
                        yield return null;
                    }
                    if (!IsCoachTicketCurrent(scope, ticket)) { MarkCoachRetry(ticket); yield break; }

                    var code = request.responseCode;
                    if (code == 401)
                    {
                        RejectRoomSession();
                        yield break;
                    }
                    if (code is 0 or 429 or 503 ||
                        (code is 200 or 202 && request.result == UnityWebRequest.Result.ConnectionError))
                    {
                        MarkCoachRetry(ticket);
                        yield break;
                    }
                    CoachReport decoded = null;
                    if (request.result == UnityWebRequest.Result.Success && (code == 200 || (code == 202 && method == post)))
                        decoded = download.Decode();
                    var receivedUtc=DateTimeOffset.UtcNow;
                    var receivedMonotonic=Time.realtimeSinceStartupAsDouble;
                    if (decoded == null || !decoded.IsValid(scope.TerminalVersion, receivedUtc) ||
                        (method == post && (code == 202) != (decoded.status == "pending")))
                    {
                        _coachState = DecisionCoachState.Unavailable;
                        yield break;
                    }
                    _coachJobAccepted = true;
                    if (decoded.status != "pending")
                    {
                        ClearCoachCache();
                        if(decoded.status=="ready"&&_coachLifetime.Start(receivedUtc,receivedMonotonic,decoded.Expiry))
                            _coachReport=decoded;
                        _coachState = _coachReport != null ? DecisionCoachState.Ready : DecisionCoachState.Unavailable;
                        yield break;
                    }
                    _coachState = DecisionCoachState.Pending;
                }

                if (round == CoachPollLimit) break;
                method = get;
                // A bounded GET backlog with increasing delays. Waiting is
                // frame-driven so leaving the final view cancels promptly.
                var waitUntil = Time.realtimeSinceStartupAsDouble + Math.Min(8d, 2d + round);
                while (Time.realtimeSinceStartupAsDouble < waitUntil)
                {
                    if (!IsCoachTicketCurrent(scope, ticket)) { MarkCoachRetry(ticket); yield break; }
                    yield return null;
                }
            }
            MarkCoachRetry(ticket);
        }

        private void MarkCoachRetry(int ticket)
        {
            if (ticket != _coachTicket) return;
            ClearCoachCache();
            _coachRetryAfter = Time.realtimeSinceStartupAsDouble + CoachRetrySeconds;
            _coachState = _coachAttempts < CoachOpenAttempts ? DecisionCoachState.Retry : DecisionCoachState.Unavailable;
        }

        private sealed class BoundedCoachDownload : DownloadHandlerScript
        {
            private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
            private readonly byte[] _body = new byte[40 * 1024];
            private int _size;

            internal BoundedCoachDownload() : base(new byte[4096]) { }

            protected override bool ReceiveData(byte[] data, int length)
            {
                if (data == null || length < 0 || length > data.Length || length > _body.Length - _size) return false;
                Buffer.BlockCopy(data, 0, _body, _size, length);
                _size += length;
                return true;
            }

            internal CoachReport Decode()
            {
                try
                {
                    var json=Utf8.GetString(_body,0,_size);
                    return RealtimeEnvelope.TryCoachReportJson(json)?JsonUtility.FromJson<CoachReport>(json):null;
                }
                catch (ArgumentException) { return null; }
            }
        }
    }
}
