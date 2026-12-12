using System;
using System.Collections;
using System.Globalization;
using System.Text;
using Hokmnameh.Core;
using UnityEngine;
using UnityEngine.Networking;

namespace Hokmnameh.Unity
{
    [Serializable] internal sealed class CoachEstimate
    {
        public double estimate, lower, upper;

        internal bool IsProbability() => lower >= 0 && lower <= estimate && estimate <= upper && upper <= 1;
    }

    [Serializable] internal sealed class CoachOption
    {
        public int ordinal;
        public bool chosen, best;
        public CoachEstimate winRate;
    }

    [Serializable] internal sealed class CoachChoice
    {
        public int selectedValue, modelBestValue, tip;
    }

    [Serializable] internal sealed class CoachQuality
    {
        public long beforeSequence;
        public int round, kind, horizon, samples;
        public string model;
        public CoachEstimate headroom;
        public CoachOption[] options;
        public CoachChoice coach;

        internal bool IsValidFor(CoachDecision row, bool expectsLabels)
        {
            if (beforeSequence != row.beforeSequence || round != row.round || kind != row.kind ||
                horizon != (row.IsTrump ? 1 : 0) || samples != row.samples || model != row.model ||
                headroom == null || !headroom.IsProbability() ||
                Math.Abs(headroom.estimate - (row.bestEstimate - row.chosenEstimate)) > 1e-9 ||
                options == null || options.Length is < 1 or > 13 || (row.IsTrump && options.Length != 4))
                return false;

            int selected = -1, best = -1;
            for (int i = 0; i < options.Length; i++)
            {
                var option = options[i];
                if (option == null || option.ordinal != i || option.winRate == null ||
                    !option.winRate.IsProbability() || option.winRate.estimate > row.bestEstimate)
                    return false;
                if (option.chosen)
                {
                    if (selected >= 0 || option.winRate.estimate != row.chosenEstimate ||
                        option.winRate.lower != row.chosenLower || option.winRate.upper != row.chosenUpper)
                        return false;
                    selected = i;
                }
                if (option.best)
                {
                    if (best >= 0 || option.winRate.estimate != row.bestEstimate) return false;
                    best = i;
                }
            }
            if (selected < 0 || best < 0) return false;
            if (!expectsLabels) return coach == null;
            if (coach == null) return false;
            if (row.IsTrump) return coach.tip == 5 && coach.selectedValue == selected && coach.modelBestValue == best;
            if ((uint)coach.selectedValue >= 52u || (uint)coach.modelBestValue >= 52u ||
                coach.selectedValue.CompareTo(coach.modelBestValue) != selected.CompareTo(best))
                return false;
            return coach.tip switch
            {
                1 => options.Length == 1,
                2 or 4 => options.Length > 1,
                3 => options.Length > 1 &&
                    HokmGame.SuitOf(coach.selectedValue) == HokmGame.SuitOf(coach.modelBestValue),
                _ => false
            };
        }
    }

    [Serializable] internal sealed class CoachDecision
    {
        public long beforeSequence;
        public int round, kind, samples;
        public string model;
        public double chosenEstimate, bestEstimate, chosenLower, chosenUpper;
        public CoachQuality quality;

        internal bool IsTrump => kind == 0;

        internal bool IsValid(long terminalVersion, bool expectsQuality, bool expectsLabels) =>
            beforeSequence > 0 && beforeSequence < terminalVersion && round is >= 1 and <= 13 &&
            kind is 0 or 1 && samples == 128 &&
            model == (IsTrump ? "classic-match-uniform-first-five-low-rank-v1" : "classic-round-uniform-low-rank-v1") &&
            chosenLower >= 0 && chosenLower <= chosenEstimate && chosenEstimate <= chosenUpper && chosenUpper <= 1 &&
            bestEstimate >= chosenEstimate && bestEstimate <= 1 &&
            (expectsQuality ? quality != null && quality.IsValidFor(this, expectsLabels) : quality == null);
    }

