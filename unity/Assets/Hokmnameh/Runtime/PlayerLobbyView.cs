using System;
using System.Collections.Generic;
using System.Globalization;
using Hokmnameh.Core;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace Hokmnameh.Unity
{
    // Presentation only; Launcher owns routes, sessions and game authority.
    public sealed partial class PlayerLobbyView : MonoBehaviour
    {
        private const string LanguagePreference = "Hokmnameh.Lobby.Persian";
        private enum LobbyOverlay { None, Dashboard, Legacy, CrownPreview, HallPreview, Rules, LuckyCard, RankedPreview, RoyalRehearsal, RoyalAccount, Social }
        private RectTransform _safe, _home, _academy, _homeFa, _academyFa, _dashboard, _dashboardFa;
        private RectTransform _legacy, _legacyFa, _rules, _rulesFa;
        private RectTransform _crown, _crownFa, _hall, _hallFa, _lucky, _luckyFa;
        private Button _language, _dashboardEntry, _dashboardEntryFa, _dashboardClose, _dashboardCloseFa;
        private Button _homeAcademy, _homeAcademyFa, _academyFirst, _academyFirstFa;
        private RectTransform _ranked, _rankedFa, _rankedSoloNote, _rankedDuoNote, _rankedSoloNoteFa, _rankedDuoNoteFa;
        private Button _rankedEntry, _rankedEntryFa, _rankedSolo, _rankedSoloFa;
        private bool _previewDuo;
        private Button _legacyEntry, _legacyEntryFa, _luckyEntry, _luckyEntryFa, _luckyBack, _luckyBackFa;
        private Button _luckyFlip, _luckyFlipFa;
        private RectTransform _luckyFrontDetails, _luckyRearDetails, _luckyFrontDetailsFa, _luckyRearDetailsFa;
        private Button _crownEntry, _crownEntryFa, _hallEntry, _hallEntryFa;
        private Button _archiveEntry,_archiveEntryFa,_showcaseEntry,_showcaseEntryFa,_secretEntry,_secretEntryFa;
        private Button _crownBack, _crownBackFa, _hallBack, _hallBackFa, _crownPlay, _crownPlayFa;
        private RectTransform[] _crownPieces, _crownPiecesFa;
        private double _crownPreviewStarted = -1d;
        private float _crownPreviewFraction;
        private Button _rulesEntry, _rulesEntryFa, _rulesBack, _rulesBackFa;
        private CanvasGroup _homeInput, _homeInputFa, _academyInput, _academyInputFa;
        private LobbyOverlay _overlay;
        private Action _openOnlineProfile;
        private Action<bool> _openRankedRehearsal;
        private Texture2D _luckyDetailFaAtlas;
        private readonly Dictionary<string, RectInt> _luckyDetailFaRects = new Dictionary<string, RectInt>(StringComparer.Ordinal);
        private Texture2D _faAtlas, _luckyFaAtlas, _rankedFaAtlas, _crownMotionFaAtlas, _metricFaAtlas;
        private readonly Dictionary<string, RectInt> _metricFaRects = new Dictionary<string, RectInt>(StringComparer.Ordinal);
        private readonly Dictionary<string, RectInt> _crownMotionFaRects = new Dictionary<string, RectInt>(StringComparer.Ordinal);
        private readonly Dictionary<string, RectInt> _rankedFaRects = new Dictionary<string, RectInt>(StringComparer.Ordinal);
        private readonly Dictionary<string, RectInt> _luckyFaRects = new Dictionary<string, RectInt>(StringComparer.Ordinal);
        private readonly Dictionary<string, RectInt> _faRects = new Dictionary<string, RectInt>(StringComparer.Ordinal);
        private bool _persian, _buildingPersian, _academyOpen;
        private Font _font;
        private readonly LobbySafeAreaState _safeAreaState = new LobbySafeAreaState();
        private readonly Text[] _metricValues=new Text[5],_metricValuesFa=new Text[5];
        private LobbyAccountSample _accountSnapshot;
        private Texture2D _profileFaAtlas;
        private readonly Dictionary<string,RectInt> _profileFaRects=new Dictionary<string,RectInt>(StringComparer.Ordinal);
        private sealed class ProfileStripParts
        {
            internal Text Name,Level,Trust,AvatarUnknown;
            internal RawImage Avatar;
        }
        private ProfileStripParts _profileParts,_profilePartsFa;
        private Text[] _luckyAccountLines,_luckyAccountLinesFa;
        private static readonly Color32 Ink = Token(UiDesignSystem.Ink);
        private static readonly Color32 Panel = Token(UiDesignSystem.Panel);
        private static readonly Color32 Brass = Token(UiDesignSystem.Brass);
        private static readonly Color32 Paper = Token(UiDesignSystem.Paper);
        private static readonly Color32 Muted = Token(UiDesignSystem.Muted);

        private static Color32 Token(uint rgb) => new Color32((byte)((rgb >> 16) & 255), (byte)((rgb >> 8) & 255), (byte)(rgb & 255), 255);

        public static PlayerLobbyView Create(Transform parent, Action<int> practice, Action<int> onlinePractice,
            Action freePlay, Action tools, Action<bool> rankedRehearsal = null)
        {
            var font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            if (font == null) return null;
            var go = new GameObject("Hokmnameh Lobby", typeof(RectTransform), typeof(Canvas),
                typeof(CanvasScaler), typeof(GraphicRaycaster));
            go.transform.SetParent(parent, false);
            var view = go.AddComponent<PlayerLobbyView>();
            view._font = font;
            view._openRankedRehearsal = rankedRehearsal;
            view.Build(practice, onlinePractice, freePlay, tools);
            return view;
        }

        public bool UsesPersian => _persian;

        public void SetVisible(bool visible)
        {
            if (!visible) ResetInlineRoute();
            if (!visible && _overlay != LobbyOverlay.None) CloseDashboard(false);
            if (gameObject.activeSelf != visible) gameObject.SetActive(visible);
            if (visible) ApplySafeArea();
        }

        public void OpenHome()
        {
            if (_overlay != LobbyOverlay.None) CloseDashboard(false);
            _academyOpen = false;
            ShowPage();
        }

        public void OpenAcademy()
        {
            _academyOpen = true;
            ShowPage();
            Focus(_persian ? _academyFirstFa : _academyFirst);
        }

        private void ReturnFromAcademy()
        {
            OpenHome();
            Focus(_persian ? _homeAcademyFa : _homeAcademy);
        }

        private void Update()
        {
            // Safe-area may change without a resolution event (system bars/cutouts).
            ApplySafeArea();
#if ENABLE_LEGACY_INPUT_MANAGER
            if ((_overlay != LobbyOverlay.None || _academyOpen) && Input.GetKeyDown(KeyCode.Escape))
            {
#if UNITY_EDITOR
                if (_overlay == LobbyOverlay.RoyalRehearsal) RoyalBack();
                else
#endif
                if (_overlay == LobbyOverlay.Social) BackFromSocial();
                else if (_overlay == LobbyOverlay.RoyalAccount) BackFromRoyalAccount();
                else if (_overlay == LobbyOverlay.CrownPreview || _overlay == LobbyOverlay.HallPreview) BackToLegacy();
                else if (_overlay == LobbyOverlay.LuckyCard) BackFromLuckyCard();
                else if (_overlay == LobbyOverlay.RankedPreview) BackFromRankedPreview();
                else if (_overlay == LobbyOverlay.Legacy) BackToDashboard();
                else if (_overlay == LobbyOverlay.Rules) BackToAcademy();
                else if (_overlay == LobbyOverlay.Dashboard) CloseDashboard(true);
                else ReturnFromAcademy();
            }
#endif
            RefreshInlineRoute();
            AdvanceCrownPreview();
#if UNITY_EDITOR
            UpdateRoyalRehearsal();
#endif
            UpdateRoyalAccountAccessibility();UpdateSocialAccessibility();
            RestoreFocusIfMissing();
        }

        private void RestoreFocusIfMissing()
        {
            if (_safe == null || !_safe.gameObject.activeInHierarchy) return;
            var events = EventSystem.current;
            if (events == null || events.alreadySelecting) return;
            var selected = events.currentSelectedGameObject;
            if (selected != null && selected.activeInHierarchy)
            {
                var activeModal = ActiveOverlayRoot();
                bool insideLobby = selected.transform.IsChildOf(_safe);
                bool insideModal = activeModal != null && selected.transform.IsChildOf(activeModal);
                bool interactable = selected.TryGetComponent<Button>(out var active) && active.IsInteractable();
                if (LobbyPresentationPolicy.KeepSelection(_overlay != LobbyOverlay.None,
                    insideLobby, insideModal, interactable)) return;
            }
#if UNITY_EDITOR
            if (_overlay == LobbyOverlay.RoyalRehearsal)
            {
                Focus(_royalFirst);
                return;
            }
#endif
            if(_overlay==LobbyOverlay.RoyalAccount){Focus(_royalAccountFirst);return;}
            if(_overlay==LobbyOverlay.Social){Focus(_socialFirst);return;}
            Focus(_overlay == LobbyOverlay.Dashboard ? (_persian ? _dashboardCloseFa : _dashboardClose) :
                _overlay == LobbyOverlay.Legacy ? (_persian ? _crownEntryFa : _crownEntry) :
                _overlay == LobbyOverlay.CrownPreview ? (_persian ? _crownPlayFa : _crownPlay) :
                _overlay == LobbyOverlay.HallPreview ? (_persian ? _hallBackFa : _hallBack) :
                _overlay == LobbyOverlay.RankedPreview ? (_persian ? _rankedSoloFa : _rankedSolo) :
                _overlay == LobbyOverlay.LuckyCard ? (_persian ? _luckyFlipFa : _luckyFlip) :
                _overlay == LobbyOverlay.Rules ? (_persian ? _rulesBackFa : _rulesBack) :
                _academyOpen ? (_persian ? _academyFirstFa : _academyFirst) :
                (_persian ? _homeAcademyFa : _homeAcademy));
        }

        private RectTransform ActiveOverlayRoot()
        {
            switch (_overlay)
            {
                case LobbyOverlay.Dashboard: return _persian ? _dashboardFa : _dashboard;
                case LobbyOverlay.Legacy: return _persian ? _legacyFa : _legacy;
                case LobbyOverlay.CrownPreview: return _persian ? _crownFa : _crown;
                case LobbyOverlay.HallPreview: return _persian ? _hallFa : _hall;
                case LobbyOverlay.Rules: return _persian ? _rulesFa : _rules;
                case LobbyOverlay.RankedPreview: return _persian ? _rankedFa : _ranked;
                case LobbyOverlay.LuckyCard: return _persian ? _luckyFa : _lucky;
                case LobbyOverlay.RoyalAccount: return _royalAccountRoot;
                case LobbyOverlay.Social: return _socialRoot;
#if UNITY_EDITOR
                case LobbyOverlay.RoyalRehearsal: return _royalRoot;
#endif
                default: return null;
            }
        }

        private void Build(Action<int> practice, Action<int> onlinePractice, Action freePlay, Action tools)
        {
            _openOnlineProfile = freePlay;
            var canvas = GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            var scaler = GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(UiDesignSystem.ReferenceWidth, UiDesignSystem.ReferenceHeight);
            scaler.matchWidthOrHeight = .5f;

            if (FindFirstObjectByType<EventSystem>(FindObjectsInactive.Include) == null)
            {
                var events = new GameObject("Hokmnameh Event System", typeof(EventSystem), typeof(StandaloneInputModule));
                events.transform.SetParent(transform.parent, false);
            }

            var root = (RectTransform)transform;
            Paint(Place(root, "Backdrop", 0, 0, 1, 1), Ink);
            _safe = Place(root, "Safe area", 0, 0, 1, 1);
            BuildPages(practice, onlinePractice, freePlay, tools, false, out var home, out var academy);
            _home = home; _academy = academy;
            _homeInput = home.gameObject.AddComponent<CanvasGroup>();
            _academyInput = academy.gameObject.AddComponent<CanvasGroup>();
            if (LoadPersianLabels())
            {
                BuildPages(practice, onlinePractice, freePlay, tools, true, out var homeFa, out var academyFa);
                _homeFa = homeFa; _academyFa = academyFa;
                _homeInputFa = homeFa.gameObject.AddComponent<CanvasGroup>();
                _academyInputFa = academyFa.gameObject.AddComponent<CanvasGroup>();
                _buildingPersian = false;
                _language = Card(_safe, "FA / EN", null, .05f, .722f, .24f, .781f, () =>
                {
                    _persian = !_persian;
                    PlayerPrefs.SetInt(LanguagePreference, _persian ? 1 : 0);
                    PlayerPrefs.Save();
                    ShowPage();
                });
                _persian = PlayerPrefs.GetInt(LanguagePreference, 1) != 0;
            }
            _buildingPersian = false;
            OpenHome();
            ApplySafeArea();
        }

        private bool LoadPersianLabels()
        {
            _faAtlas = Resources.Load<Texture2D>("Hokmnameh/LobbyFa");
            var list = Resources.Load<TextAsset>("Hokmnameh/LobbyFaRects");
            if (!TryReadLabels(_faAtlas, list, _faRects)) return false;
            _profileFaAtlas=Resources.Load<Texture2D>("Hokmnameh/ProfileHudFa");
            if(!TryReadLabels(_profileFaAtlas,Resources.Load<TextAsset>("Hokmnameh/ProfileHudFaRects"),_profileFaRects))
                _profileFaRects.Clear();
            _metricFaAtlas = Resources.Load<Texture2D>("Hokmnameh/LobbyMetricFa");
            if (!TryReadLabels(_metricFaAtlas, Resources.Load<TextAsset>("Hokmnameh/LobbyMetricFaRects"), _metricFaRects))
                _metricFaRects.Clear();
            _luckyFaAtlas = Resources.Load<Texture2D>("Hokmnameh/LuckyCardFa");
            if (!TryReadLabels(_luckyFaAtlas, Resources.Load<TextAsset>("Hokmnameh/LuckyCardFaRects"), _luckyFaRects))
                _luckyFaRects.Clear();
            _luckyDetailFaAtlas = Resources.Load<Texture2D>("Hokmnameh/LuckyCardDetailFa");
            if (!TryReadLabels(_luckyDetailFaAtlas, Resources.Load<TextAsset>("Hokmnameh/LuckyCardDetailFaRects"), _luckyDetailFaRects))
                _luckyDetailFaRects.Clear();
            _rankedFaAtlas = Resources.Load<Texture2D>("Hokmnameh/RankedPreviewFa");
            if (!TryReadLabels(_rankedFaAtlas, Resources.Load<TextAsset>("Hokmnameh/RankedPreviewFaRects"), _rankedFaRects))
                _rankedFaRects.Clear();
            _crownMotionFaAtlas = Resources.Load<Texture2D>("Hokmnameh/CrownMotionFa");
            if (!TryReadLabels(_crownMotionFaAtlas, Resources.Load<TextAsset>("Hokmnameh/CrownMotionFaRects"), _crownMotionFaRects))
                _crownMotionFaRects.Clear();
            return true;
        }

        private static bool TryReadLabels(Texture2D atlas, TextAsset list, Dictionary<string, RectInt> labels)
        {
            if (atlas == null || list == null) return false;
            foreach (var line in list.text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var fields = line.Split('|');
                if (fields.Length != 5 ||
                    !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var x) ||
                    !int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var y) ||
                    !int.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var w) ||
                    !int.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out var h) ||
                    w <= 0 || h <= 0 || w > atlas.width || h > atlas.height ||
                    x > atlas.width - w || y > atlas.height - h)
                    return false;
                if (labels.ContainsKey(fields[0])) return false;
                labels.Add(fields[0], new RectInt(x, y, w, h));
            }
            return labels.Count > 0;
        }

        // Build only the opened modal and language variant. Keep it inactive
        // until ShowPage applies the route and input barrier in one pass.
        private void EnsureActiveOverlay()
        {
            if (_overlay == LobbyOverlay.None) return;
            bool previous = _buildingPersian;
            try
            {
                switch (_overlay)
                {
                    case LobbyOverlay.Dashboard:
                        if (_persian)
                            _dashboardFa ??= BuildDashboard(true, _openOnlineProfile, out _dashboardCloseFa, out _legacyEntryFa, out _luckyEntryFa);
                        else
                            _dashboard ??= BuildDashboard(false, _openOnlineProfile, out _dashboardClose, out _legacyEntry, out _luckyEntry);
                        break;
                    case LobbyOverlay.Legacy:
                        if (_persian)
                            _legacyFa ??= BuildLegacy(true, out _crownEntryFa, out _hallEntryFa);
                        else
                            _legacy ??= BuildLegacy(false, out _crownEntry, out _hallEntry);
                        break;
                    case LobbyOverlay.CrownPreview:
                        if (_persian)
                            _crownFa ??= BuildLegacyDetail(true, false, out _crownBackFa);
                        else
                            _crown ??= BuildLegacyDetail(false, false, out _crownBack);
                        break;
                    case LobbyOverlay.HallPreview:
                        if (_persian)
                            _hallFa ??= BuildLegacyDetail(true, true, out _hallBackFa);
                        else
                            _hall ??= BuildLegacyDetail(false, true, out _hallBack);
                        break;
                    case LobbyOverlay.RankedPreview:
                        if (_persian)
                            _rankedFa ??= BuildRankedPreview(true, out _rankedSoloFa, out _rankedSoloNoteFa, out _rankedDuoNoteFa);
                        else
                            _ranked ??= BuildRankedPreview(false, out _rankedSolo, out _rankedSoloNote, out _rankedDuoNote);
                        break;
                    case LobbyOverlay.LuckyCard:
                        if (_persian)
                            _luckyFa ??= BuildLuckyCard(true, out _luckyBackFa);
                        else
                            _lucky ??= BuildLuckyCard(false, out _luckyBack);
                        break;
                    case LobbyOverlay.Rules:
                        if (_persian)
                            _rulesFa ??= BuildRules(true, out _rulesBackFa);
                        else
                            _rules ??= BuildRules(false, out _rulesBack);
                        break;
                }
            }
            finally
            {
                _buildingPersian = previous;
            }
        }

        private void ShowPage()
        {
            ResetInlineRoute();
            EnsureActiveOverlay();
            if(_overlay!=LobbyOverlay.RoyalAccount){ClearRoyalAccountPanel();ResetRoyalPuzzle();_royalAccountPuzzle=false;}
            if(_overlay!=LobbyOverlay.Social)ClearSocialView();
            if (_overlay != LobbyOverlay.CrownPreview) ResetCrownPreview();
            else DrawCrownPreview();
            _home.gameObject.SetActive(!_persian && !_academyOpen);
            _academy.gameObject.SetActive(!_persian && _academyOpen);
            if (_homeFa != null) _homeFa.gameObject.SetActive(_persian && !_academyOpen);
            if (_academyFa != null) _academyFa.gameObject.SetActive(_persian && _academyOpen);
            bool clear = _overlay == LobbyOverlay.None;
            _homeInput.interactable = _homeInput.blocksRaycasts = clear;
            if (_homeInputFa != null)
                _homeInputFa.interactable = _homeInputFa.blocksRaycasts = clear;
            _academyInput.interactable = _academyInput.blocksRaycasts = clear;
            if (_academyInputFa != null)
                _academyInputFa.interactable = _academyInputFa.blocksRaycasts = clear;
            if (_language != null) _language.gameObject.SetActive(clear);
            if (_dashboard != null) _dashboard.gameObject.SetActive(_overlay == LobbyOverlay.Dashboard && !_persian);
            if (_dashboardFa != null) _dashboardFa.gameObject.SetActive(_overlay == LobbyOverlay.Dashboard && _persian);
            if (_legacy != null) _legacy.gameObject.SetActive(_overlay == LobbyOverlay.Legacy && !_persian);
            if (_legacyFa != null) _legacyFa.gameObject.SetActive(_overlay == LobbyOverlay.Legacy && _persian);
            if (_crown != null) _crown.gameObject.SetActive(_overlay == LobbyOverlay.CrownPreview && !_persian);
            if (_crownFa != null) _crownFa.gameObject.SetActive(_overlay == LobbyOverlay.CrownPreview && _persian);
            if (_hall != null) _hall.gameObject.SetActive(_overlay == LobbyOverlay.HallPreview && !_persian);
            if (_hallFa != null) _hallFa.gameObject.SetActive(_overlay == LobbyOverlay.HallPreview && _persian);
            if (_ranked != null) _ranked.gameObject.SetActive(_overlay == LobbyOverlay.RankedPreview && !_persian);
            if (_rankedFa != null) _rankedFa.gameObject.SetActive(_overlay == LobbyOverlay.RankedPreview && _persian);
            UpdateRankedPreview();
            if (_lucky != null) _lucky.gameObject.SetActive(_overlay == LobbyOverlay.LuckyCard && !_persian);
            if (_luckyFa != null) _luckyFa.gameObject.SetActive(_overlay == LobbyOverlay.LuckyCard && _persian);
            if (_rules != null) _rules.gameObject.SetActive(_overlay == LobbyOverlay.Rules && !_persian);
            if (_rulesFa != null) _rulesFa.gameObject.SetActive(_overlay == LobbyOverlay.Rules && _persian);
#if UNITY_EDITOR
            if (_overlay != LobbyOverlay.RoyalRehearsal) ClearRoyalRehearsal();
#endif
        }

        private void OpenDashboard()
        {
            if (_academyOpen || _overlay != LobbyOverlay.None) return;
            _overlay = LobbyOverlay.Dashboard;
            ShowPage();
            Focus(_persian ? _dashboardCloseFa : _dashboardClose);
        }

        private void CloseDashboard(bool focusEntry)
        {
            _overlay = LobbyOverlay.None;
            ShowPage();
            Focus(focusEntry ? (_persian ? _dashboardEntryFa : _dashboardEntry) : null);
        }

        private void OpenLegacy()
        {
            if (_overlay != LobbyOverlay.Dashboard) return;
            _overlay = LobbyOverlay.Legacy;
            ShowPage();
            Focus(_persian ? _crownEntryFa : _crownEntry);
        }

        private void OpenLegacyDetail(bool hall)
        {
            if (_overlay != LobbyOverlay.Legacy) return;
            if(RoyalAccountData!=null){OpenRoyalAccount(hall);return;}
            _overlay = hall ? LobbyOverlay.HallPreview : LobbyOverlay.CrownPreview;
            ShowPage();
            Focus(hall ? (_persian ? _hallBackFa : _hallBack) : (_persian ? _crownPlayFa : _crownPlay));
        }

        private void BackToLegacy()
        {
            bool hall = _overlay == LobbyOverlay.HallPreview;
            if (!hall && _overlay != LobbyOverlay.CrownPreview) return;
            _overlay = LobbyOverlay.Legacy;
            ShowPage();
            Focus(hall ? (_persian ? _hallEntryFa : _hallEntry) : (_persian ? _crownEntryFa : _crownEntry));
        }

        private void BackToDashboard()
        {
            if (_overlay != LobbyOverlay.Legacy) return;
            _overlay = LobbyOverlay.Dashboard;
            ShowPage();
            Focus(_persian ? _legacyEntryFa : _legacyEntry);
        }

        private void OpenRankedPreview()
        {
            if (_academyOpen || _overlay != LobbyOverlay.None) return;
            _previewDuo = false;
            _overlay = LobbyOverlay.RankedPreview;
            ShowPage();
            Focus(_persian ? _rankedSoloFa : _rankedSolo);
        }

        private void BackFromRankedPreview()
        {
            if (_overlay != LobbyOverlay.RankedPreview) return;
            _overlay = LobbyOverlay.None;
            ShowPage();
            Focus(_persian ? _rankedEntryFa : _rankedEntry);
        }

        private void UpdateRankedPreview()
        {
            if (_rankedSoloNote != null) _rankedSoloNote.gameObject.SetActive(!_previewDuo);
            if (_rankedDuoNote != null) _rankedDuoNote.gameObject.SetActive(_previewDuo);
            if (_rankedSoloNoteFa != null) _rankedSoloNoteFa.gameObject.SetActive(!_previewDuo);
            if (_rankedDuoNoteFa != null) _rankedDuoNoteFa.gameObject.SetActive(_previewDuo);
        }

        private void SelectRankedPreview(bool duo)
        {
            if (_overlay != LobbyOverlay.RankedPreview) return;
            _previewDuo = duo;
            UpdateRankedPreview();
            _openRankedRehearsal?.Invoke(duo);
        }

