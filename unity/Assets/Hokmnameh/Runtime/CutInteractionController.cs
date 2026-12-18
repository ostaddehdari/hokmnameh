using System;
using UnityEngine;

namespace Hokmnameh.Unity
{
    // The local draft is never authoritative. Only the server/host advances past the cut.
    internal sealed class CutInteractionController
    {
        private readonly MatchStatusFa _cutFa = new MatchStatusFa("CutFa", 3f);
        private string _scope;
        private int _draft = CutDraftPolicy.Initial, _dragControl;

        public void Reset()
        {
            CancelDrag();
            _scope = null;
            _draft = CutDraftPolicy.Initial;
        }

        // Call from OnGUI whenever the cut screen disappears or loses its authority.
        public void CancelDrag()
        {
            if (_dragControl != 0 && GUIUtility.hotControl == _dragControl)
                GUIUtility.hotControl = 0;
            _dragControl = 0;
        }

        public void Draw(string scope, bool canEdit, bool localCutter, GUIStyle text, Action<int> send, CardBackPalette back,
            bool persian)
        {
            if (!string.Equals(scope, _scope, StringComparison.Ordinal))
            {
                CancelDrag();
                _scope = scope;
                _draft = CutDraftPolicy.Initial;
            }

            var deck = GUILayoutUtility.GetRect(0f, 104f, GUILayout.ExpandWidth(true));
            bool canDrag = CutDraftPolicy.CanEdit(scope,canEdit,localCutter,GUI.enabled);
            var stack = CardDeckView.GetStack(deck);
            var grip = GUIUtility.GetControlID(FocusType.Passive, deck);
            if (canDrag) HandleDrag(grip, stack);
            else CancelDrag();
            CardDeckView.Draw(stack, canDrag ? _draft : (int?)null, back);
            if (!canDrag)
            {
                Line(persian, localCutter ? "wait-state" : "wait-cutter",
                    localCutter ? "Waiting for an updated table state." : "Waiting for the authorized seat to cut.", text, 32);
                return;
            }

            Line(persian, "cut-help", "Drag across the deck or use the slider, then confirm.", text, 32);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("−", GUILayout.Width(54), GUILayout.Height(44))) _draft = Mathf.Max(1, _draft - 1);
            _draft = Mathf.Clamp(Mathf.RoundToInt(GUILayout.HorizontalSlider(_draft, 1, 51,
                GUILayout.Height(44), GUILayout.ExpandWidth(true))), 1, 51);
            if (GUILayout.Button("+", GUILayout.Width(54), GUILayout.Height(44))) _draft = Mathf.Min(51, _draft + 1);
            GUILayout.EndHorizontal();
            if (ConfirmCut(persian, text) && CutDraftPolicy.MaySend(scope,canEdit,localCutter,GUI.enabled,_draft))
            {
                CancelDrag();
                send(_draft);
            }
        }

        private bool ConfirmCut(bool persian, GUIStyle text)
        {
            string digits = _draft.ToString(System.Globalization.CultureInfo.InvariantCulture);
            bool localized = persian && _cutFa.HasLabel("cut-confirm");
            var parts = localized ? new string[digits.Length + 1] : null;
            if (localized)
            {
                parts[0] = "cut-confirm";
                for (int i = 0; i < digits.Length; i++)
                {
                    parts[i + 1] = "d" + digits[digits.Length - 1 - i];
                    localized &= _cutFa.HasLabel(parts[i + 1]);
                }
            }
            bool clicked = GUILayout.Button(localized ? "" : "Send cut at " + digits, GUILayout.Height(48));
            if (localized && Event.current.type == EventType.Repaint)
                _cutFa.TryDraw(GUILayoutUtility.GetLastRect(), text.normal.textColor, parts);
            return clicked;
        }

        private void Line(bool persian, string key, string english, GUIStyle text, int height)
        {
            var area = GUILayoutUtility.GetRect(0f, height, GUILayout.ExpandWidth(true));
            if (Event.current.type == EventType.Repaint &&
                !(persian && _cutFa.TryDraw(area, text.normal.textColor, key)))
                GUI.Label(area, english, text);
        }

        private void HandleDrag(int grip, Rect stack)
        {
            if (_dragControl != 0 && (_dragControl != grip || GUIUtility.hotControl != grip))
                CancelDrag();
            var e = Event.current;
            if (e.rawType == EventType.MouseLeaveWindow || e.type == EventType.Ignore)
            {
                CancelDrag();
                return;
            }
            switch (e.GetTypeForControl(grip))
            {
                case EventType.MouseDown:
                    if (e.button != 0 || GUIUtility.hotControl != 0 || stack.width < 40f ||
                        !stack.Contains(e.mousePosition)) break;
                    _dragControl = grip;
                    GUIUtility.hotControl = grip;
                    SetDraft(stack, e.mousePosition.x);
                    e.Use();
                    break;
                case EventType.MouseDrag:
                    if (_dragControl != grip || GUIUtility.hotControl != grip) break;
                    SetDraft(stack, e.mousePosition.x);
                    e.Use();
                    break;
                case EventType.MouseUp:
                    if (_dragControl != grip || GUIUtility.hotControl != grip || e.button != 0) break;
                    SetDraft(stack, e.mousePosition.x);
                    CancelDrag();
                    e.Use();
                    break;
            }
        }

        private void SetDraft(Rect stack, float x)
        {
            if (stack.width < 40f) return;
            _draft = CutDraftPolicy.FromGrip(stack.x+11f,stack.xMax-11f,x,_draft);
        }
    }

    // Public decoration: there are no rank, suit, seed or deck-order inputs.
    internal static class CardDeckView
    {
        public static Rect GetStack(Rect area)
        {
            float width = Mathf.Max(0f, Mathf.Min(area.width - 22f, 344f));
            return new Rect(area.center.x - width * .5f, area.y + 13, width, 66);
        }

        public static void Draw(Rect stack, int? draft, CardBackPalette back)
        {
            if (Event.current.type != EventType.Repaint || stack.width < 40f) return;
            var previous = GUI.color;
            Fill(new Rect(stack.x + 5, stack.y + 9, stack.width, stack.height), new Color32(14, 29, 34, 255));
            Fill(new Rect(stack.x + 3, stack.y + 5, stack.width, stack.height), new Color32(20, 45, 50, 255));
            CardBackPainter.Draw(stack, back, wideDeck: true);
            if (draft.HasValue)
            {
                float x = Mathf.Lerp(stack.x + 11, stack.xMax - 11, Mathf.InverseLerp(1f, 51f, draft.Value));
                Fill(new Rect(x - 2, stack.y - 4, 4, stack.height + 8), new Color32(255, 215, 136, 255));
            }
            GUI.color = previous;
        }

        private static void Fill(Rect area, Color tint)
        {
            GUI.color = tint;
            GUI.DrawTexture(area, Texture2D.whiteTexture);
        }
    }
}
