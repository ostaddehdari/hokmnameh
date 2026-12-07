namespace Hokmnameh.Api;

public sealed record TableReactionPreset(string Id, string Kind, string Fa, string En, string? Glyph);

public sealed record TableReactionCatalogView(string Revision, bool DeliveryEnabled,
    IReadOnlyList<TableReactionPreset> Items);

// FR-014: the server owns all reaction content. Neither the catalog endpoint nor
// this lookup authorizes sending a reaction; the room policy must do that separately.
internal static class TableReactionCatalog
{
    private static readonly IReadOnlyList<TableReactionPreset> Presets = Array.AsReadOnly(
        new TableReactionPreset[]
        {
            new("gg", "phrase", "بازی خوبی بود", "Good game", null),
            new("thanks", "phrase", "ممنون", "Thanks", null),
            new("congrats", "phrase", "تبریک", "Congratulations", null),
            new("applause", "sticker", "دست زدن", "Applause", "👏"),
            new("handshake", "sticker", "دست دادن", "Handshake", "🤝")
        });

    private static readonly Dictionary<string, TableReactionPreset> ById =
        Presets.ToDictionary(preset => preset.Id, StringComparer.Ordinal);

    internal static TableReactionCatalogView View { get; } =
        new("table-reactions-v1", false, Presets);

    // Refuse unknown identifiers verbatim. No normalization, client-provided strings
    // or stickers, or fallback to the submitted ID as presentation text.
    internal static TableReactionPreset? Find(string? id) =>
        id != null && ById.TryGetValue(id, out var preset) ? preset : null;
}
