using System.Text.Json;
using System.Text.Json.Serialization;
using CrosswiredStudios.VideoGame.AgentKit;
using CSweet.Agent.SDK;
using CSweet.Agent.SDK.VideoGame.Contracts;
using CSweet.WorkManagement.Contracts;
using Microsoft.Extensions.AI;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    internal sealed record ReviewFact(string Kind, Guid Id, string Revision, string Detail)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ReviewBoardEntry? BoardEntry { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ReviewTicket? Ticket { get; init; }
        public bool AwaitingResult { get; init; }
    }
    internal sealed record ReviewBoardEntry(string Type, Guid? ParentItemId, string? ProposalKey, string ScopeHint);
    internal sealed record ReviewTicket(string Description, IReadOnlyList<ReviewTicketScope> Scope, IReadOnlyList<Guid> DependencyItemIds);
    internal sealed record ReviewTicketScope(string Source, IReadOnlyList<string> Requirements, IReadOnlyList<string> AcceptanceCriteria,
        IReadOnlyList<string> Constraints);

    private static string ScopeHint(string? text)
    {
        const int maxCharacters = 240;
        var trimmed = text?.Trim() ?? "";
        return trimmed.Length <= maxCharacters ? trimmed : string.Concat(trimmed.AsSpan(0, maxCharacters).TrimEnd(), "…");
    }

    private static ReviewTicket TicketForComparison(WorkItem item)
    {
        var scopes = new List<ReviewTicketScope>();
        var seenRequirements = new HashSet<string>(StringComparer.Ordinal);
        var seenCriteria = new HashSet<string>(StringComparer.Ordinal);
        var seenConstraints = new HashSet<string>(StringComparer.Ordinal);
        void AddScope(string source, IReadOnlyList<string>? requirements, IReadOnlyList<string>? criteria, IReadOnlyList<string>? constraints)
        {
            var scope = new ReviewTicketScope(source, (requirements ?? []).Where(seenRequirements.Add).ToArray(),
                (criteria ?? []).Where(seenCriteria.Add).ToArray(), (constraints ?? []).Where(seenConstraints.Add).ToArray());
            if (scope.Requirements.Count + scope.AcceptanceCriteria.Count + scope.Constraints.Count > 0)
                scopes.Add(scope);
        }

        // Keep differences attributed to the stage that recorded them. A stage brief can repeat
        // approved scope verbatim, but its new checks do not become approved planning requirements.
        if (item.Planning is { } planning) AddScope("Planning", planning.Requirements, planning.AcceptanceCriteria, planning.Constraints);
        if (item.Delivery is { } delivery) AddScope("Delivery", delivery.Requirements, delivery.AcceptanceCriteria, delivery.Constraints);
        if (item.Development is { } development) AddScope("Development", development.Requirements, development.AcceptanceCriteria, development.Constraints);
        if (item.Quality is { } quality) AddScope("Quality", quality.Requirements, quality.AcceptanceCriteria, quality.Constraints);
        return new(item.Description, scopes,
            (item.Planning?.DependencyItemIds ?? []).Concat(item.Delivery?.DependencyItemIds ?? []).Distinct().ToArray());
    }
    internal sealed record ReviewAction(string Kind, string Rationale, string? Capability, IReadOnlyList<int> EvidenceIndexes);
    internal sealed record StoryReviewDraft(Guid SessionId, string ArtifactDigest, GameProposedWorkItemV1 Story, IReadOnlyList<GameProposedWorkItemV1> Tasks)
    {
        internal IReadOnlyList<string> TechnicalConstraints { get; init; } = [];
        internal ProgressiveRequest? RevisionRequest { get; init; }
        internal bool CopiesWholeStory => Tasks is [var task] && Story.AcceptanceCriteria.Count > 1 &&
            string.Equals(task.Title.Trim(), Story.Title.Trim(), StringComparison.OrdinalIgnoreCase) &&
            Story.AcceptanceCriteria.All(c => task.AcceptanceCriteria.Contains(c, StringComparer.Ordinal));
        internal static StoryReviewDraft FromProposal(string storyKey, Guid sessionId, string digest, GameTechnicalDeliveryProposalV1 proposal) =>
            new(sessionId, digest, proposal.DeliveryItems.Single(i => i.ProposalKey == storyKey && IsScopeContainer(i)),
                proposal.DeliveryItems.Where(i => i.ParentProposalKey == storyKey && !IsScopeContainer(i)).ToArray())
                { TechnicalConstraints = proposal.TechnicalConstraints };
    }
    private static async Task<IReadOnlyList<GameProposedWorkItemV1>?> ReadRevisionReviewAsync(StoryReviewDraft draft,
        GameProductionPlanningCycleV1 cycle, AgentRuntimeContext context, CancellationToken token)
    {
        if (draft.RevisionRequest is not { PreviousDraft: Guid previousId } request ||
            (request.TicketCorrections?.Count ?? 0) == 0 && (request.RetiredTickets?.Count ?? 0) == 0) return null;
        var prior = await context.Platform.Communication.ReadCoordinationAsync(previousId, token);
        var artifact = prior.Turns.LastOrDefault(t => t.SpeakerOrganizationUserId == prior.Target.OrganizationUserId &&
            t.Artifact?.Type == "video-game.production.technical-delivery-proposal.v1")?.Artifact;
        if (prior.BoardSource?.BoardId != cycle.BoardId || artifact?.Digest != request.PreviousDigest || artifact is null ||
            prior.Initiator.OrganizationUserId.ToString() != context.Identity?.EmployeeId ||
            ReadProgressiveEvidence(artifact)?.OutlineDigest != request.OutlineDigest) return null;
        var proposal = artifact.Payload.Deserialize<GameTechnicalDeliveryProposalV1>();
        if (proposal?.Cycle.ApprovedPackageDigest != cycle.ApprovedPackageDigest || proposal.Cycle.WorkstreamId != cycle.WorkstreamId) return null;
        var old = proposal.DeliveryItems.Where(t => t.ParentProposalKey == draft.Story.ProposalKey).ToDictionary(t => t.ProposalKey);
        var changed = (request.TicketCorrections?.Keys ?? []).Concat(request.RetiredTickets?.Values ?? []).ToHashSet(StringComparer.Ordinal);
        if (request.RetiredTickets is { Count: > 0 } retired &&
            (draft.Tasks.Any(t => retired.ContainsKey(t.ProposalKey)) || retired.Values.Except(draft.Tasks.Select(t => t.ProposalKey)).Any()))
            throw new InvalidOperationException("The returned Story must remove each named duplicate and retain its designated survivor.");
        if (!changed.IsSubsetOf(old.Keys)) return null;
        foreach (var item in draft.Tasks)
            if (!old.TryGetValue(item.ProposalKey, out var original) || JsonSerializer.Serialize(original) != JsonSerializer.Serialize(item))
                changed.Add(item.ProposalKey);
        return draft.Tasks.Where(t => changed.Contains(t.ProposalKey) || t.DependencyProposalKeys.Any(changed.Contains)).ToArray();
    }
    internal sealed record DuplicateRetirement(int DuplicateIndex, int SurvivorIndex);
    internal sealed record TicketCorrection(int TicketIndex, string Reason);
    internal sealed record ReviewChoice(string NextGoal, int? NextCandidate, bool DraftAhead, bool KeepDraft, string RevisitWhen,
        string FeelSummary, IReadOnlyList<ReviewAction> Actions)
    {
        public IReadOnlyList<int>? AdditionalDraftCandidates { get; init; }
        public string? Disposition { get; init; }
        public IReadOnlyList<int>? VerifiedSources { get; init; }
        public string? DraftRevisionReason { get; init; }
        public string? SingleDeliverableReason { get; init; }
        public IReadOnlyList<DuplicateRetirement>? RetireDuplicates { get; init; }
        public IReadOnlyList<TicketCorrection>? Corrections { get; init; }
        public string? WholeStoryRevisionReason { get; init; }
        public IReadOnlyList<IReadOnlyList<int>>? RequiredInputs { get; init; }
        public IReadOnlyList<IReadOnlyList<string>>? TaskOutcomes { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<int>? CompareTicketIndexes { get; init; }
    }
    internal sealed record ReviewReceipt(string Digest, string? Story, ReviewChoice Decision,
        IReadOnlyList<ReviewFact> Evidence, IReadOnlyList<string> Roles, DateTimeOffset ReviewedAt, string Basis)
    {
        public WorkPlanningEvidence? Planning { get; init; }
        public IReadOnlyList<string> TechnicalConstraints { get; init; } = [];
        public IReadOnlyList<OutcomeVerification> Outcomes { get; init; } = [];
    }
    internal sealed record OutcomeVerification(string Source, bool Planned, bool Verified, IReadOnlyList<Guid> AcceptancePlans);
    internal sealed record ReviewEffects(string? Story, bool DraftAhead, bool KeepDraft, string Guidance, string Basis)
    {
        public string? RevisitWhen { get; init; }
        public StoryReviewDraft? RevisionSource { get; init; }
        public IReadOnlyDictionary<string,string>? RetiredTickets { get; init; }
        public IReadOnlyDictionary<string,string>? TicketCorrections { get; init; }
        public PersonalTodoDependency? Dependency { get; init; }
        public IReadOnlyList<string> AdditionalDrafts { get; init; } = [];
        public string? Disposition { get; init; }
    }

    private static async Task<WorkPlanningEvidence?> ReadPlanningEvidenceAsync(GameProductionPlanningCycleV1 cycle,
        AgentRuntimeContext context, CancellationToken token)
    {
        try
        {
            var report = await context.Platform.Work.ReadFlowMetricsAsync(new(cycle.BoardId)
                { TeamId = cycle.TeamId, WorkstreamId = cycle.WorkstreamId, IncludePlanning = true }, token);
            return report?.BoardId == cycle.BoardId && report.TeamId == cycle.TeamId &&
                report.WorkstreamId == cycle.WorkstreamId ? report.Planning : null;
        }
        catch (PlatformCapabilityException error) when (error.Code is PlatformCapabilityErrorCode.Denied
            or PlatformCapabilityErrorCode.Unavailable or PlatformCapabilityErrorCode.NotFound)
        {
            // A legacy host or grant can lack this optional observation. Never broaden scope.
            return null;
        }
    }

    // The model can propose, but cannot execute, protected actions. Receipts are read again
    // at the point of use. A pending proposal does not suspend unrelated planning.
    internal async Task<ReviewEffects> ReviewAdaptivePlanAsync(GameProductionPlanningCycleV1 cycle, AgentTeamContext roster,
        ProgressivePlanningProgress progress, IReadOnlyList<GameProposedWorkItemV1> choices, WorkBoardDetail board,
        IReadOnlyList<WorkDeliveryPlanResponse> plans, IReadOnlyList<WorkSprint> sprints,
        ProgressiveEvidence roadmap, ProducerAcceptedHandoff handoff, AgentRuntimeContext context, CancellationToken token, OwnershipReview? ownership = null,
        StoryReviewDraft? draft = null, int factRefreshes = 0, IReadOnlyList<string>? outlineConstraints = null)
    {
        var admitting = draft is not null;
        if (!admitting) progress = RetirePublishedDrafts(progress);
        var decisions = await context.Platform.ReadDecisionsAsync(new(WorkstreamId: cycle.WorkstreamId), token);
        if (draft is not null && progress.StoryRetries > 0 &&
            await ReconcileRecoveryDirectionAsync(cycle, handoff, draft, decisions, context, token) is { } waiting)
            return waiting;
        var resourceContext = await PlanningResourceContext.ReadAsync(context.Platform, cycle.WorkstreamId, cycle.TeamId, token);
        roster = resourceContext.Roster ?? roster with { Members = [], RoleCoverage = [], TotalMemberCount = 0, HasMore = false };
        var roles = CoverageRoleCatalog(roster);
        var facts = new List<ReviewFact> { new("brief", handoff.ArtifactId, handoff.RevisionDigest, "Accepted production brief") };
        var demoFeedback = await context.Platform.ReadOperatingStateAsync<DemoJournal>(DemoKey(cycle.WorkstreamId), token);
        if (plans.Any(p => p.Status == "Completed" && p.Executions?.Any(e => e.Candidate?.Repositories.Count > 0) == true))
        {
            var pipeline = await context.Platform.Pipelines.ReadAsync(cycle.WorkstreamId, token);
            if (pipeline.WorkstreamId == cycle.WorkstreamId && RepositoryRepair(pipeline) is { } repair)
                facts.Add(new("deployment-repair", repair.Target.Id, repair.Target.SourceRevision, repair.Instruction));
        }
        var playerResponses = demoFeedback?.Payload.Feedback ?? [];
        foreach (var response in playerResponses.Where(r => !playerResponses.Any(later => later.ReplacesMessageId == r.MessageId)))
            facts.Add(new("player-feedback", response.MessageId, response.BuildId.ToString("N"),
                JsonSerializer.Serialize(new { response.Words, response.Assessment })));
        foreach (var plan in plans.OrderBy(p => p.Id))
        {
            if (plan.Status == "Completed") facts.Add(new("acceptance", plan.Id, plan.ScopeRevision.ToString(), plan.Name));
            foreach (var f in plan.Findings.OrderBy(f => f.Id)) facts.Add(new("finding", f.Id, f.CandidateDigest, f.Status + " | " + f.Summary));
            foreach (var execution in plan.Executions ?? [])
            {
                foreach (var stage in execution.Stages.Where(s => s.StageKey == "quality" && s.LastSummary != null))
                    facts.Add(new("qa", stage.Id, execution.Candidate?.Digest ?? "", stage.Status + " | Reviewer " + stage.OrganizationUserId + " | " + stage.LastSummary));
                foreach (var candidate in execution.Candidate?.Repositories ?? [])
                    if (candidate.BuildId is Guid id) facts.Add(new("build", id, candidate.CandidateCommitSha, candidate.SourceBranch));
            }
        }
        var currentExecution = new List<object>();
        var activeStages = new Dictionary<(Guid Sprint, Guid Item), string>();
        foreach (var active in sprints.Where(s => s.Status == "Active").OrderBy(s => s.Id))
        {
            var execution = await context.Platform.Work.ReadOrchestrationAsync(new(cycle.BoardId, active.Id), token);
            foreach (var task in execution?.Items ?? [])
            {
                var stage = task.Stages.SingleOrDefault(s => s.StageKey == task.CurrentStageKey && s.Traversal == task.Traversal);
                if (stage is not null) activeStages[(active.Id, task.WorkItemId)] = stage.Status;
                var author = task.Stages.LastOrDefault(s => s.StageKey is "specialist-execution" or "development" && s.LatestOutcome is not null);
                currentExecution.Add(new { task.WorkItemId, task.Status, stage?.Id, stage?.StageKey, stage?.LastOutcomeCode,
                    stage?.LastSummary, stage?.LastError, currentOutcome = stage?.LatestOutcome, delivered = author?.LatestOutcome });
                if (stage is not null) facts.Add(new("current-execution", task.WorkItemId,
                    stage.Id.ToString("N") + ":" + stage.Status, JsonSerializer.Serialize(currentExecution.Last()))
                    { AwaitingResult = stage.Status is "Running" or "Dispatching" });
            }
        }
        var boardItems = board.Items.ToDictionary(item => item.Id);
        foreach (var item in board.Items.OrderBy(i => i.Id))
            facts.Add(new(item.ExecutionMode == WorkItemExecutionModes.Executable ? "item" : "container", item.Id,
                item.PlanningRevision.ToString(), item.Title + " | " + item.Status) {
                BoardEntry = new(item.Kind, item.ParentItemId, item.ProposalProvenance?.ProposalItemKey, ScopeHint(item.Description)),
                AwaitingResult = item.SprintId is { } sprint && activeStages.TryGetValue((sprint, item.Id), out var status)
                    ? status is "Running" or "Dispatching" : item.Status == "Running" });
        facts.AddRange(await ReadPlanningAnswersAsync(cycle, board, context, token));
        if (!admitting && choices.Count > 0)
            foreach (var pending in decisions.Where(d => d.WorkstreamId == cycle.WorkstreamId && d.Status == DecisionStatuses.Pending &&
                d.SupersededByDecisionId == null).OrderBy(d => d.Id))
                facts.Add(new("pending-direction", pending.Id, pending.Revision.ToString(), ScopeHint(pending.Summary)));
        foreach (var d in decisions.Where(d => d.WorkstreamId == cycle.WorkstreamId && d.Status == DecisionStatuses.Decided &&
            d.SupersededByDecisionId == null).OrderBy(d => d.Id))
            facts.Add(new(d.TypeKey == VideoGameDecisionTypeKeys.ToolchainSelection && d.AuthorityRuleKey == "routine-certified-toolchain-selection"
                ? "build-environment" : "direction", d.Id, d.Revision.ToString(), d.Summary + " | " + d.Rationale));
        facts.AddRange(await RefreshReviewProposalsAsync(cycle.WorkstreamId, decisions, context, token));
        facts.AddRange(await ReadDesignAdviceAsync(cycle.WorkstreamId, board, context, token));
        foreach (var build in resourceContext.Resources.Where(r => r.ResourceType == ResourceCapabilities.BuildToolchain &&
            r.Status is "Preparing" or "PendingApproval" or "Approved" or "Installing" or "Certifying" or "WaitingDependency").OrderBy(r => r.Id))
            facts.Add(new("pending-build-resource", build.Id, build.Revision.ToString(), $"{build.ProfileKey} | {build.Status} | {build.Purpose}"));
        var kickoff = progress.DetailedStoryKeys.Count == 0 && draft is null &&
            !board.Items.Any(i => i.ExecutionMode == WorkItemExecutionModes.Executable);
        var candidateKeys = choices.Select(c => c.ProposalKey).ToArray();
        var planning = !admitting && candidateKeys.Length > 0 ? await ReadPlanningEvidenceAsync(cycle, context, token) : null;
        // Material delivery changes can change the horizon. A draft's own cost or turnaround
        // cannot cause another paid review. Include those observations at the next real change.
        if (planning != null)
        {
            var flow = JsonSerializer.Serialize(new { planning.CompletedSprints, planning.CompletedItems, planning.MedianItemSeconds,
                planning.RemainingItems, planning.RemainingEstimatedPoints, planning.UnestimatedItems,
                planning.QueuedWithoutOpenDependencies, planning.WaitingOnDependencies, planning.InProgress, planning.Blocked,
                planning.BusyAssignees, planning.ScopeChanges, planning.RevisitedItems, planning.ChangedProjectDecisions,
                planning.PendingProjectDecisions });
            facts.Add(new("planning-flow", cycle.BoardId, ProducerPolicyFingerprint.Digest(flow), flow));
        }
        var completed = sprints.Where(s => s.Status == "Completed").OrderBy(s => s.Sequence).ThenBy(s => s.Id).ToArray();
        if (draft is null && progress.DraftSessionId is Guid retainedId && progress.DraftStoryKey is string retainedStory)
        {
            var retained = await context.Platform.Communication.ReadCoordinationAsync(retainedId, token);
            if (retained.Status == "Completed" && retained.BoardSource?.BoardId == cycle.BoardId &&
                retained.Initiator.OrganizationUserId.ToString() == context.Identity?.EmployeeId &&
                retained.Turns.LastOrDefault(t => t.SpeakerOrganizationUserId == retained.Target.OrganizationUserId &&
                    t.Artifact?.Type == "video-game.production.technical-delivery-proposal.v1")?.Artifact is { } artifact &&
                ReadProgressiveEvidence(artifact) is { } detail && detail.OutlineDigest == progress.OutlineDigest &&
                detail.DetailedStoryKeys.Contains(retainedStory))
            {
                var proposal = artifact.Payload.Deserialize<GameTechnicalDeliveryProposalV1>()!;
                if (proposal.Cycle.WorkstreamId == cycle.WorkstreamId && proposal.Cycle.ApprovedPackageDigest == cycle.ApprovedPackageDigest)
                    draft = StoryReviewDraft.FromProposal(retainedStory, retainedId, artifact.Digest, proposal);
            }
        }
        var priorReturns = draft is null ? [] : ReturnsFor(progress, draft.Story.ProposalKey);
        var reviewTasks = draft?.Tasks;
        object? revisionCoverage = null;
        if (draft != null && admitting)
        {
            var narrowed = await ReadRevisionReviewAsync(draft, cycle, context, token);
            if (narrowed != null)
            {
                // Repeated focused edits can hide cross-ticket conflicts. Reconsider all owners together.
                reviewTasks = priorReturns.Length >= 2 ? draft.Tasks : narrowed;
                var inspected = reviewTasks.Select(t => t.ProposalKey).ToHashSet();
                static string OutcomeSummary(string brief)
                {
                    var firstLine = brief.Split('\n', 2)[0];
                    return firstLine[..Math.Min(500, firstLine.Length)];
                }
                revisionCoverage = new { completeTicketCount = draft.Tasks.Count, briefsUnderReview = inspected.Count,
                    allTickets = draft.Tasks.Select((t, index) => new { index, t.ProposalKey, t.Title, t.DependencyProposalKeys,
                        previouslyReviewed = !inspected.Contains(t.ProposalKey),
                        outcome = OutcomeSummary(t.Description),
                        plannedEdits = ScopeHint(t.Description.Split('\n').Select(line => line.Trim())
                            .FirstOrDefault(line => line.StartsWith("Planned edits:", StringComparison.OrdinalIgnoreCase))),
                        storyCriteria = t.AcceptanceCriteria.Intersect(draft.Story.AcceptanceCriteria).Select(c => draft.Story.AcceptanceCriteria.ToList().IndexOf(c)) }) };
            }
        }
        // Admission of a returned draft is one decision per material change. It is bound to the exact draft and
        // the facts that bear on it: approved scope, recorded direction, findings, acceptance and holds on its own
        // scope. Resource readiness, roster revisions and unrelated board movement do not reopen it; capacity and
        // execution authority are settled later by estimates, sprint commitment and preflight.
        string? admissionKey = null;
        if (admitting && draft is not null)
        {
            var scope = new[] { draft.Story.ProposalKey, draft.Story.ParentProposalKey };
            admissionKey = "game-draft-admission:" + ProducerPolicyFingerprint.Digest(JsonSerializer.Serialize(new {
                modelContract = OwnershipContractRevision, draft.SessionId, draft.ArtifactDigest, story = draft.Story.ProposalKey,
                cycle.ApprovedPackageDigest, progress.OutlineDigest, candidateKeys,
                tickets = board.Items.Where(i => i.ProposalProvenance is { } p && (scope.Contains(p.ProposalItemKey) ||
                    draft.Tasks.Any(t => t.ProposalKey == p.ProposalItemKey))).OrderBy(i => i.Id).Select(i => new { i.Id, i.PlanningRevision }),
                holds = (ownership?.Gaps ?? []).Where(g => g.HoldsScope && g.AffectedProposalKeys.Intersect(scope).Any())
                    .Select(g => g.ObligationKey ?? g.Statement).Order(),
                material = facts.Where(f => f.Kind is not ("item" or "container" or "current-execution" or "build" or "pending-build-resource"))
                    .OrderBy(f => f.Kind).ThenBy(f => f.Id) }));
        }
        // A pre-refinement receipt cannot decide whether to keep a proposal it never saw.
        // Keep historical receipt identities for reviews that do not have a completed draft.
        string ReviewBasis(IEnumerable<ReviewFact> inputs)
        {
            var evidenceDigest = ProducerPolicyFingerprint.Digest(JsonSerializer.Serialize(new {
                modelContract = "ticket-scope.v13", resourceContext.Fingerprint, cycle.ApprovedPackageDigest, progress.OutlineDigest, candidateKeys, roster.Revision, ownership, outlineConstraints,
                material = inputs.OrderBy(f => f.Kind).ThenBy(f => f.Id),
                candidateContent = choices, completed = completed.Select(s => s.Id) }));
            return draft is null ? evidenceDigest : ProducerPolicyFingerprint.Digest(JsonSerializer.Serialize(new {
                contract = OwnershipContractRevision, evidenceDigest, draft.SessionId, draft.ArtifactDigest, draft.Story.ProposalKey }));
        }
        var evidenceDigest = ReviewBasis(facts);
        var store = new RevisionSafeProjectState(context.Platform);
        var technicalConstraints = draft?.TechnicalConstraints is { Count: > 0 } returnedConstraints ? returnedConstraints : outlineConstraints ?? [];
        var brief = await context.Platform.Artifacts.GetAsync(handoff.ArtifactId, token);
        var acceptedBrief = brief.Revisions.Single(r => r.Id == handoff.AcceptedRevisionId && r.ContentSha256 == handoff.RevisionDigest && r.Status == "Accepted");
        async Task<ReviewReceipt> Decide(string key, WorkSprint? sprint)
        {
            var existing = await context.Platform.ReadOperatingStateAsync<ReviewReceipt>(key, token);
            if (existing is not null) return existing.Payload;
            var evidence = facts.ToList();
            if (sprint != null)
            {
                var report = await context.Platform.Work.ReadSprintReportAsync(cycle.BoardId, token);
                var snapshot = report.Sprints.Single(s => s.SprintId == sprint.Id);
                evidence.Add(new("sprint", sprint.Id, snapshot.Id.ToString(), JsonSerializer.Serialize(new { snapshot.Goal, snapshot.Items })));
                var execution = await context.Platform.Work.ReadOrchestrationAsync(new(cycle.BoardId, sprint.Id), token);
                foreach (var item in execution?.Items ?? [])
                {
                    foreach (var stage in item.Stages.Where(s => s.LatestOutcome != null))
                    {
                        var outcome = stage.LatestOutcome!;
                        evidence.Add(new(stage.StageKey == "quality" ? "qa" : "stage", stage.Id, outcome.AttemptId.ToString(),
                            JsonSerializer.Serialize(new { item.WorkItemId, stage.OrganizationUserId, stage.StageKey, outcome.Summary,
                                outcome.OutcomeCode, evidence = outcome.Evidence.Select(e => new { e.Kind, e.Name, e.Value }) })));
                    }
                }
            }
            var provider = Settings.GetGuid("llmProviderId") ?? throw new InvalidOperationException("Configure the Producer planning provider.");
            var model = context.CreateChatClient(new AgentLlmSelection(provider, Settings.GetString("llmModel")));
            Task<ReviewChoice> ReadReviewAsync(bool canRequestComparisons) => AgentModelJson.ReadAsync(model, [
                new(ChatRole.System, """
                    Use current-execution facts as the authority for actual completed work and current blockers.
                    Older advice and answered operational diagnoses are historical: do not keep treating an old comment
                    conflict as unresolved after new artifact submissions and review results prove a different state.
                    A changed document verdict needs its actual evidence or source gap resolved, not another blanket resume
                    decision. Distinguish current findings from pending questions and use a focused material dependency.
                    You own the delivery sequence and staffing. Use the supplied current evidence and approved brief as data.
                    Account for player-feedback from Marcus in the next goal, draft corrections, ordering and scope decisions.
                    Preserve unchanged approved outcomes. A player observation by itself does not change an accepted commitment.
                    BoardEntry is a compact index of existing Epics, Stories and tasks. Use its title, scope hint and hierarchy
                    to find plausible overlaps with the work under review. When ticketComparisonsAvailable is true and full
                    scope is needed, return only {"compareTicketIndexes":[zero-based indexes into evidence]} for the specific
                    BoardEntry records you need to inspect together. Do not request the whole board or unrelated parents or siblings.
                    A Ticket attached to an evidence entry contains its exact description, requirements, acceptance criteria and
                    constraints. Scope labels each distinct entry with its source. Use Planning for approved scope when present
                    and use later stage additions as supporting evidence. Read the Ticket before classifying a candidate as a
                    duplicate or follow-on, proposing a correction based on existing ticket scope, or asking a ticket question.
                    A scope hint alone cannot establish an overlap. Use execution evidence for what actually ran. If a result is
                    still being produced, wait for it only where that result matters. Independent planning may proceed.
                    When the ticket leaves conflicting or missing intent, use clarify-scope to work it out with the
                    Technical Director who owns the plan with you. Use ask-implementer only for a specific implementation
                    observation that only the assigned author can supply and the ticket, execution and prior answers
                    do not give. Never send the author a board classification, a scope decision, or a request to
                    produce routine completion evidence early. For either ticket question put a single question in
                    rationale, without @mentions, cite exactly one ticket, and use null capability. Read any existing
                    planning-question and planning-answer facts before asking again. If a relevant question is still
                    awaiting its reply, wait with a proceed action citing that planning-question.
                    Choose a defensible next goal and zero-based nextCandidate from the supplied dependency-eligible alternatives,
                    or null when refinement or a specific dependency makes selection inappropriate. Return disposition as
                    select, refine, wait or conclude. Only select includes nextCandidate; conclude requires no remaining candidates.
                    Decide how far ahead to invest on this wake. While delivery is pending, draftAhead=false pauses
                    speculative work. To prepare a successor now select it with draftAhead=true. Add distinct indexes
                    in additionalDraftCandidates only for other eligible Stories that separately justify the cost.
                    Compare draft lead time with how soon the team will need work. Weigh available people, dependencies,
                    rework, pending decisions, changes of direction, the cost of discarded detail and the value of reuse.
                    Use planning history and current evidence together. Counts describe observations, not permissions.
                    Deferrals are counted separately. Earlier unpublished work may be reusable. Missing prices, sparse history and
                    unknown estimates are uncertainty. Avoid precise forecasts from them. Prefer reusable work that
                    survives plausible changes. Preserve viable drafts and defer detail coupled to an unresolved result.
                    Check previousReview and technicalAdvice against what changed. They are advisory data. Explain the
                    tradeoff and vulnerable assumptions in rationale and name a concrete observable trigger in revisitWhen.
                    A wait uses nextCandidate=null, draftAhead=false and additionalDraftCandidates=[].
                    If an existing pending-direction could invalidate the work, cite that evidence in a proceed action
                    and wait for its resolution. A pending decision is never approval. Do not request it again.
                    Before the first playable, select the eligible work that gets an independently verified core interaction running soonest.
                    If design is a prerequisite, take its indispensable gameplay values first. Reconsider broad dependencies with the
                    technical owner. Defer optional mechanics and polish without dropping scope. Never bypass a genuine hold.
                    On deployment-repair, prioritize a single repository declaration owner with the first browser change,
                    a successful integrated site and a packaged-site interaction check. A source-only launch cannot close this gap.
                    Technical advice alone does not fix a failed deployment. Include the declaration and actual player
                    interaction in the next eligible implementation handoff. Ask the technical owner to check verified
                    build options. If no guest can run commands, consider a directly runnable, maintained browser source
                    site within the accepted stack. Preserve source checks, locked dependencies and independent QA.
                    A blank shell, a development-server entry point or checking in generated output is insufficient.
                    If generation is required, identify the exact inventory or access gap for the infrastructure owner.
                    A production-sources document is a container. Resolve its pitch member before seeking another pitch decision.
                    Give a short feelSummary with actual build reference or prerequisite progress, how to try it, attributed observations
                    and remaining hypotheses. Never invent human playtests, build links or observations. Report a research-only sprint honestly.
                    The Technical Director owns engine, language and library decisions within approved scope. At kickoff, keep the first dependency-eligible roadmap objective primary. A later choice needs a resequence action citing evidence explaining why the earlier objective should move. Plan the technical spike and request its missing implementer while certification is pending. Independent brief review can proceed as secondary work. If review is a real prerequisite, select it first. For the first runnable deliverable, schedule an engineer to set up the selected stack and run its smallest approved slice from a clean checkout. Include its package lock when applicable. A missing setup artifact is work for that sprint. Return an incomplete brief to Victor once with the specific missing deliverable.
                    technicalConstraints are from the Technical Director's proposal. A build-environment fact selects a certified provider for operations such as packaging or testing. A recipe name does not select the game's runtime library. Respect actual build inputs and explicit business constraints. When the provider needs additional tooling, plan that integration separately from the game's runtime dependencies. Scoped consultation is advice and cannot supersede a recorded technical choice. Cite a concrete unmet requirement or finding when requesting revision.
                    If two tickets deliver the same outcome, return the draft with retireDuplicates [{duplicateIndex,survivorIndex}].
                    Use zero-based positions in revisionCoverage.allTickets when present, otherwise in provisional. Select the retained owner of the outcome.
                    A shared test or combined Story criterion is insufficient: keep independently useful producers of inputs to another ticket,
                    such as a default visual effect consumed by an accessibility override. Compare the actual implementation outcomes.
                    Code transfers all unique criteria, verification requirements, and dependencies to the named survivor and updates consumers.
                    Do not request rewrites to repeat those transfers. Use corrections only when additional scope really needs to change.
                    Advice about obsolete tasks outside the current inventory is historical; resolve overlap against the actual submitted tickets.
                    For ticket-specific returns give corrections [{ticketIndex,reason}] using zero-based positions in provisional and one actionable correction per affected ticket.
                    On a focused revision, revisionCoverage.allTickets is the complete proposed plan, including retained tickets with their previously reviewed outcomes.
                    Provisional contains only the full briefs under review. Look in allTickets before declaring any deliverable missing. A retained setup ticket still supplies setup.
                    Evaluate the changed briefs and their consumers together with that coverage. Return a clear admission decision or actionable correction.
                    Check existing platform capabilities before adding infrastructure. For browser evidence the SDK runs Chromium,
                    judges emitted checks and owns the generated record. Return duplicate runners or writers for a focused correction.
                    Keep required project adapters, fixtures and feature assertions. Each target has one capture per run and a read-only verifier.
                    If the Story itself changed and all briefs genuinely need replanning, explain that shared change in wholeStoryRevisionReason.
                    A single behavior can require several fixtures (three wall directions, boundary values, or inputs). Keep those fixtures together.
                    Sections supporting one research decision or technical memo form one deliverable. Split only when a distinct behavior or independently useful deliverable can be accepted.
                    Before admitting a provisional draft return taskOutcomes: an array per ticket, in ticket order. In each array list
                    every separately testable change that author must deliver. Identify actual behavior from the brief, its pseudocode
                    and acceptance checks. Try withholding one feature and testing another. List them separately if that test would pass.
                    A single umbrella description such as "working core loop" is insufficient. New input handling, physics, audiovisual
                    effects and independent state transitions are separately testable. Routine proof or testing an already-delivered
                    dependency is evidence for the same change. If any array has multiple outcomes, return the draft to Victor.
                    For every proposed task identify its first independently acceptable result and the prerequisite output it consumes.
                    For multi-ticket admission also return requiredInputs, one array per provisional ticket in order.
                    Independently infer which other tickets must supply inputs before each ticket can be implemented AND verified.
                    Use zero-based indexes into inputCatalog. For an independent task use []. Example for two tickets: [[],[0]].
                    Inspect the implementation assumptions, acceptance criteria and verification against an empty workspace.
                    Include inputs needed by instructions, integrations and tests. Do not just copy declared dependencies.
                    Compare previousReturns with the current work. Identify resolved and recurring objections. A completed
                    conversation alone does not resolve a finding. After repeated returns reassess the whole graph and the
                    original requirement. Do not repeat the same instruction. Give a materially different correction, choose
                    other eligible work or seek a specific decision from the authorized owner when needed.
                    For each named sibling, ask what concrete output this ticket needs from it. Exclude downstream readers,
                    examples and out-of-scope references. If A supplies B, B needs A even when A mentions B as its consumer.
                    For cumulative documents distinguish adding a section from verifying inherited sections. A combined
                    check can verify earlier work through its dependencies without reassigning authorship.
                    If a required output has no owner, return the affected ticket for revision. Never invent a provider.
                    Return separable results to Victor for smaller tickets, including sequential ones. Keep their verification with each result.
                    Inspect the boundaries inside each ticket even in a multi-ticket Story. For each dependency ask which output the consumer actually needs.
                    If a consumer could start before the whole prerequisite is complete, name that earlier result and the affected consumer in your revision to Victor.
                    Check which independent tickets can run in parallel given the roster. Estimate each ticket separately.
                    Check planned edits against pending integration work. Favor independent modules when sequencing
                    equal priorities. Keep overlap advisory. Require actual dependencies for missing interfaces,
                    prerequisites and shared checks. Ask the technical owner to separate overlapping responsibilities
                    when every feature would otherwise have to rewrite one entry point, test or aggregate record.
                    Prefer a minimal runnable foundation with explicit extension points and one writer per output.
                    If copiesWholeStory is true and you keep the draft, supply singleDeliverableReason explaining why no partial result could be accepted.
                    Examine the provisional Story, its assumptions and current evidence. Set keepDraft true when the same draft remains suitable.
                    Compare every acceptance criterion with the task's stated outcome, exclusions, inputs and authority.
                    Return a correction if a ticket must both leave a decision pending and prove it happened, or if it
                    requires another owner's future deliverable. Keep the obligation tracked with that owner.
                    When you select the supplied draft's Story but its briefs need revision, set keepDraft false and include
                    draftRevisionReason naming the affected task or criterion, the conflicting evidence and the correction Victor should make.
                    Return {disposition,nextGoal,nextCandidate,draftAhead,keepDraft,revisitWhen,feelSummary,actions:[{kind,rationale,capability,evidenceIndexes}],additionalDraftCandidates:[]}.
                    Include verifiedSources as indexes into supplied obligations only when accepted evidence meaningfully
                    verifies the approved wording and applicable constraints. Existing tickets being done is insufficient.
                    The sprint snapshot is historical; other collected facts describe current observations/direction.
                    Do not backdate newer management direction, later findings or observations to sprint completion.
                    Use proceed, resequence, refine, clarify-scope, ask-implementer, consult, hire, spend, qa-disposition, escalate or ceo-hold. Cite evidence by zero-based index.
                    Prefer one proceed for ordinary success. Assess rules uncertainty, overlapping mechanics, content load, evidence and capacity.
                    A consultation needs one bounded question. A hire needs a sustained gap and its deliverable. For consult or hire,
                    select capability by its supplied Capability name, never by position. Other actions use null capability.
                    If a Designer is already assigned consider a scoped contribution to the approaching work. Check prior proposals and their authoritative status before requesting further action. Extra spend and a change in QA
                    obligations require independent authority. A CEO hold needs a specific reserved decision and only otherwise ready affected item references.
                    A play invitation never holds work. Use proceed for experiments already authorized within delegated resources. Reserve spend for a specific additional cost with its amount, currency and purpose grounded in the supplied evidence. Prioritize repairing actual failures; keep useful draft detail when its assumptions survive.
                    Select drafts for decomposition and estimation independently of permission to execute them. A brief's statement
                    that it grants no staffing/build/spend authority is not a prohibition or a request for another blanket approval.
                    Current staffing and resources are supplied separately: Pending is a proposal, Approved is approval, fulfilled
                    roster membership is actual staffing, and only Ready resources establish verified capacity. Keep real declined,
                    revoked or explicit owner restrictions. Propose only the missing capability and keep unaffected planning moving.
                    If planning must wait for a build resource, cite its pending-build-resource evidence so planning can resume when it settles.
                    """),
                new(ChatRole.User, JsonSerializer.Serialize(new { brief = acceptedBrief.Content, sprint = sprint?.Goal, kickoff,
                    planning, previousReview = progress.PreviousReview, technicalAdvice = progress.TechnicalAdvice,
                    candidates = choices.Select(c => new { c.ProposalKey, c.Title, Description = ScopeHint(c.Description) }),
                    obligations=ownership?.Coverage??roadmap.ScopeCoverage, resourceContext = new {
                        staffing = resourceContext.Staffing.Select(s => new { s.Id, s.Status, s.DeliveryStatus,
                            s.SupersedesRequestId, s.RevisesRequestId, DecisionComment = ScopeHint(s.DecisionComment),
                            roles = s.Roles.Select(r => new { r.RoleKey, r.Headcount, r.RequiredCapabilities }) }),
                        resources = resourceContext.Resources.Select(r => new { r.Id, r.ResourceType, r.ProfileKey,
                            Purpose = ScopeHint(r.Purpose), r.Status, Condition = ScopeHint(r.Condition), Cost = r.Plan?.Cost, Currency = r.Plan?.Currency })
                    }, technicalConstraints,
                    previousReturns = priorReturns.Select(r => new { r.Tickets, r.Objection }),
                    provisionalStory = draft?.Story.ProposalKey, storyDefinition = draft?.Story, provisional = reviewTasks, inputCatalog = draft?.Tasks.Select((t,index) => new { index, t.ProposalKey, t.Title }), revisionCoverage, copiesWholeStory = draft?.CopiesWholeStory == true,
                    ticketComparisonsAvailable = canRequestComparisons, evidence, roles,
                    roster = roster.Members.Select(m => new { m.DisplayName, m.DeclaredRoleKeys,m.SpecializationKeys,m.IsAvailable }) }))
            ], new AgentModelJsonRequest<ReviewChoice>("game planning review") {
                Options = ResponseOptions(), Normalize = value =>
                {
                    if (value.CompareTicketIndexes is { Count: > 0 } comparisons)
                    {
                        if (!canRequestComparisons)
                            throw new AgentModelJsonException("Finish the planning review using the supplied evidence and ticket details. Return a planning decision without compareTicketIndexes.");
                        if (comparisons.Distinct().Count() != comparisons.Count ||
                            comparisons.Any(index => index < 0 || index >= evidence.Count || evidence[index].BoardEntry is null))
                            throw new AgentModelJsonException("compareTicketIndexes must contain distinct zero-based indexes of evidence entries with a BoardEntry.");
                        return value;
                    }
                    value = ValidateReview(value, choices.Count, roles, evidence, draft is null ? null : Array.IndexOf(candidateKeys, draft.Story.ProposalKey));
                    var unread = value.Actions.Where(action => action.Kind is "clarify-scope" or "ask-implementer" or "refine")
                        .SelectMany(action => action.EvidenceIndexes).Distinct()
                        .Where(index => evidence[index] is { BoardEntry: not null, Ticket: null }).ToArray();
                    if (unread.Length > 0)
                    {
                        if (canRequestComparisons) return value with { CompareTicketIndexes = unread };
                        throw new AgentModelJsonException("Cite the detailed Ticket for a ticket question or scope refinement. Other board entries are index hints only.");
                    }
                    if (kickoff && value.NextCandidate is > 0 && !value.Actions.Any(a => a.Kind == "resequence" &&
                        a.EvidenceIndexes.Count > 0))
                        throw new AgentModelJsonException("Keep the first eligible delivery objective primary, or explicitly resequence with evidence for deferring it. Request missing staffing and plan the spike while build capacity is pending.");
                    if (revisionCoverage != null && value.Disposition == "refine" && string.IsNullOrWhiteSpace(value.DraftRevisionReason))
                        throw new AgentModelJsonException("For this returned Story, check the complete allTickets list and give a draftRevisionReason and ticket corrections. The limited set of full briefs does not remove retained tickets.");
                    if (value.KeepDraft && draft?.CopiesWholeStory == true && string.IsNullOrWhiteSpace(value.SingleDeliverableReason))
                        throw new AgentModelJsonException("The only task copies the whole Story. Return a revision naming independently verifiable results, or explain in singleDeliverableReason why the result is indivisible.");
                    if (value.KeepDraft && value.NextCandidate is int selected && draft is { Tasks.Count: > 0 } &&
                        candidateKeys[selected] == draft.Story.ProposalKey)
                    {
                        var outcomes = value.TaskOutcomes;
                        if (outcomes?.Count != reviewTasks!.Count || outcomes.Any(group =>
                            group is null || group.Count == 0 || group.Any(string.IsNullOrWhiteSpace)))
                            throw new AgentModelJsonException("Admission needs taskOutcomes with one nonempty list of independently testable changes per provisional ticket. Inspect every brief.");
                        var missingInputs = MissingInputs(draft.Tasks, reviewTasks, value.RequiredInputs);
                        if (missingInputs.Count > 0)
                        {
                            var reason = string.Join("\n", missingInputs.Select(c => reviewTasks[c.TicketIndex].Title + ": " + c.Reason));
                            value = value with { KeepDraft = false, DraftAhead = false, AdditionalDraftCandidates = [],
                                NextGoal = "Correct missing prerequisite outputs", DraftRevisionReason = reason, Corrections = missingInputs,
                                Actions = [.. value.Actions.Where(a => a.Kind != "proceed" && a.Kind != "refine"), new("refine", reason, null,
                                    value.Actions.SelectMany(a => a.EvidenceIndexes).Distinct().ToArray())] };
                        }
                        var bundled = outcomes.Select((group, index) => (group, index)).Where(x => x.group.Count > 1)
                            .Select(x => reviewTasks[x.index].Title + " → " + string.Join(" / ", x.group)).ToArray();
                        if (bundled.Length > 0)
                        {
                            var reason = "Split each of these independently testable outcomes into its own ticket: " + string.Join("\n", bundled);
                            var corrections = (value.Corrections ?? []).Concat(outcomes.Select((group, index) => (group, index))
                                .Where(x => x.group.Count > 1).Select(x => new TicketCorrection(x.index, string.Join(" / ", x.group))))
                                .GroupBy(c => c.TicketIndex).Select(group => new TicketCorrection(group.Key, string.Join(" ", group.Select(c => c.Reason)))).ToArray();
                            value = value with { Corrections = corrections, KeepDraft = false, DraftAhead = false, DraftRevisionReason = reason,
                                AdditionalDraftCandidates = [], NextGoal = "Revise the bundled tickets",
                                Actions = [.. value.Actions.Where(a => a.Kind != "proceed" && a.Kind != "refine"), new("refine",
                                    "Return the outcome review to the Technical Director.", null, value.Actions.SelectMany(a => a.EvidenceIndexes).Distinct().ToArray())] };
                        }
                    }
                    if (!value.KeepDraft && value.Corrections is not { Count: > 0 } && reviewTasks != null &&
                        value.TaskOutcomes is { } returned && returned.Count == reviewTasks.Count)
                        value = value with { Corrections = returned.Select((g,i) => (g,i)).Where(x => x.g is { Count: > 1 })
                            .Select(x => new TicketCorrection(x.i, string.Join(" / ", x.g))).ToArray() };
                    if (value.RetireDuplicates is { Count: > 0 } retirements)
                    {
                        if (value.KeepDraft || draft == null || value.NextCandidate is not int next || candidateKeys[next] != draft.Story.ProposalKey)
                            throw new AgentModelJsonException("Return the current Story for revision when retiring a duplicate.");
                        ValidateRetirements(retirements, draft.Tasks, (value.Corrections ?? [])
                            .Where(c => c != null && c.TicketIndex >= 0 && c.TicketIndex < (reviewTasks?.Count ?? 0))
                            .Select(c => reviewTasks![c.TicketIndex].ProposalKey));
                    }
                    if (value.Corrections is { Count: > 0 } correctionsToCheck && (value.KeepDraft || reviewTasks is null ||
                        correctionsToCheck.Any(c => c is null || c.TicketIndex < 0 || c.TicketIndex >= reviewTasks.Count || string.IsNullOrWhiteSpace(c.Reason)) ||
                        correctionsToCheck.Select(c => c.TicketIndex).Distinct().Count() != correctionsToCheck.Count))
                        throw new AgentModelJsonException("Return one distinct in-range correction per affected provisional ticket only when returning the draft.");
                    if (!value.KeepDraft && draft is { Tasks.Count: > 1 } && value.NextCandidate is int returnedStory &&
                        candidateKeys[returnedStory] == draft.Story.ProposalKey && value.Corrections is not { Count: > 0 } &&
                        value.RetireDuplicates is not { Count: > 0 } && string.IsNullOrWhiteSpace(value.WholeStoryRevisionReason))
                        throw new AgentModelJsonException("Identify the affected provisional tickets in corrections. Give wholeStoryRevisionReason only for a change requiring every brief to be replanned.");
                    var obligations=ownership?.Coverage??roadmap.ScopeCoverage;
                    if(value.VerifiedSources?.Any(i=>i<0||i>=obligations.Count)==true)
                        throw new AgentModelJsonException("Verified source indexes must refer to supplied approved obligations.");
                    return value;
                }
            }, token);
            var choice = await ReadReviewAsync(boardItems.Count > 0);
            if (choice.CompareTicketIndexes is { Count: > 0 } selectedTickets)
            {
                foreach (var index in selectedTickets)
                    evidence[index] = evidence[index] with { Ticket = TicketForComparison(boardItems[evidence[index].Id]) };
                choice = await ReadReviewAsync(false);
            }
            await context.ReportProgressAsync(new { adaptivePlanning = "review", cycle.WorkstreamId, cycle.BoardId,
                sprintId = sprint?.Id, candidates = candidateKeys, choice.NextCandidate, choice.DraftAhead, choice.KeepDraft,
                pending = draft?.Story.ProposalKey, draftSessionId = draft?.SessionId, proposalDigest = draft?.ArtifactDigest, choice.RevisitWhen }, token);
            var used = choice.Actions.SelectMany(a => a.EvidenceIndexes).Distinct().Order().ToArray();
            // Receipts retain the cited identity and planning revision. Ticket bodies are read afresh for each judgment.
            var compact = used.Select(index => evidence[index] with { Ticket = null, BoardEntry = null }).ToArray();
            var remap = used.Select((index, offset) => (index, offset)).ToDictionary(x => x.index, x => x.offset);
            choice = choice with { Actions = choice.Actions.Select(a => a with {
                EvidenceIndexes = a.EvidenceIndexes.Select(index => remap[index]).ToArray() }).ToArray() };
            var digest = ProducerPolicyFingerprint.Digest(key);
            return (await store.MergeAsync<ReviewReceipt>(key, "game.planning.review.v1", 1, prior => prior ??
                new(digest, choice.NextCandidate is int i ? candidateKeys[i] : null, choice, compact, roles.Select(r => r.RoleKey).ToArray(), DateTimeOffset.UtcNow, evidenceDigest) {
                    Planning = planning, TechnicalConstraints = technicalConstraints, Outcomes = OutcomeCoverage(ownership?.Coverage ?? roadmap.ScopeCoverage, board.Items, plans, sprint?.CompletedAt,
                        (choice.VerifiedSources??[]).Select(i=>(ownership?.Coverage??roadmap.ScopeCoverage)[i].SourceKey).ToHashSet()) },
                new Dictionary<string,string>(), "review:" + digest, token)).Payload;
        }

        // A missed sprint notification still produces a review of that sprint's frozen report.
        ReviewReceipt? latest = null;
        foreach (var sprint in completed)
        {
            latest = await Decide($"game-sprint-review-v2:{cycle.WorkstreamId:N}:{sprint.Id:N}", sprint);

            try { await PublishSprintReviewAsync(cycle.WorkstreamId, cycle.BoardId, sprint, latest, context, token); }
            catch (Exception error) when (error is PlatformCapabilityException or HttpRequestException)
            {
                // The retained review is rediscovered by RecoverSprintReviewsAsync. A report transport
                // failure must not prevent current planning effects or grant a production decision.
                await context.ReportProgressAsync(new { reportPending = sprint.Id, reason = error.Message }, token);
            }
        }
        var key = "game-plan-assessment:" + evidenceDigest;
        // A settled publish-or-revise decision for this exact draft is reused while its material basis is unchanged.
        // A wait is never settled: it is judged again against current facts so it cannot outlive its reason.
        var settled = admissionKey is null ? null : (await context.Platform.ReadOperatingStateAsync<ReviewReceipt>(admissionKey, token))?.Payload;
        var current = settled ?? (latest?.Basis == evidenceDigest ? latest : await Decide(key, null));
        if (!admitting && current.Decision.DraftAhead && current.Story is not null)
        {
            // Inference can take longer than a user decision or a failed build. Leave the
            // settled history intact and let the next wake judge the new situation.
            var latestDecisions = await context.Platform.ReadDecisionsAsync(new(WorkstreamId: cycle.WorkstreamId), token);
            var latestBoard = await context.Platform.Work.ReadBoardAsync(cycle.BoardId, token);
            IEnumerable<(Guid, long, string, Guid?)> Direction(IEnumerable<DecisionRecord> source) =>
                source.Where(d => d.WorkstreamId == cycle.WorkstreamId).OrderBy(d => d.Id)
                    .Select(d => (d.Id, d.Revision, d.Status, d.SupersededByDecisionId));
            static IEnumerable<(Guid, long, string)> Delivery(WorkBoardDetail value) =>
                value.Items.OrderBy(i => i.Id).Select(i => (i.Id, i.PlanningRevision, i.Status));
            if (!Direction(decisions).SequenceEqual(Direction(latestDecisions)) ||
                !Delivery(board).SequenceEqual(Delivery(latestBoard)))
                return new(null, false, true, "Direction or delivery changed during review. Reassess before preparing more work.", evidenceDigest)
                    { Disposition = "wait" };
        }
        var admittingOnly = admissionKey is not null && current.Story == draft!.Story.ProposalKey && current.Decision.Disposition is (null or "select") &&
            current.Decision.KeepDraft && current.Decision.Actions.All(a => a.Kind == "proceed");
        var refreshed = settled is null && !admittingOnly
            ? await PlanningResourceContext.ReadAsync(context.Platform, cycle.WorkstreamId, cycle.TeamId, token) : null;
        if (refreshed is not null && refreshed.Fingerprint != resourceContext.Fingerprint)
        {
            // A legitimate staffing decision during inference invalidates the judgment, not the draft.
            // Refresh once in this callback. Continued change waits for the normal durable planning wake.
            if (factRefreshes == 0)
                return await ReviewAdaptivePlanAsync(cycle, roster, progress, choices,
                    await context.Platform.Work.ReadBoardAsync(cycle.BoardId, token),
                    await context.Platform.Work.ReadDeliveryPlansAsync(new(cycle.WorkstreamId), token),
                    await context.Platform.Work.ListSprintsAsync(cycle.BoardId, token), roadmap, handoff, context, token, ownership, admitting ? draft : null, 1, outlineConstraints);
            var changedBuild = refreshed.Resources.Where(r => r.ResourceType == ResourceCapabilities.BuildToolchain &&
                !resourceContext.Resources.Any(previous => previous.Id == r.Id && previous.Revision == r.Revision))
                .OrderByDescending(r => r.UpdatedAt).ThenBy(r => r.Id).FirstOrDefault();
            if (changedBuild is not null)
                return new(null, false, true, "Build capacity changed during review. Gabriel will reassess the retained draft when fulfillment settles.", evidenceDigest) {
                    Disposition = "wait", Dependency = new(ResourceCapabilities.Changed, changedBuild.Id, "Pending") };
            return new(null, false, true, "Current staffing or resources changed again. The Producer will reassess current facts on the next planning review; the existing draft is retained.", evidenceDigest) { Disposition = "wait" };
        }
        if (admissionKey is not null && settled is null && current.Decision.Disposition is null or "select")
            current = (await store.MergeAsync<ReviewReceipt>(admissionKey, "game.planning.review.v1", 1, prior => prior ?? current,
                new Dictionary<string,string>(), "admission:" + ProducerPolicyFingerprint.Digest(admissionKey), token)).Payload;
        var returningDraft = draft is not null && current.Story == draft.Story.ProposalKey &&
            current.Decision.Disposition is (null or "select") && !current.Decision.KeepDraft;
        var pendingBuild = current.Decision.Disposition == "wait" ? current.Evidence.FirstOrDefault(f => f.Kind == "pending-build-resource") : null;
        var pendingDirection = current.Decision.Disposition == "wait" ? current.Evidence.FirstOrDefault(f => f.Kind == "pending-direction") : null;
        // Only the requester can subscribe a personal commitment to a decision. Decisions
        // owned by others still arrive through the ordinary project review events.
        var ownsDirection = pendingDirection != null && Guid.TryParse(context.Identity?.EmployeeId, out var owner) &&
            decisions.Any(d => d.Id == pendingDirection.Id && d.RequestedByOrganizationUserId == owner);
        // A cited stop already belongs to sprint recovery. Use the live stage even for a
        // retained review, without letting an unrelated blocked ticket hold other planning.
        var waitingOnStop = current.Decision.Disposition == "wait" && !current.Evidence.Any(NeedsCheckpointRepair) &&
            current.Evidence.Any(f => f.Kind is "current-execution" or "item" && boardItems.TryGetValue(f.Id, out var item) &&
                item.SprintId is { } sprint && activeStages.GetValueOrDefault((sprint, item.Id)) == "Blocked");
        // The reply is new input to the judgment, but cannot by itself renew the request.
        string ConsultationBasis() => facts.Any(f => f.Kind == "design")
            ? ReviewBasis(facts.Where(f => f.Kind != "design")) : evidenceDigest;
        var decisionWait = await ApplyReviewEffectsAsync(current, cycle, roster, handoff, context, token, new(Settings.GetGuid("llmProviderId")!.Value, Settings.GetString("llmModel")),
            returningDraft, hasDependency: pendingBuild is not null || pendingDirection is not null || waitingOnStop, consultationBasis: ConsultationBasis);
        return new(current.Story, current.Decision.DraftAhead, current.Decision.KeepDraft, current.Decision.NextGoal + " " +
            string.Join(" ", current.Decision.Actions.Select(a => a.Rationale).Append(current.Decision.DraftRevisionReason)).TrimEnd(), current.Digest)
        {
            RevisionSource = returningDraft ? draft : null,
            RevisitWhen = current.Decision.RevisitWhen,
            RetiredTickets = current.Decision.RetireDuplicates is { Count: > 0 } pairs && draft != null
                ? pairs.ToDictionary(pair => draft.Tasks[pair.DuplicateIndex].ProposalKey, pair => draft.Tasks[pair.SurvivorIndex].ProposalKey) : null,
            TicketCorrections = current.Decision.Corrections is { Count: > 0 } corrections && reviewTasks != null
                ? corrections.ToDictionary(c => reviewTasks[c.TicketIndex].ProposalKey, c => c.Reason) : null,
            AdditionalDrafts = (current.Decision.AdditionalDraftCandidates ?? []).Select(i => candidateKeys[i]).ToArray(),
            Disposition = current.Decision.Disposition,
            Dependency = decisionWait ?? (ownsDirection ? new(WorkstreamEventNames.DecisionDecidedV1, pendingDirection!.Id, DecisionStatuses.Pending)
                : pendingBuild is null ? null : new(ResourceCapabilities.Changed, pendingBuild.Id, "Pending"))
        };
    }

    private static void ValidateRetirements(IReadOnlyList<DuplicateRetirement> pairs, IReadOnlyList<GameProposedWorkItemV1> tasks,
        IEnumerable<string> corrections)
    {
        var retired = new Dictionary<string,string>();
        foreach (var pair in pairs)
        {
            if (pair == null || pair.DuplicateIndex < 0 || pair.DuplicateIndex >= tasks.Count || pair.SurvivorIndex < 0 ||
                pair.SurvivorIndex >= tasks.Count || pair.DuplicateIndex == pair.SurvivorIndex ||
                tasks[pair.DuplicateIndex].WorkItemTypeKey != tasks[pair.SurvivorIndex].WorkItemTypeKey ||
                !retired.TryAdd(tasks[pair.DuplicateIndex].ProposalKey, tasks[pair.SurvivorIndex].ProposalKey))
                throw new AgentModelJsonException("Name each duplicate once with a distinct surviving ticket of the same work type in the complete Story.");
        }
        if (retired.Values.Any(retired.ContainsKey) || corrections.Any(retired.ContainsKey))
            throw new AgentModelJsonException("Use a final survivor for each duplicate. Put any separate rewrite on a surviving ticket.");
        string Owner(string key) => retired.GetValueOrDefault(key, key);
        var edges = tasks.GroupBy(t => Owner(t.ProposalKey)).ToDictionary(g => g.Key,
            g => g.SelectMany(t => t.DependencyProposalKeys).Select(Owner).Where(k => k != g.Key).ToHashSet());
        var pending = edges.Keys.ToHashSet();
        while (pending.Count > 0)
            if (pending.RemoveWhere(k => !edges[k].Overlaps(pending)) == 0)
                throw new AgentModelJsonException("These retirements would make a dependency cycle. Return a focused correction for the conflicting work.");
    }

    private static async Task PublishSprintReviewAsync(Guid projectId, Guid boardId, WorkSprint sprint, ReviewReceipt latest,
        AgentRuntimeContext context, CancellationToken token)
    {
        var outcomes = latest.Outcomes;
        var coverage = $"{outcomes.Count(o => o.Planned)} covered, {outcomes.Count(o => o.Verified)} verified, {outcomes.Count(o => !o.Verified)} outstanding.";
        var cited = latest.Evidence.Select(e => $"{e.Kind} {e.Id:D} ({e.Revision})").ToArray();
        var report = new ManagementStatusReport(sprint.Id, $"{sprint.Name}: {latest.Decision.FeelSummary} Outcomes: {coverage}",
            [], [latest.Decision.NextGoal], [], [], [], [], [latest.Decision.RevisitWhen], 0.7m, latest.ReviewedAt) {
            WorkstreamId = projectId, ReporterRole = "game-producer", Markdown = string.Join(", ", cited), ConversationTopics = ["game-sprint-review"] };
        var reportKey = $"game-review-sent:{projectId:N}:{sprint.Id:N}";
        if (await context.Platform.ReadOperatingStateAsync<ReviewReportSent>(reportKey, token) == null)
        {
            var manager = Guid.Parse(context.Identity!.ManagerEmployeeId!);
            var session = await context.Platform.Communication.StartBoardCoordinationAsync(new(manager, boardId, "Sprint review for CEO reporting",
                "Retain the Producer's sprint evidence and feel summary for the project report.", ["Record the sprint summary."],
                report.Summary, reportKey, new("video-game.sprint.review.v1", "1.0", reportKey, 1, true, JsonSerializer.SerializeToElement(report))), token);
            if (session.Status != "Completed" || session.BoardSource?.BoardId != boardId ||
                session.Initiator.OrganizationUserId.ToString() != context.Identity.EmployeeId || session.Target.OrganizationUserId != manager ||
                !session.Turns.Any(t => t.SpeakerOrganizationUserId == manager && t.Artifact?.Type == "video-game.sprint.review-received.v1" &&
                    t.Artifact.Key == reportKey && t.Artifact.Payload.TryGetProperty("CycleId", out var cycleId) &&
                    cycleId.TryGetGuid(out var reportedSprint) && reportedSprint == sprint.Id)) return;
            await new RevisionSafeProjectState(context.Platform).MergeAsync<ReviewReportSent>(reportKey, "game.review-reported.v1", 1, _ => new(sprint.Id),
                new Dictionary<string,string>(), reportKey, token);
        }
    }

    internal static IReadOnlyList<OutcomeVerification> OutcomeCoverage(IReadOnlyList<ProgressiveCoverage> sources,
        IReadOnlyList<WorkItem> items, IReadOnlyList<WorkDeliveryPlanResponse> plans, DateTimeOffset? cutoff,
        IReadOnlySet<string>? reviewedSources = null)
    {
        var epics = items.Where(i => i.Kind == "Epic" && i.Status != "Cancelled" && i.ProposalProvenance != null)
            .ToLookup(i => i.ProposalProvenance!.ProposalItemKey);
        var stories = items.Where(i => i.Kind == "Story" && i.Status != "Cancelled" && i.ProposalProvenance != null)
            .ToLookup(i => i.ParentItemId);
        var receipts = AcceptedIncrements(plans, cutoff)
            .SelectMany(p => StoryScopeIds(p.Scope).Select(id => (Story: id, Plan: p.Receipt.Id))).ToLookup(p => p.Story);
        return sources.Select(source =>
        {
            var owners = source.ProposalKeys.Distinct().Select(key => epics[key].SingleOrDefault()).ToArray();
            var planned = owners.Length > 0 && owners.All(e => e != null);
            var verified = reviewedSources?.Contains(source.SourceKey)==true && planned &&
                owners.All(e => stories[e!.Id].Any() && stories[e.Id].All(s => receipts.Contains(s.Id)));
            var evidence = owners.Where(e => e != null).SelectMany(e => stories[e!.Id])
                .SelectMany(s => receipts[s.Id]).Select(r => r.Plan).Distinct().Order().ToArray();
            return new OutcomeVerification(source.SourceKey, planned, verified, evidence);
        }).ToArray();
    }

    private async Task RecoverSprintReviewsAsync(ProducerPlanningCycleState state, ProducerAcceptedHandoff handoff,
        AgentTeamContext roster, AgentRuntimeContext context, CancellationToken token)
    {
        if (!state.AdaptivePlanning || state.Progressive is not { } progress ||
            (progress.LastPublishedSessionId ?? state.TechnicalDirectorSessionId) is not Guid planningId) return;
        var sprints = await context.Platform.Work.ListSprintsAsync(state.BoardId, token);
        foreach (var sprint in sprints.Where(s => s.Status == "Completed").OrderBy(s => s.Sequence))
        {
            var sent = $"game-review-sent:{state.WorkstreamId:N}:{sprint.Id:N}";
            if (await context.Platform.ReadOperatingStateAsync<ReviewReportSent>(sent, token) != null) continue;
            var key = $"game-sprint-review-v2:{state.WorkstreamId:N}:{sprint.Id:N}";
            var saved = await context.Platform.ReadOperatingStateAsync<ReviewReceipt>(key, token);
            if (saved != null)
            {
                await PublishSprintReviewAsync(state.WorkstreamId, state.BoardId, sprint, saved.Payload, context, token);
                continue;
            }
            var session = await context.Platform.Communication.ReadCoordinationAsync(planningId, token);
            if (session.Status != "Completed" || session.BoardSource?.BoardId != state.BoardId ||
                session.Initiator.OrganizationUserId.ToString() != context.Identity?.EmployeeId ||
                session.Turns.LastOrDefault(t => t.SpeakerOrganizationUserId == session.Target.OrganizationUserId &&
                    t.Artifact?.Type == "video-game.production.technical-delivery-proposal.v1")?.Artifact is not { } artifact ||
                ReadProgressiveEvidence(artifact) is not { Adaptive: true } roadmap || roadmap.OutlineDigest != progress.OutlineDigest) return;
            var plan = artifact.Payload.Deserialize<GameTechnicalDeliveryProposalV1>()!;
            if (plan.Cycle.WorkstreamId != state.WorkstreamId || plan.Cycle.BoardId != state.BoardId ||
                plan.Cycle.ApprovedPackageId != handoff.PlanningPackageId) return;
            var board = await context.Platform.Work.ReadBoardAsync(state.BoardId, token);
            var deliveries = await context.Platform.Work.ReadDeliveryPlansAsync(new(state.WorkstreamId), token);
            var ownership = await ReadOwnershipProjectionAsync(plan.Cycle, roadmap, context, token);
            if (ownership is not { } reviewed) return; // Normal planning records the reviewed owners first.
            await ReviewAdaptivePlanAsync(plan.Cycle, roster, progress, OwnershipCandidates(SuccessorCandidates(plan.DeliveryItems,
                roadmap.DetailedStoryKeys.ToHashSet()), plan.DeliveryItems, reviewed), board, deliveries, sprints, roadmap, handoff, context, token, reviewed, outlineConstraints: plan.TechnicalConstraints);
            return;
        }
    }

    internal static ReviewChoice ValidateReview(ReviewChoice value, int candidateCount, IReadOnlyList<CoverageRoleChoice> roles, IReadOnlyList<ReviewFact> evidence,
        int? draftCandidate = null)
    {
        // Each rule reports its own correction. One combined message gives a model nothing to act on,
        // and a smaller model then repeats a different mistake on every attempt.
        static AgentModelJsonException Reject(string correction) => new(correction);
        if (string.IsNullOrWhiteSpace(value.NextGoal) || string.IsNullOrWhiteSpace(value.RevisitWhen) || string.IsNullOrWhiteSpace(value.FeelSummary))
            throw Reject("Give non-empty nextGoal, revisitWhen and feelSummary.");
        if (value.Disposition is not (null or "select" or "refine" or "wait" or "conclude"))
            throw Reject("disposition must be select, refine, wait or conclude.");
        if (candidateCount == 0 && (value.NextCandidate is not null || value.Disposition == "select"))
            throw Reject("No candidate is eligible in this review, so nothing can be selected. Use disposition wait or refine with nextCandidate null, " +
                "and name in an action what must change before work can be selected.");
        if (value.NextCandidate is int i && (i < 0 || i >= candidateCount))
            throw Reject($"nextCandidate must be a zero-based integer index into the supplied candidates (0..{candidateCount - 1}), never a key or title.");
        if ((value.Disposition == "select" || value.Disposition is null && candidateCount > 0) && value.NextCandidate is null)
            throw Reject($"disposition select needs nextCandidate as a zero-based integer index into the supplied candidates (0..{candidateCount - 1}).");
        if (value.Disposition is "refine" or "wait" or "conclude" && value.NextCandidate is not null)
            throw Reject("Only disposition select names a nextCandidate. Use null with refine, wait or conclude.");
        if (value.Disposition == "conclude" && candidateCount > 0)
            throw Reject("conclude is only valid when no candidates remain.");
        if (value.AdditionalDraftCandidates is { Count: > 0 } extras && (!value.DraftAhead || value.NextCandidate is null || extras.Distinct().Count() != extras.Count ||
                extras.Any(i => i < 0 || i >= candidateCount || i == value.NextCandidate)))
            throw Reject("additionalDraftCandidates requires a selection, draftAhead true and distinct eligible indexes other than nextCandidate. Use [] for no additional drafts.");
        if (value.Actions is not { Count: > 0 }) throw Reject("Give at least one action.");
        foreach (var a in value.Actions)
        {
            if (a == null || a.Kind is not ("proceed" or "resequence" or "refine" or "clarify-scope" or "ask-implementer" or "consult" or "hire" or "spend" or "qa-disposition" or "escalate" or "ceo-hold"))
                throw Reject("Choose a supported review action such as proceed, refine, clarify-scope, ask-implementer or consult.");
            if (string.IsNullOrWhiteSpace(a.Rationale)) throw Reject($"The {a.Kind} action needs a rationale.");
            if (a.EvidenceIndexes is not { Count: > 0 } || a.EvidenceIndexes.Any(i => i < 0 || i >= evidence.Count))
                throw Reject($"The {a.Kind} action must cite evidenceIndexes within 0..{evidence.Count - 1} of the supplied evidence.");
            if (a.Kind is "hire" or "consult" ? !roles.Any(r => r.Capability == a.Capability) : a.Capability is not null)
                throw Reject(a.Kind is "hire" or "consult"
                    ? $"The {a.Kind} action must copy one supplied Capability name exactly."
                    : $"The {a.Kind} action uses null capability; only consult and hire name one.");
            if (a.Kind == "ceo-hold" && !a.EvidenceIndexes.Any(i => evidence[i].Kind == "item"))
                throw Reject("A ceo-hold must cite the evidence index of at least one otherwise ready board item it holds.");
            if (a.Kind == "consult" && roles.Any(r => r.Capability == a.Capability && RoleTaxonomy.SatisfiesRole([r.RoleKey], VideoGameRoleKeys.Engineer)))
                throw Reject("Read the full ticket and criteria for scope. Use clarify-scope for conflicting intent, wait for running work, or ask-implementer for an observation only the assigned author can supply.");
            if (a.Kind is "clarify-scope" or "ask-implementer")
            {
                var tickets = a.EvidenceIndexes.Distinct().Select(i => evidence[i]).Where(f => f.Kind is "item" or "container").ToArray();
                if (tickets.Length != 1 || a.Kind == "ask-implementer" && tickets[0].Kind != "item")
                    throw Reject("Cite exactly one source ticket for the question. An implementation question requires an executable ticket.");
                if (a.Rationale.Contains('@') || a.Rationale.Length > 6000)
                    throw Reject("Provide one bounded ticket question without @mentions. The assigned recipient is selected from current records.");
            }
            if (a.Kind == "qa-disposition" && !a.EvidenceIndexes.Any(i => evidence[i].Kind is "qa" or "finding"))
                throw Reject("A qa-disposition must cite a qa or finding evidence index.");
        }
        // A correction addressed to the supplied draft identifies the same Story even when
        // the reviewer calls the disposition "refine" and supplies no candidate index.
        if (value.Disposition == "refine" && !value.KeepDraft && draftCandidate is >= 0 && draftCandidate < candidateCount &&
            !string.IsNullOrWhiteSpace(value.DraftRevisionReason) && value.Actions.Any(a => a.Kind == "refine"))
            value = value with { Disposition = "select", NextCandidate = draftCandidate };
        if (value.NextCandidate is int selected && selected == draftCandidate && !value.KeepDraft && string.IsNullOrWhiteSpace(value.DraftRevisionReason))
            throw new AgentModelJsonException("Review the supplied task briefs. Keep a suitable draft, or provide draftRevisionReason naming the affected task or criterion, conflicting evidence and needed correction.");
        if (draftCandidate is not null && value.NextCandidate == draftCandidate && !value.KeepDraft)
        {
            var cited = value.Actions.Where(a => a.Kind == "refine").SelectMany(a => a.EvidenceIndexes).Select(i => evidence[i]).ToArray();
            if (cited.Any(f => f.Kind == "build-environment") && cited.All(f => f.Kind is "build-environment" or "design" or "container"))
                throw new AgentModelJsonException("A provider selection and advisory comments do not justify a correction to the Technical Director's proposal on their own. Keep the draft or cite the accepted requirement, current decision, or observed delivery finding that the draft violates. Schedule concrete provider setup requirements with engineering.");
        }
        return value;
    }

    private static bool NeedsCheckpointRepair(ReviewFact f) => f.Kind == "current-execution" &&
        f.Detail.Contains("code=runtime.repeated_operation;", StringComparison.Ordinal);

    internal static async Task<PersonalTodoDependency?> ApplyReviewEffectsAsync(ReviewReceipt receipt, GameProductionPlanningCycleV1 cycle,
        AgentTeamContext roster, ProducerAcceptedHandoff handoff, AgentRuntimeContext context, CancellationToken token, AgentLlmSelection? resolutionModel = null,
        bool returningDraft = false, bool hasDependency = false, Func<string>? consultationBasis = null)
    {
        PersonalTodoDependency? decisionWait = null;
        void ObserveDecision(ReviewActionReceipt effect)
        {
            if (receipt.Decision.Disposition == "wait" && effect.Status == DecisionStatuses.Pending &&
                effect.Kind is "escalate" or "ceo-hold" or "qa-disposition")
                decisionWait ??= new(WorkstreamEventNames.DecisionDecidedV1, effect.Id, effect.Status);
        }
        var awaitingResult = receipt.Decision.Disposition == "wait" && receipt.Evidence.Any(f => f.AwaitingResult);
        var declaredActions = receipt.Decision.Actions.Count;
        if (!hasDependency && !awaitingResult && receipt.Decision.Disposition is "refine" or "wait" && !receipt.Decision.Actions.Any(a => a.Kind is "refine" or "clarify-scope" or "ask-implementer" or "consult" or "hire" or "spend" or "qa-disposition" or "escalate" or "ceo-hold"))
        {
            // Ask for diagnosis when nothing owns the uncertainty.
            receipt = receipt with { Decision = receipt.Decision with { Actions = receipt.Decision.Actions.Append(
                new ReviewAction("refine", receipt.Decision.NextGoal + " " + receipt.Decision.RevisitWhen, null,
                    Enumerable.Range(0, receipt.Evidence.Count).ToArray())).ToArray() } };
        }
        for (int i = 0; i < receipt.Decision.Actions.Count; i++)
        {
            var action = receipt.Decision.Actions[i];
            var key = $"review-action:{receipt.Digest}:{i}";
            if (action.Kind is "proceed" or "resequence") continue;
            var refs = action.EvidenceIndexes.Select(index => receipt.Evidence[index]).ToArray();
            var journal = new RevisionSafeProjectState(context.Platform);
            var recorded = await context.Platform.ReadOperatingStateAsync<ReviewActionReceipt>(key, token);
            var protectedAction = action.Kind is "hire" or "spend" or "ceo-hold" or "escalate" or "qa-disposition";
            var registryKey = "game-review-proposals:" + cycle.WorkstreamId.ToString("N");
            var role = action.Capability is { } capability
                ? CoverageRoleCatalog(receipt.Roles).SingleOrDefault(r => r.Capability == capability && receipt.Roles.Contains(r.RoleKey))?.RoleKey : null;
            if (action.Kind is "hire" or "consult" && role is null)
                throw new AgentModelJsonException("Reassess this action using a named capability from its recorded catalog before applying it.");
            var intent = ProducerPolicyFingerprint.Digest(JsonSerializer.Serialize(new { action.Kind, role, action.Rationale,
                evidence = refs.Where(f => f.Kind != "proposal").Select(f => f.Id).Order() }));
            if (recorded != null && !protectedAction) continue;
            var previous = protectedAction ? await context.Platform.ReadOperatingStateAsync<ReviewProposals>(registryKey, token) : null;
            if (previous?.Payload.Actions.FirstOrDefault(p => p.ProposalKey == key || p.Intent == intent) is { } retained)
            {
                ObserveDecision(retained);
                continue;
            }
            var spend = action.Kind == "spend" ? new ApprovalProposalRequest("game-experiment-spend", action.Rationale,
                JsonSerializer.Serialize(new { cycle.WorkstreamId, cycle.ApprovedPackageDigest, proposal = key, evidence = refs }),
                "Financial", key) : null;
            async Task Record(Guid id, string status)
            {
                var bound = new ReviewActionReceipt(action.Kind, id, status, key) { Intent = intent, Spend = spend,
                    Rationale = action.Rationale, StoryKey = receipt.Story };
                if (protectedAction)
                    await journal.MergeAsync<ReviewProposals>(registryKey, "game.review-proposals.v1", 1,
                        old => new((old?.Actions ?? []).Append(bound).DistinctBy(r => r.Id).ToArray()),
                        new Dictionary<string,string>(), key + ":register", token);
                await journal.MergeAsync<ReviewActionReceipt>(key, "game.review-action.v1", 1,
                    old => old ?? bound, new Dictionary<string,string>(), key + ":receipt", token);
                ObserveDecision(bound);
            }
            if (action.Kind == "hire")
            {
                var staffing = await ProposeCoverageAsync(cycle.WorkstreamId, cycle.BoardId, roster,
                    [new("specialist-execution", role!, ["work.execution.run"], null, true, action.Rationale)],
                    context, token, handoff.RevisionDigest);
                if (staffing != null) await Record(staffing.Id, staffing.Status);
            }
            else if (action.Kind is "clarify-scope" or "ask-implementer")
            {
                var ticket = refs.Where(f => f.Kind is "item" or "container").DistinctBy(f => f.Id).Single();
                var comment = await AskPlanningQuestionAsync(action, ticket, cycle, roster, context, token);
                await Record(comment.Id, "Asked");
            }
            else if (action.Kind is "consult" or "refine")
            {
                var interrupted = refs.Where(NeedsCheckpointRepair).Select(f => f.Id).ToHashSet();
                if (interrupted.Count > 0)
                {
                    // Board planning advice cannot resume code. Re-read the exact stage and
                    // route its checkpoint through the assigned worker's execution channel.
                    var routed = false;
                    foreach (var sprint in (await context.Platform.Work.ListSprintsAsync(cycle.BoardId, token)).Where(s => s.Status == "Active"))
                    {
                        var execution = await context.Platform.Work.ReadOrchestrationAsync(new(cycle.BoardId, sprint.Id), token);
                        if (execution?.Status != "Active") continue;
                        foreach (var item in execution.Items.Where(item => interrupted.Contains(item.WorkItemId)))
                        {
                            var stage = item.Stages.SingleOrDefault(s => s.StageKey == item.CurrentStageKey && s.Traversal == item.Traversal);
                            if (stage is null || CheckpointRepair(cycle.BoardId, execution.Id, stage) is not { } repair) continue;
                            var resumed = await context.Platform.Work.RetryBlockedStageAsync(repair, token);
                            await Record(stage.Id, resumed.Status);
                            routed = true;
                        }
                    }
                    if (routed) continue;
                }
                // AdvanceProgressivePlanningAsync sends all refinement guidance on the same Story revision.
                if (returningDraft && action.Kind == "refine" && interrupted.Count == 0) continue;
                var scope = receipt.Story ?? "project";
                var registry = "design-consults:" + cycle.WorkstreamId.ToString("N");
                // An automatic diagnosis covers the whole wait. Rewording or changing
                // citations cannot start it again. Explicit questions can target different tickets.
                var requestBasis = ProducerPolicyFingerprint.Digest(JsonSerializer.Serialize(new {
                    cycle.BoardId, scope, action.Kind, action.Capability, basis = consultationBasis?.Invoke() ?? receipt.Basis,
                    tickets = i >= declaredActions ? null : refs.Where(f => f.Kind is "current-execution" or "item" or "container")
                        .Select(f => f.Id).Distinct().Order() }));
                var prior = await context.Platform.ReadOperatingStateAsync<DesignConsultations>(registry, token);
                if (prior?.Payload.Requests.Any(r => r.RequestBasis == requestBasis && r.ArtifactKey != key) == true) continue;
                var questionText = receipt.TechnicalConstraints.Count == 0 ? action.Rationale : action.Rationale +
                    "\nTechnical constraints from the Technical Director's project proposal:\n" + string.Join("\n", receipt.TechnicalConstraints);
                var question = new WorkContributionRequest(cycle.WorkstreamId,cycle.BoardId,scope,questionText,
                    [new(handoff.ArtifactId,handoff.AcceptedRevisionId,handoff.RevisionDigest)]);
                var artifact = CollaborationActions.WithDocuments(new(WorkContributions.RequestType,"1.0",key,1,true,
                    JsonSerializer.SerializeToElement(question)),[new(handoff.ArtifactId,handoff.AcceptedRevisionId,handoff.RevisionDigest)]);
                var (member,session) = await StartReviewConsultationAsync(key,action,roster,cycle,artifact,context,resolutionModel,token);
                await TrackedCollaboration.QueueCardAsync(context,session,new("Receive scoped planning advice",action.Rationale) {
                    WorkstreamId=cycle.WorkstreamId,TeamId=cycle.TeamId,BoardId=cycle.BoardId},token);
                await journal.MergeAsync<DesignConsultations>(registry,"game.design-consults.v1",1,
                    prior=>new((prior?.Requests??[]).Append(new DesignWatch(session.Id,scope,Guid.Parse(member.EmployeeId),key)
                        { RequestBasis = requestBasis }).DistinctBy(w=>w.ArtifactKey).ToArray()),
                    new Dictionary<string,string>(),key+":watch",token);
                await Record(session.Id,session.Status);
            }
            else if (action.Kind == "spend")
            {
                var proposal = await context.Platform.ProposeApprovalAsync(spend!, token);
                await Record(proposal.ApprovalId, proposal.Status);
            }
            else if (action.Kind is "ceo-hold" or "qa-disposition" or "escalate")
            {
                // A planning decision cannot grant budget, mark a finding resolved or amend acceptance criteria.
                // Existing spending, scope-amendment and finding-disposition flows retain that authority.
                var affected = refs.Where(f => f.Kind is "item" or "current-execution").Select(f => f.Id).Distinct().Order().ToArray();
                var live = await context.Platform.Work.ReadBoardAsync(cycle.BoardId, token);
                var observations = new List<object>();
                var stopped = new List<(Guid ItemId, WorkStageExecutionResponse Stage)>();
                foreach (var sprint in (await context.Platform.Work.ListSprintsAsync(cycle.BoardId, token)).Where(s => s.Status == "Active"))
                {
                    var execution = await context.Platform.Work.ReadOrchestrationAsync(new(cycle.BoardId, sprint.Id), token);
                    foreach (var item in execution?.Items.Where(i => affected.Length == 0 || affected.Contains(i.WorkItemId)) ?? [])
                    {
                        var stage = item.Stages.SingleOrDefault(s => s.StageKey == item.CurrentStageKey && s.Traversal == item.Traversal);
                        if (stage?.Status == "Blocked" && stage.LatestOutcome is not null) stopped.Add((item.WorkItemId, stage));
                        observations.Add(new { item.WorkItemId, item.Status, stage?.Id, stage?.LastOutcomeCode,
                            stage?.LastSummary, stage?.LastError, stage?.LatestOutcome });
                    }
                }
                // The delivery recovery owner commissions independent advice and brings both
                // answers back to management. A second planning decision would race that work.
                if (stopped.Count == 1 && stopped[0].Stage is { StageKey: "quality",
                    LatestOutcome: { Disposition: "Completed", OutcomeCode: "failed" or "changes_requested" } review } &&
                    review.Evidence?.Any(e => e.Kind == "commit") == true) continue;
                var facts = JsonSerializer.SerializeToElement(new { items = live.Items.Where(i => affected.Contains(i.Id))
                    .OrderBy(i => i.Id).Select(i => new { i.Id, i.Status, i.PlanningRevision }), observations });
                var scope = await context.Platform.Artifacts.GetAsync(handoff.ArtifactId, token);
                var accepted = scope.Revisions.Single(r => r.Id == handoff.AcceptedRevisionId && r.ContentSha256 == handoff.RevisionDigest && r.Status == "Accepted");
                var dependency = stopped.Count == 1 ? StoppedWorkDependency(cycle.BoardId, stopped[0].ItemId, stopped[0].Stage)
                    : (Root: AgentOperatingStateKey.Create("planning-dependency", new { cycle.BoardId, affected }), Facts: facts);
                var decision = await WorkRequirementResolution.RequestAsync(cycle.WorkstreamId, "video-game.management-direction.v1", "work-planning",
                    dependency.Root, dependency.Facts,
                    accepted.Content, [new("artifact", handoff.ArtifactId, handoff.AcceptedRevisionId, handoff.RevisionDigest,
                        "video-game.production-plan.v1", "Accepted")], context,
                    resolutionModel ?? throw new InvalidOperationException("A configured planning model is required for inferred resolution."), null, token);
                await Record(decision.Id, decision.Status);
            }
        }
        return decisionWait;
    }

    private sealed class PlanningDependencyPendingException(string message) : Exception(message);
    private sealed record ConsultationRecipient(Guid EmployeeId, Guid InstallationId, string Reason);
    private sealed record ConsultationRejection(string Message);

    private static async Task<(AgentTeammate,AgentCoordinationSession)> StartReviewConsultationAsync(string key, ReviewAction action,
        AgentTeamContext roster, GameProductionPlanningCycleV1 cycle, AgentCoordinationArtifactSubmission artifact,
        AgentRuntimeContext context, AgentLlmSelection? selection, CancellationToken token)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var dispatchKey = attempt == 0 ? key : key + ":corrected";
            var rejected = await context.Platform.ReadOperatingStateAsync<ConsultationRejection>(dispatchKey + ":rejection",token);
            if (rejected is not null)
            {
                if (attempt == 0) continue;
                throw new InvalidOperationException("Consultation remains blocked after one corrected request. The reporting manager must resolve the recorded routing or access failure before retry: " + rejected.Payload.Message);
            }
            var prior = attempt == 0 ? null : await context.Platform.ReadOperatingStateAsync<ConsultationRejection>(key + ":rejection",token);
            if (prior is not null)
                roster = (await PlanningResourceContext.ReadAsync(context.Platform,cycle.WorkstreamId,cycle.TeamId,token)).Roster ?? roster with { Members = [] };
            var member = await ResolveConsultationAsync(dispatchKey,action,roster,context,selection,token,prior?.Payload.Message);
            if (member is null) throw new PlanningDependencyPendingException("The Producer retains this draft and owns finding a qualified consultation recipient for: " + action.Rationale);
            try
            {
                var session = await context.Platform.Communication.StartBoardCoordinationAsync(new(Guid.Parse(member.EmployeeId),
                    cycle.BoardId,"Scoped contribution",action.Rationale,["Answer the scoped question with attributed judgment and evidence needed."],
                    action.Rationale,dispatchKey,artifact),token);
                return (member,session);
            }
            catch (PlatformCapabilityException error) when (error.Retryable != true && error.Code is PlatformCapabilityErrorCode.Denied or PlatformCapabilityErrorCode.ValidationFailed or PlatformCapabilityErrorCode.Conflict)
            {
                await new RevisionSafeProjectState(context.Platform).MergeAsync<ConsultationRejection>(dispatchKey + ":rejection",
                    "planning.consultation-rejection.v1",1,old => old ?? new(error.Message),new Dictionary<string,string>(),dispatchKey + ":rejected",token);
                if (attempt == 1) throw new InvalidOperationException("Consultation was rejected after one correction. The reporting manager owns resolving this failure before retry: " + error.Message,error);
            }
        }
        throw new InvalidOperationException("The reporting manager must resolve the retained consultation rejection before retry.");
    }

    private static async Task<AgentTeammate?> ResolveConsultationAsync(string actionKey, ReviewAction action,
        AgentTeamContext roster, AgentRuntimeContext context, AgentLlmSelection? selection, CancellationToken token, string? previousRejection = null)
    {
        var identity = context.Identity ?? throw new InvalidOperationException("Consultation requires the current employee identity.");
        var candidates = ConsultationRouting.Candidates(roster.Members, identity.EmployeeId).Where(m => action.Kind == "refine"
            ? RoleTaxonomy.SatisfiesRole(m.DeclaredRoleKeys, VideoGameRoleKeys.TechnicalDirector)
            : !RoleTaxonomy.SatisfiesRole(m.DeclaredRoleKeys, VideoGameRoleKeys.Engineer)).ToList();
        var key = actionKey + ":recipient:v1";
        var retained = await context.Platform.ReadOperatingStateAsync<ConsultationRecipient>(key, token);
        if (retained is not null && candidates.SingleOrDefault(p => p.EmployeeId == retained.Payload.EmployeeId.ToString() &&
            p.AgentInstallationId == retained.Payload.InstallationId) is { } existing) return existing;
        if (candidates.Count == 0) return null;
        AgentTeammate? member;
        string reason;
        if (action.Kind == "refine")
        {
            member = SelectRoleMember(roster with { Members = candidates }, VideoGameRoleKeys.TechnicalDirector);
            reason = "Available technical refinement contributor.";
        }
        else
        {
            if (selection is null) throw new InvalidOperationException("Consultation routing requires the configured planning model.");
            var choice = await ConsultationRouting.SelectAsync(candidates, identity, action.Rationale, action.Capability,
                context.CreateChatClient(selection), token, previousRejection);
            member = choice.Candidate is int index ? candidates[index] : null;
            reason = choice.Reason;
        }
        if (member is null) return null;
        var recipient = new ConsultationRecipient(Guid.Parse(member.EmployeeId), member.AgentInstallationId!.Value, reason);
        var saved = await new RevisionSafeProjectState(context.Platform).MergeAsync<ConsultationRecipient>(key,
            "planning.consultation-recipient.v1", 1, old => old is not null && candidates.Any(p =>
                p.EmployeeId == old.EmployeeId.ToString() && p.AgentInstallationId == old.InstallationId) ? old : recipient,
            new Dictionary<string,string>(), key + ":" + recipient.InstallationId.ToString("N"), token);
        return candidates.Single(p => p.EmployeeId == saved.Payload.EmployeeId.ToString() && p.AgentInstallationId == saved.Payload.InstallationId);
    }

    internal sealed record ReviewActionReceipt(string Kind, Guid Id, string Status, string ProposalKey)
    {
        public string? StoryKey { get; init; }
        public string? Intent { get; init; }
        public string? Rationale { get; init; }
        public ApprovalProposalRequest? Spend { get; init; }
    }
    internal sealed record ReviewProposals(IReadOnlyList<ReviewActionReceipt> Actions);

    internal static async Task<IReadOnlyList<ReviewFact>> RefreshReviewProposalsAsync(Guid project,
        IReadOnlyList<DecisionRecord> decisions, AgentRuntimeContext context, CancellationToken token)
    {
        var key = "game-review-proposals:" + project.ToString("N");
        var registry = await context.Platform.ReadOperatingStateAsync<ReviewProposals>(key, token);
        var facts = new List<ReviewFact>();
        foreach (var action in registry?.Payload.Actions ?? [])
        {
            string? status = action.Status;
            var currentDecision = action.Kind is "escalate" or "ceo-hold" or "qa-disposition"
                ? DecisionContinuations.Current(action.Id, project, decisions) : null;
            if (action.Kind is "escalate" or "ceo-hold" or "qa-disposition") status = currentDecision?.Status;
            if (status is not ("Approved" or "Rejected" or "Decided" or "Cancelled" or "Superseded"))
            {
                if (action.Kind == "hire")
                {
                    var response = await context.Platform.ReadResourceChangesAsync(new(RequestId: action.Id), token);
                    status = response.Requests.SingleOrDefault(r => r.Id == action.Id && r.WorkstreamId == project)?.Status;
                }
                else if (action.Spend is { } spend)
                {
                    var response = await context.Platform.ProposeApprovalAsync(spend, token);
                    if (response.ApprovalId == action.Id) status = response.Status;
                }
                else status = decisions.SingleOrDefault(d => d.Id == action.Id && d.WorkstreamId == project)?.Status;
            }
            if (status != null && status != action.Status)
            {
                var journal = new RevisionSafeProjectState(context.Platform);
                await journal.MergeAsync<ReviewProposals>(key, "game.review-proposals.v1", 1,
                    old => new((old?.Actions ?? []).Select(p => p.Id == action.Id && p.Status == action.Status ? p with { Status = status } : p).ToArray()),
                    new Dictionary<string,string>(), action.ProposalKey + ":observed:" + status, token);
            }
            facts.Add(new("proposal", currentDecision?.Id ?? action.Id, status ?? "Unavailable", action.Kind + " | " +
                (currentDecision is null ? action.Rationale : currentDecision.Summary + " | " + currentDecision.Rationale)));
        }
        return facts;
    }
    internal sealed record DesignWatch(Guid SessionId, string Story, Guid SpecialistId, string ArtifactKey)
    {
        public Guid? ChatTurnId { get; init; }
        public string? RequestBasis { get; init; }
    }
    internal sealed record DesignConsultations(IReadOnlyList<DesignWatch> Requests);
    private static async Task<IReadOnlyList<ReviewFact>> ReadDesignAdviceAsync(Guid project, WorkBoardDetail board, AgentRuntimeContext context, CancellationToken token)
    {
        var registry = await context.Platform.ReadOperatingStateAsync<DesignConsultations>("design-consults:" + project.ToString("N"), token);
        var facts = new List<ReviewFact>();
        foreach (var pending in registry?.Payload.Requests ?? [])
        {
            if (pending.ChatTurnId is Guid turnId)
            {
                var chat = await context.Platform.Communication.ReadChatAsync(pending.SessionId, token);
                var answer = chat.Messages.LastOrDefault(m => m.ChatTurnId == turnId && m.SenderOrganizationUserId == pending.SpecialistId);
                if (answer != null) facts.Add(new("design", answer.Id, turnId.ToString(), $"{answer.SenderDisplayName} on {pending.Story}: {answer.Content}"));
                continue;
            }
            var session = await context.Platform.Communication.ReadCoordinationAsync(pending.SessionId, token);
            if (session.Status != "Completed" || session.BoardSource?.BoardId != board.Board.Id ||
                session.Target.OrganizationUserId != pending.SpecialistId || session.Initiator.OrganizationUserId != board.Board.ManagerOrganizationUserId ||
                session.Turns.LastOrDefault(t => t.SpeakerOrganizationUserId == pending.SpecialistId &&
                    t.Artifact?.Type is "video-game.design.advice.v1" or WorkContributions.AnswerType && t.Artifact.Key == pending.ArtifactKey)?.Artifact is not { } reply) continue;
            WorkContributionAnswer? advice;
            if (reply.Type == WorkContributions.AnswerType)
            {
                var verified = await WorkContributions.ReadAnswerAsync(session.Turns, session.Initiator.OrganizationUserId,
                    pending.SpecialistId, project, board.Board.Id, context.Platform, token);
                if (verified?.Key != pending.ArtifactKey) continue;
                advice = verified.Answer;
            }
            else advice = reply.Payload.Deserialize<WorkContributionAnswer>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (advice is null) continue;
            var detail = $"{session.Target.DisplayName} on {pending.Story}: {advice.Assessment} Proposed change: {advice.ProposedChange}. Evidence needed: {advice.EvidenceNeeded}";
            facts.Add(new("design", session.Id, reply.Digest, detail));
            var owner = board.Items.FirstOrDefault(t => t.ProposalProvenance?.ProposalItemKey == pending.Story) ??
                board.Items.FirstOrDefault(t => t.Kind == "Epic" && pending.Story.StartsWith(t.ProposalProvenance?.ProposalItemKey + ".story-", StringComparison.Ordinal));
            if (owner != null) await WorkContributionLinks.AssociateAsync(new(project, board.Board.Id, owner.Id,
                session.Id, pending.SpecialistId, reply.Key, reply.Digest), context, token);
        }
        return facts;
    }

    private sealed record ReviewReportSent(Guid SprintId);
}
