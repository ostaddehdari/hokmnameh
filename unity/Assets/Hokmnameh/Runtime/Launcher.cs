using System;
using Hokmnameh.Core;
using UnityEngine;

namespace Hokmnameh.Unity
{
    // Functional, intentionally unstyled gameplay prototype. Replace OnGUI with designed UGUI UI.
    public sealed partial class Launcher : MonoBehaviour
    {
        private enum Mode { Menu, Practice, Host, Client, Online }
        private enum PracticeExit { None, Rematch, Academy }
        private enum LanExit { None, Home, LocalTools }
        private enum LanStart { None, Host, Join }
        private enum LanMenuError { None, InvalidAddress, InvalidCode, HostStartFailed, JoinStartFailed }
        private enum LanInviteNotice { None, Copied, Loaded, Invalid, ClipboardUnavailable }
        private Mode _mode;
        private PlayerLobbyView _lobby;
        private bool _showLobbyTools, _showAdditionalOptions;
        private readonly MatchStatusFa _localMenuFa = new MatchStatusFa("LocalMenuFa", 3f);
        private HokmGame _practice;
        private PracticeExit _practiceExit;
        private int _practiceDifficulty = HokmBot.Intermediate;
        private static readonly string[] PracticeLevels = PracticeDifficultyPresentation.ToolbarLabels();
        private readonly MatchStatusFa _botStatusFa = new MatchStatusFa("BotStatusFa", 5f);
        private LanHost _host;
        private LanClient _client;
        private LanExit _lanExit;
        private LanStart _lanStart;
        private LanMenuError _lanMenuError;
        private readonly MatchStatusFa _onlineConnectionFa = new MatchStatusFa("OnlineConnectionFa", 4f);
        private readonly MatchStatusFa _lanExitFa = new MatchStatusFa("LanExitFa", 3f);
        private readonly MatchStatusFa _lanJoinFa = new MatchStatusFa("LanJoinProgressFa", 3f);
        private readonly MatchStatusFa _lanDiscoveryFa = new MatchStatusFa("LanDiscoveryFa", 3f);
        private readonly MatchStatusFa _lanInviteFa = new MatchStatusFa("LanInvitationFa", 3f);
        private string[] _lanHostAddresses = Array.Empty<string>();
        private string _lanInvitationAddress = "";
        private Texture2D _lanAddressQr;
        private bool? _nextLanAddressQr;
        private LanInviteNotice _lanInviteNotice;
        private bool _refreshLanAddresses;
        private bool _confirmCloseLanTable;
        private bool? _nextLanClosePrompt;
        private OnlineClient _online;
        [SerializeField] private SponsoredSkinCatalog sponsoredSkinCatalog;
        private readonly OnlineSessionMemory _onlineSession = new OnlineSessionMemory();
        private string _onlineUrl = "https://srun.ir/hokmnameh";
        private bool _phoneDemo;
        private bool _phoneReal;
        private string _phoneNumber = "";
        private string _verificationCode = "";
        private string _inviteCode = "";
        private string _lastCopiedRoomId;
        private float _copiedRoomUntil;
        private string _openedReactionPreviewRoom;
        private readonly MatchStatusFa _reactionPreviewFa = new MatchStatusFa("ReactionPreviewFa");
        private readonly MatchStatusFa _freeRoomFa = new MatchStatusFa("FreeRoomFa", 3f);
        private string _hostIp = "";
        private string _lanJoinCode = "";
        private bool _showLanSeatCode;
        private readonly CutInteractionController _cutView = new CutInteractionController();
        private bool _confirmLeave;
        private bool _showBehavior;
        private OnlineBehaviorIncident _appealDraft;
        private string _appealReason;
        private readonly MatchStatusFa _behaviorFa = new MatchStatusFa("BehaviorReviewFa", 3f);
        private bool _showAcademyHistory;
        private bool _showPracticeResultHistory, _practiceResultHistoryRequested;
        private readonly MatchStatusFa _academyHistoryFa = new MatchStatusFa("AcademyHistoryFa", 3f);
        private readonly MatchStatusFa _academyStarterFa = new MatchStatusFa("AcademyStarterFa", 3f);
        private string _practiceResultRoomId;
        private string _onlinePracticeReviewRoomId;
        private string _error = "";
        private string _nickname = "";
        private int _avatarChoice = 1;
        private bool _avatarEdited;
        private long _seenProfileVersion;
        private long _seenNicknameVersion;
        private long _seenOnlineDealEpoch;
        private bool _presentationWasPaused, _cancelResumedCutDrag;
        private GUIStyle _title;
        private GUIStyle _body;
        private readonly PlayerHeader _playerHeader = new PlayerHeader();
        private readonly CardSkinResolver _cardSkins = new CardSkinResolver();
        private readonly TableFeltOptions _tableFelt = new TableFeltOptions();
        private readonly MatchTableView _matchTable = new MatchTableView();
        private Vector2 _matchScroll;
        private Vector2 _toolsScroll;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            if (FindAnyObjectByType<Launcher>() != null) return;
            var go = new GameObject("Hokmnameh Prototype Launcher");
            DontDestroyOnLoad(go);
            go.AddComponent<Launcher>();
        }
        private void Update()
        {
#if UNITY_EDITOR
            if (AdvanceRankedRehearsal()) return;
#endif
#if UNITY_EDITOR || (UNITY_INCLUDE_INSTRUMENTATION && UNITY_ANDROID)
            if (_arenaEditor.IsOpen)
            {
                _arenaEditor.Tick();
                return;
            }
#endif
            ApplyPracticeExit();
            ApplyLanExit();
            ApplyLanStart();
            if (_refreshLanAddresses)
            {
                _refreshLanAddresses = false;
                if (_mode == Mode.Host && _host != null)
                {
                    _lanHostAddresses = LanHostAddresses.Read();
                    if (Array.IndexOf(_lanHostAddresses, _lanInvitationAddress) < 0)
                    {
                        _lanInvitationAddress = "";
                        ClearLanAddressQr();
                    }
                    _lanInviteNotice = LanInviteNotice.None;
                }
            }
            if (_nextLanAddressQr.HasValue)
            {
                bool show = _nextLanAddressQr.Value;
                _nextLanAddressQr = null;
                ClearLanAddressQr();
                if (show && _mode == Mode.Host && _host != null &&
                    Array.IndexOf(_lanHostAddresses, _lanInvitationAddress) >= 0)
                    _lanAddressQr = LanAddressQr.Create(_lanInvitationAddress);
            }
            SyncLobby();
            _host?.Pump();
            _client?.Pump();
            ObserveOnlinePractice();
            if (_practice == null) return;
            for (int step = 0; step < 30; ++step)
            {
                if (_practice.Phase == GamePhase.Finished) break;
                if (_practice.Phase == GamePhase.Waiting) { _practice.StartRound(_practice.Hakem); continue; }
                int seat = _practice.Phase == GamePhase.ChoosingTrump ? _practice.Hakem : _practice.Turn;
                if (seat == 0) break;
                if (_practice.Phase == GamePhase.ChoosingTrump) _practice.ChooseTrump(seat, HokmBot.PickTrump(_practice, seat));
                else PlayPracticeCard(seat, HokmBot.ChooseCard(_practice, seat, _practiceDifficulty));
            }
        }
        private void Awake()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            _onlineUrl = AndroidCandidateResource.Read()?.api ?? "";
#endif
            Screen.sleepTimeout = SleepTimeout.NeverSleep;
            _cardSkins.Load();
            _tableFelt.Load();
            _lobby = PlayerLobbyView.Create(transform, StartOfflinePractice, StartOnlinePractice,
                StartOnlineGuest, OpenLocalTools, OpenRankedLobbyAccount);
            _lobby?.BindRoyalFocus(SubmitRoyalFocus,SubmitRoyalClaim);
            _lobby?.BindRoyalShowcase(SubmitRoyalShowcase);
            _lobby?.BindRoyalHall(SubmitRoyalHall);
            _lobby?.BindSocialPlayer(SubmitSocialPlayer);
        }
        private void OpenLocalTools()
        {
            _toolsScroll = Vector2.zero;
            _showAdditionalOptions = false;
            _showLobbyTools = true;
            SyncLobby();
        }

        private bool LobbyVisible => _lobby != null && _mode == Mode.Menu && !_showLobbyTools
#if UNITY_EDITOR
            && !_rankedRehearsal.IsOpen
