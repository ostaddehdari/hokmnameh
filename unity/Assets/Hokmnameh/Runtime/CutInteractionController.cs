using System;
using UnityEngine;

namespace Hokmnameh.Unity
{
    // The local draft is never authoritative. Only the server/host advances past the cut.
    internal sealed class CutInteractionController
    {
        private string _scope;
        private int _draft = 26, _dragControl;

        public void Reset()
        {
            CancelDrag();
            _scope = null;
            _draft = 26;
        }

        // Call from OnGUI whenever the cut screen disappears or loses its authority.
        public void CancelDrag()
        {
            if (_dragControl != 0 && GUIUtility.hotControl == _dragControl)
                GUIUtility.hotControl = 0;
            _dragControl = 0;
        }

        public void Draw(string scope, bool canEdit, bool localCutter, GUIStyle text, Action<int> send,
            string waitingText = "Waiting for the authorized seat to cut.")
        {
            if (!string.Equals(scope, _scope, StringComparison.Ordinal))
            {
                CancelDrag();
                _scope = scope;
                _draft = 26;
            }

            var deck = GUILayoutUtility.GetRect(0f, 104f, GUILayout.ExpandWidth(true));
            bool canDrag = canEdit && localCutter && GUI.enabled;
            var stack = CardDeckView.GetStack(deck);
            var grip = GUIUtility.GetControlID(FocusType.Passive, deck);
            if (canDrag) HandleDrag(grip, stack);
            else CancelDrag();
            CardDeckView.Draw(stack, canEdit && localCutter ? _draft : (int?)null);
            if (!canEdit || !localCutter)
            {
                GUILayout.Label(localCutter ? "Waiting for an updated table state." : waitingText,
                    text, GUILayout.MinHeight(32));
                return;
            }

            GUILayout.Label("Drag across the deck or use the slider, then confirm.", text, GUILayout.MinHeight(28));
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("−", GUILayout.Width(54), GUILayout.Height(44))) _draft = Mathf.Max(1, _draft - 1);
            _draft = Mathf.Clamp(Mathf.RoundToInt(GUILayout.HorizontalSlider(_draft, 1, 51,
                GUILayout.Height(44), GUILayout.ExpandWidth(true))), 1, 51);
            if (GUILayout.Button("+", GUILayout.Width(54), GUILayout.Height(44))) _draft = Mathf.Min(51, _draft + 1);
            GUILayout.EndHorizontal();
            if (GUILayout.Button("Send cut at " + _draft, GUILayout.Height(48)))
            {
                CancelDrag();
                send(_draft);
            }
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
            float fraction = Mathf.InverseLerp(stack.x + 11f, stack.xMax - 11f, x);
            _draft = Mathf.Clamp(Mathf.RoundToInt(Mathf.Lerp(1f, 51f, fraction)), 1, 51);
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

        public static void Draw(Rect stack, int? draft)
        {
            if (Event.current.type != EventType.Repaint || stack.width < 40f) return;
            var previous = GUI.color;
            Fill(new Rect(stack.x + 5, stack.y + 9, stack.width, stack.height), new Color32(14, 29, 34, 255));
            Fill(new Rect(stack.x + 3, stack.y + 5, stack.width, stack.height), new Color32(20, 45, 50, 255));
            Fill(stack, new Color32(231, 189, 112, 255));
            Fill(new Rect(stack.x + 2, stack.y + 2, stack.width - 4, stack.height - 4), new Color32(28, 68, 61, 255));
            Fill(new Rect(stack.x + 9, stack.center.y - 1, stack.width - 18, 2), new Color32(146, 174, 151, 255));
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
