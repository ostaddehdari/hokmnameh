using System;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Hokmnameh.Core;
using UnityEngine;

namespace Hokmnameh.Unity
{
    // Functional, intentionally unstyled gameplay prototype. Replace OnGUI with designed UGUI UI.
    public sealed class Launcher : MonoBehaviour
    {
        private enum Mode { Menu, Practice, Host, Client, Online }
        private Mode _mode;
        private PlayerLobbyView _lobby;
        private bool _showLobbyTools;
        private HokmGame _practice;
        private int _practiceDifficulty = HokmBot.Intermediate;
        private static readonly string[] PracticeLevels = { "Beginner", "Intermediate", "Hard" };
        private LanHost _host;
        private LanClient _client;
        private OnlineClient _online;
        private string _onlineUrl = "https://srun.ir/hokmnameh";
        private bool _phoneDemo;
        private bool _phoneReal;
        private string _phoneNumber = "";
        private string _verificationCode = "";
        private string _inviteCode = "";
        private string _hostIp = "192.168.43.1";
        private string _lanJoinCode = "";
        private float _cutIndex = 26f;
        private bool _confirmLeave;
        private bool _showBehavior;
        private string _error = "";
        private string _nickname = "";
        private int _avatarChoice = 1;
        private long _seenProfileVersion;
        private long _seenNicknameVersion;
        private GUIStyle _title;
        private GUIStyle _body;
        private readonly PlayerHeader _playerHeader = new PlayerHeader();
        private Vector2 _scroll;
        private Vector2 _toolsScroll;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            if (FindFirstObjectByType<Launcher>() != null) return;
            var go = new GameObject("Hokmnameh Prototype Launcher");
            DontDestroyOnLoad(go);
            go.AddComponent<Launcher>();
        }
        private void Update()
        {
            SyncLobby();
            _host?.Pump();
            _client?.Pump();
            if (_practice == null) return;
            for (int step = 0; step < 30; ++step)
            {
                if (_practice.Phase == GamePhase.Finished) break;
                if (_practice.Phase == GamePhase.Waiting) { _practice.StartRound(_practice.Hakem); continue; }
                int seat = _practice.Phase == GamePhase.ChoosingTrump ? _practice.Hakem : _practice.Turn;
                if (seat == 0) break;
                if (_practice.Phase == GamePhase.ChoosingTrump) _practice.ChooseTrump(seat, HokmBot.PickTrump(_practice, seat));
                else _practice.Play(seat, HokmBot.ChooseCard(_practice, seat, _practiceDifficulty));
            }
        }
        private void Awake()
        {
            Screen.sleepTimeout = SleepTimeout.NeverSleep;
            _lobby = PlayerLobbyView.Create(transform, StartOfflinePractice, StartOnlinePractice,
                StartOnlineGuest, () => { _showLobbyTools = true; SyncLobby(); });
        }
        private bool LobbyVisible => _lobby != null && _mode == Mode.Menu && !_showLobbyTools;
        private void SyncLobby() { _lobby?.SetVisible(LobbyVisible); }

