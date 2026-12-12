using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    // The review SDK reads and verifies the delivered document again before accepting a judgment.
    // Its reviewEvidence list otherwise contains only the material that preceded the delivery.
    internal static async Task<WorkExecutionAssignment> WithSubmissionEvidenceAsync(WorkExecutionAssignment assignment,
        AgentRuntimeContext context, CancellationToken token)
    {
        var authors = assignment.PriorOutcomes.Where(x => x.Disposition == WorkExecutionDispositions.Completed &&
            x.OutcomeCode is "completed" or "artifact-delivered").ToArray();
        if (authors.Length != 1 || !WorkArtifactDelivery.TryRead(authors[0].Output, out var reference))
            return assignment; // The SDK rejects missing or ambiguous deliveries.
        var receipt = authors[0].Evidence.SingleOrDefault(e => e.Kind == "verification-receipt");
        if (receipt is null) return assignment;
        var proof = JsonSerializer.Deserialize<SubmissionReceipt>(receipt.Value, JsonSerializerOptions.Web)
            ?? throw new InvalidOperationException("The verification receipt is missing.");
        var document = await context.Platform.Artifacts.GetAsync(reference.ArtifactId, token);
        var revision = document.Revisions.SingleOrDefault(r => r.Id == reference.RevisionId);
        if (document.Id != reference.ArtifactId || document.OriginWorkItemId != assignment.TaskItemId ||
            revision is null || revision.ContentSha256 != reference.Sha256 ||
            document.SubmittedRevisionId != revision.Id && document.AcceptedRevisionId != revision.Id ||
            proof.ArtifactId != document.Id || proof.RevisionId != revision.Id || proof.Sha256 != revision.ContentSha256 ||
            revision.SubmittedAt is null || proof.SubmittedAt != revision.SubmittedAt ||
            authors[0].Evidence.SingleOrDefault(e => e.Kind == "commit")?.Value != proof.Commit ||
            string.IsNullOrWhiteSpace(proof.Commit))
            throw new InvalidOperationException("The verification receipt does not identify the submitted ticket revision.");
        if (proof.RunSha256 is not null &&
            (proof.RunLength <= 0 || proof.RunStart < 0 || proof.RunStart > revision.Content.Length - proof.RunLength ||
             Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                 revision.Content.Substring(proof.RunStart, proof.RunLength)))) != proof.RunSha256))
            throw new InvalidOperationException("The measured output does not match the submitted verification record.");

        var facts = JsonSerializer.Serialize(new
        {
            artifactId = document.Id, revisionId = revision.Id, sha256 = revision.ContentSha256,
            submittedAt = revision.SubmittedAt, testedCommit = proof.Commit,
            verifiedRunSha256 = proof.RunSha256, observedAt = proof.ObservedAt,
            status = document.AcceptedRevisionId == revision.Id ? "Accepted" : "Submitted for independent review",
            review = "This is the versioned output delivered for this ticket. Approved sources are inputs. " +
                "The platform confirms submission and read-back of this revision after the author wrote the report. " +
                "You are reviewing that revision now. Check actual measurements and traceability against the requirements. " +
                "A matching digest verifies preservation only. Identify missing or contradictory evidence, if any. " +
                "Do not require a second publication or prior approval of this same record."
        });
        return assignment with { Evidence = [.. assignment.Evidence,
            new WorkExecutionEvidence("submitted-artifact", "Current output checked against the platform", facts, "application/json")] };
    }

    private sealed record SubmissionReceipt(Guid ArtifactId, Guid RevisionId, string Sha256, string Commit,
        DateTimeOffset SubmittedAt, string? RunSha256, DateTimeOffset? ObservedAt, int RunStart, int RunLength);
}
