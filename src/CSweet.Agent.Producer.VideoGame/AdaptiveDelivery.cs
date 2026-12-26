using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;
using CSweet.Agent.SDK.VideoGame.Contracts;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    private static async Task<WorkBoardSummary> EnsureProductionBoardAsync(
        WorkstreamDetail workstream, Guid teamId, AgentRuntimeContext context, CancellationToken token)
    {
        var boards = await context.Platform.Work.ListBoardsAsync(cancellationToken: token);
        var board = boards.SingleOrDefault(x => x.WorkstreamId == workstream.Id && !x.IsArchived);
        board ??= await context.Platform.Work.CreateBoardAsync(new CreateWorkBoardRequest(
            workstream.Name, $"Producer-managed delivery for project {workstream.Id:D}. " +
            "Use the accepted production brief and project scope as the authoritative delivery baseline.",
            $"producer-board:{workstream.Id:N}")
        {
            TeamId = teamId, WorkstreamId = workstream.Id,
            Key = $"VG{workstream.Id:N}"[..12].ToUpperInvariant(), ProfileKey = "video-game-production-board.v2"
        }, token);
        if (!string.IsNullOrWhiteSpace(workstream.ProfileDefinitionDigest))
            _ = await context.Platform.Work.ConfigureProfileOrchestrationAsync(new ConfigureProfileOrchestrationRequest(
                workstream.Id, board.Id, board.Revision, workstream.ProfileDefinitionDigest,
                $"producer-profile:{workstream.Id:N}:{workstream.ProfileDefinitionDigest}"), token);
        return board;
    }

    internal static IReadOnlyList<WorkTechnicalDelegationRecommendation> InitialDeliveryRequirements() =>
    [
        new("technical-direction", VideoGameRoleKeys.TechnicalDirector, ["work.execution.run"], null, true,
            "Assess the accepted brief, own technical feasibility, and decompose deliverable work.")
        { PreferredSpecializationKeys = [VideoGameSpecializationKeys.Development] },
        new("specialist-execution", VideoGameRoleKeys.Engineer, ["work.execution.run"], null, true,
            "Implement the game and its testable increments from the accepted production brief.")
        { PreferredSpecializationKeys = [VideoGameSpecializationKeys.Development] },
        new("quality", VideoGameRoleKeys.QualityAssurance, ["work.execution.run"], null, true,
            "Verify playable increments against acceptance criteria and protect release quality.")
    ];

    internal static async Task EnsureDraftSprintAsync(Guid boardId, string digest, AgentRuntimeContext context, CancellationToken token)
    {
        var sprints = await context.Platform.Work.ListSprintsAsync(boardId, token);
        if (sprints.Any(x => x.Status is "Planned" or "Active")) return;
        var sequence = sprints.Select(x => x.Sequence ?? 0).DefaultIfEmpty().Max() + 1;
        await context.Platform.Work.CreateSprintAsync(new CreateWorkSprintRequest(boardId,
            $"Production Sprint {sequence}",
            $"Draft against accepted scope {digest}. Scope remains provisional until specialist estimates and readiness checks are recorded.",
            DateTimeOffset.UtcNow.Date, DateTimeOffset.UtcNow.Date.AddDays(14),
            $"producer-draft-sprint:{boardId:N}:{sequence}") { Sequence = sequence }, token);
    }

    private static async Task PopulateDraftScopeAsync(Guid boardId, AgentRuntimeContext context, CancellationToken token)
    {
        var sprint = (await context.Platform.Work.ListSprintsAsync(boardId, token))
            .Where(x => x.Status == "Planned" && !(x.CapacityPoints > 0)).OrderBy(x => x.Sequence).FirstOrDefault();
        if (sprint is null) return;
        var board = await context.Platform.Work.ReadBoardAsync(boardId, token);
        if (board.Items.Any(x => x.SprintId == sprint.Id)) return;
        foreach (var item in DraftScope(board.Items))
            await context.Platform.Work.SetItemSprintAsync(new SetWorkItemSprintRequest(boardId, item.Id, sprint.Id,
                item.Revision, $"producer-draft-scope:{sprint.Id:N}:{item.Id:N}"), token);
    }

    // Every prefix must be usable, even if delivery stops between two scope writes.
    internal static IEnumerable<WorkItem> DraftScope(IReadOnlyList<WorkItem> items)
    {
        var available = items.Where(t => t.Status is "Done" or "Completed").Select(t => t.Id).ToHashSet();
        var pending = items.Where(t => t.ExecutionMode == WorkItemExecutionModes.Executable &&
                t.SprintId is null && t.ProposalProvenance is not null &&
                t.Status is not ("Done" or "Completed" or "Cancelled" or "Blocked"))
            .Select(t => (Ticket: t, Inputs: SchedulingInputs(t).ToArray()))
            .OrderBy(t => t.Inputs.Length).ThenBy(t => t.Ticket.Rank).ThenBy(t => t.Ticket.Id).ToList();
        for (var i = 0; i < 8; i++)
        {
            var index = pending.FindIndex(t => t.Inputs.All(available.Contains));
            if (index < 0) yield break;
            var ticket = pending[index].Ticket;
            pending.RemoveAt(index);
            available.Add(ticket.Id);
            yield return ticket;
        }
    }

    private static WorkTechnicalDelegationRecommendation AuthorRequirement(GameProposedWorkItemV1 proposal) =>
        new("specialist-execution", proposal.AccountableRoleKey, proposal.RequiredCapabilityKeys.Append("work.execution.run").Distinct().ToList(),
            null, true, proposal.Title) { RequiredSpecializationKeys = proposal.RequiredSpecializationKeys,
            PreferredSpecializationKeys = proposal.PreferredSpecializationKeys };

    private const string RecordFirst = "When both outputs are ready, check the submitted record first, then test the build.";
    private const string AsReady = "Check each output as it becomes available without waiting for the other.";
    private static bool HasQualitySchedule(string? timing) => timing is not null &&
        (timing.EndsWith(RecordFirst, StringComparison.Ordinal) || timing.EndsWith(AsReady, StringComparison.Ordinal));

    private static async Task<ResourceChangeRequestResponse?> ProposeCoverageAsync(Guid workstreamId, Guid? boardId, AgentTeamContext roster,
        IReadOnlyList<WorkTechnicalDelegationRecommendation> requirements, AgentRuntimeContext context, CancellationToken token, string? acceptedBriefDigest = null, Guid? correctionOf = null, string? assessmentReason = null,
        bool reconcileCorrection = false, IReadOnlyDictionary<string, StaffingWorkDescription>? descriptions = null,
        string? sprintScope = null, Func<ResourceChangeRequestResponse, string, IReadOnlyList<ResourceChangeRole>, Task<SprintStaffingAnswer>>? answerReview = null,
        Guid? expectedReturn = null)
    {
        var missing = requirements.Where(r => boardId is null ||
                !IsReportingAuthority(roster, context.Identity?.ManagerEmployeeId, r.RequiredRoleKey))
            .Where(r => RoleTaxonomy.SelectAssignment(roster.Members,
                new WorkAssignmentRequirements(r.RequiredRoleKey, r.RequiredSpecializationKeys,
                    r.PreferredSpecializationKeys, r.RequiredCapabilityKeys)) is null)
            .GroupBy(x => x.RequiredRoleKey, StringComparer.Ordinal).ToList();
        if (missing.Count == 0 && !reconcileCorrection) return null;
        if (!Guid.TryParse(context.Identity?.EmployeeId, out var producerId) ||
            !Guid.TryParse(context.Identity?.ManagerEmployeeId, out var directorId))
            throw new InvalidOperationException("Staffing proposals require an accountable Producer and manager.");
        var teamId = Guid.Parse(roster.TeamId);
        var current = await context.Platform.ReadResourceChangeContextAsync(token);
        var requests = current.Requests
            .Where(x => x.TeamId == teamId).OrderByDescending(x => x.CreatedAt).ToList();
        var latest = sprintScope is null ? null : StaffingReviews.Latest(requests, producerId, directorId, teamId, workstreamId);
        if (expectedReturn.HasValue && (latest?.Id != expectedReturn || latest.Status != "RevisionRequested")) return null;
        var approved = requests.FirstOrDefault(x => x.Status == "Approved");
        var correction = current.Corrections.SingleOrDefault(x => x.SourceRequestId == approved?.Id && x.RequesterOrganizationUserId == producerId &&
            x.TeamId == Guid.Parse(roster.TeamId) && x.WorkstreamId == workstreamId && x.Status == "Pending");
        if (requests.FirstOrDefault(x => x.RequesterOrganizationUserId == producerId && x.ManagerOrganizationUserId == directorId &&
            x.WorkstreamId == workstreamId && x.Status == "Pending") is { } pending)
            return sprintScope is not null || pending.CorrectionId == correction?.Id && missing.All(g => pending.Roles.Any(r => r.RoleKey == g.Key))
                ? pending : null;
        if (expectedReturn.HasValue && correction is not null) return null;
        if (missing.Count == 0 && correction is null) return null;
        var roles = CorrectedBaseRoles(approved?.Roles ?? [], correction, roster).ToList();
        var additions = new List<ResourceChangeRole>();
        var proposed = correction is not null;
        foreach (var group in missing)
        {
            // An approved unfulfilled slot remains the hiring system's responsibility, not another new hire.
            if (roles.Any(x => x.RoleKey == group.Key)) continue;
            var role = new ResourceChangeRole(group.Key, "video-game-team", group.Key,
                string.Join("\n\n", group.Select(x => x.Rationale).Distinct()),
                1, group.Key == VideoGameRoleKeys.TechnicalDirector ? 1 : 3, "Next planned increment",
                group.SelectMany(x => x.RequiredCapabilityKeys).Append("work.execution.run").Distinct().ToList(),
                false, producerId, null)
            {
                TeamId = Guid.Parse(roster.TeamId), RoleCategoryKey = RoleTaxonomy.CoreRoleKey(group.Key),
                PreferredSpecializationKeys = group.SelectMany(x => x.RequiredSpecializationKeys.Concat(x.PreferredSpecializationKeys)).Distinct().ToList()
            };
            role = descriptions?.TryGetValue(group.Key, out var description) == true
                ? description.Apply(role, producerId, directorId) : role;
            if (sprintScope is not null && group.Key == "game-quality-assurance" && group.All(r => r.StageKey == "quality"))
                role = role with {
                    Purpose = "One independent verifier for only the following quality stages. Further coverage requires its own workload evidence.\n" + role.Purpose,
                    Timing = $"Assign before {sprintScope} starts. Verify each named candidate when available and finish at its recorded quality result. Further coverage requires its own workload assessment."
                };
            // Retain only our own bounded timing for the same sprint and verification duties.
            if (sprintScope is not null && role.RoleKey == "game-quality-assurance" &&
                role.RequiredCapabilities.Contains("platform.artifact.read.v1") && role.RequiredCapabilities.Contains("compute.execute.v1") &&
                latest is { Status: "RevisionRequested" } &&
                latest.Deltas.FirstOrDefault(d => d.Role.RoleKey == role.RoleKey)?.Role.Timing is { } priorTiming &&
                (priorTiming == role.Timing + " " + AsReady || priorTiming == role.Timing + " " + RecordFirst))
                role = role with { Timing = priorTiming };
            roles.Add(role);
            additions.Add(role);
            proposed = true;
        }
        if (!proposed) return approved;
        var sprintEvidence = $"{sprintScope} on board {boardId:D}. " + string.Join(" ", additions.Select(r => $"{r.RoleKey}: {r.Purpose}"));
        IReadOnlyList<string> alternatives = ["Reuse qualified team installations.", "Sequence work before adding parallel capacity.", "Defer optional specialist work."];
        var evidenceRevision = boardId.HasValue
            ? (await context.Platform.Work.ReadFlowMetricsAsync(new ReadWorkFlowMetricsRequest(boardId.Value)
                { WorkstreamId = workstreamId, TeamId = Guid.Parse(roster.TeamId) }, token)).SourceRevision
            : acceptedBriefDigest ?? throw new InvalidOperationException("Initial staffing requires the exact accepted production brief.");
        if (sprintScope is not null && boardId.HasValue && correction is null && StaffingReviews.NeedsRevision(latest) &&
            latest!.Evidence.Any(e => e.Kind == "scope-capability-gap") &&
            latest.Deltas.Any(d => additions.Any(role => role.RoleKey == d.Role.RoleKey)))
        {
            var returnedRoles = latest.Deltas.Select(d => d.Role.RoleKey).ToHashSet(StringComparer.Ordinal);
            var sameRoles = returnedRoles.SetEquals(additions.Select(r => r.RoleKey));
            if (sameRoles && latest.Status == "Rejected") return latest;
            var sameRevision = latest.Evidence.Any(e => e.Kind == "scope-capability-gap" && e.SourceRevision == evidenceRevision);
            const string refreshMetrics = "Refresh the proposal with the current trusted flow-metrics source revision.";
            if (sameRoles && sameRevision && latest.DecisionComment == refreshMetrics) return latest;
            if (latest.Status == "RevisionRequested" && latest.DecisionComment != refreshMetrics && answerReview is not null)
            {
                var previous = requests.SingleOrDefault(r => r.Id == latest.RevisesRequestId);
                if (sameRoles && sameRevision && (string.IsNullOrWhiteSpace(latest.DecisionComment) ||
                    previous?.DecisionComment == latest.DecisionComment && latest.Evidence.Any(e => e.Summary == sprintEvidence)))
                    return latest;
                var answer = await answerReview(latest, sprintEvidence, additions);
                if (answer.CanSupportRequest != true) return latest;
                if (answer.VerificationOrder is { } order)
                {
                    foreach (var role in additions.Where(r => r.RoleKey == "game-quality-assurance" &&
                        r.RequiredCapabilities.Contains("platform.artifact.read.v1") && r.RequiredCapabilities.Contains("compute.execute.v1")).ToArray())
                    {
                        if (HasQualitySchedule(role.Timing)) continue;
                        var timing = order == "record-first" ? RecordFirst : AsReady;
                        var revised = role with { Timing = role.Timing + " " + timing };
                        roles[roles.IndexOf(role)] = revised;
                        additions[additions.IndexOf(role)] = revised;
                    }
                }
                assessmentReason = answer.Rationale;
                alternatives = answer.Alternatives;
            }
            correctionOf = latest.Id;
        }
        if (expectedReturn.HasValue && correctionOf != expectedReturn) return null;
        var fingerprint = ProducerPolicyFingerprint.Digest(JsonSerializer.Serialize(new
            { workstreamId, roster.Revision, roles, evidenceRevision,
                correction = correction is null ? null : new { correction.Id, correction.Revision, correction.SourceRequestId } }));
        if (sprintScope is not null)
            fingerprint = ProducerPolicyFingerprint.Digest($"{fingerprint}:sprint:{sprintScope}");
        if (correctionOf.HasValue)
            fingerprint = ProducerPolicyFingerprint.Digest($"{fingerprint}:reconsider:{correctionOf:N}");
        // The resource-change request publishes a durable event to the Director.
        // Only its authorized manager conversation is needed here; sending a
        // separate agent chat turn can conflict with an active Director turn.
        var chat = await context.Platform.Communication.CreateChatAsync(
            new CreateCommunicationChat(null, "Private direct conversation.", true, true, [directorId]), token);
        var proposal = new ResourceChangeProposalRequest(chat.Id, Guid.Empty,
            "Deliver the accepted game scope with the smallest team that covers its work.",
            assessmentReason ?? (sprintScope is null
                ? "Add one installation per uncovered capability. Retain the approved team; do not pre-hire unused disciplines."
                : $"Staff {sprintScope} from its current tickets and their declared capability gaps."),
            roster.Revision, roles, ["Initial coverage is based on accepted scope, not historical velocity."],
            ["Hiring and spending require their separate approvals.", "Execution retains ticket-level eligibility and readiness gates."],
            approved?.Id, $"producer-coverage:{fingerprint}")
        {
            RevisesRequestId = correctionOf,
            TeamId = Guid.Parse(roster.TeamId), WorkstreamId = workstreamId, ExpectedTeamRevision = roster.Revision,
            CorrectionId = correction?.Id,
            Evidence = [new ResourceChangeEvidence("scope-capability-gap", evidenceRevision, sprintScope is null
                ? $"Accepted brief {acceptedBriefDigest ?? "linked through board planning"}; board {boardId?.ToString("D") ?? "deferred until technical leadership is hired"}; missing roles: {string.Join(", ", missing.Select(x => x.Key))}."
                : sprintEvidence),
                .. correction is null ? Array.Empty<ResourceChangeEvidence>() :
                    [new ResourceChangeEvidence("staffing-correction", $"{correction.Id:N}:{correction.Revision}", correction.Reason)]],
            AlternativesConsidered = alternatives,
            ExpectedEffect = "Unblock the named planning or backlog responsibilities; continue all independently ready work."
        };
        if (correction is not null || sprintScope is not null)
            return await context.Platform.ProposeResourceChangeAsync(proposal, token);
        return await SubmitCoverageAsync(proposal, boardId, context.Platform.ProposeResourceChangeAsync, token,
            boardId is { } evidenceBoard ? async ct => (await context.Platform.Work.ReadFlowMetricsAsync(
                new ReadWorkFlowMetricsRequest(evidenceBoard) { WorkstreamId = workstreamId,
                    TeamId = Guid.Parse(roster.TeamId) }, ct)).SourceRevision : null);
    }

    internal static IReadOnlyList<ResourceChangeRole> CorrectedBaseRoles(IReadOnlyList<ResourceChangeRole> approved,
        StaffingCorrectionResponse? correction, AgentTeamContext roster) => approved.Select(role =>
        {
            if (correction?.RoleKey != role.RoleKey) return role;
            // Occupancy is distinct from execution eligibility. Unavailable staff still hold their positions.
            var occupied = roster.Members.Count(m => m.DeclaredRoleKeys.Contains(role.RoleKey));
            return occupied == 0 ? null : role with { Headcount = Math.Min(role.Headcount, occupied) };
        }).Where(role => role is not null).Select(role => role!).ToArray();

    internal static async Task BindAvailableWorkAsync(Guid boardId, AgentTeamContext roster, string profileDigest,
        AgentRuntimeContext context, CancellationToken token, IReadOnlySet<Guid>? inputs = null)
    {
        var board = await context.Platform.Work.ReadBoardAsync(boardId, token);
        var planned = (await context.Platform.Work.ListSprintsAsync(boardId, token)).Where(x => x.Status == "Planned").Select(x => x.Id).ToHashSet();
        foreach (var item in board.Items.Where(x => x.ExecutionMode == WorkItemExecutionModes.Executable &&
                     (inputs == null || inputs.Contains(x.Id)) && (x.SprintId is null || planned.Contains(x.SprintId.Value)) && x.ProposalProvenance is not null && x.Planning is not null &&
                     x.Delivery?.DeliveryPlanId is null && x.Status is not ("Done" or "Completed" or "Cancelled")))
        {
            var assignments = RefreshAssignments(item, roster, profileDigest);
            if (assignments.SequenceEqual(item.StageAssignments)) continue;
            var owner = assignments.SingleOrDefault(x => x.StageKey == "specialist-execution")?.OrganizationUserId;
            var bindingKey = ProducerPolicyFingerprint.Digest($"{item.Id:N}:{item.Revision}:{roster.Revision}:" +
                string.Join("|", assignments.OrderBy(x => x.StageKey).Select(x => $"{x.StageKey}:{x.AgentInstallationId}")));
            await context.Platform.Work.RevisePlanningAsync(new ReviseWorkItemPlanningRequest(boardId, item.Id,
                item.Title, item.Description, item.ParentItemId, item.Planning!, item.Revision, item.PlanningRevision,
                $"producer-bind:{bindingKey}")
            {
                ProposalProvenance = item.ProposalProvenance, AccountableOrganizationUserId = owner,
                StageAssignments = assignments
            }, token);
        }
    }

    internal static IReadOnlyList<WorkStageAssignment> RefreshAssignments(
        WorkItem item, AgentTeamContext roster, string profileDigest,
        IReadOnlyList<WorkTechnicalDelegationRecommendation>? workflowRequirements = null)
    {
        var assignments = item.StageAssignments.ToList();
        var requirementsByStage = assignments.Where(x => x.Requirements is not null)
            .ToDictionary(x => x.StageKey, x => x.Requirements!, StringComparer.Ordinal);
        foreach (var recommendation in item.Planning?.DelegationRecommendations ?? [])
            requirementsByStage[recommendation.StageKey] = new WorkAssignmentRequirements(
                recommendation.RequiredRoleKey, recommendation.RequiredSpecializationKeys,
                recommendation.PreferredSpecializationKeys, item.Delivery?.DeliveryPlanId is not null
                    ? recommendation.RequiredCapabilityKeys.Concat([WorkManagementCapabilityNames.ExecutionRun]).Distinct().ToArray()
                    : recommendation.RequiredCapabilityKeys);
        foreach (var recommendation in workflowRequirements ?? [])
        {
            var required = new WorkAssignmentRequirements(recommendation.RequiredRoleKey, recommendation.RequiredSpecializationKeys,
                recommendation.PreferredSpecializationKeys, recommendation.RequiredCapabilityKeys);
            if (recommendation.StageKey is "technical-review" or "quality" or "merge-decision")
                requirementsByStage[recommendation.StageKey] = requirementsByStage.TryGetValue(recommendation.StageKey, out var existing)
                    ? existing with { RequiredRoleKey = required.RequiredRoleKey,
                        RequiredCapabilityKeys = existing.RequiredCapabilityKeys.Concat(required.RequiredCapabilityKeys).Distinct().ToArray() }
                    : required;
            else requirementsByStage.TryAdd(recommendation.StageKey, required);
        }
        // Choose the implementation owner before filtering independent reviewers,
        // even when legacy assignments or recommendations list review first.
        foreach (var (stage, requirements) in requirementsByStage.OrderBy(x =>
                     x.Key is "development" or "specialist-execution" ? 0 : 1))
        {
            var current = assignments.SingleOrDefault(x => x.StageKey == stage);
            // Preserve an eligible assignee; a new hire alone does not justify reassignment.
            var implementers = assignments.Concat(item.StageAssignments).Where(x => x.StageKey is "development" or "specialist-execution").ToArray();
            var candidates = roster.Members.Where(x => stage is not ("quality" or "technical-review" or "merge-decision") ||
                !implementers.Any(author => author.AgentInstallationId.HasValue && author.AgentInstallationId == x.AgentInstallationId ||
                    author.OrganizationUserId.HasValue && author.OrganizationUserId.Value.ToString() == x.EmployeeId)).ToArray();
            var selected = RoleTaxonomy.SelectAssignment(candidates
                .Where(x => x.AgentInstallationId == current?.AgentInstallationId).ToArray(), requirements)
                ?? RoleTaxonomy.SelectAssignment(candidates, requirements);
            if (selected is null || !Guid.TryParse(selected.Teammate.EmployeeId, out var owner))
            {
                assignments.RemoveAll(x => x.StageKey == stage);
                continue;
            }
            var installation = selected.Teammate.AgentInstallationId!.Value;
            var matched = requirements.RequiredSpecializationKeys.Concat(requirements.PreferredSpecializationKeys
                .Where(x => selected.Teammate.SpecializationKeys.Contains(x, StringComparer.Ordinal)))
                .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            if (current?.AgentInstallationId == installation && current.OrganizationUserId == owner &&
                current.SelectionEvidence is { } evidence && evidence.TeamRosterRevision == roster.Revision &&
                evidence.ProfileDefinitionDigest == profileDigest &&
                evidence.MatchedSpecializationKeys.SequenceEqual(matched) &&
                JsonSerializer.Serialize(current.Requirements) == JsonSerializer.Serialize(requirements))
                continue;
            var fingerprint = ProducerPolicyFingerprint.Digest(JsonSerializer.Serialize(new {
                item.Id, stage, item.PlanningRevision, roster.Revision, profileDigest, installation, requirements, matched
            }));
            assignments.RemoveAll(x => x.StageKey == stage);
            assignments.Add(new WorkStageAssignment(stage, "AgentInstallation", owner, installation)
            {
                Requirements = requirements,
                SelectionEvidence = new WorkAssignmentSelectionEvidence(installation, roster.Revision,
                    profileDigest, matched, fingerprint, DateTimeOffset.UtcNow)
            });
        }
        return assignments;
    }
    internal static WorkStageAssignment? PrimaryExecutionAssignment(WorkItem item)
    {
        var matches = item.StageAssignments.Where(x => x.StageKey == "specialist-execution").Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    internal static bool HasStaffedExecution(WorkItem item) =>
        PrimaryExecutionAssignment(item) is { AgentInstallationId: not null, Requirements: not null, SelectionEvidence: not null };

    internal static IReadOnlyList<WorkTechnicalDelegationRecommendation> MissingDelegations(WorkItem item) =>
        (item.Planning?.DelegationRecommendations ?? []).Where(r => !item.StageAssignments.Any(a =>
            a.StageKey == r.StageKey && a.AgentInstallationId is not null && a.Requirements?.RequiredRoleKey == r.RequiredRoleKey &&
            a.SelectionEvidence is not null)).ToArray();

    private static IEnumerable<Guid> SchedulingInputs(WorkItem item) =>
        (item.Planning?.DependencyItemIds ?? []).Union(item.Delivery?.DependencyItemIds ?? []);

    internal static IReadOnlyList<WorkItem> EligibleCandidateScope(IReadOnlyList<WorkItem> candidates, IReadOnlyList<WorkItem> allItems, bool estimationOnly = false, Guid? anticipatedSprint = null)
    {
        var completed = allItems.Where(x => x.Status.Equals("Done", StringComparison.OrdinalIgnoreCase) ||
            x.Status.Equals("Completed", StringComparison.OrdinalIgnoreCase)).Select(x => x.Id).ToHashSet();
        var eligible = candidates.Where(x => !completed.Contains(x.Id) && !WaitingForScaffold(x, allItems) && HasStaffedExecution(x) && (estimationOnly || MissingDelegations(x).Count == 0)).ToList();
        while (true)
        {
            var ids = eligible.Select(x => x.Id).ToHashSet();
            var removed = eligible.RemoveAll(x => SchedulingInputs(x).Any(id => !completed.Contains(id) && !ids.Contains(id) &&
                !(estimationOnly && anticipatedSprint.HasValue && allItems.Any(t => t.Id == id &&
                    t.SprintId == anticipatedSprint && t.Status is not ("Blocked" or "Cancelled")))));
            if (removed == 0) return eligible;
        }
    }
}