        private void StartOfflinePractice(int difficulty)
        {
            _practiceDifficulty = Mathf.Clamp(difficulty, HokmBot.Beginner, HokmBot.Hard);
            _practice = new HokmGame(); _practice.StartRound(0); _mode = Mode.Practice;
            SyncLobby();
        }
        private void StartOnlinePractice()
        {
            _online = new OnlineClient(this, _onlineUrl);
            _phoneDemo = false;
            _mode = Mode.Online;
            var session = _online;
            session.CreateGuest(() =>
            {
                if (_online != session) return;
                var profile = session.Profile;
                if (profile != null) session.StartPractice(profile.nickname, profile.avatarId);
            });
            SyncLobby();
        }
        private void StartOnlineGuest()
        {
            _online = new OnlineClient(this, _onlineUrl);
            _phoneDemo = false;
            _mode = Mode.Online;
            _online.CreateGuest();
            SyncLobby();
        }
        private void OnDestroy()
        {
            _host?.Dispose(); _client?.Dispose(); _online?.Stop();
            Screen.sleepTimeout = SleepTimeout.SystemSetting;
        }
        private void OnGUI()
        {
            if (LobbyVisible) return;
            if (_title == null)
            {
                _title = new GUIStyle(GUI.skin.label) { fontSize = 30, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
                _body = new GUIStyle(GUI.skin.label) { fontSize = 19, alignment = TextAnchor.MiddleCenter };
            }
            var safe = Screen.safeArea;
            var frame = SafeAreaLayout.Create(Screen.width, Screen.height,
                safe.x, safe.y, safe.width, safe.height);
            GUI.matrix = Matrix4x4.Scale(new Vector3(frame.Scale, frame.Scale, 1));
            GUILayout.BeginArea(new Rect(frame.X, frame.Y, frame.Width, frame.Height));
            GUILayout.Label("HOKMNAMEH", _title);
            GUILayout.Label("Playable engineering prototype | v0.1", _body);
            if (_mode == Mode.Menu)
            {
                _toolsScroll = GUILayout.BeginScrollView(_toolsScroll);
                DrawMenu();
                GUILayout.EndScrollView();
            }
            else
            {
                if (_mode == Mode.Online)
                    _playerHeader.Draw(_online?.Profile?.nickname, _online?.Profile?.avatarId,
                        _online?.Progress?.level ?? 1, _online?.Reputation?.score ?? 0, true);
                else if (_mode == Mode.Practice)
                {
                    _playerHeader.Draw("Guest", "avatar-01", 1, 0, true);
                    GUILayout.Label("Offline practice | " + PracticeLevels[_practiceDifficulty], _body);
                }
                if (GUILayout.Button("← Back to menu", GUILayout.Height(46))) ResetAll();
                if (_mode == Mode.Client) GUILayout.Label(_client?.Status + " | Seat " + _client?.Seat, _body);
                if (_mode == Mode.Online)
                {
                    DrawOnlineControls();
                }
                if (_mode == Mode.Host)
                {
                    GUILayout.Label(_host?.Status + " | Host IP: " + LocalIp(), _body);
                    if (_host != null && _host.Game.Round == 0 && _host.CutSeat < 0)
                    {
                        GUILayout.Label("Share each private seat code only with its intended player.", _body);
                        for (int seat = 1; seat < 4; seat++)
                        {
                            string code = _host.GetJoinCode(seat);
                            if (GUILayout.Button("Copy joining code for seat " + seat + ": " + code, GUILayout.Height(44)))
                                GUIUtility.systemCopyBuffer = code;
                        }
                    }
                }
                var snapshot = _mode == Mode.Practice ? _practice?.Snapshot(0) :
                    _mode == Mode.Host ? (_host?.Game.Round > 0 ? _host.Game.Snapshot(0) : null) :
                    _mode == Mode.Client ? _client?.Snapshot : _online?.State?.game;
                var cutSeat = _mode == Mode.Host ? _host?.CutSeat ?? -1 :
                    _mode == Mode.Client ? _client?.CutSeat ?? -1 : -1;
                if (cutSeat >= 0) DrawLanCut(cutSeat);
                else if (_mode != Mode.Client || _client?.SessionEnded != true) DrawGame(snapshot);
            }
            if (!string.IsNullOrEmpty(_error)) GUILayout.Label(_error, _body);
            GUILayout.EndArea();
        }
        private void DrawLanCut(int cutSeat)
        {
            var localSeat = _mode == Mode.Host ? 0 : _client?.Seat ?? -1;
            var commitment = _mode == Mode.Host ? _host?.CutCommitment : _client?.CutCommitment;
            GUILayout.Label("Seat " + cutSeat + " cuts before the cards are dealt.", _body);
            if (!string.IsNullOrEmpty(commitment))
                GUILayout.Label("Round commitment: " + commitment.Substring(0, Math.Min(12, commitment.Length)), _body);
            if (localSeat != cutSeat) return;
            _cutIndex = GUILayout.HorizontalSlider(_cutIndex, 1, 51, GUILayout.Height(36));
            var index = Mathf.RoundToInt(_cutIndex);
            var prior = GUI.enabled;
            GUI.enabled = prior && (_mode == Mode.Host ? _host?.CanCut == true : _client?.CanCut == true);
            if (GUILayout.Button("Cut at " + index, GUILayout.Height(46)))
            {
                try
                {
                    if (_mode == Mode.Host) _host?.LocalCut(index);
                    else _client?.SelectCut(index);
                }
                catch (GameRuleException e) { _error = e.Message; }
            }
            GUI.enabled = prior;
        }
        private void DrawMenu()
        {
            GUILayout.Space(24);
            if (_lobby != null && GUILayout.Button("Back to tables", GUILayout.Height(48)))
            { _showLobbyTools = false; SyncLobby(); return; }
            GUILayout.Label("Offline practice difficulty", _body);
            _practiceDifficulty = GUILayout.Toolbar(_practiceDifficulty, PracticeLevels, GUILayout.Height(44));
            if (GUILayout.Button("Play vs 3 bots (offline)", GUILayout.Height(70)))
                StartOfflinePractice(_practiceDifficulty);
            if (GUILayout.Button("Quick start online bot practice", GUILayout.Height(70)))
                StartOnlinePractice();
            GUILayout.Label("Local matches don't grant online ranks, XP or coins.", _body);
            if (GUILayout.Button("Host local game (1 + 3 phones)", GUILayout.Height(70)))
            {
                try { _host = new LanHost(); _host.Start(); _mode = Mode.Host; }
                catch (Exception e) { _error = e.Message; }
            }
            GUILayout.Label("API URL (use local 127.0.0.1 for dev phone login)", _body);
            _onlineUrl = GUILayout.TextField(_onlineUrl, GUILayout.Height(44));
            if (GUILayout.Button("Online guest (live)", GUILayout.Height(70)))
                StartOnlineGuest();
            if (GUILayout.Button("Verified phone login (SMS)", GUILayout.Height(54)))
            {
                _online = new OnlineClient(this, _onlineUrl);
                _phoneDemo = false; _phoneReal = true; _mode = Mode.Online;
            }
            bool localDemo = DevPhoneEndpointGuard.IsLocalDevelopmentUrl(_onlineUrl);
            GUI.enabled = localDemo;
            if (GUILayout.Button("Dev phone login (local API only)", GUILayout.Height(54)))
            {
                _online = new OnlineClient(this, _onlineUrl);
                _phoneDemo = true;
                _phoneReal = false;
                _mode = Mode.Online;
            }
            GUI.enabled = true;
            if (!localDemo) GUILayout.Label("Use a local HTTP URL to enable demo phone login.", _body);
            GUILayout.Label("Enter host phone's local IPv4 address", _body);
            _hostIp = GUILayout.TextField(_hostIp, GUILayout.Height(48));
            GUILayout.Label("Private seat joining code from the host", _body);
            _lanJoinCode = GUILayout.TextField(_lanJoinCode, GUILayout.Height(48));
            if (GUILayout.Button("Join local game", GUILayout.Height(70)))
            {
                try
                {
                    _client = new LanClient(); _mode = Mode.Client;
                    var task = _client.ConnectAsync(_hostIp, _lanJoinCode);
                    task.ContinueWith(t => { if (t.IsFaulted) Debug.LogError(t.Exception); });
                }
                catch (Exception e) { _error = e.Message; }
            }
            GUILayout.Label("For hotspot: join host Wi-Fi, then enter host gateway IP.", _body);
        }
        private void DrawOnlineControls()
        {
            GUILayout.Label(_online?.Status ?? "Offline", _body);
            if (!string.IsNullOrEmpty(_online?.InviteCode))
            {
                GUILayout.Label(_online.TransportStatus + " | Room: " + _online.InviteCode, _body);
                var clock = _online.PhaseClockLabel;
                if (!string.IsNullOrEmpty(clock)) GUILayout.Label(clock, _body);
                var room = _online.State?.room;
                if (room?.started == true && room.phase != (int)GamePhase.Finished)
                {
                    var priorEnabled = GUI.enabled;
                    GUI.enabled = priorEnabled && _online.CanChangeControl;
                    if (_online.State?.yourControl == "replacement-bot")
                    {
                        _confirmLeave = false;
                        GUILayout.Label("Replacement bot is playing your seat.", _body);
                        if (GUILayout.Button("Return to my seat", GUILayout.Height(42))) _online.ReclaimSeat();
                    }
                    else if (_confirmLeave)
                    {
                        GUILayout.Label("Confirm: let a bot finish your game. Returning remains possible.", _body);
                        if (GUILayout.Button("Confirm leave / bot control", GUILayout.Height(42)))
                        { _confirmLeave = false; _online.LeaveSeat(); }
                        if (GUILayout.Button("Cancel", GUILayout.Height(36))) _confirmLeave = false;
                    }
                    else if (GUILayout.Button("Let a bot play my seat", GUILayout.Height(42))) _confirmLeave = true;
                    GUI.enabled = priorEnabled;
                }
                if (_online.IsCutPending)
                {
                    GUILayout.Label("Cut position: " + Mathf.RoundToInt(_cutIndex), _body);
                    var priorEnabled = GUI.enabled;
                    GUI.enabled = priorEnabled && _online.CanCut;
                    _cutIndex = GUILayout.HorizontalSlider(_cutIndex, 1, 51);
                    if (GUILayout.Button("Cut the deck", GUILayout.Height(44))) _online.Cut(Mathf.RoundToInt(_cutIndex));
                    GUI.enabled = priorEnabled;
                }
                if (room?.mode == "practice") DrawAcademyControls();
                // Once seated, leave the profile/identity editor in the lobby so
                // practice cards remain visible even on a narrow safe area.
                return;
            }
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
                if (_seenProfileVersion != profile.version || _seenNicknameVersion != profile.nicknameVersion)
                {
                    _nickname = profile.nickname;
                    _avatarChoice = StarterAvatarId.ParseOrDefault(profile.avatarId);
                    _seenProfileVersion = profile.version;
                    _seenNicknameVersion = profile.nicknameVersion;
                }
                GUILayout.Label("Nickname and starter avatar", _body);
                _nickname = GUILayout.TextField(_nickname, GUILayout.Height(44));
                GUILayout.BeginHorizontal();
                GUILayout.FlexibleSpace();
                GUILayout.Label(StarterAvatarPreview.Get(_avatarChoice), GUILayout.Width(112), GUILayout.Height(112));
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("◀", GUILayout.Width(60), GUILayout.Height(44))) _avatarChoice = _avatarChoice == 1 ? 8 : _avatarChoice - 1;
                GUILayout.Label("Avatar " + _avatarChoice.ToString("00"), _body);
                if (GUILayout.Button("▶", GUILayout.Width(60), GUILayout.Height(44))) _avatarChoice = _avatarChoice == 8 ? 1 : _avatarChoice + 1;
                GUILayout.EndHorizontal();
                if (GUILayout.Button("Save profile", GUILayout.Height(44)))
                    _online.SaveProfile(_nickname, "avatar-" + _avatarChoice.ToString("00"));
            }
            if (profile == null && !_phoneDemo && !_phoneReal)
            {
                GUILayout.Label("Preparing your guest profile...", _body);
                if (GUILayout.Button("Retry connection", GUILayout.Height(44))) _online.CreateGuest();
            }
            DrawAcademyControls();
            if (profile != null)
            {
                if (GUILayout.Button(_showBehavior ? "Hide behavior review" : "View behavior review", GUILayout.Height(40)))
                {
                    _showBehavior = !_showBehavior;
                    if (_showBehavior) _online.RefreshBehavior();
                }
                if (_showBehavior) DrawBehaviorReview();
            }
            GUILayout.BeginHorizontal();
            GUI.enabled = profile != null;
            if (GUILayout.Button("Create free room", GUILayout.Height(44))) _online.CreateRoom(false);
            if (GUILayout.Button("Start bot practice", GUILayout.Height(44)))
                _online.StartPractice(_nickname, "avatar-" + _avatarChoice.ToString("00"));
            GUI.enabled = true;
            GUILayout.EndHorizontal();
            GUI.enabled = profile != null;
            if (GUILayout.Button("Create free room with cut (E-04)", GUILayout.Height(44))) _online.CreateRoom(false, true);
            GUI.enabled = true;
            _inviteCode = GUILayout.TextField(_inviteCode, GUILayout.Height(44));
            GUI.enabled = profile != null;
            if (GUILayout.Button("Join room by code", GUILayout.Height(44))) _online.Join(_inviteCode);
            GUI.enabled = true;
        }
        private void DrawAcademyControls()
        {
            if (_online?.Academy != null)
            {
                var academy = _online.Academy;
                GUILayout.Label("Academy | completed rounds: " + academy.completedRounds +
                    " | practice XP: " + academy.practiceXp, _body);
                GUILayout.Label(academy.starterClaimed ? "Starter credit recorded: " + academy.starterCredit :
                    "Complete your first online practice round for one starter credit.", _body);
                GUI.enabled = !academy.starterClaimed && academy.completedRounds > 0 && !_online.AcademyClaimPending;
                if (GUILayout.Button("Claim one-time starter credit", GUILayout.Height(44))) _online.ClaimAcademyStarter();
                GUI.enabled = true;
                if (GUILayout.Button("Refresh academy progress", GUILayout.Height(36))) _online.RefreshAcademy();
            }
        }
        private void DrawBehaviorReview()
        {
            var review = _online.BehaviorReview;
            if (review == null) { GUILayout.Label("Loading behavior record...", _body); return; }
            GUILayout.Label("Review: " + review.reviewTier + " | Explicit leaves: " + review.explicitLeaveMatches, _body);
            GUILayout.Label("Connection interruptions do not increase the review tier.", _body);
            if (review.incidents == null) return;
            int shown = 0;
            foreach (var incident in review.incidents)
            {
                if (incident == null || incident.category != "explicit-leave" || shown++ >= 5) continue;
                GUILayout.Label(incident.happenedAt + (incident.appealRequested ? " | Review requested" : " | Explicit leave"), _body);
                if (incident.appealRequested) continue;
                bool enabled = GUI.enabled;
                GUI.enabled = enabled && !_online.BehaviorPending;
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Connection issue")) _online.AppealBehavior(incident, "connection");
                if (GUILayout.Button("Accidental")) _online.AppealBehavior(incident, "accidental");
                if (GUILayout.Button("Other")) _online.AppealBehavior(incident, "other");
                GUILayout.EndHorizontal();
                GUI.enabled = enabled;
            }
        }
        private void DrawGame(GameSnapshot s)
        {
            bool online = _mode == Mode.Online;
            if (online && _online?.AwaitingRoomState == true)
                GUILayout.Label("Synchronizing your seat. Moves are paused.", _body);
            if (s == null)
            {
                if (!online || (_online?.State?.room != null && !_online.AwaitingRoomState))
                    GUILayout.Label(online && _online.IsCutPending ? "Waiting for the cut..." :
                        "Waiting for all four players...", _body);
                return;
            }
            bool canAct = online ? _online?.CanTakeTurn == true : _mode != Mode.Client || _client?.CanAct == true;
            bool controlsWereEnabled = GUI.enabled;
            GUILayout.Label("Round " + s.round + " | Scores " + s.matchPoints[0] + " – " + s.matchPoints[1], _body);
            GUILayout.Label("Hakem seat: " + s.hakem + " | Trump: " + (s.trump < 0 ? "?" : ((Suit)s.trump).ToString()), _body);
            GUILayout.Label("Your seat: " + s.yourSeat + " | Turn seat: " + s.turn, _body);
            GUILayout.Label("Tricks: " + s.tricksWon[0] + " – " + s.tricksWon[1], _body);
            if (s.phase == (int)GamePhase.Finished)
            { GUILayout.Label("Match ended. Team " + s.winnerTeam + " won", _title); return; }
            GUILayout.Label("Cards in other hands: " + string.Join(" / ", s.handCounts), _body);
            GUILayout.Label("Trick: " + TrickString(s.trick), _body);
            if (s.phase == (int)GamePhase.ChoosingTrump && s.yourSeat == s.hakem)
            {
                GUILayout.Label("Choose hokm:", _body);
                GUILayout.BeginHorizontal();
                GUI.enabled = controlsWereEnabled && canAct;
                for (int i = 0; i < 4; ++i)
                {
                    int suit = i;
                    if (GUILayout.Button(((Suit)i).ToString(), GUILayout.Height(64))) DoTrump(suit);
                }
                GUI.enabled = controlsWereEnabled;
                GUILayout.EndHorizontal();
            }
            GUILayout.Label("Your cards (tap to play on your turn):", _body);
            _scroll = GUILayout.BeginScrollView(_scroll, GUILayout.Height(270));
            foreach (int card in s.hand)
            {
                int selected = card;
                var label = ((Suit)HokmGame.SuitOf(card)).ToString() + " " + HokmGame.RankOf(card);
                bool yourTurn = s.phase == (int)GamePhase.Playing && s.turn == s.yourSeat;
                GUI.enabled = controlsWereEnabled && yourTurn && canAct;
                if (GUILayout.Button(label, GUILayout.Height(44))) DoPlay(selected);
                GUI.enabled = controlsWereEnabled;
            }
            GUILayout.EndScrollView();
            if (s.lastTrick.Length > 0) GUILayout.Label("Last trick: " + TrickString(s.lastTrick), _body);
        }
        private static string TrickString(CardPlayed[] trick)
        {
            var text = "";
            foreach (var p in trick) text += "[" + p.seat + ":" + ((Suit)HokmGame.SuitOf(p.card)) + HokmGame.RankOf(p.card) + "] ";
            return text;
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
        private void DoPlay(int card)
        {
            try
            {
                if (_mode == Mode.Practice) _practice.Play(0, card);
                if (_mode == Mode.Host) _host.LocalPlay(card);
                if (_mode == Mode.Client) _client.Play(card);
                if (_mode == Mode.Online) _online.Play(card);
            }
            catch (GameRuleException e) { _error = e.Message; }
        }
        private void ResetAll()
        {
            _host?.Dispose(); _host = null;
            _client?.Dispose(); _client = null;
            _online?.Stop(); _online = null;
            _practice = null; _error = ""; _mode = Mode.Menu; _phoneDemo = false; _phoneReal = false;
            _phoneNumber = ""; _verificationCode = "";
            _lanJoinCode = ""; _confirmLeave = false; _cutIndex = 26;
            _showBehavior = false;
            _seenProfileVersion = 0;
            _seenNicknameVersion = 0;
            _showLobbyTools = false; _lobby?.OpenHome(); SyncLobby();
        }
        private static string LocalIp()
        {
            foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
                foreach (var address in network.GetIPProperties().UnicastAddresses)
                    if (address.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(address.Address) && !address.Address.ToString().StartsWith("169.254"))
                        return address.Address.ToString();
            return "Check Android hotspot gateway";
        }
    }
}
