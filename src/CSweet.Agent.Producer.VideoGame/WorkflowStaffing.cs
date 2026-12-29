using System.Text.Json;
using CrosswiredStudios.VideoGame.AgentKit;
using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    private const string WorkflowRecoveryPrefix = "producer-workflow-recovery:";

    internal static IReadOnlyList<WorkTechnicalDelegationRecommendation> WorkflowRequirements(WorkOrchestrationPolicyRevision policy)
    {
        var reachable = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(policy.InitialStageKey);
        while (pending.TryPop(out var key))
            if (reachable.Add(key))
                foreach (var edge in policy.Transitions.Where(x => x.FromStageKey == key)) pending.Push(edge.ToStageKey);
        return policy.Stages.Where(s => reachable.Contains(s.Key) && s.StageType == "AgentExecution")
            .Select(s => new WorkTechnicalDelegationRecommendation(s.Key, s.Key switch
            {
                "technical-review" or "merge-decision" => "game-technical-director",
                "quality" => "game-quality-assurance",
                "development" => "software-developer",
                "specialist-execution" => "game-engineer",
                _ => throw new InvalidOperationException($"The Producer needs an explicit role mapping for workflow stage '{s.Key}'.")
            }, ["work.execution.run"], null, true, $"Required by the approved workflow: {s.Name}."))
            .ToArray();
    }

    internal static IReadOnlyList<WorkStageAssignment> PreserveStartedAssignments(WorkItem ticket,
        IReadOnlyList<WorkStageAssignment> proposed, WorkItemExecutionResponse? execution)
    {
        if (execution is null) return proposed;
        var started = execution.Stages.Where(s => s.AttemptCount > 0 || s.Status is not ("Pending" or "Blocked"))
            .Select(s => s.StageKey).ToHashSet(StringComparer.Ordinal);
        return proposed.Where(a => !started.Contains(a.StageKey))
            .Concat(ticket.StageAssignments.Where(a => started.Contains(a.StageKey))).ToArray();
    }

    // Re-read board, roster and execution for every recovery. An event is a wake hint,
    // never a grant to change ownership. Host revision checks arbitrate dispatch races.
    internal static async Task<string?> StaffWorkflowAsync(WorkBoardSummary board, AgentTeamContext roster,
        string profileDigest, AgentRuntimeContext context, CancellationToken token, Guid? readinessSprintId = null)
    {
        if (board.ManagerOrganizationUserId is not { } manager || manager.ToString() != context.Identity?.EmployeeId || board.WorkstreamId is not { } project)
            return "Workflow staffing requires the current board manager and project.";
        var configured = await context.Platform.Work.ConfigureProfileOrchestrationAsync(new(project, board.Id,
            board.Revision, profileDigest, $"producer-profile:{project:N}:{profileDigest}"), token);
        var requirements = WorkflowRequirements(configured.Policy);
        var detail = await context.Platform.Work.ReadBoardAsync(board.Id, token);
        if (configured.Policy.Stages.Any(x => x.Key == "task-integration"))
        {
            var repositories = await context.Platform.SourceControl.ListTeamRepositoryOptionsAsync(new(board.TeamId!.Value), token);
            const string ambiguousRepository = "Select explicit repository bindings for the code in this increment; multiple authorized repositories are available.";
            var repository = repositories.Count == 1 ? repositories[0] : null;
            HashSet<Guid>? staffingStories = null;
            try
            {
                await RepairQaReportPlanningAsync(board, context, token);
                var portfolio = await context.Platform.ReadOperatingStateAsync<ProducerOperatingState>(ProjectStateKeys.Portfolio("producer"), token);
                if (portfolio?.Payload.PlanningCycles.TryGetValue(project, out var cycle) == true && cycle.Progressive is not null)
                {
                    var plans = await ReadProjectDeliveryHistoryAsync(project, context, token);
                    // A correction already has authoritative delivery and staffing bindings.
                    // Rebuilding the original increment would select completed siblings as well.
                    var validating = plans.Where(p => HierarchicalProjectDelivery.IsValidatingRelease(p, board.Id) ||
                        cycle.AdaptivePlanning && p.ManagerOrganizationUserId == manager &&
                        HierarchicalProjectDelivery.HasUnboundReview(p, board.Id)).ToArray();
                    var pinned = plans.Except(validating).Where(p => p.Status is "Active" or "Paused" or "Draft").ToArray();
                    if (pinned.Length > 1 && HasBoundCorrectiveScope(detail, pinned, readinessSprintId)) return null;
                    if (cycle.AdaptivePlanning)
                    {
                        if (pinned.Length > 1) return "Reconcile the multiple pending delivery plans.";
                        if (pinned.SingleOrDefault() is { Status: "Active" } currentPlan)
                            await ReconcileAppliedScopeInputsAsync(board.Id,currentPlan,context,token);
                        var completed = AcceptedIncrements(plans).SelectMany(p => StoryScopeIds(p.Scope)).ToHashSet();
                        var sprintsForPlan = pinned.Length == 0 ? await context.Platform.Work.ListSprintsAsync(board.Id, token) : [];
                        var committed = sprintsForPlan.Where(s => s.Status == "Active" || s.Status == "Planned" && s.CapacityPoints > 0)
                            .Select(s => s.Id).ToHashSet();
                        if (pinned.Length == 0 && committed.Count == 0) return null;
                        var demoJournal = pinned.Length == 0
                            ? (await context.Platform.ReadOperatingStateAsync<DemoJournal>(DemoKey(project), token))?.Payload : null;
                        var demoTasks = (demoJournal?.Feedback ?? []).Where(f => f.BoardId == board.Id && f.Assessment.FollowUp != null &&
                            !demoJournal!.Feedback.Any(next => next.ReplacesMessageId == f.MessageId))
                            .Select(f => $"demo-improvement:{f.MessageId:N}").ToHashSet();
                        var demoStories = detail.Items.Where(t => t.SprintId is Guid sprint && committed.Contains(sprint) && t.Status != "Cancelled" &&
                            t.ProposalProvenance is { } source && demoTasks.Contains(source.ProposalItemKey)).Select(t => t.ParentItemId).ToHashSet();
                        var selected = new List<Guid>();
                        if (pinned.Length == 1) selected.AddRange(StoryScopeIds(pinned[0]));
                        else
                        {
                            var parents = detail.Items.Where(t => t.ExecutionMode == WorkItemExecutionModes.Executable &&
                                t.Status != "Cancelled" && t.SprintId is Guid sprint && committed.Contains(sprint))
                                .Select(t => t.ParentItemId).ToHashSet();
                            foreach (var story in detail.Items.Where(s => s.Kind == "Story" && !completed.Contains(s.Id) && parents.Contains(s.Id)))
                            {
                                if (demoStories.Contains(story.Id) ||
                                    story.ProposalProvenance is { } source && cycle.Progressive.DetailedStoryKeys.Contains(source.ProposalItemKey) ||
                                    await PublishedRefinementAsync(story, board.Id, manager, context, token))
                                    selected.Add(story.Id);
                            }
                        }
                        var ids = selected.ToArray();
                        if (ids.Length == 0) return null;
                        staffingStories = ids.ToHashSet();
                        var selectedTasks = detail.Items.Where(t => t.ParentItemId is Guid parent && ids.Contains(parent) &&
                            t.ExecutionMode == WorkItemExecutionModes.Executable && t.Status != "Cancelled");
                        if (repositories.Count > 1 && selectedTasks.Any(t => PlannedDeliveryReview.DeliversCode(t,
                            PrimaryExecutionAssignment(t)?.Requirements?.RequiredRoleKey ?? "game-engineer"))) return ambiguousRepository;
                        await HierarchicalProjectDelivery.PrepareStoryIncrementAsync(project, board.Id, manager, roster,
                            repository?.RepositoryId ?? Guid.Empty, repository?.DefaultBranch ?? "", profileDigest, false, ids, context, token, completeFullyDefinedEpics: true, usePlannedReview: true);
                        return null;
                    }
                    if (repositories.Count > 1) return ambiguousRepository;
                    var accepted = plans.Where(plan => plan.Status == "Completed").SelectMany(plan => plan.EpicItemIds).ToHashSet();
                    // Reconcile the pinned active increment, including while aggregate acceptance
                    // runs after sprint completion. Deferred release work is a separate scope.
                    var active = plans.Except(validating).Where(plan => plan.Status is "Active" or "Paused").ToArray();
                    if (active.Length > 1) return "Multiple active delivery plans require explicit manager reconciliation.";
                    var increments = active.SingleOrDefault()?.EpicItemIds.ToArray() ??
                        DetailedIncrementEpicIds(detail.Items.Where(item => item.ProposalProvenance is not null).ToArray())
                            .Where(id => !accepted.Contains(id) && !validating.Any(p => p.EpicItemIds.Contains(id))).ToArray();
                    if (increments.Length == 0) return "The scope outline is published; the current increment's executable briefs are pending.";
                    await HierarchicalProjectDelivery.PrepareIncrementAsync(project, board.Id, manager, roster,
                        repository?.RepositoryId ?? Guid.Empty, repository?.DefaultBranch ?? "", profileDigest, false, increments, context, token);
                }
                else if (repositories.Count > 1) return ambiguousRepository;
                else
                    await HierarchicalProjectDelivery.PrepareAsync(project, board.Id, manager, roster,
                        repository?.RepositoryId ?? Guid.Empty, repository?.DefaultBranch ?? "", profileDigest, false, context, token);
                return null;
            }
            catch (DeliveryStaffingException gap)
            {
                // Hierarchical staffing used to return before coverage reconciliation,
                // leaving rejected initial proposals untouched forever.
                var current = await context.Platform.Work.ReadBoardAsync(board.Id, token);
                var missing = current.Items.Where(t => t.ExecutionMode == WorkItemExecutionModes.Executable &&
                    t.Status is not ("Done" or "Completed" or "Cancelled") &&
                    (staffingStories is null || t.ParentItemId is Guid parent && staffingStories.Contains(parent)))
                    .SelectMany(t => staffingStories is null ? t.Planning?.DelegationRecommendations ?? [] :
                        MissingSprintStaff(t, roster, manager, true))
                    .Where(d => d.RequiredRoleKey != "manager").ToArray();
                await ProposeCoverageAsync(project, board.Id, roster, missing, context, token);
                if (!gap.RejectedByPlatform) return gap.Message;
                // Retrying the same rejected plan on a timer can never succeed; say so once and back off.
                await EscalateDeliveryRejectionAsync(board, gap.Message, context, token);
                return PlatformRejectionGapPrefix + gap.Message;
            }
        }
        var sprints = await context.Platform.Work.ListSprintsAsync(board.Id, token);
        var executions = new Dictionary<Guid, WorkSprintExecutionResponse>();
        foreach (var sprint in sprints.Where(s => s.Status is "Active" or "Paused"))
        {
            var execution = await context.Platform.Work.ReadOrchestrationAsync(new(board.Id, sprint.Id), token);
            if (execution is null || execution.PolicyRevisionId != configured.Policy.RevisionId)
                return "The active sprint policy differs from the project workflow; manager review is required.";
            executions[sprint.Id] = execution;
        }
        var gaps = new List<string>();
        var missingCoverage = new List<WorkTechnicalDelegationRecommendation>();
        foreach (var ticket in detail.Items.Where(t => t.ExecutionMode == WorkItemExecutionModes.Executable &&
                     t.Planning is not null && t.Status is not ("Done" or "Completed" or "Cancelled") &&
                     (t.SprintId is null || sprints.Any(s => s.Id == t.SprintId && s.Status is "Planned" or "Active" or "Paused"))))
        {
            var execution = ticket.SprintId is { } sprintId && executions.TryGetValue(sprintId, out var active)
                ? active.Items.SingleOrDefault(i => i.WorkItemId == ticket.Id) : null;
            var proposed = RefreshAssignments(ticket, roster, profileDigest, requirements);
            var assignments = PreserveStartedAssignments(ticket, proposed, execution);
            var missing = requirements.Where(r => !assignments.Any(a => a.StageKey == r.StageKey)).ToArray();
            if (missing.Length > 0)
            {
                missingCoverage.AddRange(missing);
                gaps.Add($"{ticket.Title}: assign {string.Join(", ", missing.Select(x => x.StageKey))}");
                continue;
            }
            var changed = JsonSerializer.Serialize(assignments.OrderBy(a => a.StageKey), ManagerJson) !=
                JsonSerializer.Serialize(ticket.StageAssignments.OrderBy(a => a.StageKey), ManagerJson);
            var staffingBlock = execution?.Stages.Any(s => s.StageKey == execution.CurrentStageKey &&
                s.Status == "Blocked" && s.LastError == "staffing.assignment_missing") == true;
            if (!changed && !staffingBlock) continue;
            var key = $"producer-workflow-bind:{ticket.Id:N}:{ticket.Revision}:{roster.Revision}";
            if (ticket.Delivery is not null && ticket.AccountableOrganizationUserId is { } owner)
                await context.Platform.Work.FinalizeItemDeliveryAsync(new(board.Id, ticket.Id, ticket.Delivery,
                    owner, assignments, ticket.Revision, key), token);
            else if (execution is null)
                await context.Platform.Work.RevisePlanningAsync(new(board.Id, ticket.Id, ticket.Title, ticket.Description,
                    ticket.ParentItemId, ticket.Planning!, ticket.Revision, ticket.PlanningRevision, key)
                {
                    ProposalProvenance = ticket.ProposalProvenance,
                    AccountableOrganizationUserId = ticket.AccountableOrganizationUserId ??
                        assignments.FirstOrDefault(a => a.StageKey is "development" or "specialist-execution")?.OrganizationUserId,
                    StageAssignments = assignments
                }, token);
            else gaps.Add($"{ticket.Title}: active work has no approved delivery specification; replan is required.");
        }
        if (missingCoverage.Count > 0)
            await ProposeCoverageAsync(project, board.Id, roster, missingCoverage, context, token);
        return gaps.Count == 0 ? null : string.Join("; ", gaps);
    }

    private static async Task QueueWorkflowRecoveryAsync(WorkBoardSummary board, string profileDigest,
        AgentRuntimeContext context, CancellationToken token)
    {
        if (board.TeamId is not { } team || board.WorkstreamId is not { } project ||
            board.ManagerOrganizationUserId is not { } manager || manager.ToString() != context.Identity?.EmployeeId) return;
        var detail = await context.Platform.Work.ReadBoardAsync(board.Id, token);
        if (!detail.Items.Any(t => t.ExecutionMode == WorkItemExecutionModes.Executable &&
                t.Status is not ("Done" or "Completed" or "Cancelled"))) return;
        var roster = await ReadManagerTeamAsync(team, context, token, project);
        var fingerprint = ProducerPolicyFingerprint.Digest(JsonSerializer.Serialize(new
        {
            board.Id, profileDigest, rosterRevision = roster?.Revision, qaManagerReviewProposalVersion = 3,
            // A prior card for this same board shape may already have completed before a later
            // traversal blocked. Discover pre-upgrade stops without needing the original event.
            verificationRecovery = detail.Items.Any(t => t.Status == "Blocked") ? 2 : 0,
            // Assignment saves and claim metadata must not create a new recovery generation.
            items = detail.Items.OrderBy(t => t.Id).Select(t => new { t.Id, t.PlanningRevision, t.ParentItemId, t.SprintId, t.Status })
        }, ManagerJson));
        var prefix = WorkflowRecoveryPrefix + board.Id.ToString("N") + ":";
        var outstanding = (await context.Platform.PersonalTodo.ListAsync(token)).Boards.SelectMany(b => b.Items)
            .FirstOrDefault(t => t.ArchivedAt is null && t.CorrelationId?.StartsWith(prefix, StringComparison.Ordinal) == true &&
                t.Status is not ("Done" or "Completed" or "Cancelled"));
        if (outstanding?.Wait is not null && outstanding.WorkContext?.SourceFingerprint == fingerprint) return;
        await EnsureCommitmentAsync(outstanding?.CorrelationId ?? prefix + fingerprint[..16],
            "Maintain delivery assignments and recover stopped tickets",
            "Assign every required future stage from the current team. Preserve started work and published commits. " +
            "Recover missing assignments; use bounded retries for known correctable failures and escalate remaining decisions.",
            WorkPriorities.Critical, new(WorkstreamId: project, TeamId: team, BoardId: board.Id,
                SourceFingerprint: fingerprint), context, token);
    }

    private async Task<PersonalTodoResult> ReconcileWorkflowRecoveryAsync(PersonalTodoItem commitment,
        AgentRuntimeContext context, CancellationToken token)
    {
        if (commitment.WorkContext?.BoardId is not { } boardId || commitment.WorkContext.TeamId is not { } team ||
            commitment.WorkContext.WorkstreamId is not { } project)
            return PersonalTodoResult.Blocked("Recovery requires the authoritative board, project and team.");
        var board = (await context.Platform.Work.ReadBoardAsync(boardId, token)).Board;
        if (board.TeamId != team || board.WorkstreamId != project || board.ManagerOrganizationUserId is not { } manager || manager.ToString() != context.Identity?.EmployeeId)
            return PersonalTodoResult.Blocked("The Producer no longer manages this board and team.");
        var workstream = await context.Platform.ReadWorkstreamAsync(new(project), token);
        var roster = await ReadManagerTeamAsync(team, context, token, project);
        if (roster is null) return PersonalTodoResult.RetryLater("The approved team is unavailable.");
        string? gap;
        try
        {
            gap = await StaffWorkflowAsync(board, roster, workstream.ProfileDefinitionDigest ?? "", context, token);
            await RetryCorrectableDeliveryFailuresAsync(board, context, token);
            await EscalateDecisionBlockersAsync(board, context, token);
            await ReviewBoardDeliveriesAsync(board, context, token);
        }
        catch (PlatformCapabilityException refusal) when (IsAccessRefusal(refusal))
        {
            // Missing authority is a management decision, not a crash: raise it once and keep rechecking.
            await EscalateDeliveryAccessAsync(board, workstream.Name, refusal, context, token);
            return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(UnhandledBlockerGrace),
                $"Waiting for project access: the platform denied {refusal.Capability}, so staffing can't continue. " +
                "I raised it to my manager; adding me under Projects → Manage members resolves it.");
        }
        var current = await context.Platform.Work.ReadBoardAsync(boardId, token);
        if (gap is not null || current.Items.Any(t => t.Status is "Blocked" or "Failed"))
        {
            var todos = await context.Platform.PersonalTodo.ListAsync(token);
            var dependency = todos.Boards.SelectMany(b => b.Items).FirstOrDefault(t => t.Id == commitment.Id)?.WorkContext?.DecisionId;
            if (dependency is Guid decisionId)
            {
                var decision = (await context.Platform.ReadDecisionsAsync(new ReadDecisionRequest(WorkstreamId: project), token)).FirstOrDefault(d => d.Id == decisionId);
                if (decision is not null && decision.Status != DecisionStatuses.Decided)
                    return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(UnhandledBlockerGrace),
                        $"Waiting for decision {decision.Id:D}: {decision.Summary}. Its decision-change event resumes this work; the scheduled check recovers missed wakes.",
                        Guid.TryParse(context.Identity?.ManagerEmployeeId, out var owner) ? owner : null);
            }
            return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(StaffingRecheckDelay(gap, UnhandledBlockerGrace)),
                gap is null ? "Remaining blockers require their recorded retry or management decision; recovery will recheck current state."
                    : "Workflow staffing needs attention: " + gap);
        }
        return PersonalTodoResult.Completed("Workflow assignments reconciled; completed work preserved and stopped stages reviewed.");
    }
}
