using System.Text.Json;
using System.Text.RegularExpressions;
using CSweet.WorkManagement.Contracts;
using TicketConversations;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    // Older technical drafts sometimes name the scaffold input only in the brief.
    // Defer those consumers to the next selection. Explicit graph edges already
    // permit safe same-sprint scheduling by the orchestrator.
    private static bool ConsumesScaffold(WorkItem item) =>
        item.ParentItemId.HasValue && item.Planning is { DeliveryKind: "Code" } plan &&
        plan.Requirements.Any(r => Regex.IsMatch(r,
            @"\b(consumes?|rely(?:ing)? on|depends? on|requires?|using|uses?)\s+(?:the\s+)?(?:pinned\s+)?scaffold\s+(?:ticket|increment)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));

    private static bool ProvidesScaffold(WorkItem item) =>
        item.Planning is { DeliveryKind: "Code" } plan &&
        item.Title.Contains("scaffold", StringComparison.OrdinalIgnoreCase) &&
        plan.Requirements.Any(r => r.Contains("package-lock.json", StringComparison.OrdinalIgnoreCase));

    internal static bool WaitingForScaffold(WorkItem item, IReadOnlyList<WorkItem> all)
    {
        if (!ConsumesScaffold(item)) return false;
        return all.Any(x => x.Id != item.Id && x.ParentItemId == item.ParentItemId &&
            x.Status is not ("Done" or "Completed" or "Cancelled") && ProvidesScaffold(x) &&
            !item.Planning!.DependencyItemIds.Contains(x.Id) &&
            !x.Planning!.DependencyItemIds.Contains(item.Id));
    }

    // Reconsider only the unchanged implementation after the precise missing
    // input has landed. Other replacement requests continue to management.
    internal static RetryWorkStageExecutionRequest? IntegratedScaffoldRetry(WorkBoardDetail board,
        WorkSprintExecutionResponse run, WorkItemExecutionResponse stopped, WorkStageExecutionResponse stage,
        IReadOnlyList<WorkItemComment> comments)
    {
        if (run.BoardId != board.Board.Id || run.Status != "Active" ||
            stage is not { StageKey: "specialist-execution", AttemptCount: 1, MaximumAttempts: > 1,
                AssignmentRevision: > 0, LatestOutcome: { Disposition: "Blocked" } latest } ||
            latest.StageExecutionId != stage.Id || latest.AttemptId == Guid.Empty ||
            ReplacementDiscussionEscalation(run.BoardId, stopped, stage, comments) is null) return null;
        var item = board.Items.SingleOrDefault(x => x.Id == stopped.WorkItemId);
        if (item is not { Status: "Blocked", Delivery: { DeliveryKind: "Code", DeliveryPlanId: not null } delivery } ||
            item.SprintId != run.SprintId || !ConsumesScaffold(item) || string.IsNullOrWhiteSpace(delivery.BaseBranch)) return null;
        var wait = latest.Output.Deserialize<Discussion.ResponseWait>(JsonSerializerOptions.Web)!;
        var question = comments.Single(c => c.Id == wait.CommentId);
        var reply = comments.Single(c => c.Kind == "discussion.reply" && c.AuthorSubjectId == wait.RespondingInstallationId &&
            c.CausationId == Discussion.Correlation(wait.CommentId, wait.CommentRevision));
        if (!wait.RequiresRevision || !question.Body.Contains($"(planning revision {item.PlanningRevision})", StringComparison.Ordinal) ||
            !reply.Body.Contains("unchanged criteria", StringComparison.OrdinalIgnoreCase) ||
            !reply.Body.Contains("unchanged deliverables", StringComparison.OrdinalIgnoreCase)) return null;
        var siblings = board.Items.Where(x => x.Id != item.Id && x.ParentItemId == item.ParentItemId &&
            x.SprintId == run.SprintId && x.Status is "Completed" or "Done" && ProvidesScaffold(x) &&
            x.Delivery?.DeliveryPlanId == delivery.DeliveryPlanId && x.Delivery.RepositoryId == delivery.RepositoryId &&
            x.Delivery.BaseBranch == delivery.BaseBranch).Take(2).ToArray();
        if (siblings is not [var scaffold]) return null;
        var source = run.Items.SingleOrDefault(i => i.WorkItemId == scaffold.Id);
        if (source?.Status != "Completed") return null;
        var current = source.Stages.Where(s => s.Traversal == source.Traversal && s.Status == "Completed").ToArray();
        var author = current.SingleOrDefault(s => s.StageKey == "specialist-execution");
        var branch = $"csweet/task/{scaffold.Id:N}/r{author?.AssignmentRevision}";
        if (author?.AssignmentRevision is not > 0 || !question.Body.Contains(branch, StringComparison.Ordinal) ||
            !reply.Body.Contains(branch, StringComparison.Ordinal) ||
            !current.Any(s => s.StageKey == "task-integration" && s.LastOutcomeCode == "merged")) return null;
        var qa = current.SingleOrDefault(s => s.StageKey == "quality");
        if (qa?.LatestOutcome is not { Disposition: "Completed", OutcomeCode: "passed" } accepted ||
            accepted.StageExecutionId != qa.Id || qa.UpdatedAt <= stage.UpdatedAt ||
            accepted.Evidence.Where(e => e.Kind == "commit").ToArray() is not [{ Value: var commit }] ||
            commit.Length != 40 || !commit.All(Uri.IsHexDigit)) return null;
        return new(run.BoardId, run.Id, stage.Id, $"producer-scaffold:{stage.Id:N}:{accepted.AttemptId:N}",
            $"The missing scaffold from {source.ItemIdentifier} was integrated and independently tested at {commit}. " +
            "Resume the original deliverable and criteria unchanged. Preserve the checkpoint and your contract files. " +
            "Fetch the current Story branch and verify it includes that commit. If your base predates it, bring only the missing tracked scaffold inputs from that exact commit into the workspace without overwriting your changes. " +
            "Do not invent another toolchain, merge or rewrite history. Run clean restore, strict typecheck, focused tests and all original checks. Stop on conflicts or a changed requirement.")
            { ExpectedAssignmentRevision = stage.AssignmentRevision };
    }
}
