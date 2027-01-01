using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.Agent.SDK.VideoGame.Contracts;
using CSweet.WorkManagement.Contracts;
using CrosswiredStudios.VideoGame.AgentKit;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    // A preview may only request evidence. The ordinary post-completion path independently
    // derives the current candidate set and request identities before applying any result.
    private static async Task PrepareSuccessorAsync(ProducerOperatingState portfolio,
        ProducerPlanningCycleState cycle, Guid activeId, AgentRuntimeContext context, CancellationToken token)
    {
        var digest = cycle.ReconciledDigest;
        if (string.IsNullOrWhiteSpace(digest)) return;
        var sprints = await context.Platform.Work.ListSprintsAsync(cycle.BoardId, token);
        if (!sprints.Any(s => s.Id == activeId && s.Status == "Active") ||
            sprints.Any(s => s.Status is "AwaitingAcceptance" or "Planned")) return;
        var board = await context.Platform.Work.ReadBoardAsync(cycle.BoardId, token);
        if (board.Board.IsArchived || board.Board.Id != cycle.BoardId || board.Board.WorkstreamId != cycle.WorkstreamId ||
            board.Board.TeamId != cycle.TeamId || board.Board.ManagerOrganizationUserId is not Guid manager ||
            manager.ToString() != context.Identity?.EmployeeId) return;
        var pending = PendingSprintCandidates(board.Items, sprints);
        if (pending.Count == 0) return;
        var holds = await InputHoldsAsync(board, sprints, context, token);
        if (holds.Problem != null) return;
        cycle = await ReadScopedPlanningGatesAsync(cycle, portfolio, board, context, token);
        var candidates = EligibleCandidateScope(pending.Where(t => !holds.Items.Contains(t.Id) &&
            t.Status is "Ready" or "Backlog" && CanPrepareWithPlanningDecisions(t, cycle)).ToList(),
            board.Items, estimationOnly: true, anticipatedSprint: activeId);
        if (candidates.Count == 0) return;
        var roster = await ReadManagerTeamAsync(cycle.TeamId, context, token, cycle.WorkstreamId);
        if (roster == null) return;
        var boundaries = await EstimateBoundariesAsync(candidates, cycle.BoardId, context, token);
        var sequence = PlanningSprintSequence(sprints);
        var revision = candidates.Max(t => t.PlanningRevision);
        foreach (var group in candidates.GroupBy(t => (Role: PrimaryExecutionAssignment(t)!.Requirements!.RequiredRoleKey,
                     Installation: PrimaryExecutionAssignment(t)!.AgentInstallationId)).OrderBy(g => g.Key.Role).ThenBy(g => g.Key.Installation))
        {
            var (role, installation) = group.Key;
            if (installation is null || installation.ToString() == context.InstallationId) continue;
            var owner = roster.Members.SingleOrDefault(m => m.AgentInstallationId == installation);
            if (owner is not { IsAvailable: true, RuntimeEligibility: "Eligible" } ||
                group.Any(t => PrimaryExecutionAssignment(t)!.OrganizationUserId.ToString() != owner.EmployeeId)) continue;
            var request = EstimateRequest(cycle.BoardId, cycle.TeamId, sequence, revision, digest,
                role, installation, group, null, boundaries);
            await RequestEstimateAsync(owner, cycle.BoardId, role, request.Fingerprint, request.Payload, context, token);
        }
    }

    // Only the manager needs the other results to interpret a reported hold.
    // The estimator's scope and effort fingerprint remain assignment-specific.
    private sealed record EstimateBoundary(string[] AssignedResults, string[] ReservedAtReview)
    {
        public string Assignment => "Assigned at review: " + string.Join(" ", AssignedResults) +
            " A separate result from the same source was reserved for a decision. Assess prerequisites for the assigned result only. " +
            "Keep any actual dependency on that decision. The review grants no permission to act.";
    }

    private static async Task<IReadOnlyDictionary<Guid,EstimateBoundary>> EstimateBoundariesAsync(
        IEnumerable<WorkItem> candidates, Guid board, AgentRuntimeContext context, CancellationToken token)
    {
        var boundaries = new Dictionary<Guid,EstimateBoundary>();
        if (!Guid.TryParse(context.Identity?.EmployeeId, out var manager)) return boundaries;
        var groups = candidates.Where(c => c.ProposalProvenance != null && RefinementPublication.ReadGroup(c.Planning) != null)
            .GroupBy(c => (c.ProposalProvenance!.CoordinationSessionId, c.ProposalProvenance.ArtifactDigest));
        foreach (var group in groups)
        {
            var publication = await ReadPublicationAsync(group.First().ProposalProvenance!, board, manager, context, token);
            if (publication?.ReviewKey is not { } key) continue;
            var review = await context.Platform.ReadOperatingStateAsync<ReviewedScope>(key, token);
            if (review?.Payload is not { WithinApprovedScope: true, Results: { } results })
                throw new InvalidOperationException("Reconcile the retained review before estimating its assignments.");
            var reserved = results.Where(r => r.AwaitingDecision != null).ToArray();
            foreach (var item in group.Where(c => publication.ItemIds.Contains(c.Id)))
            {
                var assigned = results.Where(r => r.ProposalItemKeys.Contains(item.ProposalProvenance!.ProposalItemKey)).ToArray();
                var sources = assigned.SelectMany(r => r.OutcomeKeys).ToHashSet();
                var related = reserved.Where(r => r.OutcomeKeys.Any(sources.Contains))
                    .Select(r => r.Statement).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                if (related.Length == 0) continue;
                boundaries.Add(item.Id, new EstimateBoundary(assigned.Select(r => r.Statement).ToArray(), related));
            }
        }
        return boundaries;
    }

    private static (string Fingerprint, JsonElement Payload) EstimateRequest(Guid boardId, Guid teamId, int sequence,
        long planningRevision, string planningDigest, string role, Guid? installationId,
        IEnumerable<WorkItem> group, DecisionRecord? capacityDirection, IReadOnlyDictionary<Guid,EstimateBoundary> boundaries)
    {
        var effortBasis = ProducerPolicyFingerprint.Digest(JsonSerializer.Serialize(new {
            boardId, role, installationId, sequence, teamId,
            items = group.OrderBy(x => x.Id).Select(x => {
                var author = PrimaryExecutionAssignment(x)!;
                return new { x.Id, x.Description, author.OrganizationUserId, author.Requirements,
                    author.SelectionEvidence!.ProfileDefinitionDigest, author.SelectionEvidence.MatchedSpecializationKeys };
            })
        }));
        var scoped = group.OrderBy(x => x.Id).Where(x => boundaries.ContainsKey(x.Id))
            .Select(x => new { x.Id, scope = boundaries[x.Id].Assignment }).ToArray();
        if (scoped.Length > 0)
            effortBasis = ProducerPolicyFingerprint.Digest(JsonSerializer.Serialize(new { effortBasis, scoped }));
        var requestFingerprint = ProducerPolicyFingerprint.Digest(JsonSerializer.Serialize(new { boardId, role, installationId,
            sequence, planningRevision, planningDigest, effortBasis, contract = WorkPlanningJudgments.AssessmentContract,
            direction = capacityDirection is null ? null : new { capacityDirection.Id, capacityDirection.Revision, capacityDirection.Status },
            items = group.OrderBy(x => x.Id).Select(x => new { x.Id, x.PlanningRevision }) }));
        var estimationCandidates = group.Select(ToSprintCandidate).Select(c =>
            boundaries.TryGetValue(c.WorkItemId, out var scope) ? c with { Constraints = [.. c.Constraints, scope.Assignment] } : c)
            .OrderBy(x => x.WorkItemId).ToList();
        var estimateRequest = new GameRoleEstimateCapacityRequestV1(boardId, role,
            planningRevision, planningDigest, estimationCandidates, requestFingerprint);
        var requestPayload = CapacityEstimatePayload(estimateRequest, capacityDirection, effortBasis);
        return (requestFingerprint, requestPayload);
    }

    private static async Task<(string Scope, int Attempt, AgentCoordinationSession Session)> RequestEstimateAsync(
        AgentTeammate partner, Guid boardId, string role, string requestFingerprint, JsonElement requestPayload,
        AgentRuntimeContext context, CancellationToken cancellationToken)
    {
        var estimateScope = "estimate:" + requestFingerprint + ":" + partner.AgentInstallationId?.ToString("N");
        var estimateAttempt = await ReadRegenerationAsync(estimateScope, context, cancellationToken);
        var session = await EnsureTypedBoardSessionAsync(partner, boardId,
            $"{role} sprint effort estimate",
            "Estimate technical effort for the assigned items, with confidence, assumptions and concrete prerequisites.",
            ["Every requested item has a role-owned estimate.", "Planning revision and digest match.",
                "Any technical impediments are explicit."],
            "video-game.production.role-estimate-request.v1", requestFingerprint, requestPayload,
            $"producer-estimation-session:{requestFingerprint}:{partner.AgentInstallationId:N}" + RegenerationSuffix(estimateAttempt), context, cancellationToken);
        return (estimateScope, estimateAttempt, session);
    }
}
