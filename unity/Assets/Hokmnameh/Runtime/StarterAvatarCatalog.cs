using System;
using System.Collections.Generic;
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

        public static IReadOnlyList<int> Bundled => StarterAvatarId.Bundled;

        public static string Id(int choice) => StarterAvatarId.Id(choice);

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

        public static bool Includes(IReadOnlyList<int> options, int current) =>
            StarterAvatarId.Includes(options, current);

        public static int Move(IReadOnlyList<int> options, int current, bool forward) =>
            StarterAvatarId.Move(options, current, forward);
    }
}
