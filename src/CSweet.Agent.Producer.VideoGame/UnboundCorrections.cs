using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;
using CrosswiredStudios.VideoGame.AgentKit;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    // The source planner explicitly returned no repair binding. Replaying that same
    // decision cannot add a missing deliverable. Re-read the rejection and current plan.
    private async Task<PersonalTodoResult> RefineUnboundCorrectionAsync(WorkDeliveryPlanResponse plan,
        WorkDeliveryCorrection correction, PersonalTodoItem item, AgentRuntimeContext context, CancellationToken ct)
    {
        var rejected = plan.Executions.SingleOrDefault(e => e.Id == correction.ExecutionId);
        var findings = plan.Findings.Where(f => correction.FindingIds.Contains(f.Id) &&
            f.Status == "Open" && f.ExecutionId == correction.ExecutionId && f.CandidateDigest == correction.CandidateDigest).ToArray();
        if (rejected is not { Status: "Blocked", Candidate: { } candidate } || rejected.BoardId != correction.BoardId ||
            candidate.Digest != correction.CandidateDigest || candidate.ScopeRevision != plan.ScopeRevision ||
            findings.Length == 0 || findings.Length != correction.FindingIds.Count ||
            correction.OwnerOrganizationUserId != plan.ManagerOrganizationUserId ||
            plan.Corrections.Any(c => c.Status != "Completed" && c.Id != correction.Id &&
                (c.FollowUpPlanId.HasValue || c.Id.CompareTo(correction.Id) < 0) && c.FindingIds.Intersect(correction.FindingIds).Any()))
            return PersonalTodoResult.Blocked("Reconcile the changed candidate or findings before adding corrective work.");

        var detail = await context.Platform.Work.ReadBoardAsync(correction.BoardId, ct);
        if (detail.Board.Id != correction.BoardId || detail.Board.WorkstreamId != plan.WorkstreamId ||
            detail.Board.ManagerOrganizationUserId != plan.ManagerOrganizationUserId || detail.Board.TeamId is not Guid team)
            return PersonalTodoResult.Blocked("The correction needs the current board manager and planning team.");

        // Match the failed check itself. Shared constraints that passed do not justify
        // moving a different obligation. Headquarters repeats this check under lock.
        var outcome = rejected.Stages.Where(s => s.StageKey == rejected.CurrentStageKey && s.Status == "Completed")
            .MaxBy(s => s.Traversal)?.LatestOutcome;
        var release = plan.Scopes.SingleOrDefault(s => s.Scope == WorkExecutionScopes.Release);
        if (rejected.Scope == WorkExecutionScopes.Release && findings.Length == 1 && plan.Branches.Count == 0 &&
            candidate is { Repositories.Count: 0, Documents.Count: > 0 } &&
            outcome is { OutcomeCode: "changes_requested", Output.ValueKind: JsonValueKind.Object } &&
            outcome.Output.Deserialize<WorkDeliveryReviewResult>(JsonSerializerOptions.Web) is { Approved: false, Criteria: { } criteria } review &&
            review.CandidateDigest == candidate.Digest && criteria.Where(c => !c.Satisfied).ToArray() is [var failed] &&
            release?.TicketWorkflow is { CompleteContainerItemIds: [var from], ProjectCompletionSource: null } &&
            detail.Items.SingleOrDefault(t => t.Id == from) is { ProposalProvenance: { } proposal, ParentItemId: { } parent } &&
            detail.Items.Any(t => t.Kind == "Story" && t.ParentItemId == parent && t.Status is "Ready" or "Backlog" &&
                t.ProposalProvenance?.CoordinationSessionId == proposal.CoordinationSessionId &&
                t.ProposalProvenance.ArtifactDigest == proposal.ArtifactDigest && t.Planning is { } planning &&
                planning.DependencyItemIds.Contains(from) && planning.AcceptanceCriteria.Contains(failed.Criterion)))
        {
            try
            {
                var revised = await context.Platform.Work.ControlDeliveryPlanAsync(new(plan.Id, plan.Revision, "defer-evidence",
                    $"defer-evidence:{correction.Id:N}:{plan.Revision}"), ct);
                if (revised.Id == plan.Id && revised.ScopeRevision > plan.ScopeRevision &&
                    revised.Corrections.Any(c => c.Id == correction.Id && c.Status == "Completed"))
                    return PersonalTodoResult.Completed("The dependent story retains the outstanding requirement. Fresh review is required for the document increment.");
                return PersonalTodoResult.Blocked("The current plan did not confirm a new evidence review.");
            }
            catch (PlatformCapabilityException ex) when (ex.Code == PlatformCapabilityErrorCode.ValidationFailed)
            {
                return PersonalTodoResult.Blocked("The existing dependent work needs an accountable scope decision. " + ex.Message);
            }
        }

        var state = await context.Platform.ReadOperatingStateAsync<ProducerOperatingState>(ProjectStateKeys.Portfolio("producer"), ct);
        if (state == null || !state.Payload.AcceptedHandoffs.TryGetValue(plan.WorkstreamId, out var handoff) ||
            handoff.WorkstreamId != plan.WorkstreamId ||
            !state.Payload.PlanningCycles.TryGetValue(plan.WorkstreamId, out var cycle) ||
            cycle.TeamId != team || cycle.BoardId != correction.BoardId || cycle.ArtifactPackageId != handoff.PlanningPackageId ||
            cycle.ReconciledDigest is not { } digest || plan.Scopes.Any(s => s.Planning.ArtifactPackageDigest is { } package &&
                (package.PackageId != handoff.PlanningPackageId || package.Version != handoff.PlanningPackageVersion)))
            return PersonalTodoResult.Blocked("The rejected work needs its current accepted planning package before refinement.");
        var basis = $"correction:{correction.Id:N}:{candidate.Digest}";
        var reason = "Plan only the missing implementation and verification needed for these findings within the accepted brief. " +
            "Preserve completed work, existing assignments, independent review and all approval requirements. " +
            "Do not duplicate planned work or expand scope. Findings: " + string.Join(" / ", findings.OrderBy(f => f.Id).Select(f => f.Summary));
        async Task<bool> StillCurrentAsync()
        {
            var current = (await ReadProjectDeliveryHistoryAsync(plan.WorkstreamId, context, ct)).SingleOrDefault(p => p.Id == plan.Id);
            var portfolio = await context.Platform.ReadOperatingStateAsync<ProducerOperatingState>(ProjectStateKeys.Portfolio("producer"), ct);
            return current is { Status: "Active" } && current.ScopeRevision == plan.ScopeRevision &&
                current.ManagerOrganizationUserId == plan.ManagerOrganizationUserId &&
                current.Corrections.Any(c => c.Id == correction.Id && c.Revision == correction.Revision && c.Status == "NeedsPlanning" &&
                    c.OwnerOrganizationUserId == correction.OwnerOrganizationUserId && c.CandidateDigest == candidate.Digest &&
                    c.ExecutionId == rejected.Id && c.BoardId == correction.BoardId && c.FindingIds.Order().SequenceEqual(correction.FindingIds.Order())) &&
                current.Executions.Any(e => e.Id == rejected.Id && e.Status == "Blocked" && e.Candidate?.Digest == candidate.Digest) &&
                findings.All(f => current.Findings.Any(latest => latest.Id == f.Id && latest.Status == "Open" &&
                    latest.ExecutionId == f.ExecutionId && latest.CandidateDigest == f.CandidateDigest && latest.Summary == f.Summary)) &&
                portfolio?.Payload.AcceptedHandoffs.GetValueOrDefault(plan.WorkstreamId) == handoff &&
                portfolio.Payload.PlanningCycles.GetValueOrDefault(plan.WorkstreamId)?.ReconciledDigest == digest;
        }

        PersonalTodoResult? published = null;
        var result = await RefineApprovedInputsAsync(new(plan.WorkstreamId, team, correction.BoardId,
            handoff.PlanningPackageId, handoff.PlanningPackageVersion, null), handoff, basis, reason, context, ct,
            async ids =>
            {
                if (!await StillCurrentAsync()) return;
                var board = await context.Platform.Work.ReadBoardAsync(correction.BoardId, ct);
                if (ids.Count == 0 && board.Board.ManagerOrganizationUserId == plan.ManagerOrganizationUserId)
                {
                    published = PersonalTodoResult.Completed("The owner retained the finding links for the next plan review. No new work or sprint is needed now. Verification remains open.");
                    return;
                }
                var sprints = await context.Platform.Work.ListSprintsAsync(correction.BoardId, ct);
                var additions = board.Items.Where(t => ids.Contains(t.Id) && t.ExecutionMode == WorkItemExecutionModes.Executable).ToArray();
                if (board.Board.ManagerOrganizationUserId != plan.ManagerOrganizationUserId || additions.Length == 0)
                {
                    published = PersonalTodoResult.Blocked("The accepted refinement needs its manager and published executable work.");
                    return;
                }
                published = PersonalTodoResult.Completed("Published approved corrective work for estimation. The rejected evidence still requires independent review.");
                var pending = additions.FirstOrDefault(t => IsSprintCandidate(t, sprints));
                if (pending == null) return;
                await EnsureCommitmentAsync(SprintEstimationCorrelation(correction.BoardId, digest,
                    PlanningSprintSequence(sprints)), "Estimate missing corrective work",
                    "Verify staffing, estimates and dependencies of the approved addition. Keep the finding open for independent review.",
                    WorkPriorities.High, new(WorkstreamId: plan.WorkstreamId, TeamId: team, BoardId: correction.BoardId,
                        SourceFingerprint: digest), context, ct, estimateScope: PendingSprintCandidates(board.Items, sprints));
            }, StillCurrentAsync, findings.OrderBy(f => f.Id).Select(f => new RefinementFinding(f.Id, f.Summary)).ToArray(), item);
        return published ?? result;
    }
}