#endif
            ;
        private void SyncLobby() { bool visible=LobbyVisible; _lobby?.SetVisible(visible); SyncLobbySnapshot(visible); SyncSocialPlayer(visible); }

        private void StartOfflinePractice(int difficulty)
        {
            _practiceDifficulty = PracticeDifficultyPresentation.Clamp(difficulty);
            _practiceExit = PracticeExit.None;
            _error = "";
            _matchScroll = Vector2.zero;
            _cutView.Reset();
            _matchTable.Reset();
            _practice = new HokmGame(); _practice.StartRound(0); _mode = Mode.Practice;
            SyncLobby();
        }
        private void ApplyPracticeExit()
        {
            // Do not change the active screen or discard the current game during an IMGUI pass.
            var exit = _practiceExit;
            _practiceExit = PracticeExit.None;
            if (exit == PracticeExit.None || _mode != Mode.Practice || _practice?.Phase != GamePhase.Finished)
                return;
            if (exit == PracticeExit.Rematch)
                StartOfflinePractice(_practiceDifficulty);
            else
            {
                ResetAll();
                _lobby?.OpenAcademy();
            }
        }

        private void QueuePracticeExit(PracticeExit exit)
        {
            if (_practiceExit != PracticeExit.None || _mode != Mode.Practice || _practice?.Phase != GamePhase.Finished)
                return;
            _practiceExit = exit;
            GUI.FocusControl(null);
        }
        private void ApplyLanExit()
        {
            if (_nextLanClosePrompt.HasValue)
            {
                _confirmCloseLanTable = _mode == Mode.Host && _nextLanClosePrompt.Value;
                _nextLanClosePrompt = null;
            }
            var next = _lanExit;
            _lanExit = LanExit.None;
            if (next == LanExit.None || (_mode != Mode.Host && _mode != Mode.Client)) return;
            ResetAll();
            if (next == LanExit.LocalTools) OpenLocalTools();
        }

        // Start/stop the transport between IMGUI passes. Only publish the
        // candidate session after synchronous input/host-listener validation.
        private void ApplyLanStart()
        {
            var next = _lanStart;
            _lanStart = LanStart.None;
            if (next == LanStart.None || _mode != Mode.Menu ||
                (_lobby != null && !_showLobbyTools)) return;
            _lanMenuError = LanMenuError.None;
            _lanInviteNotice = LanInviteNotice.None;
            _error = "";
            if (next == LanStart.Host)
            {
                LanHost candidate = null;
                try
                {
                    candidate = new LanHost();
                    candidate.Start();
                    _lanHostAddresses = LanHostAddresses.Read();
                    _lanInvitationAddress = "";
                    _host = candidate;
                    _mode = Mode.Host;
                }
                catch (Exception)
                {
                    candidate?.Dispose();
                    _lanMenuError = LanMenuError.HostStartFailed;
                }
            }
            else
            {
                var candidate = new LanClient();
                try
                {
                    _showLanSeatCode = false;
                    var task = candidate.ConnectAsync(LanInvite.AsciiDigits(_hostIp), LanInvite.AsciiDigits(_lanJoinCode));
                    // Observe a fault without publishing transport exception payloads.
                    // ConnectAndRead reports termination through the normal inbox.
                    task.ContinueWith(t => { if (t.IsFaulted) { _ = t.Exception; } });
                    _client = candidate;
                    _mode = Mode.Client;
                    _lanJoinCode = ""; // the transport now owns a parsed secret, not the UI
                }
                catch (LanJoinInputException e)
                {
                    candidate.Dispose();
                    _lanMenuError = e.Error == LanJoinInputError.Address
                        ? LanMenuError.InvalidAddress : LanMenuError.InvalidCode;
                }
                catch (Exception)
                {
                    candidate.Dispose();
                    _lanMenuError = LanMenuError.JoinStartFailed;
                }
            }
            if (_mode == Mode.Host || _mode == Mode.Client)
            {
                _lanJoinCode = "";
                _matchScroll = Vector2.zero;
            }
        }

        private void DrawLanExitPanel(bool hosting)
        {
            _cutView.CancelDrag();
            _matchTable.ClearSelection();
            if (hosting)
            {
                LanLine("close-title", "Close this local table?", _title, 58);
                LanLine("everyone-disconnects", "Everyone at this table will disconnect.", _body);
                LanLine("no-host-transfer", "The table will not transfer to another host.", _body);
                if (LanButton("keep-playing", "Keep playing", 48))
                    _nextLanClosePrompt = false;
                if (LanButton("close-everyone", "Close table for everyone", 48))
                    _lanExit = LanExit.Home;
                return;
            }
            _matchTable.SuppressMotion();
            if (_client.PairedBeforeEnd)
            {
                LanLine("connection-ended", "Local table connection ended", _title, 58);
                LanLine("no-host-transfer", "This session cannot move to another host.", _body);
                LanLine("rejoin-seat", "Ask the host for your seat's private invitation to rejoin this table.", _body);
            }
            else
            {
                LanLine("join-failed", "Could not join the local table", _title, 58);
                if (_client.TransportReached)
                {
                    LanLine("seat-unconfirmed", "The network connected, but the seat was not confirmed.", _body, atlas: _lanJoinFa);
                    LanLine("ask-invite", "Check with the host for a free seat and its private invitation.",
                        _body, atlas: _lanJoinFa);
                }
                else
                {
                    LanLine("host-unreachable", "Could not reach the host.", _body, atlas: _lanJoinFa);
                    LanLine("check-wifi", "Check the local Wi-Fi and the host's address.", _body);
                    LanLine("router-fallback", "If the hotspot blocks local play, put all phones on one Wi-Fi router.",
                        _body, atlas: _lanDiscoveryFa);
                }
            }
            if (LanButton("local-options", "Open local play options", 48))
                _lanExit = LanExit.LocalTools;
            if (LanButton("back-tables", "Back to tables", 48))
                _lanExit = LanExit.Home;
        }

        private void LanLine(string key, string english, GUIStyle style, int height = 34, MatchStatusFa atlas = null)
        {
            var area = GUILayoutUtility.GetRect(0f, height, GUILayout.ExpandWidth(true));
            var labels = atlas ?? _lanExitFa;
            if (Event.current.type == EventType.Repaint &&
                !(_lobby?.UsesPersian == true && labels.TryDraw(area, style.normal.textColor, key)))
                GUI.Label(area, english, style);
        }

        private bool LanButton(string key, string english, int height, MatchStatusFa atlas = null)
        {
            var labels = atlas ?? _lanExitFa;
            bool localized = _lobby?.UsesPersian == true && labels.HasLabel(key);
            bool pressed = GUILayout.Button(localized ? "" : english, GUILayout.Height(height));
            if (localized && Event.current.type == EventType.Repaint)
                labels.TryDraw(GUILayoutUtility.GetLastRect(), _body.normal.textColor, key);
            return pressed;
        }

        private void DrawLanHostAddresses()
        {
            LanLine("addresses", "Local host addresses (choose one on the shared Wi-Fi)", _body, atlas: _lanDiscoveryFa);
            if (_lanHostAddresses.Length == 0)
                LanLine("no-address", "No compatible local address was detected.", _body, atlas: _lanDiscoveryFa);
            else
            {
                LanLine("select-ip", "Choose the address on the shared Wi-Fi to copy or use in an invitation.", _body,
                    atlas: _lanInviteFa);
                foreach (string address in _lanHostAddresses)
                    if (GUILayout.Button(address, GUILayout.Height(42)))
                    {
                        if (!string.Equals(_lanInvitationAddress, address, StringComparison.Ordinal))
                            _nextLanAddressQr = false;
                        _lanInvitationAddress = address;
                        CopyLanText(address);
                    }
                LanLine("selected-ip", "Selected invitation address", _body, atlas: _lanInviteFa);
                GUILayout.Label(string.IsNullOrEmpty(_lanInvitationAddress) ? "—" : _lanInvitationAddress,
                    _body, GUILayout.Height(30));
                if (Array.IndexOf(_lanHostAddresses, _lanInvitationAddress) >= 0)
                    DrawLanAddressQr();
            }
            if (LanButton("refresh", "Refresh local addresses", 44, _lanDiscoveryFa))
                _refreshLanAddresses = true;
            LanLine("hotspot-settings", "If needed, check the host address in hotspot/Wi-Fi settings.", _body,
                atlas: _lanDiscoveryFa);
            LanLine("router-fallback", "If hotspot blocks peer access, connect all four phones to one Wi-Fi router.", _body,
                atlas: _lanDiscoveryFa);
        }

        private void DrawLanAddressQr()
        {
            // “QR” is language-neutral. This control only represents the
            // selected address already shown in the localized host list.
            bool visible = _lanAddressQr != null;
            bool show = GUILayout.Toggle(visible, "QR", GUI.skin.button, GUILayout.Height(42));
            if (show != visible) _nextLanAddressQr = show;
            if (_lanAddressQr == null) return;
            var slot = GUILayoutUtility.GetRect(0f, 174f, GUILayout.ExpandWidth(true));
            if (Event.current.type != EventType.Repaint) return;
            float edge = Mathf.Min(slot.width, slot.height);
            var area = new Rect(slot.center.x - edge / 2f, slot.center.y - edge / 2f, edge, edge);
            var priorColor = GUI.color;
            GUI.color = Color.white;
            GUI.DrawTexture(area, _lanAddressQr);
            GUI.color = priorColor;
        }

        private void ClearLanAddressQr()
        {
            if (_lanAddressQr != null) Destroy(_lanAddressQr);
            _lanAddressQr = null;
        }

        private bool AllowOnlineEntry()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            var binding=AndroidCandidateResource.Read();
            if(binding==null||!binding.Allows(_onlineUrl))
            {
                OpenLocalTools();_showAdditionalOptions=true;
                return false;
            }
