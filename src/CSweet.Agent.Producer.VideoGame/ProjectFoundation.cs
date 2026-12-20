using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;
using CrosswiredStudios.VideoGame.AgentKit;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    private static readonly JsonSerializerOptions ProjectFoundationJson = new(JsonSerializerDefaults.Web);
    private const string SubmittedProjectsKey = "producer-submitted-project-proposals";
    private sealed record SubmittedProjects { public IReadOnlyList<Guid> ProposalIds { get; init; } = []; }
    private sealed record ProjectRecovery(string Status);

    internal static bool HasApprovedPitchReference(WorkstreamPlanProposalV2Request plan) =>
        plan.ProfileKey == "video-game-production.v2" && plan.ProfileVersion >= 8 &&
        plan.InitialEvidence.Any(x => x.Kind == "artifact" && x.TypeKey == "video-game.vision.v1" &&
            x.ResourceId != Guid.Empty && x.RevisionId is { } revision && revision != Guid.Empty &&
            x.Digest?.Length == 64 && x.Status == "Accepted");

    private static async Task RememberSubmittedProjectAsync(Guid proposalId, AgentRuntimeContext context, CancellationToken token) =>
        _ = await new RevisionSafeProjectState(context.Platform).MergeAsync<SubmittedProjects>(SubmittedProjectsKey,
            "producer.submitted-projects.v1", 1, prior => new() { ProposalIds = (prior?.ProposalIds ?? []).Append(proposalId).Distinct().TakeLast(100).ToArray() },
            new Dictionary<string, string>(), $"remember-project:{proposalId:N}", token);

    internal async Task RecoverSubmittedProjectsAsync(AgentRuntimeContext context, CancellationToken token)
    {
        var index = await context.Platform.ReadOperatingStateAsync<SubmittedProjects>(SubmittedProjectsKey, token);
        foreach (var id in index?.Payload.ProposalIds ?? [])
        {
            var reviews = await context.Platform.InvokeAsync<object, JsonElement[]>("platform.project-approval.read.v1", new { proposalId = id }, token);
            if (reviews.Length != 1 || reviews[0].GetProperty("status").GetString() == "Pending") continue;
            var review = reviews[0];
            if (!review.TryGetProperty("decision", out var decision) || decision.ValueKind != JsonValueKind.Object ||
                decision.GetProperty("decision").GetString() != "RequestRevision") continue;
            await CrosswiredStudios.VideoGame.PitchCollaboration.PitchProtocol.CachedAsync($"producer-project-revision:{id:N}", context, async () =>
            {
                var template = review.GetProperty("binding").GetProperty("payload").Deserialize<WorkstreamPlanProposalV2Request>(ProjectFoundationJson)!;
                template = await RevisionTemplateAsync(id, template, context, token);
                if (!HasApprovedPitchReference(template)) return new ProjectRecovery("UnsupportedUnapprovedProject");
                var source = new List<string>();
                foreach (var evidence in template.InitialEvidence.Where(x => x.Kind == "artifact"))
                {
                    var accepted = await context.Platform.Artifacts.ReadAcceptedAsync(new(evidence.ResourceId, evidence.RevisionId!.Value, evidence.Digest!), token);
                    if (accepted.Document.DocumentType != evidence.TypeKey) throw new InvalidOperationException("Approved evidence type mismatch.");
                    source.Add(accepted.Revision.Content);
                }
                var prepared = await PrepareProjectDraftAsync($"producer-project-revision-plan:{id:N}",
                    template with { IdempotencyKey = $"producer-project-revised:{id:N}" },
                    new { source, feedback = decision.GetProperty("comment").GetString() }, "producer-project-revision", context, token);
                if (prepared.Plan is null) throw new InvalidOperationException(prepared.Error);
                var proposal = await context.Platform.ProposeWorkstreamAsync(prepared.Plan, token);
                if (proposal.ApprovalId is not { } revisedId) throw new InvalidOperationException("Revised proposal has no approval ID.");
                await RememberOfferAsync(revisedId, template, context, token);
                await RememberSubmittedProjectAsync(revisedId, context, token);
                return new ProjectRecovery("Revised");
            }, token);
        }
    }

    private async Task<AgentCoordinationTurnResult> ProposeProjectFoundationAsync(AgentCoordinationTurnRequest request,
        AgentRuntimeContext context, CancellationToken token)
    {
        var original = request.Transcript.FirstOrDefault(x => x.SpeakerOrganizationUserId == request.Counterpart.OrganizationUserId &&
            x.Artifact?.Type == "video-game.project-foundation.request.v1")?.Artifact;
        if (original is null || !Guid.TryParse(context.Identity?.ManagerEmployeeId, out var manager) || manager != request.Counterpart.OrganizationUserId)
            return AgentCoordinationTurnResult.Blocked("Project setup requires direction from the reporting manager.");
        var template = original.Payload.Deserialize<WorkstreamPlanProposalV2Request>(ProjectFoundationJson)
            ?? throw new InvalidOperationException("Project template unavailable.");
        if (template.AccountableManagerOrganizationUserId != request.Self.OrganizationUserId)
            return AgentCoordinationTurnResult.Blocked("The proposal must assign this Producer as delivery lead.");
        var feedback = request.Transcript.LastOrDefault(x => x.SpeakerOrganizationUserId == manager &&
            x.Artifact?.Type == "video-game.project-foundation.decision.v1")?.Artifact;
        if (feedback is not null && feedback.Payload.GetProperty("decisionKind").GetString() != "RequestRevision")
            return AgentCoordinationTurnResult.Completed("The project review is recorded; production waits for the authoritative created project.");
        if (request.IsFinalization) return AgentCoordinationTurnResult.Blocked("Project review remains incomplete; no project creation is assumed.");
        // A resumed semantic turn is still the same initial proposal. Retain the
        // first Producer ordinal (including legacy receipts) after a blocked reply.
        var submissionOrdinal = request.Transcript.Where(t => t.SpeakerOrganizationUserId == request.Self.OrganizationUserId)
            .Select(t => t.Ordinal).DefaultIfEmpty(request.TurnOrdinal).Min();
        var cacheKey = $"project-foundation-plan:{request.SessionId:N}:{submissionOrdinal}";
        var commandKey = $"producer-project-foundation:{request.SessionId:N}:{submissionOrdinal}";
        string? revisionFeedback = null;
        if (feedback is not null)
        {
            var previousId = feedback.Payload.GetProperty("proposalId").GetGuid();
            var reviews = await context.Platform.InvokeAsync<object, JsonElement[]>("platform.project-approval.read.v1", new { proposalId = previousId }, token);
            if (reviews.Length != 1 || !reviews[0].TryGetProperty("decision", out var decision) ||
                decision.ValueKind != JsonValueKind.Object || decision.GetProperty("decision").GetString() != "RequestRevision")
                return AgentCoordinationTurnResult.Blocked("Project revision requires the authoritative manager revision decision.");
            template = reviews[0].GetProperty("binding").GetProperty("payload").Deserialize<WorkstreamPlanProposalV2Request>(ProjectFoundationJson)!;
            if (template.AccountableManagerOrganizationUserId != request.Self.OrganizationUserId)
                return AgentCoordinationTurnResult.Blocked("The revision must retain this Producer as delivery lead.");
            template = await RevisionTemplateAsync(previousId, template, context, token);
            // The attention recovery path and the collaboration must submit the same revision command.
            cacheKey = $"producer-project-revision-plan:{previousId:N}";
            commandKey = $"producer-project-revised:{previousId:N}";
            revisionFeedback = decision.GetProperty("comment").GetString();
        }
        if (!HasApprovedPitchReference(template))
            return AgentCoordinationTurnResult.Blocked("Project setup requires the Director production profile and an exact CEO-approved pitch reference.");
        var source = new List<string>();
        foreach (var evidence in template.InitialEvidence.Where(x => x.Kind == "artifact"))
        {
            var accepted = await context.Platform.Artifacts.ReadAcceptedAsync(new(evidence.ResourceId, evidence.RevisionId!.Value, evidence.Digest!), token);
            if (accepted.Document.DocumentType != evidence.TypeKey) throw new InvalidOperationException("Approved evidence type mismatch.");
            source.Add(accepted.Revision.Content);
        }
        var recoveryEpoch = request.Transcript.Any(x => x.SpeakerOrganizationUserId == request.Self.OrganizationUserId &&
            x.Disposition == AgentCoordinationDispositions.Blocked) ? $"{request.SessionId:N}:{request.TurnOrdinal}" : "initial";
        var commandScope = feedback is null ? "initial" : feedback.Payload.GetProperty("proposalId").GetGuid().ToString("N");
        string? platformRejection = null;
        MutationResponse? result = null;
        // One bounded correction. A platform validation failure is returned to the model once under
        // separate draft and command keys, so a rejected draft is never replayed as the accepted command.
        for (var submission = 0; submission < 2 && result is null; submission++)
        {
            var corrected = platformRejection is not null;
            var prepared = await PrepareProjectDraftAsync(
                corrected ? $"{cacheKey}:platform-corrected" : cacheKey, template with { IdempotencyKey = commandKey },
                new { source, feedback = revisionFeedback, platformRejection }, "producer-project-proposal", context, token,
                corrected ? $"platform-corrected:{recoveryEpoch}" : recoveryEpoch);
            if (prepared.Plan is null) return AgentCoordinationTurnResult.Blocked(prepared.Error!);
            var plan = prepared.Plan;
            // New Director handoffs bind the inferred product identity separately from delivery planning.
            // Legacy handoffs and explicit manager revisions retain their existing proposal behavior.
            if (feedback is null && original.Payload.TryGetProperty("projectIdentity", out var identity))
            {
                if (identity.ValueKind != JsonValueKind.Object ||
                    !identity.TryGetProperty("title", out var title) || title.ValueKind != JsonValueKind.String ||
                    !identity.TryGetProperty("description", out var description) || description.ValueKind != JsonValueKind.String ||
                    title.GetString() != template.Name || description.GetString() != template.Outcome)
                    return AgentCoordinationTurnResult.Blocked("The inferred project identity must match the manager's project template.");
                plan = plan with { Name = template.Name, Outcome = template.Outcome };
            }
            // Freeze the exact command before dispatch. If the platform commits but its
            // reply is lost, later ordinals replay this command and domain key unchanged.
            plan = await CrosswiredStudios.VideoGame.PitchCollaboration.PitchProtocol.CachedAsync(
                $"project-foundation-command:{request.SessionId:N}:{commandScope}{(corrected ? ":platform-corrected" : "")}",
                context, () => Task.FromResult(plan), token);
            // Commands frozen by earlier releases may carry model-narrowed staffing authority, which the
            // platform rejects. The template ceiling is authoritative and is restored before dispatch.
            plan = WithTemplateAuthority(plan, template);
            try
            {
                result = await context.Platform.ProposeWorkstreamAsync(plan, token);
            }
            catch (PlatformCapabilityException ex) when (ex.Code == PlatformCapabilityErrorCode.ValidationFailed)
            {
                if (corrected)
                    return AgentCoordinationTurnResult.Blocked(
                        "The platform rejected the Producer project proposal request again after one correction attempt. " +
                        "No project proposal was submitted. This needs a Producer model or package correction before " +
                        "the collaboration is retried. Platform validation: " + ex.Message);
                platformRejection = ex.Message;
            }
        }
        if (result?.ApprovalId is not { } proposalId) return AgentCoordinationTurnResult.Blocked("Project proposal did not return an approval ID.");
        await RememberOfferAsync(proposalId, template, context, token);
        await RememberSubmittedProjectAsync(proposalId, context, token);
        return AgentCoordinationTurnResult.Continue("Submitted the project proposal for manager review.",
            new AgentCoordinationArtifactSubmission("video-game.project-foundation.proposal.v1", "1.0", original!.Key, 1, true,
                JsonSerializer.SerializeToElement(new { proposalId }, ProjectFoundationJson)));
    }
}
