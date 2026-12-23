using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Hokmnameh.Core;
using UnityEngine;
using UnityEngine.Networking;

namespace Hokmnameh.Unity
{
    [Serializable] public sealed class OnlineGuest { public string accountId; public string nickname; public string accessToken; }
    [Serializable] public sealed class OnlineRoom { public string id; public string code; public string mode; public string rulesetVersion; public int practiceDifficulty = HokmBot.Intermediate; public int playerCount; public int phase; public bool started; public string cutPhase; public string cutDeadline; }
    [Serializable] public sealed class OnlineJoin { public OnlineRoom room; public int seat; }
    [Serializable] public sealed class OnlineProof { public long stateVersion; public string signature; }
    [Serializable] public sealed class OnlineState { public OnlineRoom room; public GameSnapshot game; public OnlineProof snapshotProof; public long stateVersion; public bool isYourTurn; public bool isYourCut; public string yourControl; public long controlEpoch; public string turnDeadline; }
    [Serializable] public sealed class OnlinePush { public string type; public string roomId; public OnlineRoom room; public GameSnapshot state; public OnlineProof snapshotProof; public long stateVersion; public bool isYourCut; public bool isYourTurn; public string yourControl; public long controlEpoch; public string turnDeadline; }
    [Serializable] public sealed class VersionedTrump { public int suit; public string actionId; public long stateVersion; }
    [Serializable] public sealed class VersionedPlay { public int card; public string actionId; public long stateVersion; }
    [Serializable] public sealed class VersionedCut { public int cutIndex; public string actionId; public long stateVersion; }
    [Serializable] public sealed class VersionedSeatControl { public int controlEpoch; public string actionId; }
    [Serializable] public sealed class OnlineProfile { public string accountId; public string nickname; public string avatarId; public long version; public long nicknameVersion; }
    [Serializable] public sealed class ProfileUpdate { public string nickname; public string avatarId; }
    [Serializable] public sealed class OnlineAcademy { public long completedRounds; public long practiceXp; public bool starterClaimed; public int starterCredit; }
    [Serializable] public sealed class OnlineAcademyRound { public string completedAt; public bool won; public int xp; public string xpState; }
    [Serializable] public sealed class OnlineAcademyHistory { public OnlineAcademyRound[] rounds; }
    [Serializable] public sealed class OnlineProgress { public string accountId; public long xp; public int level; }
    [Serializable] public sealed class OnlineReputation { public int score; public long version; }
    [Serializable] public sealed class OnlineBehaviorIncident { public string matchId; public long eventSequence; public string happenedAt; public string category; public bool appealRequested; }
    [Serializable] public sealed class OnlineBehaviorReview { public int explicitLeaveMatches; public string reviewTier; public OnlineBehaviorIncident[] incidents; }
    [Serializable] public sealed class DevPhoneChallenge { public string challengeId; public string phone; public string expiresAt; }
    [Serializable] public sealed class DevPhoneRequest { public string phone; }
    [Serializable] public sealed class DevPhoneVerify { public string challengeId; public string phone; public string code; }

    [Serializable] internal sealed class ReactionCatalogEntry
    {
        public string id;
        public string kind;
    }
    [Serializable] internal sealed class ReactionCatalogResponse
    {
        public string revision;
        public bool deliveryEnabled;
        public ReactionCatalogEntry[] items;
    }

    internal readonly struct OnlineRoomResumePoint
    {
        internal readonly string RoomId;
        internal readonly int Seat;
        internal readonly long Cursor;

        internal OnlineRoomResumePoint(string roomId, int seat, long cursor)
        {
            RoomId = roomId;
            Seat = seat;
            Cursor = cursor;
        }
    }

    // Runtime-only continuation for one exact API and account. A room entry
    // stores its address and cursor. Private snapshots live on the client.
    internal sealed class OnlineSessionMemory
    {
        private string _endpoint = "", _accountId = "", _bearer = "";
        private bool _rejected;
        private OnlineRoomResumePoint? _room;

        internal bool TryRestore(string endpoint, out string accountId, out string bearer, out bool rejected)
        {
            bool matches = _endpoint == endpoint && !string.IsNullOrEmpty(_endpoint);
            accountId = matches ? _accountId : "";
            bearer = matches ? _bearer : "";
            rejected = matches && _rejected;
            return matches && !rejected && !string.IsNullOrEmpty(bearer);
        }