    [Serializable] internal sealed class CoachReport
    {
        public string modelVersion, observationVersion, status, expiresAt;
        public int observed, inspected;
        public CoachDecision[] summaries;

        [NonSerialized] internal DateTimeOffset Expiry;

        internal bool IsValid(long terminalVersion, DateTimeOffset now)
        {
            bool hasLabels = modelVersion == "classic-seat-coach-report-v3";
            bool hasQuality = hasLabels || modelVersion == "classic-seat-quality-report-v2";
            if ((!hasQuality && modelVersion != "classic-seat-baseline-report-v1") ||
                observationVersion != "hokmnameh-decision-observation-v2" ||
                !DateTimeOffset.TryParse(expiresAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiry) ||
                expiry <= now || expiry > now.AddDays(8))
                return false;
            Expiry = expiry;
            if (status is "pending" or "unavailable") return summaries == null || summaries.Length == 0;
            if (status != "ready" || observed < 0 || observed >= terminalVersion || inspected < 0 ||
                inspected > observed || inspected > 8 || summaries == null || summaries.Length > inspected)
                return false;
            long previous = 0;
            foreach (var row in summaries)
            {
                if (row == null || row.beforeSequence <= previous ||
                    !row.IsValid(terminalVersion, hasQuality, hasLabels)) return false;
                previous = row.beforeSequence;
            }
            return true;
        }
    }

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
            internal readonly long Identity, TerminalVersion;

            internal CoachScope(Guid match, int roomGeneration, long identity, long version, int seat)
            {
                MatchId = match;
                RoomGeneration = roomGeneration;
                Identity = identity;
                TerminalVersion = version;
                Seat = seat;
            }

            internal bool SameAs(CoachScope other) => MatchId == other.MatchId && RoomGeneration == other.RoomGeneration &&
                Identity == other.Identity && TerminalVersion == other.TerminalVersion && Seat == other.Seat;
        }

        private CoachScope _coachScope;
        private int _coachTicket, _coachAttempts;
        private bool _coachJobAccepted;
        private double _coachRetryAfter;
        private CoachReport _coachReport;
        private DecisionCoachState _coachState;

        internal bool CanOpenDecisionCoach => TryCoachScope(out _);
        internal DecisionCoachState CoachState
        {
            get
            {
                if (!IsCoachScopeCurrent(_coachScope)) return DecisionCoachState.Closed;
                if (_coachState == DecisionCoachState.Ready &&
                    (_coachReport == null || _coachReport.Expiry <= DateTimeOffset.UtcNow))
                    return DecisionCoachState.Unavailable;
                return _coachState;
            }
        }
        internal CoachReport DecisionCoachReport => CoachState == DecisionCoachState.Ready ? _coachReport : null;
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
            if (_coachReport != null && _coachReport.Expiry > DateTimeOffset.UtcNow)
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
            _coachReport = null;
            _coachAttempts = 0;
            _coachJobAccepted = false;
            _coachRetryAfter = 0d;
        }

        private bool TryCoachScope(out CoachScope scope)
        {
            scope = default;
            if (_stopped || SessionRejected || string.IsNullOrEmpty(_token) || AwaitingRoomState ||
                State?.room is not { started: true, mode: "free" or "practice", phase: (int)GamePhase.Finished } room ||
                State.game?.phase != (int)GamePhase.Finished || State.game.yourSeat != _roomSeat ||
                _roomSeat is < 0 or > 3 || State.stateVersion is < 1 or > 2048 ||
                State.stateVersion != _lastAcceptedRoomVersion ||
                !string.Equals(room.id, _roomId, StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParse(_roomId, out var match) || match == Guid.Empty ||
                !Uri.TryCreate(_baseUrl, UriKind.Absolute, out var uri) ||
                !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) ||
                (uri.Scheme != Uri.UriSchemeHttps && !DevPhoneEndpointGuard.IsLocalDevelopmentUrl(_baseUrl)))
                return false;
            scope = new CoachScope(match, _roomGeneration, _hudRefresh.CaptureIdentity(), State.stateVersion, _roomSeat);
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
            _coachReport = null;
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
                    if (decoded == null || !decoded.IsValid(scope.TerminalVersion, DateTimeOffset.UtcNow) ||
                        (method == post && (code == 202) != (decoded.status == "pending")))
                    {
                        _coachState = DecisionCoachState.Unavailable;
                        yield break;
                    }
                    _coachJobAccepted = true;
                    if (decoded.status != "pending")
                    {
                        _coachReport = decoded.status == "ready" ? decoded : null;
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
            _coachReport = null;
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
                try { return JsonUtility.FromJson<CoachReport>(Utf8.GetString(_body, 0, _size)); }
                catch (ArgumentException) { return null; }
            }
        }
    }
}