#if UNITY_EDITOR
        internal void RestoreRankedPreview()
        {
            if (_academyOpen || _overlay != LobbyOverlay.None) return;
            _overlay = LobbyOverlay.RankedPreview;
            ShowPage();
            Focus(_persian ? _rankedSoloFa : _rankedSolo);
        }
#endif

        private void OpenLuckyCard()
        {
            if (_overlay != LobbyOverlay.Dashboard) return;
            _overlay = LobbyOverlay.LuckyCard;
            ShowPage();
            ResetLuckyPreview(_persian);
            Focus(_persian ? _luckyFlipFa : _luckyFlip);
        }

        private void BackFromLuckyCard()
        {
            if (_overlay != LobbyOverlay.LuckyCard) return;
            _overlay = LobbyOverlay.Dashboard;
            ShowPage();
            Focus(_persian ? _luckyEntryFa : _luckyEntry);
        }

        private void OpenRules()
        {
            if (!_academyOpen || _overlay != LobbyOverlay.None) return;
            _overlay = LobbyOverlay.Rules;
            ShowPage();
            Focus(_persian ? _rulesBackFa : _rulesBack);
        }

        private void BackToAcademy()
        {
            if (_overlay != LobbyOverlay.Rules) return;
            _overlay = LobbyOverlay.None;
            ShowPage();
            Focus(_persian ? _rulesEntryFa : _rulesEntry);
        }

        private static void Focus(Button button)
        {
            var events = EventSystem.current;
            if (events == null || events.alreadySelecting) return;
            if (button == null) events.SetSelectedGameObject(null);
            else if (button.gameObject.activeInHierarchy && button.IsInteractable())
                events.SetSelectedGameObject(button.gameObject);
        }

        private RectTransform OverlayFrame(string name, bool persian, out RectTransform pane)
        {
            _buildingPersian = persian;
            var root = Place(_safe, name + (persian ? " FA" : " EN"), 0, 0, 1, 1);
            root.gameObject.SetActive(false);
            var barrier = Paint(root, new Color32(4, 12, 14, 195));
            barrier.raycastTarget = true;
            var frame = Place(root, "Panel border", .068f, .14f, .932f, .87f);
            Paint(frame, new Color32(135, 186, 180, 240));
            pane = Place(frame, "Panel body", .008f, .006f, .992f, .994f);
            Paint(pane, new Color32(19, 51, 53, 246));
            return root;
        }

        private RectTransform BuildDashboard(bool persian, Action onlineProfile, out Button close, out Button legacy, out Button lucky)
        {
            LoadSocialLabels();
            var root = OverlayFrame("Dashboard", persian, out var pane);
            Label(Place(pane, "Dashboard title", .08f, .865f, .92f, .98f), "Dashboard", Brass, 53, FontStyle.Bold);
            BuildProfileStrip(pane,persian);
            var profile = Card(pane, "Online profile", "VIEW ACCOUNT ONLINE", .09f, .575f, .91f, .691f, () =>
            {
                CloseDashboard(false);
                onlineProfile();
            });
            var academy = Card(pane, "Academy", "PRACTICE WITH BOTS", .09f, .453f, .91f, .568f, () =>
            {
                _overlay = LobbyOverlay.None;
                OpenAcademy();
            });
            legacy = Card(pane, "Royal Legacy", "STORY PREVIEW", .09f, .331f, .91f, .446f, OpenLegacy);
            lucky = Card(pane, "Lucky Card", "PREVIEW ONLY", .09f, .209f, .91f, .324f, OpenLuckyCard);
            close = Card(pane, "Close", null, .25f, .016f, .75f, .081f, () => CloseDashboard(true));
            var social=Card(pane,"Social",null,.09f,.091f,.91f,.202f,OpenSocial);
            if(persian)_socialEntryFa=social;else _socialEntry=social;
            LinkVertical(profile, academy, legacy, lucky, social, close);
            return root;
        }

        private RectTransform BuildRankedPreview(bool persian, out Button solo,
            out RectTransform soloNote, out RectTransform duoNote)
        {
            var root = OverlayFrame("Ranked format preview", persian, out var pane);
            Label(Place(pane, "Ranked title", .08f, .84f, .92f, .96f), "Ranked", Brass, 46, FontStyle.Bold);
            Label(Place(pane, "Preview flag", .09f, .76f, .91f, .83f), "FORMAT PREVIEW", Muted, 25);
            solo = Card(pane, "Solo", null, .08f, .55f, .48f, .72f, () => SelectRankedPreview(false));
            var duo = Card(pane, "Duo", null, .52f, .55f, .92f, .72f, () => SelectRankedPreview(true));
            soloNote = Place(pane, "Solo instructions", .09f, .28f, .91f, .52f);
            duoNote = Place(pane, "Duo instructions", .09f, .28f, .91f, .52f);
            Label(Place(soloNote, "Selection", .01f, .57f, .99f, .94f), "SOLO SELECTED", Brass, 26, FontStyle.Bold);
            Label(Place(soloNote, "Rule", .01f, .17f, .99f, .56f), "Choose Solo to queue on your own", Paper, 24);
            Label(Place(duoNote, "Selection", .01f, .57f, .99f, .94f), "DUO SELECTED", Brass, 26, FontStyle.Bold);
            Label(Place(duoNote, "Rule", .01f, .17f, .99f, .56f), "A partner must accept your invitation", Paper, 24);
            Label(Place(pane, "Open status", .08f, .16f, .92f, .26f), "Open account status • pilot when enabled", Muted, 25);
            var back = Card(pane, "Back to tables", null, .19f, .04f, .81f, .151f, BackFromRankedPreview);
            solo.navigation = new Navigation { mode = Navigation.Mode.Explicit,
                selectOnLeft = persian ? duo : null, selectOnRight = persian ? null : duo, selectOnDown = back };
            duo.navigation = new Navigation { mode = Navigation.Mode.Explicit,
                selectOnLeft = persian ? null : solo, selectOnRight = persian ? solo : null, selectOnDown = back };
            back.navigation = new Navigation { mode = Navigation.Mode.Explicit, selectOnUp = solo };
            return root;
        }

        // Non-authoritative, accessible inspection only. Never invent a charge or odds.
        // A live card requires an authorized server snapshot and a separate authenticated claim route.
        private void ResetLuckyPreview(bool persian)
        {
            var front = persian ? _luckyFrontDetailsFa : _luckyFrontDetails;
            var rear = persian ? _luckyRearDetailsFa : _luckyRearDetails;
            if (front == null || rear == null) return;
            front.gameObject.SetActive(true);
            rear.gameObject.SetActive(false);
        }

        private RectTransform BuildLuckyCard(bool persian, out Button back)
        {
            var root = OverlayFrame("Lucky Card preview", persian, out var pane);
            Label(Place(pane, "Lucky Card title", .08f, .84f, .92f, .96f), "Lucky Card", Brass, 46, FontStyle.Bold);
            Label(Place(pane, "Preview flag", .09f, .76f, .91f, .83f), "PREVIEW ONLY", Muted, 25);
            var border = Place(pane, "Inspect Lucky Card (no claim)", .15f, .39f, .85f, .73f);
            var borderImage = Paint(border, Brass);
            borderImage.raycastTarget = true;
            var flip = border.gameObject.AddComponent<Button>();
            flip.targetGraphic = borderImage;
            var colors = flip.colors;
            colors.highlightedColor = new Color32(229, 214, 154, 255);
            colors.selectedColor = colors.highlightedColor;
            colors.pressedColor = new Color32(170, 143, 85, 255);
            flip.colors = colors;
            var face = Place(border, "Card surface", .025f, .02f, .975f, .98f);
            Paint(face, Panel);
            var front = Place(face, "Front", 0, 0, 1, 1);
            var rear = Place(face, "Details", 0, 0, 1, 1);
            var ornament = HokmOrnament.Rosette;
            if (ornament != null) AddRosette(Place(front, "Decorative emblem", .32f, .28f, .68f, .92f), ornament);
            Label(Place(front, "Inspect hint", .06f, .045f, .94f, .25f), "Tap card for details", Paper, 24);
            var details=new[]{
                DynamicAccountText(Place(rear,"Charge state",.06f,.72f,.94f,.96f),25),
                DynamicAccountText(Place(rear,"Reward kind, item and duration",.04f,.48f,.96f,.71f),24),
                DynamicAccountText(Place(rear,"Pool capacity, no random draw",.04f,.25f,.96f,.48f),22)};
            if(persian)_luckyAccountLinesFa=details;else _luckyAccountLines=details;
            RenderLuckyAccountLines();
            Label(Place(rear, "Return hint", .05f, .04f, .95f, .24f), "Tap to turn back", Muted, 22);
            rear.gameObject.SetActive(false);
            flip.onClick.AddListener(() =>
            {
                if (_overlay != LobbyOverlay.LuckyCard || _persian != persian) return;
                bool reveal = front.gameObject.activeSelf;
                front.gameObject.SetActive(!reveal);
                rear.gameObject.SetActive(reveal);
            });
            if (persian) { _luckyFlipFa = flip; _luckyFrontDetailsFa = front; _luckyRearDetailsFa = rear; }
            else { _luckyFlip = flip; _luckyFrontDetails = front; _luckyRearDetails = rear; }
            Label(Place(pane, "Eligibility", .09f, .30f, .91f, .38f),
                "Eligible online matches charge the card", Paper, 25);
            Label(Place(pane, "Read-only rewards", .09f, .19f, .91f, .29f),
                "PREVIEW ONLY", Muted, 24);
            back = Card(pane, "Back to dashboard", null, .19f, .04f, .81f, .151f, BackFromLuckyCard);
            LinkVertical(flip, back);
            return root;
        }

        private static void LinkVertical(params Button[] buttons)
        {
            for (int i = 0; i < buttons.Length; i++)
            {
                buttons[i].navigation = new Navigation
                {
                    mode = Navigation.Mode.Explicit,
                    selectOnUp = i > 0 ? buttons[i - 1] : null,
                    selectOnDown = i + 1 < buttons.Length ? buttons[i + 1] : null
                };
            }
        }

        private RectTransform BuildLegacy(bool persian, out Button crown, out Button hall)
        {
            LoadRoyalAccountLabels();
            var root = OverlayFrame("Royal Legacy", persian, out var pane);
            Label(Place(pane, "Section", .08f, .88f, .92f, .97f), "Royal Legacy", Brass, 41, FontStyle.Bold);
            Label(Place(pane, "Preview flag", .11f, .807f, .89f, .875f), "STORY PREVIEW", Muted, 21);

            crown = Card(pane, "The Broken Crown", "A crown scattered in pieces",
                .08f, .65f, .92f, .80f, () => OpenLegacyDetail(false));
            hall = Card(pane, "Hall of Forgotten Kings", "Portraits hide another clue",
                .08f, .49f, .92f, .64f, () => OpenLegacyDetail(true));
            var showcase=Card(pane,"Showcase",null,.08f,.38f,.49f,.48f,OpenRoyalShowcase);
            var secret=Card(pane,"Secret room",null,.51f,.38f,.92f,.48f,OpenRoyalPuzzle);
            var archive=Card(pane,"Season archive",null,.08f,.27f,.92f,.37f,OpenRoyalArchive);
            if(persian){_archiveEntryFa=archive;_showcaseEntryFa=showcase;_secretEntryFa=secret;}
            else{_archiveEntry=archive;_showcaseEntry=showcase;_secretEntry=secret;}
#if UNITY_EDITOR
            var rehearsal = RoyalEditorEntry(pane, persian);
#else
            Label(Place(pane, "Availability", .07f, .17f, .93f, .265f), "Progress and rewards are not live", Brass, 22);
#endif
            var back = Card(pane, "Back to dashboard", null, .14f, .04f, .86f, .15f, BackToDashboard);
#if UNITY_EDITOR
            LinkVertical(crown, hall, showcase, secret, archive, rehearsal, back);
#else
            LinkVertical(crown, hall, showcase, secret, archive, back);
#endif
            return root;
        }

        // Decorative only: no piece IDs, progress, claims or match data enter this animation.
        private void PlayCrownPreview()
        {
            if (_overlay != LobbyOverlay.CrownPreview) return;
            if (LobbyPresentationPolicy.MotionPreviewFraction(PlayerPrefs.GetInt("Hokmnameh.DealMotion", 2), 0d, .9d) >= 1f)
            { SkipCrownPreview(); return; }
            _crownPreviewStarted = Time.unscaledTimeAsDouble;
            _crownPreviewFraction = 0f;
            DrawCrownPreview();
        }

        private void SkipCrownPreview()
        {
            if (_overlay != LobbyOverlay.CrownPreview) return;
            _crownPreviewStarted = -1d;
            _crownPreviewFraction = 1f;
            DrawCrownPreview();
        }

        private void ResetCrownPreview()
        {
            _crownPreviewStarted = -1d;
            _crownPreviewFraction = 0f;
        }

        private void AdvanceCrownPreview()
        {
            if (_overlay != LobbyOverlay.CrownPreview || _crownPreviewStarted < 0d) return;
            _crownPreviewFraction = LobbyPresentationPolicy.MotionPreviewFraction(PlayerPrefs.GetInt("Hokmnameh.DealMotion", 2),
                Time.unscaledTimeAsDouble - _crownPreviewStarted, .9d);
            if (_crownPreviewFraction >= 1f) _crownPreviewStarted = -1d;
            DrawCrownPreview();
        }

        private void DrawCrownPreview()
        {
            var pieces = _persian ? _crownPiecesFa : _crownPieces;
            if (pieces == null) return;
            float t = Mathf.SmoothStep(0f, 1f, _crownPreviewFraction);
            for (int i = 0; i < pieces.Length; i++)
            {
                float offset = i - 1f;
                float x = Mathf.Lerp(.5f + offset * .28f, .5f + offset * .12f, t);
                float y = Mathf.Lerp(i == 1 ? .75f : .45f, .55f, t);
                pieces[i].anchorMin = new Vector2(x - .057f, y - .20f);
                pieces[i].anchorMax = new Vector2(x + .057f, y + .20f);
                pieces[i].localRotation = Quaternion.Euler(0f, 0f, offset * (1f - t) * 26f);
            }
        }

        private RectTransform BuildLegacyDetail(bool persian, bool hall, out Button back)
        {
            string title = hall ? "Hall of Forgotten Kings" : "The Broken Crown";
            string caption = hall ? "Portraits hide another clue" : "A crown scattered in pieces";
            var root = OverlayFrame(title, persian, out var pane);
            Label(Place(pane, "Section", .08f, .85f, .92f, .97f), title, Brass, 41, FontStyle.Bold);
            Label(Place(pane, "Preview flag", .11f, .78f, .89f, .85f), "STORY PREVIEW", Muted, 21);
            var art = Place(pane, "Decorative story frame", .10f, .35f, .90f, .74f);
            Paint(art, Ink);
            var ornament = HokmOrnament.Rosette;
            if (hall)
            {
                // Three anonymous decorative bays, not collection slots or unlock states.
                for (int i = 0; i < 3; ++i)
                {
                    float left = .055f + i * .30f;
                    var bay = Place(art, "Hall decoration", left, .16f, left + .29f, .84f);
                    Paint(bay, Panel);
                    if (ornament != null) AddRosette(Place(bay, "Emblem", .15f, .22f, .85f, .78f), ornament);
                }
            }
            else
            {
                // Three anonymous decorative fragments, not the canonical collection size.
                var pieces = new RectTransform[3];
                for (int i = 0; i < pieces.Length; i++)
                {
                    pieces[i] = Place(art, "Decorative crown fragment", 0f, 0f, 0f, 0f);
                    Paint(pieces[i], Brass);
                    Paint(Place(pieces[i], "Inlay", .08f, .06f, .92f, .94f), Panel);
                    if (ornament != null)
                        AddRosette(Place(pieces[i], "Fragment mark", .22f, .20f, .78f, .80f), ornament);
                }
                if (persian) _crownPiecesFa = pieces;
                else _crownPieces = pieces;
                DrawCrownPreview();
            }
            Label(Place(pane, "Story note", .08f, .29f, .92f, .35f), caption, Paper, 25);
            Label(Place(pane, "Availability", .07f, hall ? .17f : .23f, .93f, hall ? .265f : .286f),
                "Progress and rewards are not live", Brass, 22);
            back = Card(pane, "Royal Legacy", null, .14f, .04f, .86f, hall ? .15f : .11f, BackToLegacy);
            if (hall) LinkVertical(back);
            else
            {
                var play = Card(pane, "Play assembly preview", null, .07f, .126f, .49f, .218f, PlayCrownPreview);
                var skip = Card(pane, "Skip animation", null, .51f, .126f, .93f, .218f, SkipCrownPreview);
                if (persian) _crownPlayFa = play;
                else _crownPlay = play;
                play.navigation = new Navigation { mode = Navigation.Mode.Explicit,
                    selectOnLeft = persian ? skip : null, selectOnRight = persian ? null : skip, selectOnDown = back };
                skip.navigation = new Navigation { mode = Navigation.Mode.Explicit,
                    selectOnLeft = persian ? null : play, selectOnRight = persian ? play : null, selectOnDown = back };
                back.navigation = new Navigation { mode = Navigation.Mode.Explicit, selectOnUp = play };
            }
            return root;
        }

        // A readable offline reference for Classic v1; game authority still lives in Core.
        private RectTransform BuildRules(bool persian, out Button back)
        {
            var root = OverlayFrame("Classic rules", persian, out var pane);
            Label(Place(pane, "Rules title", .08f, .872f, .92f, .98f), "Rules of Hokm", Brass, 46, FontStyle.Bold);
            RuleBlock(pane, .65f, .86f, "Choose hokm",
                "The Hakem chooses after five cards", "Then each player gets four and four");
            RuleBlock(pane, .405f, .64f, "Follow the led suit",
                "If you have none, play any card", "Highest trump wins; otherwise highest led suit");
            RuleBlock(pane, .165f, .395f, "Score and win",
                "Seven tricks win the hand", "A regular hand is worth one point",
                "Sweep: Hakem’s team 2; opponents 3", "Reach seven points to win");
            back = Card(pane, "Back to Academy", null, .16f, .038f, .84f, .146f, BackToAcademy);
            return root;
        }

        private void RuleBlock(RectTransform pane, float bottom, float top, string title, params string[] lines)
        {
            var block = Place(pane, title, .07f, bottom, .93f, top);
            Paint(block, Panel);
            Label(Place(block, "Rule heading", .06f, .70f, .94f, .98f), title, Brass, 32, FontStyle.Bold);
            float lineHeight = .65f / lines.Length;
            for (int i = 0; i < lines.Length; i++)
            {
                float y = .69f - (i + 1) * lineHeight;
                Label(Place(block, "Rule text " + i, .06f, y, .94f, y + lineHeight), lines[i], Paper, 22);
            }
        }

        private void BuildPages(Action<int> practice, Action<int> onlinePractice, Action freePlay, Action tools,
            bool persian, out RectTransform home, out RectTransform academy)
        {
            _buildingPersian = persian;
            home = Place(_safe, persian ? "Home FA" : "Home EN", 0, 0, 1, 1);
            academy = Place(_safe, persian ? "Academy FA" : "Academy EN", 0, 0, 1, 1);
            Title(home, "HOKMNAMEH", "CHOOSE A TABLE");
            BuildMetricStrip(home, persian);
            var openAcademy = Card(home, "Academy", "PRACTICE WITH BOTS", .05f, .385f, .48f, .608f, OpenAcademy);
            if (persian) _homeAcademyFa = openAcademy;
            else _homeAcademy = openAcademy;
            Card(home, "Free Play", "CASUAL ONLINE", .52f, .385f, .95f, .608f, freePlay);
            var ranked = Card(home, "Ranked", "FORMAT PREVIEW", .05f, .154f, .48f, .367f, OpenRankedPreview);
            if (persian) _rankedEntryFa = ranked;
            else _rankedEntry = ranked;
            // Only the disabled tournament tile is partitioned. All interactive
            // table/dashboard/tools controls retain their exact original bounds.
            Card(home, "Sponsored", "NOT OPEN YET", .52f, .266f, .95f, .367f, null);
            BuildInlineReservation(home,persian);
            var entry = Card(home, "Dashboard", null, .05f, .015f, .48f, .138f, OpenDashboard);
            if (persian) _dashboardEntryFa = entry;
            else _dashboardEntry = entry;
            Card(home, "Local play & options", null, .52f, .015f, .95f, .138f, tools);
            Label(Place(home, "Access", .26f, .722f, .94f, .78f), "No coin entry fee", Muted, 25);

            Title(academy, "ACADEMY", "PLAY AT YOUR PACE");
            Label(Place(academy, "Offline column", .05f, .69f, .48f, .77f), "OFFLINE", Muted, 28);
            Label(Place(academy, "Online column", .52f, .69f, .95f, .77f), "Online practice", Brass, 28);
            string[] levels = { "Beginner", "Intermediate", "Hard" };
            for (int i = 0; i < levels.Length; i++)
            {
                int level = i;
                float top = .68f - i * .17f;
                var offline = Card(academy, levels[i], null, .05f, top - .15f, .48f, top, () => practice(level));
                if (i == 0)
                {
                    if (persian) _academyFirstFa = offline;
                    else _academyFirst = offline;
                }
                Card(academy, levels[i], null, .52f, top - .15f, .95f, top, () => onlinePractice(level));
            }
            Card(academy, "Back to tables", null, .05f, .015f, .48f, .138f, ReturnFromAcademy);
            var rulesEntry = Card(academy, "Rules of Hokm", null, .52f, .015f, .95f, .138f, OpenRules);
            if (persian) _rulesEntryFa = rulesEntry;
            else _rulesEntry = rulesEntry;
        }

        private void BuildMetricStrip(RectTransform home, bool persian)
        {
            // The anonymous/offline lobby has no authenticated wallet snapshot.
            // Unknown metrics are represented by a dash, never an invented balance.
            var strip = Place(home, "Account metrics", .05f, .624f, .95f, .713f);
            string[] labels = LobbyPresentationPolicy.MetricLabels();
            for (int i = 0; i < labels.Length; i++)
            {
                int visual = persian ? labels.Length - 1 - i : i;
                float left = visual / (float)labels.Length;
                float right = (visual + 1) / (float)labels.Length;
                var tile = Place(strip, labels[i], left + .006f, 0, right - .006f, 1);
                Paint(tile, Panel);
                Label(Place(tile, "Metric label", .05f, .48f, .95f, .95f), labels[i], Muted, 20);
                (persian?_metricValuesFa:_metricValues)[i]=DynamicAccountText(
                    Place(tile,"Authoritative metric",.06f,.06f,.94f,.46f),24);
            }
        }

        internal void SetAccountSnapshot(LobbyAccountSample snapshot)
        {
            SyncRoyalPuzzle(snapshot);
            _accountSnapshot=snapshot;
            for(int lang=0;lang<2;lang++)
            {
                var labels=lang==0?_metricValues:_metricValuesFa;
                var values=LobbyAccountPresentation.Metrics(snapshot,lang==1);
                for(int i=0;i<labels.Length;i++)if(labels[i]!=null)LegacyPersianFont.Assign(labels[i],_font,FontStyle.Bold,values[i]);
            }
            RenderProfileStrip(_profileParts,false);
            RenderProfileStrip(_profilePartsFa,true);
            RenderLuckyAccountLines();
            if(_overlay==LobbyOverlay.RoyalAccount&&!_royalAccountArchive)RenderRoyalAccountPanel();
        }

        private void RenderLuckyAccountLines()
        {
            for(int lang=0;lang<2;lang++)
            {
                var lines=lang==0?_luckyAccountLines:_luckyAccountLinesFa;
                if(lines==null)continue;
                var values=LobbyLuckyPresentation.Lines(_accountSnapshot,lang==1);
                for(int i=0;i<lines.Length;i++)LegacyPersianFont.Assign(lines[i],_font,FontStyle.Bold,values[i]);
            }
        }

        private Text DynamicAccountText(RectTransform node,int size)
        {
            var text=node.gameObject.AddComponent<BoundedPersianText>();
            text.font=_font;text.text=LobbyPresentationPolicy.UnknownValue;text.supportRichText=false;
            text.fontStyle=FontStyle.Bold;text.color=Paper;text.alignment=TextAnchor.MiddleCenter;
            text.resizeTextForBestFit=true;text.resizeTextMinSize=10;text.resizeTextMaxSize=size;
            text.raycastTarget=false;
            return text;
        }

        // Profile identity, progress and trust are separate widgets and source
        // fields. No fallback portrait/zero is shown for unverified accounts.
        private void BuildProfileStrip(RectTransform pane,bool persian)
        {
            var row=Place(pane,"ProfileBar",.09f,.70f,.91f,.855f);
            Paint(row,Panel);
            RectTransform Slot(string name,float l,float r)=>Place(row,name,persian?1-r:l,.05f,persian?1-l:r,.95f);
            var avatar=Slot("Avatar",.01f,.19f);
            var img=Place(avatar,"Portrait",.08f,.05f,.92f,.95f).gameObject.AddComponent<RawImage>();
            img.raycastTarget=false;
            var fit=img.gameObject.AddComponent<AspectRatioFitter>();
            fit.aspectMode=AspectRatioFitter.AspectMode.FitInParent;fit.aspectRatio=1f;
            var parts=new ProfileStripParts{Avatar=img,AvatarUnknown=DynamicAccountText(Place(avatar,"Avatar unknown",0,0,1,1),24),
                Name=DynamicAccountText(Slot("Nickname",.20f,.54f),28)};
            var level=Slot("LevelBadge",.55f,.76f);var trust=Slot("TrustBadge",.77f,.99f);
            Label(Place(level,"Level label",0,.48f,1,1),persian?"level":"Lv",Muted,20);
            Label(Place(trust,"Trust label",0,.48f,1,1),persian?"reputation":"Rep",Muted,20);
            parts.Level=DynamicAccountText(Place(level,"Level value",0,0,1,.48f),24);
            parts.Trust=DynamicAccountText(Place(trust,"Trust value",0,0,1,.48f),24);
            if(persian)_profilePartsFa=parts;else _profileParts=parts;
            RenderProfileStrip(parts,persian);
        }

        private void RenderProfileStrip(ProfileStripParts parts,bool persian)
        {
            if(parts==null)return;
            var sample=_accountSnapshot;
            LegacyPersianFont.Assign(parts.Name,_font,FontStyle.Bold,LobbyAccountPresentation.Nickname(sample),limit:64);
            LegacyPersianFont.Assign(parts.Level,_font,FontStyle.Bold,LobbyAccountPresentation.Level(sample,persian));
            LegacyPersianFont.Assign(parts.Trust,_font,FontStyle.Bold,LobbyAccountPresentation.Trust(sample,persian));
            int avatar=LobbyAccountPresentation.Avatar(sample);
            parts.Avatar.texture=avatar==0?null:StarterAvatarPreview.Get(avatar);
            parts.Avatar.enabled=avatar>0;parts.AvatarUnknown.enabled=avatar==0;
        }

        private void Title(RectTransform page, string heading, string subheading)
        {
            var ornament = HokmOrnament.Rosette;
            float margin = ornament != null ? .16f : .05f;
            Label(Place(page, "Heading", margin, .85f, 1f - margin, .98f), heading, Brass, 72, FontStyle.Bold);
            Label(Place(page, "Subheading", .05f, .79f, .95f, .85f), subheading, Paper, 32);
            if (ornament == null) return;
            AddRosette(Place(page, "Left title ornament", .055f, .88f, .135f, .95f), ornament);
            AddRosette(Place(page, "Right title ornament", .865f, .88f, .945f, .95f), ornament);
        }

        private static void AddRosette(RectTransform boundary, Texture2D texture)
        {
            var node = Place(boundary, "Tilework medallion", 0, 0, 1, 1);
            var image = node.gameObject.AddComponent<RawImage>();
            image.texture = texture;
            image.color = Brass;
            image.raycastTarget = false;
            var fit = node.gameObject.AddComponent<AspectRatioFitter>();
            fit.aspectMode = AspectRatioFitter.AspectMode.FitInParent;
            fit.aspectRatio = 1f;
        }

        private void ApplySafeArea()
        {
            if (_safe == null) return;
            int width = Screen.width, height = Screen.height;
            Rect area = Screen.safeArea;
            if (!_safeAreaState.Refresh(width, height, area.x, area.y, area.width, area.height,
                out var bounds, out bool visible, Screen.dpi)) return;
            ResetInlineRoute();
            if (visible)
            {
                _safe.anchorMin = new Vector2(bounds.Left / width, bounds.Bottom / height);
                _safe.anchorMax = new Vector2(bounds.Right / width, bounds.Top / height);
            }
            if (_safe.gameObject.activeSelf != visible) _safe.gameObject.SetActive(visible);
        }

        private Button Card(RectTransform parent, string title, string detail, float x0, float y0, float x1, float y1, Action action,
            string preferredLogical=null,bool literal=false)
        {
            var tile = _buildingPersian ? Place(parent, title, 1f - x1, y0, 1f - x0, y1)
                : Place(parent, title, x0, y0, x1, y1);
            var image = Paint(tile, Panel);
            image.raycastTarget = action != null;
            Button button = null;
            if (action != null)
            {
                button = tile.gameObject.AddComponent<Button>();
                button.targetGraphic = image;
                var colors = button.colors;
                colors.highlightedColor = new Color32(205, 244, 241, 255);
                colors.selectedColor = colors.highlightedColor;
                colors.pressedColor = new Color32(160, 213, 209, 255);
                button.colors = colors;
                button.onClick.AddListener(() => action());
            }

            if (detail == null)
                Label(Place(tile, "Action text", .05f, .1f, .95f, .9f), title, Paper, 32, FontStyle.Bold,preferredLogical,literal);
            else
            {
                var accent = _buildingPersian ? Place(tile, "Accent", .77f, .82f, .93f, .85f)
                    : Place(tile, "Accent", .07f, .82f, .23f, .85f);
                Paint(accent, action == null ? Muted : Brass);
                Label(Place(tile, "Title", .07f, .34f, .93f, .77f), title, Paper, 40, FontStyle.Bold);
                Label(Place(tile, "Detail", .06f, .1f, .94f, .32f), detail, Muted, 23);
            }
            return button;
        }

        private void Label(RectTransform node, string value, Color tint, int size, FontStyle style = FontStyle.Normal,string preferredLogical=null,bool literal=false)
        {
            RectInt crop = default;
            Texture2D atlas = null;
            if (LobbyPresentationPolicy.CanUseUiLabelAtlas(_buildingPersian,literal))
            {
                if (_faRects.TryGetValue(value, out crop)) atlas = _faAtlas;
                else if (_metricFaRects.TryGetValue(value, out crop)) atlas = _metricFaAtlas;
                else if (_profileFaRects.TryGetValue(value, out crop)) atlas = _profileFaAtlas;
                else if (_luckyFaRects.TryGetValue(value, out crop)) atlas = _luckyFaAtlas;
                else if (_luckyDetailFaRects.TryGetValue(value, out crop)) atlas = _luckyDetailFaAtlas;
                else if (_rankedFaRects.TryGetValue(value, out crop)) atlas = _rankedFaAtlas;
                else if (_crownMotionFaRects.TryGetValue(value, out crop)) atlas = _crownMotionFaAtlas;
                else if (_royalAccountFaRects.TryGetValue(value,out crop)) atlas=_royalAccountFaAtlas;
                else if (_socialFaRects.TryGetValue(value,out crop)) atlas=_socialFaAtlas;
#if UNITY_EDITOR
                else if (_royalFaRects.TryGetValue(value, out crop)) atlas = _royalFaAtlas;
#endif
            }
            if (atlas != null)
            {
                var label = Place(node, "Shaped Persian label", 0, 0, 1, 1);
                var graphic = label.gameObject.AddComponent<RawImage>();
                graphic.texture = atlas;
                graphic.uvRect = new Rect((float)crop.x / atlas.width, (float)crop.y / atlas.height,
                    (float)crop.width / atlas.width, (float)crop.height / atlas.height);
                graphic.color = tint;
                graphic.raycastTarget = false;
                var fit = label.gameObject.AddComponent<AspectRatioFitter>();
                fit.aspectMode = AspectRatioFitter.AspectMode.FitInParent;
                fit.aspectRatio = (float)crop.width / crop.height;
                return;
            }
            var text = node.gameObject.AddComponent<BoundedPersianText>();
            text.fontStyle = style;
            LegacyPersianFont.Assign(text,_font,style,preferredLogical??value,preferredLogical!=null?value:null);
            text.color = tint;
            text.alignment = TextAnchor.MiddleCenter;
            text.resizeTextForBestFit = true;
            text.resizeTextMinSize = 10;
            text.resizeTextMaxSize = size;
            text.raycastTarget = false;
        }

        private static Image Paint(RectTransform node, Color tint)
        {
            var image = node.gameObject.AddComponent<Image>();
            image.color = tint;
            image.raycastTarget = false;
            return image;
        }

        private static RectTransform Place(RectTransform parent, string name, float x0, float y0, float x1, float y1)
        {
            var node = new GameObject(name, typeof(RectTransform));
            var rect = (RectTransform)node.transform;
            rect.SetParent(parent, false);
            rect.anchorMin = new Vector2(x0, y0);
            rect.anchorMax = new Vector2(x1, y1);
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;
            return rect;
        }
    }
}


