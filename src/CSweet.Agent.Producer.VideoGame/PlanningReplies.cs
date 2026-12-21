using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;
using CSweet.Agent.SDK.VideoGame.Contracts;
using System.Text.Json;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    private const string GeneratorFailureCode = "[csweet.planning.generator]";
    private static string PlanningResponseRequirements(string type, bool progressive)
    {
        var technical = type == "video-game.production.technical-delivery-proposal.v1";
        var fields = technical
            ? "GameTechnicalDeliveryProposalV1 with DeliveryItems, FeasibilityFindings, TechnicalConstraints, OpenFeasibilityDecisions"
            : "GameDesignerBacklogProposalV1 with PlayerOutcomes, DesignConstraints, OpenCreativeDecisions";
        return $" Return a final {type} artifact (1.0, page 1, key = PlanningFingerprint). " +
            $"Use CSweet.Agent.SDK.VideoGame.Contracts 2.0 {fields}, the original Cycle and ProposalDigest. " +
            "Use GameProposedWorkItemV1. Milestones are roots, features/content name a milestone ParentProposalKey, " +
            "and tasks name a story parent. Supply arrays even when empty." +
            (progressive ? " Include progressivePlanning evidence for this phase, binding the supplied scope, outline, directions and requested story when present. Supply repositorySetupTaskKey for the site setup owner when applicable, including selected recipes. Identify direct inputs in DependencyProposalKeys. An adaptive outline may contain milestones alone." : "") +
            (technical ? $" Only if your own generation or validation fails, return Blocked and prefix the diagnostic with {GeneratorFailureCode}. Describe missing decisions or inputs separately without this prefix." : "");
    }

    private static string BoardResponseRequirements(string type)
    {
        var fields = type switch
        {
            "video-game.production.role-estimate-request.v1" =>
                "GameRoleEstimateCapacityProposalV1. Copy BoardId, RoleKey, PlanningRevision and PlanningDigest. " +
                "Include Estimates (one WorkItemId, EstimatePoints and Confidence per requested item), AvailableSprintCapacity, Assumptions, Blockers and ProposalDigest.",
            "video-game.production.qa-readiness-request.v1" =>
                "GameQaSprintReadinessAssessmentV1. Copy PlanningRevision and PlanningDigest. Include SprintId (empty UUID before sprint creation), Ready, ReadyWorkItemIds, Findings (WorkItemId, Code, Blocking, Finding) and AssessmentDigest.",
            _ => null
        };
        return fields is null ? "" : $" Return a final {ReplyTypes(type).Single()} artifact (1.0, page 1, supplied request key) using CSweet.Agent.SDK.VideoGame.Contracts 2.0 {fields}";
    }

    internal static string StoppedPlanningDescription(params AgentCoordinationSession[] sessions)
    {
        var stopped = sessions.DistinctBy(s => s.Id)
            .Where(s => s.Status is AgentCoordinationStatuses.Blocked or AgentCoordinationStatuses.Cancelled);
        var reports = stopped.Select(s =>
        {
            var turn = s.Turns.Where(t => t.Disposition == "Blocked")
                .OrderByDescending(t => t.Ordinal).FirstOrDefault();
            var source = $"Session {s.Id:D}" + (turn is null ? "" : $", turn {turn.Ordinal} ({turn.Id:D})");
            var reason = s.Status == AgentCoordinationStatuses.Cancelled ? s.FinalSummary : turn?.Content ?? s.FinalSummary;
            return $"{s.Target.DisplayName}'s {s.Subject} is {s.Status.ToLowerInvariant()}. " +
                $"{(string.IsNullOrWhiteSpace(reason) ? "The session gives no reason." : reason)} ({source})";
        });
        return $"{PlanningRecoveryMarker}: Planning is waiting on the following work. " +
            string.Join("\n", reports) + "\nThe Producer owns clarification of the cause and delivery impact.";
    }

    internal static AgentCoordinationArtifactSubmission PlanningArtifact(GameProductionPlanningCycleV1 cycle,
        IReadOnlyList<ArtifactPackageMemberDigest> members) => CollaborationActions.WithDocuments(
            new("video-game.production.planning-cycle.v1", "1.0", cycle.PlanningFingerprint, 1, true,
                JsonSerializer.SerializeToElement(cycle)),
            members.Select(x => new CollaborationDocumentReference(x.ArtifactId, x.AcceptedRevisionId, x.Sha256)).ToArray());

    internal static bool NeedsPlanningDocumentRecovery(AgentCoordinationSession session) =>
        session.SourceKind == "Board" && session.Status == "Failed" &&
        session.FinalSummary?.Contains("capability=platform.artifact-package.read.v1;", StringComparison.Ordinal) == true &&
        !session.Turns.Any(x => x.Artifact?.Payload.TryGetProperty("documentReferences", out _) == true) &&
        !session.Turns.Any(x => x.SpeakerOrganizationUserId == session.Target.OrganizationUserId && x.Artifact is not null);

    internal static bool NeedsPlanningContextRecovery(AgentCoordinationSession session) =>
        session.SourceKind == "Board" && session.WorkContext is null && session.Status == "Blocked" &&
        session.Turns.Any(x => x.SpeakerOrganizationUserId == session.Target.OrganizationUserId &&
            x.Disposition == "Blocked" && x.Content == "Planning requires the exact workstream and planning fingerprint.") &&
        !session.Turns.Any(x => x.SpeakerOrganizationUserId == session.Target.OrganizationUserId && x.Artifact is not null);

    internal static bool NeedsPlanningFormatRecovery(AgentCoordinationSession session) =>
        session.SourceKind == "Board" && session.Status == "Blocked" &&
        session.Turns.Any(x => x.SpeakerOrganizationUserId == session.Target.OrganizationUserId &&
            x.Disposition == "Blocked" && x.Content == "Technical planning returned invalid JSON; revise the proposal.") &&
        !session.Turns.Any(x => x.SpeakerOrganizationUserId == session.Target.OrganizationUserId && x.Artifact is not null);
    internal static bool IsTechnicalPlanningGenerationBlock(AgentCoordinationSession session) =>
        session.SourceKind == "Board" && session.Status == "Blocked" &&
        session.Turns.Any(x => x.SpeakerOrganizationUserId == session.Target.OrganizationUserId &&
            x.Disposition == "Blocked" && x.Content.StartsWith(
                "Technical planning could not produce a valid proposal after ", StringComparison.Ordinal) ||
            x.SpeakerOrganizationUserId == session.Target.OrganizationUserId && x.Disposition == "Blocked" &&
            (x.Content.StartsWith(GeneratorFailureCode, StringComparison.Ordinal) ||
             x.Content.StartsWith("Progressive planning is blocked;", StringComparison.Ordinal) ||
             x.Content.StartsWith("Page failed after three attempts:", StringComparison.Ordinal)));

    internal static string TechnicalPlanningBlockDescription(AgentCoordinationSession session) =>
        $"{PlanningRecoveryMarker}: [csweet.planning.generator] C-Sweet technical issue: Technical Director planning generation or validation failed. " +
        "Escalate through the reporting manager to the CEO for a C-Sweet code correction. A creative decision cannot repair the generator. " +
        "No retry is confirmed. Specialist diagnostic: " + session.Turns.Last(x =>
            x.SpeakerOrganizationUserId == session.Target.OrganizationUserId && x.Disposition == "Blocked").Content;
    internal static bool NeedsCompactPlanningRecovery(AgentCoordinationSession session) =>
        IsTechnicalPlanningGenerationBlock(session) &&
        session.Turns.Any(x => x.SpeakerOrganizationUserId == session.Target.OrganizationUserId &&
            x.Disposition == "Blocked" && x.Content.StartsWith(
                "Technical planning could not produce a valid proposal after two attempts.", StringComparison.Ordinal)) &&
        !session.Turns.Any(x => x.SpeakerOrganizationUserId == session.Target.OrganizationUserId && x.Artifact is not null);
    internal static bool NeedsDesignerHierarchyRecovery(AgentCoordinationSession session)
    {
        if (session.SourceKind != "Board" || session.Status != "Completed") return false;
        var artifact = session.Turns.LastOrDefault(x => x.SpeakerOrganizationUserId == session.Target.OrganizationUserId)
            ?.Artifact;
        if (artifact is not { IsFinalPage: true, Type: "video-game.production.designer-backlog-proposal.v1" })
            return false;
        var proposal = artifact.Payload.Deserialize<GameDesignerBacklogProposalV1>();
        return proposal?.PlayerOutcomes.Any(x => x.WorkItemTypeKey == VideoGameWorkItemTypeKeys.Feature &&
            string.IsNullOrWhiteSpace(x.ParentProposalKey)) == true;
    }
    internal static bool NeedsTechnicalHierarchyRecovery(AgentCoordinationSession session)
    {
        if (session.SourceKind != "Board" || session.Status != "Completed") return false;
        var artifact = session.Turns.LastOrDefault(x => x.SpeakerOrganizationUserId == session.Target.OrganizationUserId)
            ?.Artifact;
        if (artifact is not { IsFinalPage: true, Type: "video-game.production.technical-delivery-proposal.v1" })
            return false;
        var proposal = artifact.Payload.Deserialize<GameTechnicalDeliveryProposalV1>();
        if (proposal is null) return false;
        var byKey = proposal.DeliveryItems.ToDictionary(x => x.ProposalKey, StringComparer.Ordinal);
        var stories = new HashSet<string>([VideoGameWorkItemTypeKeys.Feature, VideoGameWorkItemTypeKeys.Content],
            StringComparer.Ordinal);
        if (ReadProgressiveEvidence(artifact) is { Adaptive: true, Phase: "Outline" or "Direction" } &&
            proposal.DeliveryItems.All(x => x.WorkItemTypeKey == VideoGameWorkItemTypeKeys.Milestone)) return false;
        return !proposal.DeliveryItems.Any(x => stories.Contains(x.WorkItemTypeKey)) ||
            proposal.DeliveryItems.Any(x => x.WorkItemTypeKey switch
            {
                VideoGameWorkItemTypeKeys.Milestone => x.ParentProposalKey is not null,
                VideoGameWorkItemTypeKeys.Feature or VideoGameWorkItemTypeKeys.Content =>
                    x.ParentProposalKey is null || !byKey.TryGetValue(x.ParentProposalKey, out var parent) ||
                    parent.WorkItemTypeKey != VideoGameWorkItemTypeKeys.Milestone,
                _ => x.ParentProposalKey is null || !byKey.TryGetValue(x.ParentProposalKey, out var parent) ||
                    !stories.Contains(parent.WorkItemTypeKey)
            });
    }

    private static string[] ReplyTypes(string? requestType) => requestType switch
    {
        "video-game.production.planning-cycle.v1" =>
            ["video-game.production.technical-delivery-proposal.v1", "video-game.production.designer-backlog-proposal.v1"],
        "video-game.sprint.review.v1" => ["video-game.sprint.review-received.v1"],
        "video-game.design.consult.v1" => ["video-game.design.advice.v1"],
        "video-game.production.role-estimate-request.v1" =>
            ["video-game.production.role-estimate-capacity-proposal.v1"],
        "video-game.production.qa-readiness-request.v1" =>
            ["video-game.production.qa-sprint-readiness-assessment.v1"],
        _ => []
    };

    private static bool IsPlanningRequest(string? type) => ReplyTypes(type).Length > 0;

    private static AgentCoordinationTurnResult HandlePlanningReply(AgentCoordinationTurnRequest request)
    {
        var reply = request.Transcript.LastOrDefault(x => x.SpeakerOrganizationUserId == request.Counterpart.OrganizationUserId);
        if (reply?.Disposition == "Blocked")
            return AgentCoordinationTurnResult.Blocked($"Specialist planning requires resolution: {reply.Content}");
        var cycle = request.Transcript.Last(x => x.SpeakerOrganizationUserId == request.Self.OrganizationUserId &&
            IsPlanningRequest(x.Artifact?.Type)).Artifact!;
        if (request.WorkContext is not null && ReadDeferral(cycle, reply?.Artifact) is not null)
            return AgentCoordinationTurnResult.Completed("Technical planning advice received. The Story remains unpublished.");
        if (request.WorkContext is null || reply?.Artifact is not { IsFinalPage: true } proposal ||
            proposal.Key != cycle.Key || !ReplyTypes(cycle.Type).Contains(proposal.Type))
            return AgentCoordinationTurnResult.Blocked("Planning needs a complete specialist proposal bound to the requested cycle and project context.");
        return AgentCoordinationTurnResult.Completed("Specialist planning proposal received. The owning commitment will validate scope, provenance, estimates, staffing and readiness before advancing work; receipt does not approve hiring or delivery.");
    }
}
