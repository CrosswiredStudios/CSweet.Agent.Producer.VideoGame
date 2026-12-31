using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;
using CrosswiredStudios.VideoGame.AgentKit;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    private static IReadOnlyList<Guid> RecoveryProjects(AgentRuntimeContext context) =>
        (context.Identity?.ManagedWorkstreams.Select(p => p.WorkstreamId) ?? [])
        .Concat(context.Identity?.AssignedProject is { } assigned ? [assigned.WorkstreamId] : [])
        .Distinct().Take(25).ToArray();

    protected override async Task HandleManagerRecoveryAsync(AgentRuntimeContext context, CancellationToken token)
    {
        foreach (var project in RecoveryProjects(context))
            await ReconcileDeliveryCorrectionAsync(project, context, token);
    }

    // A newly approved project has no delivery access until its board exists, and it cannot hold
    // delivery plans or corrections before then. A denied plan read therefore means there is nothing
    // to reconcile. It must not fail the review that goes on to create the board and its access.
    private async Task ReconcileDeliveryCorrectionAsync(Guid project, AgentRuntimeContext context, CancellationToken token)
    {
        try
        {
            var retainedReviews = new HashSet<Guid>();
            if (await ResumeAssignedRepairAsync(project, context, token, retainedReviews)) return;
            await DeliveryCorrectionCoordinator.ReconcileAvailableAsync(project, context,
                () => CreateDelegationChatClient(context, null, "delivery-correction-source"),
                (request,ct)=>PrepareCorrectiveWorkAsync(request,context,ct),retainedReviews,token);
        }
        catch (PlatformCapabilityException ex) when (ex.Code == PlatformCapabilityErrorCode.Denied &&
            (ex.Capability == "work.delivery.read.v1" ||
             ex.Message.Contains("work.delivery.read.v1", StringComparison.Ordinal)))
        {
        }
    }

    // A paused ancestor must not starve the actionable leaf of a retained
    // correction chain. Reuse the manager's exact binding after an upgrade.
    private async Task<bool> ResumeAssignedRepairAsync(Guid project, AgentRuntimeContext context, CancellationToken ct, HashSet<Guid> retainedReviews)
    {
        if (!Guid.TryParse(context.Identity?.EmployeeId, out var manager)) return false;
        var plans = (await ReadProjectDeliveryHistoryAsync(project, context, ct))
            .Where(p => p.ManagerOrganizationUserId == manager && p.WorkstreamId == project).ToDictionary(p => p.Id);
        var pending = plans.Values.Where(p => p.Status is "Active" or "Paused")
            .SelectMany(p => p.Corrections.Where(c => c.Status != "Completed" && c.OwnerOrganizationUserId == manager)
                .Select(c => (Parent: p, Correction: c))).ToArray();
        foreach (var (parent, unbound) in pending)
            if (parent.Status == "Active" && unbound is { Status: "NeedsPlanning", FollowUpPlanId: null, SourceItemId: null } &&
                unbound.SourceItemIds is not { Count: > 0 } && unbound.RemediationTaskIds is not { Count: > 0 } &&
                await QueueReturnedRefinementAsync(project, manager, unbound, context, ct))
                retainedReviews.Add(unbound.Id);
        if (pending.Any(x => x.Correction.FollowUpPlanId is null)) return pending.Length == retainedReviews.Count;
        foreach (var (parent, correction) in pending)
        {
            if (!plans.TryGetValue(correction.FollowUpPlanId!.Value, out var next) ||
                correction.RemediationTaskIds is not { Count: > 0 } tasks) continue;
            var work = context.Platform.Work;
            if (next.Status == "Completed" || next.Status == "Cancelled" && next.Corrections.Any(c => c.Status == "Completed"))
            {
                await work.CoordinateDeliveryCorrectionAsync(new(parent.Id, correction.Id, correction.Revision,
                    $"correction-finish:{correction.Id:N}:{correction.Revision}"), ct);
                return true;
            }
            if (next.Status is not ("Draft" or "Active")) continue;
            // An older installation may already have consumed the decision event.
            if (next.Status == "Active" && tasks is [var repair] &&
                parent.Executions.Any(e => e.Id == correction.ExecutionId && e.BlockedReason == FailedRestore))
            {
                var decisions = await context.Platform.ReadDecisionsAsync(new(WorkstreamId: project), ct);
                var match = decisions.Where(d => d.Status == DecisionStatuses.Decided &&
                    d.RequestedByOrganizationUserId == manager && d.SupersededByDecisionId == null &&
                    d.TypeKey == "video-game.management-direction.v1" && d.TypeData is { ValueKind: JsonValueKind.Object } data &&
                    data.TryGetProperty("facts", out var facts) && facts.ValueKind == JsonValueKind.Object &&
                    facts.TryGetProperty("workItemId", out var id) && id.ValueKind == JsonValueKind.String &&
                    id.TryGetGuid(out var itemId) && itemId == repair).OrderByDescending(d => d.UpdatedAt).FirstOrDefault();
                if (match != null && await ContinueStoppedDecisionAsync(match.Id, project, context, ct)) return true;
            }
            if (next.Status == "Draft")
            {
                if (correction.Status != "Assigned")
                    await work.CoordinateDeliveryCorrectionAsync(new(parent.Id, correction.Id, correction.Revision,
                        $"correction-confirm:{correction.Id:N}:{correction.Revision}", correction.SourceItemId, next.Id, tasks)
                        { SourceItemIds = correction.SourceItemIds }, ct);
                next = await work.ControlDeliveryPlanAsync(new(next.Id, next.Revision, "activate",
                    $"correction-activate:{correction.Id:N}:{next.Revision}"), ct);
            }
            if (next.Status == "Active")
                await PrepareCorrectiveWorkAsync(new(project, correction.BoardId, correction.Id, next.Id, tasks), context, ct);
            return true;
        }
        return false;
    }

    private static async Task PrepareCorrectiveWorkAsync(WorkCorrectionPreparation request,AgentRuntimeContext context,CancellationToken ct)
    {
        var board=await context.Platform.Work.ReadBoardAsync(request.BoardId,ct);
        if(request.RefinementReason is {} reason) {
            if(board.Board.WorkstreamId!=request.WorkstreamId||board.Board.ManagerOrganizationUserId?.ToString()!=context.Identity?.EmployeeId)
                throw new UnauthorizedAccessException("Corrective refinement needs the current accountable manager.");
            await EnsureCommitmentAsync("producer-corrective-planning:"+request.CorrectionId.ToString("N"),"Refine retained corrective work",
                "Retained correction "+request.CorrectionId+" needs a manager-authored source/workflow decision: "+reason+
                " Preserve findings and approved criteria. Declare the appropriate source bindings and return repairs to the sprint awaiting acceptance.",
                WorkPriorities.High,new(WorkstreamId:request.WorkstreamId,TeamId:board.Board.TeamId,BoardId:request.BoardId,SourceFingerprint:request.CorrectionId.ToString("D")),context,ct);
            return;
        }
        var state=await context.Platform.ReadOperatingStateAsync<ProducerOperatingState>(ProjectStateKeys.Portfolio("producer"),ct);
        if(board.Board.WorkstreamId!=request.WorkstreamId||board.Board.TeamId is not {} team||
            board.Board.ManagerOrganizationUserId?.ToString()!=context.Identity?.EmployeeId||
            state?.Payload.PlanningCycles.TryGetValue(request.WorkstreamId,out var cycle)!=true||cycle?.ReconciledDigest is null)
            throw new InvalidOperationException("The correction needs current manager-owned planning context before sprint preparation.");
        var sprints=await context.Platform.Work.ListSprintsAsync(request.BoardId,ct);
        var ids = request.TaskIds.ToHashSet();
        var pending = board.Items.Where(t => ids.Contains(t.Id) && t.Delivery?.DeliveryPlanId == request.FollowUpPlanId &&
            IsSprintCandidate(t, sprints, ids)).OrderBy(t => t.Id).FirstOrDefault();
        if (pending is null) return; // No new estimation while the linked sprint executes or awaits review.
        var correlation = CorrectionEstimationCorrelation(request.BoardId, cycle.ReconciledDigest,
            sprints.SingleOrDefault(s => s.Status == "AwaitingAcceptance")?.Sequence ?? PlanningSprintSequence(sprints), request.CorrectionId);
        await EnsureCommitmentAsync(correlation,
            "Prepare retained corrective work","Estimate the assigned repairs and verify staffing before returning them to the sprint awaiting acceptance.",
            WorkPriorities.High,new(WorkstreamId:request.WorkstreamId,TeamId:team,BoardId:request.BoardId,WorkItemId:pending.Id,SourceFingerprint:cycle.ReconciledDigest),context,ct);
    }

    internal static string CorrectionEstimationCorrelation(Guid board, string digest, int sequence, Guid correction)
    {
        var identity = $"{SprintEstimationCorrelation(board, digest, sequence)}:correction:{correction:N}";
        // Keep the routing prefix, and retain existing valid keys across upgrades.
        return identity.Length <= 160 ? identity : $"{EstimationCommitmentPrefix}correction:{ProducerPolicyFingerprint.Digest(identity)}";
    }

    private async Task<PersonalTodoResult> ReconcileCorrectivePlanningAsync(PersonalTodoItem item,AgentRuntimeContext context,CancellationToken ct)
    {
        if(item.WorkContext?.WorkstreamId is not {} project||!Guid.TryParse(item.WorkContext.SourceFingerprint,out var id))
            return PersonalTodoResult.Blocked("Corrective planning needs its retained project and correction identity.");
        var plan = (await ReadProjectDeliveryHistoryAsync(project, context, ct))
            .SingleOrDefault(p => p.WorkstreamId == project && p.Corrections.Any(c => c.Id == id));
        var retained = plan?.Corrections.Single(c => c.Id == id);
        if (plan == null || retained == null || retained.BoardId != item.WorkContext.BoardId ||
            plan.ManagerOrganizationUserId.ToString() != context.Identity?.EmployeeId ||
            retained.OwnerOrganizationUserId != plan.ManagerOrganizationUserId)
            return PersonalTodoResult.Blocked("The retained correction needs its current board and accountable manager.");
        if (retained.Status == "Completed")
            return PersonalTodoResult.Completed("The planning decision is already recorded. The current delivery plan owns evidence review.");
        if (plan.Status == "Active" && retained is { Status: "NeedsPlanning", FollowUpPlanId: null, SourceItemId: null } &&
            retained.SourceItemIds is not { Count: > 0 } && retained.RemediationTaskIds is not { Count: > 0 })
            return await RefineUnboundCorrectionAsync(plan, retained, item, context, ct);
        await ReconcileDeliveryCorrectionAsync(project,context,ct);
        var current=(await ReadProjectDeliveryHistoryAsync(project,context,ct)).SelectMany(p=>p.Corrections).Single(c=>c.Id==id);
        return current.Status=="Completed"||current.FollowUpPlanId.HasValue?PersonalTodoResult.Completed("Corrective work is durably owned by its successor plan and ordinary sprint preparation."):
            PersonalTodoResult.Blocked("Gabriel owns corrective refinement for "+id+": "+current.WaitingReason);
    }

    internal static bool HasBoundCorrectiveScope(WorkBoardDetail detail, IReadOnlyList<WorkDeliveryPlanResponse> pending,
        Guid? sprintId)
    {
        var board = detail.Board;
        if (board.WorkstreamId is not Guid project || board.ManagerOrganizationUserId is not Guid manager ||
            pending.Count < 2 || pending.Any(p => p.WorkstreamId != project || p.ManagerOrganizationUserId != manager) ||
            pending.Count(p => p.Status == "Active") != 1) return false;

        // Follow explicit links backwards. Every other pending plan must be a rejected
        // ancestor of the active repair. A draft, fork or unrelated plan remains ambiguous.
        var current = pending.Single(p => p.Status == "Active");
        var remaining = pending.Where(p => p.Id != current.Id).ToList();
        if (remaining.Count != pending.Count - 1) return false;
        while (remaining.Count > 0)
        {
            var links = remaining.Where(p => p.Status == "Paused")
                .SelectMany(p => p.Corrections.Where(c => (c.Status == "Assigned" || current.Status == "Paused" && c.Status == "NeedsPlanning") && c.FollowUpPlanId == current.Id)
                    .Select(c => (Parent: p, Correction: c))).ToArray();
            if (links.Length != 1) return false;
            var (parent, correction) = links[0];
            if (correction.BoardId != board.Id || correction.OwnerOrganizationUserId != manager ||
                !parent.Executions.Any(e => e.Id == correction.ExecutionId && e.BoardId == board.Id && e.Status == "Blocked") ||
                correction.RemediationTaskIds is not { Count: > 0 } repairs) return false;

            var ids = repairs.ToHashSet();
            if (!ids.SetEquals(current.Scopes.Where(s => s.BoardId == board.Id).SelectMany(s => s.ChildDeliveryDigests.Keys)) ||
                !ids.SetEquals(detail.Items.Where(t => t.ExecutionMode == WorkItemExecutionModes.Executable &&
                    t.Delivery?.DeliveryPlanId == current.Id && t.Status != "Cancelled").Select(t => t.Id))) return false;
            if (current.Status == "Active" && sprintId.HasValue)
            {
                var selected = detail.Items.Where(t => t.SprintId == sprintId && t.ExecutionMode == WorkItemExecutionModes.Executable &&
                    t.Status is not ("Completed" or "Cancelled")).ToArray();
                if (selected.Length == 0 || selected.Any(t => !ids.Contains(t.Id))) return false;
            }
            remaining.Remove(parent);
            current = parent;
        }
        return true;
    }

    private static async Task<IReadOnlySet<Guid>> ReadAuthorizedCorrectiveItemsAsync(Guid project, Guid board, Guid anchor,
        AgentRuntimeContext context,CancellationToken ct)
    {
        var history=await ReadProjectDeliveryHistoryAsync(project,context,ct);
        return history.Where(p => p.WorkstreamId == project && p.ManagerOrganizationUserId.ToString() == context.Identity?.EmployeeId &&
                p.Status is "Active" or "Paused")
            .SelectMany(p => p.Corrections.Where(c => c.BoardId == board && c.OwnerOrganizationUserId == p.ManagerOrganizationUserId &&
                c.Status == "Assigned" && c.RemediationTaskIds?.Contains(anchor) == true &&
                c.FollowUpPlanId is { } next && history.Any(n => n.Id == next && n.Status == "Active" &&
                    n.WorkstreamId == project && n.ManagerOrganizationUserId == p.ManagerOrganizationUserId)))
            .SelectMany(c => c.RemediationTaskIds!).ToHashSet();
    }
}
