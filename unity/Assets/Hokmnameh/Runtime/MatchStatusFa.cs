using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace Hokmnameh.Unity
{
    // Composes pre-shaped Persian words and number tokens from a bounded atlas.
    // The caller supplies the actual snapshot values; presentation never changes
    // their order/IDs or creates a result. Missing assets fall back as a whole line.
    internal sealed class MatchStatusFa
    {
        private readonly string _resourceName;
        private readonly float _gap;

        internal MatchStatusFa(string resourceName = "MatchStatusFa", float gap = 9f)
        {
            _resourceName = resourceName;
            _gap = gap;
        }

        internal bool HasLabel(string key)
        {
            if (!_loaded) Load();
            return _atlas != null && _labels.ContainsKey(key);
        }
        private readonly Dictionary<string, RectInt> _labels = new Dictionary<string, RectInt>(StringComparer.Ordinal);
        private readonly RectInt[] _scratch = new RectInt[16];
        private Texture2D _atlas;
        private bool _loaded;

        public static string Number(int value) => "n" + value.ToString(CultureInfo.InvariantCulture);

        public bool TryDraw(Rect area, Color tint, params string[] logicalParts) =>
            TryDrawAtLeast(area, tint, 0f, logicalParts);

        // An opt-in floor for badges that can switch to a more readable
        // layout, without affecting the existing atlas callers.
        public bool TryDrawAtLeast(Rect area, Color tint, float minimumScale, params string[] logicalParts)
        {
            if (Event.current.type != EventType.Repaint || area.width <= 8 || area.height <= 6 ||
                logicalParts.Length == 0 || logicalParts.Length > _scratch.Length) return false;
            if (!_loaded) Load();
            if (_atlas == null) return false;
            float width = _gap * (logicalParts.Length - 1), height = 0;
            for (int i = 0; i < logicalParts.Length; i++)
            {
                if (!_labels.TryGetValue(logicalParts[i], out var crop)) return false;
                _scratch[i] = crop;
                width += crop.width;
                height = Mathf.Max(height, crop.height);
            }
            float scale = Mathf.Min(area.height >= 48f ? .9f : .58f, Mathf.Min((area.width - 6f) / width, (area.height - 4f) / height));
            if (scale <= 0f || scale < minimumScale) return false;
            float right = area.center.x + width * scale / 2f;
            Color previous = GUI.color;
            GUI.color = tint;
            for (int i = 0; i < logicalParts.Length; i++)
            {
                var crop = _scratch[i];
                float w = crop.width * scale, h = crop.height * scale;
                var dest = new Rect(right - w, area.center.y - h / 2f, w, h);
                var uv = new Rect((float)crop.x / _atlas.width, (float)crop.y / _atlas.height,
                    (float)crop.width / _atlas.width, (float)crop.height / _atlas.height);
                GUI.DrawTextureWithTexCoords(dest, _atlas, uv);
                right -= w + _gap * scale;
            }
            GUI.color = previous;
            return true;
        }

        private void Load()
        {
            _loaded = true;
            _atlas = Resources.Load<Texture2D>("Hokmnameh/" + _resourceName);
            var list = Resources.Load<TextAsset>("Hokmnameh/" + _resourceName + "Rects");
            if (_atlas == null || list == null) return;
            foreach (var line in list.text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var f = line.Split('|');
                if (f.Length != 5 ||
                    !int.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out int x) ||
                    !int.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out int y) ||
                    !int.TryParse(f[3], NumberStyles.None, CultureInfo.InvariantCulture, out int w) ||
                    !int.TryParse(f[4], NumberStyles.None, CultureInfo.InvariantCulture, out int h) ||
                    w <= 0 || h <= 0 || x > _atlas.width - w || y > _atlas.height - h)
                    continue;
                _labels[f[0]] = new RectInt(x, y, w, h);
            }
        }
    }
}
