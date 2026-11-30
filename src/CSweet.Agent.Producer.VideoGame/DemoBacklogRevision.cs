using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    private static bool ValidPivotGraph(FeedbackAssessment a, IReadOnlyList<WorkItem> work)
    {
        if (a.Retire is null || a.Dependencies is null) return false;
        if (a.Retire.Length == 0 && a.Dependencies.Length == 0) return true;
        if (a.Disposition != "pivot" || a.Retire.Any(t => !a.Tickets.Contains(t))) return false;
        var named = work.Where(w => w.Identifier != null && a.Tickets.Contains(w.Identifier)).ToDictionary(w => w.Identifier!);
        if (a.Retire.Any(t => named[t].Status is "Completed" or "Done")) return false;
        var retired = a.Retire.Select(t => named[t].Id).ToHashSet();
        if (a.Dependencies.DistinctBy(d => (d.Ticket, d.Remove)).Count() != a.Dependencies.Length) return false;
        foreach (var change in a.Dependencies)
        {
            if (!named.TryGetValue(change.Ticket, out var item) || !named.TryGetValue(change.Remove, out var old) ||
                retired.Contains(item.Id) || item.Planning == null || !item.Planning.DependencyItemIds.Contains(old.Id) ||
                change.ReplaceWith is { } replacement && (!named.TryGetValue(replacement, out var next) ||
                    retired.Contains(next.Id) || next.Id == item.Id || next.Id == old.Id)) return false;
        }
        return work.Where(w => w.Status is not ("Cancelled" or "Completed" or "Done") && !retired.Contains(w.Id)).All(w =>
            !(w.ParentItemId is Guid parent && retired.Contains(parent)) &&
            (w.Planning?.DependencyItemIds ?? []).Where(retired.Contains).All(id =>
                a.Dependencies.Any(d => named[d.Ticket].Id == w.Id && named[d.Remove].Id == id)));
    }

    // Apply only the accepted graph delta. Every operation re-reads its board and uses the platform revision guard.
    private static async Task<string> ApplyDemoBacklogAsync(Guid project, AssessedFeedback feedback, Guid decision,
        AgentRuntimeContext context, CancellationToken ct)
    {
        var a = feedback.Assessment;
        var basis = feedback.Affected.ToDictionary(t => t.Identifier);
        var boards = (await context.Platform.Work.ListBoardsAsync(cancellationToken: ct)).Where(b => b.WorkstreamId == project && !b.IsArchived).ToArray();
        var work = new List<WorkItem>();
        foreach (var b in boards) work.AddRange((await context.Platform.Work.ReadBoardAsync(b.Id, ct)).Items);
        var byId = work.ToDictionary(w => w.Id);
        var edits = a.Dependencies.GroupBy(d => d.Ticket).ToDictionary(g => g.Key, g => g.ToArray());
        var retired = a.Retire.Select(t => basis[t].Id).ToHashSet();
        var touched = a.Retire.Union(edits.Keys).Select(t => basis[t]).ToArray();
        var plans = await ReadProjectDeliveryHistoryAsync(project, context, ct);
        var pending = new List<string>();
        foreach (var t in touched)
        {
            if (!boards.Any(b => b.Id == t.BoardId && b.ManagerOrganizationUserId.ToString() == context.Identity?.EmployeeId) ||
                !byId.TryGetValue(t.Id, out var current)) return "Board ownership or visibility changed. Gabriel must reconcile the scope.";
            if (current.Status == "Cancelled" && retired.Contains(t.Id)) continue;
            if (!retired.Contains(t.Id) && (current.SprintId.HasValue || current.Delivery != null ||
                    current.Status is not ("Open" or "Planned" or "Ready" or "Backlog")) ||
                plans.Any(p => p.Status is "Active" or "Paused" or "Promoting" && p.Scopes.Any(s => s.ItemId == t.Id || s.ChildIds.Contains(t.Id) || s.PredecessorItemIds.Contains(t.Id) || s.TicketWorkflow?.TicketId == t.Id)))
                pending.Add(t.Identifier);
            var alreadyRevised = current.PlanningRevision == t.PlanningRevision + 1 && current.Planning != null &&
                edits.TryGetValue(t.Identifier, out var changes) && changes.All(d =>
                    !current.Planning.DependencyItemIds.Contains(basis[d.Remove].Id) &&
                    (d.ReplaceWith == null || current.Planning.DependencyItemIds.Contains(basis[d.ReplaceWith].Id)));
            if (current.PlanningRevision != t.PlanningRevision && !alreadyRevised)
                return $"{t.Identifier} changed since the impact assessment. Gabriel must rebase the scope change.";
        }
        var pinned = plans.Where(p => feedback.AffectedPlans.Any(f => f.Id == p.Id) &&
            (p.Status == "Completed" || p.Status is "Active" or "Paused" or "Promoting" && p.Scopes.Any(s =>
                touched.Any(t => s.ItemId == t.Id || s.ChildIds.Contains(t.Id) || s.PredecessorItemIds.Contains(t.Id) || s.TicketWorkflow?.TicketId == t.Id)))).ToArray();
        if (pinned.Length > 0)
            return await PrepareDemoSuccessorAsync(project, feedback, decision, pinned, context, ct);
        if (pending.Count > 0) return $"Gabriel needs a checkpoint for {string.Join(", ", pending)} before applying the approved graph change.";
        if (touched.Length == 0) return "The revised production brief is accepted.";
        if (work.Where(w => !retired.Contains(w.Id) && w.Status is not ("Cancelled" or "Completed" or "Done")).Any(w =>
            w.ParentItemId is Guid p && retired.Contains(p) || (w.Planning?.DependencyItemIds ?? []).Any(id => retired.Contains(id) &&
                !(w.Identifier is { } key && edits.TryGetValue(key, out var changes) && changes.Any(d => basis[d.Remove].Id == id)))))
            return "New work depends on an item proposed for retirement. Gabriel must reassess that dependency.";
        var revisions = new List<ReviseWorkItemPlanningRequest>();
        var retirements = new List<TransitionWorkItemRequest>();
        foreach (var (name, changes) in edits)
        {
            var t = basis[name];
            var current = await context.Platform.Work.ReadItemAsync(new(t.BoardId, t.Id), ct);
            if (current.SprintId.HasValue || current.Delivery != null) return $"{name} entered delivery. Gabriel must reassess the active assignment.";
            if (current.PlanningRevision != t.PlanningRevision) continue;
            var planning = current.Planning!;
            var ids = planning.DependencyItemIds.Except(changes.Select(d => basis[d.Remove].Id))
                .Union(changes.Where(d => d.ReplaceWith != null).Select(d => basis[d.ReplaceWith!].Id)).ToArray();
            revisions.Add(new(t.BoardId, t.Id, current.Title, current.Description, current.ParentItemId,
                planning with { DependencyItemIds = ids }, current.Revision, t.PlanningRevision, $"demo-dependencies:{decision:N}:{t.Id:N}")
                { ProposalProvenance = current.ProposalProvenance, AccountableOrganizationUserId = current.AccountableOrganizationUserId });
        }
        var outstanding = retired.ToHashSet();
        while (outstanding.Count > 0)
        {
            var leaves = outstanding.Where(id => !outstanding.Any(other => byId[other].ParentItemId == id ||
                (byId[other].Planning?.DependencyItemIds.Contains(id) ?? false))).ToArray();
            if (leaves.Length == 0) return "The affected work contains a dependency cycle. Gabriel owns reconciling the plan.";
            foreach (var id in leaves)
            {
                var t = touched.Single(x => x.Id == id);
                var current = await context.Platform.Work.ReadItemAsync(new(t.BoardId, id), ct);
                if (current.Status != "Cancelled")
                {
                    if (current.PlanningRevision != t.PlanningRevision || current.Status is "Completed" or "Done")
                        return $"{t.Identifier} entered a new revision or assignment. Gabriel must reassess it.";
                    retirements.Add(new(t.BoardId, id, current.Revision, $"demo-retire:{decision:N}:{id:N}"));
                }
                outstanding.Remove(id);
            }
        }
        if (revisions.Count + retirements.Count > 0)
        {
            try
            {
                await context.Platform.InvokeAsync<ApplyPlanningChangeSet, PlanningChangeSetResult>(WorkManagementCapabilityNames.PlanningChangeSetV1,
                    new(project, revisions, retirements, $"demo-change-set:{decision:N}"), ct);
            }
            catch (PlatformCapabilityException e) when (e.Message.Contains("checkpoint this lease", StringComparison.Ordinal) ||
                e.Message.Contains("outstanding execution result", StringComparison.Ordinal))
            {
                foreach (var t in touched.Where(t => retired.Contains(t.Id) && byId[t.Id].SprintId.HasValue))
                    await context.Platform.Work.CommentAsync(new(t.BoardId, t.Id, $"Gabriel requests a checkpoint before the production revision. {e.Message}",
                        $"demo-stop:{decision:N}:{t.Id:N}"), ct);
                return "The approved change is waiting for the assigned worker's checkpoint or outstanding execution result.";
            }
        }
        return $"Gabriel applied the accepted production revision. Updated dependencies on {edits.Count} tickets and retired {retired.Count} tickets.";
    }

    private sealed record DemoSuccessor(Guid Id, Guid Ticket, Guid[] PreviousPlans);

    private static async Task<string> PrepareDemoSuccessorAsync(Guid project, AssessedFeedback feedback, Guid decision,
        IReadOnlyList<WorkDeliveryPlanResponse> predecessors, AgentRuntimeContext context, CancellationToken ct)
    {
        var template = predecessors.OrderByDescending(p => p.UpdatedAt).SelectMany(p => p.Scopes)
            .FirstOrDefault(s => s.BoardId == feedback.BoardId && s.TicketWorkflow?.Steps.Any(step => step.Handler == "quality") == true);
        if (template?.TicketWorkflow == null || !Guid.TryParse(context.Identity?.EmployeeId, out var manager) ||
            predecessors.Any(p => p.ManagerOrganizationUserId != manager || !feedback.AffectedPlans.Contains(new(p.Id, p.ScopeRevision))))
            return "Gabriel needs the current workflow declaration, its independent QA assignment and its approved scope revision to prepare successor delivery.";
        var key = $"demo-successor:{decision:N}";
        var receipt = await DurableWorkHandoff.GetOrCreateAsync(key, "game.demo-successor.v1", async () =>
        {
            var previous = predecessors.Select(p => p.Id).Order().ToArray();
            var retired = feedback.Affected.Where(t => feedback.Assessment.Retire.Contains(t.Identifier)).Select(t => t.Id).ToHashSet();
            var oldGates = predecessors.SelectMany(p => p.Scopes).Select(s => s.TicketWorkflow?.TicketId).ToHashSet();
            var inputs = feedback.Affected.Where(t => t.BoardId == feedback.BoardId && !retired.Contains(t.Id) && !oldGates.Contains(t.Id))
                .Select(t => t.Id).Distinct().Order().ToArray();
            var steps = template.TicketWorkflow.Steps.Where(s => s.Handler is "quality" or "acceptance").ToArray();
            // These tickets retain their previous delivery ownership. The new gate waits on them as predecessors.
            var workflow = new WorkItemWorkflowDefinition(steps);
            var planning = new WorkItemPlanningSpecification([feedback.Assessment.NextStep],
                [$"Verify the approved change in a playable candidate: {feedback.Words}"])
                { DependencyItemIds = inputs, Workflow = workflow };
            var history = string.Join(", ", previous);
            var ticket = await context.Platform.Work.CreateItemAsync(new(feedback.BoardId, "Verify the revised game demo",
                $"Successor of {history}. Owner decision {decision:D}. Original demo {feedback.BuildId:D}.\n{feedback.Assessment.NextStep}",
                "Task", WorkPriorities.High, null, null, null, key + ":ticket") { TypeKey = WorkItemTypeKeys.WorkflowTicketV1,
                Planning = planning, AccountableOrganizationUserId = manager }, ct);
            var declaration = new WorkDeliveryTicketWorkflow(ticket.Id, steps);
            var branches = predecessors.SelectMany(p => p.Branches).GroupBy(b => b.RepositoryId).Select(g =>
            {
                var branch = g.Last();
                return branch with { Scope = WorkExecutionScopes.Ticket, ItemId = ticket.Id, SourceBranch = branch.TargetBranch, TargetBaseBranch = null };
            }).ToArray();
            var successor = await context.Platform.Work.ConfigureDeliveryPlanAsync(new(project, "Revised playable demo", manager, [], branches, [],
                key + ":plan") { TicketWorkflows = [declaration] }, ct);
            return new DemoSuccessor(successor.Id, ticket.Id, previous);
        }, context, ct);
        if (predecessors.All(p => p.Status == "Completed"))
        {
            var journal = (await context.Platform.ReadOperatingStateAsync<DemoJournal>(DemoKey(project), ct))?.Payload;
            var candidate = journal?.Demos.LastOrDefault(d => d.BoardId == feedback.BoardId && d.BuildId != feedback.BuildId &&
                d.FeedbackIds.Contains(feedback.MessageId));
            if (candidate != null)
            {
                var plan = (await ReadProjectDeliveryHistoryAsync(project, context, ct)).Single(p => p.Id == receipt.Id);
                if (plan.Status is "Active" or "Completed") return $"Successor delivery plan {plan.Id:D} is {plan.Status}.";
                var board = await context.Platform.Work.ReadBoardAsync(feedback.BoardId, ct);
                var gate = board.Items.SingleOrDefault(t => t.Id == receipt.Ticket);
                if (plan.Status == "Draft" && plan.ManagerOrganizationUserId == manager && board.Board.ManagerOrganizationUserId == manager &&
                    gate?.Planning is { Workflow: not null } planning && planning.DependencyItemIds.All(input => board.Items.Any(t =>
                        t.Id == input && t.Status is "Completed" or "Done")))
                {
                    var build = (await context.Platform.ReadBuildsAsync(new(candidate.BuildId, project), ct)).SingleOrDefault();
                    var evaluation = (await context.Platform.ReadEvaluationSessionsAsync(new(candidate.EvaluationId, project), ct)).SingleOrDefault();
                    var checks = await context.Platform.ReadValidationsAsync(new(BuildId: candidate.BuildId, WorkstreamId: project), ct);
                    if (build?.WorkstreamId == project && build.SourceRevision == candidate.Commit && build.Provenance?.SourceRevision == candidate.Commit &&
                        build.Status == DeliveryBuildStatuses.Succeeded && evaluation?.Status == "Completed" && evaluation.BuildId == candidate.BuildId &&
                        evaluation.WorkstreamId == project && evaluation.Evidence.Any(e => e.ResourceId == candidate.BuildId && e.Digest == candidate.Commit && e.Status == "Passed") &&
                        checks.All(c => c.WorkstreamId == project && c.BuildId == candidate.BuildId && c.Status is not ("Failed" or "Blocked")))
                    {
                        await context.Platform.Work.CommentAsync(new(feedback.BoardId, gate.Id,
                            $"Review build {candidate.BuildId:D}, commit {candidate.Commit}, against the approved change: {feedback.Words}",
                            $"{key}:candidate:{candidate.BuildId:N}"), ct);
                        var activated = await context.Platform.Work.ControlDeliveryPlanAsync(new(plan.Id, plan.Revision, "activate", key + ":activate"), ct);
                        return $"Successor delivery plan {activated.Id:D} is {activated.Status}.";
                    }
                }
            }
        }
        return $"Gabriel prepared successor delivery plan {receipt.Id:D} for the revised demo. The previous delivery stays available. " +
            "The successor awaits the revised implementation, current staffing and readiness review.";
    }
}
