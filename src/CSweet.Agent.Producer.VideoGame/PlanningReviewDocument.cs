using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.Agent.SDK.VideoGame.Contracts;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    private const string ReviewType = "video-game.story-review.v1";
    private sealed record StoryReviewDocument(string PlanningFingerprint, Guid BoardId, string StoryKey, string OutlineDigest,
        Guid? PreviousDraft, string? PreviousDigest, string Guidance, IReadOnlyDictionary<string,string>? Corrections);
    private static string ReviewMarkdown<T>(string title, T body) =>
        "# " + title + "\n\n```json\n" + JsonSerializer.Serialize(body, JsonSerializerOptions.Web) + "\n```";

    private static T ReadReviewBody<T>(ArtifactDocument document, CollaborationDocumentReference pin, GameProductionPlanningCycleV1 cycle,
        string type)
    {
        var revision = document.Revisions.SingleOrDefault(r => r.Id == pin.RevisionId);
        if (document.Id != pin.DocumentId || document.DocumentType != type || document.WorkstreamId != cycle.WorkstreamId ||
            document.TeamId != cycle.TeamId || revision == null || revision.ContentSha256 != pin.ContentSha256 ||
            !string.Equals(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(revision.Content))), pin.ContentSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The pinned planning review does not match its project, revision and digest.");
        const string fence = "\n\n```json\n";
        var start = revision.Content.IndexOf(fence, StringComparison.Ordinal);
        if (start < 0 || !revision.Content.EndsWith("\n```", StringComparison.Ordinal))
            throw new InvalidOperationException("The pinned review has no structured planning data.");
        return JsonSerializer.Deserialize<T>(revision.Content.AsSpan(start + fence.Length, revision.Content.Length - 4 - start - fence.Length), JsonSerializerOptions.Web)
            ?? throw new JsonException("Missing planning review data.");
    }

    private static async Task<CollaborationDocumentReference> SaveReviewDocumentAsync<T>(GameProductionPlanningCycleV1 cycle, string title,
        string type, T body, AgentRuntimeContext context, CancellationToken token)
    {
        var content = ReviewMarkdown(title, body);
        var key = AgentOperatingStateKey.Create("producer-review-doc:v1", new { cycle.WorkstreamId, cycle.TeamId, type, content });
        var document = await context.Platform.Artifacts.CreateAsync(new(title, content, type, key)
            { WorkstreamId = cycle.WorkstreamId, TeamId = cycle.TeamId }, token);
        var first = document.Revisions.Single(r => r.Number == 1);
        var pin = new CollaborationDocumentReference(document.Id, first.Id, first.ContentSha256);
        if (first.Content != content) throw new InvalidOperationException("The retained planning document has different content.");
        _ = ReadReviewBody<T>(document, pin, cycle, type);
        return pin;
    }
    private sealed record PlanningStatePointer(CollaborationDocumentReference Document);
    private const string PointerSchema = "game.review-document.v1";
    private static async Task<T?> ReadPlanningValueAsync<T>(AgentOperatingStateResponse? row, string type, GameProductionPlanningCycleV1 cycle,
        AgentRuntimeContext context, CancellationToken token) where T : class
    {
        if (row == null) return null;
        if (row.SchemaId != PointerSchema) return row.Payload.Deserialize<T>(ProgressiveJson);
        var pin = row.Payload.Deserialize<PlanningStatePointer>(ProgressiveJson)!.Document;
        return ReadReviewBody<T>(await context.Platform.Artifacts.GetAsync(pin.DocumentId, token), pin, cycle, type);
    }

    private static async Task UpdatePlanningValueAsync<T>(string key, string title, string type, GameProductionPlanningCycleV1 cycle,
        Func<T?, T> merge, AgentRuntimeContext context, CancellationToken token) where T : class
    {
        for (var attempt = 0; ; attempt++)
        {
            var prior = await context.Platform.ReadOperatingStateAsync(new AgentOperatingStateReadRequest(key), token);
            var previous = await ReadPlanningValueAsync<T>(prior, type, cycle, context, token);
            var next = merge(previous);
            if (prior?.SchemaId == PointerSchema && JsonSerializer.Serialize(previous) == JsonSerializer.Serialize(next)) return;
            var pin = await SaveReviewDocumentAsync(cycle, title, type, next, context, token);
            var mutation = AgentOperatingStateKey.Create("review-pointer", new { key, prior = prior?.Revision, pin });
            try
            {
                await context.Platform.WriteOperatingStateAsync(new AgentOperatingStateWriteRequest(key, PointerSchema, 1, "Active",
                    new Dictionary<string,string>(), [], mutation, [], Guid.Empty, JsonSerializer.SerializeToElement(new PlanningStatePointer(pin), ProgressiveJson),
                    prior?.Revision, mutation), token);
                return;
            }
            catch (PlatformCapabilityException ex) when (ex.Code == PlatformCapabilityErrorCode.Conflict && attempt < 3) { }
        }
    }
}
