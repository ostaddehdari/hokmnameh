using System;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace Hokmnameh.Unity
{
    // Presentation only; Launcher owns routes, sessions and game authority.
    public sealed class PlayerLobbyView : MonoBehaviour
    {
        private RectTransform _safe, _home, _academy;
        private Font _font;
        private Rect _lastArea;
        private Vector2Int _lastScreen;
        private static readonly Color32 Ink = new Color32(12, 24, 27, 255);
        private static readonly Color32 Panel = new Color32(24, 50, 51, 255);
        private static readonly Color32 Brass = new Color32(241, 202, 126, 255);
        private static readonly Color32 Paper = new Color32(248, 242, 226, 255);
        private static readonly Color32 Muted = new Color32(179, 201, 202, 255);

        public static PlayerLobbyView Create(Transform parent, Action<int> practice, Action onlinePractice,
            Action freePlay, Action tools)
        {
            var font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            if (font == null) return null;
            var go = new GameObject("Hokmnameh Lobby", typeof(RectTransform), typeof(Canvas),
                typeof(CanvasScaler), typeof(GraphicRaycaster));
            go.transform.SetParent(parent, false);
            var view = go.AddComponent<PlayerLobbyView>();
            view._font = font;
            view.Build(practice, onlinePractice, freePlay, tools);
            return view;
        }

        public void SetVisible(bool visible)
        {
            if (gameObject.activeSelf != visible) gameObject.SetActive(visible);
            if (visible) ApplySafeArea();
        }

        public void OpenHome()
        {
            _home.gameObject.SetActive(true);
            _academy.gameObject.SetActive(false);
        }

        private void Build(Action<int> practice, Action onlinePractice, Action freePlay, Action tools)
        {
            var canvas = GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            var scaler = GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(640, 960);
            scaler.matchWidthOrHeight = .5f;

            if (FindFirstObjectByType<EventSystem>(FindObjectsInactive.Include) == null)
            {
                var events = new GameObject("Hokmnameh Event System", typeof(EventSystem), typeof(StandaloneInputModule));
                events.transform.SetParent(transform.parent, false);
            }

            var root = (RectTransform)transform;
            Paint(Place(root, "Backdrop", 0, 0, 1, 1), Ink);
            _safe = Place(root, "Safe area", 0, 0, 1, 1);
            _home = Place(_safe, "Home", 0, 0, 1, 1);
            _academy = Place(_safe, "Academy", 0, 0, 1, 1);
            Title(_home, "HOKMNAMEH", "CHOOSE A TABLE");
            Card(_home, "Academy", "PRACTICE WITH BOTS", .05f, .47f, .48f, .71f, () =>
            {
                _home.gameObject.SetActive(false);
                _academy.gameObject.SetActive(true);
            });
            Card(_home, "Free Play", "CASUAL ONLINE", .52f, .47f, .95f, .71f, freePlay);
            Card(_home, "Ranked", "NOT OPEN YET", .05f, .19f, .48f, .43f, null);
            Card(_home, "Sponsored", "NOT OPEN YET", .52f, .19f, .95f, .43f, null);
            Card(_home, "Local play & options", null, .05f, .035f, .95f, .15f, tools);
            Label(Place(_home, "Access", .06f, .72f, .94f, .78f), "No coin entry fee", Muted, 25);

            Title(_academy, "ACADEMY", "PLAY AT YOUR PACE");
            Card(_academy, "Beginner", "OFFLINE", .05f, .47f, .48f, .71f, () => practice(0));
            Card(_academy, "Intermediate", "OFFLINE", .52f, .47f, .95f, .71f, () => practice(1));
            Card(_academy, "Hard", "OFFLINE", .05f, .19f, .48f, .43f, () => practice(2));
            Card(_academy, "Online practice", "ACADEMY PROGRESS", .52f, .19f, .95f, .43f, onlinePractice);
            Card(_academy, "Back to tables", null, .05f, .035f, .95f, .15f, OpenHome);
            OpenHome();
            ApplySafeArea();
        }

        private void Title(RectTransform page, string heading, string subheading)
        {
            Label(Place(page, "Heading", .05f, .85f, .95f, .98f), heading, Brass, 72, FontStyle.Bold);
            Label(Place(page, "Subheading", .05f, .79f, .95f, .85f), subheading, Paper, 32);
        }

        private void ApplySafeArea()
        {
            int width = Screen.width, height = Screen.height;
            if (width <= 0 || height <= 0) return;
            Rect area = Screen.safeArea;
            if (area.width <= 0 || area.height <= 0) return;
            var screen = new Vector2Int(width, height);
            if (area == _lastArea && screen == _lastScreen) return;
            _lastArea = area; _lastScreen = screen;
            _safe.anchorMin = new Vector2(Mathf.Clamp01(area.xMin / width), Mathf.Clamp01(area.yMin / height));
            _safe.anchorMax = new Vector2(Mathf.Clamp01(area.xMax / width), Mathf.Clamp01(area.yMax / height));
        }

        private void Card(RectTransform parent, string title, string detail, float x0, float y0, float x1, float y1, Action action)
        {
            var tile = Place(parent, title, x0, y0, x1, y1);
            var image = Paint(tile, Panel);
            image.raycastTarget = action != null;
            if (action != null)
            {
                var button = tile.gameObject.AddComponent<Button>();
                button.targetGraphic = image;
                var colors = button.colors;
                colors.highlightedColor = new Color32(205, 244, 241, 255);
                colors.selectedColor = colors.highlightedColor;
                colors.pressedColor = new Color32(160, 213, 209, 255);
                button.colors = colors;
                button.onClick.AddListener(() => action());
            }

            if (detail == null)
                Label(Place(tile, "Action text", .05f, .1f, .95f, .9f), title, Paper, 32, FontStyle.Bold);
            else
            {
                Paint(Place(tile, "Accent", .07f, .82f, .23f, .85f), action == null ? Muted : Brass);
                Label(Place(tile, "Title", .07f, .34f, .93f, .77f), title, Paper, 40, FontStyle.Bold);
                Label(Place(tile, "Detail", .06f, .1f, .94f, .32f), detail, Muted, 23);
            }
        }

        private void Label(RectTransform node, string value, Color tint, int size, FontStyle style = FontStyle.Normal)
        {
            var text = node.gameObject.AddComponent<Text>();
            text.font = _font;
            text.text = value;
            text.supportRichText = false;
            text.fontStyle = style;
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
