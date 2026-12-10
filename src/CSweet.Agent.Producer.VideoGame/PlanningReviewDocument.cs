using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.Agent.SDK.VideoGame.Contracts;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    // A handoff reference is a readable record shared with Victor as an exact revision. The platform keeps
    // handoff references out of the approval queue because they carry context rather than a deliverable.
    private const string ReviewType = "video-game.story-review.handoff.v1";
    private const string StructuredDataFence = "\n\n```json\n";
    internal const string StoryReviewField = "storyReview";

    private static void RemoveStoryReview(System.Text.Json.Nodes.JsonObject payload)
    {
        if (payload[StoryReviewField] is not { } review) return;
        var documentId = review["documentId"]?.GetValue<Guid>();
        payload.Remove(StoryReviewField);
        if (payload["documentReferences"] is System.Text.Json.Nodes.JsonArray references)
            foreach (var stale in references.Where(r => r?["documentId"]?.GetValue<Guid>() == documentId).ToArray())
                references.Remove(stale);
    }

    private sealed record StoryReviewDocument(string PlanningFingerprint, Guid BoardId, string StoryKey, string OutlineDigest,
        Guid? PreviousDraft, string? PreviousDigest, string Guidance, IReadOnlyDictionary<string,string>? Corrections);

    internal static string StoryReviewMarkdown(string storyKey, string guidance, IReadOnlyDictionary<string,string>? corrections,
        object structured)
    {
        var text = new StringBuilder();
        text.Append("# Story planning review: ").Append(storyKey).Append("\n\n");
        text.Append("Gabriel's review of the current draft for this Story. Victor applies it when refining the increment; ")
            .Append("it grants no execution authority and changes no approved scope.\n\n");
        text.Append("## Guidance\n\n").Append(string.IsNullOrWhiteSpace(guidance) ? "No additional guidance." : guidance.Trim()).Append("\n\n");
        text.Append("## Ticket corrections\n\n");
        if (corrections is not { Count: > 0 }) text.Append("No ticket-level corrections.\n");
        else foreach (var (ticket, correction) in corrections.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            text.Append("- **").Append(ticket).Append("**: ").Append(correction.ReplaceLineEndings(" ").Trim()).Append('\n');
        // The structured copy is always the final block so both agents can verify it against the revision digest.
        text.Append("\n## Planning data").Append(StructuredDataFence)
            .Append(JsonSerializer.Serialize(structured, JsonSerializerOptions.Web)).Append("\n```");
        return text.ToString();
    }

    private static T ReadReviewBody<T>(ArtifactDocument document, CollaborationDocumentReference pin, GameProductionPlanningCycleV1 cycle,
        string type)
    {
        var revision = document.Revisions.SingleOrDefault(r => r.Id == pin.RevisionId);
        if (document.Id != pin.DocumentId || document.DocumentType != type || document.WorkstreamId != cycle.WorkstreamId ||
            document.TeamId != cycle.TeamId || revision == null || revision.ContentSha256 != pin.ContentSha256 ||
            !string.Equals(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(revision.Content))), pin.ContentSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The pinned planning review does not match its project, revision and digest.");
        var start = revision.Content.LastIndexOf(StructuredDataFence, StringComparison.Ordinal);
        if (start < 0 || !revision.Content.EndsWith("\n```", StringComparison.Ordinal))
            throw new InvalidOperationException("The pinned review has no structured planning data.");
        var json = revision.Content.AsSpan(start + StructuredDataFence.Length, revision.Content.Length - 4 - start - StructuredDataFence.Length);
        return JsonSerializer.Deserialize<T>(json, JsonSerializerOptions.Web) ?? throw new JsonException("Missing planning review data.");
    }

    private static async Task<CollaborationDocumentReference> SaveStoryReviewAsync(GameProductionPlanningCycleV1 cycle,
        StoryReviewDocument review, AgentRuntimeContext context, CancellationToken token)
    {
        var content = StoryReviewMarkdown(review.StoryKey, review.Guidance, review.Corrections, review);
        // Identical content after a restart resolves to the same document instead of creating another one.
        var key = AgentOperatingStateKey.Create("producer-review-doc:v2", new { cycle.WorkstreamId, cycle.TeamId, ReviewType, content });
        var document = await context.Platform.Artifacts.CreateAsync(new("Story planning review: " + review.StoryKey, content, ReviewType, key)
            { WorkstreamId = cycle.WorkstreamId, TeamId = cycle.TeamId }, token);
        var first = document.Revisions.Single(r => r.Number == 1);
        if (first.Content != content) throw new InvalidOperationException("The retained planning review has different content.");
        var pin = new CollaborationDocumentReference(document.Id, first.Id, first.ContentSha256);
        _ = ReadReviewBody<StoryReviewDocument>(document, pin, cycle, ReviewType);
        return pin;
    }

    // Gabriel's own planning records can outgrow one operating-state row. Each value is saved as an immutable,
    // content-addressed paged snapshot; the row at the original key holds only a pointer to the current one.
    private sealed record PlanningStatePointer(string SnapshotKey, string Digest);
    private const string PointerSchema = "video-game.planning-state-pointer.v1";

    private static async Task<T?> ReadPlanningValueAsync<T>(AgentOperatingStateResponse? row, AgentRuntimeContext context,
        CancellationToken token) where T : class
    {
        if (row == null) return null;
        if (row.SchemaId != PointerSchema) return row.Payload.Deserialize<T>(ProgressiveJson);
        var pointer = row.Payload.Deserialize<PlanningStatePointer>(ProgressiveJson)!;
        // Paged snapshots verify their own content digest while they are read back.
        return await ReadSnapshotAsync<T>(pointer.SnapshotKey, context, token)
            ?? throw new InvalidOperationException("The saved planning record is missing its snapshot.");
    }

    private static async Task UpdatePlanningValueAsync<T>(string key, string schema, Func<T?, T> merge,
        AgentRuntimeContext context, CancellationToken token) where T : class
    {
        for (var attempt = 0; ; attempt++)
        {
            var prior = await context.Platform.ReadOperatingStateAsync(new AgentOperatingStateReadRequest(key), token);
            var previous = await ReadPlanningValueAsync<T>(prior, context, token);
            var next = merge(previous);
            var digest = PlanningStateDigest(next);
            if (prior?.SchemaId == PointerSchema && prior.Payload.Deserialize<PlanningStatePointer>(ProgressiveJson)!.Digest == digest) return;
            var snapshotKey = "producer-planning-state:" + ProducerPolicyFingerprint.Digest(key) + ":" + digest;
            await WriteSnapshotAsync(snapshotKey, schema, next, context, token);
            var mutation = AgentOperatingStateKey.Create("planning-state-pointer", new { key, prior = prior?.Revision, digest });
            try
            {
                await context.Platform.WriteOperatingStateAsync(new AgentOperatingStateWriteRequest(key, PointerSchema, 1, "Active",
                    new Dictionary<string,string>(), [], mutation, [], Guid.Empty,
                    JsonSerializer.SerializeToElement(new PlanningStatePointer(snapshotKey, digest), ProgressiveJson),
                    prior?.Revision, mutation), token);
                return;
            }
            catch (PlatformCapabilityException ex) when (ex.Code == PlatformCapabilityErrorCode.Conflict && attempt < 3) { }
        }
    }

    private static string PlanningStateDigest<T>(T value) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, AcceptanceJson)));
}
