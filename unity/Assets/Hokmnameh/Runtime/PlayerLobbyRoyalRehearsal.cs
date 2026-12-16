#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.Accessibility;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace Hokmnameh.Unity
{
    public sealed partial class PlayerLobbyView
    {
        private enum RoyalPage { Gateway, Crown, Hall, Portrait, Result, Restoration, Claim, Showcase, Archive, Puzzle, PuzzleResult }
        private enum RoyalClaim { Available, Pending, Claimed }

        private const int RoyalPieceCount = 3;
        private static readonly string[] RoyalCollections =
            { "The Broken Crown", "Sea portrait", "Desert portrait", "Forest portrait" };
        private static readonly string[] RoyalSymbols = { "Root", "Wave", "Wind" };
        private static readonly int[] RoyalSampleAnswer = { 1, 0, 2 };

        private readonly int[] _royalOwned = new int[4];
        private readonly RoyalClaim[] _royalClaims = new RoyalClaim[4];
        private readonly List<int> _royalAnswer = new List<int>(3);
        private readonly List<Button> _royalButtons = new List<Button>();
        private readonly Dictionary<string, RectInt> _royalFaRects = new Dictionary<string, RectInt>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _royalFaNames = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Vector3[] _royalCorners = new Vector3[4];
        private RectTransform _royalRoot, _royalPuzzleDrop;
        private RectTransform[] _royalRestoration;
        private AccessibilityHierarchy _royalAccessibility;
        private Texture2D _royalFaAtlas;
        private Button _royalFirst, _royalEntry, _royalEntryFa;
        private RoyalPage _royalPage;
        private int _royalFocus, _royalPortrait, _royalResult, _royalClaiming;
        private bool _royalShowcase, _royalPreviousSeason, _royalClue, _royalSolved;
        private double _royalRestorationStart, _royalClaimDue;

        private Button RoyalEditorEntry(RectTransform pane, bool persian)
        {
            if (_royalFaAtlas == null)
            {
                _royalFaAtlas = Resources.Load<Texture2D>("Hokmnameh/RoyalRehearsalFa");
                if (!TryReadLabels(_royalFaAtlas, Resources.Load<TextAsset>("Hokmnameh/RoyalRehearsalFaRects"),
                    _royalFaRects)) _royalFaRects.Clear();
            }
            if (_royalFaNames.Count == 0)
            {
                var translations = Resources.Load<TextAsset>("Hokmnameh/RoyalRehearsalFaLabels");
                if (translations != null)
                {
                    foreach (string row in translations.text.Split(new[] { '\r', '\n' },
                        StringSplitOptions.RemoveEmptyEntries))
                    {
                        int delimiter = row.IndexOf('|');
                        if (delimiter > 0) _royalFaNames[row.Substring(0, delimiter)] = row.Substring(delimiter + 1);
                    }
                }
            }
            var entry = Card(pane, "Editor rehearsal", null, .08f, .17f, .92f, .27f, OpenRoyalRehearsal);
            if (persian) _royalEntryFa = entry;
            else _royalEntry = entry;
            return entry;
        }

        private void OpenRoyalRehearsal()
        {
            if (_overlay != LobbyOverlay.Legacy) return;
            Array.Clear(_royalOwned, 0, _royalOwned.Length);
            Array.Clear(_royalClaims, 0, _royalClaims.Length);
            _royalOwned[0] = 2;
            _royalOwned[1] = 1;
            _royalAnswer.Clear();
            _royalFocus = _royalResult = _royalClaiming = -1;
            _royalShowcase = _royalPreviousSeason = _royalClue = _royalSolved = false;
            _royalClaimDue = -1;
            _overlay = LobbyOverlay.RoyalRehearsal;
            ShowPage();
            ShowRoyalPage(RoyalPage.Gateway);
        }

        private void ClearRoyalRehearsal()
        {
            if (_royalRoot == null) return;
            RemoveRoyalScreen();
            _royalClaimDue = -1;
            _royalAccessibility = null;
        }

        private void RemoveRoyalScreen()
        {
            if (_royalAccessibility != null && AssistiveSupport.activeHierarchy == _royalAccessibility)
                AssistiveSupport.activeHierarchy = null;
            if (_royalRoot != null)
            {
                _royalRoot.gameObject.SetActive(false);
                Destroy(_royalRoot.gameObject);
            }
            _royalRoot = _royalPuzzleDrop = null;
            _royalRestoration = null;
            _royalFirst = null;
            _royalButtons.Clear();
        }

        private void OnDisable()
        {
            if (_overlay == LobbyOverlay.RoyalRehearsal) CloseDashboard(false);
        }

        private void RoyalBack()
        {
            switch (_royalPage)
            {
                case RoyalPage.Gateway:
                    _overlay = LobbyOverlay.Legacy;
                    ShowPage();
                    Focus(_persian ? _royalEntryFa : _royalEntry);
                    break;
                case RoyalPage.Portrait:
                case RoyalPage.Puzzle:
                    ShowRoyalPage(RoyalPage.Hall);
                    break;
                case RoyalPage.PuzzleResult:
                    _royalAnswer.Clear();
                    ShowRoyalPage(_royalSolved ? RoyalPage.Hall : RoyalPage.Puzzle);
                    break;
                case RoyalPage.Restoration:
                case RoyalPage.Claim:
                    ShowRoyalPage(_royalResult == 0 ? RoyalPage.Crown : RoyalPage.Portrait);
                    break;
                default:
                    ShowRoyalPage(RoyalPage.Gateway);
                    break;
            }
        }

        private bool RoyalComplete(int slot) => _royalOwned[slot] == RoyalPieceCount;
        private bool RoyalAvailable(int slot) => slot != 3 || RoyalComplete(0);
        private bool RoyalPuzzleAvailable => RoyalComplete(0) && RoyalComplete(1) && RoyalComplete(2) && RoyalComplete(3);
        private static bool RoyalReducedMotion => PlayerPrefs.GetInt("Hokmnameh.DealMotion", 2) == 0;

        private void ShowRoyalPage(RoyalPage page)
        {
            RemoveRoyalScreen();
            _royalPage = page;
            var savedLanguage = _buildingPersian;
            _royalAccessibility = new AccessibilityHierarchy();
            try
            {
                _royalRoot = OverlayFrame("Royal Legacy rehearsal", _persian, out var panel);
                string title = page switch
                {
                    RoyalPage.Crown => RoyalCollections[0],
                    RoyalPage.Hall => "Hall of Forgotten Kings",
                    RoyalPage.Portrait => RoyalCollections[_royalPortrait],
                    RoyalPage.Result => "Sample match result",
                    RoyalPage.Restoration => "Restoration",
                    RoyalPage.Claim => "Cosmetic claim",
                    RoyalPage.Showcase => "Showcase",
                    RoyalPage.Archive => "Season archive",
                    RoyalPage.Puzzle => "Secret room",
                    RoyalPage.PuzzleResult => "Puzzle result",
                    _ => "Royal Legacy"
                };
                RoyalLabel(panel, title, .875f, .975f, Brass, true);
                RoyalLabel(panel, "Editor rehearsal · sample records only", .805f, .875f, Muted);

                switch (page)
                {
                    case RoyalPage.Gateway: BuildRoyalGateway(panel); break;
                    case RoyalPage.Crown: BuildRoyalCollection(panel, 0); break;
                    case RoyalPage.Hall: BuildRoyalHall(panel); break;
                    case RoyalPage.Portrait: BuildRoyalCollection(panel, _royalPortrait); break;
                    case RoyalPage.Result: BuildRoyalResult(panel); break;
                    case RoyalPage.Restoration: BuildRoyalRestoration(panel); break;
                    case RoyalPage.Claim: BuildRoyalClaim(panel); break;
                    case RoyalPage.Showcase: BuildRoyalShowcase(panel); break;
                    case RoyalPage.Archive: BuildRoyalArchive(panel); break;
                    case RoyalPage.Puzzle: BuildRoyalPuzzle(panel); break;
                    case RoyalPage.PuzzleResult: BuildRoyalPuzzleResult(panel); break;
                }
                RoyalAction(panel, page == RoyalPage.Gateway ? "Back to story preview" : "Back", .026f, .104f, RoyalBack);
                LinkVertical(_royalButtons.ToArray());
                _royalRoot.gameObject.SetActive(true);
                _royalFirst = _royalButtons[0];
                Focus(_royalFirst);
                ActivateRoyalAccessibility();
            }
            finally { _buildingPersian = savedLanguage; }
        }

        private void BuildRoyalGateway(RectTransform panel)
        {
            RoyalAction(panel, RoyalCollections[0], .665f, .779f, () => ShowRoyalPage(RoyalPage.Crown),
                RoyalProgress(0));
            RoyalAction(panel, "Hall of Forgotten Kings", .535f, .649f, () => ShowRoyalPage(RoyalPage.Hall));
            RoyalAction(panel, "Showcase", .405f, .519f, () => ShowRoyalPage(RoyalPage.Showcase));
            RoyalAction(panel, "Season archive", .275f, .389f, () => ShowRoyalPage(RoyalPage.Archive));
            if (_royalFocus >= 0)
            {
                RoyalLabel(panel, RoyalCollections[_royalFocus], .202f, .266f, Brass);
                RoyalAction(panel, "Record a sample win", .114f, .198f, RecordRoyalWin);
            }
            else RoyalLabel(panel, "Choose a collection to set your focus", .118f, .25f, Paper);
        }

        private void BuildRoyalHall(RectTransform panel)
        {
            for (int i = 1; i < RoyalCollections.Length; i++)
            {
                int slot = i;
                float top = .787f - (i - 1) * .135f;
                string status = RoyalComplete(slot) ? "Restored" : !RoyalAvailable(slot) ? "Locked" :
                    _royalOwned[slot] > 0 ? "In progress" : "Available";
                RoyalAction(panel, RoyalCollections[slot], top - .12f, top, () =>
                {
                    _royalPortrait = slot;
                    ShowRoyalPage(RoyalPage.Portrait);
                }, status);
            }
            RoyalAction(panel, "Secret room", .176f, .349f, () => ShowRoyalPage(RoyalPage.Puzzle),
                RoyalPuzzleAvailable ? "Available" : "Locked");
        }

        private void BuildRoyalCollection(RectTransform panel, int slot)
        {
            DrawRoyalPieces(panel, slot);
            RoyalLabel(panel, RoyalProgress(slot), .533f, .603f, Brass);
            RoyalLabel(panel, "Collection reward · cosmetic", .445f, .52f, Paper);
            if (!RoyalAvailable(slot))
            {
                RoyalLabel(panel, "Finish the sample Crown first", .306f, .422f, Muted);
                return;
            }

            if (RoyalComplete(slot))
            {
                RoyalAction(panel, "View cosmetic claim", .305f, .421f, () => OpenRoyalClaim(slot));
                if (slot != 0) RoyalLabel(panel, "Sample clue found in this portrait", .193f, .283f, Brass);
                return;
            }

            if (_royalFocus != slot)
                RoyalAction(panel, "Set as focus", .305f, .421f, () =>
                {
                    _royalFocus = slot;
                    ShowRoyalPage(_royalPage);
                });
            else
            {
                RoyalLabel(panel, "Current focus", .348f, .42f, Brass);
                RoyalAction(panel, "Record a sample win", .203f, .339f, RecordRoyalWin);
            }
        }

        private void DrawRoyalPieces(RectTransform panel, int slot)
        {
            for (int i = 0; i < RoyalPieceCount; i++)
            {
                float left = .2f + (_persian ? RoyalPieceCount - 1 - i : i) * .207f;
                var tile = Place(panel, "Collection piece", left, .626f, left + .185f, .776f);
                Paint(tile, i < _royalOwned[slot] ? Brass : Ink);
                var center = Place(tile, "Piece inlay", .04f, .04f, .96f, .96f);
                Paint(center, i < _royalOwned[slot] ? Panel : Ink);
                if (i < _royalOwned[slot] && HokmOrnament.Rosette != null)
                    AddRosette(Place(center, "Piece emblem", .15f, .12f, .85f, .88f), HokmOrnament.Rosette);
            }
        }

        private void RecordRoyalWin()
        {
            if (_royalFocus < 0 || !RoyalAvailable(_royalFocus) || RoyalComplete(_royalFocus)) return;
            _royalResult = _royalFocus;
            _royalOwned[_royalResult]++;
            if (RoyalComplete(_royalResult)) _royalFocus = -1;
            if (_royalResult > 0) _royalPortrait = _royalResult;
            ShowRoyalPage(RoyalPage.Result);
        }

        private void BuildRoyalResult(RectTransform panel)
        {
            RoyalLabel(panel, RoyalCollections[_royalResult], .643f, .767f, Brass);
            RoyalLabel(panel, "One sample piece recorded", .541f, .636f, Paper);
            RoyalLabel(panel, RoyalProgress(_royalResult), .445f, .535f, Brass);
            if (RoyalComplete(_royalResult))
                RoyalAction(panel, "View restoration", .286f, .413f, () => ShowRoyalPage(RoyalPage.Restoration));
            RoyalAction(panel, "Continue to collection", .136f, .262f, () =>
                ShowRoyalPage(_royalResult == 0 ? RoyalPage.Crown : RoyalPage.Portrait));
        }

        private void BuildRoyalRestoration(RectTransform panel)
        {
            var art = Place(panel, "Reconstruction area", .09f, .42f, .91f, .739f);
            Paint(art, Ink);
            _royalRestoration = new RectTransform[RoyalPieceCount];
            for (int i = 0; i < RoyalPieceCount; i++)
            {
                var fragment = Place(art, "Restoration piece", 0f, .2f, .18f, .8f);
                Paint(fragment, Brass);
                var center = Place(fragment, "Fragment inlay", .08f, .04f, .92f, .96f);
                Paint(center, Panel);
                if (HokmOrnament.Rosette != null)
                    AddRosette(Place(center, "Restored emblem", .15f, .15f, .85f, .85f), HokmOrnament.Rosette);
                _royalRestoration[i] = fragment;
            }
            _royalRestorationStart = Time.unscaledTimeAsDouble;
            DrawRoyalRestoration(RoyalReducedMotion ? 1f : 0f);
            RoyalAction(panel, "Skip to claim", .206f, .363f, () => OpenRoyalClaim(_royalResult));
        }

        private void DrawRoyalRestoration(float progress)
        {
            for (int i = 0; i < _royalRestoration.Length; i++)
            {
                float a = Mathf.Lerp(.11f + i * .30f, .235f + i * .178f, progress);
                var piece = _royalRestoration[i];
                piece.anchorMin = new Vector2(a, .18f);
                piece.anchorMax = new Vector2(a + .173f, .82f);
                piece.localRotation = Quaternion.Euler(0, 0, (i - 1f) * 22f * (1f - progress));
            }
        }

        private void OpenRoyalClaim(int slot)
        {
            if (!RoyalComplete(slot)) return;
            _royalResult = slot;
            if (slot > 0) _royalPortrait = slot;
            ShowRoyalPage(RoyalPage.Claim);
        }

        private void BuildRoyalClaim(RectTransform panel)
        {
            RoyalLabel(panel, RoyalCollections[_royalResult], .651f, .753f, Brass);
            RoyalLabel(panel, "Collection reward · cosmetic", .544f, .642f, Paper);
            var claim = _royalClaims[_royalResult];
            if (claim == RoyalClaim.Available)
                RoyalAction(panel, "Submit sample claim", .329f, .49f, () =>
                {
                    if (_royalClaiming >= 0 || _royalClaims[_royalResult] != RoyalClaim.Available) return;
                    _royalClaiming = _royalResult;
                    _royalClaims[_royalResult] = RoyalClaim.Pending;
                    _royalClaimDue = Time.unscaledTimeAsDouble + 1.15d;
                    ShowRoyalPage(RoyalPage.Claim);
                });
            else RoyalLabel(panel, claim == RoyalClaim.Pending ? "Sample claim pending" : "Sample claim received",
                .319f, .494f, Brass);
        }

        private void BuildRoyalShowcase(RectTransform panel)
        {
            int claimed = Array.IndexOf(_royalClaims, RoyalClaim.Claimed);
            if (claimed < 0)
            {
                RoyalLabel(panel, "Claim a completed collection to preview its artwork", .553f, .726f, Muted);
                return;
            }
            if (RoyalShowcasePresentation.TryPresent(_royalShowcase, RoyalCollections[claimed], "sample-royal-art",
                RoyalShowcasePresentation.ContentKind.Fiction, _persian, out var artwork))
            {
                RoyalLabel(panel, artwork.Title, .561f, .726f, Brass);
                RoyalLabel(panel, "Fiction", .435f, .536f, Paper);
            }
            else RoyalLabel(panel, "Showcase hidden", .493f, .683f, Muted);
            RoyalAction(panel, _royalShowcase ? "Hide showcase" : "Show sample artwork", .239f, .401f, () =>
            {
                _royalShowcase = !_royalShowcase;
                ShowRoyalPage(RoyalPage.Showcase);
            });
        }

        private void BuildRoyalArchive(RectTransform panel)
        {
            RoyalLabel(panel, "Read-only sample archive", .666f, .786f, Paper);
            RoyalAction(panel, _royalPreviousSeason ? "View latest sample season" : "View earlier sample season",
                .222f, .386f, () =>
                {
                    _royalPreviousSeason = !_royalPreviousSeason;
                    ShowRoyalPage(RoyalPage.Archive);
                });
            RoyalLabel(panel, _royalPreviousSeason ? "Earlier sample season" : "Latest sample season",
                .525f, .65f, Brass);
            RoyalLabel(panel, _royalPreviousSeason ? "Sea portrait · 1 / 3" : "The Broken Crown · 2 / 3",
                .404f, .509f, Paper);
        }

        private void BuildRoyalPuzzle(RectTransform panel)
        {
            if (!RoyalPuzzleAvailable)
            {
                RoyalLabel(panel, "Restore the Crown and all three portraits", .538f, .715f, Muted);
                return;
            }
            if (_royalSolved)
            {
                RoyalAction(panel, "View puzzle result", .40f, .60f, () => ShowRoyalPage(RoyalPage.PuzzleResult));
                return;
            }
            RoyalLabel(panel, "Choose symbols in order, or drag to the sequence", .699f, .787f, Paper);
            for (int i = 0; i < RoyalSymbols.Length; i++)
            {
                int symbol = i;
                var source = RoyalAction(panel, RoyalSymbols[symbol], .561f, .683f,
                    () => AddRoyalSymbol(symbol), null, .08f + i * .289f, .342f + i * .289f);
                source.gameObject.AddComponent<RoyalSymbolDrag>().Bind(_royalRoot, symbol,
                    position => _royalPuzzleDrop != null &&
                        RectTransformUtility.RectangleContainsScreenPoint(_royalPuzzleDrop, position, null),
                    AddRoyalSymbol);
            }
            _royalPuzzleDrop = Place(panel, "Puzzle sequence drop area", .08f, .439f, .92f, .548f);
            Paint(_royalPuzzleDrop, Ink);
            for (int i = 0; i < 3; i++)
            {
                int column = _persian ? 2 - i : i;
                var cell = Place(_royalPuzzleDrop, "Sequence slot", column / 3f, 0, (column + 1) / 3f, 1);
                string label = i < _royalAnswer.Count ? RoyalSymbols[_royalAnswer[i]] : "Empty";
                Label(cell, label, Paper, 25);
                RoyalAccessible(cell, label, AccessibilityRole.StaticText);
            }
            if (_royalAnswer.Count > 0)
                RoyalAction(panel, "Clear sequence", .33f, .43f, () =>
                {
                    _royalAnswer.Clear();
                    ShowRoyalPage(RoyalPage.Puzzle);
                }, null, .08f, .49f);
            RoyalAction(panel, _royalClue ? "Hide clue" : "Free clue", .33f, .43f, () =>
            {
                _royalClue = !_royalClue;
                ShowRoyalPage(RoyalPage.Puzzle);
            }, null, .52f, .92f);
            if (_royalClue) RoyalLabel(panel, "Sample clue · water comes before the roots", .246f, .321f, Brass);
            if (_royalAnswer.Count == 3)
                RoyalAction(panel, "Check sequence", .126f, .23f, () =>
                {
                    _royalSolved = _royalAnswer[0] == RoyalSampleAnswer[0] && _royalAnswer[1] == RoyalSampleAnswer[1] &&
                        _royalAnswer[2] == RoyalSampleAnswer[2];
                    ShowRoyalPage(RoyalPage.PuzzleResult);
                });
        }

        private void AddRoyalSymbol(int symbol)
        {
            if (_royalPage != RoyalPage.Puzzle || !RoyalPuzzleAvailable || _royalSolved ||
                _royalAnswer.Count >= 3 || _royalAnswer.Contains(symbol)) return;
            _royalAnswer.Add(symbol);
            ShowRoyalPage(RoyalPage.Puzzle);
        }

        private void BuildRoyalPuzzleResult(RectTransform panel)
        {
            RoyalLabel(panel, _royalSolved ? "Sample secret uncovered" : "Sequence did not match",
                .53f, .744f, Brass);
            RoyalLabel(panel, _royalSolved ? "The sample chapter is available" : "Try again without spending pieces or coins",
                .395f, .518f, Paper);
            RoyalAction(panel, _royalSolved ? "Return to Hall" : "Try again", .206f, .359f, RoyalBack);
        }

        private static string RoyalProgress(int slot, int[] owned) =>
            owned[slot].ToString(CultureInfo.InvariantCulture) + " / 3";
        private string RoyalProgress(int slot) => RoyalProgress(slot, _royalOwned);

        private Button RoyalAction(RectTransform panel, string title, float bottom, float top, Action callback,
            string detail = null, float left = .08f, float right = .92f)
        {
            var button = Card(panel, title, detail, left, bottom, right, top, callback);
            _royalButtons.Add(button);
            string label = detail == null ? RoyalSpoken(title) : RoyalSpoken(title) + ". " + RoyalSpoken(detail);
            RoyalAccessible((RectTransform)button.transform, label, AccessibilityRole.Button, callback, true);
            return button;
        }

        private void RoyalLabel(RectTransform panel, string label, float bottom, float top, Color color,
            bool heading = false)
        {
            var node = Place(panel, label, .075f, bottom, .925f, top);
            Label(node, label, color, heading ? 46 : 26, heading ? FontStyle.Bold : FontStyle.Normal);
            RoyalAccessible(node, label, heading ? AccessibilityRole.Header : AccessibilityRole.StaticText);
        }

        private string RoyalSpoken(string label) => _persian && _royalFaNames.TryGetValue(label, out string translated)
            ? translated : label;

        private void RoyalAccessible(RectTransform control, string label, AccessibilityRole role,
            Action action = null, bool alreadyLocalized = false)
        {
            var node = _royalAccessibility.AddNode(alreadyLocalized ? label : RoyalSpoken(label), null);
            node.role = role;
            node.frameGetter = () =>
            {
                if (control == null || !control.gameObject.activeInHierarchy) return Rect.zero;
                control.GetWorldCorners(_royalCorners);
                Vector2 min = RectTransformUtility.WorldToScreenPoint(null, _royalCorners[0]);
                Vector2 max = RectTransformUtility.WorldToScreenPoint(null, _royalCorners[2]);
                return Rect.MinMaxRect(min.x, Screen.height - max.y, max.x, Screen.height - min.y);
            };
            if (action != null) node.selected += () =>
            {
                if (_overlay != LobbyOverlay.RoyalRehearsal || control == null || !control.gameObject.activeInHierarchy)
                    return false;
                action();
                return true;
            };
        }

        private void ActivateRoyalAccessibility()
        {
            if (_royalAccessibility != null && AssistiveSupport.isScreenReaderEnabled &&
                AssistiveSupport.activeHierarchy != _royalAccessibility)
                AssistiveSupport.activeHierarchy = _royalAccessibility;
        }

        private void UpdateRoyalRehearsal()
        {
            if (_overlay != LobbyOverlay.RoyalRehearsal) return;
            ActivateRoyalAccessibility();
            double now = Time.unscaledTimeAsDouble;
            if (_royalRestoration != null && _royalRestorationStart >= 0)
            {
                float fraction = RoyalReducedMotion ? 1f : Mathf.Clamp01((float)((now - _royalRestorationStart) / .86));
                DrawRoyalRestoration(Mathf.SmoothStep(0f, 1f, fraction));
                if (fraction >= 1f) _royalRestorationStart = -1;
            }
            if (_royalClaiming >= 0 && _royalClaimDue >= 0 && now >= _royalClaimDue)
            {
                int slot = _royalClaiming;
                _royalClaims[slot] = RoyalClaim.Claimed;
                _royalClaiming = -1;
                _royalClaimDue = -1;
                if ((_royalPage == RoyalPage.Claim && _royalResult == slot) || _royalPage == RoyalPage.Showcase)
                    ShowRoyalPage(_royalPage);
            }
        }
    }

    internal sealed class RoyalSymbolDrag : MonoBehaviour, IBeginDragHandler, IDragHandler, IEndDragHandler
    {
        private int _symbol;
        private RectTransform _root;
        private RectTransform _ghost;
        private Func<Vector2, bool> _inSequence;
        private Action<int> _addSymbol;

        internal void Bind(RectTransform root, int symbol, Func<Vector2, bool> inSequence, Action<int> addSymbol)
        {
            _root = root;
            _symbol = symbol;
            _inSequence = inSequence;
            _addSymbol = addSymbol;
        }

        public void OnBeginDrag(PointerEventData eventData)
        {
            var source = (RectTransform)transform;
            var ghost = Instantiate(gameObject, _root);
            ghost.GetComponent<RoyalSymbolDrag>().enabled = false;
            ghost.GetComponent<Button>().enabled = false;
            var group = ghost.AddComponent<CanvasGroup>();
            group.blocksRaycasts = false;
            group.alpha = .8f;
            _ghost = (RectTransform)ghost.transform;
            _ghost.anchorMin = _ghost.anchorMax = new Vector2(.5f, .5f);
            _ghost.sizeDelta = source.rect.size;
            OnDrag(eventData);
        }

        public void OnDrag(PointerEventData eventData)
        {
            if (_ghost != null && RectTransformUtility.ScreenPointToLocalPointInRectangle(_root,
                eventData.position, eventData.pressEventCamera, out Vector2 position))
                _ghost.anchoredPosition = position;
        }

        public void OnEndDrag(PointerEventData eventData)
        {
            if (_ghost == null) return;
            Destroy(_ghost.gameObject);
            _ghost = null;
            if (_inSequence(eventData.position)) _addSymbol(_symbol);
        }
    }
}
#endif
