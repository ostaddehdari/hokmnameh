using System;
using UnityEngine;

namespace Hokmnameh.Unity
{
    // The local draft is never authoritative. Only the server/host advances past the cut.
    internal sealed class CutInteractionController
    {
        private string _scope;
        private int _draft = 26;

        public void Reset()
        {
            _scope = null;
            _draft = 26;
        }

        public void Draw(string scope, bool canEdit, bool localCutter, GUIStyle text, Action<int> send,
            string waitingText = "Waiting for the authorized seat to cut.")
        {
            if (!string.Equals(scope, _scope, StringComparison.Ordinal))
            {
                _scope = scope;
                _draft = 26;
            }

            var deck = GUILayoutUtility.GetRect(0f, 104f, GUILayout.ExpandWidth(true));
            CardDeckView.Draw(deck, canEdit ? _draft : (int?)null);
            if (!canEdit)
            {
                GUILayout.Label(localCutter ? "Waiting for an updated table state." : waitingText,
                    text, GUILayout.MinHeight(32));
                return;
            }

            GUILayout.Label("Drag to choose a cut, then confirm.", text, GUILayout.MinHeight(28));
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("−", GUILayout.Width(54), GUILayout.Height(44))) _draft = Mathf.Max(1, _draft - 1);
            _draft = Mathf.Clamp(Mathf.RoundToInt(GUILayout.HorizontalSlider(_draft, 1, 51,
                GUILayout.Height(44), GUILayout.ExpandWidth(true))), 1, 51);
            if (GUILayout.Button("+", GUILayout.Width(54), GUILayout.Height(44))) _draft = Mathf.Min(51, _draft + 1);
            GUILayout.EndHorizontal();
            if (GUILayout.Button("Send cut at " + _draft, GUILayout.Height(48))) send(_draft);
        }
    }

    // Public decoration: there are no rank, suit, seed or deck-order inputs.
    internal static class CardDeckView
    {
        public static void Draw(Rect area, int? draft)
        {
            if (Event.current.type != EventType.Repaint || area.width < 80) return;
            float width = Mathf.Min(area.width - 22f, 344f);
            var stack = new Rect(area.center.x - width * .5f, area.y + 13, width, 66);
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
