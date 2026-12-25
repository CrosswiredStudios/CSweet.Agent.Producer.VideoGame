using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    private sealed record PitchTarget(string Kind, Guid BoardId, Guid WorkItemId, Guid StageId,
        Guid AttemptId, ArtifactPackageMemberDigest Source, ArtifactPackageMemberDigest Original);

    private static PitchTarget? PitchQuestion(DecisionRecord? decision)
    {
        if (decision is not { TypeKey: "video-game.management-direction.v1", AuthorityRuleKey: "material-strategy-change",
            TypeData: { ValueKind: JsonValueKind.Object } data } || !data.TryGetProperty("kind", out var kind) ||
            kind.ValueKind != JsonValueKind.String || kind.GetString() != "video-game.pitch-binding-review.v1") return null;
        try { return data.Deserialize<PitchTarget>(JsonSerializerOptions.Web); }
        catch (JsonException) { return null; }
    }

    // Direction, recommendations and free text cannot supply a signed choice. Both the
    // request and the owner come from fresh platform records, never the QA narrative.
    internal static bool IsPitchConfirmation(DecisionRecord decision, Guid project, Guid director, Guid owner,
        Guid board, Guid task, Guid stage, ArtifactPackageMemberDigest source, ArtifactPackageMemberDigest original) =>
        decision is { Status: DecisionStatuses.Decided, SupersededByDecisionId: null, SupersedesDecisionId: not null,
            SelectedOptionId: "use-original-pitch" } && decision.WorkstreamId == project &&
        decision.DecidedByOrganizationUserId == owner && decision.RequestedByOrganizationUserId == director &&
        director != Guid.Empty && owner != Guid.Empty && owner != director &&
        PitchQuestion(decision) is { } target && target.BoardId == board && target.WorkItemId == task &&
        target.StageId == stage && target.AttemptId != Guid.Empty && target.Source == source && target.Original == original &&
        original.ArtifactId != source.ArtifactId && original.TypeKey == "video-game.vision.v1" &&
        decision.Evidence.Any(e => e.Kind == "artifact" && e.ResourceId == original.ArtifactId &&
            e.RevisionId == original.AcceptedRevisionId && e.TypeKey == original.TypeKey && e.Status == "Accepted" &&
            e.Digest == original.Sha256) &&
        decision.Evidence.Any(e => e.Kind == "artifact" && e.ResourceId == source.ArtifactId &&
            e.RevisionId == source.AcceptedRevisionId && e.TypeKey == source.TypeKey && e.Status == "Accepted" &&
            e.Digest == source.Sha256) &&
        decision.Options.Where(o => o.Id == decision.SelectedOptionId).ToArray() is [var chosen] &&
        chosen.Description == $"I confirm my existing CEO approval of the unchanged pitch applies to source {source.ArtifactId:D}, revision {source.AcceptedRevisionId:D}, SHA-256 {source.Sha256}. This is separate from planning approval.";

    private static async Task CheckReturnedPitchAsync(DecisionRecord decision, PitchTarget target,
        AgentRuntimeContext context, CancellationToken token)
    {
        if (decision.Status != DecisionStatuses.Decided || decision.SelectedOptionId != "use-original-pitch" ||
            !Guid.TryParse(context.Identity?.ManagerEmployeeId, out var director) ||
            !Guid.TryParse(context.Identity?.EmployeeId, out var self) || decision.RequestedByOrganizationUserId != director) return;
        var board = (await context.Platform.Work.ListBoardsAsync(cancellationToken: token)).SingleOrDefault(b =>
            b.Id == target.BoardId && b.WorkstreamId == decision.WorkstreamId && b.ManagerOrganizationUserId == self && !b.IsArchived);
        if (board?.TeamId is not Guid team) return;
        var ticket = await context.Platform.Work.ReadItemAsync(new(board.Id, target.WorkItemId), token);
        if (ticket.SprintId is not Guid sprint || ticket.Planning is not { DeliveryKind: "Artifact" } planning) return;
        var execution = await context.Platform.Work.ReadOrchestrationAsync(new(board.Id, SprintId: sprint), token);
        var item = execution?.Items.SingleOrDefault(i => i.WorkItemId == ticket.Id);
        if (execution?.Status != "Active" || item?.Status != "Blocked" ||
            item.Stages.SingleOrDefault(s => s.Id == target.StageId && s.Traversal == item.Traversal && s.StageKey == item.CurrentStageKey)
                is not { Status: "Blocked", StageKey: "specialist-execution", LatestOutcome: { Disposition: WorkExecutionDispositions.Blocked } last } stage ||
            stage.AgentInstallationId?.ToString() != context.InstallationId || last.AttemptId != target.AttemptId ||
            last.Diagnostics?.Contains(WorkExecutionDiagnostics.DecisionRequired) != true ||
            stage.AttemptCount >= stage.MaximumAttempts ||
            await PitchReceiptAsync(planning, decision.WorkstreamId, team, context, token) is not { } receipt ||
            !IsPitchConfirmation(decision, decision.WorkstreamId, director, receipt.Owner, board.Id, ticket.Id, stage.Id, receipt.Source, receipt.Original)) return;
        await context.Platform.Work.RetryBlockedStageAsync(new(board.Id, execution.Id, stage.Id,
            $"returned-pitch:{stage.Id:N}:{decision.Id:N}:{decision.Revision}",
            $"Verify the new decision {decision.Id:D} against the current approved sources and return the result to independent QA.")
            { ExpectedAssignmentRevision = stage.AssignmentRevision }, token);
    }
}
