using System.Data;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Hokmnameh.Api;

// The approval is an internal owner-authorized publication receipt, never an
// HTTP request or a caller-supplied permission flag. No default data is seeded.
internal readonly record struct RoyalContentApproval(RoyalContentRevision Key, Guid DecisionId,
    DateTimeOffset ApprovedAt)
{
    internal bool ValidFor(RoyalContentRevision key, DateTimeOffset now) =>
        Key == key && DecisionId != Guid.Empty && ApprovedAt != default && ApprovedAt.Offset == TimeSpan.Zero &&
        ApprovedAt <= now;
}

internal sealed class RoyalStoryRegistryStore(string connectionString)
{
    internal RoyalStoryRegistry Read()
    {
        using var connection = new NpgsqlConnection(connectionString); connection.Open();
        using var transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);
        var registry = ReadRegistry(connection, transaction);
        transaction.Commit();
        return registry;
    }

    internal RoyalPublicationDecision PublishCharacter(RoyalCharacterDefinition definition, RoyalContentApproval approval) =>
        Publish(definition.Key, 1, definition, approval, r => r.CompareCharacter(definition));
    internal RoyalPublicationDecision PublishArtwork(RoyalStoryAsset definition, RoyalContentApproval approval) =>
        Publish(definition.Key, 2, definition, approval, r => r.CompareArtwork(definition));
    internal RoyalPublicationDecision PublishStory(RoyalStoryDefinition definition, RoyalContentApproval approval) =>
        Publish(definition.Key, 3, definition, approval, r => r.CompareStory(definition));

    private RoyalPublicationDecision Publish<T>(RoyalContentRevision key, short kind, T definition,
        RoyalContentApproval approval, Func<RoyalStoryRegistry, RoyalPublicationDecision> compare)
    {
        if (!Bounded(key) || !approval.ValidFor(key, DateTimeOffset.UtcNow))
            return RoyalPublicationDecision.Conflict;
        using var connection = new NpgsqlConnection(connectionString); connection.Open();
        using var transaction = connection.BeginTransaction();
        // Lock all Royal story publications across processes. The complete
        // snapshot validates cross-category identity and exact references.
        using (var mutex = new NpgsqlCommand("SELECT pg_advisory_xact_lock(42008,7)", connection, transaction))
            mutex.ExecuteNonQuery();
        var decision = compare(ReadRegistry(connection, transaction));
        if (decision == RoyalPublicationDecision.InsertRevision)
        {
            using var insert = new NpgsqlCommand("""
                INSERT INTO royal_story_registry_v1(content_id,revision,kind,definition,approval_id,published_at)
                VALUES (@id,@revision,@kind,@definition,@approval,@time)
                """, connection, transaction);
            insert.Parameters.AddWithValue("id", key.Id);
            insert.Parameters.AddWithValue("revision", key.Revision);
            insert.Parameters.AddWithValue("kind", kind);
            insert.Parameters.AddWithValue("definition", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(definition));
            insert.Parameters.AddWithValue("approval", approval.DecisionId);
            insert.Parameters.AddWithValue("time", approval.ApprovedAt);
            if (insert.ExecuteNonQuery() != 1) throw new InvalidOperationException("Royal story publication was not appended.");
        }
        transaction.Commit();
        return decision;
    }

    internal static RoyalStoryRegistry ReadRegistry(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        using var command = new NpgsqlCommand("""
            SELECT content_id,revision,kind,definition::text,approval_id FROM royal_story_registry_v1
            """, connection, transaction);
        using var reader = command.ExecuteReader();
        var characters = new List<RoyalCharacterDefinition>();
        var artworks = new List<RoyalStoryAsset>();
        var stories = new List<RoyalStoryDefinition>();
        while (reader.Read())
        {
            var key = new RoyalContentRevision(reader.GetString(0), reader.GetString(1));
            var payload = reader.GetString(3);
            if (reader.GetGuid(4) == Guid.Empty) throw new InvalidOperationException("Missing publication approval.");
            switch (reader.GetInt16(2))
            {
                case 1:
                    var character = JsonSerializer.Deserialize<RoyalCharacterDefinition>(payload);
                    if (character is null || character.Key != key) throw new InvalidOperationException("Invalid character revision.");
                    characters.Add(character); break;
                case 2:
                    var artwork = JsonSerializer.Deserialize<RoyalStoryAsset>(payload);
                    if (artwork is null || artwork.Key != key) throw new InvalidOperationException("Invalid artwork revision.");
                    artworks.Add(artwork); break;
                case 3:
                    var story = JsonSerializer.Deserialize<RoyalStoryDefinition>(payload);
                    if (story is null || story.Key != key) throw new InvalidOperationException("Invalid story revision.");
                    stories.Add(story); break;
                default: throw new InvalidOperationException("Unknown Royal registry kind.");
            }
        }
        return new RoyalStoryRegistry(characters, artworks, stories);
    }

    internal static bool Bounded(RoyalContentRevision key) => RoyalStoryRegistry.ValidReference(key) &&
        key.Id.Length <= 128 && key.Revision.Length <= 128;
}