#endif
            return true;
        }
        private void StartOnlinePractice(int difficulty)
        {
            if(!AllowOnlineEntry())return;
            _practiceDifficulty = PracticeDifficultyPresentation.Clamp(difficulty);
            _online = new OnlineClient(this, _onlineUrl, _onlineSession);
            _phoneDemo = false;
            _mode = Mode.Online;
            var session = _online;
            int selected = _practiceDifficulty;
            session.CreateGuest(() =>
            {
                if (_online != session) return;
                var profile = session.Profile;
                if (profile != null) session.StartPractice(profile.nickname, profile.avatarId, selected);
            });
            SyncLobby();
        }
        // Selecting a rank format navigates to authenticated account status.
        // Never join a queue merely by opening a format preview.
        private void OpenRankedLobbyAccount(bool duo)
        {
            if(_mode!=Mode.Menu||!AllowOnlineEntry())return;
#if UNITY_EDITOR
            if(!DevPhoneEndpointGuard.IsLocalDevelopmentUrl(_onlineUrl))
            {
                OpenRankedRehearsal(duo);
                return;
            }
#endif
            _online=new OnlineClient(this,_onlineUrl,_onlineSession);
            _phoneDemo=_phoneReal=false;
            _mode=Mode.Online;
            var session=_online;
            session.CreateGuest(()=>
            {
                if(_online==session&&_mode==Mode.Online&&session.Profile!=null&&!session.RankedPanelOpen)
                    session.ToggleRankedPlayerStatus();
            });
            SyncLobby();
        }
        private void StartOnlineGuest()
        {
            if(!AllowOnlineEntry())return;
            _online = new OnlineClient(this, _onlineUrl, _onlineSession);
            _phoneDemo = false;
            _mode = Mode.Online;
            _online.CreateGuest();
            SyncLobby();
        }
        private void OnDestroy()
        {
#if UNITY_EDITOR || (UNITY_INCLUDE_INSTRUMENTATION && UNITY_ANDROID)
            _arenaEditor.Release();
#endif
            _host?.Dispose(); _client?.Dispose(); _online?.Stop();
            _matchTable.ReleasePresentation();
            _coachCardFace.Release();
            ClearLanAddressQr();
            Screen.sleepTimeout = SleepTimeout.SystemSetting;
        }
        // Only presentation resets on OS suspension. The host/server still
        // controls cards, deadlines, reconnect, and all legal commands.
        // Focus can change without a pause (for example an OS overlay).
        // Clear only decorative history; never alter authority/round state.
        private void OnApplicationFocus(bool focused)
        {
            _matchTable.RequireFreshDealBaseline();
            _matchTable.ClearSelection();
            _cancelResumedCutDrag=true;
#if UNITY_EDITOR || (UNITY_INCLUDE_INSTRUMENTATION && UNITY_ANDROID)
            if(!focused)_arenaEditor.Suspend();
#endif
        }

        private void OnApplicationPause(bool paused)
        {
            if (paused)
            {
                _presentationWasPaused = true;
                _matchTable.SuppressMotion();
                _online?.ResetDecisionCoach();
#if UNITY_EDITOR || (UNITY_INCLUDE_INSTRUMENTATION && UNITY_ANDROID)
                _arenaEditor.Suspend();
#endif
                return;
            }
            if (!_presentationWasPaused) return;
            _presentationWasPaused = false;
            _matchTable.RequireFreshDealBaseline();
            _matchTable.ClearSelection();
            _cancelResumedCutDrag = true;
        }

        private void OnGUI()
        {
            if (_cancelResumedCutDrag)
            {
                _cancelResumedCutDrag = false;
                _cutView.CancelDrag();
            }
            if (LobbyVisible)
            {
                _cutView.CancelDrag();
                return;
            }
            var safe = Screen.safeArea;
            if (!SafeAreaLayout.TryCreateInteractive(Screen.width, Screen.height, safe.x, safe.y,
                    safe.width, safe.height, Screen.dpi, out var frame))
            {
                _cutView.CancelDrag();
                _matchTable.ClearSelection();
                // Do not deliver a stale IMGUI press after a transient viewport.
                GUIUtility.hotControl = 0;
#if UNITY_EDITOR || (UNITY_INCLUDE_INSTRUMENTATION && UNITY_ANDROID)
                _arenaEditor.SuspendForUnavailableViewport();
#endif
                return;
            }

            if (_title == null)
            {
                _title = new GUIStyle(GUI.skin.label) { fontSize = 30, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
                _body = new GUIStyle(GUI.skin.label) { fontSize = 19, alignment = TextAnchor.MiddleCenter };
            }
            var previousMatrix = GUI.matrix;
            GUI.matrix = Matrix4x4.Scale(new Vector3(frame.Scale, frame.Scale, 1));
            GUILayout.BeginArea(new Rect(frame.X, frame.Y, frame.Width, frame.Height));
            bool atTable = _mode switch
            {
                Mode.Practice => _practice != null,
                Mode.Host => _host?.Game.Round > 0,
                Mode.Client => _client?.Snapshot != null && _client.SessionEnded == false,
                Mode.Online => _online?.State?.room?.started == true,
                _ => false
            };
            bool lanEnded = _mode == Mode.Client && _client?.SessionEnded == true;
            bool confirmHostClose = _mode == Mode.Host && _confirmCloseLanTable;
            if (!atTable && !lanEnded && !confirmHostClose)
            {
                GUILayout.Label("HOKMNAMEH", _title);
                GUILayout.Label("Playable engineering prototype | v0.1", _body);
            }
            if (_mode == Mode.Menu)
            {
                _cutView.CancelDrag();
                _toolsScroll = GUILayout.BeginScrollView(_toolsScroll);
                DrawMenu(frame);
                GUILayout.EndScrollView();
            }
            else if (lanEnded || confirmHostClose)
            {
                DrawLanExitPanel(confirmHostClose);
            }
            else
            {
                bool persian = _lobby?.UsesPersian == true;
                if (_mode == Mode.Online && _online?.Profile is { } profile)
                    _playerHeader.Draw(profile.nickname, profile.avatarId,
                        _online.Progress?.level, _online.Reputation?.score, persian);
                else if (_mode == Mode.Practice)
                {
                    _playerHeader.Draw(null, "avatar-01", null, null, persian);
                    DrawPracticeLevel(false, _practiceDifficulty);
                }
                if (_mode == Mode.Online && _online?.AwaitingRoomState == false &&
                    _online.State?.room?.mode == "practice")
                    DrawPracticeLevel(true, _online.State.room.practiceDifficulty);
                bool localMode = _mode == Mode.Host || _mode == Mode.Client;
                bool pendingJoin = _mode == Mode.Client && _client != null && _client.Seat < 1;
                if (pendingJoin ? LanButton("cancel-join", "Cancel joining", 46, _lanJoinFa) :
                    localMode ? LanButton("back-menu", "← Back to menu", 46) :
                    GUILayout.Button("← Back to menu", GUILayout.Height(46)))
                {
                    if (_mode == Mode.Host && _host != null &&
                        (_host.ConnectedPlayers > 1 || _host.Game.Round > 0 || _host.CutSeat >= 0))
                        _nextLanClosePrompt = true;
                    else if (pendingJoin) _lanExit = LanExit.LocalTools;
                    else if (_mode == Mode.Host || _mode == Mode.Client) _lanExit = LanExit.Home;
                    else ResetAll();
                }
                _matchScroll = GUILayout.BeginScrollView(_matchScroll);
                if (_mode == Mode.Client && _client is { } guest)
                {
                    if (guest.Seat is >= 1 and <= 3)
                        LanLine("your-seat-" + guest.Seat, "Your table seat: " + (guest.Seat + 1), _body,
                            atlas: _lanInviteFa);
                    else if (guest.TransportReached)
                        LanLine("verifying-seat", "Confirming your private seat…", _body, atlas: _lanJoinFa);
                    else
                        LanLine("reaching-host", "Connecting to the host…", _body, atlas: _lanJoinFa);
                    if (guest.AwaitingHost)
                        LanLine("sync", "Synchronizing your seat. Moves are paused.", _body, atlas: _onlineConnectionFa);
                }
                if (_mode == Mode.Host)
                {
                    if (_host != null && _host.Game.Round == 0 && _host.CutSeat < 0)
                    {
                        int players = _host.ConnectedPlayers;
                        LanLine("players-" + players, "Players connected: " + players + " of 4", _body,
                            atlas: _lanInviteFa);
                        DrawLanHostAddresses();
                        DrawLanPrivateInvitations();
                    }
                    else if (_host != null && _host.ReplacementMask != 0)
                    {
                        LanLine("rejoin-invite", "A disconnected player can rejoin with the same seat's private invitation.",
                            _body, atlas: _lanInviteFa);
                        DrawLanHostAddresses();
                        DrawLanPrivateInvitations();
                    }
                }
                if (_mode == Mode.Host || _mode == Mode.Client)
                {
                    LanLine("no-rewards", "Local table | No online XP, coins or rank", _body);
                    int replacements = _mode == Mode.Host ? _host?.ReplacementMask ?? 0 : _client?.ReplacementMask ?? 0;
                    for (int seat = 1; seat < 4; seat++)
                        if ((replacements & (1 << seat)) != 0)
                            DrawLanReplacement(seat);
                }
                var snapshot = _mode == Mode.Practice ? _practice?.Snapshot(0) :
                    _mode == Mode.Host ? (_host?.Game.Round > 0 ? _host.Game.Snapshot(0) : null) :
                    _mode == Mode.Client ? _client?.Snapshot : _online?.State?.game;
                var cutSeat = _mode == Mode.Host ? _host?.CutSeat ?? -1 :
                    _mode == Mode.Client ? _client?.CutSeat ?? -1 : -1;
                if (_mode == Mode.Online && _online is { } dealSource &&
                    dealSource.DealPresentationEpoch != _seenOnlineDealEpoch)
                {
                    _seenOnlineDealEpoch = dealSource.DealPresentationEpoch;
                    _matchTable.RequireFreshDealBaseline();
                }
                bool onlineCut = _mode == Mode.Online && _online?.IsCutPending == true;
                if (cutSeat < 0 && !onlineCut) _cutView.CancelDrag();
                bool lanHostFresh = _mode != Mode.Client || _client?.HasFreshAuthority == true;
                if ((cutSeat >= 0 && lanHostFresh) || (onlineCut && _online?.AwaitingRoomState == false))
                    _matchTable.NotePendingCut();
                else if (cutSeat >= 0 && !lanHostFresh)
                { _cutView.CancelDrag(); _matchTable.RequireFreshDealBaseline(); }
                else if (onlineCut || _client?.SessionEnded == true)
                    _matchTable.SuppressMotion();
                bool onlineTableFirst = _mode == Mode.Online && !onlineCut && snapshot != null &&
                    _online?.State?.room?.started == true;
                if (_mode == Mode.Online && !onlineTableFirst) DrawOnlineControls();
                if (cutSeat >= 0) { _matchTable.ClearSelection(); DrawLanCut(cutSeat); }
                else if (!onlineCut && (_mode != Mode.Client || _client?.SessionEnded != true)) DrawGame(snapshot, frame);
                else _matchTable.ClearSelection();
                if (onlineTableFirst)
                {
                    var room = _online.State.room;
                    if (snapshot.phase == (int)GamePhase.Finished && room?.mode == "practice" &&
                        room.phase == (int)GamePhase.Finished && !string.IsNullOrEmpty(room.id))
                        DrawFinishedOnlinePractice(room.id);
                    if (room!=null&&ResultReactionPanelPolicy.FinishedFree(room.mode,room.phase,snapshot.phase,_online.AwaitingRoomState))
                        DrawFinishedResultReactions(room.id);
                    if(snapshot.phase==(int)GamePhase.Finished&&room?.mode=="ranked"&&
                        room.phase==(int)GamePhase.Finished&&!_online.AwaitingRoomState)
                        DrawRoyalPieceReceipt(room.id);
                    if (_online.CanOpenDecisionCoach) DrawFinishedDecisionCoach();
                    DrawOnlineControls(showClock: false);
                }
                GUILayout.EndScrollView();
            }
            if (!string.IsNullOrEmpty(_error)) GUILayout.Label(_error, _body);
            GUILayout.EndArea();
            GUI.matrix = previousMatrix;
        }
        private void DrawLanCut(int cutSeat)
        {
            var localSeat = _mode == Mode.Host ? 0 : _client?.Seat ?? -1;
            var commitment = _mode == Mode.Host ? _host?.CutCommitment : _client?.CutCommitment;
            LanLine("cut-seat-" + cutSeat, "Table seat " + (cutSeat + 1) + " cuts before the deal.", _body,
                atlas: _lanInviteFa);
            if (!string.IsNullOrEmpty(commitment))
                GUILayout.Label("Round commitment: " + commitment.Substring(0, Math.Min(12, commitment.Length)), _body);
            bool canCut = _mode == Mode.Host ? _host?.CanCut == true : _client?.CanCut == true;
            _cutView.Draw("lan:" + commitment, canCut && localSeat == cutSeat, localSeat == cutSeat, _body, SendLanCut, _cardSkins.Back,
                _lobby?.UsesPersian == true);
        }

        private void SendLanCut(int index)
        {
            try
            {
                if (_mode == Mode.Host) _host?.LocalCut(index);
                else _client?.SelectCut(index);
            }
            catch (GameRuleException e) { _error = e.Message; }
        }

        private void DrawMenu(SafeAreaFrame frame)
        {
#if UNITY_EDITOR
            if (_rankedRehearsal.IsOpen)
            {
                _rankedRehearsal.Draw(_title, _body, _lobby?.UsesPersian == true);
                return;
            }
#endif
#if UNITY_EDITOR || (UNITY_INCLUDE_INSTRUMENTATION && UNITY_ANDROID)
            if (_arenaEditor.IsOpen)
            {
                _arenaEditor.Draw(_title, _body, _lobby?.UsesPersian == true,frame);
                return;
            }
#endif
            GUILayout.Space(24);
            if (_lobby != null && LanButton("back-tables", "Back to tables", 48))
            {
                _lanStart = LanStart.None; _lanMenuError = LanMenuError.None;
                _lanJoinCode = ""; _showLanSeatCode = false; _lanInviteNotice = LanInviteNotice.None;
                _showLobbyTools = false; SyncLobby(); return;
            }
#if UNITY_EDITOR || (UNITY_INCLUDE_INSTRUMENTATION && UNITY_ANDROID)
            if (_arenaEditor.CanOpen&&LanButton("title", "Arena practice", 50, _arenaEditor.Labels))
            { _toolsScroll=Vector2.zero;_arenaEditor.Open(); }
#endif
            DrawLocalMenu();
            GUILayout.Space(18);
            _matchTable.DrawPreMatchMotion(_lobby?.UsesPersian == true);
            GUILayout.Space(10);
            _cardSkins.DrawOption(_body, _lobby?.UsesPersian == true);
            _tableFelt.DrawOption(_body, _lobby?.UsesPersian == true);
            // The lobby exposes normal play. Keep optional developer/online
            // controls separate from the setup used by nearby phones.
            bool expanded = _showAdditionalOptions || _lobby == null;
            if (_lobby != null && LanButton(expanded ? "less" : "more",
                expanded ? "Hide additional options" : "More options", 46, _localMenuFa))
                _showAdditionalOptions = !expanded;
            if (!expanded) return;
            GUILayout.Label("Practice difficulty (offline / online)", _body);
            _practiceDifficulty = GUILayout.Toolbar(_practiceDifficulty, PracticeLevels, GUILayout.Height(44));
            if (GUILayout.Button("Play vs 3 bots (offline)", GUILayout.Height(70)))
                StartOfflinePractice(_practiceDifficulty);
            if (GUILayout.Button("Quick start online bot practice", GUILayout.Height(70)))
                StartOnlinePractice(_practiceDifficulty);
#if UNITY_ANDROID && !UNITY_EDITOR
            if(string.IsNullOrEmpty(_onlineUrl))
            {
                GUILayout.Label("Online is unavailable: this Android build has no approved candidate binding. Offline play is available.",_body);
                return;
            }
            GUILayout.Label("Online API: fixed to the Android candidate channel.",_body);
#else
            GUILayout.Label("API URL (use local 127.0.0.1 for dev phone login)", _body);
            _onlineUrl = GUILayout.TextField(_onlineUrl, GUILayout.Height(44));
#endif
            if (GUILayout.Button("Online guest (live)", GUILayout.Height(70)))
                StartOnlineGuest();
            if (GUILayout.Button("Verified phone login (SMS)", GUILayout.Height(54)) && AllowOnlineEntry())
            {
                _online = new OnlineClient(this, _onlineUrl, _onlineSession, restoreIdentity: false);
                _phoneDemo = false; _phoneReal = true; _mode = Mode.Online;
            }
            bool localDemo = DevPhoneEndpointGuard.IsLocalDevelopmentUrl(_onlineUrl);
            GUI.enabled = localDemo;
            if (GUILayout.Button("Dev phone login (local API only)", GUILayout.Height(54)))
            {
                _online = new OnlineClient(this, _onlineUrl, _onlineSession, restoreIdentity: false);
                _phoneDemo = true;
                _phoneReal = false;
                _mode = Mode.Online;
            }
            GUI.enabled = true;
            if (!localDemo) GUILayout.Label("Use a local HTTP URL to enable demo phone login.", _body);
        }

        private void DrawLocalMenu()
        {
            LanLine("local-title", "Play on the same local network", _title, 48, _localMenuFa);
            LanLine("no-rewards", "Local matches don't grant online ranks, XP or coins.", _body);
            if (LanButton("host-game", "Host local game (1 + 3 phones)", 70))
                _lanStart = LanStart.Host;
            if (_lanMenuError == LanMenuError.HostStartFailed)
                LanLine("host-start-failed", "Could not open the local table. Check network settings.", _body);
            GUILayout.Space(12);
            LanLine("join-title", "Join a nearby host", _body, atlas: _localMenuFa);
            if (LanButton("paste-invite", "Paste private invitation", 48, _lanInviteFa))
                PasteLanInvitation();
            DrawLanInvitationNotice();
            LanLine("host-address", "Enter host phone's local IPv4 address", _body);
            _hostIp = GUILayout.TextField(_hostIp, GUILayout.Height(48));
            LanLine("private-seat-code", "Private seat joining code from the host", _body);
            _lanJoinCode = _showLanSeatCode
                ? GUILayout.TextField(_lanJoinCode, GUILayout.Height(48))
                : GUILayout.PasswordField(_lanJoinCode, '•', GUILayout.Height(48));
            var revealKey = _showLanSeatCode ? "hide-seat-code" : "show-seat-code";
            if (LanButton(revealKey, _showLanSeatCode ? "Hide private code" : "Show private code", 38, _localMenuFa))
                _showLanSeatCode = !_showLanSeatCode;
            if (LanButton("join-game", "Join local game", 70))
                _lanStart = LanStart.Join;
            if (_lanMenuError == LanMenuError.InvalidAddress)
                LanLine("invalid-address", "Enter a valid local IPv4 address.", _body);
            else if (_lanMenuError == LanMenuError.InvalidCode)
                LanLine("invalid-code", "Enter the private 32-character seat code.", _body);
            else if (_lanMenuError == LanMenuError.JoinStartFailed)
                LanLine("join-start-failed", "Could not start connecting. Try again.", _body);
            LanLine("hotspot-hint", "For hotspot: join host Wi-Fi, then enter host gateway IP.", _body);
        }
        private void CopyLanText(string text)
        {
            try
            {
                GUIUtility.systemCopyBuffer = text;
                _lanInviteNotice = LanInviteNotice.Copied;
            }
            catch (Exception) { _lanInviteNotice = LanInviteNotice.ClipboardUnavailable; }
        }

        private void DrawLanPrivateInvitations()
        {
            LanLine("private-only", "Copy only the intended player's private seat code or invitation.", _body,
                atlas: _lanInviteFa);
            bool hasAddress = Array.IndexOf(_lanHostAddresses, _lanInvitationAddress) >= 0;
            LanLine("choose-first", "Select a host address above to copy a complete invitation.", _body, atlas: _lanInviteFa);
            for (int seat = 1; seat <= 3; seat++)
            {
                // Once play starts, never issue an invitation for a seat that
                // has not actually been surrendered to a replacement bot.
                if ((_host.Game.Round > 0 || _host.CutSeat >= 0) && !_host.IsGuestSeatReclaimable(seat))
                    continue;
                int tableSeat = seat + 1; // Seat zero is the host, displayed as table seat one.
                bool paired = _host.IsGuestSeatPaired(seat);
                LanLine((paired ? "paired-" : "waiting-") + seat,
                    "Table seat " + tableSeat + (paired ? ": connected" : ": waiting"), _body,
                    atlas: _lanInviteFa);
                bool enabled = GUI.enabled;
                GUI.enabled = enabled && !paired;
                if (LanButton("copy-code-" + seat, "Copy table seat " + tableSeat + " code", 44, _lanInviteFa) && !paired)
                    CopyLanText(_host.GetJoinCode(seat));
                GUI.enabled = enabled && !paired && hasAddress;
                if (LanButton("copy-invite-" + seat, "Copy table seat " + tableSeat + " invitation", 44, _lanInviteFa)
                    && !paired && hasAddress)
                {
                    if (LanInvite.TryBuild(_lanInvitationAddress, _host.GetJoinCode(seat), out var invitation))
                        CopyLanText(invitation);
                    else _lanInviteNotice = LanInviteNotice.Invalid;
                }
                GUI.enabled = enabled;
            }
            DrawLanInvitationNotice();
        }

        private void PasteLanInvitation()
        {
            try
            {
                // Clipboard reads are explicitly user initiated. Loading the
                // fields does not start a socket or send anything.
                if (!LanInvite.TryParse(GUIUtility.systemCopyBuffer, out var ip, out var code))
                { _lanInviteNotice = LanInviteNotice.Invalid; return; }
                GUI.FocusControl(null);
                _hostIp = ip;
                _lanJoinCode = code;
                _showLanSeatCode = false;
                _lanMenuError = LanMenuError.None;
                _lanInviteNotice = LanInviteNotice.Loaded;
            }
            catch (Exception) { _lanInviteNotice = LanInviteNotice.ClipboardUnavailable; }
        }

        private void DrawLanInvitationNotice()
        {
            switch (_lanInviteNotice)
            {
                case LanInviteNotice.Copied:
                    LanLine("copied", "Copied. Share private data only with its intended player.", _body, atlas: _lanInviteFa);
                    break;
                case LanInviteNotice.Loaded:
                    LanLine("loaded", "Invitation loaded. Review the address and press Join when ready.", _body, atlas: _lanInviteFa);
                    break;
                case LanInviteNotice.Invalid:
                    LanLine("invalid", "Invalid local invitation. You can still enter the fields manually.", _body, atlas: _lanInviteFa);
                    break;
                case LanInviteNotice.ClipboardUnavailable:
                    LanLine("clipboard", "Clipboard unavailable. Enter the fields manually.", _body, atlas: _lanInviteFa);
                    break;
                default:
                    // Keep the layout stable during the button event that fills this notice.
                    GUILayoutUtility.GetRect(0f, 34f, GUILayout.ExpandWidth(true));
                    break;
            }
        }

        private void DrawOnlineLinkStatus()
        {
            var (key, fallback) = (_online?.Connection ?? OnlineClient.LinkState.NoRoom) switch
            {
                OnlineClient.LinkState.Synchronizing => ("sync", "Synchronizing your seat. Moves are paused."),
                OnlineClient.LinkState.Live => ("live", "Live connection"),
                OnlineClient.LinkState.HttpFallback => ("fallback", "Table updating while the live connection retries."),
                OnlineClient.LinkState.Reconnecting => ("reconnecting", "Reconnecting. Moves are paused."),
                _ => ("no-room", "No room"),
            };
            var area = GUILayoutUtility.GetRect(0f, 30f, GUILayout.ExpandWidth(true));
            if (Event.current.type == EventType.Repaint &&
                !(_lobby?.UsesPersian == true && _onlineConnectionFa.TryDraw(area, _body.normal.textColor, key)))
                GUI.Label(area, fallback, _body);
        }

        private void DrawOnlineClock()
        {
            if (_online?.RemainingPhaseSeconds is not int seconds) return;
            var area = GUILayoutUtility.GetRect(0f, 30f, GUILayout.ExpandWidth(true));
            if (Event.current.type != EventType.Repaint) return;
            var cut = _online.IsCutPending;
            string digits = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (_lobby?.UsesPersian == true)
            {
                var parts = new string[digits.Length + 2];
                parts[0] = cut ? "cut-clock" : "turn-clock";
                for (int i = 0; i < digits.Length; i++) parts[i + 1] = "d" + digits[digits.Length - 1 - i];
                parts[parts.Length - 1] = "seconds";
                if (_onlineConnectionFa.TryDraw(area, _body.normal.textColor, parts)) return;
            }
            GUI.Label(area, (cut ? "Cut time" : "Turn time") + " (approx.): " + digits + " s", _body);
        }

        private bool HasFreshFreeLobby(OnlineRoom room) =>
            room != null && room.mode == "free" && !room.started && room.playerCount is >= 1 and < 4 &&
            !string.IsNullOrEmpty(room.id) && !string.IsNullOrEmpty(room.code) &&
            room.code == _online.InviteCode && !_online.AwaitingRoomState;

        private void DrawFreeLobby(OnlineRoom room)
        {
            LanLine("free-title", "Free play · Waiting for players", _title, 48, _freeRoomFa);
            var position = GUILayoutUtility.GetRect(0f, 35f, GUILayout.ExpandWidth(true));
            if (Event.current.type == EventType.Repaint)
            {
                string count = room.playerCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (!(_lobby?.UsesPersian == true && _freeRoomFa.TryDraw(position, _body.normal.textColor,
                    "players", "d" + count, "of", "d4")))
                    GUI.Label(position, count + " of 4 players joined", _body);
            }
            LanLine("code-title", "Share this room code with your friends", _body, atlas: _freeRoomFa);
            GUILayout.Label(room.code, _title);
            bool copied = _lastCopiedRoomId == room.id && Time.unscaledTime < _copiedRoomUntil;
            if (LanButton(copied ? "copied" : "copy", copied ? "Room code copied" : "Copy room code", 46, _freeRoomFa))
            {
                GUIUtility.systemCopyBuffer = room.code;
                _lastCopiedRoomId = room.id;
                _copiedRoomUntil = Time.unscaledTime + 2.5f;
            }
            DrawReactionPreview(room.id);
        }

        private void DrawReactionPreview(string roomId)
        {
            bool open = _openedReactionPreviewRoom == roomId;
            if (LanButton(open ? "close" : "open",
                open ? "Close reaction preview" : "Preview table reactions", 44, _reactionPreviewFa))
            {
                _openedReactionPreviewRoom = open ? null : roomId;
                if (!open) _online.LoadReactionPreview();
            }
            if (!open) return;
            LanLine("read-only", "Preview only. Reactions cannot be sent.", _body, atlas: _reactionPreviewFa);
            if (_online.ReactionPreviewPending)
                LanLine("loading", "Loading presets…", _body, atlas: _reactionPreviewFa);
            else if (!_online.ReactionPreviewAvailable)
            {
                LanLine("unavailable", "Reaction presets are unavailable.", _body, atlas: _reactionPreviewFa);
                if (LanButton("retry", "Retry", 40, _reactionPreviewFa)) _online.LoadReactionPreview();
            }
            else
            {
                LanLine("phrases", "Ready-made messages", _body, atlas: _reactionPreviewFa);
                LanLine("gg", "Good game", _body, atlas: _reactionPreviewFa);
                LanLine("thanks", "Thanks", _body, atlas: _reactionPreviewFa);
                LanLine("congrats", "Congratulations", _body, atlas: _reactionPreviewFa);
                LanLine("stickers", "Stickers", _body, atlas: _reactionPreviewFa);
                LanLine("applause", "Applause", _body, atlas: _reactionPreviewFa);
                LanLine("handshake", "Handshake", _body, atlas: _reactionPreviewFa);
            }
        }

        private void DrawBotLine(string english, params string[] labels)
        {
            var area = GUILayoutUtility.GetRect(0f, 35f, GUILayout.ExpandWidth(true));
            if (Event.current.type == EventType.Repaint &&
                !(_lobby?.UsesPersian == true && _botStatusFa.TryDraw(area, _body.normal.textColor, labels)))
                GUI.Label(area, english, _body);
        }

        private void DrawPracticeLevel(bool online, int difficulty)
        {
            // The online badge uses the accepted room value, not the pregame picker.
            if (PracticeDifficultyPresentation.TryPractice(online, difficulty, out var text, out var labels))
                DrawBotLine(text, labels);
        }

        private void DrawLanReplacement(int seat)
        {
            // Use the table's one-based seat label rather than the private join slot.
            if (PracticeDifficultyPresentation.TryLanReplacement(seat, out var text, out var labels))
                DrawBotLine(text, labels);
        }

        private void DrawOnlineControls(bool showClock = true)
        {
            GUILayout.Label(_online?.Status ?? "Offline", _body);
            if (_online?.HasRoom == true)
            {
                if (showClock)
                {
                    DrawOnlineLinkStatus();
                    DrawOnlineClock();
                }
                var room = _online.State?.room;
                if (HasFreshFreeLobby(room)) DrawFreeLobby(room);
                else if (!string.IsNullOrEmpty(_online.InviteCode)) GUILayout.Label("Room: " + _online.InviteCode, _body);
                if (room?.started == true && room.phase != (int)GamePhase.Finished)
                {
                    var priorEnabled = GUI.enabled;
                    GUI.enabled = priorEnabled && _online.CanChangeControl;
                    if (_online.AwaitingRoomState)
                    {
                        LanLine("pending", "Checking who controls your seat…", _body, atlas: _botStatusFa);
                    }
                    else if (_online.State?.yourControl == "replacement-bot")
                    {
                        _confirmLeave = false;
                        LanLine("bot-active", "A replacement bot is playing your seat.", _body, atlas: _botStatusFa);
                        if (LanButton("return", "Return to my seat", 42, _botStatusFa)) _online.ReclaimSeat();
                    }
                    else if (_confirmLeave)
                    {
                        LanLine("confirm-help", "A bot will play for you. You can return.", _body, atlas: _botStatusFa);
                        if (LanButton("confirm-leave", "Confirm bot takeover", 42, _botStatusFa))
                        { _confirmLeave = false; _online.LeaveSeat(); }
                        if (LanButton("cancel", "Cancel", 36, _botStatusFa)) _confirmLeave = false;
                    }
                    else if (LanButton("offer", "Let a bot play my seat", 42, _botStatusFa)) _confirmLeave = true;
                    GUI.enabled = priorEnabled;
                }
                if (_online.IsCutPending)
                {
                    var state = _online.State;
                    _cutView.Draw("online:" + _online.InviteCode + ":" + state.stateVersion, _online.CanCut,
                        state.isYourCut, _body, _online.Cut, _cardSkins.Back, _lobby?.UsesPersian == true);
                }
                if (room?.mode == "practice") DrawAcademyControls();
                // Once seated, leave the profile/identity editor in the lobby so
                // practice cards remain visible even on a narrow safe area.
                return;
            }
            if (!_phoneDemo && !_phoneReal && _online?.CanResumeRememberedRoom == true &&
                LanButton("return", "Resume my online room", 44, _botStatusFa))
            {
                _online.ResumeRememberedRoom();
                return;
            }
#if UNITY_EDITOR || UNITY_INCLUDE_INSTRUMENTATION
            if (_online?.State?.room?.started != true) _online?.DrawBetaFunnelConsent();
#endif
            if (_online != null && DevPhoneEndpointGuard.IsLocalDevelopmentUrl(_onlineUrl) &&
                !_phoneDemo && _online.Profile != null &&
                GUILayout.Button("Attach demo phone to this guest", GUILayout.Height(44)))
                _phoneDemo = true;
            if (_online != null && !_phoneDemo && !_phoneReal && _online.Profile != null &&
                GUILayout.Button("Attach verified phone to this guest", GUILayout.Height(44)))
                _phoneReal = true;
            if (_phoneReal)
            {
                GUILayout.Label("Phone number (09... or +98...)", _body);
                _phoneNumber = GUILayout.TextField(_phoneNumber, GUILayout.Height(44));
                if (GUILayout.Button("Send verification SMS", GUILayout.Height(44)))
                    _online.RequestPhone(_phoneNumber);
                _verificationCode = GUILayout.TextField(_verificationCode, GUILayout.Height(44));
                if (GUILayout.Button("Verify SMS code", GUILayout.Height(44)))
                    _online.VerifyPhone(_verificationCode);
            }
            if (_phoneDemo)
            {
                GUILayout.Label("Development only. No SMS is sent.", _body);
                _phoneNumber = GUILayout.TextField(_phoneNumber, GUILayout.Height(44));
                if (GUILayout.Button("Request demo code", GUILayout.Height(44)))
                    _online.RequestDevPhone(_phoneNumber);
                _verificationCode = GUILayout.TextField(_verificationCode, GUILayout.Height(44));
                if (GUILayout.Button("Verify demo code", GUILayout.Height(44)))
                    _online.VerifyDevPhone(_verificationCode);
            }
            var profile = _online?.Profile;
            if (profile != null)
            {
                _playerHeader.Draw(profile.nickname, profile.avatarId,
                    _online.Progress?.level, _online.Reputation?.score, _lobby?.UsesPersian == true);
                if (_seenProfileVersion != profile.version || _seenNicknameVersion != profile.nicknameVersion)
                {
                    _nickname = profile.nickname;
                    _avatarChoice = StarterAvatarId.ParseOrDefault(profile.avatarId);
                    _avatarEdited = false;
                    _seenProfileVersion = profile.version;
                    _seenNicknameVersion = profile.nicknameVersion;
                }
                GUILayout.Label("Nickname and starter avatar", _body);
                _nickname = GUILayout.TextField(_nickname, GUILayout.Height(44));
                var choices = _online.StarterAvatars;
                if (_avatarEdited && !StarterAvatarCatalog.Includes(choices, _avatarChoice))
                {
                    _avatarChoice = StarterAvatarId.ParseOrDefault(profile.avatarId);
                    _avatarEdited = false;
                }
                GUILayout.BeginHorizontal();
                GUILayout.FlexibleSpace();
                GUILayout.Label(StarterAvatarPreview.Get(_avatarChoice), GUILayout.Width(112), GUILayout.Height(112));
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();
                GUILayout.BeginHorizontal();
                bool previousEnabled = GUI.enabled;
                GUI.enabled = previousEnabled && (choices.Count > 1 ||
                    (choices.Count == 1 && choices[0] != _avatarChoice));
                if (GUILayout.Button("◀", GUILayout.Width(60), GUILayout.Height(44)))
                {
                    _avatarChoice = StarterAvatarCatalog.Move(choices, _avatarChoice, false);
                    _avatarEdited = true;
                }
                GUILayout.Label("Avatar " + _avatarChoice.ToString("00"), _body);
                if (GUILayout.Button("▶", GUILayout.Width(60), GUILayout.Height(44)))
                {
                    _avatarChoice = StarterAvatarCatalog.Move(choices, _avatarChoice, true);
                    _avatarEdited = true;
                }
                GUI.enabled = previousEnabled;
                GUILayout.EndHorizontal();
                if (choices.Count == 0)
                    GUILayout.Label("No starter avatars are currently listed. Your avatar is unchanged.", _body);
                if (GUILayout.Button("Save profile", GUILayout.Height(44)))
                    _online.SaveProfile(_nickname, _avatarEdited ? StarterAvatarCatalog.Id(_avatarChoice) : profile.avatarId);
            }
            if (profile == null && !_phoneDemo && !_phoneReal)
            {
                if (_online.SessionRejected)
                {
                    GUILayout.Label("Your previous session is no longer valid. Recover a verified account with SMS or start a new guest; progress does not transfer.", _body);
                    if (GUILayout.Button("Recover account with SMS", GUILayout.Height(44)))
                    {
                        _online.Stop();
                        // A standalone sign-in must never attach a different
                        // account to the old guest. Keep the old rejection
                        // marker until the server confirms the new identity.
                        _online = new OnlineClient(this, _onlineUrl, _onlineSession, restoreIdentity: false);
                        _phoneReal = true;
                        return;
                    }
                    if (GUILayout.Button("Start a new guest (new progress)", GUILayout.Height(44)))
                    {
                        _online.Stop();
                        _onlineSession.Forget(_onlineUrl.TrimEnd('/'));
                        StartOnlineGuest();
                        return;
                    }
                }
                else
                {
                    GUILayout.Label("Preparing your guest profile...", _body);
                    if (GUILayout.Button("Retry connection", GUILayout.Height(44))) _online.CreateGuest();
                }
            }
            if(profile != null && !_phoneReal && !_phoneDemo) DrawRankedPlayerStatus();
            DrawAcademyControls();
            if (profile != null)
            {
                DrawAcademyHistory();
                if (LanButton(_showBehavior ? "hide" : "show",
                    _showBehavior ? "Hide behavior review" : "View behavior review", 40, _behaviorFa))
                {
                    _showBehavior = !_showBehavior;
                    _appealDraft = null;
                    _appealReason = null;
                    if (_showBehavior) _online.RefreshBehavior();
                }
                if (_showBehavior) DrawBehaviorReview();
            }
            GUILayout.Label("Online practice difficulty", _body);
            _practiceDifficulty = GUILayout.Toolbar(_practiceDifficulty, PracticeLevels, GUILayout.Height(44));
            GUILayout.BeginHorizontal();
            GUI.enabled = profile != null;
            if (LanButton("create", "Create free room", 44, _freeRoomFa)) _online.CreateRoom(false);
            if (GUILayout.Button("Start bot practice", GUILayout.Height(44)) && profile != null)
                _online.StartPractice(_nickname, _avatarEdited ? StarterAvatarCatalog.Id(_avatarChoice) : profile.avatarId, _practiceDifficulty);
            GUI.enabled = true;
            GUILayout.EndHorizontal();
            GUI.enabled = profile != null;
            if (LanButton("create-cut", "Create free room with cut (E-04)", 44, _freeRoomFa)) _online.CreateRoom(false, true);
            GUI.enabled = true;
            LanLine("join-title", "Enter your friend's room code", _body, atlas: _freeRoomFa);
            _inviteCode = GUILayout.TextField(_inviteCode, GUILayout.Height(44));
            GUI.enabled = profile != null && !string.IsNullOrWhiteSpace(_inviteCode);
            if (LanButton("join", "Join room by code", 44, _freeRoomFa)) _online.Join(_inviteCode.Trim());
            GUI.enabled = true;
        }
        private void ObserveOnlinePractice()
        {
            if (_mode != Mode.Online || _online?.AwaitingRoomState != false ||
                _online.State is not { room: { mode: "practice", started: true } room, game: { } game } ||
                string.IsNullOrEmpty(room.id)) return;
            if (_onlinePracticeReviewRoomId != room.id)
            {
                _matchTable.ClearPracticeHistory();
                _onlinePracticeReviewRoomId = room.id;
            }
            _matchTable.ObservePracticeTrick(game);
        }

        private void DrawFinishedOnlinePractice(string roomId)
        {
            var client = _online;
            bool enabled = GUI.enabled;
            GUI.enabled = enabled && client.CanRematchPractice;
            if (AcademyHistoryButton("rematch", "Play another online practice match", 44))
                client.RematchPractice(() =>
                {
                    _matchTable.Reset();
                    _cutView.Reset();
                    _matchScroll = Vector2.zero;
                });
            GUI.enabled = enabled;

            if (client.PracticeRematchPending)
                AcademyHistoryLine("rematch-pending", "Opening a new practice table…");
            else if (client.PracticeRematchFailed)
                AcademyHistoryLine("rematch-failed", "Couldn't open a new table. Your result is still available.");

            if (_onlinePracticeReviewRoomId == roomId)
            {
                AcademyHistoryLine("observed-only", "Review includes only tricks seen on this device.");
                _matchTable.DrawFinishedPracticeReview(_lobby?.UsesPersian == true);
            }
            DrawFinishedPracticeHistory(roomId);
        }

        // A final result can link directly to the player's recorded Academy rounds.
        // The API is account-wide: don't infer per-match XP from the newest row.
        private void DrawFinishedPracticeHistory(string roomId)
        {
            if (_practiceResultRoomId != roomId)
            {
                _practiceResultRoomId = roomId;
                _showPracticeResultHistory = _practiceResultHistoryRequested = false;
            }
            if (AcademyHistoryButton(_showPracticeResultHistory ? "hide-xp" : "open-xp",
                _showPracticeResultHistory ? "Hide recorded practice XP" : "View recorded practice XP", 44))
            {
                _showPracticeResultHistory = !_showPracticeResultHistory;
                if (_showPracticeResultHistory && !_practiceResultHistoryRequested)
                {
                    _practiceResultHistoryRequested = true;
                    _online.RefreshAcademyHistory(replacePending: true);
                }
            }
            if (!_showPracticeResultHistory) return;
            AcademyHistoryLine("scope", "Recent online practice rounds for your account.");
            AcademyHistoryLine("not-match", "This list is not limited to this game.");
            DrawAcademyHistoryContent();
        }
        private void DrawAcademyHistory()
        {
            if (AcademyHistoryButton(_showAcademyHistory ? "hide-history" : "open-history",
                _showAcademyHistory ? "Hide practice history" : "Recent practice rounds", 40))
            {
                _showAcademyHistory = !_showAcademyHistory;
                if (_showAcademyHistory) _online.RefreshAcademyHistory();
            }
            if (_showAcademyHistory) DrawAcademyHistoryContent();
        }
        private void DrawAcademyHistoryContent()
        {
            if (_online.AcademyHistoryPending)
                AcademyHistoryLine("loading", "Loading online practice history…");
            else if (_online.AcademyHistoryUnavailable)
            {
                AcademyHistoryLine("unavailable", "Practice history is unavailable.");
                if (AcademyHistoryButton("retry", "Retry history", 36)) _online.RefreshAcademyHistory();
            }
            else if (_online.AcademyHistory?.rounds is { } rounds)
            {
                if (rounds.Length == 0)
                    AcademyHistoryLine("empty", "No completed online practice rounds in the last 30 days.");
                foreach (var round in rounds)
                {
                    if (round == null || round.xp < 0 ||
                        !DateTimeOffset.TryParse(round.completedAt, System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.AssumeUniversal, out var completed)) continue;
                    string date = completed.ToLocalTime().ToString("yyyy-MM-dd HH:mm",
                        System.Globalization.CultureInfo.InvariantCulture);
                    string xpReason = round.xp == 0 ? round.xpState switch
                    {
                        "ineligible" => "xp-ineligible",
                        "not-recorded" => "xp-not-recorded",
                        _ => null
                    } : null;
                    string english = (round.won ? "Won" : "Lost") + "   " +
                        (xpReason == "xp-ineligible" ? "Not eligible for XP" :
                         xpReason == "xp-not-recorded" ? "No XP recorded" : "XP: " + round.xp);
                    Rect row = GUILayoutUtility.GetRect(0f, 35f, GUILayout.ExpandWidth(true));
                    if (Event.current.type != EventType.Repaint) continue;
                    if (_lobby?.UsesPersian == true)
                    {
                        // The renderer lays tokens out right to left. Reverse the digit
                        // tokens only so values like 120 keep their normal reading order.
                        string xp = round.xp.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        string[] parts;
                        if (xpReason != null)
                            parts = new[] { round.won ? "won" : "lost", xpReason };
                        else
                        {
                            parts = new string[2 + xp.Length];
                            parts[0] = round.won ? "won" : "lost";
                            parts[1] = "xp";
                            for (int digit = 0; digit < xp.Length; digit++)
                                parts[2 + digit] = "d" + xp[xp.Length - 1 - digit];
                        }
                        var result = new Rect(row.center.x, row.y, row.width * .5f, row.height);
                        if (_academyHistoryFa.TryDraw(result, _body.normal.textColor, parts))
                        {
                            GUI.Label(new Rect(row.x, row.y, row.width * .5f, row.height), date, _body);
                            continue;
                        }
                    }
                    GUI.Label(row, date + "   " + english, _body);
                }
            }
        }

        private bool AcademyHistoryButton(string key, string english, int height)
        {
            bool hasPersian = _lobby?.UsesPersian == true && _academyHistoryFa.HasLabel(key);
            bool pressed = GUILayout.Button(hasPersian ? "" : english, GUILayout.Height(height));
            if (hasPersian && Event.current.type == EventType.Repaint)
                _academyHistoryFa.TryDraw(GUILayoutUtility.GetLastRect(), _body.normal.textColor, key);
            return pressed;
        }
        private void AcademyHistoryLine(string key, string english)
        {
            Rect area = GUILayoutUtility.GetRect(0f, 30f, GUILayout.ExpandWidth(true));
            if (Event.current.type == EventType.Repaint &&
                !(_lobby?.UsesPersian == true && _academyHistoryFa.TryDraw(area, _body.normal.textColor, key)))
                GUI.Label(area, english, _body);
        }
        private void DrawAcademyControls()
        {
            if (_online?.Academy is not { } academy) return;
            bool pending = _online.AcademyClaimPending;
            bool unconfirmed = _online.AcademyClaimUnconfirmed;
            DrawAcademyMetric("eligible-rounds", "Eligible practice rounds: ", academy.completedRounds);
            DrawAcademyMetric("practice-xp", "Online practice XP: ", academy.practiceXp);
            if (academy.starterClaimed)
                DrawAcademyMetric("credit-recorded", "Starter credit recorded: ", academy.starterCredit);
            else if (pending)
                LanLine("claim-pending", "Waiting for server confirmation…", _body, atlas: _academyStarterFa);
            else if (unconfirmed)
                LanLine("claim-unconfirmed", "Credit not confirmed. Refresh to check.", _body, atlas: _academyStarterFa);
            else if (academy.completedRounds == 0)
                LanLine("first-practice", "Finish one eligible online practice round.", _body, atlas: _academyStarterFa);
            else
                LanLine("claim-ready", "Your one-time starter credit is ready to claim.", _body, atlas: _academyStarterFa);
            LanLine("not-wallet", "Starter credit is separate from the coin wallet.", _body, atlas: _academyStarterFa);

            bool enabled = GUI.enabled;
            if (!academy.starterClaimed)
            {
                GUI.enabled = enabled && academy.completedRounds > 0 && !pending;
                if (LanButton("claim", "Claim one-time starter credit", 44, _academyStarterFa))
                    _online.ClaimAcademyStarter();
            }
            GUI.enabled = enabled && !pending;
            if (LanButton("refresh-progress", "Refresh Academy progress", 36, _academyStarterFa))
                _online.RefreshAcademy();
            GUI.enabled = enabled;
        }

        private void DrawAcademyMetric(string key, string english, long value)
        {
            var area = GUILayoutUtility.GetRect(0f, 27f, GUILayout.ExpandWidth(true));
            if (Event.current.type != EventType.Repaint) return;
            string number = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (_lobby?.UsesPersian == true && number.Length <= 15)
            {
                var parts = new string[1 + number.Length];
                parts[0] = key;
                for (int digit = 0; digit < number.Length; digit++)
                    parts[digit + 1] = "d" + number[number.Length - 1 - digit];
                if (_academyStarterFa.TryDraw(area, _body.normal.textColor, parts)) return;
            }
            GUI.Label(area, english + number, _body);
        }
        private void DrawBehaviorReview()
        {
            var review = _online.BehaviorReview;
            if (_online.BehaviorPending)
                LanLine("loading", "Waiting for the server…", _body, atlas: _behaviorFa);
            if (_online.BehaviorReviewUnavailable)
            {
                LanLine("unavailable", "Could not load the latest record.", _body, atlas: _behaviorFa);
                if (LanButton("retry", "Retry", 38, _behaviorFa))
                {
                    _appealDraft = null;
                    _appealReason = null;
                    _online.RefreshBehavior();
                }
                return;
            }
            if (review == null) return;
            if (_online.BehaviorAppealFailed && !_online.BehaviorPending)
                LanLine("send-failed", "Appeal receipt not confirmed. You can try again.", _body, atlas: _behaviorFa);

            var tier = review.reviewTier;
            LanLine(tier, tier switch
            {
                "notice" => "Review status: notice",
                "review" => "Review status: review",
                "priority-review" => "Review status: priority review",
                _ => "Review status: no review",
            }, _body, atlas: _behaviorFa);
            var countRow = GUILayoutUtility.GetRect(0f, 34f, GUILayout.ExpandWidth(true));
            if (Event.current.type == EventType.Repaint)
            {
                string count = review.explicitLeaveMatches.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var parts = new string[count.Length + 1];
                parts[0] = "leave-count";
                for (int i = 0; i < count.Length; i++) parts[i + 1] = "d" + count[count.Length - 1 - i];
                if (!(_lobby?.UsesPersian == true && _behaviorFa.TryDraw(countRow, _body.normal.textColor, parts)))
                    GUI.Label(countRow, "Matches with an explicit leave: " + count, _body);
            }
            LanLine("network", "Automatic turns do not increase the review tier.", _body, atlas: _behaviorFa);

            int leaveCount = 0, autoCount = 0;
            foreach (var incident in review.incidents)
            {
                if (incident == null || incident.category != "explicit-leave" || leaveCount++ >= 5) continue;
                DrawBehaviorIncident(incident, false);
            }
            foreach (var incident in review.incidents)
            {
                if (incident == null || incident.category != "automatic-turn" || autoCount++ >= 3) continue;
                DrawBehaviorIncident(incident, true);
            }
            if (leaveCount == 0 && autoCount == 0)
                LanLine("empty", "No recorded incidents in the last 30 days.", _body, atlas: _behaviorFa);
        }

        private void DrawBehaviorIncident(OnlineBehaviorIncident incident, bool automatic)
        {
            if (DateTimeOffset.TryParse(incident.happenedAt, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var happened))
                GUILayout.Label(happened.ToLocalTime().ToString("yyyy-MM-dd HH:mm",
                    System.Globalization.CultureInfo.InvariantCulture), _body);
            if (automatic)
            {
                LanLine("automatic", "Automatic turn; no appeal needed.", _body, atlas: _behaviorFa);
                return;
            }
            LanLine(incident.appealRequested ? "received" : "left",
                incident.appealRequested ? "Appeal received; decision not shown." : "Explicit leave",
                _body, atlas: _behaviorFa);
            if (incident.appealRequested) return;
            bool enabled = GUI.enabled;
            GUI.enabled = enabled && !_online.BehaviorPending;
            if (ReferenceEquals(_appealDraft, incident) && _appealReason != null)
            {
                LanLine(_appealReason, _appealReason switch
                {
                    "connection" => "Connection issue",
                    "accidental" => "Accidental",
                    _ => "Other",
                }, _body, atlas: _behaviorFa);
                GUILayout.BeginHorizontal();
                if (LanButton("confirm", "Send appeal", 42, _behaviorFa))
                {
                    _online.AppealBehavior(incident, _appealReason);
                    _appealDraft = null;
                    _appealReason = null;
                }
                if (LanButton("cancel", "Cancel", 42, _behaviorFa))
                {
                    _appealDraft = null;
                    _appealReason = null;
                }
                GUILayout.EndHorizontal();
            }
            else
            {
                GUILayout.BeginHorizontal();
                if (LanButton("connection", "Connection issue", 42, _behaviorFa)) SelectAppeal(incident, "connection");
                if (LanButton("accidental", "Accidental", 42, _behaviorFa)) SelectAppeal(incident, "accidental");
                if (LanButton("other", "Other", 42, _behaviorFa)) SelectAppeal(incident, "other");
                GUILayout.EndHorizontal();
            }
            GUI.enabled = enabled;
        }

        private void SelectAppeal(OnlineBehaviorIncident incident, string reason)
        {
            _appealDraft = incident;
            _appealReason = reason;
        }
        private void DrawGame(GameSnapshot s, SafeAreaFrame frame)
        {
            bool online = _mode == Mode.Online;
            bool authorityFresh = online ? _online?.AwaitingRoomState == false :
                _mode != Mode.Client || _client?.HasFreshAuthority == true;
            if (online && s != null) DrawOnlineLinkStatus();
            if (s == null)
            {
                _matchTable.ClearSelection();
                if (!authorityFresh) _matchTable.RequireFreshDealBaseline();
                if (!online || (_online?.State?.room != null && !_online.AwaitingRoomState &&
                    !HasFreshFreeLobby(_online.State.room)))
                    GUILayout.Label(online && _online.IsCutPending ? "Waiting for the cut..." :
                        "Waiting for all four players...", _body);
                return;
            }
            bool canAct = online ? _online?.CanTakeTurn == true : _mode != Mode.Client || _client?.CanAct == true;
            if (online) DrawOnlineClock();
            var sponsor = online && authorityFresh && sponsoredSkinCatalog != null
                ? _online?.SponsorPresentation(sponsoredSkinCatalog) : null;
            _matchTable.Draw(s, canAct, _mode == Mode.Practice, _lobby?.UsesPersian == true, authorityFresh, _cardSkins.Back, _tableFelt.Current, _title, frame, DoTrump, DoPlay,
                () => QueuePracticeExit(PracticeExit.Rematch), () => QueuePracticeExit(PracticeExit.Academy), sponsor,
                !_cardSkins.HasCustomBack && _tableFelt.Current == TableFeltTheme.Green);
        }
        private void DoTrump(int suit)
        {
            try
            {
                if (_mode == Mode.Practice) _practice.ChooseTrump(0, suit);
                if (_mode == Mode.Host) _host.LocalChooseTrump(suit);
                if (_mode == Mode.Client) _client.ChooseTrump(suit);
                if (_mode == Mode.Online) _online.ChooseTrump(suit);
            }
            catch (GameRuleException e) { _error = e.Message; }
        }
        private void PlayPracticeCard(int seat, int card)
        {
            _practice.Play(seat, card);
            if (_practice.CurrentTrickCount == 0)
                _matchTable.ObservePracticeTrick(_practice.Snapshot(0));
        }

        private void DoPlay(int card)
        {
            try
            {
                if (_mode == Mode.Practice) PlayPracticeCard(0, card);
                if (_mode == Mode.Host) _host.LocalPlay(card);
                if (_mode == Mode.Client) _client.Play(card);
                if (_mode == Mode.Online) _online.Play(card);
            }
            catch (GameRuleException e) { _error = e.Message; }
        }
        private void ResetAll()
        {
            _showLanSeatCode = false;
            _openedReactionPreviewRoom = null;
            _host?.Dispose(); _host = null;
            _client?.Dispose(); _client = null;
            _online?.Stop(); _online = null;
            _practiceExit = PracticeExit.None;
            _practice = null; _error = ""; _mode = Mode.Menu; _phoneDemo = false; _phoneReal = false;
            _phoneNumber = ""; _verificationCode = "";
            _lanJoinCode = ""; _confirmLeave = false; _cutView.Reset();
            _lanExit = LanExit.None; _lanStart = LanStart.None; _lanMenuError = LanMenuError.None;
            _lanHostAddresses = Array.Empty<string>(); _refreshLanAddresses = false;
            _lanInvitationAddress = ""; _lanInviteNotice = LanInviteNotice.None;
            _nextLanAddressQr = null;
            ClearLanAddressQr();
            _confirmCloseLanTable = false; _nextLanClosePrompt = null;
            _showBehavior = false;
            _appealDraft = null;
            _appealReason = null;
            _showAcademyHistory = false;
            _showPracticeResultHistory = _practiceResultHistoryRequested = false;
            _practiceResultRoomId = null;
            _onlinePracticeReviewRoomId = null;
            _seenProfileVersion = 0;
            _seenNicknameVersion = 0;
            _seenOnlineDealEpoch = 0;
            _avatarEdited = false;
            _matchScroll = Vector2.zero; _matchTable.Reset();
            _lastCopiedRoomId = null;
            _copiedRoomUntil = 0f;
            _showAdditionalOptions = false;
            _showLobbyTools = false; _lobby?.OpenHome(); SyncLobby();
        }
    }
}


