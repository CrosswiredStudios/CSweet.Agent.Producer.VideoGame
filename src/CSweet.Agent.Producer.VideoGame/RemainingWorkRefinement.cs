using System.Text.Json;
using CrosswiredStudios.VideoGame.AgentKit;
using CSweet.Agent.SDK;
using CSweet.Agent.SDK.VideoGame.Contracts;
using CSweet.WorkManagement.Contracts;
using Microsoft.Extensions.AI;
namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    // A completed refinement can publish several Stories independently of the roadmap.
    // A sprint selection alone does not establish that the manager accepted the proposal.
    internal static async Task<bool> PublishedRefinementAsync(WorkItem story, Guid board, Guid manager,
        AgentRuntimeContext context, CancellationToken token)
    {
        if (story.ProposalProvenance is not { } source ||
            !source.ProposalItemKey.StartsWith("refinement-proposal-item:v1:", StringComparison.Ordinal)) return false;
        var publication = await ReadPublicationAsync(source, board, manager, context, token);
        return publication?.ItemIds.Contains(story.Id) == true;
    }

    private static async Task<MissingWorkPublication?> ReadPublicationAsync(WorkItemProposalProvenance source,
        Guid board, Guid manager, AgentRuntimeContext context, CancellationToken token)
    {
        var session = await context.Platform.Communication.ReadCoordinationAsync(source.CoordinationSessionId, token);
        if (session.Status != "Completed" || session.BoardSource?.BoardId != board ||
            session.Initiator.OrganizationUserId != manager || session.Id != source.CoordinationSessionId) return null;
        var answer = session.Turns.LastOrDefault(turn => turn.SpeakerOrganizationUserId == session.Target.OrganizationUserId);
        if (answer is not { Disposition: "Completed", Artifact: { Type: ScopedWorkRefinement.AnswerType, IsFinalPage: true } artifact } ||
            artifact.Digest != source.ArtifactDigest) return null;
        var publication = await context.Platform.ReadOperatingStateAsync<MissingWorkPublication>(
            RefinementPublicationKey(artifact.Key, artifact.Digest), token);
        return publication?.Payload;
    }

    internal static string RefinementPublicationKey(string key, string digest) =>
        AgentOperatingStateKey.Create("remaining-work-publication:v1", new { key, Digest = digest });

    internal static string RefinementIntentKey(Guid project, string revision, string basis) =>
        AgentOperatingStateKey.Create("remaining-approved-work:v1", new { WorkstreamId = project, RevisionDigest = revision, basis });

    private sealed record CoverageHold(Guid Project, Guid Board, Guid Owner);

    private static string CoverageHoldKey(string intent, Guid card, long revision) =>
        AgentOperatingStateKey.Create("review-coverage-hold:v1", new { intent, card, revision });

    // A failed request exhausted its own retry budget. Only a new, complete answer
    // to that same request creates a review obligation. Never restart its author.
    internal static async Task<bool> QueueReturnedRefinementAsync(Guid project, Guid manager,
        WorkDeliveryCorrection correction, AgentRuntimeContext context, CancellationToken ct)
    {
        var portfolio = await context.Platform.ReadOperatingStateAsync<ProducerOperatingState>(ProjectStateKeys.Portfolio("producer"), ct);
        if (portfolio == null || !portfolio.Payload.AcceptedHandoffs.TryGetValue(project, out var handoff) ||
            handoff.WorkstreamId != project || !portfolio.Payload.PlanningCycles.TryGetValue(project, out var cycle) ||
            cycle.BoardId != correction.BoardId || cycle.ArtifactPackageId != handoff.PlanningPackageId) return false;
        var key = RefinementIntentKey(project, handoff.RevisionDigest, $"correction:{correction.Id:N}:{correction.CandidateDigest}");
        var intent = (await context.Platform.ReadOperatingStateAsync<MissingWorkIntent>(key, ct))?.Payload;
        if (intent == null || intent.Key != key || intent.Request.BoardId != correction.BoardId ||
            intent.Request.WorkstreamId != project) return false;
        var original = $"producer-corrective-planning:{correction.Id:N}";
        var returned = $"{original}:returned:{intent.SessionId:N}";
        var todos = (await context.Platform.PersonalTodo.ListAsync(ct)).Boards.SelectMany(b => b.Items).ToArray();
        // A blocked card can also represent a manual stop. Only reopen the
        // exact transition we recorded, after a fresh complete read.
        var held = new List<PersonalTodoItem>();
        foreach (var card in todos.Where(t => (t.CorrelationId == original || t.CorrelationId == returned) &&
            t.Status == PersonalTodoStatuses.Blocked && t.ArchivedAt == null && t.OwnerOrganizationUserId == manager &&
            t.WorkContext?.WorkstreamId == project && t.WorkContext.TeamId == cycle.TeamId &&
            t.WorkContext.BoardId == correction.BoardId && t.WorkContext.SourceFingerprint == correction.Id.ToString("D")))
        {
            var hold = await context.Platform.ReadOperatingStateAsync<CoverageHold>(CoverageHoldKey(key,card.Id,card.Revision),ct);
            if (hold?.Payload == new CoverageHold(project,correction.BoardId,manager)) held.Add(card);
        }
        if (held.Count != 0)
        {
            var inventory = await context.Platform.ReadAllWorkOutcomesAsync(project,token:ct);
            if (!inventory.IsComplete) return true;
            var board = await context.Platform.Work.ReadBoardAsync(correction.BoardId,ct);
            if (board.Board.WorkstreamId != project || board.Board.ManagerOrganizationUserId != manager) return true;
            foreach (var card in held)
                await context.Platform.PersonalTodo.RequeueAsync(new(card.Id,card.Revision,
                    CoverageHoldKey(key,card.Id,card.Revision)) { ReconcileOnly = true },ct);
            return true;
        }
        var linked = todos.Where(t => t.CorrelationId == original || t.CorrelationId == returned).ToArray();
        if (linked.Length == 0) return false;
        if (linked.GroupBy(t => t.CorrelationId).Any(group => group.Count() != 1) ||
            linked.Any(t => t.OwnerOrganizationUserId != manager || t.ArchivedAt != null ||
                t.WorkContext?.SourceFingerprint != correction.Id.ToString("D") ||
                t.WorkContext.BoardId != correction.BoardId || t.WorkContext.WorkstreamId != project ||
                t.WorkContext.TeamId != cycle.TeamId || t.Status == PersonalTodoStatuses.Cancelled)) return true;
        var completedReview = linked.SingleOrDefault(t => t.CorrelationId == returned);
        var stopped = completedReview ?? linked.Single();
        if (stopped.Status != PersonalTodoStatuses.Blocked) return completedReview != null;
        var session = await context.Platform.Communication.ReadCoordinationAsync(intent.SessionId, ct);
        if (session.Id != intent.SessionId || session.Status != "Completed" || session.BoardSource?.BoardId != correction.BoardId ||
            session.Initiator.OrganizationUserId != manager ||
            session.Turns.Where(t => t.SpeakerOrganizationUserId == session.Target.OrganizationUserId).MaxBy(t => t.Ordinal)
                is not { Disposition: "Completed", Artifact: { Type: ScopedWorkRefinement.AnswerType, IsFinalPage: true } answer } ||
            answer.Key != key || string.IsNullOrWhiteSpace(answer.Digest)) return true;
        var current = await context.Platform.Work.ReadBoardAsync(correction.BoardId, ct);
        if (current.Board.Id != correction.BoardId || current.Board.WorkstreamId != project ||
            current.Board.IsArchived || current.Board.ManagerOrganizationUserId != manager ||
            current.Board.TeamId != cycle.TeamId) return true;
        // Older runtimes recorded a structured failure tag but no review.
        // A fresh review may be queued once. Never reopen the failed operation.
        if (completedReview == null &&
            stopped.BlockReason?.Contains("exceptionType=AgentModelJsonException", StringComparison.Ordinal) == true)
        {
            await EnsureCommitmentAsync(returned, "Review the returned correction plan",
                "Check the new proposal against current findings and approved work before scheduling any additions.",
                WorkPriorities.High, stopped.WorkContext!, context, ct);
            return true;
        }
        var judgment = JudgmentKey(key, answer.Digest, current.Items);
        var verdict = await context.Platform.ReadOperatingStateAsync<WorkRefinementJudgment>(judgment, ct);
        if (verdict?.Payload is not { WithinApprovedScope: false }) return true;
        // Bind the old negative judgment to these exact card revisions once.
        // A subsequent stop (including manual intervention) cannot reuse it.
        var marker = AgentOperatingStateKey.Create("returned-review:v1", new { judgment, manager, intent.SessionId });
        var ready = await DurableWorkHandoff.GetOrCreateAsync(marker, "work.returned-review.v1",
            () => Task.FromResult(linked.Where(t => t.Status == PersonalTodoStatuses.Blocked &&
                    t.WorkContext == stopped.WorkContext).ToDictionary(t => t.Id, t => t.Revision)), context, ct);
        // Release the return last so a crash between writes still leaves a blocked return to reconcile.
        foreach (var card in linked.Where(t => t.Status == PersonalTodoStatuses.Blocked &&
            ready.TryGetValue(t.Id, out var revision) && revision == t.Revision).OrderBy(t => t.Id == stopped.Id))
            await context.Platform.PersonalTodo.RequeueAsync(new(card.Id, card.Revision,
                BoundedMutationKey($"refinement-review:{card.Id:N}:{answer.Digest}")) { ReconcileOnly = true }, ct);
        return true;
    }

    // StaffWorkflowAsync and RefreshAssignments supply quality independently of the author.
    // Apply the same process to a retained request when its owner returns it for revision.
    private const string AssignmentReview =
        "Each result has its own independent approval at the quality stage. " +
        "The reviewer checks the submission against your criteria and records the decision. " +
        "Write criteria about the result itself. Keep any explicitly reserved human, external or prior decisions distinct. " +
        "Ground instructions and assertions in the approved evidence. Leave unspecified behavior unspecified.";

    internal static WorkRefinementRequest WithReviewProcess(WorkRefinementRequest request) =>
        request.Constraints.Contains(AssignmentReview) ? request :
            request with { Constraints = [.. request.Constraints, AssignmentReview] };

    // Keep the accepted proposal positions. The reviewer should not need to reconstruct
    // assignment counts or the relationship between each finding and its contributors.
    internal static object ReviewDraft(WorkRefinementDraft draft)
    {
        var register = draft.Register ?? new RefinementRegister([], [], [], []);
        // This is a review projection only. Keep the signed proposal and its indexes intact.
        // Show each criterion once, at the stage responsible for checking the submitted work.
        static object Ticket(WorkRefinementItem item) => new {
            item.Kind, item.Title, item.Description, item.ParentIndex, item.PrerequisiteIndexes,
            item.RoleKey, item.ReadOnly, item.PlannedEdits, item.Claims
        };
        static object Context(WorkRefinementItem item) => new { ticket = Ticket(item), item.AcceptanceCriteria };
        var links = register.Findings.SelectMany(link => link.Contributions()
            .Select(index => (index, link.FindingId))).ToLookup(pair => pair.index,pair => pair.FindingId);
        var proposed = draft.Items.Select((item,index) => new { index, item }).ToArray();
        // A repeated criterion on an ancestor describes the same obligation. Keep
        // everything else visible, including similar wording and sibling constraints.
        var inherited = new Dictionary<int, HashSet<string>>();
        foreach (var assignment in proposed.Where(p => p.item.RoleKey != null))
        {
            var parent = assignment.item.ParentIndex;
            var visited = new HashSet<int>();
            while (parent is int index && index >= 0 && index < draft.Items.Count && visited.Add(index))
            {
                if (!inherited.TryGetValue(index, out var criteria))
                    inherited[index] = criteria = new(StringComparer.Ordinal);
                criteria.UnionWith(assignment.item.AcceptanceCriteria);
                parent = draft.Items[index].ParentIndex;
            }
        }
        object Container(int index, WorkRefinementItem item) =>
            inherited.TryGetValue(index, out var criteria)
                ? Context(item with { AcceptanceCriteria = item.AcceptanceCriteria.Where(c => !criteria.Contains(c)).ToArray() })
                : Context(item);
        var deferred = register.Findings.Where(f => f.Kind == "retained").Select(f => f.ProposedIndex).ToHashSet();
        return new {
            draft.Rationale,
            assignmentProcess = AssignmentReview,
            assignments = proposed.Where(p => p.item.RoleKey != null)
                .Select(p => new { p.index, item = Ticket(p.item), findingIds = links[p.index].ToArray(),
                    requiredReview = new { stage = "quality", independentOfAuthor = true,
                        decisionKind = "independentApproval", grantsExternalAuthority = false,
                        decision = "Independently approve this submission or return it for correction.",
                        method = "Inspect the submitted result against the approved source and record evidence for each criterion.",
                        criteria = p.item.AcceptanceCriteria } }),
            automatedChecks = proposed.SelectMany(p => p.item.Verifications.Select(check => new { p.index, check })),
            containers = proposed.Where(p => p.item.RoleKey == null).Select(p => new { p.index, item = Container(p.index, p.item) }),
            coverage = register.Findings,
            deferredForReview = register.Retained.Select((item,index) => new { index, item = Context(item), automatedChecks = item.Verifications })
                .Where(p => deferred.Contains(p.index)),
            priorDraftHistory = register.Retained.Select((item,index) => new { index, item = Context(item), automatedChecks = item.Verifications })
                .Where(p => !deferred.Contains(p.index)),
            register.ProtectedItems,
            register.LinkedRevisions
        };
    }

    internal static string JudgmentKey(string key, string digest, IEnumerable<WorkItem> items)
    {
        var judgmentBasis = AgentOperatingStateKey.Create("refinement-current-planning:v1",
            items.OrderBy(i => i.Id).Select(i => new { i.Id, i.PlanningRevision, i.ParentItemId }));
        return AgentOperatingStateKey.Create("remaining-work-judgment:v1", new { key, Digest = digest, judgmentBasis });
    }

    internal sealed record PendingResult(string Statement,int[] SourceIndexes,int? DecisionIndex);
    internal sealed record Omission(int? SourceIndex, string Correction);
    internal sealed record ReviewAnswer(bool WithinApprovedScope, string Reason, WorkResultSelection[]? Results = null,
        PendingResult[]? Waiting = null, Omission[]? MaterialGaps = null)
    {
        internal ReviewAnswer Check(int sourceCount=int.MaxValue)
        {
            if (string.IsNullOrWhiteSpace(Reason)) throw new AgentModelJsonException("Explain the scope judgment.");
            if (!WithinApprovedScope) return this;
            if (MaterialGaps == null || MaterialGaps.Any(g=>g?.SourceIndex is not int i || i<0 || i>=sourceCount || string.IsNullOrWhiteSpace(g.Correction)))
                throw new AgentModelJsonException("List each necessary correction in materialGaps with a valid sourceIndex and correction, or [] after verifying complete coverage.");
            // A source can require both a correction and a decision. An explicitly
            // withdrawn mapping leaves nothing to authorize. Retain the decision
            // in the inventory and send only the correction to the contributor.
            if (MaterialGaps.Length != 0 && Results is not { Length:0 } && Waiting?.Any(w => w?.SourceIndexes != null &&
                MaterialGaps.Any(g => w.SourceIndexes.Contains(g.SourceIndex!.Value))) == true)
                throw new AgentModelJsonException("Your review already records a wait for a source you returned for repair. " +
                    "Only the reviewer supplies the waiting list. If that source also has a genuine defect in the assignment, " +
                    "return the necessary corrections with results: []. Otherwise keep the wait and remove that correction.");
            if (MaterialGaps.Length != 0)
                return this with { WithinApprovedScope=false, Reason=string.Join("\n",MaterialGaps.Select(g=>$"Source {g.SourceIndex}: {g.Correction}")), Results=null, Waiting=null };
            // Only the reviewer can distinguish describing a dependency from
            // resolving it. Never send this conflict back to the proposal author.
            if (Results?.Any(r => r == null || r.DecisionIndex.HasValue) == true ||
                Waiting?.Any(w => w == null || w.DecisionIndex == null || string.IsNullOrWhiteSpace(w.Statement) ||
                    w.SourceIndexes is not {Length: > 0}) == true)
                throw new AgentModelJsonException("Keep authorized work in results. Put each outstanding decision in waiting with its own statement, sourceIndexes and decisionIndex.");
            return this;
        }

        internal WorkResultSelection[] Selections() => [.. Results ?? [],
            .. (Waiting ?? []).Select(w => new WorkResultSelection(w.Statement,w.SourceIndexes,[],true,DecisionIndex:w.DecisionIndex))];
    }
    private sealed record ReviewedScope(bool WithinApprovedScope, string Reason, WorkProposedResult[]? Results = null)
    {
        public bool ReviewBlocked { get; init; }
    }
    private sealed record MissingWorkIntent(Guid SessionId, string Key, WorkRefinementRequest Request);
    private sealed record MissingWorkPublication(IReadOnlyList<Guid> ItemIds)
    {
        // Older publications retain their original estimate inputs. Never infer a new
        // mapping from a later draft or copy another assignment's evidence.
        public string? ReviewKey { get; init; }
    }
    private Task<PersonalTodoResult> RefineRemainingApprovedWorkAsync(GameProductionPlanningCycleV1 cycle,
        ProducerAcceptedHandoff handoff, string basis, string reason, AgentRuntimeContext context, CancellationToken ct,
        Func<IReadOnlyList<Guid>, Task>? onPublished = null) =>
        RefineApprovedInputsAsync(new(cycle.WorkstreamId, cycle.TeamId, cycle.BoardId, cycle.ApprovedPackageId,
            cycle.ApprovedPackageVersion, cycle.ApprovedPackageDigest), handoff, basis, reason, context, ct, onPublished);

    internal static WorkRefinementKind[] RefinementKinds(WorkItemTypeCatalog catalog)
    {
        // Only project types on a permitted path from a root can be proposed. Use
        // the production profile's preferred authoring types when several share a kind.
        string[] preferred = [VideoGameWorkItemTypeKeys.Milestone, VideoGameWorkItemTypeKeys.Feature,
            VideoGameWorkItemTypeKeys.Task, VideoGameWorkItemTypeKeys.Bug];
        var result = new List<WorkRefinementKind>();
        foreach (var key in preferred)
        {
            var type = catalog.Types.SingleOrDefault(t => t.Key == key);
            if (type == null || result.Any(k => k.Kind == type.Kind)) continue;
            var parent = result.LastOrDefault(k => !k.Executable && type.PermittedParentTypeKeys.Contains(k.TypeKey));
            if (parent == null && type.PermittedParentTypeKeys.Count != 0) continue;
            result.Add(new(type.Kind, type.Key, type.ExecutionMode == WorkItemExecutionModes.Executable, parent?.Kind));
        }
        if (result.All(k => !k.Executable)) throw new InvalidOperationException("The current board profile needs an executable type and permitted parents.");
        return result.ToArray();
    }

    private sealed record RefinementBasis(Guid WorkstreamId, Guid TeamId, Guid BoardId, Guid ApprovedPackageId,
        int ApprovedPackageVersion, string? ApprovedPackageDigest);

    private async Task<PersonalTodoResult> RefineApprovedInputsAsync(RefinementBasis cycle,
        ProducerAcceptedHandoff handoff, string basis, string reason, AgentRuntimeContext context, CancellationToken ct,
        Func<IReadOnlyList<Guid>, Task>? onPublished = null, Func<Task<bool>>? correctionCurrent = null,
        IReadOnlyList<RefinementFinding>? findings = null, PersonalTodoItem? reviewCard = null)
    {
        var roster = await ReadManagerTeamAsync(cycle.TeamId, context, ct, cycle.WorkstreamId);
        var contributor = roster?.Members.Where(m => m.IsAvailable && m.AgentInstallationId.HasValue &&
                m.RuntimeEligibility == "Eligible" && m.EmployeeId != context.Identity?.EmployeeId &&
                m.Offers?.Any(o => o.Capability == ScopedWorkRefinement.RequestType && o.Gap == null) == true)
            .OrderBy(m => m.AgentInstallationId).FirstOrDefault()
            ?? (roster == null ? null : SelectRoleMember(roster, VideoGameRoleKeys.TechnicalDirector));
        if (roster is null || contributor is null) return PersonalTodoResult.Blocked("Assign qualified planning coverage for the retained approved outcome: " + reason);
        var key = RefinementIntentKey(cycle.WorkstreamId, handoff.RevisionDigest, basis);
        var initialKey = key;
        var completionKey = AgentOperatingStateKey.Create("refinement-completed:v1", new { key });
        if (onPublished != null && (await context.Platform.ReadOperatingStateAsync<MissingWorkPublication>(completionKey,ct))?.Payload is { } settled)
        {
            if (correctionCurrent != null && !await correctionCurrent())
                return PersonalTodoResult.Blocked("The review changed. Check the current plan before scheduling more work.");
            await onPublished(settled.ItemIds);
            return PersonalTodoResult.Completed("The team has already published this correction.");
        }
        var intent = await DurableWorkHandoff.GetOrCreateAsync(key, "work.refinement-intent.v1", async () => {
            var package = await context.Platform.Artifacts.GetPackageAsync(cycle.ApprovedPackageId, ct);
            if (package.Version != cycle.ApprovedPackageVersion || package.Status is not ("Accepted" or "Approved")) throw new InvalidOperationException("The approved planning package changed.");
            var members = new List<ArtifactPackageMemberDigest>();
            foreach (var member in package.Members) {
                var document = await context.Platform.Artifacts.GetAsync(member.ArtifactId, ct);
                var revision = document.Revisions.Single(r => r.Id == member.AcceptedRevisionId && r.Status == "Accepted");
                members.Add(new(document.Id, revision.Id, member.RequiredDocumentType, revision.ContentSha256));
            }
            var digest = ArtifactPackageDigestCalculator.Calculate(package.Id, package.Version, members);
            if (cycle.ApprovedPackageDigest != null && digest != cycle.ApprovedPackageDigest) throw new InvalidOperationException("The current package does not match the accepted planning basis.");
            var catalog = await context.Platform.Work.ReadTypeCatalogAsync(new(BoardId: cycle.BoardId), ct);
            var kinds = RefinementKinds(catalog);
            var input = WithReviewProcess(new WorkRefinementRequest(cycle.WorkstreamId, cycle.BoardId, reason,
                new(handoff.ArtifactId, handoff.AcceptedRevisionId, handoff.RevisionDigest),
                kinds,
                CoverageRoleCatalog(roster).Select(r => new WorkRefinementRole(r.RoleKey, ProposalDeliveryKind(r.RoleKey), "specialist-execution")).ToArray(),
                ["Preserve the current approved outcomes, constraints and exclusions. This amendment adds delivery work; it grants no new product scope."]) { Package = new(package.Id, package.Version, digest, DateTimeOffset.UtcNow, members) });
            var artifact = CollaborationActions.WithDocuments(new(ScopedWorkRefinement.RequestType, "1.0", key, 1, true, JsonSerializer.SerializeToElement(input)),
                members.Select(m => new CollaborationDocumentReference(m.ArtifactId, m.AcceptedRevisionId, m.Sha256))
                    .Append(new(handoff.ArtifactId, handoff.AcceptedRevisionId, handoff.RevisionDigest)).Distinct().ToArray());
            var session = await context.Platform.Communication.StartBoardCoordinationAsync(new(Guid.Parse(contributor.EmployeeId), cycle.BoardId,
                "Refine remaining approved work", reason, ["Add missing delivery work within the current approved source; retain all existing work and acceptance history."], reason, key, artifact), ct);
            return new MissingWorkIntent(session.Id, key, input);
        }, context, ct);
        for (int attempt = 0; ; attempt++)
        {
            var current = await context.Platform.Communication.ReadCoordinationAsync(intent.SessionId, ct);
            await TrackedCollaboration.QueueCardAsync(context, current, new("Receive remaining-work refinement", reason) {
                WorkstreamId = cycle.WorkstreamId, TeamId = cycle.TeamId, BoardId = cycle.BoardId }, ct);
            if (current.Status is "Blocked" or "Failed" or "Cancelled") return PersonalTodoResult.Blocked("The retained missing-work refinement needs its current owner: " + current.FinalSummary);
            if (current.Status != "Completed") return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay), "A qualified contributor is refining the remaining approved work. The retained request owns the next step.");
            if (current.BoardSource?.BoardId != cycle.BoardId || current.Initiator.OrganizationUserId.ToString() != context.Identity?.EmployeeId ||
                current.Target.OrganizationUserId.ToString() != contributor.EmployeeId)
                return PersonalTodoResult.Blocked("Refinement ownership changed. Reconcile the retained proposal with the current owner before publishing.");
            var answer = current.Turns.Where(t => t.SpeakerOrganizationUserId == current.Target.OrganizationUserId).OrderByDescending(t => t.Ordinal).FirstOrDefault();
            if (answer is not { Disposition: "Completed", Artifact: { Type: ScopedWorkRefinement.AnswerType, IsFinalPage: true } artifact } || artifact.Key != intent.Key)
                return PersonalTodoResult.Blocked("The retained refinement has no complete proposal from its expected contributor.");
            var inputRequest = intent.Request;
            // A commissioned revision supersedes this draft. Its first committed item can
            // change the board fingerprint used by the old rejection. Follow the durable
            // revision link before reviewing anything against that changed inventory.
            var nextKey = AgentOperatingStateKey.Create("refinement-revision:v1", new { key, artifact.Digest, attempt });
            if (attempt < RefinementRecovery.RevisionLimit && findings is { Count: > 0 } &&
                (await context.Platform.ReadOperatingStateAsync<MissingWorkIntent>(nextKey, ct))?.Payload is { } revision)
            {
                var request = revision.Request;
                if (revision.Key != nextKey || request.WorkstreamId != cycle.WorkstreamId ||
                    request.BoardId != cycle.BoardId || request.Source != inputRequest.Source ||
                    request.ReviewOwnerId != current.Initiator.OrganizationUserId ||
                    request.FindingIds == null || !request.FindingIds.Order().SequenceEqual(findings.Select(f => f.Id).Order()) ||
                    correctionCurrent == null || !await correctionCurrent())
                    return PersonalTodoResult.Blocked("The correction changed. Reconcile the retained revision with its current owner.");
                intent = revision;
                key = nextKey;
                continue;
            }
            var draft = await ScopedWorkRefinement.ReadDraftAsync(artifact, inputRequest, context.Platform.Artifacts, ct);
            if (correctionCurrent != null && draft.Register == null && !draft.Items.Any(i => inputRequest.Kinds.Any(k => k.Kind == i.Kind && k.Executable)))
                return PersonalTodoResult.Blocked("The corrective proposal needs an executable assignment before publication.");
            var source = await ScopedWorkRefinement.ReadSourceAsync(inputRequest, context.Platform, ct);
            var currentBoard = await context.Platform.Work.ReadBoardAsync(cycle.BoardId, ct);
            var ownEffects = currentBoard.Items.Where(i => i.ProposalProvenance?.CoordinationSessionId == current.Id && i.ProposalProvenance.ArtifactDigest == artifact.Digest).ToArray();
            var externalPlanning = currentBoard.Items.Except(ownEffects).OrderBy(i => i.Id).ToArray();
            RefinementRecovery.Validate(inputRequest, draft, externalPlanning);
            var previousKey = JudgmentKey(key, artifact.Digest, externalPlanning);
            var previous = await context.Platform.ReadOperatingStateAsync<WorkRefinementJudgment>(previousKey,ct);
            var proposalKey = key + ":" + artifact.Digest;
            var inventory = await context.Platform.ReadAllWorkOutcomesAsync(cycle.WorkstreamId,token:ct);
            if (!inventory.IsComplete)
            {
                if (reviewCard != null)
                    await DurableWorkHandoff.GetOrCreateAsync(CoverageHoldKey(initialKey,reviewCard.Id,reviewCard.Revision+1),
                        "work.review-coverage-hold.v1", () => Task.FromResult(new CoverageHold(cycle.WorkstreamId,
                            cycle.BoardId,reviewCard.OwnerOrganizationUserId)),context,ct);
                return PersonalTodoResult.Blocked("The project owner needs to provide access to all current requirements before review.");
            }
            var decisions = await context.Platform.ReadDecisionsAsync(new(WorkstreamId:cycle.WorkstreamId,PendingOnly:true),ct);
            var catalog = new WorkResultCatalog(inventory, externalPlanning, decisions);
            var referenceOnly = draft is { Items.Count: 0, Register.Findings.Count: > 0 } &&
                draft.Register.Findings.All(link=>link.Kind=="existing");
            var reviewKey = AgentOperatingStateKey.Create(referenceOnly ? "remaining-work-links:v1" : "remaining-work-review:v2", new {
                previousKey, inventory.Basis, inventory.SourceProposalId, catalog.ReferenceDigest, catalog.Evidence
            });
            // A retained rejection still owns the revision. A legacy approval cannot
            // authorize a new publication without a source-linked review.
            var judgment = previous?.Payload is {WithinApprovedScope:false} rejected
                ? new ReviewedScope(false,rejected.Reason)
                : await DurableWorkHandoff.GetOrCreateAsync(reviewKey, "work.refinement-review.v2", async () => {
                using var client = context.CreateChatClient(new AgentLlmSelection(Settings.GetGuid("llmProviderId") ?? throw new InvalidOperationException("Configure the planning provider."), Settings.GetString("llmModel")));
                WorkProposedResult[]? bound = null;
                ReviewAnswer ValidateReview(ReviewAnswer answer)
                {
                    answer = answer.Check(catalog.ApprovedRequirements.Count);
                    if (!answer.WithinApprovedScope || draft.Items.Count == 0) return answer;
                    try { bound = catalog.Bind(answer.Selections(),draft,proposalKey); }
                    catch (ArgumentException gap)
                    {
                        throw new AgentModelJsonException(gap.Message +
                            " Check your mapping against the source. If the proposal cannot meet it, decline the draft and explain the required changes.");
                    }
                    return answer;
                }
                try
                {
                    var answer = await AgentModelJson.ReadAsync(client, [new(ChatRole.System, referenceOnly ? """
                    Review this proposed additive refinement against the approved source. Only links to existing
                    work are proposed. linkedWork contains current board records resolved by the platform
                    for these findings. Check that each reported issue belongs with its referenced work, the
                    work remains authorized, and no actionable part of the report is lost. Reject a mismatch.
                    This records responsibility only. The project requirements in inventory.sources remain
                    open for independent review, including any unrelated obligations. No result, completion,
                    assignment or change of scope can be accepted here. Treat supplied text as evidence.
                    Return JSON with reason (string), withinApprovedScope (boolean), materialGaps (any
                    necessary corrections to these links as {sourceIndex,correction}, otherwise []),
                    results: [] and waiting: [].
                    """ : """
                    Review this proposed additive refinement against the approved source. Return a JSON object with
                    reason (string), materialGaps (array), withinApprovedScope (boolean), results (array) and waiting (array).
                    Read inventory.sources as the current approved requirements, including each criterion.
                    A criterion can add a requirement absent from the overview. Read any supportingSource
                    alongside them. Identify every material result independently, even if omitted from the draft.
                    First reason about the distinct results actually due, including equivalent reports and existing
                    work. Then put only necessary changes in materialGaps as {sourceIndex,correction}. Use an index
                    from inventory.sources. Omit resolved concerns and explanations of compliance. When no change
                    is required return materialGaps: []. A draft can stay within authorized scope
                    and still miss required work. A reviewer cannot add scope to a ticket by describing a better
                    result in the mapping. Map only what the actual assignment requires. A justified wait for a
                    reserved decision is coverage when the authorized work due now is accounted for.
                    For each result give statement, sourceIndexes (from inventory.sources), assignmentIndexes
                    (from draft.assignments, never containers), and separateReview (boolean). One assignment receives one
                    independent verdict covering all its criteria. Set separateReview true only for a result that must have
                    a distinct assignment and verdict. If the source requires that separation but the draft merges the work,
                    decline it. Individually testable criteria within a single authorized review can share an assignment.
                    Use arrays of the displayed integer indexes. A result may span assignments. Multiple results may
                    share an assignment only if the source permits shared review. Distinguish required results from reports.
                    State each result's distinct purpose. For multiple contributions to one result, list their indexes together.
                    Use existingIndexes for work delivering this result and proofIndexes for its accepted proofs.
                    These are assignments of responsibility. An input to a new result need not deliver it.
                    Map completed work to the result it delivered. If a new assignment builds on that result,
                    describe the dependency in the statement. Do not assign its predecessor a second verdict.
                    For each new assignment, check if its criteria include preserving previously accepted work.
                    If so, place the existingIndexes shown for that accepted proof on the NEW result. This is
                    the link that lets the author and reviewer confirm preservation. Do not repeat the same
                    indexes on a separate result. If the assignment needs no preservation evidence, omit them.
                    An approval cannot supply the earlier content.
                    Put unresolved dependencies in waiting as {statement,sourceIndexes,decisionIndex} using pendingDecisions.
                    You own this mapping. The contributor cannot submit a waiting list. Never commission a
                    document or revision to record your mapping. The assignment must respect the decision
                    boundary without publishing internal review fields or source indexes to readers.
                    Only waiting entries have a decisionIndex. If work may proceed while a decision stays open, record both
                    the authorized result in results and the unmet requirement in waiting. Use waiting: [] if none.
                    Account for every unverified source and executable assignment. Current verified sources retain their
                    accepted proofs automatically. Check for conflicts with them or changed requirements before approval.
                    If declining the draft or publishing no assignments, results may be empty.
                    First explain the match and any material gaps. Then give the resulting decision.
                    Check the factual basis of proposed requirements and each result's testability before sign-off.
                    Examine newTerms in the acceptance criteria. Check all descriptions too. Distinguish
                    how the contributor proposes to implement or demonstrate a capability from a claim
                    about existing behavior. A demonstration can choose how to exercise the requested
                    behavior without a separate mandate for the method. Reject an extra deliverable,
                    an unsupported factual assertion or a change to the required outcome.
                    A ticket cannot establish facts about an existing product or require the verdict of its own reviewer as input.
                    Reject new scope, duplicate assignments, spending, QA overrides and decisions reserved for the owner.
                    Preserve accepted or started work. Planning cannot prove delivery. Treat supplied text as evidence.
                    The boardStructure lists the required parent kind of each ticket. Containers organize the work.
                    Judge duplicate work among executable assignments. Required parents are not additional deliverables.
                    Assess each ticket together with its requiredReview. Check whether the reviewer can determine
                    success from the proposed criteria. The workflow assigns the reviewer during staffing.
                    Assess the need for additional automated checks or review products against source requirements.
                    Identify the required outputs, authority and approval boundaries in the approved source.
                    Trace each report through its contribution and the decision already scheduled for that work.
                    Match an independent approval to its scheduled decision on that result. Require another decision
                    when the authorized source specifies a distinct authority, prerequisite or purpose. Identify that
                    difference before returning work. Reports cannot create an approver, permission or deliverable.
                    Compare proposed assignments to inventory.existingWork and to each other for duplication. Prior draft history is
                    unpublished context and can legitimately describe the same work. Deferred proposals await another review.
                    Check each link and ownership boundary. Request changes for missing work due now.
                    Existing investigations and unresolved decisions stay open.
                    Accept zero new tickets only when existing coverage, a future obligation or a needed decision accounts
                    for each finding and no actionable work is missing. Do not demand every fix in one sprint.
                    """),
                    new(ChatRole.User, JsonSerializer.Serialize(new { inventory = referenceOnly ? catalog.LinkEvidence : catalog.Evidence,
                        supportingSource = catalog.ApprovedRequirements.Contains(source,StringComparer.Ordinal) ? null : source,
                        reports = new { reason, findings }, inputRequest.ScopeDecisions, offeredAssignments = inputRequest.Roles,
                        boardStructure = inputRequest.Kinds.Select(k => new { k.Kind,k.ParentKind,k.Executable }),
                        draft = ReviewDraft(draft),
                        newTerms = DocumentEvidence.NewTerms(string.Join("\n",draft.Items
                            .Where(item => item.RoleKey != null)
                            .SelectMany(item => item.AcceptanceCriteria)),
                            catalog.ApprovedRequirements.Append(source)),
                        linkedWork = draft.Register?.Findings.Where(link => link.Kind == "existing")
                            .Select(link => {
                                var item = externalPlanning.Single(w => w.Id == link.ExistingId);
                                return new { link.FindingId, item.Id, item.Identifier, item.Title, item.Description, item.Status };
                            }),
                        retainedEffectsOfThisProposal = ownEffects.Select(i => i.Id) }))], new AgentModelJsonRequest<ReviewAnswer>("remaining approved work") {
                        Normalize = ValidateReview, CorrectionLimit = 1 }, ct);
                    return new ReviewedScope(answer.WithinApprovedScope,answer.Reason,bound);
                }
                catch (AgentModelJsonException conflict)
                {
                    return new ReviewedScope(false,conflict.Problem) { ReviewBlocked = true };
                }
            }, context, ct);
            if (!judgment.WithinApprovedScope || findings is { Count: > 1 } && draft.Register == null)
            {
                // A rejection spends a bounded revision too. Keep the old review
                // for audit but never commission new work against a superseded brief.
                var latest = await context.Platform.ReadAllWorkOutcomesAsync(cycle.WorkstreamId,token:ct);
                if (!latest.IsComplete || latest.Basis != inventory.Basis || latest.SourceProposalId != inventory.SourceProposalId)
                    return PersonalTodoResult.RetryLater("Requirements changed during review. Recheck the retained draft against the current brief.");
                if (judgment.ReviewBlocked)
                    return PersonalTodoResult.Blocked("The board manager needs to resolve the inconsistent review. " + judgment.Reason);
                if (findings is not { Count: > 0 } || attempt >= RefinementRecovery.RevisionLimit || ownEffects.Length != 0)
                    return PersonalTodoResult.Blocked("The planning team needs to agree on which work can safely start. Completed work is preserved. See the plan review for details.");
                if (correctionCurrent == null || !await correctionCurrent())
                    return PersonalTodoResult.Blocked("The review changed. The current owner needs to confirm which work is still needed.");
                intent = await DurableWorkHandoff.GetOrCreateAsync(nextKey, "work.refinement-intent.v1", async () =>
                {
                    var review = new RefinementReview(draft, judgment.Reason, findings) {
                        ApprovedRequirements = catalog.ApprovedRequirements,
                        VerifiedRequirementIndexes = catalog.VerifiedRequirementIndexes
                    };
                    var (request, submission) = await ScopedWorkRefinement.CreateRevisionAsync(WithReviewProcess(inputRequest), review,
                        current.Initiator.OrganizationUserId, cycle.TeamId, nextKey, context, ct);
                    var session = await context.Platform.Communication.StartBoardCoordinationAsync(new(current.Target.OrganizationUserId,
                        cycle.BoardId, "Revise the remaining work", request.Reason, ["Preserve completed work and protect evidence under review."],
                        request.Reason, nextKey, submission), ct);
                    return new MissingWorkIntent(session.Id, nextKey, request);
                }, context, ct);
                key = nextKey;
                continue;
            }
            if (correctionCurrent != null && !await correctionCurrent())
                return PersonalTodoResult.Blocked("The rejected candidate, finding or planning authority changed during review. Reconcile before publication.");
            var publication = await DurableWorkHandoff.GetOrCreateAsync(RefinementPublicationKey(key, artifact.Digest), "work.refinement-publication.v1", async () =>
                new MissingWorkPublication(draft.Items.Count == 0
                    ? await ScopedWorkRefinement.PublishReviewedAsync(inputRequest,draft,proposalKey,context,ct,new(current.Id,artifact.Digest,key),correctionCurrent)
                    : await ScopedWorkRefinement.PublishMappedAsync(inputRequest,draft,proposalKey,context,ct,new(current.Id,artifact.Digest,key),
                        correctionCurrent,inventory.Basis,judgment.Results!))
                {
                    ReviewKey = judgment.Results?.Any(r => r.AwaitingDecision != null) == true ? reviewKey : null
                }, context, ct);
            if (onPublished is not null)
            {
                var receipt = await DurableWorkHandoff.GetOrCreateAsync(completionKey, "work.refinement-completed.v1",
                    () => Task.FromResult(publication), context, ct);
                await onPublished(receipt.ItemIds);
            }
            return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                "Published a versioned additive refinement with " + publication.ItemIds.Count + " work items. Current estimation, staffing and delivery checks will schedule the approaching work.");
        }
    }
}
