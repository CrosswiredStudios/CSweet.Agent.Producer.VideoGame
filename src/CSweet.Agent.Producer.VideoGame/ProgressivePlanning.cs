using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using CSweet.Agent.SDK.VideoGame.Contracts;
using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    internal sealed record ProgressiveRequest(string Phase, string DirectionsDigest, string? ScopeKey = null,
        string? OutlineDigest = null, string? StoryKey = null, IReadOnlyList<string>? DetailedStoryKeys = null, string? ReviewDirectionsDigest = null, IReadOnlyList<string>? ManagerDirections = null, bool Adaptive = false, string? DraftBasis = null, IReadOnlyDictionary<string,string>? AcceptedBases = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        Guid? PreviousDraft = null)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyDictionary<string,string>? TicketCorrections { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyDictionary<string,string>? RetiredTickets { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? PreviousDigest { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool Provisional { get; init; }
    }
    internal sealed record ProgressiveCoverage(string SourceKey, IReadOnlyList<string> ProposalKeys)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? Statement { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string>? Citations { get; init; }
    }
    internal sealed record ProgressiveEvidence(string Phase, string ScopeKey, string OutlineDigest, string DirectionsDigest,
        IReadOnlyList<string> DetailedStoryKeys, IReadOnlyList<ProgressiveCoverage> ScopeCoverage)
    {
        public bool Adaptive { get; init; }
        public IReadOnlyDictionary<string, string[]>? TaskConstraints { get; init; }
        public string? RepositorySetupTaskKey { get; init; }
        public string? ReviewedDirectionsDigest { get; init; }
        public IReadOnlyList<string>? ReviewedAuthorityQuestions { get; init; }
        public IReadOnlyList<PlanningFollowUp>? PlanningFollowUps { get; init; }
    }
    // An older draft can survive when a separate refinement publishes the same Story.
    // Keep the original sessions for audit. Retire only provisional pointers covered by
    // the published proposal, never an in-flight revision or the acceptance record.
    internal static ProgressivePlanningProgress RetirePublishedDrafts(ProgressivePlanningProgress progress)
    {
        if (progress.LastPublishedSessionId is null || progress.PendingStoryKey is not null ||
            progress.RefinementSessionId != progress.LastPublishedSessionId ||
            string.IsNullOrWhiteSpace(progress.ScheduledArtifactDigest)) return progress;
        bool Published(string key) => progress.DetailedStoryKeys.Contains(key, StringComparer.Ordinal) &&
            progress.AcceptedBases.ContainsKey(key);
        if (progress.DraftStoryKey is { } story && Published(story))
            progress = progress with { DraftStoryKey = null, DraftSessionId = null, DraftBasis = null, DraftDirection = null,
                PreviousReview = null };
        if (progress.AdditionalDrafts.Keys.Any(Published))
            progress = progress with { AdditionalDrafts = progress.AdditionalDrafts.Where(x => !Published(x.Key))
                .ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal) };
        return progress;
    }

    private sealed record ProgressiveScopePlan(IReadOnlyList<GameProposedWorkItemV1> DeliveryItems,
        IReadOnlyList<string> FeasibilityFindings, IReadOnlyList<string> TechnicalConstraints, IReadOnlyList<string> OpenFeasibilityDecisions)
    {
        // Match the Technical Director's frozen PlanningOutput, including its empty
        // progressive-outline pin ledger. Omitting this field changes an unchanged scope's hash.
        public IReadOnlyList<object> DependencyPins { get; init; } = [];
    }
    internal sealed record ProgressiveAdvance(ProgressivePlanningProgress Progress, AgentCoordinationSession? Session = null,
        string? Waiting = null, string? Blocker = null, bool Complete = false)
    {
        // The attempt failed for a reason that may clear by itself; the runtime retries it within a budget.
        public string? Retry { get; init; }
        public IReadOnlyList<string>? ReviewedAuthorityQuestions { get; init; }
        // The next move is the Producer's own, so no collaborator's completion will wake this commitment.
        public bool OwnNextStep { get; init; }
        public PersonalTodoDependency? Dependency { get; init; }
    }
    private static readonly JsonSerializerOptions ProgressiveJson = new(JsonSerializerDefaults.Web);

    internal static ProgressiveEvidence? ReadProgressiveEvidence(AgentCoordinationArtifact artifact)
    {
        if (!artifact.Payload.TryGetProperty("progressivePlanning", out var evidence)) return null;
        if (!evidence.TryGetProperty("taskConstraints", out var rules) || rules.ValueKind != JsonValueKind.Object ||
            !rules.TryGetProperty("byTask", out var byTask) || byTask.ValueKind != JsonValueKind.Object)
            return evidence.Deserialize<ProgressiveEvidence>(ProgressiveJson);
        var catalog = rules.GetProperty("catalog").Deserialize<string[]>(ProgressiveJson)!;
        var expanded = byTask.EnumerateObject().ToDictionary(pair => pair.Name, pair => pair.Value.EnumerateArray().Select(entry =>
            entry.TryGetInt32(out int i) && i >= 0 && i < catalog.Length ? catalog[i] :
                throw new JsonException("A task constraint index falls outside the proposal's rule catalog.")).ToArray());
        var canonical = JsonNode.Parse(evidence.GetRawText())!.AsObject();
        canonical.Remove("taskConstraints");
        return canonical.Deserialize<ProgressiveEvidence>(ProgressiveJson)! with { TaskConstraints = expanded };
    }

    internal static AgentCoordinationArtifactSubmission ProgressiveRequestArtifact(GameProductionPlanningCycleV1 cycle,
        IReadOnlyList<ArtifactPackageMemberDigest> members, ProgressiveRequest request, string? boardTitle = null, CollaborationDocumentReference? review = null)
    {
        var artifact = PlanningArtifact(cycle, members);
        var payload = JsonNode.Parse(artifact.Payload.GetRawText())!.AsObject();
        payload["progressivePlanning"] = JsonSerializer.SerializeToNode(request, ProgressiveJson);
        if (review is not null)
        {
            // The approved sources stay referenced; the review is added so the platform shares it with Victor too.
            // Victor finds the review through its own field, never by guessing which reference it is.
            if (payload["documentReferences"] is not JsonArray references) payload["documentReferences"] = references = [];
            references.Add(JsonSerializer.SerializeToNode(review, ProgressiveJson));
            payload[StoryReviewField] = JsonSerializer.SerializeToNode(review, ProgressiveJson);
        }
        if (request.Phase == "Story") payload["refinementContract"] = OwnershipContractRevision;
        if (request.Phase == "Story" && boardTitle is not null)
            payload["boardIncrement"] = JsonSerializer.SerializeToNode(new WorkPlanningIncrement(request.StoryKey!, boardTitle, request.Provisional), ProgressiveJson);
        return artifact with { Payload = JsonSerializer.SerializeToElement(payload) };
    }

    internal static bool IsScopeContainer(GameProposedWorkItemV1 item) => item.WorkItemTypeKey is
        VideoGameWorkItemTypeKeys.Milestone or VideoGameWorkItemTypeKeys.Feature or VideoGameWorkItemTypeKeys.Content;

    private static Guid? RetainedReviewSession(ProgressivePlanningProgress progress, string direction) =>
        progress.PendingStoryKey is null && progress.DraftSessionId is Guid draft &&
        progress.FailedStorySessionId is Guid failed && failed != draft &&
        progress.RefinementSessionId == progress.LastPublishedSessionId && progress.DraftDirection == direction &&
        progress.DraftStoryKey is string story && progress.DraftBasis is { } basis &&
        progress.AcceptedBases.GetValueOrDefault(story) == basis ? draft : null;

    internal static string ProgressiveScopeKey(GameProductionPlanningCycleV1 cycle, string directionsDigest) =>
        "technical-progressive:" + Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {
            cycle.WorkstreamId, cycle.TeamId, cycle.BoardId, cycle.ProfileDigest, cycle.ApprovedPackageId,
            cycle.ApprovedPackageVersion, cycle.ApprovedPackageDigest, cycle.PlanningFingerprint, directionsDigest })));

    internal static void ValidateProgressiveProposal(GameTechnicalDeliveryProposalV1 outline, ProgressiveEvidence original,
        GameTechnicalDeliveryProposalV1 proposal, ProgressiveEvidence current, IReadOnlyList<string> priorStories, string? requestedStory)
    {
        if (original.Phase != "Outline" || original.DetailedStoryKeys.Count != 0 || original.OutlineDigest.Length != 64 ||
            outline.DeliveryItems.Any(x => !IsScopeContainer(x)) ||
            original.ScopeKey != (original.Adaptive ? "adaptive:" : "") + ProgressiveScopeKey(outline.Cycle, original.DirectionsDigest))
            throw new InvalidOperationException("Progressive planning requires an exact accepted full-scope outline, without executable leaves.");
        var canonical = new { Plan = new ProgressiveScopePlan(outline.DeliveryItems, outline.FeasibilityFindings,
            outline.TechnicalConstraints, outline.OpenFeasibilityDecisions), Coverage = original.ScopeCoverage };
        if (Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(canonical))) != original.OutlineDigest)
            throw new InvalidOperationException("The delivered outline does not match its retained scope digest.");
        if (proposal.Cycle.PlanningFingerprint != outline.Cycle.PlanningFingerprint || proposal.Cycle.ApprovedPackageDigest != outline.Cycle.ApprovedPackageDigest ||
            current.Adaptive != original.Adaptive || current.ScopeKey != original.ScopeKey || current.OutlineDigest != original.OutlineDigest || current.DirectionsDigest != original.DirectionsDigest)
            throw new InvalidOperationException("The increment belongs to different accepted inputs or scope.");
        if (original.Adaptive && JsonSerializer.Serialize(original.ScopeCoverage) != JsonSerializer.Serialize(current.ScopeCoverage))
            throw new InvalidOperationException("The refinement changed the approved scope ownership mapping.");
        var containers = proposal.DeliveryItems.Where(IsScopeContainer).ToArray();
        if (JsonSerializer.Serialize(original.Adaptive ? containers.Where(x => x.WorkItemTypeKey == VideoGameWorkItemTypeKeys.Milestone).ToArray() : containers) != JsonSerializer.Serialize(outline.DeliveryItems))
            throw new InvalidOperationException("An increment cannot rename, remove or rewrite the accepted full-scope outline.");
        if (original.Adaptive && containers.Any(x => x.WorkItemTypeKey != VideoGameWorkItemTypeKeys.Milestone &&
            !outline.DeliveryItems.Any(e => e.ProposalKey == x.ParentProposalKey)))
            throw new InvalidOperationException("An approaching Story must belong to its approved Epic.");
        var expected = priorStories.Concat(requestedStory is null ? [] : new[] { requestedStory }).ToHashSet();
        if (current.DetailedStoryKeys.Count != expected.Count || !current.DetailedStoryKeys.ToHashSet().SetEquals(expected))
            throw new InvalidOperationException("The increment lost prior detail or introduced unrequested future Stories.");
        var leaves = proposal.DeliveryItems.Where(x => !IsScopeContainer(x)).ToArray();
        if (leaves.Select(x => x.ProposalKey).Distinct().Count() != leaves.Length || leaves.Any(x => x.ParentProposalKey is null || !expected.Contains(x.ParentProposalKey)))
            throw new InvalidOperationException("Only validated detailed Stories may publish executable tasks.");
        if (!expected.IsSubsetOf(containers.Select(x => x.ProposalKey).ToHashSet()))
            throw new InvalidOperationException("A selected Story has no definition.");
        foreach (var leaf in leaves)
        {
            try { TicketVerification.FromProposal(leaf); }
            catch (InvalidOperationException invalid)
            {
                throw new InvalidOperationException($"{leaf.ProposalKey}: {invalid.Message}", invalid);
            }
        }
        foreach (var story in containers.Where(x => expected.Contains(x.ProposalKey)))
        {
            var tasks = leaves.Where(x => x.ParentProposalKey == story.ProposalKey).ToArray();
            if (tasks.Length == 0 || story.AcceptanceCriteria.Any(criterion => !tasks.Any(task => task.AcceptanceCriteria.Contains(criterion, StringComparer.Ordinal))))
                throw new InvalidOperationException("Every detailed Story must retain its original acceptance criteria in execution/QA work.");
        }
        var known = leaves.Select(x => x.ProposalKey).ToHashSet();
        if (leaves.Any(x => x.DependencyProposalKeys.Any(key => !known.Contains(key))))
            throw new InvalidOperationException("An increment depends on unplanned future executable work.");
        var consumers = leaves.SelectMany(t => t.DependencyProposalKeys.Select(input => (input, t.ProposalKey)))
            .ToLookup(edge => edge.input, edge => edge.ProposalKey);
        var remaining = leaves.ToDictionary(t => t.ProposalKey, t => t.DependencyProposalKeys.Count);
        var ready = new Queue<string>(remaining.Where(pair => pair.Value == 0).Select(pair => pair.Key));
        while (ready.TryDequeue(out var input))
            foreach (var consumer in consumers[input])
                if (--remaining[consumer] == 0) ready.Enqueue(consumer);
        if (remaining.Values.Any(count => count != 0))
            throw new InvalidOperationException("The proposed execution dependencies contain a cycle. Check which output each ticket consumes.");
    }

    internal static string? NextProgressiveStory(IReadOnlyList<GameProposedWorkItemV1> outline,
        IReadOnlySet<string> detailed, IReadOnlySet<string> completed)
    {
        var byKey = outline.ToDictionary(x => x.ProposalKey);
        bool Satisfied(string key) => completed.Contains(key) || byKey.TryGetValue(key, out var item) &&
            item.WorkItemTypeKey == VideoGameWorkItemTypeKeys.Milestone && outline.Where(x => x.ParentProposalKey == key).Any() &&
            outline.Where(x => x.ParentProposalKey == key).All(x => completed.Contains(x.ProposalKey));
        return outline.FirstOrDefault(x => x.WorkItemTypeKey != VideoGameWorkItemTypeKeys.Milestone && !detailed.Contains(x.ProposalKey) &&
            x.DependencyProposalKeys.All(Satisfied) && x.ParentProposalKey is { } parent && byKey[parent].DependencyProposalKeys.All(Satisfied))?.ProposalKey;
    }

    internal static IReadOnlyList<Guid> DetailedIncrementEpicIds(IReadOnlyList<WorkItem> items) => items.Where(epic =>
        epic.Kind == "Epic" && epic.ExecutionMode == WorkItemExecutionModes.Container && epic.Status is not ("Done" or "Completed" or "Cancelled") &&
        items.Any(story => story.ParentItemId == epic.Id && story.Kind == "Story") &&
        items.Where(story => story.ParentItemId == epic.Id).All(story => story.Kind == "Story" &&
            items.Any(task => task.ParentItemId == story.Id && task.ExecutionMode == WorkItemExecutionModes.Executable && task.Status != "Cancelled")))
        .Select(epic => epic.Id).ToArray();

    internal static bool HasAcceptedProgressiveIncrements(IReadOnlyList<GameProposedWorkItemV1> outline,
        IReadOnlyList<string> detailed, IReadOnlyList<WorkItem> items, IReadOnlyList<WorkDeliveryPlanResponse> plans, bool adaptive = false)
    {
        if (adaptive)
        {
            var stories = ProgressivePublishedItems(items, detailed.ToHashSet());
            var acceptedStories = AcceptedIncrements(plans).SelectMany(p => StoryScopeIds(p.Scope)).ToHashSet();
            return detailed.All(key => stories.TryGetValue(key, out var story) && story.Kind == "Story" && acceptedStories.Contains(story.Id));
        }
        var accepted = AcceptedIncrements(plans).SelectMany(p => p.Scope.EpicItemIds).ToHashSet();
        var publishedItems = ProgressivePublishedItems(items, outline.Select(item => item.ProposalKey).ToHashSet(StringComparer.Ordinal));
        return detailed.All(key => outline.SingleOrDefault(story => story.ProposalKey == key)?.ParentProposalKey is { } epic &&
            publishedItems.TryGetValue(epic, out var published) && accepted.Contains(published.Id));
    }

    internal static IEnumerable<Guid> StoryScopeIds(WorkDeliveryPlanResponse plan) =>
        (plan.Scopes ?? []).Where(s => s.Scope == WorkExecutionScopes.Story && s.ItemId.HasValue).Select(s => s.ItemId!.Value);

    // An in-flight release is not acceptance. It only permits a disjoint successor
    // whose own dependency closure does not consume any pending result.
    private static bool IndependentDuringValidation(string key, IReadOnlyList<GameProposedWorkItemV1> outline,
        IReadOnlyList<string> detailed, IReadOnlyList<WorkItem> items, IReadOnlyList<WorkDeliveryPlanResponse> plans,
        Guid boardId, bool adaptive)
    {
        var pending = plans.Where(p => p.Status is not ("Completed" or "Cancelled")).ToArray();
        if (pending.Length == 0 || pending.Any(p => !HierarchicalProjectDelivery.IsValidatingRelease(p, boardId)))
            return false;
        var published = ProgressivePublishedItems(items, outline.Select(t => t.ProposalKey).ToHashSet());
        var byKey = outline.ToDictionary(x => x.ProposalKey);
        var held = new HashSet<string>();
        foreach (var prior in detailed)
        {
            if (!byKey.TryGetValue(prior, out var story) || story.ParentProposalKey is not { } parent ||
                !published.TryGetValue(parent, out var epic) || !published.TryGetValue(prior, out var container)) return false;
            var covered = plans.Where(p => p.EpicItemIds.Contains(epic.Id) &&
                (!adaptive || StoryScopeIds(p).Contains(container.Id))).ToArray();
            if (AcceptedIncrements(plans).Any(p => covered.Contains(p.Scope))) continue;
            if (!covered.Any(pending.Contains)) return false;
            held.Add(prior);
            held.Add(parent);
            foreach (var task in outline.Where(t => t.ParentProposalKey == prior))
            {
                if (!published.TryGetValue(task.ProposalKey, out var completed) ||
                    completed.Status is not ("Done" or "Completed")) return false;
                held.Add(task.ProposalKey);
            }
        }
        if (held.Count == 0) return false;
        var seen = new HashSet<string>();
        var queue = new Queue<string>(outline.Where(t => t.ParentProposalKey == key).Select(t => t.ProposalKey).Prepend(key));
        while (queue.TryDequeue(out var candidate))
        {
            if (!seen.Add(candidate)) continue;
            if (held.Contains(candidate) || !byKey.TryGetValue(candidate, out var item)) return false;
            if (item.ParentProposalKey != null) queue.Enqueue(item.ParentProposalKey);
            foreach (var dependency in item.DependencyProposalKeys) queue.Enqueue(dependency);
        }
        return true;
    }

    internal static IReadOnlyList<GameProposedWorkItemV1> SuccessorCandidates(IReadOnlyList<GameProposedWorkItemV1> items, IReadOnlySet<string> assumed)
    {
        var epics = items.Where(x => x.WorkItemTypeKey == VideoGameWorkItemTypeKeys.Milestone).ToArray();
        var done = assumed.ToHashSet();
        foreach (var epic in epics)
        {
            var children = items.Where(x => x.ParentProposalKey == epic.ProposalKey && IsScopeContainer(x)).ToArray();
            if (children.Length > 0 && children.All(s => assumed.Contains(s.ProposalKey))) done.Add(epic.ProposalKey);
        }
        var choices = new List<GameProposedWorkItemV1>();
        foreach (var epic in epics.Where(e => !done.Contains(e.ProposalKey) && e.DependencyProposalKeys.All(done.Contains)))
        {
            var children = items.Where(x => x.ParentProposalKey == epic.ProposalKey && IsScopeContainer(x)).ToArray();
            if (children.Length == 0) choices.Add(epic with { ProposalKey = epic.ProposalKey + ".story-1", ParentProposalKey = epic.ProposalKey });
            else choices.AddRange(children.Where(x => !done.Contains(x.ProposalKey) && x.DependencyProposalKeys.All(done.Contains)));
        }
        return choices;
    }

    internal static async Task<ProgressiveAdvance> AdvanceProgressivePlanningAsync(Guid boardId, AgentTeamContext roster,
        GameProductionPlanningCycleV1 cycle, IReadOnlyList<ArtifactPackageMemberDigest> members, AgentTeammate technicalDirector,
        AgentCoordinationSession outlineSession, AgentCoordinationArtifact outlineArtifact, GameTechnicalDeliveryProposalV1 outline,
        ProgressivePlanningProgress? progress, AgentRuntimeContext context, CancellationToken token,
        Func<ProgressivePlanningProgress, IReadOnlyList<GameProposedWorkItemV1>, WorkBoardDetail, IReadOnlyList<WorkDeliveryPlanResponse>,
            IReadOnlyList<WorkSprint>, StoryReviewDraft?, Task<ReviewEffects>>? review = null, OwnershipReview? ownership = null)
    {
        var evidence = ReadProgressiveEvidence(outlineArtifact)!;
        var directionReview = evidence.Phase == "Direction" ? evidence : null;
        if (directionReview is not null) evidence = evidence with { Phase = "Outline", DetailedStoryKeys = [] };
        progress ??= new(evidence.ScopeKey, evidence.OutlineDigest, evidence.DirectionsDigest, []);
        progress = progress with { ReviewPolicy = OwnershipContractRevision };
        try
        {
            ValidateProgressiveProposal(outline, evidence, outline, evidence, [], null);
            if (directionReview is not null && (directionReview.ReviewedDirectionsDigest?.Length != 64 ||
                directionReview.ReviewedAuthorityQuestions is null || directionReview.ReviewedAuthorityQuestions.Any(x =>
                    !outline.OpenFeasibilityDecisions.Contains(x, StringComparer.Ordinal))))
                throw new InvalidOperationException("Direction review has no exact question and direction binding.");
            IReadOnlyList<string>? reviewedQuestions = evidence.ReviewedAuthorityQuestions;
            var needsAuthorityReconciliation = directionReview is not null &&
                progress.ReviewedDirectionsDigest != directionReview.ReviewedDirectionsDigest;
            if (progress.ScopeKey != evidence.ScopeKey || progress.OutlineDigest != evidence.OutlineDigest)
            {
                if (progress.RefinementSessionId is not { } retainedSessionId || evidence.DirectionsDigest == progress.DirectionsDigest)
                    throw new InvalidOperationException("Progressive state refers to different approved scope; reconcile the amendment before proceeding.");
                var retained = await context.Platform.Communication.ReadCoordinationAsync(retainedSessionId, token);
                if (retained.Status != "Completed" || retained.Target.OrganizationUserId != outlineSession.Target.OrganizationUserId ||
                    retained.Initiator.OrganizationUserId != outlineSession.Initiator.OrganizationUserId || retained.BoardSource?.BoardId != boardId)
                    throw new InvalidOperationException("Direction reconciliation requires the completed refinement from the same board and planning authorities.");
                var artifact = retained.Turns.LastOrDefault(x => x.SpeakerOrganizationUserId == retained.Target.OrganizationUserId &&
                    x.Artifact?.Type == "video-game.production.technical-delivery-proposal.v1")?.Artifact
                    ?? throw new InvalidOperationException("The retained refinement has no authoritative proposal.");
                var detail = artifact.Payload.Deserialize<GameTechnicalDeliveryProposalV1>()!;
                var priorEvidence = ReadProgressiveEvidence(artifact) ?? throw new InvalidOperationException("The retained refinement has no scope binding.");
                var original = RetainScopeAfterPlanningDirection(outline, evidence, detail, priorEvidence, progress);
                needsAuthorityReconciliation = progress.ReviewedDirectionsDigest != evidence.DirectionsDigest;
                reviewedQuestions = outline.OpenFeasibilityDecisions;
                outline = original;
                evidence = priorEvidence with { Phase = "Outline", DetailedStoryKeys = [] };
            }
            progress = RetirePublishedDrafts(progress);
            AgentCoordinationSession? currentSession = null;
            AgentCoordinationArtifact? currentArtifact = null;
            GameTechnicalDeliveryProposalV1 current = outline;
            var detachedRequest = evidence.Adaptive && progress.StoryRetries == 0 && progress.PendingStoryKey is null &&
                progress.FailedStorySessionId is null && progress.DraftSessionId is null &&
                progress.RefinementSessionId == progress.LastPublishedSessionId &&
                progress.AcceptedBases.Keys.Any(key => !progress.DetailedStoryKeys.Contains(key) && !progress.AdditionalDrafts.ContainsKey(key));
            // Older Producers retained a validated return for review but also kept the failure that
            // preceded it. Re-read the later, exactly bound draft through normal admission.
            if (RetainedReviewSession(progress, directionReview?.ReviewedDirectionsDigest ?? evidence.DirectionsDigest) is Guid reviewedDraft)
                progress = progress with { RefinementSessionId = reviewedDraft, PendingStoryKey = progress.DraftStoryKey };
            else if (detachedRequest || progress.StoryRetries > 0 && (progress.PendingStoryKey is null ||
                progress.StoryRetries > 5 && progress.FailedStorySessionId is Guid failed && failed == progress.RefinementSessionId))
            {
                var recovery = await RecoverStoryRequestAsync(boardId, cycle, members, outlineSession, evidence, outline, progress,
                    directionReview?.ReviewedDirectionsDigest ?? evidence.DirectionsDigest, ownership, context, token, detachedRequest);
                if (recovery.Waiting is not null || recovery.Blocker is not null) return recovery;
                progress = recovery.Progress;
            }
            if (progress.PendingStoryKey is { } heldStory && ownership is not null &&
                (OwnershipHolds(outline.DeliveryItems, ownership).Contains(heldStory) ||
                 outline.DeliveryItems.Any(e => heldStory.StartsWith(e.ProposalKey + ".story-", StringComparison.Ordinal) && OwnershipHolds(outline.DeliveryItems, ownership).Contains(e.ProposalKey))))
            {
                // Retain affected draft work without admission; independent scope may advance.
                progress = progress with { DraftSessionId = progress.RefinementSessionId, DraftStoryKey = heldStory,
                    RefinementSessionId = progress.LastPublishedSessionId, PendingStoryKey = null, AdmissionReviewBasis = null };
            }
            if (progress.RefinementSessionId is { } sessionId)
            {
                currentSession = await context.Platform.Communication.ReadCoordinationAsync(sessionId, token);
                if (currentSession.Target.OrganizationUserId != outlineSession.Target.OrganizationUserId ||
                    currentSession.Initiator.OrganizationUserId != outlineSession.Initiator.OrganizationUserId || currentSession.BoardSource?.BoardId != boardId)
                    throw new InvalidOperationException("The refinement session no longer belongs to this board and planning authority.");
                if (currentSession.Status == "Cancelled")
                    return new(progress, Blocker: PlanningRecoveryMarker + ": The current increment's refinement was cancelled. Preserve the published outline and address the specialist diagnostic before retrying: " + currentSession.FinalSummary);
                // A ticket revision confirms what to change, not which Epic should start
                // the sprint. Reassess inherited selections before waiting or admission.
                if (evidence.Adaptive && review != null && progress.DetailedStoryKeys.Count == 0 && progress.LastPublishedSessionId is null &&
                    progress.PendingStoryKey is string secondary && progress.AcceptedBases.TryGetValue(secondary, out var secondaryBasis) &&
                    OwnershipCandidates(SuccessorCandidates(outline.DeliveryItems, progress.DetailedStoryKeys.ToHashSet()),
                        outline.DeliveryItems, ownership).FirstOrDefault() is { } first && first.ProposalKey != secondary)
                {
                    var currentDirection = directionReview?.ReviewedDirectionsDigest ?? evidence.DirectionsDigest;
                    if (progress.ReviewedKickoffSelection != new KickoffSelection(first.ProposalKey, secondary, currentDirection))
                    {
                        var retainedDrafts = new Dictionary<string, ProvisionalStory>(progress.AdditionalDrafts);
                        if (currentSession.Status is "Active" or "Summarizing" or "Completed")
                            retainedDrafts[secondary] = new(sessionId, secondaryBasis, currentDirection, outline.ProposalDigest);
                        return new(progress with { AdditionalDrafts = retainedDrafts, PendingStoryKey = null, RefinementSessionId = null,
                            StoryRetries = 0, StoryRetryReason = null, FailedStorySessionId = null, AdmissionReviewBasis = null },
                            Waiting: "Reassess the first eligible Epic and its staffing. Secondary refinement is retained.") { OwnNextStep = true };
                    }
                }
                if (currentSession.Status is "Failed" or "Blocked")
                    // The Technical Director's attempt failed. Set it aside and ask again on the retry;
                    // the published outline and accepted Stories are untouched.
                    return RetryStory(progress, CollaboratorDiagnostic(currentSession), "The Technical Director could not refine the selected Story: ");
                if (currentSession.Status != "Completed") return new(progress, Waiting: "The complete scope outline is published. The Technical Director is refining only the next increment.");
                // Acceptance may arrive while the provisional request is in flight. A late
                // deferral is advice even after that session has become the pending one.
                if (progress.PendingStoryKey is { } promotedStory && progress.AcceptedBases.TryGetValue(promotedStory, out var binding) &&
                    BoundDeferral(currentSession, cycle, promotedStory, binding) is { } late)
                {
                    var acceptedBases = new Dictionary<string, string>(progress.AcceptedBases);
                    acceptedBases.Remove(promotedStory);
                    var remaining = new Dictionary<string, ProvisionalStory>(progress.AdditionalDrafts);
                    remaining.Remove(promotedStory);
                    var notes = new Dictionary<string, TechnicalPlanningAdvice>(progress.TechnicalAdvice ?? new Dictionary<string, TechnicalPlanningAdvice>())
                        { [promotedStory] = late };
                    return new(progress with { RefinementSessionId = progress.LastPublishedSessionId, PendingStoryKey = null,
                        AcceptedBases = acceptedBases, AdditionalDrafts = remaining, TechnicalAdvice = notes, AdmissionReviewBasis = null },
                        Waiting: late.Rationale + " " + late.RevisitWhen) { OwnNextStep = true };
                }
                currentArtifact = currentSession.Turns.LastOrDefault(x => x.SpeakerOrganizationUserId == currentSession.Target.OrganizationUserId &&
                    x.Artifact?.Type == "video-game.production.technical-delivery-proposal.v1")?.Artifact
                    ?? throw new InvalidOperationException("The completed refinement has no authoritative technical proposal.");
                current = currentArtifact.Payload.Deserialize<GameTechnicalDeliveryProposalV1>()!;
                var currentEvidence = ReadProgressiveEvidence(currentArtifact) ?? throw new InvalidOperationException("The refinement omitted progressive scope evidence.");
                try { ValidateProgressiveProposal(outline, evidence, current, currentEvidence, progress.DetailedStoryKeys, progress.PendingStoryKey); }
                catch (InvalidOperationException invalid) when (progress.PendingStoryKey is not null)
                {
                    // A returned Story that fails validation is unusable work, not a broken plan. Ask for it
                    // again with the reason. A failure on already admitted work still reports a defect below.
                    return RetryStory(progress, invalid.Message, "The returned Story did not pass validation: ");
                }
                if (!evidence.Adaptive && progress.PendingStoryKey is string proposed && progress.DetailedStoryKeys.Count > 0)
                {
                    var latest = await context.Platform.Work.ReadBoardAsync(boardId, token);
                    var history = await ReadProjectDeliveryHistoryAsync(cycle.WorkstreamId, context, token);
                    if (!HasAcceptedProgressiveIncrements(current.DeliveryItems, progress.DetailedStoryKeys, latest.Items, history) &&
                        !IndependentDuringValidation(proposed, current.DeliveryItems, progress.DetailedStoryKeys, latest.Items, history, boardId, false))
                        return new(progress, Waiting: "The current increment still requires acceptance before this Story can proceed.");
                }
                if (evidence.Adaptive && progress.PendingStoryKey is string pending && review != null)
                {
                    var prior = progress.DetailedStoryKeys.ToHashSet();
                    var priorPlan = current.DeliveryItems.Where(i => IsScopeContainer(i) || i.ParentProposalKey != pending).ToArray();
                    var existingStories = priorPlan.Where(i => prior.Contains(i.ProposalKey)).Select(i => i.ParentProposalKey).ToHashSet();
                    var eligible = OwnershipCandidates(SuccessorCandidates(priorPlan.Where(i => i.WorkItemTypeKey == VideoGameWorkItemTypeKeys.Milestone ||
                        existingStories.Contains(i.ParentProposalKey)).ToArray(), prior), current.DeliveryItems, ownership);
                    var liveBoard = await context.Platform.Work.ReadBoardAsync(boardId, token);
                    var livePlans = await context.Platform.Work.ReadDeliveryPlansAsync(new(cycle.WorkstreamId), token);
                    var liveSprints = await context.Platform.Work.ListSprintsAsync(boardId, token);
                    var returnedDraft = StoryReviewDraft.FromProposal(pending, currentSession.Id, currentArtifact.Digest, current);
                    if (currentSession.Turns.FirstOrDefault(t => t.Ordinal == 0 && t.SpeakerOrganizationUserId == currentSession.Initiator.OrganizationUserId)?.Artifact is { } input &&
                        input.Payload.TryGetProperty("progressivePlanning", out var planningRequest))
                        returnedDraft = returnedDraft with { RevisionRequest = planningRequest.Deserialize<ProgressiveRequest>(ProgressiveJson) };
                    var decision = await review(progress, eligible, liveBoard, livePlans, liveSprints, returnedDraft);
                    if (decision.Disposition == "wait") return new(progress, Waiting: decision.Guidance) { Dependency = decision.Dependency };
                    if (prior.Count > 0 && !HasAcceptedProgressiveIncrements(priorPlan, prior.ToArray(), liveBoard.Items, livePlans, true) &&
                        !IndependentDuringValidation(pending, current.DeliveryItems, prior.ToArray(), liveBoard.Items, livePlans, boardId, true))
                        return new(progress, Waiting: "The provisional Story still needs its prerequisite acceptance.");
                    if (decision.Story == pending && !decision.KeepDraft)
                    {
                        if (RecordReturn(ref progress, returnedDraft, decision) is { } stop) return stop;
                        var revisionBasis = ProducerPolicyFingerprint.Digest(JsonSerializer.Serialize(new {
                            previous = currentSession.Id, currentArtifact.Digest, review = decision.Basis }));
                        var bases = new Dictionary<string,string>(progress.AcceptedBases) { [pending] = revisionBasis };
                        var revision = await OpenStoryRequestAsync(pending, revisionBasis, returnedDraft.Story.Title,
                            currentSession.Id, decision.Guidance, current.ProposalDigest, bases, decision.TicketCorrections, currentArtifact.Digest, decision.RetiredTickets);
                        return new(progress with { RefinementSessionId = revision.Id, PendingStoryKey = pending,
                            AcceptedBases = bases, AdmissionReviewBasis = decision.Basis,
                            DraftSessionId = null, DraftStoryKey = null, DraftBasis = null, DraftDirection = null },
                            Waiting: "The Technical Director has the Producer's revision request for the same Story.");
                    }
                    if (decision.Story != pending)
                        return new(progress with { RefinementSessionId = progress.LastPublishedSessionId, PendingStoryKey = null,
                            DraftSessionId = currentSession.Id, DraftStoryKey = pending, DraftBasis = progress.AcceptedBases.GetValueOrDefault(pending),
                            DraftDirection = directionReview?.ReviewedDirectionsDigest ?? evidence.DirectionsDigest,
                            StoryRetries = 0, FailedStorySessionId = null, StoryRetryReason = null },
                            Waiting: "The Producer selected different work. The provisional refinement is retained outside the board.") { OwnNextStep = true };
                }
                // Reading the last published proposal cannot resolve a failure in a later request.
                if (progress.PendingStoryKey is not null || sessionId != progress.LastPublishedSessionId)
                    progress = progress with { StoryRetries = 0, StoryRetryReason = null, FailedStorySessionId = null };
                progress = progress with { DetailedStoryKeys = currentEvidence.DetailedStoryKeys, PendingStoryKey = null, AdmissionReviewBasis = null,
                    StoryReturns = progress.StoryReturns.Where(r => !currentEvidence.DetailedStoryKeys.Contains(r.Story)).ToArray() };
                if (progress.ScheduledArtifactDigest != currentArtifact.Digest || needsAuthorityReconciliation)
                    return new(progress, currentSession) { ReviewedAuthorityQuestions = reviewedQuestions };
            }
            else
            {
                var designer = new GameDesignerBacklogProposalV1(cycle, [], ["Preserve every approved scope requirement and non-goal."], [], outline.ProposalDigest);
                await PublishCanonicalBacklogAsync(boardId, roster, cycle, members, outlineSession, outlineArtifact,
                    designer, outlineSession, outlineArtifact, outline, context, token, ownership: ownership);
            }
            var board = await context.Platform.Work.ReadBoardAsync(boardId, token);
            var published = ProgressivePublishedItems(board.Items, current.DeliveryItems.Select(x => x.ProposalKey).ToHashSet(StringComparer.Ordinal));
            var leaves = current.DeliveryItems.Where(x => !IsScopeContainer(x)).ToArray();
            // A prerequisite sprint can finish while this Story still has unscheduled work.
            // Reconcile that same immutable proposal; aggregate acceptance only gates the NEXT Story.
            var plans = await ReadProjectDeliveryHistoryAsync(cycle.WorkstreamId, context, token);
            var sprints = evidence.Adaptive || progress.ScheduledSprintSequence.HasValue ? await context.Platform.Work.ListSprintsAsync(boardId, token) : [];
            var detailed = progress.DetailedStoryKeys.ToHashSet();
            var candidates = evidence.Adaptive ? OwnershipCandidates(SuccessorCandidates(current.DeliveryItems, detailed), current.DeliveryItems, ownership) : [];
            // Every remaining candidate is held by an open planning responsibility and no sprint has finished.
            // There is nothing to select or report, so asking for a selection can only be rejected. Wait on the
            // reconciliation that already owns the hold; it is re-read on the next pass.
            var nothingSelectable = candidates.Count == 0 && ownership?.Gaps.Any(g => g.HoldsScope) == true && !sprints.Any(x => x.Status == "Completed");
            if (evidence.Adaptive && nothingSelectable)
                return new(progress, Waiting: "All eligible work is held by a conflict between binding requirements that awaits management direction: " +
                    string.Join("; ", ownership!.Gaps.Where(g => g.HoldsScope).Select(g => g.BriefTitle ?? g.Statement).Distinct().Take(3)) +
                    ". The returned draft is retained.");
            var direction = directionReview?.ReviewedDirectionsDigest ?? evidence.DirectionsDigest;
            if (evidence.Adaptive)
                progress = await ReadTechnicalAdviceAsync(progress, cycle, outlineSession, direction, candidates, context, token);
            var assessment = evidence.Adaptive && review != null ? await review(progress, candidates, board, plans, sprints, null) : null;
            if (assessment?.RevisitWhen is { } revisit)
                progress = progress with { PreviousReview = new(assessment.Story, assessment.DraftAhead, assessment.AdditionalDrafts.Count,
                    ScopeHint(assessment.Guidance), ScopeHint(revisit)) };
            if (progress.ScheduledSprintSequence.HasValue)
            {
                if (!sprints.Any(x => x.Status == "Active") &&
                    sprints.Any(x => x.Status == "Completed" && (x.Sequence ?? 0) >= (progress.ScheduledSprintSequence ?? 1)) &&
                    leaves.Any(x => published.TryGetValue(x.ProposalKey, out var pending) && IsSprintCandidate(pending, sprints)))
                    return new(progress, currentSession) { ReviewedAuthorityQuestions = reviewedQuestions };
            }
            var tasksDone = leaves.All(x => published.TryGetValue(x.ProposalKey, out var item) && item.Status is "Done" or "Completed");
            var accepted = tasksDone && (leaves.Length == 0 || HasAcceptedProgressiveIncrements(current.DeliveryItems, progress.DetailedStoryKeys, board.Items,
                plans, evidence.Adaptive));
            bool Independent(string story) => tasksDone && IndependentDuringValidation(story, current.DeliveryItems,
                progress.DetailedStoryKeys, board.Items, plans, boardId, evidence.Adaptive);
            var eligibleOutline = accepted || evidence.Adaptive ? outline.DeliveryItems :
                outline.DeliveryItems.Where(t => t.WorkItemTypeKey == VideoGameWorkItemTypeKeys.Milestone ||
                    detailed.Contains(t.ProposalKey) || Independent(t.ProposalKey)).ToArray();
            if (!accepted && !evidence.Adaptive && !eligibleOutline.Any(t =>
                t.WorkItemTypeKey != VideoGameWorkItemTypeKeys.Milestone && !detailed.Contains(t.ProposalKey)))
                return new(progress, Waiting: "The increment awaits execution and independent aggregate acceptance.");
            if (assessment?.Dependency is not null) return new(progress, Waiting: assessment.Guidance) { Dependency = assessment.Dependency };
            if (!accepted && assessment?.DraftAhead == false) return new(progress, Waiting: "The Producer deferred speculative planning until the current uncertainty is resolved.");
            if (assessment?.Disposition is "refine" or "wait")
                return new(progress, Waiting: assessment.Guidance);
            var next = evidence.Adaptive ? assessment is null ? candidates.FirstOrDefault()?.ProposalKey : assessment.Story : NextProgressiveStory(eligibleOutline, detailed, detailed);
            if (next is null)
            {
                if (!accepted) return new(progress, Waiting: "The final planned increment awaits independent acceptance.");
                if (!evidence.Adaptive && detailed.Count != outline.DeliveryItems.Count(x => x.WorkItemTypeKey != VideoGameWorkItemTypeKeys.Milestone))
                    throw new InvalidOperationException("The remaining approved Stories have unresolved dependencies.");
                if (ownership?.Gaps.Count > 0)
                    return new(progress, Waiting: "Planning reconciliation remains with Gabriel and Victor for affected work. Independent work continues; outstanding obligations prevent final completion. No user decision is requested.");
                // A source-bound additive amendment can introduce future work after the original roadmap's
                // increments finish. Schedule those current board tasks through the same normal delivery path.
                if (currentSession is not null && board.Items.Any(i => i.ExecutionMode == WorkItemExecutionModes.Executable &&
                    i.Status is not ("Done" or "Completed" or "Cancelled"))) return new(progress, currentSession);
                return new(progress, Complete: true);
            }
            if (evidence.Adaptive && !candidates.Any(c => c.ProposalKey == next))
                return new(progress, Waiting: "The selected scope has an unresolved planning responsibility. Gabriel and Victor are reconciling it; independent work remains eligible.");
            var canSchedule = accepted || Independent(next);
            Task<AgentCoordinationSession> RequestStoryAsync(string storyKey, string draftBasis, bool provisional)
            {
                var previousSession = evidence.Adaptive && progress.DraftStoryKey == storyKey ? progress.DraftSessionId : null;
                var reviewed = assessment?.RevisionSource;
                var revising = reviewed is not null && reviewed.SessionId == previousSession && reviewed.Story.ProposalKey == storyKey;
                return OpenStoryRequestAsync(storyKey, draftBasis, candidates.FirstOrDefault(c => c.ProposalKey == storyKey)?.Title ?? storyKey,
                    previousSession,
                    assessment?.Guidance + (progress.StoryRetryReason is { } previous ? " The previous attempt could not be used: " + previous + " Correct that in this attempt." : ""),
                    current.ProposalDigest, progress.AcceptedBases, revising ? assessment!.TicketCorrections : null,
                    revising ? reviewed!.ArtifactDigest : null, revising ? assessment!.RetiredTickets : null, provisional);
            }
            async Task<AgentCoordinationSession> OpenStoryRequestAsync(string storyKey, string draftBasis, string title,
                Guid? previousDraft, string guidance, string parentDigest, IReadOnlyDictionary<string,string> bases, IReadOnlyDictionary<string,string>? corrections = null, string? previousDigest = null, IReadOnlyDictionary<string,string>? retired = null, bool provisional = false)
            {
                var request = new ProgressiveRequest("Story", evidence.DirectionsDigest, evidence.ScopeKey, evidence.OutlineDigest, storyKey, progress.DetailedStoryKeys,
                    ReviewDirectionsDigest: progress.ReviewedDirectionsDigest != evidence.DirectionsDigest ? progress.ReviewedDirectionsDigest : null, Adaptive: evidence.Adaptive, DraftBasis: evidence.Adaptive ? draftBasis : null, AcceptedBases: bases,
                    PreviousDraft: previousDraft) { Provisional = provisional, TicketCorrections = corrections, RetiredTickets = retired, PreviousDigest = corrections is null && retired is null ? null : previousDigest };
                // Review findings travel as a pinned handoff document so their size never limits the request.
                // A first request with nothing to review needs no document.
                var pin = string.IsNullOrWhiteSpace(guidance) && corrections is null ? null : await SaveStoryReviewAsync(cycle,
                    new StoryReviewDocument(cycle.PlanningFingerprint, boardId, storyKey, evidence.OutlineDigest, previousDraft,
                        request.PreviousDigest, guidance, corrections), context, token);
                // The compact keys also let the Producer validate a returned revision without copying its prose into operating state.
                if (pin is not null) request = request with { TicketCorrections = corrections?.ToDictionary(pair => pair.Key, _ => "") };
                return await context.Platform.Communication.StartBoardCoordinationAsync(new(
                    Guid.Parse(technicalDirector.EmployeeId), boardId, "Refine next increment: " + storyKey,
                    "Refine this increment against the approved Epic. State assumptions about pending prerequisites and how to verify them. This request grants no execution authority.",
                    ["The exact frozen scope outline is preserved.", "Only the requested Story is detailed.", "Every original criterion survives in execution/QA tasks."],
                    "Refine Story " + storyKey + (pin is null ? " within the existing approved scope." : " using the attached planning review.") +
                        " Other Stories stay planned; no new creative approval or completed work is inferred." +
                        PlanningResponseRequirements("video-game.production.technical-delivery-proposal.v1", true) +
                        (provisional ? " For this provisional request you can instead return a final " + DeferralType +
                            " with key = storyKey, revision = draftBasis, rationale and revisitWhen if detail is premature." : ""),
                    BoundedMutationKey("progressive-story:" + OwnershipContractRevision + ":" + evidence.ScopeKey + ":" + evidence.OutlineDigest + ":" + storyKey + (evidence.Adaptive ? ":" + draftBasis + ":" + parentDigest : "") + RegenerationSuffix(progress.StoryRetries)),
                    ProgressiveRequestArtifact(cycle, members, request, title, pin)), token);
            }
            string BasisFor(string storyKey)
            {
                var basis = ProducerPolicyFingerprint.Digest(JsonSerializer.Serialize(new {
                    refinementContract = OwnershipContractRevision, evidence.OutlineDigest, current.ProposalDigest, review = assessment?.Basis, direction, next = storyKey }));
                // Preserve existing request keys for new Stories. Revisions bind to the exact return being edited.
                return assessment?.RevisionSource is { } source && source.Story.ProposalKey == storyKey
                    ? ProducerPolicyFingerprint.Digest(JsonSerializer.Serialize(new { basis, source.SessionId, source.ArtifactDigest }))
                    : basis;
            }
            var extras = new Dictionary<string, ProvisionalStory>(progress.AdditionalDrafts);
            if (progress.DraftStoryKey is string former && former != next && progress.DraftSessionId is Guid previous &&
                progress.DraftDirection is string previousDirection && progress.DraftBasis is string previousBasis)
                extras[former] = new(previous, previousBasis, previousDirection, current.ProposalDigest);
            if (!accepted && assessment is { DraftAhead: true })
            {
                foreach (var other in assessment.AdditionalDrafts)
                {
                    if (!candidates.Any(c => c.ProposalKey == other))
                        throw new AgentModelJsonException("Additional drafts must refer to eligible planning scope.");
                    var extraBasis = BasisFor(other);
                    if ((extras.TryGetValue(other, out var saved) && saved.Direction == direction && saved.ParentRevision == current.ProposalDigest) ||
                        progress.TechnicalAdvice?.GetValueOrDefault(other)?.DraftBasis == extraBasis) continue;
                    var extra = await RequestStoryAsync(other, extraBasis, true);
                    extras[other] = new(extra.Id, extraBasis, direction, current.ProposalDigest);
                }
            }
            progress = progress with { AdditionalDrafts = extras };
            if (evidence.Adaptive && detailed.Count == 0 && assessment is not null && candidates.Count > 0)
                progress = progress with { ReviewedKickoffSelection = candidates[0].ProposalKey == next ? null :
                    new(candidates[0].ProposalKey, next, direction) };
            if (extras.TryGetValue(next, out var promoted) && promoted.Direction == direction && assessment?.KeepDraft == true &&
                progress.DraftStoryKey != next)
            {
                // Recompose cumulative work if another Story was accepted since the speculative draft.
                var promotedSessionId = promoted.ParentRevision == current.ProposalDigest ? promoted.SessionId :
                    (await RequestStoryAsync(next, promoted.Basis, !canSchedule)).Id;
                progress = progress with { DraftSessionId = promotedSessionId, DraftStoryKey = next, DraftBasis = promoted.Basis, DraftDirection = direction };
            }
            var basis = BasisFor(next);
            if (progress.TechnicalAdvice?.GetValueOrDefault(next) is { } advice && advice.DraftBasis == basis)
            {
                if (!canSchedule) return new(progress, Waiting: advice.Rationale + " " + advice.RevisitWhen);
                // An advisory response cannot be promoted. Bind a new request to actual readiness.
                basis = ProducerPolicyFingerprint.Digest("ready:" + basis);
            }
            if (progress.DraftSessionId is Guid pendingDraft && progress.DraftStoryKey == next &&
                progress.DraftDirection == direction && progress.DraftBasis != basis && assessment?.KeepDraft != true &&
                (await context.Platform.Communication.ReadCoordinationAsync(pendingDraft, token)).Status is "Active" or "Summarizing")
                return new(progress, Waiting: "The requested draft is still being prepared.");
            if (progress.DraftSessionId is Guid draft && progress.DraftStoryKey == next && progress.DraftDirection == direction &&
                assessment?.RevisionSource?.SessionId != draft &&
                (progress.DraftBasis == basis || assessment?.KeepDraft == true && progress.DraftBasis != null))
            {
                if (!canSchedule) return new(progress, Waiting: "The next Story is provisional while the current increment is running.");
                return new(progress with { RefinementSessionId = draft, PendingStoryKey = next, AdmissionReviewBasis = assessment?.Basis, DraftStoryKey = null,
                    DraftBasis = null, DraftSessionId = null, AcceptedBases = new Dictionary<string,string>(progress.AcceptedBases) { [next] = progress.DraftBasis! } }, Waiting: "Prerequisites have independent acceptance. Recheck the provisional proposal before publishing.") { OwnNextStep = true };
            }
            if (assessment?.RevisionSource is { } source && source.Story.ProposalKey == next &&
                progress.DraftSessionId == source.SessionId && RecordReturn(ref progress, source, assessment) is { } stopDraft)
                return stopDraft;
            var session = await RequestStoryAsync(next, basis, !canSchedule);
            if (!canSchedule)
                return new(progress with { DraftStoryKey = next, DraftBasis = basis, DraftDirection = direction, DraftSessionId = session.Id },
                    Waiting: "The next Story is being drafted against the current increment. It has no scheduled or executable work.");
            return new(progress with { RefinementSessionId = session.Id, PendingStoryKey = next, AdmissionReviewBasis = assessment?.Basis, AcceptedBases = evidence.Adaptive ? new Dictionary<string,string>(progress.AcceptedBases) { [next] = basis } : progress.AcceptedBases }, Waiting:
                "The complete scope outline is published. The next dependency-ready Story has a durable refinement request.");
        }
        catch (PlanningDependencyPendingException pending)
        {
            return new(progress, Waiting: pending.Message);
        }
        catch (AgentModelJsonException rejected)
        {
            // A reply the model could not get right is not a code defect and not a permanent stop. Current
            // facts are read again on the retry; accepted scope and saved specialist output are retained.
            return new(progress) { Retry = "A planning judgment was not accepted: " + rejected.Message };
        }
        catch (Exception error) when (error is InvalidOperationException or JsonException)
        {
            return new(progress, Blocker: PlanningRecoveryMarker + ": [csweet.planning.generator] C-Sweet technical issue: " +
                "Progressive planning retained the existing scope but could not advance: " + error.Message +
                " Escalate through the reporting manager for a code correction. Retry only after its cause changes; accepted scope and saved specialist output are retained.");
        }
    }

    private static StoryReturn[] ReturnsFor(ProgressivePlanningProgress progress, string story) =>
        progress.StoryReturns.Where(r => r.Story == story &&
            r.Direction == (progress.ReviewedDirectionsDigest ?? progress.DirectionsDigest)).ToArray();

    private static ProgressiveAdvance? RecordReturn(ref ProgressivePlanningProgress progress, StoryReviewDraft draft, ReviewEffects decision)
    {
        var story = draft.Story.ProposalKey;
        var history = ReturnsFor(progress, story);
        if (history.Any(r => r.SessionId == draft.SessionId)) return null;
        var issues = decision.TicketCorrections;
        var objection = ScopeHint(issues is { Count: > 0 }
            ? string.Join(" | ", issues.OrderBy(p => p.Key).Select(p => p.Value)) : decision.Guidance);
        var tickets = ScopeHint(string.Join(", ", (issues?.Keys ?? []).Concat(decision.RetiredTickets?.Keys ?? []).Order()));
        var finding = ProducerPolicyFingerprint.Digest(JsonSerializer.Serialize(new {
            corrections = issues?.OrderBy(p => p.Key), retired = decision.RetiredTickets?.OrderBy(p => p.Key),
            guidance = issues is { Count: > 0 } ? null : decision.Guidance,
            graph = draft.Tasks.Select(t => new { t.ProposalKey, t.DependencyProposalKeys, t.AcceptanceCriteria })
        }));
        // Session IDs change on each successful handoff. Keep the budget on the unresolved Story.
        // Count only issued revision requests. Replaying an interrupted dispatch uses its original key.
        if (history.Length >= 5 || history.Count(r => r.FindingDigest == finding) >= 2)
            return new(progress, Blocker: $"{PlanningRecoveryMarker}: The board manager and technical owner must reconcile {story} " +
                $"after {history.Length} returns. Review the retained draft and address the remaining objection before resuming. {objection}");
        var entry = new StoryReturn(story, progress.ReviewedDirectionsDigest ?? progress.DirectionsDigest, draft.SessionId, objection, tickets, finding);
        progress = progress with { StoryReturns = [.. progress.StoryReturns.Where(r => r.Story != story || r.Direction == entry.Direction), entry] };
        return null;
    }

    private static ProgressiveAdvance RetryStory(ProgressivePlanningProgress progress, string reason, string description)
    {
        reason = reason.ReplaceLineEndings(" ").Trim();
        if (reason.Length > 500) reason = reason[..500];
        return new(progress with { FailedStorySessionId = progress.RefinementSessionId, RefinementSessionId = progress.LastPublishedSessionId, PendingStoryKey = null, AdmissionReviewBasis = null,
            StoryRetries = progress.StoryRetries + 1, StoryRetryReason = reason }) { Retry = description + reason };
    }

    internal static GameTechnicalDeliveryProposalV1 RetainScopeAfterPlanningDirection(GameTechnicalDeliveryProposalV1 reviewed,
        ProgressiveEvidence reviewedEvidence, GameTechnicalDeliveryProposalV1 retained, ProgressiveEvidence retainedEvidence,
        ProgressivePlanningProgress progress)
    {
        // Recorded direction is not an accepted-scope amendment. Retain exact immutable containers and
        // detailed work, while the new specialist review answers authority questions independently.
        if (reviewed.Cycle != retained.Cycle || progress.ScopeKey != retainedEvidence.ScopeKey ||
            progress.OutlineDigest != retainedEvidence.OutlineDigest || progress.DirectionsDigest != retainedEvidence.DirectionsDigest ||
            reviewedEvidence.DirectionsDigest == retainedEvidence.DirectionsDigest ||
            !reviewedEvidence.ScopeCoverage.Select(x => x.SourceKey).Order().SequenceEqual(retainedEvidence.ScopeCoverage.Select(x => x.SourceKey).Order()))
            throw new InvalidOperationException("Planning direction cannot replace changed accepted inputs or an unrelated retained scope.");
        var containers = retained.DeliveryItems.Where(x => retainedEvidence.Adaptive
            ? x.WorkItemTypeKey == VideoGameWorkItemTypeKeys.Milestone : IsScopeContainer(x)).ToArray();
        var incoming = reviewed.DeliveryItems.ToDictionary(x => x.ProposalKey, StringComparer.Ordinal);
        if (containers.Length != incoming.Count || containers.Any(x => !incoming.TryGetValue(x.ProposalKey, out var other) ||
            x.WorkItemTypeKey != other.WorkItemTypeKey || x.ParentProposalKey != other.ParentProposalKey ||
            !x.DependencyProposalKeys.SequenceEqual(other.DependencyProposalKeys)))
            throw new InvalidOperationException("Planning direction changed frozen scope identities or dependencies; an explicit amendment is required.");
        var original = retained with { DeliveryItems = containers };
        var originalEvidence = retainedEvidence with { Phase = "Outline", DetailedStoryKeys = [] };
        ValidateProgressiveProposal(original, originalEvidence, retained, retainedEvidence, progress.DetailedStoryKeys, progress.PendingStoryKey);
        return original;
    }

    internal static IReadOnlyDictionary<string, WorkItem> ProgressivePublishedItems(IReadOnlyList<WorkItem> items,
        IReadOnlySet<string> proposalKeys)
    {
        // Human follow-ups can share title prefixes; only provenance-bound proposal
        // identities participate in this accepted planning cycle.
        var groups = items.Where(item => item.Status != "Cancelled" && item.ProposalProvenance is { } provenance &&
                proposalKeys.Contains(provenance.ProposalItemKey))
            .GroupBy(item => item.ProposalProvenance!.ProposalItemKey, StringComparer.Ordinal).ToArray();
        if (groups.Any(group => group.Count() != 1))
            throw new InvalidOperationException("The accepted planning scope contains duplicate published proposal identities; reconcile the conflicting items before continuing.");
        return groups.ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
    }
}
