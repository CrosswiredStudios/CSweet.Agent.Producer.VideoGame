using CSweet.WorkManagement.Contracts;
using CSweet.Agent.SDK;
using CSweet.Agent.SDK.VideoGame.Contracts;
using CrosswiredStudios.VideoGame.PitchCollaboration;
using Microsoft.Extensions.AI;
using System.Text.Json;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    private sealed record EstimateProposalEvidence(string Key,string Digest,string? AssessmentStateKey);
    internal sealed record SprintPreparation(string Scope, string Digest)
    {
        public Guid? CapacityDecisionId { get; init; }
        public long? CapacityDecisionRevision { get; init; }
    }
    private static async Task<bool> CapacityDirectionCurrentAsync(Guid id, long? revision, Guid project,
        AgentRuntimeContext context, CancellationToken ct) =>
        await DecisionContinuations.ReadCurrentAsync(context.Platform, id, project, ct) is { Status: DecisionStatuses.Decided } current &&
        current.Id == id && current.Revision == revision;
    private static string PreparationKey(Guid sprint) => "producer-sprint-preparation:" + sprint.ToString("N");
    internal static string PreparedScope(IEnumerable<WorkItem> tickets, long rosterRevision) =>
        ProducerPolicyFingerprint.Digest(System.Text.Json.JsonSerializer.Serialize(new { rosterRevision,
            tickets = tickets.OrderBy(t => t.Id).Select(t => new { t.Id, t.PlanningRevision, t.EstimatePoints,
                estimate = t.EstimateProvenance?.SourceDigest, author = PrimaryExecutionAssignment(t)?.AgentInstallationId }) }));

    internal static IReadOnlyList<WorkTechnicalDelegationRecommendation> MissingSprintStaff(WorkItem ticket,
        AgentTeamContext roster, Guid? manager, bool adaptive)
    {
        var missing = new List<WorkTechnicalDelegationRecommendation>();
        var declared = ticket.Planning?.DelegationRecommendations ?? [];
        var author = PrimaryExecutionAssignment(ticket);
        var authorRole = SprintAuthorRole(ticket);
        foreach (var requirement in declared)
        {
            var assignment = ticket.StageAssignments.SingleOrDefault(a => a.StageKey == requirement.StageKey);
            var needed = new WorkAssignmentRequirements(requirement.RequiredRoleKey, requirement.RequiredSpecializationKeys,
                requirement.PreferredSpecializationKeys, requirement.RequiredCapabilityKeys);
            if (!roster.Members.Any(m => m.AgentInstallationId == assignment?.AgentInstallationId &&
                m.EmployeeId == assignment?.OrganizationUserId?.ToString() && RoleTaxonomy.IsEligible(m, needed)))
                missing.Add(SprintTicketEvidence(ticket, requirement, authorRole));
        }
        if (authorRole is null) return missing; // The draft needs an author before it can be committed.
        if (!declared.Any(d => d.StageKey == "specialist-execution") && author?.Requirements is { } authorRequirements &&
            !roster.Members.Any(m => m.AgentInstallationId == author.AgentInstallationId && m.EmployeeId == author.OrganizationUserId?.ToString() &&
                RoleTaxonomy.IsEligible(m, authorRequirements)))
            missing.Add(SprintTicketEvidence(ticket, new("specialist-execution", authorRole, authorRequirements.RequiredCapabilityKeys, null, true,
                "The recorded author is unavailable."), authorRole));
        bool Independent(AgentTeammate member) => member.AgentInstallationId != author?.AgentInstallationId &&
            member.EmployeeId != author?.OrganizationUserId?.ToString();
        void Require(string stage, string role, string reason, bool excludeAuthor, Guid? exact = null)
        {
            var requirements = new WorkAssignmentRequirements(role, [], [], [WorkManagementCapabilityNames.ExecutionRun]);
            if (missing.Any(d => d.StageKey == stage) || roster.Members.Any(m =>
                (!exact.HasValue || m.EmployeeId == exact.ToString()) && (!excludeAuthor || Independent(m)) &&
                RoleTaxonomy.IsEligible(m, requirements))) return;
            missing.Add(SprintTicketEvidence(ticket, new(stage, role, requirements.RequiredCapabilityKeys, null, true, reason), authorRole));
        }
        if (!adaptive)
        {
            Require("quality", "game-quality-assurance", "Sprint readiness needs QA.", false);
            return missing;
        }
        var qaAuthor = RoleTaxonomy.CoreRoleKey(authorRole) == "software-qa";
        if (qaAuthor || !PlannedDeliveryReview.NeedsSpecialist(ticket, authorRole) && manager != author?.OrganizationUserId)
            Require("quality", "manager", "The accountable manager must be available for independent document acceptance.", true, manager);
        else
            Require("quality", "game-quality-assurance", "Independent verification is required for this deliverable.", true);
        if (PlannedDeliveryReview.DeliversCode(ticket, authorRole))
            Require("technical-review", "game-technical-director", "Integrated code requires technical review.", true);
        return missing;
    }

    private static string? SprintAuthorRole(WorkItem ticket) =>
        ticket.Planning?.DelegationRecommendations.FirstOrDefault(d => d.StageKey == "specialist-execution")?.RequiredRoleKey ??
        PrimaryExecutionAssignment(ticket)?.Requirements?.RequiredRoleKey;

    private const string QualityResultChannel =
        " The verifier emits pass/fail and observations as this quality stage's own delivery evidence. " +
        "The required work.execution.run callback returns WorkExecutionOutcomeV1 (Disposition, Output and Evidence) " +
        "for the assigned stage and attempt. The platform persists that response. Nothing is written to the underlying " +
        "document or the author's review record. No ticket comment or artifact write is needed.";

    private static WorkTechnicalDelegationRecommendation SprintTicketEvidence(WorkItem ticket, WorkTechnicalDelegationRecommendation requirement, string? authorRole)
    {
        var rationale = $"{ticket.Identifier} {ticket.Title} ({requirement.StageKey}, {requirement.RequiredRoleKey}). {requirement.Rationale}";
        if (requirement.StageKey == "quality" && RoleTaxonomy.CoreRoleKey(requirement.RequiredRoleKey) == "software-qa" &&
            authorRole is not null && !PlannedDeliveryReview.DeliversCode(ticket, authorRole))
        {
            // The named task is upstream work. Its instructions belong to the author, not to QA.
            return requirement with {
                Rationale = $"{ticket.Identifier ?? ticket.Title} (quality, {requirement.RequiredRoleKey}): independent evidence check only. " +
                    $"The {authorRole} retains specialist execution and authors the authoritative record. " +
                    "After publication, compare the delivered evidence with the ticket criteria and cited revision. " +
                    "Record a separate quality pass or failure with missing evidence. Do not repeat the author's review, " +
                    "replace the record, or approve scope. Acceptance stays with its existing owner." + QualityResultChannel,
                RequiredCapabilityKeys = requirement.RequiredCapabilityKeys.Concat(ArtifactQualityCapabilities).Distinct().ToArray()
            };
        }
        if (ticket.Planning?.AcceptanceCriteria is { Count: > 0 } criteria)
            rationale += "\nAcceptance criteria:\n- " + string.Join("\n- ", criteria);
        if (requirement.StageKey == "quality" && RoleTaxonomy.CoreRoleKey(requirement.RequiredRoleKey) == "software-qa")
        {
            rationale += "\nSprint readiness requires an eligible independent quality-stage assignee before dispatch. The task author implements the deliverable. QA starts verification when the exact candidate is available, uses authorized build and test evidence, and records an observed pass or failure against each criterion. Technical review and milestone acceptance retain their existing owners." + QualityResultChannel;
            var capabilities = requirement.RequiredCapabilityKeys;
            if (authorRole is not null && PlannedDeliveryReview.DeliversCode(ticket, authorRole))
            {
                rationale += " For the pinned code candidate the verifier must read the delivery and its evidence, execute the build or checks on authorized compute, and read the results. The hiring check must match these capabilities before assignment.";
                capabilities = capabilities.Concat(["work.delivery.read.v1", "work.delivery.evidence.read.v1", "compute.execute.v1", "compute.read.v1"]).Distinct().ToArray();
            }
            return requirement with { Rationale = rationale, RequiredCapabilityKeys = capabilities, PreferredSpecializationKeys = requirement.PreferredSpecializationKeys
                .Concat([VideoGameSpecializationKeys.BuildValidation, VideoGameSpecializationKeys.RegressionTesting]).Distinct().ToArray() };
        }
        return requirement with { Rationale = rationale };
    }

    internal static WorkSprint? PlannedSprint(IReadOnlyList<WorkSprint> sprints) =>
        sprints.Where(x => x.Status == "Planned").OrderBy(x => x.Sequence).ThenBy(x => x.Id).FirstOrDefault();

    internal static int PlanningSprintSequence(IReadOnlyList<WorkSprint> sprints) =>
        PlannedSprint(sprints)?.Sequence ?? sprints.Select(x => x.Sequence ?? 0).DefaultIfEmpty().Max() + 1;

    // A recovery generation avoids the old completed commitments that reused Sprint 1's result.
    internal static string SprintEstimationCorrelation(Guid board, string digest, int sequence) =>
        $"{EstimationCommitmentPrefix}{board:N}:{digest}:{sequence}:sprint-v5";

    private const string ScopedEstimatePrefix = EstimationCommitmentPrefix + "scope:";
    private static string EstimateFamily(string basis, IReadOnlyList<WorkItem> items) =>
        ScopedEstimatePrefix + ProducerPolicyFingerprint.Digest(basis + ":" + string.Join(",",items.Select(t=>t.Id).Order())) + ":";

    internal static string LegacyEstimate(string basis, IReadOnlyList<WorkItem> items) =>
        EstimationCommitmentPrefix + ProducerPolicyFingerprint.Digest(basis + ":" + RefinementRecovery.CandidateKey(items));

    private static bool IsScopedEstimate(PersonalTodoItem item) =>
        item.WorkContext is { WorkItemId: null, DecisionId: null, BoardId: not null, SourceFingerprint: not null } &&
        item.CorrelationId is { } key && (key.StartsWith(ScopedEstimatePrefix, StringComparison.Ordinal) ||
            key.StartsWith(EstimationCommitmentPrefix, StringComparison.Ordinal) && key.Length == EstimationCommitmentPrefix.Length + 64 &&
            key[EstimationCommitmentPrefix.Length..].All(Uri.IsHexDigit));

    private static bool EstimateAlreadyCommitted(PersonalTodoItem item, IReadOnlyList<WorkSprint> sprints, IReadOnlyList<WorkItem> items)
    {
        foreach (var sprint in sprints.Where(s => s.BoardId == item.WorkContext!.BoardId && s.Sequence.HasValue &&
                     s.Status is "Active" or "AwaitingAcceptance" or "Completed"))
        {
            var scope = items.Where(t=>t.SprintId == sprint.Id && t.ExecutionMode == WorkItemExecutionModes.Executable).ToArray();
            if (scope.Length == 0 || scope.Any(t => t.EstimatePoints is not > 0 ||
                t.EstimateProvenance?.PlanningRevision != t.PlanningRevision)) continue;
            var basis = SprintEstimationCorrelation(sprint.BoardId, item.WorkContext!.SourceFingerprint!, sprint.Sequence!.Value);
            if (item.CorrelationId == LegacyEstimate(basis,scope) ||
                item.CorrelationId!.StartsWith(EstimateFamily(basis,scope),StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static async Task WakeCommittedEstimatesAsync(Guid board, IReadOnlyList<WorkSprint> sprints,
        AgentRuntimeContext context, CancellationToken ct)
    {
        var directory = await context.Platform.PersonalTodo.ListAsync(ct);
        var waiting = directory.Boards.SelectMany(b=>b.Items).Where(t => t.ArchivedAt == null &&
            t.OwnerOrganizationUserId == directory.CurrentOrganizationUserId && t.Status == PersonalTodoStatuses.Running &&
            t.WorkContext?.BoardId == board && IsScopedEstimate(t) &&
            t.Wait is { Dependency: null, WaitingOnOrganizationUserId: null }).ToArray();
        if (waiting.Length == 0) return;
        var current = await context.Platform.Work.ReadBoardAsync(board,ct);
        foreach (var card in waiting.Where(t=>EstimateAlreadyCommitted(t,sprints,current.Items)))
            await context.Platform.PersonalTodo.RequeueAsync(new(card.Id,card.Revision,
                BoundedMutationKey($"estimate-committed:{card.Id:N}:{card.Revision}")) { ReconcileOnly = true },ct);
    }

    internal static IReadOnlyList<WorkItem> PendingSprintCandidates(IReadOnlyList<WorkItem> items, IReadOnlyList<WorkSprint> sprints,
        IReadOnlySet<Guid>? authorizedCorrections = null)
    {
        var held = authorizedCorrections is { Count: > 0 } ? sprints.SingleOrDefault(s => s.Status == "AwaitingAcceptance") : null;
        var sprint = held ?? PlannedSprint(sprints);
        var candidates = items.Where(item => (authorizedCorrections is not { Count: > 0 } || authorizedCorrections.Contains(item.Id)) &&
            IsSprintCandidate(item, sprints, authorizedCorrections) && RefinementPublication.Complete(item, items) &&
            (item.SprintId is null || item.SprintId == sprint?.Id)).ToArray();
        if (sprint is null || held is not null) return candidates;
        var selected = candidates.Where(item => item.SprintId == sprint.Id).ToArray();
        return selected.Length > 0 ? selected : candidates;
    }

    private static readonly string[] ArtifactQualityCapabilities =
        ["work.execution.run", "work.delivery.read.v1", "work.delivery.evidence.read.v1", "work.item.read", "platform.artifact.read.v1"];

    internal sealed record SprintStaffingAnswer(bool? CanSupportRequest, string Rationale, IReadOnlyList<string> Alternatives,
        string? VerificationOrder = null);

    private sealed record SprintGap(Guid TicketId, WorkTechnicalDelegationRecommendation Requirement);

    private static async Task<IReadOnlyList<string>> RecordSprintQualityStagesAsync(WorkBoardDetail detail, WorkSprint sprint,
        AgentTeamContext roster, IReadOnlyDictionary<Guid, WorkItem> draft,
        Dictionary<(Guid Ticket, string Stage), WorkTechnicalDelegationRecommendation> vacancies,
        AgentRuntimeContext context, CancellationToken token)
    {
        var recorded = new List<string>();
        foreach (var ticket in detail.Items.Where(t => draft.ContainsKey(t.Id) && t.SprintId == sprint.Id && t.ExecutionMode == WorkItemExecutionModes.Executable &&
            t.ProposalProvenance is not null && t.Planning is not null && t.Delivery?.DeliveryPlanId is null &&
            t.Status is not ("Done" or "Completed" or "Cancelled")))
        {
            if (SprintAuthorRole(ticket) is not { } author) continue;
            var code = PlannedDeliveryReview.DeliversCode(ticket, author);
            var planning = ticket.Planning!;
            var quality = planning.DelegationRecommendations.SingleOrDefault(d => d.StageKey == "quality");
            if (quality is null && !ticket.StageAssignments.Any(a => a.StageKey == "quality"))
            {
                // Match the execution planner. A manager may accept another author's ordinary
                // document, but may not independently verify their own output.
                if (!code && !MissingSprintStaff(ticket, roster, detail.Board.ManagerOrganizationUserId, true)
                    .Any(g => g.StageKey == "quality" && g.RequiredRoleKey == "game-quality-assurance")) continue;
                quality = code ? new("quality", "game-quality-assurance", [WorkManagementCapabilityNames.ExecutionRun], null, true,
                    "Independently verify the pinned candidate against the ticket acceptance criteria and record the evidence.")
                { PreferredSpecializationKeys = [VideoGameSpecializationKeys.BuildValidation, VideoGameSpecializationKeys.RegressionTesting] }
                    : new("quality", "game-quality-assurance", ArtifactQualityCapabilities, null, true,
                        "Independently verify the submitted evidence against the cited revision and criteria. The execution owner retains the authoritative record.");
                await context.Platform.Work.RevisePlanningAsync(new ReviseWorkItemPlanningRequest(detail.Board.Id, ticket.Id,
                    ticket.Title, ticket.Description, ticket.ParentItemId, planning with
                    { DelegationRecommendations = [.. planning.DelegationRecommendations, quality] }, ticket.Revision, ticket.PlanningRevision,
                    $"producer-quality-stage:{ticket.Id:N}:{ticket.Revision}") { ProposalProvenance = ticket.ProposalProvenance }, token);
            }
            if (quality?.RequiredRoleKey == "game-quality-assurance" && !ticket.StageAssignments.Any(a => a.StageKey == "quality" && a.AgentInstallationId.HasValue))
            {
                recorded.Add(ticket.Identifier ?? ticket.Title);
                // The stored delegation supersedes the inferred requirement for this exact stage.
                vacancies[(ticket.Id, quality.StageKey)] = SprintTicketEvidence(ticket, quality, author);
            }
        }
        return recorded;
    }

    // Authority stays with the incumbent even if their installation cannot run an execution stage.
    internal static bool IsReportingAuthority(AgentTeamContext roster, string? manager, string role) =>
        role is VideoGameRoleKeys.GameDirector or "manager" && Guid.TryParse(manager, out var incumbent) &&
        roster.Members.Any(m => Guid.TryParse(m.EmployeeId, out var employee) && employee == incumbent &&
            m.DeclaredRoleKeys.Contains("manager") && m.DeclaredRoleKeys.Contains(role));

    private async Task ReconcileReturnedSprintRolesAsync(Guid project, Guid board, Guid team,
        AgentTeamContext roster, AgentRuntimeContext context, CancellationToken token)
    {
        if (roster.HasMore || !Guid.TryParse(context.Identity?.EmployeeId, out var producer) ||
            !Guid.TryParse(context.Identity?.ManagerEmployeeId, out var manager)) return;
        var stopped = (await context.Platform.PersonalTodo.ListAsync(token)).Boards.SelectMany(b => b.Items)
            .Where(c => c.Status == PersonalTodoStatuses.Blocked && c.ArchivedAt is null &&
                c.WorkContext?.BoardId == board && c.WorkContext.TeamId == team && c.WorkContext.WorkstreamId == project &&
                c.CorrelationId?.StartsWith(EstimationCommitmentPrefix, StringComparison.Ordinal) == true).ToArray();
        if (stopped.Length == 0) return;
        var history = await context.Platform.ReadResourceChangeContextAsync(token);
        var returned = StaffingReviews.Latest(history.Requests, producer, manager, team, project);
        if (returned is not { Status: "RevisionRequested" } || !returned.Evidence.Any(e => e.Kind == "scope-capability-gap") ||
            returned.Deltas.Any(d => d.ChangeKind != "Add") ||
            !returned.Deltas.Any(d => IsReportingAuthority(roster, manager.ToString(), d.Role.RoleKey))) return;
        var sprints = await context.Platform.Work.ListSprintsAsync(board, token);
        if (sprints.Any(s => s.Status is "Active" or "Paused" or "AwaitingAcceptance") ||
            PlannedSprint(sprints) is not { } sprint || sprint.CapacityPoints > 0 ||
            !stopped.Any(c => c.CorrelationId == SprintEstimationCorrelation(board, c.WorkContext!.SourceFingerprint!, PlanningSprintSequence(sprints)) &&
                c.BlockReason?.Contains(returned.Id.ToString("D"), StringComparison.OrdinalIgnoreCase) == true)) return;

        // Reconstruct the original scope including approaching backlog work. Never retry the stopped
        // estimate here. Only a fresh review can authorize the resulting proposal or a retry.
        var detail = await context.Platform.Work.ReadBoardAsync(board, token);
        var items = detail.Items.Where(t => (t.SprintId is null || t.SprintId == sprint.Id) &&
            t.ExecutionMode == WorkItemExecutionModes.Executable && t.Status is not ("Done" or "Completed" or "Cancelled") &&
            !string.IsNullOrWhiteSpace(t.Identifier)).ToArray();
        // Legacy proposals only retained the generated ticket identifier at the start of each
        // purpose entry. It narrows the search. Current board delegations establish the actual gap.
        var gaps = items.SelectMany(t => MissingDelegations(t).Where(r => returned.Deltas.Any(d =>
                d.Role.RoleKey == r.RequiredRoleKey && d.Role.Purpose.Split('\n').Any(line =>
                    line.StartsWith(t.Identifier + " ", StringComparison.Ordinal))))
            .Select(r => new SprintGap(t.Id, SprintTicketEvidence(t, r, SprintAuthorRole(t))))).ToArray();
        if (!gaps.Any(g => items.Any(t => t.Id == g.TicketId && t.SprintId == sprint.Id)) ||
            returned.Deltas.Any(d => !gaps.Any(g => g.Requirement.RequiredRoleKey == d.Role.RoleKey))) return;
        var scope = items.Where(t => gaps.Any(g => g.TicketId == t.Id)).ToDictionary(t => t.Id);
        _ = await WaitForSprintStaffingAsync(project, board, team, sprint, roster, scope, gaps, context, token, returned.Id);
    }

    private async Task<PersonalTodoResult> WaitForSprintStaffingAsync(Guid project, Guid board, Guid team,
        WorkSprint? sprint, AgentTeamContext roster, IReadOnlyDictionary<Guid, WorkItem> draft, IReadOnlyList<SprintGap> gaps,
        AgentRuntimeContext context, CancellationToken token, Guid? expectedReturn = null)
    {
        var vacancies = gaps.Where(gap => gap.Requirement.RequiredRoleKey != "manager" && draft.ContainsKey(gap.TicketId))
            .DistinctBy(g => (g.TicketId, g.Requirement.StageKey))
            .ToDictionary(g => (g.TicketId, g.Requirement.StageKey), g => g.Requirement);
        var scope = sprint is null ? "Selected sprint work" : $"{sprint.Name} ({sprint.Id:D})";
        IReadOnlyList<string> qualityTickets = [];
        if (sprint is { Status: "Planned" })
        {
            var detail = await context.Platform.Work.ReadBoardAsync(board, token);
            var current = detail.Items.Count(t => draft.TryGetValue(t.Id, out var original) &&
                t.SprintId == original.SprintId && t.PlanningRevision == original.PlanningRevision &&
                t.ExecutionMode == WorkItemExecutionModes.Executable && t.Status is not ("Done" or "Completed" or "Cancelled"));
            if (current != draft.Count)
                return PersonalTodoResult.RetryLater("The draft changed during staffing. Reassess the current sprint tickets.");
            if (vacancies.Values.Any(g => g.StageKey == "quality" && g.RequiredRoleKey == "game-quality-assurance"))
                qualityTickets = await RecordSprintQualityStagesAsync(detail, sprint, roster, draft, vacancies, context, token);
        }
        string[] coverageAlternatives = qualityTickets.Count == 0 ? [] : [
            $"Reuse was assessed against the quality delegation on {string.Join(", ", qualityTickets)}. Engineering and technical review remain assigned independently. Covering verification with either requires an independent assignee eligible for game-quality-assurance; no eligible installation covers this gap on the current roster.",
            "Sequence verification after each output is submitted. Sprint readiness requires an eligible quality assignee before dispatch. Deferring the assignment delays the selected tickets."
        ];
        string? unresolved = null;
        async Task<SprintStaffingAnswer> AnswerReview(ResourceChangeRequestResponse returned, string evidence, IReadOnlyList<ResourceChangeRole> proposedRoles)
        {
            var mixed = proposedRoles.Any(r => r.RoleKey == "game-quality-assurance" &&
                r.RequiredCapabilities.Contains("platform.artifact.read.v1") && r.RequiredCapabilities.Contains("compute.execute.v1"));
            var scheduled = proposedRoles.Any(r => r.RoleKey == "game-quality-assurance" && HasQualitySchedule(r.Timing));
            var facts = new { mixed, scheduled, returned.Id, returned.DecisionComment, previous = returned.Deltas, proposedRoles, scope, evidence,
                recordedQualityDelegations = qualityTickets, assessedAlternatives = coverageAlternatives, roster.Members };
            var key = AgentOperatingStateKey.Create("producer-sprint-staffing-answer.v6", facts);
            var answer = await PitchProtocol.CachedAsync(key, context, async () =>
            {
                var provider = Settings.GetGuid("llmProviderId") ?? throw new InvalidOperationException("Configure the Producer staffing provider.");
                var client = context.CreateChatClient(new AgentLlmSelection(provider, Settings.GetString("llmModel"), new(InvocationKind: "producer-sprint-staffing-revision")));
                return await AgentModelJson.ReadAsync(client, [
                    new(ChatRole.System, """
                        Respond to the manager's requested changes using the selected tickets, their acceptance checks, stage obligations and actual roster.
                        Explain what the proposed role does, when it begins and ends, what pass/fail evidence it records, and who retains acceptance.
                        A declared specialist-execution author and an independent quality-stage verifier perform different work.
                        For reuse, compare actual role eligibility and independence as well as skills. Consider bounded coverage and sequencing.
                        Hiring matches required capabilities against the candidate's provided capabilities and approved operating grants.
                        ExecutionRun dispatches the stage and accepts its result including evidence via the callback response. Required compute and delivery grants are eligibility criteria; the proposal does not grant them.
                        Preferred specializations describe the candidate sought and need not already be present on the roster.
                        Recorded quality delegations are persisted ticket requirements. Naming the person occurs after a hire.
                        Build-validation and regression-testing are existing Video Game QA specialization keys. Evaluate the written alternatives supplied.
                        Assess the revised proposedRoles including their actual timing and specializations. The previous deltas are historical.
                        Decisions stay with the existing reporting manager. A missing execution callback does not authorize a substitute.
                        Revising specialist coverage neither records the manager's decision nor releases a stopped estimate.
                        An assigned quality stage requires its declared role even for a small workload. Build or merge skills alone cannot satisfy that assignment.
                        Distinguish the need to assign coverage before dispatch from when verification begins. Do not assume permanent or full-time workload.
                        The code verifier tests a build. An evidence check on a submitted record does not transfer authorship,
                        redo a document review, or require permission to edit that document. The quality result belongs to its own stage.
                        Evaluate whether the revised package satisfies the returned concerns, including any offered alternatives.
                        When scheduled is true retain the existing order and omit verificationOrder. Otherwise for mixed work choose verificationOrder "as-ready" to check each output when ready or "record-first"
                        to check the submitted record before build tests. Do not impose new dependencies or change accepted scope.
                        Return only JSON: {"canSupportRequest":true,"rationale":"...","alternatives":["...","..."],"verificationOrder":"as-ready"}.
                        Use a boolean, one concise rationale and an array of plain strings for reuse and sequencing with their consequences.
                        If the revised proposal still cannot be justified, use false and name the concrete change or decision and its owner. Never invent approvals.
                        """), new(ChatRole.User, JsonSerializer.Serialize(facts))],
                    new AgentModelJsonRequest<SprintStaffingAnswer>("returned sprint staffing request") {
                        CorrectionLimit = 1, Options = ResponseOptions(), Normalize = a =>
                            a.CanSupportRequest.HasValue && (a.VerificationOrder is null or "as-ready" or "record-first") &&
                            (!mixed || scheduled || a.CanSupportRequest == false || a.VerificationOrder is not null) && !string.IsNullOrWhiteSpace(a.Rationale) && a.Alternatives is { Count: > 0 } && a.Alternatives.All(x => !string.IsNullOrWhiteSpace(x))
                            ? a : throw new AgentModelJsonException("Return JSON with canSupportRequest (boolean), rationale (nonempty string) and alternatives (nonempty array of plain strings), and verificationOrder (as-ready or record-first).")
                    }, token);
            }, token);
            if (answer.CanSupportRequest == false) unresolved = answer.Rationale;
            return answer with { Alternatives = coverageAlternatives.Concat(answer.Alternatives).Distinct().ToArray() };
        }
        var review = await ProposeCoverageAsync(project, board, roster, vacancies.Values.ToArray(), context, token,
            sprintScope: scope, answerReview: AnswerReview, expectedReturn: expectedReturn);
        if (unresolved is not null) return PersonalTodoResult.Blocked($"Sprint staffing review {review!.Id:D} remains unresolved. {unresolved}");
        var details = string.Join(" ", vacancies.Values.Concat(gaps.Select(g => g.Requirement)
            .Where(r => r.RequiredRoleKey == "manager")).Select(gap => gap.Rationale).Distinct());
        var due = DateTimeOffset.UtcNow.Add(CoordinationReviewDelay);
        if (review is { Status: "Pending" })
            return PersonalTodoResult.WaitingUntil(due,
                $"Sprint staffing awaits the manager's review of request {review.Id:D}. {details}",
                review.ManagerOrganizationUserId, StaffingReviews.Dependency(review));
        if (StaffingReviews.NeedsRevision(review))
            return PersonalTodoResult.WaitingUntil(due,
                $"Sprint staffing review {review!.Id:D} needs a change from the Producer or manager. {review.DecisionComment} {details}",
                review.ManagerOrganizationUserId);
        return PersonalTodoResult.WaitingUntil(due,
            $"The draft awaits accountable owners or a dependency-consistent alternative. {details}",
            null, gaps.Count > 0 ? RosterWait(team, roster) : null);
    }

    internal static PersonalTodoResult EmptySprintCandidateScope(IReadOnlyList<WorkItem> pending,
        ProducerPlanningCycleState cycle, IReadOnlyList<DecisionRecord> decisions,
        string acceptedBriefDigest, string producerName)
    {
        if (pending.Count == 0) return PersonalTodoResult.Completed("No unscheduled executable leaves remain in the reconciled candidate scope.");
        return PersonalTodoResult.Blocked(
            $"Sprint preparation cannot continue for {pending.Count} unfinished ticket(s), including " +
            string.Join(", ", pending.Take(8).Select(item => item.Identifier ?? item.Id.ToString("D"))) + ". " +
            "These tickets have not been dispatched; the pending planning direction must be incorporated before estimates and QA readiness.\n\n" +
            DescribePlanningBlocker(cycle.OutstandingAuthorityQuestions, decisions, cycle.WorkstreamId, acceptedBriefDigest, producerName));
    }

    internal static string SprintCreationKey(Guid board, string digest, int sequence) =>
        $"producer-sprint:{board:N}:{digest}:{sequence}:v2";

    internal static bool IsSprintCandidate(WorkItem item, IReadOnlyList<WorkSprint> sprints,IReadOnlySet<Guid>? authorizedCorrections=null) =>
        item.ExecutionMode == WorkItemExecutionModes.Executable &&
        item.Status is not ("Done" or WorkStatuses.Completed or WorkStatuses.Cancelled) &&
        (item.SprintId is null || sprints.Any(x => x.Id == item.SprintId &&
            (x.Status == "Planned" || x.Status == "AwaitingAcceptance" && authorizedCorrections?.Contains(item.Id) == true))) &&
        (item.ProposalProvenance is not null||authorizedCorrections?.Contains(item.Id)==true);
}
