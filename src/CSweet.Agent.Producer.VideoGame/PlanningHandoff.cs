using System.Text.Json;
using System.Text.Json.Nodes;
using CSweet.Agent.SDK;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    internal static async Task<AgentCoordinationArtifactSubmission> ReferenceDirectionsAsync(
        AgentCoordinationArtifactSubmission artifact, CSweet.Agent.SDK.VideoGame.Contracts.GameProductionPlanningCycleV1 cycle,
        IReadOnlyList<string> directions, PlatformArtifactClient documents, CancellationToken ct)
    {
        // Keep compact instructions inline once. Larger or growing reviews use one immutable
        // section per direction, so a later revision reuses every unchanged section.
        if (artifact.Payload.GetRawText().Length <= 8192) return artifact;
        var body = JsonNode.Parse(artifact.Payload.GetRawText())!.AsObject();
        var request = body["progressivePlanning"]!.AsObject();
        if (!request.Remove("managerDirections")) throw new InvalidOperationException("Missing planning directions.");
        var scope = new DocumentCollectionScope("Planning decisions", "planning-directions:" + cycle.PlanningFingerprint,
            cycle.WorkstreamId, cycle.TeamId);
        var sections = new List<DocumentSection>();
        foreach (var text in directions)
        {
            var name = "Direction " + ProducerPolicyFingerprint.Digest(text);
            sections.Add(await documents.WriteSectionAsync(scope, name, text, ct));
        }
        var index = await documents.PublishIndexAsync(scope, new(sections), ct);
        return DocumentCollection.Attach(artifact with { Payload = JsonSerializer.SerializeToElement(body) }, index);
    }

    internal static (string Message, AgentCoordinationArtifactSubmission Artifact) BoundPlanningHandoff(
        string message, AgentCoordinationArtifactSubmission artifact)
    {
        if (message.Length <= 32768) return (message, artifact);
        // The artifact and first message are persisted atomically by coordination start.
        // Keep the full text in the authenticated planning-cycle artifact, without trimming evidence.
        var payload = JsonNode.Parse(artifact.Payload.GetRawText())!.AsObject();
        payload["coordinationContext"] = message;
        var expanded = JsonSerializer.SerializeToElement(payload);
        if (expanded.GetRawText().Length > 65536)
            throw new InvalidOperationException("Planning coordination exceeds both message and artifact bounds; no scope was truncated.");
        return ("The complete Producer planning request and recorded decisions are in this planning-cycle artifact's " +
            "coordinationContext field. Read that exact context before proposing changes; the short message does not replace it.",
            artifact with { Payload = expanded });
    }
}
