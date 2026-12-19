namespace Hokmnameh.Api;

// Versioned content records are supplied by the trusted content store; there is
// no compiled-in list of people, titles, stories or assets. Fictional treatment
// is explicit even when a character was inspired by a historical person.
internal sealed record RoyalLocalizedText(string Persian, string English);
internal sealed record RoyalCharacterDefinition(RoyalContentRevision Key,
    RoyalLocalizedText DisplayName, RoyalLocalizedText FictionLabel,
    RoyalContentRevision? HistoricalReference);
internal sealed record RoyalStoryAsset(RoyalContentRevision Key, string AssetKey);
internal sealed record RoyalStoryDefinition(RoyalContentRevision Key,
    RoyalLocalizedText Title, RoyalLocalizedText Narrative, RoyalLocalizedText FictionLabel,
    RoyalContentRevision Character, RoyalContentRevision Artwork);

internal sealed class RoyalStoryRegistry
{
    private readonly Dictionary<RoyalContentRevision, RoyalCharacterDefinition> _characters = new();
    private readonly Dictionary<RoyalContentRevision, RoyalStoryAsset> _assets = new();
    private readonly Dictionary<RoyalContentRevision, RoyalStoryDefinition> _stories = new();

    internal RoyalStoryRegistry(IEnumerable<RoyalCharacterDefinition> characters,
        IEnumerable<RoyalStoryAsset> assets, IEnumerable<RoyalStoryDefinition> stories)
    {
        ArgumentNullException.ThrowIfNull(characters);
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(stories);
        foreach (var character in characters)
        {
            if (character is null || !ValidReference(character.Key) || !ValidText(character.DisplayName) ||
                !ValidText(character.FictionLabel) ||
                (character.HistoricalReference is { } historical &&
                    (!ValidReference(historical) || historical == character.Key)) ||
                !_characters.TryAdd(character.Key, character))
                throw new ArgumentException("Invalid or duplicate character revision.", nameof(characters));
        }
        foreach (var asset in assets)
        {
            // Asset keys are opaque bundle identifiers, not URLs, file paths,
            // historical evidence or character identity keys.
            if (asset is null || !ValidReference(asset.Key) || !ValidAssetKey(asset.AssetKey) ||
                _characters.ContainsKey(asset.Key) || !_assets.TryAdd(asset.Key, asset))
                throw new ArgumentException("Invalid or duplicate artwork revision.", nameof(assets));
        }
        foreach (var story in stories)
        {
            if (story is null || !ValidReference(story.Key) || !ValidText(story.Title) ||
                !ValidText(story.Narrative) || !ValidText(story.FictionLabel) ||
                !_characters.ContainsKey(story.Character) || !_assets.ContainsKey(story.Artwork) ||
                _assets.ContainsKey(story.Key) || _characters.ContainsKey(story.Key) ||
                !_stories.TryAdd(story.Key, story))
                throw new ArgumentException("Invalid, dangling or duplicate story revision.", nameof(stories));
        }
    }

    internal RoyalCharacterDefinition? ReadCharacter(RoyalContentRevision key) =>
        _characters.GetValueOrDefault(key);
    internal RoyalStoryAsset? ReadArtwork(RoyalContentRevision key) => _assets.GetValueOrDefault(key);
    internal RoyalStoryDefinition? ReadStory(RoyalContentRevision key) => _stories.GetValueOrDefault(key);

    // Storage must compare against every committed row for this exact key
    // before an insert-only publication. Existing content is never overwritten.
    internal RoyalPublicationDecision CompareCharacter(RoyalCharacterDefinition proposed) =>
        Compare(_characters, proposed.Key, proposed, !_assets.ContainsKey(proposed.Key) &&
            !_stories.ContainsKey(proposed.Key) && ValidReference(proposed.Key) &&
            ValidText(proposed.DisplayName) && ValidText(proposed.FictionLabel) &&
            (proposed.HistoricalReference is not { } historical ||
                (ValidReference(historical) && historical != proposed.Key)));

    internal RoyalPublicationDecision CompareArtwork(RoyalStoryAsset proposed) =>
        Compare(_assets, proposed.Key, proposed, !_characters.ContainsKey(proposed.Key) &&
            !_stories.ContainsKey(proposed.Key) && ValidReference(proposed.Key) && ValidAssetKey(proposed.AssetKey));

    internal RoyalPublicationDecision CompareStory(RoyalStoryDefinition proposed) =>
        Compare(_stories, proposed.Key, proposed, !_characters.ContainsKey(proposed.Key) &&
            !_assets.ContainsKey(proposed.Key) && ValidReference(proposed.Key) &&
            ValidText(proposed.Title) && ValidText(proposed.Narrative) && ValidText(proposed.FictionLabel) &&
            _characters.ContainsKey(proposed.Character) && _assets.ContainsKey(proposed.Artwork));

    private static RoyalPublicationDecision Compare<T>(Dictionary<RoyalContentRevision, T> committed,
        RoyalContentRevision key, T proposed, bool valid) where T : class
    {
        if (!valid) return RoyalPublicationDecision.Conflict;
        if (!committed.TryGetValue(key, out var prior)) return RoyalPublicationDecision.InsertRevision;
        return EqualityComparer<T>.Default.Equals(prior, proposed)
            ? RoyalPublicationDecision.ExactReplay : RoyalPublicationDecision.Conflict;
    }

    internal static bool ValidReference(RoyalContentRevision reference) =>
        !string.IsNullOrWhiteSpace(reference.Id) && !string.IsNullOrWhiteSpace(reference.Revision);

    private static bool ValidText(RoyalLocalizedText? text) => text is not null &&
        !string.IsNullOrWhiteSpace(text.Persian) && !string.IsNullOrWhiteSpace(text.English);

    private static bool ValidAssetKey(string key) => !string.IsNullOrWhiteSpace(key) &&
        key.Length <= 128 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
