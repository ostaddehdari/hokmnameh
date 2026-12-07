using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace Hokmnameh.Unity
{
    // Published metadata never adds assets to a client build. Only the eight
    // known bundled previews can appear in the starter selector.
    internal static class StarterAvatarCatalog
    {
        [Serializable] private sealed class Response { public string revision; public Entry[] items; }
        [Serializable] private sealed class Entry
        {
            public string id;
            public string kind;
            public string assetKey;
            public bool starterSelectable;
            public string availableFrom;
            public string availableUntil;
        }

        public static IReadOnlyList<int> Bundled { get; } =
            Array.AsReadOnly(new[] { 1, 2, 3, 4, 5, 6, 7, 8 });

        public static string Id(int choice) => "avatar-" + choice.ToString("D2", CultureInfo.InvariantCulture);

        public static IReadOnlyList<int> Parse(string json)
        {
            if (string.IsNullOrWhiteSpace(json) || json.Length > 65536) return null;
            Response response;
            try { response = JsonUtility.FromJson<Response>(json); }
            catch (ArgumentException) { return null; }
            if (response?.items == null || string.IsNullOrWhiteSpace(response.revision)) return null;

            var included = new SortedSet<int>();
            foreach (var item in response.items)
            {
                if (item == null || !item.starterSelectable || item.kind != "avatar" ||
                    item.assetKey != item.id || !string.IsNullOrEmpty(item.availableFrom) ||
                    !string.IsNullOrEmpty(item.availableUntil))
                    continue;
                foreach (int candidate in Bundled)
                    if (item.id == Id(candidate)) { included.Add(candidate); break; }
            }
            var choices = new int[included.Count];
            included.CopyTo(choices);
            return Array.AsReadOnly(choices);
        }

        public static bool Includes(IReadOnlyList<int> options, int current)
        {
            foreach (int choice in options)
                if (choice == current) return true;
            return false;
        }

        public static int Move(IReadOnlyList<int> options, int current, bool forward)
        {
            if (options.Count == 0) return current;
            int index = -1;
            for (int i = 0; i < options.Count; i++)
                if (options[i] == current) { index = i; break; }
            if (index < 0) return options[forward ? 0 : options.Count - 1];
            return options[(index + (forward ? 1 : -1) + options.Count) % options.Count];
        }
    }
}