        internal void Remember(string endpoint, string accountId, string bearer)
        {
            // Deliberately avoid caching a bearer for non-loopback plain HTTP.
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
                !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) ||
                !string.IsNullOrEmpty(uri.Fragment) ||
                (uri.Scheme != Uri.UriSchemeHttps && !DevPhoneEndpointGuard.IsLocalDevelopmentUrl(endpoint)))
                return;
            if (!Guid.TryParse(accountId, out var id) || id == Guid.Empty ||
                string.IsNullOrWhiteSpace(bearer)) return;
            if (_endpoint != endpoint || _accountId != accountId) _room = null;
            _endpoint = endpoint;
            _accountId = accountId;
            _bearer = bearer;
            _rejected = false;
        }

        private bool Matches(string endpoint, string accountId, string bearer) =>
            !_rejected && !string.IsNullOrEmpty(_bearer) &&
            _endpoint == endpoint && _accountId == accountId && _bearer == bearer;

        internal bool TryRememberedRoom(string endpoint, string accountId, string bearer,
            out OnlineRoomResumePoint room)
        {
            room = default;
            if (!Matches(endpoint, accountId, bearer) || _room is not { } stored) return false;
            room = stored;
            return true;
        }

        internal void RememberRoom(string endpoint, string accountId, string bearer, OnlineRoomResumePoint room)
        {
            if (!Matches(endpoint, accountId, bearer)) return;
            if (_room is { } stored && stored.RoomId == room.RoomId && stored.Cursor > room.Cursor) return;
            _room = room;
        }

        internal void ForgetRoom(string endpoint, string accountId, string bearer, string roomId)
        {
            if (Matches(endpoint, accountId, bearer) && _room is { } stored && stored.RoomId == roomId) _room = null;
        }

        internal void Reject(string endpoint, string accountId, string bearer)
        {
            if (_endpoint != endpoint || _accountId != accountId || _bearer != bearer) return;
            _room = null;
            _bearer = "";
            _accountId = "";
            // Preserve this marker until explicit recovery/new guest, rather
            // than silently creating another account on the next lobby visit.
            _rejected = true;
        }

        internal void Forget(string endpoint)
        {
            if (_endpoint != endpoint) return;
            _endpoint = _accountId = _bearer = "";
            _rejected = false;
            _room = null;
        }
    }

    // Authenticated WS state push with bounded reconnect; HTTP stays the resync fallback.
    public sealed partial class OnlineClient
    {
        private readonly MonoBehaviour _runner;
        private readonly string _baseUrl;
        private readonly string _deviceId;
        private readonly OnlineSessionMemory _sessionMemory;
        private bool _restoringIdentity;
        internal bool SessionRejected { get; private set; }
        private string _token = "";
        private string _accountId = "";
        private string _roomId = "";
        private int _roomSeat = -1;
        private long _lastAcceptedRoomVersion = -1;
        private bool _restoringRoom;
        private bool _roomJoinPending;
        private DevPhoneChallenge _phoneChallenge;
        private Coroutine _poller;
        private int _roomGeneration;
        private bool _refreshPending;
        private bool _requiresPostCommandRefresh;
        private long _commandRecoveryEpoch;
        private bool _commandPending;
        private bool _waitingForSnapshot = true;
        internal long DealPresentationEpoch { get; private set; }
        private double _lastHttpSnapshotAt = double.NegativeInfinity;
        private double _lastSocketSnapshotAt = double.NegativeInfinity;
        private DateTimeOffset? _phaseDeadlineUtc;
        private OnlineRealtime _realtime;
        private long _observedConnectionEpoch;
        private readonly OnboardingFlow _onboarding = new OnboardingFlow();
        private bool _practiceProfilePending;
        private readonly HudRefreshGate _hudRefresh = new HudRefreshGate();
        private bool _stopped;
        private float _lastHudRefresh = -30f;
        public string Status { get; private set; } = "Not signed in";
        public OnlineProfile Profile { get; private set; }
        private bool _starterCatalogRequested;
        internal IReadOnlyList<int> StarterAvatars { get; private set; } = StarterAvatarCatalog.Bundled;
        internal bool ReactionPreviewPending { get; private set; }
        internal bool ReactionPreviewAvailable { get; private set; }
        internal bool ReactionDeliveryEnabled { get; private set; }
        public OnlineProgress Progress { get; private set; }
        public OnlineAcademy Academy { get; private set; }
        public bool AcademyClaimPending { get; private set; }
        internal bool AcademyClaimUnconfirmed { get; private set; }
        internal OnlineAcademyHistory AcademyHistory { get; private set; }
        internal bool AcademyHistoryPending { get; private set; }
        internal bool AcademyHistoryUnavailable { get; private set; }
        private int _academyHistoryGeneration;
        private int _academyGeneration;
        public OnlineReputation Reputation { get; private set; }
        public OnlineBehaviorReview BehaviorReview { get; private set; }
        public bool BehaviorPending { get; private set; }
        internal bool BehaviorReviewUnavailable { get; private set; }
        internal bool BehaviorAppealFailed { get; private set; }
        public OnlineState State { get; private set; }
        public string InviteCode { get; private set; } = "";
        internal bool HasRoom => !string.IsNullOrEmpty(_roomId);
        internal bool CanResumeRememberedRoom => !_stopped && !HasRoom && !_roomJoinPending && Profile != null &&
            _sessionMemory != null && _sessionMemory.TryRememberedRoom(_baseUrl, _accountId, _token, out _);
        private long CurrentConnectionEpoch => _realtime?.ConnectionEpoch ?? 0;
        private bool TransportUnchanged => CurrentConnectionEpoch == _observedConnectionEpoch;
        private bool HasLiveSocket => _observedConnectionEpoch > 0 && TransportUnchanged;
        private bool HasFreshAuthority => OnlineAuthorityFreshness.IsFresh(Time.realtimeSinceStartupAsDouble,
            _lastHttpSnapshotAt, _lastSocketSnapshotAt, TransportUnchanged, HasLiveSocket);
        private bool CanSendRoomCommand => !_waitingForSnapshot && !_commandPending &&
            State != null && HasFreshAuthority;
        public bool CanTakeTurn => CanSendRoomCommand && State.isYourTurn;
        public bool CanCut => CanSendRoomCommand && State.isYourCut && IsCutPending;
        public bool CanChangeControl => CanSendRoomCommand && State.room.started && State.room.phase != (int)GamePhase.Finished;
        public bool AwaitingRoomState => !string.IsNullOrEmpty(_roomId) &&
            (_waitingForSnapshot || State == null || !HasFreshAuthority);
        public bool IsCutPending => State?.room?.cutPhase == "CUT_PENDING";
        internal enum LinkState { NoRoom, Synchronizing, Live, HttpFallback, Reconnecting }

        internal int? RemainingPhaseSeconds
        {
            get
            {
                if (AwaitingRoomState || !_phaseDeadlineUtc.HasValue) return null;
                double left = (_phaseDeadlineUtc.Value - DateTimeOffset.UtcNow).TotalSeconds;
                return (int)Math.Min(int.MaxValue, Math.Max(0, Math.Ceiling(left)));
            }
        }

        internal LinkState Connection => string.IsNullOrEmpty(_roomId) ? LinkState.NoRoom :
            _waitingForSnapshot || !TransportUnchanged || (HasLiveSocket && !HasFreshAuthority)
                ? LinkState.Synchronizing :
            HasLiveSocket ? LinkState.Live :
            HasFreshAuthority ? LinkState.HttpFallback : LinkState.Reconnecting;
        public OnlineClient(MonoBehaviour runner, string baseUrl) : this(runner, baseUrl, null, false) { }

        internal OnlineClient(MonoBehaviour runner, string baseUrl, OnlineSessionMemory sessionMemory, bool restoreIdentity = true)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            if(AndroidCandidateResource.Read() is not { } binding||!binding.Allows(baseUrl))
                throw new ArgumentException("Android candidate endpoint unavailable.");
#endif
            _runner = runner; _baseUrl = baseUrl.TrimEnd('/');
            _sessionMemory = sessionMemory;
            if (restoreIdentity && sessionMemory != null)
            {
                _restoringIdentity = sessionMemory.TryRestore(_baseUrl, out _accountId, out _token, out bool rejected);
                SessionRejected = rejected;
                if (rejected) Status = "Previous session unavailable. Recover by phone or start a new guest.";
                else if (_restoringIdentity) Status = "Restoring your profile...";
            }
            const string deviceKey = "hokm-device-id-v1";
            var saved = PlayerPrefs.GetString(deviceKey, "");
            if (!Guid.TryParse(saved, out var id) || id == Guid.Empty)
            {
                saved = Guid.NewGuid().ToString("D");
                PlayerPrefs.SetString(deviceKey, saved);
                PlayerPrefs.Save();
            }
            _deviceId = saved;
        }
        internal void RefreshAcademyHistory(bool replacePending = false)
        {
            if (_stopped || Profile == null || string.IsNullOrEmpty(_token)) return;
            if (AcademyHistoryPending && !replacePending) return;
            // Do not display a lobby-era response if the player opened the final result
            // while that request was still pending.
            int requestGeneration = ++_academyHistoryGeneration;
            AcademyHistoryPending = true;
            AcademyHistoryUnavailable = false;
            _runner.StartCoroutine(Request("GET", "/api/v1/academy/recent-rounds", null, data =>
            {
                if (requestGeneration != _academyHistoryGeneration) return;
                var history = JsonUtility.FromJson<OnlineAcademyHistory>(data);
                if (history?.rounds == null || history.rounds.Length > 20)
                    throw new FormatException("Invalid academy history");
                AcademyHistory = history;
                AcademyHistoryPending = false;
            }, null, () =>
            {
                if (requestGeneration != _academyHistoryGeneration) return;
                AcademyHistoryPending = false;
                AcademyHistoryUnavailable = true;
            }, quiet: true));
        }

        public void RequestDevPhone(string phone)
        {
            if (_stopped) return;
            if (!DevPhoneEndpointGuard.IsLocalDevelopmentUrl(_baseUrl))
            { Status = "Demo phone requires a local HTTP API"; return; }
            _phoneChallenge = null;
            _runner.StartCoroutine(Request("POST", "/api/v1/identity/dev-phone/request",
                JsonUtility.ToJson(new DevPhoneRequest { phone = phone }), data =>
                {
                    var value = JsonUtility.FromJson<DevPhoneChallenge>(data);
                    if (value == null || string.IsNullOrWhiteSpace(value.challengeId) ||
                        string.IsNullOrWhiteSpace(value.phone))
                        throw new FormatException("Phone challenge is incomplete");
                    _phoneChallenge = value;
                    Status = "Dev code requested; no SMS sent. Enter 12345.";
                }));
        }
        public void VerifyDevPhone(string code)
        {
            if (_stopped || _phoneChallenge == null) return;
            var body = new DevPhoneVerify { challengeId = _phoneChallenge.challengeId,
                phone = _phoneChallenge.phone, code = code };
            _runner.StartCoroutine(Request("POST", "/api/v1/identity/dev-phone/verify",
                JsonUtility.ToJson(body), data =>
                {
                    ApplyPhoneIdentity(data, "Demo phone verified");
                }));
        }
        public void RequestPhone(string phone)
        {
            if (_stopped) return;
            if (!Uri.TryCreate(_baseUrl, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps)
            { Status = "Verified phone needs an HTTPS API"; return; }
            _phoneChallenge = null;
            _runner.StartCoroutine(Request("POST", "/api/v1/identity/phone/request",
                JsonUtility.ToJson(new DevPhoneRequest { phone = phone }), data =>
                {
                    var value = JsonUtility.FromJson<DevPhoneChallenge>(data);
                    if (value == null || string.IsNullOrWhiteSpace(value.challengeId) ||
                        string.IsNullOrWhiteSpace(value.phone))
                        throw new FormatException("Phone challenge is incomplete");
                    _phoneChallenge = value;
                    Status = "SMS accepted by provider. Check your phone.";
                }));
        }
        public void VerifyPhone(string code)
        {
            if (_stopped || _phoneChallenge == null) return;
            _runner.StartCoroutine(Request("POST", "/api/v1/identity/phone/verify",
                JsonUtility.ToJson(new DevPhoneVerify { challengeId = _phoneChallenge.challengeId,
                    phone = _phoneChallenge.phone, code = code }),
                data => ApplyPhoneIdentity(data, "Phone verified")));
        }
        private void ApplyPhoneIdentity(string data, string status)
        {
            var identity = JsonUtility.FromJson<OnlineGuest>(data);
            if (identity == null || string.IsNullOrWhiteSpace(identity.accountId) ||
                string.IsNullOrWhiteSpace(identity.accessToken))
                throw new FormatException("Phone identity is incomplete");
            if (!string.IsNullOrEmpty(_accountId) && identity.accountId != _accountId)
                throw new FormatException("Phone verification changed the guest account");
            _phoneChallenge = null;
            _hudRefresh.Reset();
            // Do not let a previous guest/profile callback launch work under
            // the newly issued bearer.
            _onboarding.CompleteGuest(false);
            if (_practiceProfilePending)
            {
                _practiceProfilePending = false;
                _onboarding.EndPractice();
            }
            Profile = null; Progress = null; Reputation = null; ResetAcademy();
            _academyHistoryGeneration++;
            AcademyHistory = null; AcademyHistoryPending = false; AcademyHistoryUnavailable = false;
            _accountId = identity.accountId;
            _token = identity.accessToken;
            // An existing room is bound to the old bearer and generation, not
            // merely the same account ID. Preserve its cursor/seat, but discard
            // old private state and reopen only through the new bearer.
            ResetRoomRequestsForBearerChange();
            _restoringIdentity = SessionRejected = false;
            _sessionMemory?.Remember(_baseUrl, _accountId, _token);
            Status = status;
            RefreshProfile();
            RefreshHud();
            if (!string.IsNullOrEmpty(_roomId)) Refresh();
        }
        public void CreateGuest(Action onReady = null)
        {
            if (_stopped || SessionRejected) return;
            if (!string.IsNullOrEmpty(_token) && Profile != null) { onReady?.Invoke(); return; }
            if (!_onboarding.RequestGuest(onReady)) return;
            if (!string.IsNullOrEmpty(_token))
            {
                RefreshProfile(() =>
                {
                    if (_restoringIdentity)
                    {
                        _restoringIdentity = false;
                        Status = "Signed in as " + Profile.nickname;
                        RefreshHud();
                    }
                    _onboarding.CompleteGuest(true);
                }, () => _onboarding.CompleteGuest(false));
                return;
            }
            var identity = _hudRefresh.CaptureIdentity();
            _runner.StartCoroutine(Request("POST", "/api/v1/identity/guest", null, data =>
            {
                var guest = JsonUtility.FromJson<OnlineGuest>(data);
                if (guest == null || string.IsNullOrWhiteSpace(guest.accountId) ||
                    string.IsNullOrWhiteSpace(guest.accessToken))
                    throw new FormatException("Guest response is incomplete");
                _hudRefresh.Reset();
                Progress = null;
                Reputation = null;
                ResetAcademy();
                _accountId = guest.accountId;
                _token = guest.accessToken;
                _sessionMemory?.Remember(_baseUrl, _accountId, _token);
                Status = "Signed in as " + guest.nickname;
                RefreshHud();
                RefreshProfile(() => _onboarding.CompleteGuest(true),
                    () => _onboarding.CompleteGuest(false));
            }, null, () => _onboarding.CompleteGuest(false),
                isCurrent: () => _hudRefresh.IsCurrentIdentity(identity)));
        }
        public void RefreshProfile(Action onReady = null, Action onFailure = null)
        {
            if (_stopped || string.IsNullOrEmpty(_token)) return;
            var identity = _hudRefresh.CaptureIdentity();
            _runner.StartCoroutine(Request("GET", "/api/v1/profile", null,
                data => {
                    var profile = JsonUtility.FromJson<OnlineProfile>(data);
                    if (profile == null || profile.accountId != _accountId ||
                        string.IsNullOrWhiteSpace(profile.avatarId))
                        throw new FormatException("Profile response is incomplete");
                    ApplyProfileSnapshot(profile);
                    if (!_starterCatalogRequested)
                    {
                        _starterCatalogRequested = true;
                        _runner.StartCoroutine(LoadStarterAvatars());
                    }
                    onReady?.Invoke();
                },
                null, onFailure, isCurrent: () => _hudRefresh.IsCurrentIdentity(identity),
                onUnauthorized: RejectRestoredIdentity));
        }

        private void ResetRoomRequestsForBearerChange()
        {
            CloseRankedPlayerStatus();
            ResetDecisionCoach();
            _roomGeneration++;
            if (_roomJoinPending) _onboarding.EndPractice();
            _roomJoinPending = false;
            PracticeRematchPending = PracticeRematchFailed = false;
            _refreshPending = _commandPending = false;
            _commandRecoveryEpoch++;
            if (string.IsNullOrEmpty(_roomId)) return;
            _requiresPostCommandRefresh = true;
            InvalidateDealPresentation();
            _lastHttpSnapshotAt = _lastSocketSnapshotAt = double.NegativeInfinity;
            _phaseDeadlineUtc = null;
            State = null; // Never show the last private state under a new bearer.
            _realtime?.Dispose();
            _realtime = null;
            _observedConnectionEpoch = 0;
            _restoringRoom = true;
        }

        private void ClearLocalRoom()
        {
            CloseRankedPlayerStatus();
            ResetDecisionCoach();
            _roomGeneration++;
            _roomJoinPending = false;
            PracticeRematchPending = PracticeRematchFailed = false;
            _refreshPending = _commandPending = _requiresPostCommandRefresh = false;
            _roomId = InviteCode = "";
            _roomSeat = -1;
            _lastAcceptedRoomVersion = -1;
            _restoringRoom = false;
            State = null;
            _phaseDeadlineUtc = null;
            _lastHttpSnapshotAt = _lastSocketSnapshotAt = double.NegativeInfinity;
            InvalidateDealPresentation();
            _realtime?.Dispose();
            _realtime = null;
            _observedConnectionEpoch = 0;
            if (_poller != null) _runner.StopCoroutine(_poller);
            _poller = null;
        }

        private void RejectRoomSession()
        {
            // An authoritative HTTP 401 is not a transient reconnect failure.
            // Stop sending the old bearer and require explicit account recovery.
            _sessionMemory?.Reject(_baseUrl, _accountId, _token);
            _token = _accountId = "";
            _restoringIdentity = false;
            SessionRejected = true;
            _hudRefresh.Reset();
            _onboarding.CompleteGuest(false);
            _onboarding.EndPractice();
            _practiceProfilePending = false;
            Profile = null; Progress = null; Reputation = null;
            ResetAcademy();
            _academyHistoryGeneration++;
            AcademyHistory = null; AcademyHistoryPending = AcademyHistoryUnavailable = false;
            ClearLocalRoom();
            Status = "Session unavailable. Recover by phone or explicitly start a new guest.";
        }

        private void RejectRestoredIdentity()
        {
            // Only recovery's authoritative profile 401 ends continuation.
            // A timeout or other HTTP error is retryable with the same account.
            if (!_restoringIdentity) return;
            _sessionMemory?.Reject(_baseUrl, _accountId, _token);
            _restoringIdentity = false;
            SessionRejected = true;
            CloseRankedPlayerStatus();
            _token = _accountId = "";
            _hudRefresh.Reset();
            _onboarding.CompleteGuest(false);
            _onboarding.EndPractice();
            ResetAcademy();
            Status = "Previous session unavailable. Recover by phone or start a new guest.";
        }
        // Cosmetic metadata is public and optional. A legacy or unavailable API leaves
        // the built-in choices intact without overwriting profile status or sending tokens.
        private IEnumerator LoadStarterAvatars()
        {
            using (var request = UnityWebRequest.Get(_baseUrl + "/api/v1/catalog/cosmetics"))
            {
                request.timeout = 6;
                yield return request.SendWebRequest();
                if (_stopped || request.result != UnityWebRequest.Result.Success) yield break;
                var choices = StarterAvatarCatalog.Parse(request.downloadHandler.text);
                if (choices != null) StarterAvatars = choices;
            }
        }

        // The metadata request carries no auth or room details. Delivery also
        // requires a separate authorized, current result view.
        internal void LoadReactionPreview()
        {
            if (_stopped || ReactionPreviewPending || ReactionPreviewAvailable) return;
            ReactionPreviewPending = true;
            _runner.StartCoroutine(GetReactionPreview());
        }

        private IEnumerator GetReactionPreview()
        {
            using (var request = UnityWebRequest.Get(_baseUrl + "/api/v1/catalog/table-reactions"))
            {
                request.timeout = 6;
                request.redirectLimit = 0;
                yield return request.SendWebRequest();
                ReactionPreviewPending = false;
                if (_stopped || request.result != UnityWebRequest.Result.Success ||
                    request.downloadedBytes > 8192) yield break;
                ReactionPreviewAvailable = MatchesReactionPreview(request.downloadHandler.text, out var delivery);
                ReactionDeliveryEnabled = ReactionPreviewAvailable && delivery;
            }
        }

        private static bool MatchesReactionPreview(string json, out bool delivery)
        {
            delivery = false;
            if (string.IsNullOrWhiteSpace(json)) return false;
            ReactionCatalogResponse catalog;
            try { catalog = JsonUtility.FromJson<ReactionCatalogResponse>(json); }
            catch (ArgumentException) { return false; }
            if (catalog?.revision != "table-reactions-v1" || catalog.items?.Length != 5) return false;
            // Exact supported set, no duplicate, and no dynamic text or glyph renderer.
            int seen = 0;
            foreach (var item in catalog.items)
            {
                int bit = (item?.id, item?.kind) switch
                {
                    ("gg", "phrase") => 1,
                    ("thanks", "phrase") => 2,
                    ("congrats", "phrase") => 4,
                    ("applause", "sticker") => 8,
                    ("handshake", "sticker") => 16,
                    _ => 0
                };
                if (bit == 0 || (seen & bit) != 0) return false;
                seen |= bit;
            }
            delivery = catalog.deliveryEnabled;
            return seen == 31;
        }

        private void ApplyProfileSnapshot(OnlineProfile incoming)
        {
            // Profile reads and saves can complete out of order. Keep the latest
            // complete snapshot, including the pair used for the next If-Match.
            var current = Profile;
            if (current != null && current.accountId == incoming.accountId &&
                (incoming.version < current.version || incoming.nicknameVersion < current.nicknameVersion)) return;
            Profile = incoming;
        }

        public void SaveProfile(string nickname, string avatarId, Action onSaved = null,
            Action onFailure = null)
        {
            if (_stopped || Profile == null || string.IsNullOrEmpty(_token))
            { onFailure?.Invoke(); return; }
            if (Profile.nickname == nickname && Profile.avatarId == avatarId)
            { onSaved?.Invoke(); return; }
            var update = new ProfileUpdate { nickname = nickname, avatarId = avatarId };
            var identity = _hudRefresh.CaptureIdentity();
            _runner.StartCoroutine(Request("PUT", "/api/v1/profile", JsonUtility.ToJson(update),
                data => {
                    var profile = JsonUtility.FromJson<OnlineProfile>(data);
                    if (profile == null || profile.accountId != _accountId ||
                        string.IsNullOrWhiteSpace(profile.avatarId))
                        throw new FormatException("Profile save response is incomplete");
                    ApplyProfileSnapshot(profile);
                    Status = "Profile saved";
                    onSaved?.Invoke();
                },
                "\"" + Profile.version + ":" + Profile.nicknameVersion + "\"", () =>
                { RefreshProfile(); onFailure?.Invoke(); },
                isCurrent: () => _hudRefresh.IsCurrentIdentity(identity)));
        }
        public void StartPractice(string nickname, string avatarId, int difficulty = HokmBot.Intermediate)
        {
            if (!string.IsNullOrEmpty(_roomId) || _stopped) return;
            if (Profile == null) { CreateGuest(() => StartPractice(nickname,avatarId,difficulty)); return; }
            if (!_onboarding.BeginPractice()) return;
            _practiceProfilePending = true;
            SaveProfile(nickname, avatarId, () =>
                {
                    _practiceProfilePending = false;
                    CreateRoom(true, practiceDifficulty: difficulty);
                }, () =>
                {
                    _practiceProfilePending = false;
                    _onboarding.EndPractice();
                });
        }
        public void RefreshHud()
        {
            if (_stopped || string.IsNullOrEmpty(_token)) return;
            _lastHudRefresh = Time.realtimeSinceStartup;
            RefreshAcademy();
            var progressRequest = _hudRefresh.BeginProgress();
            var reputationRequest = _hudRefresh.BeginReputation();
            _runner.StartCoroutine(Request("GET", "/api/v1/profile/progress", null,
                data => {
                    var progress = JsonUtility.FromJson<OnlineProgress>(data);
                    if (progress == null || progress.accountId != _accountId ||
                        progress.level < 1 || progress.xp < 0)
                        throw new FormatException("Progress response is incomplete");
                    Progress = progress;
                }, isCurrent: () => _hudRefresh.IsCurrentProgress(progressRequest)));
            _runner.StartCoroutine(Request("GET", "/api/v1/profile/reputation", null,
                data => {
                    var reputation = JsonUtility.FromJson<OnlineReputation>(data);
                    if (reputation == null || reputation.version < 1)
                        throw new FormatException("Reputation response is incomplete");
                    Reputation = reputation;
                }, isCurrent: () => _hudRefresh.IsCurrentReputation(reputationRequest)));
        }
        private void ResetAcademy()
        {
            ++_academyGeneration;
            Academy = null;
            AcademyClaimPending = false;
            AcademyClaimUnconfirmed = false;
        }
        private void ApplyAcademy(string data)
        {
            var progress = JsonUtility.FromJson<OnlineAcademy>(data);
            if (progress == null || progress.completedRounds < 0 || progress.practiceXp < 0 ||
                (progress.starterClaimed ? progress.starterCredit != 200 : progress.starterCredit != 0))
                throw new FormatException("Academy progress response is incomplete");
            Academy = progress;
        }
        public void RefreshAcademy()
        {
            if (_stopped || string.IsNullOrEmpty(_token) || AcademyClaimPending) return;
            int generation = ++_academyGeneration;
            _runner.StartCoroutine(Request("GET", "/api/v1/academy/progress", null, data =>
            {
                if (generation != _academyGeneration) return;
                ApplyAcademy(data);
                AcademyClaimUnconfirmed = false;
            }));
        }
        public void RefreshBehavior()
        {
            if (_stopped || BehaviorPending || string.IsNullOrEmpty(_token)) return;
            BehaviorPending = true;
            BehaviorReviewUnavailable = false;
            _runner.StartCoroutine(Request("GET", "/api/v1/behavior/review", null, data =>
            {
                var review = JsonUtility.FromJson<OnlineBehaviorReview>(data);
                if (review?.incidents == null || review.explicitLeaveMatches < 0 ||
                    review.reviewTier is not ("none" or "notice" or "review" or "priority-review"))
                    throw new FormatException("Invalid behavior review.");
                BehaviorReview = review;
                BehaviorPending = false;
            }, null, () =>
            {
                BehaviorPending = false;
                BehaviorReviewUnavailable = true;
            }, quiet: true));
        }

        public void AppealBehavior(OnlineBehaviorIncident incident, string reason)
        {
            if (_stopped || BehaviorPending || incident == null || incident.appealRequested ||
                incident.category != "explicit-leave" || !Guid.TryParse(incident.matchId, out var match) ||
                incident.eventSequence < 1 || (reason != "connection" && reason != "accidental" && reason != "other")) return;
            BehaviorPending = true;
            BehaviorAppealFailed = false;
            _runner.StartCoroutine(Request("POST", "/api/v1/behavior/appeals/" + match.ToString("D") + "/" +
                incident.eventSequence.ToString(CultureInfo.InvariantCulture), "{\"reason\":\"" + reason + "\"}", _ =>
            {
                // A successful POST confirms receipt, not adjudication.
                incident.appealRequested = true;
                BehaviorPending = false;
            }, null, () =>
            {
                BehaviorPending = false;
                BehaviorAppealFailed = true;
            }, quiet: true));
        }
        public void ClaimAcademyStarter()
        {
            if (_stopped || AcademyClaimPending || Academy == null || Academy.starterClaimed ||
                Academy.completedRounds == 0 || string.IsNullOrEmpty(_token)) return;
            AcademyClaimPending = true;
            AcademyClaimUnconfirmed = false;
            int generation = ++_academyGeneration;
            _runner.StartCoroutine(Request("POST", "/api/v1/academy/starter-credit/claim", null, data =>
            {
                if (generation != _academyGeneration) return;
                ApplyAcademy(data);
                AcademyClaimPending = false;
                AcademyClaimUnconfirmed = !Academy.starterClaimed && Academy.completedRounds > 0;
            }, null, () =>
            {
                if (generation != _academyGeneration) return;
                AcademyClaimPending = false;
                AcademyClaimUnconfirmed = true;
            }, quiet: true));
        }
        public void CreateRoom(bool practice, bool requireCut = false, int practiceDifficulty = HokmBot.Intermediate)
        {
            if (_stopped || _roomJoinPending || !string.IsNullOrEmpty(_roomId)) return;
            if (string.IsNullOrEmpty(_token)) { CreateGuest(() => CreateRoom(practice, requireCut, practiceDifficulty)); return; }
            int generation = _roomGeneration;
            long identity = _hudRefresh.CaptureIdentity();
            _roomJoinPending = true;
            ReportBetaStep("connect-attempt");
            _runner.StartCoroutine(Request("POST", requireCut ? "/api/v2/rooms" : "/api/v1/rooms",
            practice ? "{\"mode\":\"practice\",\"practiceDifficulty\":" + practiceDifficulty.ToString(CultureInfo.InvariantCulture) + "}" : "{\"mode\":\"free\"}", data =>
            {
                SetRoom(JsonUtility.FromJson<OnlineJoin>(data));
                ReportBetaStep("connect-ok");
                if (practice) _onboarding.EndPractice();
            }, null, () =>
            {
                if (generation != _roomGeneration) return;
                _roomJoinPending = false;
                ReportBetaStep("connect-failed");
                if (practice) _onboarding.EndPractice();
            }, isCurrent: () => generation == _roomGeneration && _hudRefresh.IsCurrentIdentity(identity),
                onUnauthorized: RejectRoomSession));
        }
        internal bool PracticeRematchPending { get; private set; }
        internal bool PracticeRematchFailed { get; private set; }
        internal bool CanRematchPractice => !_stopped && !string.IsNullOrEmpty(_token) &&
            CanSendRoomCommand && !PracticeRematchPending && State.room is { } room &&
            room.id == _roomId && room.mode == "practice" && room.started &&
            room.phase == (int)GamePhase.Finished && State.game?.phase == (int)GamePhase.Finished &&
            room.practiceDifficulty is >= HokmBot.Beginner and <= HokmBot.Hard;

        internal void RematchPractice(Action onJoined)
        {
            if (!CanRematchPractice) return;
            int generation = _roomGeneration;
            long identity = _hudRefresh.CaptureIdentity();
            int difficulty = State.room.practiceDifficulty;
            PracticeRematchPending = true;
            PracticeRematchFailed = false;
            string body = "{\"mode\":\"practice\",\"practiceDifficulty\":" +
                difficulty.ToString(CultureInfo.InvariantCulture) + "}";
            _runner.StartCoroutine(Request("POST", "/api/v1/rooms", body, data =>
            {
                if (generation != _roomGeneration) return;
                var joined = JsonUtility.FromJson<OnlineJoin>(data);
                if (joined?.room == null || !Guid.TryParse(joined.room.id, out var id) ||
                    id == Guid.Empty || joined.room.id == _roomId || joined.room.mode != "practice" ||
                    joined.seat != 0 || !joined.room.started || joined.room.practiceDifficulty != difficulty)
                    throw new FormatException("Invalid practice room");
                SetRoom(joined);
                onJoined?.Invoke();
            }, onFailure: () =>
            {
                if (generation != _roomGeneration) return;
                PracticeRematchPending = false;
                PracticeRematchFailed = true;
            }, quiet: true, isCurrent: () => generation == _roomGeneration &&
                _hudRefresh.IsCurrentIdentity(identity), onUnauthorized: RejectRoomSession));
        }
        public void Join(string code)
        {
            if (_stopped || _roomJoinPending || !string.IsNullOrEmpty(_roomId)) return;
            if (string.IsNullOrEmpty(_token)) { CreateGuest(() => Join(code)); return; }
            int generation = _roomGeneration;
            long identity = _hudRefresh.CaptureIdentity();
            _roomJoinPending = true;
            ReportBetaStep("connect-attempt");
            _runner.StartCoroutine(Request("POST", "/api/v1/rooms/join/" + Uri.EscapeDataString(code.ToUpperInvariant()),
                null, data =>
                {
                    SetRoom(JsonUtility.FromJson<OnlineJoin>(data));
                    ReportBetaStep("connect-ok");
                },
                onFailure: () =>
                {
                    if (generation != _roomGeneration) return;
                    _roomJoinPending = false;
                    ReportBetaStep("connect-failed");
                },
                isCurrent: () => generation == _roomGeneration && _hudRefresh.IsCurrentIdentity(identity),
                onUnauthorized: RejectRoomSession));
        }
        public void ChooseTrump(int suit) => Command("/trump", JsonUtility.ToJson(new VersionedTrump
            { suit = suit, actionId = Guid.NewGuid().ToString(), stateVersion = State?.stateVersion ?? -1 }));
        public void Play(int card) => Command("/play", JsonUtility.ToJson(new VersionedPlay
            { card = card, actionId = Guid.NewGuid().ToString(), stateVersion = State?.stateVersion ?? -1 }));
        public void Cut(int index)
        {
            if (!CanCut || index < 1 || index > 51) return;
            Command("/cut", JsonUtility.ToJson(new VersionedCut { cutIndex = index,
                actionId = Guid.NewGuid().ToString(), stateVersion = State.stateVersion }), false);
        }
        public void LeaveSeat() => ChangeSeatControl("/leave");
        public void ReclaimSeat() => ChangeSeatControl("/reclaim");
        private void ChangeSeatControl(string suffix)
        {
            if (!CanChangeControl || State.controlEpoch < 0 || State.controlEpoch > int.MaxValue) return;
            Command(suffix, JsonUtility.ToJson(new VersionedSeatControl { controlEpoch = (int)State.controlEpoch,
                actionId = Guid.NewGuid().ToString() }), false);
        }
        // A recoverable gap can begin and end between GUI passes. Give presentation
        // its own local marker without changing snapshot or command eligibility.
        private void InvalidateDealPresentation()
        {
            _waitingForSnapshot = true;
            DealPresentationEpoch++;
            InvalidateRoomAuxiliaryAuthority();
        }

        private void InvalidateRoomAuxiliaryAuthority()
        {
            InvalidateReactionAuthority();
            InvalidateSponsorAuthority();
            InvalidateCoachAuthority();
        }
        private void Command(string suffix, string body, bool requireTurn = true)
        {
            if (_stopped || string.IsNullOrEmpty(_roomId) || _commandPending) return;
            if (!CanSendRoomCommand || (requireTurn && !CanTakeTurn))
            {
                if (CanSendRoomCommand) return;
                Status = "Wait for the room to reconnect before playing.";
                Refresh();
                return;
            }
            int generation = _roomGeneration;
            long identity = _hudRefresh.CaptureIdentity();
            _commandPending = true;
            _runner.StartCoroutine(Request("POST", "/api/v2/rooms/" + _roomId + suffix, body, data =>
            {
                if (generation != _roomGeneration) return;
                _commandPending = false;
                if (!TryReadHttpRoomState(data,out var incoming)||!ApplyState(incoming)) RecoverRoomCommand();
            }, null, () =>
            {
                if (generation != _roomGeneration) return;
                _commandPending = false;
                RecoverRoomCommand();
            }, isCurrent: () => generation == _roomGeneration && _hudRefresh.IsCurrentIdentity(identity),
                onUnauthorized: RejectRoomSession));
        }

        private void RecoverRoomCommand()
        {
            // The server may have applied the action before the response was lost.
            // Never resend it automatically; request a read that starts after the failure.
            InvalidateRoomSnapshotAuthority();
            Refresh();
        }

        private void InvalidateRoomSnapshotAuthority()
        {
            _commandRecoveryEpoch++;
            _requiresPostCommandRefresh = true;
            _lastHttpSnapshotAt = _lastSocketSnapshotAt = double.NegativeInfinity;
            InvalidateDealPresentation();
        }

        private void SetRoom(OnlineJoin joined)
        {
            if (joined?.room == null || !Guid.TryParse(joined.room.id, out var roomId) ||
                roomId == Guid.Empty || joined.seat < 0 || joined.seat > 3 || string.IsNullOrEmpty(_token))
                throw new FormatException("Incomplete room membership");
            var point = new OnlineRoomResumePoint(joined.room.id, joined.seat, -1);
            if (_sessionMemory != null && _sessionMemory.TryRememberedRoom(_baseUrl, _accountId, _token, out var previous) &&
                previous.RoomId == point.RoomId && previous.Seat == point.Seat) point = previous;
            _sessionMemory?.RememberRoom(_baseUrl, _accountId, _token, point);
            BeginRoom(point, joined.room.code, restoring: false);
        }

        internal void ResumeRememberedRoom()
        {
            if (!CanResumeRememberedRoom || !_sessionMemory.TryRememberedRoom(_baseUrl, _accountId, _token, out var room))
                return;
            BeginRoom(room, "", restoring: true);
        }

        private void BeginRoom(OnlineRoomResumePoint room, string inviteCode, bool restoring)
        {
            CloseRankedPlayerStatus();
            ResetDecisionCoach();
            _roomGeneration++;
            _roomJoinPending = false;
            PracticeRematchPending = false;
            PracticeRematchFailed = false;
            _refreshPending = false;
            _commandPending = false;
            _requiresPostCommandRefresh = true;
            InvalidateDealPresentation();
            _lastHttpSnapshotAt = _lastSocketSnapshotAt = double.NegativeInfinity;
            _roomId = room.RoomId;
            _roomSeat = room.Seat;
            _lastAcceptedRoomVersion = room.Cursor;
            _restoringRoom = restoring;
            InviteCode = inviteCode;
            Status = restoring ? "Resuming your room…" : "Room " + InviteCode + " | seat " + room.Seat;
            State = null;
            _phaseDeadlineUtc = null;
            _realtime?.Dispose();
            _realtime = restoring ? null : new OnlineRealtime(_baseUrl, _roomId, _token);
            _observedConnectionEpoch = CurrentConnectionEpoch;
            Refresh();
            if (_poller != null) _runner.StopCoroutine(_poller);
            _poller = _runner.StartCoroutine(Poll());
        }
        private bool ObserveTransport()
        {
            var epoch = CurrentConnectionEpoch;
            if (epoch == _observedConnectionEpoch) return false;
            _observedConnectionEpoch = epoch;
            // Even a reconnect between two Unity polls invalidates old freshness
            // and the presentation baseline, independent of the new snapshot.
            InvalidateDealPresentation();
            _requiresPostCommandRefresh = true;
            _lastHttpSnapshotAt = _lastSocketSnapshotAt = double.NegativeInfinity;
            return true;
        }

        private IEnumerator Poll()
        {
            double lastFallback = double.NegativeInfinity;
            while (!string.IsNullOrEmpty(_roomId))
            {
                yield return new WaitForSecondsRealtime(0.1f);
                bool transportChanged = ObserveTransport();
                var realtime = _realtime;
                if (realtime != null && realtime.TryRead(out var json, out var epoch))
                {
                    try
                    {
                        var push = RealtimeEnvelope.TryRoomStateVersion(json,true,out var wireVersion)
                            ? JsonUtility.FromJson<OnlinePush>(json) : null;
                        // HTTP can legitimately have advanced past a WS frame.
                        // Ignore stale/foreign-epoch messages without starving
                        // the authority lease and bounded refresh below.
                        if (epoch == _observedConnectionEpoch && epoch == CurrentConnectionEpoch &&
                            (push == null || push.stateVersion >= _lastAcceptedRoomVersion))
                        {
                            if (push?.type == "state" && push.stateVersion == wireVersion && push.roomId == _roomId && push.room?.id == _roomId &&
                                ApplyState(new OnlineState {
                                    room = push.room, game = push.state, snapshotProof = push.snapshotProof,
                                    stateVersion = push.stateVersion, turnDeadline = push.turnDeadline,
                                    isYourCut = push.isYourCut, yourControl = push.yourControl, controlEpoch = push.controlEpoch,
                                    isYourTurn = push.isYourTurn }))
                            {
                                _lastSocketSnapshotAt = Time.realtimeSinceStartupAsDouble;
                                if (!_requiresPostCommandRefresh) _waitingForSnapshot = false;
                                realtime.Acknowledge(epoch, push.stateVersion);
                            }
                            else InvalidateRoomSnapshotAuthority();
                        }
                    }
                    catch (Exception) { InvalidateRoomSnapshotAuthority(); }
                }
                if (transportChanged) Refresh(); // Includes a reconnect between two polls.
                // The live socket can be open while its authority lease expires.
                // Clear the terminal-only reaction projection before accepting any
                // further read or command for that room.
                if (AwaitingRoomState) InvalidateRoomAuxiliaryAuthority();
                double now = Time.realtimeSinceStartupAsDouble;
                // Healthy pongs or unrelated frames never reset this authority lease.
                // A quiet table uses a bounded authorized read to renew freshness.
                if (OnlineAuthorityFreshness.ShouldVerify(now, _lastHttpSnapshotAt, _lastSocketSnapshotAt,
                    HasLiveSocket, _waitingForSnapshot, lastFallback))
                { lastFallback = now; Refresh(); }
            }
        }
        public void Refresh()
        {
            if (_stopped || _refreshPending || string.IsNullOrEmpty(_roomId) || string.IsNullOrEmpty(_token)) return;
            ObserveTransport();
            int generation = _roomGeneration;
            long identity = _hudRefresh.CaptureIdentity();
            long epoch = _observedConnectionEpoch;
            long recoveryEpoch = _commandRecoveryEpoch;
            // The active bearer and authority-resolved room membership are the
            // resume credential. Never put a bearer in a query. An explicit
            // last-accepted cursor fences rollback and never asks for hidden history.
            string path = "/api/v1/rooms/" + _roomId + "?afterStateVersion=" +
                _lastAcceptedRoomVersion.ToString(CultureInfo.InvariantCulture);
            _refreshPending = true;
            _runner.StartCoroutine(Request("GET", path, null, data =>
            {
                if (generation != _roomGeneration) return;
                _refreshPending = false;
                // A read already in flight cannot settle the result of a later
                // command. Keep the one-request limit, then start a replacement.
                if (ObserveTransport() || epoch != _observedConnectionEpoch || recoveryEpoch != _commandRecoveryEpoch)
                {
                    Refresh();
                    return;
                }
                if (!TryReadHttpRoomState(data,out var incoming)) { InvalidateRoomSnapshotAuthority(); return; }
                // A GET may return an older cursor than an already-applied WS.
                // Do not let it settle a newer command or authority recovery.
                if (incoming != null && incoming.stateVersion < _lastAcceptedRoomVersion) return;
                if (ApplyState(incoming))
                {
                    if (_restoringRoom)
                    {
                        _realtime = new OnlineRealtime(_baseUrl, _roomId, _token);
                        _restoringRoom = false;
                        Status = "Room " + InviteCode + " | seat " + _roomSeat;
                    }
                    _lastHttpSnapshotAt = Time.realtimeSinceStartupAsDouble;
                    _requiresPostCommandRefresh = false;
                    _waitingForSnapshot = false;
                }
                else InvalidateRoomSnapshotAuthority();
            }, null, () =>
            {
                if (generation == _roomGeneration) _refreshPending = false;
            }, isCurrent: () => generation == _roomGeneration && _hudRefresh.IsCurrentIdentity(identity),
                onUnauthorized: RejectRoomSession, onHttpFailure: code =>
                {
                    if (code == 403 || code == 404)
                    {
                        // Do not silently join, claim a seat or create a room.
                        _sessionMemory?.ForgetRoom(_baseUrl, _accountId, _token, _roomId);
                        ClearLocalRoom();
                        Status = "Room unavailable for this account. Join a room explicitly.";
                    }
                    else if (code == 409)
                    {
                        // The authority is behind the retained cursor. Keep the
                        // high-watermark and require a newer authorized read.
                        State = null;
                        _requiresPostCommandRefresh = true;
                        _lastHttpSnapshotAt = _lastSocketSnapshotAt = double.NegativeInfinity;
                        InvalidateDealPresentation();
                        Status = "Room recovery paused: waiting for a current snapshot.";
                    }
                }));
        }
        private static bool TryReadHttpRoomState(string data,out OnlineState incoming)
        {
            incoming=null;
            if(!RealtimeEnvelope.TryRoomStateVersion(data,false,out var version))return false;
            try { incoming=JsonUtility.FromJson<OnlineState>(data); }
            catch (ArgumentException) { return false; }
            return incoming!=null && incoming.stateVersion==version;
        }
        private static bool HasSignatureShape(string signature)
        {
            if (signature == null || signature.Length != 64) return false;
            foreach (char c in signature)
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            return true;
        }
        private bool ApplyState(OnlineState incoming)
        {
            if (incoming?.room?.id != _roomId || _roomSeat < 0 || _roomSeat > 3 ||
                incoming.stateVersion < 0 || incoming.stateVersion < _lastAcceptedRoomVersion ||
                !OnlineSnapshotPolicy.Valid(_roomSeat, incoming.room.mode, incoming.room.rulesetVersion,
                    incoming.room.playerCount, incoming.room.phase, incoming.room.started, incoming.room.cutPhase,
                    incoming.room.cutDeadline, incoming.turnDeadline, incoming.yourControl, incoming.controlEpoch,
                    incoming.isYourTurn, incoming.isYourCut, incoming.game) ||
                (incoming.game == null ? incoming.snapshotProof != null :
                    incoming.snapshotProof == null || incoming.snapshotProof.stateVersion != incoming.stateVersion ||
                    !HasSignatureShape(incoming.snapshotProof.signature))) return false;
            var previousGame = State?.game;
            State = incoming;
            _lastAcceptedRoomVersion = incoming.stateVersion;
            InviteCode = incoming.room.code;
            if (incoming.room.started && incoming.room.phase == (int)GamePhase.Finished)
                _sessionMemory?.ForgetRoom(_baseUrl, _accountId, _token, _roomId);
            else
                _sessionMemory?.RememberRoom(_baseUrl, _accountId, _token,
                    new OnlineRoomResumePoint(_roomId, _roomSeat, _lastAcceptedRoomVersion));
            if (previousGame != null && incoming.game != null &&
                (incoming.game.round > previousGame.round ||
                 (incoming.game.phase == (int)GamePhase.Finished && previousGame.phase != incoming.game.phase)))
            {
                ReportBetaStep("hand-finished");
                if (incoming.room.mode == "practice") ReportBetaStep("tutorial-finished");
            }
            bool timedTurn = incoming.game != null && (incoming.game.phase == (int)GamePhase.ChoosingTrump ||
                incoming.game.phase == (int)GamePhase.Playing);
            string rawDeadline = IsCutPending ? incoming.room.cutDeadline : timedTurn ? incoming.turnDeadline : null;
            _phaseDeadlineUtc = DateTimeOffset.TryParse(rawDeadline, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var deadline)
                ? deadline : (DateTimeOffset?)null;
            if (State.game != null && ((previousGame != null && previousGame.round != State.game.round) ||
                State.game.phase == 0 || State.game.phase == 3) &&
                Time.realtimeSinceStartup - _lastHudRefresh >= 10f) RefreshHud();
            return true;
        }
        [Serializable] private sealed class PhoneProblem { public string title; }
        private IEnumerator Request(string method, string path, string json, Action<string> onSuccess,
            string ifMatch = null, Action onFailure = null, bool quiet = false, Func<bool> isCurrent = null,
            Action onUnauthorized = null, Action<long> onHttpFailure = null)
        {
            if (_stopped || (isCurrent != null && !isCurrent())) yield break;
            using (var request = new UnityWebRequest(_baseUrl + path, method))
            {
                request.downloadHandler = new DownloadHandlerBuffer();
                if (json != null)
                {
                    request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(json));
                    request.SetRequestHeader("Content-Type", "application/json");
                }
                if (!string.IsNullOrEmpty(_token)) request.SetRequestHeader("Authorization", "Bearer " + _token);
                bool funnel = path.StartsWith("/api/v1/beta-funnel/", StringComparison.Ordinal);
                if (funnel || path == "/api/v1/lobby/me" || path.StartsWith("/api/v1/social/",StringComparison.Ordinal) || path.StartsWith("/api/v1/royal/",StringComparison.Ordinal) || path.StartsWith("/api/v1/ranked/pilot/",StringComparison.Ordinal) || (method == "GET" && path.Contains("?afterStateVersion="))) request.redirectLimit = 0;
                if (!funnel) request.SetRequestHeader("X-Hokm-Device-Id", _deviceId);
                request.SetRequestHeader(ClientReleaseProtocol.Header, ClientReleaseProtocol.Version);
                request.SetRequestHeader(ClientReleaseProtocol.RulesHeader, ClientReleaseProtocol.Rules);
                if (!string.IsNullOrEmpty(ifMatch)) request.SetRequestHeader("If-Match", ifMatch);
                request.timeout = 12;
                yield return request.SendWebRequest();
                // Leaving the screen or superseding a scoped request invalidates
                // success, failure and status updates before any callback runs.
                if (_stopped || (isCurrent != null && !isCurrent())) yield break;
                if (request.result != UnityWebRequest.Result.Success)
                {
                    if (!quiet)
                    {
                        Status = "HTTP " + request.responseCode + " " + request.error;
                        if (path == "/api/v1/identity/phone/request")
                        {
                            // Only fixed public error codes; never render raw response text.
                            string body = request.downloadHandler.text;
                            if (!string.IsNullOrEmpty(body) && body.Length <= 4096)
                            {
                                try
                                {
                                    var problem = JsonUtility.FromJson<PhoneProblem>(body);
                                    Status = problem?.title switch
                                    {
                                        "sms_not_configured" => "SMS service is not configured (sms_not_configured). Contact support.",
                                        "sms_delivery_unavailable" => "SMS provider unavailable (sms_delivery_unavailable). Try later.",
                                        "sms_rate_limited" => "Wait before requesting another code (sms_rate_limited).",
                                        _ => Status
                                    };
                                }
                                catch (ArgumentException) { }
                            }
                        }
                    }
                    if (request.responseCode == 401) onUnauthorized?.Invoke();
                    else onHttpFailure?.Invoke(request.responseCode);
                    onFailure?.Invoke();
                }
                else
                {
                    try { if (!_stopped) onSuccess?.Invoke(request.downloadHandler.text); }
                    catch (Exception e)
                    {
                        if (!quiet) Status = "Invalid server response: " + e.Message;
                        onFailure?.Invoke();
                    }
                }
            }
        }
        public void Stop()
        {
            _stopped = true;
            CloseRankedPlayerStatus();
            _token = _accountId = "";
            ResetAcademy();
            _hudRefresh.Reset();
            _onboarding.CompleteGuest(false);
            _practiceProfilePending = false;
            _onboarding.EndPractice();
            ClearLocalRoom();
        }
    }
}

