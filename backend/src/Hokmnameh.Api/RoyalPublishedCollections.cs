namespace Hokmnameh.Api;

internal readonly record struct RoyalContentRevision(string Id, string Revision);
internal enum RoyalPublicationDecision { InsertRevision, ExactReplay, Conflict }

internal sealed class RoyalPublishedCollection
{
    private readonly string[] _orderedPieces;
    internal IReadOnlyList<string> OrderedPieces => Array.AsReadOnly(_orderedPieces);
    internal RoyalCollectionRevision Collection { get; }
    internal RoyalContentRevision Story { get; }
    internal RoyalContentRevision CosmeticReward { get; }

    internal RoyalPublishedCollection(string collectionId, string revision, IEnumerable<string> orderedPieces,
        RoyalContentRevision story, RoyalContentRevision cosmeticReward)
    {
        ArgumentNullException.ThrowIfNull(orderedPieces);
        if (!ValidReference(story) || !ValidReference(cosmeticReward))
            throw new ArgumentException("Versioned story and cosmetic reward references are required.");

        _orderedPieces = orderedPieces.ToArray();
        Collection = new RoyalCollectionRevision(collectionId, revision, _orderedPieces);
        Story = story;
        CosmeticReward = cosmeticReward;
    }

    private static bool ValidReference(RoyalContentRevision reference) =>
        !string.IsNullOrWhiteSpace(reference.Id) && !string.IsNullOrWhiteSpace(reference.Revision);

    // Caller must read every committed row for this exact key under the
    // publication lock and insert-only unique rule. Any edit requires a new
    // revision; a replay cannot replace the old definition.
    internal RoyalPublicationDecision CompareCommittedRevision(
        IReadOnlyCollection<RoyalPublishedCollection>? committed)
    {
        if (committed is null || committed.Count > 1) return RoyalPublicationDecision.Conflict;
        if (committed.Count == 0) return RoyalPublicationDecision.InsertRevision;
        var prior = committed.Single();
        return prior != null && SameIdentity(prior) &&
            Story == prior.Story && CosmeticReward == prior.CosmeticReward &&
            _orderedPieces.SequenceEqual(prior._orderedPieces, StringComparer.Ordinal)
            ? RoyalPublicationDecision.ExactReplay : RoyalPublicationDecision.Conflict;
    }

    private bool SameIdentity(RoyalPublishedCollection prior) =>
        Collection.CollectionId == prior.Collection.CollectionId && Collection.Revision == prior.Collection.Revision;
}

// Availability is tracked separately from immutable published content. Never
// guess the current revision or silently fall back while paused. Existing Focus
// and progress can still resolve the exact original content for display.
internal sealed class RoyalPublishedCollections
{
    private readonly Dictionary<(string Collection, string Revision), Entry> _versions = new();

    internal sealed record Entry(RoyalPublishedCollection Definition, bool Paused);

    internal RoyalPublishedCollections(IEnumerable<Entry> committed)
    {
        ArgumentNullException.ThrowIfNull(committed);
        foreach (var e in committed)
        {
            if (e?.Definition is not { } definition ||
                !_versions.TryAdd((definition.Collection.CollectionId, definition.Collection.Revision), e))
                throw new ArgumentException("Missing or repeated committed Royal collection revision.", nameof(committed));
        }
    }

    internal RoyalPublishedCollection? ReadExisting(string collectionId, string revision) =>
        _versions.TryGetValue((collectionId, revision), out var entry) ? entry.Definition : null;

    internal RoyalPublishedCollection? ReadForNewFocus(string collectionId, string revision) =>
        _versions.TryGetValue((collectionId, revision), out var entry) && !entry.Paused ? entry.Definition : null;
}
