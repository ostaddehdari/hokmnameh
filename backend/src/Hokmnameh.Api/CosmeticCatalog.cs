using System.Globalization;

namespace Hokmnameh.Api;

// Public presentation metadata only. An available listing is not an entitlement to
// use a non-starter item, and neither listing nor ownership affects ranked play.
public sealed record CosmeticCatalogItem(string Id, string Kind, string AssetKey,
    bool StarterSelectable, DateTimeOffset? AvailableFrom, DateTimeOffset? AvailableUntil);

public sealed record CosmeticCatalogView(string Revision, IReadOnlyList<CosmeticCatalogItem> Items);

internal sealed class CosmeticCatalog
{
    internal const string Avatar = "avatar";
    internal const string CardBack = "card-back";
    internal const string Table = "table";
    private readonly Dictionary<string, CosmeticCatalogItem> _entries = new(StringComparer.Ordinal);
    private readonly string _revision;

    public static CosmeticCatalog Starter { get; } = new("starter-cosmetics-v2", BundledItems());

    private static IEnumerable<CosmeticCatalogItem> BundledItems()
    {
        for (int i = 1; i <= 8; i++)
        {
            string id = "avatar-" + i.ToString("D2", CultureInfo.InvariantCulture);
            yield return new CosmeticCatalogItem(id, Avatar, id, true, null, null);
        }

        // These keys are the choices already bundled into Unity. They are
        // preview metadata, not selectable server avatars or inventory grants.
        yield return new CosmeticCatalogItem("card-back-classic", CardBack, "classic", false, null, null);
        yield return new CosmeticCatalogItem("card-back-lapis", CardBack, "lapis", false, null, null);
        yield return new CosmeticCatalogItem("table-green", Table, "green", false, null, null);
        yield return new CosmeticCatalogItem("table-lapis", Table, "lapis", false, null, null);
    }

    internal CosmeticCatalog(string revision, IEnumerable<CosmeticCatalogItem> entries)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(revision);
        ArgumentNullException.ThrowIfNull(entries);
        _revision = revision;
        foreach (var item in entries)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.AssetKey) ||
                item.Kind is not (Avatar or CardBack or Table) ||
                (item.AvailableFrom is { } start && start.Offset != TimeSpan.Zero) ||
                (item.AvailableUntil is { } end && end.Offset != TimeSpan.Zero) ||
                (item.AvailableFrom is { } from && item.AvailableUntil is { } until && from >= until) ||
                // Existing starter choices are permanent. Time-limited content needs
                // a separate inventory authorization path before it can be equipped.
                (item.StarterSelectable && (item.Kind != Avatar ||
                    item.AvailableFrom.HasValue || item.AvailableUntil.HasValue)) ||
                !_entries.TryAdd(item.Id, item))
                throw new ArgumentException("Invalid or duplicate cosmetic catalog entry.", nameof(entries));
        }
    }

    public CosmeticCatalogView AvailableAt(DateTimeOffset now)
    {
        var items = _entries.Values
            .Where(item => (!item.AvailableFrom.HasValue || now >= item.AvailableFrom.Value) &&
                (!item.AvailableUntil.HasValue || now < item.AvailableUntil.Value))
            .OrderBy(item => item.Id, StringComparer.Ordinal).ToArray();
        return new CosmeticCatalogView(_revision, Array.AsReadOnly(items));
    }

    public bool CanSelectStarterAvatar(string id) =>
        _entries.TryGetValue(id, out var item) && item.Kind == Avatar && item.StarterSelectable;
}
