using CrosswiredStudios.VideoGame.AgentKit;
using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;
using CSweet.Agent.SDK.VideoGame.Contracts;
using Microsoft.Extensions.AI;
using System.Text.Json;
using System.Reflection;
using CrosswiredStudios.VideoGame.ProductionReview;
using CrosswiredStudios.VideoGame.PitchCollaboration;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent : VideoGameManagerAgentBase, IPersonalTodoClaimPolicy
{
    protected override string ManagementResponsibility => "production oversight";

    internal const int DefaultContextWindowTokens = 256_000;
    internal const int DefaultOutputTokens = 128_000;
    private const int MinimumOutputTokens = 2_048;
    private const string VisionBriefArtifactType = "creative-direction.game-vision-brief.v1";
    private const string VisionAcknowledgementArtifactType = "video-game.production.game-vision-acknowledgement.v1";
    public override string AgentId => "com.csweet.video-game-producer";
    private const string PlanningCommitmentPrefix = "producer-planning:";
    private const string LegacyHiringWait = "The initial Technical Director, engineering, and QA coverage proposal is awaiting hiring. Team-board planning starts after technical leadership is hired.";
    internal const string InitialHiringWait = "Planning staffing: ";
    internal const string PlanningRecoveryMarker = "Producer planning recovery generation 4";
    private const string EstimationCommitmentPrefix = "producer-estimation:";
    private const string SchedulingWait = "Sprint scheduling awaits the manager's direction for ";
    private const string SprintReadinessCommitmentPrefix = "producer-readiness:";
    private const string StaffingGapCommitmentPrefix = "producer-staffing-gap:";
    private static readonly TimeSpan CoordinationReviewDelay = TimeSpan.FromMinutes(15);
    // The fallback timer covers a missed collaborator wake. When the Producer itself owns the next step,
    // nothing else will wake the commitment, so it continues promptly instead of idling for the fallback.
    private static readonly TimeSpan OwnNextStepDelay = TimeSpan.FromMinutes(1);
    // Bind runtime identity to the build, never to a separately maintained literal or a mutable manifest.
    public override string Version => BuildVersion;
    private static readonly string BuildVersion = typeof(SpecialistAgent).Assembly
        .GetCustomAttributes<System.Reflection.AssemblyMetadataAttribute>()
        .Single(attribute => attribute.Key == "CSweetAgentVersion").Value
        ?? throw new InvalidOperationException("The agent build version is missing.");
    protected override AgentConfigurationBuilder Configure(AgentConfigurationBuilder builder) =>
        base.Configure(builder)
            .Number("maxContextWindowTokens", "Maximum context-window tokens", required: true,
                description: "Planning ceiling for Producer model requests; set this no higher than the selected model's real context window.",
                minimum: 32_769, step: 1_000,
                defaultValue: DefaultContextWindowTokens)
            .Number("maxOutputTokens", "Maximum output tokens", required: true,
                description: "Budget for each Producer model response, including reasoning. Set this within the selected model and provider's supported limits.",
                minimum: MinimumOutputTokens, step: 1_000,
                defaultValue: DefaultOutputTokens,
                lessThanFieldKey: "maxContextWindowTokens");

    internal static int ResolveOutputTokens(AgentSettings settings)
    {
        var contextWindow = Math.Max(settings.GetInt32("maxContextWindowTokens", DefaultContextWindowTokens),
            MinimumOutputTokens + 1);
        var output = Math.Max(settings.GetInt32("maxOutputTokens", DefaultOutputTokens),
            MinimumOutputTokens);
        return Math.Min(output, contextWindow - 1);
    }

    protected override ChatOptions? ResponseOptions() =>
        new() { MaxOutputTokens = ResolveOutputTokens(Settings) };
    protected override string RoleKey => "game-producer";
    protected override string ArtifactTypeKey => "video-game.production-plan.v1";
    protected override string RolePrompt => CSweet.Agent.SDK.DeliveryInstructions.Overview + "\n" + "You are the shared Video Game Producer for the business portfolio, reporting to the Video Game Director. Manage each authorized project's delivery, boards, sprints, dependencies, staffing evidence and risks independently. Hired AI agents can take assigned work across projects without a calendar allocation. Use the exact CEO-approved pitch and Director-reviewed creative and production documents. Collaborate with the Creative Director as a peer. Propose justified staffing to the Director and supply attributed portfolio evidence for Director-owned CEO updates. Never invent pitch approval or absorb creative, technical or QA authority.";

    public override async Task<AgentCoordinationTurnResult> HandleCoordinationTurnAsync(
        AgentCoordinationTurnRequest request,
        AgentRuntimeContext context,
        CancellationToken cancellationToken)
    {
        if (request.Transcript.LastOrDefault()?.Artifact?.Type == DemoFeedbackType)
            return await ReceiveDemoFeedbackAsync(request, context, cancellationToken);
        if (ScopedWorkRefinement.IsReply(request)) return await ScopedWorkRefinement.ReceiveAsync(request, context, cancellationToken);
        if (WorkContributions.IsReply(request))
        {
            if (request.Transcript.Any(t => t.SpeakerOrganizationUserId == request.Self.OrganizationUserId &&
                t.Artifact?.Type == WorkContributions.RequestType && (t.Artifact.Key.StartsWith("review-advice:", StringComparison.Ordinal) ||
                    t.Artifact.Key.StartsWith("qa-investigation:", StringComparison.Ordinal) ||
                    t.Artifact.Payload.Deserialize<WorkContributionRequest>(AcceptanceJson)?.Retry is { } retry && retry.IsValid() ||
                    t.Artifact.Key.StartsWith("retained:", StringComparison.Ordinal))))
            {
                var result = await WorkContributions.ReceiveAsync(request, context, cancellationToken);
                if (result.Disposition == "Completed" && request.BoardSource?.BoardId is Guid boardId)
                {
                    var board = await context.Platform.Work.ReadBoardAsync(boardId, cancellationToken);
                    await EscalateDecisionBlockersAsync(board.Board, context, cancellationToken);
                }
                return result;
            }
            if (request.Transcript.Any(t => t.SpeakerOrganizationUserId == request.Self.OrganizationUserId &&
                t.Artifact?.Type == WorkContributions.RequestType && t.Artifact.Key.StartsWith("demo-advice:", StringComparison.Ordinal)))
                return await ReceiveDemoAdviceAsync(request, context, cancellationToken);
            var advice = await WorkContributions.InterpretAsync(request, context, AdviceModel, cancellationToken);
            return advice is null
                ? AgentCoordinationTurnResult.Blocked("Planning advice needs the expected specialist's complete answer and current accepted project sources.")
                : AgentCoordinationTurnResult.Completed("Scoped planning advice received for reconciliation. Existing scope, staffing and execution approvals remain authoritative.");
        }
        if (request.Transcript.Any(t => t.SpeakerOrganizationUserId == request.Counterpart.OrganizationUserId &&
            t.Artifact?.Type == WorkContributions.RequestType))
            return await WorkContributions.ExecuteAsync(request, context,
                new AgentLlmSelection(Settings.GetGuid("llmProviderId") ?? throw new InvalidOperationException("Configure the Producer planning provider."), Settings.GetString("llmModel")),
                RolePrompt, ResponseOptions(), cancellationToken);
        if (request.Transcript.Any(x => x.Artifact?.Type == "video-game.project-foundation.request.v1"))
            return await ProposeProjectFoundationAsync(request, context, cancellationToken);
        if (request.Transcript.Any(x => x.SpeakerOrganizationUserId == request.Self.OrganizationUserId && x.Artifact?.Type == ProjectDeliveryPlanning.RequestType))
        {
            var reply = request.Transcript.LastOrDefault(x => x.SpeakerOrganizationUserId == request.Counterpart.OrganizationUserId);
            if (request.WorkContext?.WorkstreamId is { } deliveryProject)
                await EnsureManagerDeliveryAsync(await context.Platform.ReadWorkstreamAsync(new(deliveryProject), cancellationToken), context, cancellationToken);
            return reply?.Artifact?.Type == ProjectDeliveryPlanning.ProposalType
                ? AgentCoordinationTurnResult.Completed("Technical plan received. The durable delivery commitment will validate and populate it.")
                : AgentCoordinationTurnResult.Blocked(reply?.Content ?? "The technical plan is not available.");
        }
        if (IsOwnEstimateInvitation(request))
        {
            var estimate = await base.HandleCoordinationTurnAsync(request, context, cancellationToken);
            return estimate.Disposition == "Completed" && estimate.Artifact is not null
                ? AgentCoordinationTurnResult.Continue(estimate.Content, estimate.Artifact)
                : estimate;
        }
        if (request.SourceKind == "Board" && request.Transcript.Any(x =>
            x.SpeakerOrganizationUserId == request.Self.OrganizationUserId &&
            IsPlanningRequest(x.Artifact?.Type)))
            return HandlePlanningReply(request);
        return await RefinePitchAsync(request, context, cancellationToken);
    }

    private async Task<AgentCoordinationTurnResult> AcceptRefinedHandoffAsync(
        AgentCoordinationTurnRequest request, AgentRuntimeContext context,
        CrosswiredStudios.VideoGame.PitchCollaboration.PitchBrief pitchBrief, AgentCoordinationArtifact latest,
        ArtifactDocument refinedDocument, ArtifactRevision refinedRevision,
        ArtifactDocument pitchDocument, ArtifactDocument gddDocument, CancellationToken cancellationToken)
    {
        var brief = pitchBrief.Vision;
        var workstreamId = request.WorkContext!.WorkstreamId;
        var artifactId = brief.HighLevelGddArtifactId!.Value;
        var revisionId = brief.HighLevelGddAcceptedRevisionId!.Value;
        var revision = gddDocument.Revisions.Single(x => x.Id == revisionId);
        // Legacy briefs contain source appendices. New briefs reference one project-owned source
        // evidence document, independently verified against the originals by the Director.
        var packageMembers = new List<ArtifactPackageMember>
        {
            new(refinedDocument.Id, 0, refinedDocument.DocumentType, refinedRevision.Id)
        };
        var acceptedReview = request.Transcript.Last(x => x.SpeakerOrganizationUserId == request.Self.OrganizationUserId &&
            x.Artifact?.Type == PitchProtocol.ReviewType).Artifact!.Payload.Deserialize<PitchReview>(PitchProtocol.Json)!;
        if (acceptedReview.SourceEvidence is { } sourceReference)
        {
            var sources = await ProductionSources.ReadAsync(sourceReference, workstreamId, request.WorkContext.TeamId!.Value, context, cancellationToken);
            if (sources.Revision.Status != "Accepted" || sources.Document.AcceptedRevisionId != sources.Revision.Id ||
                sources.Sources.Pitch != new ProductionSource(pitchDocument.Id, pitchBrief.PitchRevisionId, pitchBrief.PitchSha256, pitchDocument.DocumentType,
                    pitchDocument.Revisions.Single(x => x.Id == pitchBrief.PitchRevisionId).Content) ||
                sources.Sources.Gdd != new ProductionSource(gddDocument.Id, revision.Id, revision.ContentSha256, gddDocument.DocumentType, revision.Content))
                throw new InvalidOperationException("The exact accepted production sources are required before staffing.");
            packageMembers.Add(new(sources.Document.Id, 1, ProductionSources.DocumentType, sources.Revision.Id));
        }
        var planningPackage = await context.Platform.Artifacts.CreatePackageAsync(
            new CreateArtifactPackage("Approved game-production planning inputs",
                "video-game.production-planning-input.v1",
                packageMembers,
                $"producer-handoff-package:{workstreamId:N}:{refinedRevision.ContentSha256}"), cancellationToken);
        planningPackage = await context.Platform.Artifacts.SubmitPackageAsync(planningPackage.Id,
            $"producer-handoff-package-submit:{planningPackage.Id:N}:{planningPackage.Version}", cancellationToken);

        var stateStore = new RevisionSafeProjectState(context.Platform);
        _ = await stateStore.MergeAsync<ProducerOperatingState>(ProjectStateKeys.Portfolio("producer"),
            "com.csweet.video-game.producer-operating-state.v1", 1,
            current => (current ?? new ProducerOperatingState()) with
            {
                Phase = ProducerManagementPhase.ProductionPlanAndTeamReadiness,
                AcceptedVisionDigests = new Dictionary<Guid, string>(current?.AcceptedVisionDigests ??
                    new Dictionary<Guid, string>()) { [workstreamId] = brief.AcceptedPitchDigest },
                AcceptedHandoffs = new Dictionary<Guid, ProducerAcceptedHandoff>(current?.AcceptedHandoffs ??
                    new Dictionary<Guid, ProducerAcceptedHandoff>())
                {
                    [workstreamId] = new(workstreamId, refinedDocument.Id, refinedRevision.Id, refinedRevision.ContentSha256,
                        refinedRevision.ContentSha256, request.SessionId, planningPackage.Id, planningPackage.Version,
                        DateTimeOffset.UtcNow) { BriefReadyAt = refinedRevision.SubmittedAt ?? refinedRevision.CreatedAt }
                },
                PhaseCommitments = ["Maintain the production plan and prepare the team and board from the accepted vision."],
                UpdatedAt = DateTimeOffset.UtcNow
            },
            new Dictionary<string, string>
            {
                [revisionId.ToString("D")] = revision.ContentSha256,
                [request.SessionId.ToString("D")] = latest.Digest
            },
            $"producer-vision-ack:{workstreamId:N}:{refinedRevision.ContentSha256}", cancellationToken);

        // Completing the collaboration must leave executable planning work, even before the next attention review.
        var workstream = await context.Platform.ReadWorkstreamAsync(new ReadWorkstreamRequest(workstreamId), cancellationToken);
        if (request.WorkContext.TeamId is not { } teamId)
            return AgentCoordinationTurnResult.Blocked("The accepted brief requires a project team before staffing discovery can be scheduled.");
        _ = await EnsurePlanningCommitmentAsync(workstream, teamId, request.WorkContext.BoardId, request.SessionId,
            refinedRevision.ContentSha256, context, cancellationToken);

        var acknowledgement = new GameVisionAcknowledgement(
            brief.AcceptedPitchDigest, true, [], DateTimeOffset.UtcNow)
        {
            HighLevelGddArtifactId = artifactId,
            HighLevelGddAcceptedRevisionId = revisionId,
            HighLevelGddRevisionSha256 = revision.ContentSha256,
            PlanningPackageId = planningPackage.Id,
            PlanningPackageVersion = planningPackage.Version
        };
        return AgentCoordinationTurnResult.Completed(
            "We have refined the pitch into an accepted production brief. I have no remaining planning questions and will now prepare the workload-backed staffing proposal.",
            new AgentCoordinationArtifactSubmission(VisionAcknowledgementArtifactType, "1.0",
                brief.AcceptedPitchDigest, 1, true, JsonSerializer.SerializeToElement(acknowledgement)));
    }

    public override async Task<PersonalTodoResult> HandlePersonalTodoAsync(
        PersonalTodoItem item,
        AgentRuntimeContext context,
        CancellationToken cancellationToken)
    {
        if (item.CorrelationId?.StartsWith("producer-staffing-correction:", StringComparison.Ordinal) == true)
            return await ReconcileStaffingCorrectionAsync(item, context, cancellationToken);
        if(TrackedCollaboration.IsTrackingCard(item)) {
            if(!TrackedCollaboration.TryGetSessionId(item,out var sessionId))return PersonalTodoResult.Blocked("The contribution tracking reference is invalid.");
            var session=await context.Platform.Communication.ReadCoordinationAsync(sessionId,cancellationToken);
            if(session.Initiator.OrganizationUserId.ToString()!=context.Identity?.EmployeeId||session.BoardSource?.BoardId!=item.WorkContext?.BoardId)
                return PersonalTodoResult.Blocked("The contribution no longer binds this manager's board.");
            if (item.Title == "Receive planning reconciliation")
            {
                var portfolio = await context.Platform.ReadOperatingStateAsync<ProducerOperatingState>(ProjectStateKeys.Portfolio("producer"), cancellationToken);
                var reference = portfolio?.Payload.PlanningCycles.Values.SelectMany(c => c.PlanningReconciliations)
                    .SingleOrDefault(r => r.SessionId == sessionId);
                if (reference is { Active: false }) return PersonalTodoResult.Completed("The planning finding was resolved or superseded; its advice remains in the audit history.");
            }
            var complete=session.Status==AgentCoordinationStatuses.Completed&&session.Turns.Any(t=>t.SpeakerOrganizationUserId==session.Target.OrganizationUserId&&
                t.Artifact?.Type is WorkContributions.AnswerType or ScopedWorkRefinement.AnswerType or "video-game.game-design-consultation.v1");
            return await TrackedCollaboration.ReviewAsync(context,item,new(complete) {
                OutcomeSummary="Scoped advice is retained for the current planning assessment; it grants no approval or execution authority.",
                WaitingReason = item.Description ?? "The accountable agents are reconciling the planning responsibility." },cancellationToken);
        }
        if (item.CorrelationId?.StartsWith("producer-corrective-planning:",StringComparison.Ordinal)==true)
            return await ReconcileCorrectivePlanningAsync(item,context,cancellationToken);
        if (item.CorrelationId?.StartsWith("final-product-report:v1:", StringComparison.Ordinal) == true)
            return await ReconcileFinalReportAsync(item,context,cancellationToken);
        if (item.CorrelationId?.StartsWith(PendingScopeAmendmentPrefix, StringComparison.Ordinal) == true)
            return await ReconcilePendingScopeAmendmentAsync(item, context, cancellationToken);
        if (item.CorrelationId?.StartsWith(WorkflowRecoveryPrefix, StringComparison.Ordinal) == true)
            return await ReconcileWorkflowRecoveryAsync(item, context, cancellationToken);
        if (item.CorrelationId?.StartsWith(InputReviewPrefix, StringComparison.Ordinal) == true)
            return await ReconcileInputReviewAsync(item, context, cancellationToken);
        if (item.CorrelationId?.StartsWith(SprintRecoveryPrefix, StringComparison.Ordinal) == true)
            return await ReconcileSprintRecoveryAsync(item, context, cancellationToken);
        if (item.CorrelationId?.StartsWith(ManagerDeliveryPrefix, StringComparison.Ordinal) == true)
            return await ReconcileManagerDeliveryAsync(item, context, cancellationToken);
        if (item.CorrelationId?.StartsWith(RoleRepairPrefix, StringComparison.Ordinal) == true ||
            item.CorrelationId?.StartsWith(PlanningCommitmentPrefix, StringComparison.Ordinal) == true)
        {
            try { return await ReconcilePlanningAsync(item, context, cancellationToken); }
            catch (VerificationBlock error) { return PersonalTodoResult.Blocked($"{PlanningRecoveryMarker}: {error.Message}"); }
        }
        if (item.CorrelationId?.StartsWith(EstimationCommitmentPrefix, StringComparison.Ordinal) == true)
            return await ReconcileEstimatesAndQaReadinessAsync(item, context, cancellationToken);
        if (item.CorrelationId?.StartsWith(SprintReadinessCommitmentPrefix, StringComparison.Ordinal) == true)
            return await ReconcileSprintReadinessAsync(item, context, cancellationToken);
        if (item.CorrelationId?.StartsWith(StaffingGapCommitmentPrefix, StringComparison.Ordinal) == true)
        {
            if (item.WorkContext?.WorkItemId is not { } gapItem)
                return PersonalTodoResult.Blocked("Staffing follow-up requires an authoritative ticket.");
            var gapBoard = item.WorkContext.BoardId;
            if (gapBoard is null && item.WorkContext.WorkstreamId is { } gapWorkstream)
                gapBoard = (await context.Platform.Work.ListBoardsAsync(cancellationToken: cancellationToken))
                    .SingleOrDefault(x => x.WorkstreamId == gapWorkstream && !x.IsArchived)?.Id;
            if (gapBoard is null)
                return PersonalTodoResult.Blocked("Staffing follow-up requires the authoritative project board.");
            var ticket = (await context.Platform.Work.ReadBoardAsync(gapBoard.Value, cancellationToken)).Items
                .SingleOrDefault(x => x.Id == gapItem);
            if (ticket is null)
                return PersonalTodoResult.Blocked("The authoritative staffing-gap ticket no longer exists on the project board.");
            return HasStaffedExecution(ticket) && MissingDelegations(ticket).Count == 0 ? PersonalTodoResult.Completed("The existing ticket now has an eligible owner.")
                : PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay), "Waiting for the approved delivery coverage.");
        }
        return await TrackRetestAsync(item, context, cancellationToken) ?? PersonalTodoResult.Blocked(UnsupportedCommitment);
    }

    protected override async Task HandleManagerAttentionReviewAsync(
        AgentAttentionReviewContext review,
        AgentRuntimeContext context,
        CancellationToken cancellationToken)
    {

        if (review.TriggerCategory == "work.stage-stopped" && review.CorrelationId is Guid stoppedStage)
        {
            var managed = await context.Platform.Work.ListBoardsAsync(cancellationToken: cancellationToken);
            foreach (var board in managed.Where(b => !b.IsArchived && b.ManagerOrganizationUserId.ToString() == context.Identity?.EmployeeId))
                if (await RetryCorrectableDeliveryFailuresAsync(board, context, cancellationToken, stoppedStage)) return;
        }
        else if (review.Reason is AgentAttentionReasons.Startup or AgentAttentionReasons.Recovered or "configuration.changed")
        {
            // An installation update can follow a consumed stop event and a completed recovery card.
            // Rediscover the accepted outcome on currently managed active sprints before planning.
            var managed = await context.Platform.Work.ListBoardsAsync(cancellationToken: cancellationToken);
            var handled = false;
            foreach (var board in managed.Where(b => !b.IsArchived && b.ManagerOrganizationUserId.ToString() == context.Identity?.EmployeeId))
                handled |= await RetryCorrectableDeliveryFailuresAsync(board, context, cancellationToken, verificationOnly: true);
            if (handled) return;
        }
        await RecoverSubmittedProjectsAsync(context, cancellationToken);
        await RecoverDiscussionAsync(context, cancellationToken);
        var accepted = await context.Platform.ReadOperatingStateAsync<ProducerOperatingState>(
            ProjectStateKeys.Portfolio("producer"), cancellationToken);
        if (accepted is not null)
            await RequeuePlanningAfterDirectionAsync(accepted.Payload, context, cancellationToken);
        // Accepted commitments survive invocations; the host still filters them against current visibility.
        var portfolio = await context.Platform.ReadPortfolioAsync(
            new ReadPortfolioRequest(), cancellationToken);
        if (portfolio.Workstreams.Count == 0)
        {
            // No project yet means the next step is the manager's handoff; follow up rather than idle.
            // Follow-up is best effort: a failed message is retried by the next review and must not
            // fail the review itself.
            try { await FollowUpAwaitedHandoffAsync(review.OccurredAt, context, cancellationToken); }
            catch (PlatformCapabilityException) { }
            return;
        }
        var boards = await context.Platform.Work.ListBoardsAsync(cancellationToken: cancellationToken);
        var contributionReviews = boards.Where(b => !b.IsArchived && b.ManagerOrganizationUserId.ToString() == context.Identity?.EmployeeId)
            .Select(board => new Func<CancellationToken, Task>(ct => WorkIssueContributions.ReviewAsync(board.Id, context,
                (contribution, token) => AssessWorkIssueContributionAsync(contribution, context, token), ct)));
        var reviews = contributionReviews.Append(ContinuePlanningAsync);
        if (review.Reason == AgentAttentionReasons.Periodic)
            reviews = reviews.Append(async ct =>
            {
                foreach (var board in boards.Where(b => !b.IsArchived && b.WorkstreamId.HasValue && b.TeamId.HasValue &&
                    b.ManagerOrganizationUserId.ToString() == context.Identity?.EmployeeId))
                {
                    await RecoverDemoDecisionsAsync(board.WorkstreamId!.Value, context, ct);
                    await ConsiderPlayableDemoAsync(board, context, ct);
                }
            });
        await IndependentWork.RunAsync(reviews, cancellationToken);

        async Task ContinuePlanningAsync(CancellationToken planningToken)
        {
            await RecoverPendingScopeAmendmentsAsync(context, planningToken, boards);
            var snapshots = new List<ProducerMetricSnapshot>();
            var phases = new Dictionary<Guid, ProducerManagementPhase>();
            var commitments = new List<string>();
            var risks = new List<string>();

            foreach (var entry in portfolio.Workstreams)
            {
                var workstream = entry.Workstream;
                if (review.Reason is AgentAttentionReasons.Startup or AgentAttentionReasons.Recovered or
                    AgentAttentionReasons.Periodic or WorkstreamEventNames.ChangedV2
                    or WorkstreamEventNames.SprintChangedV1 or "configuration.changed" or "com.csweet.project-approval.decided.v1")
                {
                    var progress = await ReconcileLifecycleAsync(entry, context, planningToken);
                    workstream = progress.Project;
                    if (progress.Risk != null) risks.Add(progress.Risk);
                }
                if (review.Reason is AgentAttentionReasons.Startup or AgentAttentionReasons.Recovered or AgentAttentionReasons.Periodic
                    or WorkstreamEventNames.ChangedV2 or WorkstreamEventNames.WorkItemChangedV1 or WorkstreamEventNames.SprintChangedV1
                    or WorkstreamEventNames.ExecutionChangedV1 or WorkDeliveryCapabilities.Changed or "sprint.completed"
                    or "configuration.changed" or "com.csweet.project-approval.decided.v1")
                {
                    var risk = await ReviewGatesAsync(entry with { Workstream = workstream }, context, planningToken);
                    if (risk != null) risks.Add(risk);
                }
                if (workstream.AccountableManagerOrganizationUserId.ToString() == context.Identity?.EmployeeId && !RecoveryProjects(context).Contains(workstream.Id))
                    await ReconcileDeliveryCorrectionAsync(workstream.Id, context, planningToken);
                var recoveryBoard = boards.SingleOrDefault(x => x.WorkstreamId == workstream.Id && !x.IsArchived);
                if (recoveryBoard is not null)
                    await QueueWorkflowRecoveryAsync(recoveryBoard, workstream.ProfileDefinitionDigest ?? "", context, planningToken);
                if (workstream.ProfileKey == "video-game-manager-brief.v1" && workstream.AccountableManagerOrganizationUserId.ToString() == context.Identity?.EmployeeId)
                {
                    _ = await EnsureManagerDeliveryAsync(workstream, context, planningToken, wake: review.Reason != AgentAttentionReasons.Periodic);
                    phases[workstream.Id] = ProducerPhaseResolver.Derive(workstream, entry.Gates);
                    var deliveryState = await context.Platform.ReadOperatingStateAsync<ManagerDeliveryState>(ManagerDeliveryPrefix + workstream.Id.ToString("N"), planningToken);
                    commitments.Add($"{workstream.Name}: {deliveryState?.Payload.LastStatus ?? "Delivery setup is queued."}");
                    var deliveryBoard = boards.SingleOrDefault(x => x.WorkstreamId == workstream.Id && !x.IsArchived);
                    if (deliveryBoard is not null)
                    {
                        var deliveryMetrics = await context.Platform.Work.ReadFlowMetricsAsync(new(deliveryBoard.Id)
                            { TeamId = entry.ActiveTeam?.TeamId, WorkstreamId = workstream.Id, WindowStart = review.OccurredAt.AddDays(-28), WindowEnd = review.OccurredAt, CompletedSprintLimit = 6 }, planningToken);
                        snapshots.Add(new(workstream.Id, deliveryBoard.Id, deliveryMetrics.SourceRevision, deliveryMetrics.GeneratedAt,
                            deliveryMetrics.Team, deliveryMetrics.Principals, deliveryMetrics.ConditionCodes));
                        risks.AddRange(BuildMetricRisks(workstream.Name, deliveryMetrics));
                    }
                    continue;
                }
                phases[workstream.Id] = ProducerPhaseResolver.Derive(workstream, entry.Gates);
                var board = boards.SingleOrDefault(x => x.WorkstreamId == workstream.Id && !x.IsArchived);
                if (entry.ActiveTeam is not null &&
                    accepted?.Payload.AcceptedHandoffs.TryGetValue(workstream.Id, out var planningHandoff) == true)
                {
                    _ = await EnsurePlanningCommitmentAsync(workstream, entry.ActiveTeam.TeamId, board?.Id,
                        planningHandoff.CoordinationSessionId, planningHandoff.HandoffDigest, context, planningToken, planningHandoff.RevisionDigest);
                    await EnsureStaffingCorrectionCommitmentsAsync(workstream.Id, entry.ActiveTeam.TeamId, board?.Id, context, planningToken);
                    var staffingRoster = (await context.Platform.ReadTeamRosterAsync(
                        new TeamRosterV2Request(entry.ActiveTeam.TeamId, workstream.Id, 1, 100), planningToken)).Team;
                    if (staffingRoster is not null && SelectRoleMember(staffingRoster, VideoGameRoleKeys.TechnicalDirector) is not null)
                        board ??= await EnsureProductionBoardAsync(workstream, entry.ActiveTeam.TeamId, context, planningToken);
                }
                if (board is null)
                {
                    commitments.Add($"{workstream.Name}: complete documentation and initial hiring before the Technical Director and Producer plan the team board.");
                    continue;
                }

                await RetryCorrectableDeliveryFailuresAsync(board, context, planningToken);
                await EscalateDecisionBlockersAsync(board, context, planningToken);
                await ReviewBoardDeliveriesAsync(board, context, planningToken);

                if (!string.IsNullOrWhiteSpace(workstream.ProfileDefinitionDigest))
                {
                    _ = await context.Platform.Work.ConfigureProfileOrchestrationAsync(
                        new ConfigureProfileOrchestrationRequest(workstream.Id, board.Id, board.Revision,
                            workstream.ProfileDefinitionDigest,
                            $"producer-profile:{workstream.Id:N}:{workstream.ProfileDefinitionDigest}"), planningToken);
                }


                if (entry.ActiveTeam is not null &&
                    accepted?.Payload.AcceptedHandoffs.TryGetValue(workstream.Id, out var handoff) == true)
                {
                    var activeRoster = (await context.Platform.ReadTeamRosterAsync(
                        new TeamRosterV2Request(entry.ActiveTeam.TeamId, workstream.Id, 1, 100), planningToken)).Team;
                    if (activeRoster is not null)
                    {
                        await BindAvailableWorkAsync(board.Id, activeRoster, workstream.ProfileDefinitionDigest ?? string.Empty, context, planningToken);
                        if (accepted.Payload.PlanningCycles.TryGetValue(workstream.Id, out var reviewCycle))
                        {
                            await RecoverSprintReviewsAsync(reviewCycle, handoff, activeRoster, context, planningToken);
                            await ReconcileReturnedSprintRolesAsync(workstream.Id, board.Id, entry.ActiveTeam.TeamId,
                                activeRoster, context, planningToken);
                        }
                    }
                    _ = await EnsurePlanningCommitmentAsync(workstream, entry.ActiveTeam.TeamId, board.Id,
                        handoff.CoordinationSessionId, handoff.HandoffDigest, context, planningToken, handoff.RevisionDigest);
                }

                if (accepted?.Payload.PlanningCycles.TryGetValue(workstream.Id, out var blockedCycle) == true &&
                    accepted.Payload.AcceptedHandoffs.TryGetValue(workstream.Id, out var decisionHandoff) &&
                    blockedCycle.OutstandingAuthorityQuestions.Count > 0)
                    await EnsurePlanningDecisionsAsync(workstream.Id, board.Id,
                        blockedCycle.OutstandingAuthorityQuestions, decisionHandoff, context, planningToken);
                var metrics = await context.Platform.Work.ReadFlowMetricsAsync(new ReadWorkFlowMetricsRequest(board.Id)
                {
                    TeamId = entry.ActiveTeam?.TeamId,
                    WorkstreamId = workstream.Id,
                    WindowStart = review.OccurredAt.AddDays(-28),
                    WindowEnd = review.OccurredAt,
                    CompletedSprintLimit = 6
                }, planningToken);
                snapshots.Add(new ProducerMetricSnapshot(workstream.Id, board.Id, metrics.SourceRevision,
                    metrics.GeneratedAt, metrics.Team, metrics.Principals, metrics.ConditionCodes));
                risks.AddRange(BuildMetricRisks(workstream.Name, metrics));

                var sprints = await context.Platform.Work.ListSprintsAsync(board.Id, planningToken);
                if (sprints.Any(s => s.Status == "Active" && s.Sequence.HasValue))
                    await WakeCommittedEstimatesAsync(board.Id, sprints, context, planningToken);
                if (sprints.FirstOrDefault(x => x.Status == "Active") is { } active &&
                    accepted?.Payload.PlanningCycles.TryGetValue(workstream.Id, out var liveCycle) == true &&
                    liveCycle.BoardId == board.Id && liveCycle.WorkstreamId == workstream.Id &&
                    review.Reason is AgentAttentionReasons.Periodic or WorkstreamEventNames.ExecutionChangedV1 or "configuration.changed")
                    await PrepareSuccessorAsync(accepted.Payload, liveCycle, active.Id, context, planningToken);
                if (!sprints.Any(x => x.Status.Equals("Active", StringComparison.OrdinalIgnoreCase)))
                {
                    var planned = PlannedSprint(sprints);
                    if (planned is not null && planned.CapacityPoints > 0 && (await context.Platform.Work.ReadBoardAsync(board.Id, planningToken)).Items.Any(x => x.SprintId == planned.Id))
                    {
                        var planningRevision = (await context.Platform.Work.ReadBoardAsync(board.Id, planningToken))
                            .Items.Where(x => x.SprintId == planned.Id).Select(x => x.PlanningRevision).DefaultIfEmpty(0).Max();
                        _ = await EnsureCommitmentAsync(
                            $"{SprintReadinessCommitmentPrefix}{planned.Id:N}:{planningRevision}",
                            $"Preflight sprint {planned.Name}",
                            "Verify any required review, exact staffing and assignment evidence, estimates, dependencies, and the approved artifact package before starting execution.",
                            WorkPriorities.Critical,
                            new PersonalTodoWorkContext
                            {
                                WorkstreamId = workstream.Id,
                                TeamId = entry.ActiveTeam?.TeamId,
                                BoardId = board.Id,
                                SprintId = planned.Id,
                                SourceFingerprint = $"{planned.Revision}:{planningRevision}"
                            },
                            context, planningToken);
                    }
                    if (!(planned?.CapacityPoints > 0) &&
                             accepted?.Payload.PlanningCycles.TryGetValue(workstream.Id, out var planningCycle) == true &&
                             !string.IsNullOrWhiteSpace(planningCycle.ReconciledDigest))
                    {
                        var detail = await context.Platform.Work.ReadBoardAsync(board.Id, planningToken);
                        // A pending decision is work to track, not evidence that no work remains.
                        // The execution callback still enforces the planning-decision gate.
                        var estimateScope = PendingSprintCandidates(detail.Items, sprints);
                        if (estimateScope.Count > 0)
                        {
                            var nextSequence = PlanningSprintSequence(sprints);
                            _ = await EnsureCommitmentAsync(
                                SprintEstimationCorrelation(board.Id, planningCycle.ReconciledDigest, nextSequence),
                                $"Prepare candidate scope for Production Sprint {nextSequence}",
                                "Estimate draft work, reconcile the actual roster, then assess readiness for the staffed scope.",
                                WorkPriorities.Critical,
                                new PersonalTodoWorkContext
                                {
                                    WorkstreamId = workstream.Id,
                                    TeamId = entry.ActiveTeam?.TeamId,
                                    BoardId = board.Id,
                                    SourceFingerprint = planningCycle.ReconciledDigest
                                }, context, planningToken, estimateScope: estimateScope);
                        }
                    }
                }
            }

            var personalDirectory = await context.Platform.PersonalTodo.ListAsync(planningToken);
            await PrioritizeCommitmentsAsync(personalDirectory, context, planningToken);
            personalDirectory = await context.Platform.PersonalTodo.ListAsync(planningToken);
            var personalItems = personalDirectory.Boards
                .Where(x => x.OwnerOrganizationUserId == personalDirectory.CurrentOrganizationUserId)
                .SelectMany(x => x.Items).Where(x => x.ArchivedAt is null &&
                    x.Status is not PersonalTodoStatuses.Completed).ToList();
            var personalSnapshot = new ProducerCommitmentSnapshot(
                personalItems.Count,
                personalItems.Count(x => x.Status == PersonalTodoStatuses.Ready),
                personalItems.Count(x => x.Status == PersonalTodoStatuses.Running && x.Wait is null),
                personalItems.Count(x => x.Status == PersonalTodoStatuses.Blocked),
                personalItems.Count(x => x.Wait is not null),
                personalItems.Count(x => review.OccurredAt - x.CreatedAt >= TimeSpan.FromDays(7)));

            var prior = await context.Platform.ReadOperatingStateAsync<ProducerOperatingState>(
                ProjectStateKeys.Portfolio("producer"), planningToken);
            var weeklyDigestDue = ShouldPublishWeekly(prior?.Payload.LastWeeklyDigestAt, review.OccurredAt);
            var risksChanged = !risks.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(
                (prior?.Payload.OpenRisks ?? []).OrderBy(x => x, StringComparer.Ordinal));
            var stateStore = new RevisionSafeProjectState(context.Platform);
            var written = await stateStore.MergeAsync<ProducerOperatingState>(ProjectStateKeys.Portfolio("producer"),
                "com.csweet.video-game.producer-operating-state.v1", 1,
                current => new ProducerOperatingState
                {
                    Phase = phases.Count == 0 ? ProducerManagementPhase.HandoffAndCharterValidation : phases.Values.Min(),
                    WorkstreamPhases = phases,
                    AcceptedVisionDigests = current?.AcceptedVisionDigests ?? new Dictionary<Guid, string>(),
                    AcceptedHandoffs = current?.AcceptedHandoffs ?? new Dictionary<Guid, ProducerAcceptedHandoff>(),
                    PlanningCycles = current?.PlanningCycles ?? new Dictionary<Guid, ProducerPlanningCycleState>(),
                    MetricSnapshots = snapshots,
                    OpenRisks = risks.Distinct(StringComparer.Ordinal).ToList(),
                    PhaseCommitments = commitments,
                    DecisionFingerprints = current?.DecisionFingerprints ?? [],
                    PersonalCommitments = personalSnapshot,
                    LastWeeklyDigestAt = ShouldPublishWeekly(current?.LastWeeklyDigestAt, review.OccurredAt)
                        ? review.OccurredAt : current?.LastWeeklyDigestAt,
                    UpdatedAt = review.OccurredAt
                },
                snapshots.ToDictionary(x => x.BoardId.ToString("D"), x => x.SourceRevision),
                $"producer-attention:{review.ReviewId:N}", planningToken);
            if (weeklyDigestDue || risksChanged)
                _ = await context.Platform.InvokeAsync<ManagementStatusReport, JsonElement>(
                    "platform.management.status-report.v1",
                    BuildManagementReport(Guid.NewGuid(), null, written.Payload), planningToken);
        }
    }

    protected override async Task<AgentWorkResult> ExecuteCapabilityCoreAsync(
        AgentCapabilityRequest request,
        AgentRuntimeContext context,
        CancellationToken cancellationToken)
    {
        if (request.Capability == ProjectPipelineCapabilities.Coordinate)
            return await CoordinateRecoveryAsync(DeserializePayload<CoordinatePipelineRecovery>(request.Arguments), context, cancellationToken);
        if (request.Capability == WorkManagementCapabilityNames.ExecutionRun)
        {
            var assignment = DeserializePayload<WorkExecutionAssignment>(request.Arguments);
            if (assignment is not null && ArtifactDeliveryReview.Supports(assignment))
                return await ArtifactDeliveryReview.ExecuteAsync(await WithSubmissionEvidenceAsync(assignment, context, cancellationToken), context,
                    context.CreateChatClient(new AgentLlmSelection(Settings.GetGuid("llmProviderId") ?? throw new InvalidOperationException("Configure an evidence review provider."), Settings.GetString("llmModel"))), cancellationToken);
            if (ProjectDeliveryReview.Supports(assignment) && assignment!.StageKey == "merge-decision")
                return await ProjectDeliveryReview.ExecuteAsync(assignment, context,
                    context.CreateChatClient(new AgentLlmSelection(Settings.GetGuid("llmProviderId") ?? throw new InvalidOperationException("Configure a review provider."), Settings.GetString("llmModel"))), true, cancellationToken);
        }
        if (request.Capability != ManagementCapabilities.CheckIn)
            return await base.ExecuteCapabilityCoreAsync(request, context, cancellationToken);
        var checkIn = DeserializePayload<ManagementCheckInRequest>(request.Arguments);
        if (checkIn is null) return AgentWorkResult.Failure("A management check-in request is required.");
        var state = await context.Platform.ReadOperatingStateAsync<ProducerOperatingState>(
            ProjectStateKeys.Portfolio("producer"), cancellationToken);
        var payload = state?.Payload ?? new ProducerOperatingState();
        var report = BuildManagementReport(checkIn.CycleId, checkIn.RequestId, payload);
        var forecasts = new List<string>();
        foreach (var boardId in payload.MetricSnapshots
                     .Where(x => checkIn.WorkstreamIds.Count == 0 || checkIn.WorkstreamIds.Contains(x.WorkstreamId))
                     .Select(x => x.BoardId).Distinct())
        {
            try
            {
                var current = await context.Platform.Work.ReadSprintReportAsync(boardId, cancellationToken);
                if (current.ActiveForecast is not { RemainingPoints: > 0 } forecast) continue;
                var timing = forecast is { EarliestCompletionAt: { } start, LatestCompletionAt: { } end }
                    ? $"Estimated finish {start.UtcDateTime:MMM d HH:mm} – {end.UtcDateTime:MMM d HH:mm} UTC."
                    : "No finish estimate yet.";
                forecasts.Add($"{forecast.SprintName} · {timing} {forecast.Basis}");
            }
            catch (PlatformCapabilityException e) when (e.Code is PlatformCapabilityErrorCode.Denied
                or PlatformCapabilityErrorCode.NotFound or PlatformCapabilityErrorCode.Unavailable)
            {
                // Optional timing evidence must not prevent a check-in.
            }
        }
        if (forecasts.Count > 0)
            report = report with
            {
                InProgress = [.. report.InProgress, .. forecasts],
                Markdown = report.Markdown + Environment.NewLine + string.Join(Environment.NewLine, forecasts.Select(x => $"- {x}"))
            };
        return AgentWorkResult.Success(report);
    }

    protected override async Task HandleManagerEventAsync(
        AgentEventEnvelope message,
        AgentRuntimeContext context,
        CancellationToken cancellationToken)
    {
        if (message.EventType is WorkstreamEventNames.GateDecidedV1 or WorkstreamEventNames.EvaluationCompletedV1
            or WorkstreamEventNames.ArtifactPackageDecidedV1 or WorkstreamEventNames.ArtifactRevisionDecidedV1
            or WorkstreamEventNames.BuildPublishedV1 or WorkstreamEventNames.ValidationCompletedV1
            or WorkstreamEventNames.ReleaseReadinessChangedV1)
        {
            if (message.Data.Deserialize<GenericResourceEvent>(JsonSerializerOptions.Web)?.Context?.WorkstreamId is Guid id)
            {
                var portfolio = await context.Platform.ReadPortfolioAsync(new([id]), cancellationToken);
                if (portfolio.Workstreams.SingleOrDefault(p => p.Workstream.Id == id) is { } entry)
                {
                    var progress = await ReconcileLifecycleAsync(entry, context, cancellationToken);
                    await ReviewGatesAsync(entry with { Workstream = progress.Project }, context, cancellationToken);
                }
            }
            if (message.EventType == WorkstreamEventNames.GateDecidedV1) return;
        }
        if (message.EventType == WorkstreamEventNames.SprintChangedV1 &&
            message.Data.Deserialize<GenericResourceEvent>(JsonSerializerOptions.Web) is { AggregateType: "Sprint", Context.WorkstreamId: Guid projectId,
                Context.BoardId: Guid boardId } sprintChange)
        {
            if (sprintChange.Action == "started")
            {
                var portfolio = await context.Platform.ReadOperatingStateAsync<ProducerOperatingState>(
                    ProjectStateKeys.Portfolio("producer"), cancellationToken);
                if (portfolio?.Payload.PlanningCycles.TryGetValue(projectId, out var cycle) == true &&
                    cycle.BoardId == boardId && cycle.WorkstreamId == projectId)
                    await PrepareSuccessorAsync(portfolio.Payload, cycle, sprintChange.AggregateId, context, cancellationToken);
                return;
            }
            var stored = await context.Platform.ReadOperatingStateAsync<ReviewReceipt>($"game-sprint-review-v2:{projectId:N}:{sprintChange.AggregateId:N}", cancellationToken);
            if (stored != null && (await context.Platform.Work.ListBoardsAsync(cancellationToken: cancellationToken)).Any(b =>
                b.Id == boardId && b.WorkstreamId == projectId && !b.IsArchived && b.ManagerOrganizationUserId.ToString() == context.Identity?.EmployeeId))
            {
                var completed = (await context.Platform.Work.ListSprintsAsync(boardId, cancellationToken))
                    .SingleOrDefault(s => s.Id == sprintChange.AggregateId && s.Status == "Completed");
                if (completed != null) await PublishSprintReviewAsync(projectId, boardId, completed, stored.Payload, context, cancellationToken);
            }
        }
        if (message.EventType is WorkstreamEventNames.ArtifactRevisionDecidedV1 or WorkstreamEventNames.ArtifactPackageDecidedV1)
        {
            var revision = message.Data.Deserialize<GenericResourceEvent>(JsonSerializerOptions.Web);
            if (revision?.Context.WorkstreamId is Guid project)
                await RecoverDemoDecisionsAsync(project, context, cancellationToken);
            return;
        }
        if (message.EventType is WorkstreamEventNames.BuildPublishedV1 or WorkstreamEventNames.EvaluationCompletedV1 or ProjectPipelineCapabilities.Changed)
        {
            var hint = message.Data.Deserialize<GenericResourceEvent>(JsonSerializerOptions.Web);
            if (hint?.Context.WorkstreamId is not { } project) return;
            foreach (var board in (await context.Platform.Work.ListBoardsAsync(cancellationToken: cancellationToken))
                .Where(b => b.WorkstreamId == project && b.TeamId.HasValue && !b.IsArchived &&
                    b.ManagerOrganizationUserId.ToString() == context.Identity?.EmployeeId))
                await ConsiderPlayableDemoAsync(board, context, cancellationToken);
            return;
        }
        if (message.EventType == TicketConversations.Discussion.Changed)
        {
            await TicketConversations.Discussion.HandleAsync(message, context, ct => DiscussionClientAsync(context, ct), cancellationToken);
            if (message.Data.Deserialize<TicketConversations.Discussion.Hint>(JsonSerializerOptions.Web) is { RequiresResponse: false } hint &&
                (await context.Platform.Work.ListBoardsAsync(cancellationToken: cancellationToken)).SingleOrDefault(b =>
                    b.Id == hint.BoardId && !b.IsArchived && b.ManagerOrganizationUserId.ToString() == context.Identity?.EmployeeId) is { } managed &&
                await RetryCorrectableDeliveryFailuresAsync(managed, context, cancellationToken, discussionItem: hint.ItemId)) return;
            await HandleAttentionReviewAsync(new AgentAttentionReviewContext(message.EventId, message.OccurredAt,
                message.OccurredAt.AddMinutes(5), message.EventType), context, cancellationToken);
            return;
        }
        if (message.EventType == CommunicationEvents.MessageReceived)
        {
            await HandleManagerMessageAsync(message, context, cancellationToken);
            return;
        }
        if (message.EventType == AgentLifecycleEvents.Onboarded)
        {
            await HandleOnboardedAsync(message, context, cancellationToken);
            return;
        }
        if (message.EventType == WorkstreamEventNames.DecisionDecidedV1 &&
            message.Data.Deserialize<GenericResourceEvent>(JsonSerializerOptions.Web) is { Context.WorkstreamId: { } demoProject } direction &&
            await ContinueDemoDecisionAsync(demoProject, direction.AggregateId, context, cancellationToken)) return;
        if (message.EventType == WorkstreamEventNames.DecisionDecidedV1 &&
            await ContinueStoppedWorkDecisionAsync(message, context, cancellationToken)) return;
        if (message.EventType is ResourceCapabilities.Changed or "com.csweet.project-approval.decided.v1" or "com.csweet.workforce.changed.v1" or "com.csweet.hiring-recommendation.fulfilled.v1" or
            "com.csweet.workstream.changed.v2" or "com.csweet.work.item.changed.v1" or WorkIssueEvents.Changed or
            "sprint.completed" or WorkstreamEventNames.DecisionDecidedV1 or WorkstreamEventNames.SprintChangedV1 or
            WorkstreamEventNames.ExecutionChangedV1 or WorkDeliveryCapabilities.Changed or SourceControlEvents.RepositoryProvisioningChanged or ManagementEvents.ResourceChangeDecided or
            "com.csweet.workstream.project-setup.v1")
        {
            await HandleAttentionReviewAsync(new AgentAttentionReviewContext(message.EventId, message.OccurredAt, message.OccurredAt.AddMinutes(5), message.EventType), context, cancellationToken);
            if (message.EventType != "sprint.completed") return;
        }
        if (message.EventType != ManagementEvents.ReviewDue && message.EventType != "sprint.completed" &&
            message.EventType != ManagementEvents.ResourceChangeDecided)
            return;
        var state = await context.Platform.ReadOperatingStateAsync<ProducerOperatingState>(
            ProjectStateKeys.Portfolio("producer"), cancellationToken);
        if (state is null) return;
        var cycleId = message.EventType == ManagementEvents.ReviewDue
            ? message.Data.Deserialize<ManagementReviewDueEvent>()?.CycleId ?? message.EventId
            : message.EventId;
        _ = await context.Platform.InvokeAsync<ManagementStatusReport, JsonElement>(
            "platform.management.status-report.v1",
            BuildManagementReport(cycleId, null, state.Payload), cancellationToken);
    }

    internal static async Task<PersonalTodoItem> EnsurePlanningCommitmentAsync(
        WorkstreamDetail workstream, Guid teamId, Guid? boardId, Guid sessionId, string handoffDigest,
        AgentRuntimeContext context, CancellationToken cancellationToken, string? acceptedRevisionDigest = null)
    {
        var fingerprint = ProducerPolicyFingerprint.ForPlanning(
            workstream.Id, 0, workstream.ProfileDefinitionDigest ?? string.Empty, handoffDigest);
        // Events are only wake hints. Re-read the authorized roster on event and reconnect
        // discovery before releasing this specific hiring dependency.
        var roster = (await context.Platform.ReadTeamRosterAsync(
            new TeamRosterV2Request(teamId, workstream.Id, 1, 100), cancellationToken)).Team;
        var leadershipReady = roster is { Revision: > 0 } && Guid.TryParse(roster.TeamId, out var currentTeam) &&
            currentTeam == teamId && SelectRoleMember(roster, VideoGameRoleKeys.TechnicalDirector) is not null;
        var continuation = leadershipReady && boardId is { } continuationBoard
            ? await ReadProgressiveContinuationAsync(workstream.Id, continuationBoard, fingerprint, context, cancellationToken) : null;
        var correlation = $"{PlanningCommitmentPrefix}{workstream.Id:N}:{fingerprint}";
        var directory = await context.Platform.PersonalTodo.ListAsync(cancellationToken);
        var existing = directory.Boards.SelectMany(b => b.Items).SingleOrDefault(i => i.ArchivedAt is null && i.CorrelationId == correlation);
        ResourceChangeRequestResponse? review = null;
        if (existing is not null && Guid.TryParse(context.Identity?.EmployeeId, out var owner) &&
            Guid.TryParse(context.Identity.ManagerEmployeeId, out var manager))
        {
            var resources = await context.Platform.ReadResourceChangeContextAsync(cancellationToken);
            review = StaffingReviews.Latest(resources.Requests, owner, manager, teamId, workstream.Id,
                r => acceptedRevisionDigest is null || r.Evidence.Any(e => e.Kind == "scope-capability-gap" && e.SourceRevision == acceptedRevisionDigest));
        }
        var returned = StaffingReviews.NeedsRevision(review);
        var upgradeLegacyWait = returned && existing?.Wait is { Dependency: null };
        var contractChangedAt = existing?.Status == PersonalTodoStatuses.Blocked || upgradeLegacyWait
            ? await PlanningContractChangedAtAsync(workstream.Id, fingerprint, context, cancellationToken) : (DateTimeOffset?)null;
        if (returned && review!.DecidedAt > contractChangedAt.GetValueOrDefault()) contractChangedAt = review.DecidedAt;
        var referencedDecisionChanged = returned && existing?.Wait?.Dependency is { } dependency &&
            dependency.Kind == PersonalTodoDependencyKinds.ResourceChange && dependency.ResourceId == review!.Id &&
            dependency.ObservedVersion != review.Status;
        return await EnsureCommitmentAsync(
            correlation,
            "Reconcile scope, technical backlog and delivery staffing",
            "Use the accepted production brief to propose the smallest justified delivery team to the Video Game Director, reconcile technical feasibility, and publish provenance-bound planning work.",
            "High", new PersonalTodoWorkContext {
                WorkstreamId = workstream.Id, TeamId = teamId, BoardId = boardId,
                CoordinationSessionId = sessionId, SourceFingerprint = fingerprint
            }, context, cancellationToken, leadershipReady, continuation, dependencyChangedAt: contractChangedAt,
            resourceDependencyChanged: referencedDecisionChanged);
    }

    internal static string CommitmentIdempotencyKey(string correlationId)
    {
        var legacy = $"producer-commitment:{correlationId}";
        return legacy.Length <= 160 ? legacy : $"producer-commitment:{ProducerPolicyFingerprint.Digest(correlationId)}";
    }

    internal static async Task<PersonalTodoItem> EnsureCommitmentAsync(
        string correlationId,
        string title,
        string description,
        string priority,
        PersonalTodoWorkContext workContext,
        AgentRuntimeContext context,
        CancellationToken cancellationToken,
        bool hiringDependencyReady = false,
        ProgressiveContinuation? progressiveContinuation = null,
        bool scopeAmendmentReady = false,
        DateTimeOffset? dependencyChangedAt = null,
        bool resourceDependencyChanged = false,
        bool inputBoundaryReady = false, IReadOnlyList<WorkItem>? estimateScope = null)
    {
        var directory = await context.Platform.PersonalTodo.ListAsync(cancellationToken);
        var existing = directory.Boards.SelectMany(x => x.Items).FirstOrDefault(x =>
            x.ArchivedAt is null && string.Equals(x.CorrelationId, correlationId, StringComparison.Ordinal));
        if (existing?.Status == PersonalTodoStatuses.Completed && estimateScope is { Count: > 0 } &&
            correlationId.StartsWith(EstimationCommitmentPrefix, StringComparison.Ordinal))
        {
            // A completed empty pass is not a receipt for later published tickets.
            var family = EstimateFamily(correlationId, estimateScope);
            var legacy = LegacyEstimate(correlationId, estimateScope);
            correlationId = family + ProducerPolicyFingerprint.Digest(RefinementRecovery.CandidateKey(estimateScope));
            var cards = directory.Boards.SelectMany(x => x.Items).Where(x => x.ArchivedAt == null &&
                x.OwnerOrganizationUserId == directory.CurrentOrganizationUserId).ToArray();
            // Binding a ticket to an author changes its planning revision. Its existing owner
            // re-reads the board on every wake and already owns this exact ticket set.
            existing = cards.FirstOrDefault(x => x.Status is PersonalTodoStatuses.Ready or PersonalTodoStatuses.Running &&
                x.CorrelationId?.StartsWith(family, StringComparison.Ordinal) == true) ??
                cards.FirstOrDefault(x => x.CorrelationId == correlationId || x.CorrelationId == legacy);
            if (existing?.CorrelationId is string retainedKey) correlationId = retainedKey;
        }
        if (existing is not null)
        {
            if (correlationId.StartsWith(InputReviewPrefix, StringComparison.Ordinal))
            {
                if (!inputBoundaryReady || existing.Status != PersonalTodoStatuses.Running ||
                    existing.Wait?.Reason != AwaitingInputBoundary || existing.WorkContext != workContext) return existing;
                resourceDependencyChanged = true;
            }
            var prerequisiteCleared = progressiveContinuation is { Fingerprint: not null, PrerequisiteCompleted: true };
            var acceptanceCleared = progressiveContinuation?.Fingerprint is not null &&
                existing.Status == PersonalTodoStatuses.Running && existing.Wait is { } acceptanceWait &&
                (acceptanceWait.Reason.StartsWith("The current increment", StringComparison.Ordinal) ||
                 acceptanceWait.Reason.StartsWith("The detailed increment", StringComparison.Ordinal));
            if (progressiveContinuation is not null && existing.Status == PersonalTodoStatuses.Blocked &&
                existing.BlockReason?.StartsWith("Repeated issue:", StringComparison.Ordinal) == true &&
                existing.BlockReason.Contains("execution stopped unexpectedly", StringComparison.Ordinal))
            {
                // An accepted increment normally authorizes one retry after a crash. Before any Story is published
                // there is no such acceptance, so a crash there could never be released. A new recovery generation
                // (changed planning contract after an update) authorizes one reassessment of that exact revision;
                // another failure advances the revision and is not retried.
                var recoveryGeneration = dependencyChangedAt > existing.UpdatedAt &&
                    existing.WorkContext?.WorkstreamId == workContext.WorkstreamId && existing.WorkContext?.TeamId == workContext.TeamId &&
                    existing.WorkContext?.SourceFingerprint == workContext.SourceFingerprint;
                var acceptedFingerprint = progressiveContinuation.Fingerprint ??
                    (recoveryGeneration ? "planning-contract:" + OwnershipContractRevision : null);
                if (acceptedFingerprint is null ||
                    !await AuthorizeContinuationRecoveryAsync(existing, acceptedFingerprint, context, cancellationToken)) return existing;
            }
            if (prerequisiteCleared && existing.Status == PersonalTodoStatuses.Blocked &&
                existing.BlockReason?.Contains(PlanningDecisionBlockMarker, StringComparison.Ordinal) == true &&
                !await AuthorizeContinuationRecoveryAsync(existing, progressiveContinuation!.Fingerprint!, context, cancellationToken)) return existing;
            // Board notifications are wake hints. They must not erase a recorded
            // retry deadline, even when recovery itself changed the board revision.
            var hiringCleared = hiringDependencyReady &&
                correlationId.StartsWith(PlanningCommitmentPrefix, StringComparison.Ordinal) &&
                existing.Status == PersonalTodoStatuses.Running && (existing.Wait?.Reason == LegacyHiringWait || existing.Wait?.Reason.StartsWith(InitialHiringWait, StringComparison.Ordinal) == true) &&
                existing.WorkContext is { } existingContext &&
                existingContext.WorkstreamId == workContext.WorkstreamId && workContext.WorkstreamId.HasValue &&
                existingContext.TeamId == workContext.TeamId && workContext.TeamId.HasValue &&
                existingContext.SourceFingerprint == workContext.SourceFingerprint;
            var amendmentCleared = scopeAmendmentReady && correlationId.StartsWith(PendingScopeAmendmentPrefix, StringComparison.Ordinal) &&
                existing.WorkContext?.SourceFingerprint == workContext.SourceFingerprint;
            if (progressiveContinuation?.RetainedReviewSessionId is Guid reviewedDraft &&
                existing.Status == PersonalTodoStatuses.Blocked && existing.BlockReason?.EndsWith(MissingStoryAttempts, StringComparison.Ordinal) == true &&
                correlationId.StartsWith(PlanningCommitmentPrefix, StringComparison.Ordinal) &&
                existing.WorkContext?.WorkstreamId == workContext.WorkstreamId && existing.WorkContext?.TeamId == workContext.TeamId &&
                existing.WorkContext?.BoardId == workContext.BoardId && existing.WorkContext?.SourceFingerprint == workContext.SourceFingerprint)
            {
                // The platform reserves a repeated-failure stop for the reporting manager. The
                // retained draft is still available once that independent review resumes the task.
                if (existing.BlockReason.StartsWith("Repeated issue:", StringComparison.Ordinal)) return existing;
                resourceDependencyChanged |= await AuthorizeContinuationRecoveryAsync(existing, "returned-story:" + reviewedDraft.ToString("N"), context, cancellationToken);
            }
            // Only the reporting manager or owner may release a repeated failure. A returned
            // proposal is reconciled independently and must not consume the estimate's retry.
            if (existing.Status == PersonalTodoStatuses.Blocked &&
                correlationId.StartsWith(EstimationCommitmentPrefix, StringComparison.Ordinal) &&
                existing.BlockReason?.StartsWith("Repeated issue:", StringComparison.Ordinal) == true &&
                existing.BlockReason.Contains("Sprint staffing review ", StringComparison.Ordinal)) return existing;
            var decisionReview = correlationId.StartsWith(EstimationCommitmentPrefix, StringComparison.Ordinal) &&
                existing is { Status: PersonalTodoStatuses.Running, Wait: { Dependency: null } heldWait } &&
                heldWait.Reason.StartsWith(SchedulingWait, StringComparison.Ordinal) &&
                existing.WorkContext?.DecisionId is Guid direction && existing.WorkContext.BoardId == workContext.BoardId
                    ? $"decision-check-v1:{direction:N}" : null;
            var migration = UpgradeRecovery(existing, correlationId);
            if ((decisionReview ?? migration) is { } recovery &&
                workContext.WorkstreamId.HasValue && workContext.TeamId.HasValue &&
                existing.WorkContext?.WorkstreamId == workContext.WorkstreamId && existing.WorkContext.TeamId == workContext.TeamId &&
                existing.WorkContext.SourceFingerprint == workContext.SourceFingerprint &&
                (existing.WorkContext.BoardId is null || workContext.BoardId is null || existing.WorkContext.BoardId == workContext.BoardId))
            {
                // A new check can reassess the paused scope once. The decision still governs scheduling.
                if (await AuthorizeContinuationRecoveryAsync(existing, recovery, context, cancellationToken))
                    resourceDependencyChanged = true;
                else if (decisionReview is null) return existing;
            }
            var dependencyChanged = (resourceDependencyChanged || dependencyChangedAt > existing.UpdatedAt) && existing.WorkContext?.WorkstreamId == workContext.WorkstreamId &&
                existing.WorkContext?.TeamId == workContext.TeamId && existing.WorkContext?.SourceFingerprint == workContext.SourceFingerprint;
            if (existing.Status == PersonalTodoStatuses.Blocked && correlationId.StartsWith(PlanningCommitmentPrefix, StringComparison.Ordinal) &&
                dependencyChangedAt.HasValue && !dependencyChanged && !prerequisiteCleared) return existing;
            if (existing.Status == PersonalTodoStatuses.Blocked && correlationId.StartsWith("producer-staffing-correction:", StringComparison.Ordinal) && !dependencyChanged)
                return existing;
            if (existing.Wait is { } wait && wait.NextReviewAt > DateTimeOffset.UtcNow && !dependencyChanged && !hiringCleared && !acceptanceCleared && !amendmentCleared && !prerequisiteCleared)
                return existing;
            // A terminal planning conflict must not be requeued on every attention tick.
            // A later recovery generation may reassess it once with new repair logic.
            if (IsSettledPlanningBlock(existing, correlationId) && !dependencyChanged ||
                (correlationId.StartsWith(RoleRepairPrefix, StringComparison.Ordinal) && existing.Status == PersonalTodoStatuses.Blocked))
                return existing;
            if (existing.Status == PersonalTodoStatuses.Blocked &&
                (correlationId.StartsWith(PlanningCommitmentPrefix, StringComparison.Ordinal) ||
                 correlationId.StartsWith(EstimationCommitmentPrefix, StringComparison.Ordinal)) &&
                existing.BlockReason?.Contains(PlanningDecisionBlockMarker, StringComparison.Ordinal) == true &&
                !prerequisiteCleared && !dependencyChanged && await PlanningDecisionsUnchangedAsync(existing, workContext, context, cancellationToken))
                return existing;
            var waiting = existing.Status == PersonalTodoStatuses.Running && existing.Wait is not null;
            if (existing.Status is PersonalTodoStatuses.Backlog or PersonalTodoStatuses.Blocked || waiting)
            {
                try
                {
                    return await context.Platform.PersonalTodo.RequeueAsync(
                        new RequeuePersonalTodoItemRequest(existing.Id, existing.Revision,
                            $"producer-requeue:{existing.Id:N}:{existing.Revision}:{workContext.SourceFingerprint}")
                        { ReconcileOnly = decisionReview is not null || migration == "planning-document-collection-v1" || correlationId.StartsWith(PlanningCommitmentPrefix, StringComparison.Ordinal) &&
                            existing.BlockReason?.StartsWith(ExhaustedRefinement, StringComparison.Ordinal) == true }, cancellationToken);
                }
                catch (PlatformCapabilityException exception) when (exception.Code == PlatformCapabilityErrorCode.Conflict)
                {
                    return (await context.Platform.PersonalTodo.ListAsync(cancellationToken)).Boards
                        .SelectMany(x => x.Items).Single(x => x.Id == existing.Id);
                }
            }
            return existing;
        }
        return await context.Platform.PersonalTodo.AddAsync(
            new AddPersonalTodoItemRequest(title, description, priority, null,
                CommitmentIdempotencyKey(correlationId), CorrelationId: correlationId)
            { WorkContext = workContext }, cancellationToken);
    }

    internal static bool IsSettledPlanningBlock(PersonalTodoItem item, string correlationId) =>
        item.Status == PersonalTodoStatuses.Blocked &&
        correlationId.StartsWith(PlanningCommitmentPrefix, StringComparison.Ordinal) &&
        item.BlockReason?.Contains(PlanningRecoveryMarker, StringComparison.Ordinal) == true;

    private static async Task PrioritizeCommitmentsAsync(
        PersonalTodoDirectory directory,
        AgentRuntimeContext context,
        CancellationToken cancellationToken)
    {
        var board = directory.Boards.SingleOrDefault(x => x.OwnerOrganizationUserId == directory.CurrentOrganizationUserId);
        if (board is null) return;
        var current = board.Items.Where(x => x.ArchivedAt is null && x.Status == PersonalTodoStatuses.Ready)
            .OrderBy(x => x.Rank).ThenBy(x => x.Id).ToList();
        var desired = current.OrderBy(CommitmentPriority).ThenBy(x => x.DueDate ?? DateTimeOffset.MaxValue)
            .ThenBy(x => x.CreatedAt).ThenBy(x => x.Id).ToList();
        if (current.Select(x => x.Id).SequenceEqual(desired.Select(x => x.Id))) return;
        Guid? beforeId = null;
        foreach (var commitment in desired.AsEnumerable().Reverse())
        {
            var updated = await context.Platform.PersonalTodo.ReorderAsync(
                new ReorderPersonalTodoItemRequest(commitment.Id, beforeId, commitment.Revision,
                    $"producer-priority:{commitment.Id:N}:{beforeId?.ToString("N") ?? "last"}:{board.Revision}"),
                cancellationToken);
            beforeId = updated.Id;
        }
    }

    int IPersonalTodoClaimPolicy.GetPersonalTodoClaimPriority(PersonalTodoItem item) => CommitmentPriority(item);

    Task<PersonalTodoClaimDecision> IPersonalTodoClaimPolicy.EvaluatePersonalTodoClaimAsync(
        PersonalTodoItem item, AgentRuntimeContext context, CancellationToken cancellationToken) =>
        Task.FromResult(PersonalTodoClaimDecision.Claim);

    private static int CommitmentPriority(PersonalTodoItem item)
    {
        var correlation = item.CorrelationId ?? string.Empty;
        if (correlation.StartsWith("producer-blocker:", StringComparison.Ordinal) ||
            correlation.StartsWith(StaffingGapCommitmentPrefix, StringComparison.Ordinal) ||
            correlation.StartsWith(RoleRepairPrefix, StringComparison.Ordinal) ||
            correlation.StartsWith(PendingScopeAmendmentPrefix, StringComparison.Ordinal)) return 0;
        if (correlation.StartsWith("producer-gate:", StringComparison.Ordinal)) return 1;
        if (correlation.StartsWith(SprintReadinessCommitmentPrefix, StringComparison.Ordinal)) return 2;
        if (correlation.StartsWith(EstimationCommitmentPrefix, StringComparison.Ordinal)) return 3;
        if (correlation.StartsWith(PlanningCommitmentPrefix, StringComparison.Ordinal)) return 4;
        if (correlation.StartsWith("producer-report:", StringComparison.Ordinal)) return 5;
        return 6;
    }

    private async Task<PersonalTodoResult> ReconcilePlanningAsync(
        PersonalTodoItem item,
        AgentRuntimeContext context,
        CancellationToken cancellationToken)
    {
        var source = item.WorkContext;
        if (source?.WorkstreamId is not { } workstreamId || source.TeamId is not { } teamId ||
            string.IsNullOrWhiteSpace(source.SourceFingerprint))
            return PersonalTodoResult.Blocked("The planning commitment is missing authoritative workstream, team, or fingerprint context.");

        RoleRepairRequest? roleRepair = null;
        if (item.CorrelationId?.StartsWith(RoleRepairPrefix, StringComparison.Ordinal) == true)
        {
            roleRepair = await ReadRoleRepairRequestAsync(source.SourceFingerprint, context, cancellationToken);
            if (roleRepair is null || roleRepair.WorkstreamId != workstreamId || roleRepair.TeamId != teamId ||
                roleRepair.BoardId != source.BoardId || source.SourceFingerprint != RoleRepairStateKey(roleRepair) ||
                roleRepair.ScopeStateKey is not null && roleRepair.ScopeStateKey != ScopeRepairKey(roleRepair.ReviewStageId, roleRepair.ScopeAuthorizingTurnId))
                return PersonalTodoResult.Blocked("Role repair is missing its exact persisted scope and review evidence.");
        }
        if (roleRepair is null && source.BoardId is { } planningBoard)
        {
            var amendment = await context.Platform.ReadOperatingStateAsync<PendingScopeAmendment>(PendingScopeKey(planningBoard), cancellationToken);
            if (await OwnsAppliedScopePlanningAsync(amendment, context, cancellationToken))
                return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                    "An authenticated scope amendment owns the planning boundary; ordinary replanning waits until it is applied or resolved.");
        }
        var workstream = await context.Platform.ReadWorkstreamAsync(new ReadWorkstreamRequest(workstreamId), cancellationToken);
        var stateStore = new RevisionSafeProjectState(context.Platform);
        var state = await context.Platform.ReadOperatingStateAsync<ProducerOperatingState>(
            ProjectStateKeys.Portfolio("producer"), cancellationToken);
        var operatingState = state?.Payload;
        if (operatingState is null || !operatingState.AcceptedHandoffs.TryGetValue(workstreamId, out var handoff))
            return PersonalTodoResult.RetryLater("The accepted Video Game Director handoff could not be read from planning state.");

        var roster = await ReadManagerTeamAsync(teamId, context, cancellationToken, workstreamId);
        if (roster is null || roster.Revision < 1)
            return PersonalTodoResult.RetryLater("The active team roster is unavailable.");
        var designer = SelectRoleMember(roster, VideoGameRoleKeys.GameDesigner);
        var technicalDirector = SelectRoleMember(roster, VideoGameRoleKeys.TechnicalDirector);

        if (!operatingState.PlanningCycles.ContainsKey(workstreamId) || technicalDirector is null)
        {
            var staffing = await AssessKickoffCoverageAsync(handoff, source.BoardId, roster, context, cancellationToken);
            if (technicalDirector is null)
            {
                var reason = InitialHiringWait + DescribeKickoffState(staffing.Response, staffing.Reason);
                if (staffing.Response is null or { Status: "RevisionRequested" or "Rejected" })
                    return PersonalTodoResult.Blocked(reason);
                return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay), reason,
                    staffing.Response.Status == "Pending" ? staffing.Response.ManagerOrganizationUserId : null,
                    staffing.Response.Status == "Pending" ? StaffingReviews.Dependency(staffing.Response) : null);
            }
        }

        var boardId = source.BoardId ?? (await EnsureProductionBoardAsync(workstream, teamId, context, cancellationToken)).Id;
        if (roleRepair is null && source.BoardId is null)
        {
            var amendment = await context.Platform.ReadOperatingStateAsync<PendingScopeAmendment>(PendingScopeKey(boardId), cancellationToken);
            if (await OwnsAppliedScopePlanningAsync(amendment, context, cancellationToken))
                return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                    "An authenticated scope amendment owns the planning boundary; ordinary replanning waits until it is applied or resolved.");
        }
        // Initial commitments may predate board creation. Carry the resolved board into
        // every downstream staffing, estimation, and sprint-readiness commitment.
        source = source with { BoardId = boardId };
        await EnsureDraftSprintAsync(boardId, workstream.Name, context, cancellationToken);
        operatingState.PlanningCycles.TryGetValue(workstreamId, out var priorCycle);
        if (priorCycle is not null && priorCycle.PlanningFingerprint != source.SourceFingerprint)
            priorCycle = new ProducerPlanningCycleState(workstreamId, boardId, teamId, source.SourceFingerprint,
                priorCycle.ArtifactPackageId, null, null, null, null, null, DateTimeOffset.UtcNow);
        var roleRepairPublished = roleRepair is not null && priorCycle?.ReconciledDigest is not null;
        ArtifactPackage package;
        if (priorCycle?.ArtifactPackageId is not { } packageId)
        {
            package = await context.Platform.Artifacts.GetPackageAsync(handoff.PlanningPackageId, cancellationToken);
            priorCycle = new ProducerPlanningCycleState(workstreamId, boardId, teamId,
                source.SourceFingerprint, package.Id, null, null, null, null, null, DateTimeOffset.UtcNow);
            await PersistPlanningCycleAsync(context.Platform, operatingState, priorCycle, cancellationToken);
        }
        else
            package = await context.Platform.Artifacts.GetPackageAsync(packageId, cancellationToken);

        if (package.Status is not ("Accepted" or "Approved") || package.AcceptedAt is null)
            return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                "Waiting for creative authority to approve the exact planning artifact package.");

        var memberDigests = new List<ArtifactPackageMemberDigest>();
        var ledger = new List<GameOutcomeSource>();
        foreach (var member in package.Members)
        {
            var document = await context.Platform.Artifacts.GetAsync(member.ArtifactId, cancellationToken);
            var accepted = document.Revisions.SingleOrDefault(x => x.Id == member.AcceptedRevisionId && x.Status == "Accepted")
                ?? throw new InvalidOperationException("A planning package member no longer identifies an accepted revision.");
            memberDigests.Add(new(document.Id, accepted.Id, member.RequiredDocumentType, accepted.ContentSha256));
            if (roleRepair is null && (priorCycle?.AdaptivePlanning == true || priorCycle?.TechnicalDirectorSessionId is null))
                ledger.AddRange(GameOutcomeLedger.Read(workstreamId, teamId, document.Id, accepted.Id, accepted.ContentSha256, member.RequiredDocumentType, accepted.Content));
        }
        var packageDigest = ArtifactPackageDigestCalculator.Calculate(package.Id, package.Version, memberDigests);
        var cycle = new GameProductionPlanningCycleV1(workstreamId, teamId, roster.Revision, boardId,
            workstream.ProfileDefinitionDigest ?? string.Empty, package.Id, package.Version, packageDigest,
            workstream.LifecycleStage, TargetMilestone(workstream.LifecycleStage), source.SourceFingerprint);

        var planningDecisions = (await context.Platform.ReadDecisionsAsync(
            new ReadDecisionRequest(WorkstreamId: workstreamId), cancellationToken)).Where(d => AppliesToBoard(d, boardId)).ToArray();
        IReadOnlyList<string> managerDirections = ResolvedPlanningDirections(planningDecisions, workstreamId, handoff.RevisionDigest)
            .Concat(await ReadAssetPlanningDirectionsAsync(planningDecisions, workstreamId, context, cancellationToken)).ToArray();
        // Historical ownership-review feedback is retained in state for audit, but it is
        // neither manager direction nor an approved requirement. Reassess it under the
        // current ownership contract instead of replaying criterion-only instructions.
        var directionsDigest = ProducerPolicyFingerprint.Digest(JsonSerializer.Serialize(managerDirections));
        var reusePrior = roleRepair is null && priorCycle is not null &&
            (priorCycle.PlanningDirectionsDigest == directionsDigest || priorCycle.PlanningDirectionsDigest is null && managerDirections.Count == 0);
        var adaptive = roleRepair is null && (priorCycle?.AdaptivePlanning == true || priorCycle?.TechnicalDirectorSessionId is null);
        // Accepted package revisions are the durable source. The derived ledger can exceed
        // operating-state limits; retain exact revision references and rebuild it for publication.
        var separateDesignerBacklog = !adaptive && designer is not null;
        var technicalSession = await EnsurePlanningSessionAsync(technicalDirector, boardId, cycle,
            "Technical delivery and decomposition proposal",
            FirstPlayableDirection +
            (adaptive ? "Group the approved outcomes into Epics and identify dependencies and uncertainties. Detail only the increment requested. " : TaskSizingDirection + "Decompose the accepted brief into a complete backlog, including containers, technical discovery, implementation, QA and packaging. ") +
                (roleRepair is null ? RoleBoundary : RoleRepairObjective(roleRepair)),
            "video-game.production.technical-delivery-proposal.v1", memberDigests, managerDirections, context, cancellationToken,
            roleRepair is null ? null : RoleRepairContext(roleRepair), reusePrior ? priorCycle?.TechnicalDirectorSessionId : null,
            adaptive: adaptive, progressivePlanning: roleRepair is null && !separateDesignerBacklog, roleRepair: roleRepair, retainedProgress: priorCycle?.Progressive,
            generationRetry: priorCycle?.GenerationRetries ?? 0);
        if (roleRepair is not null && !roleRepairPublished && designer is null)
            technicalSession = await EnsureRoleRepairCorrectionAsync(roleRepair, technicalSession, cycle, memberDigests, managerDirections, context, cancellationToken);
        var designerSession = !separateDesignerBacklog ? technicalSession : await EnsurePlanningSessionAsync(designer!, boardId, cycle,
            "Player-outcome and game-design backlog proposal",
            "Define player outcomes and testable acceptance criteria within the accepted brief. Coordinate technical feasibility separately.",
            "video-game.production.designer-backlog-proposal.v1", memberDigests, managerDirections, context, cancellationToken,
            existingSessionId: reusePrior ? priorCycle?.DesignerSessionId : null);
        priorCycle = (priorCycle ?? new ProducerPlanningCycleState(workstreamId, boardId, teamId,
            source.SourceFingerprint, package.Id, null, null, null, null, null, DateTimeOffset.UtcNow)) with
        {
            PlanningFingerprint = source.SourceFingerprint,
            PlanningDirectionsDigest = directionsDigest,
            AdaptivePlanning = adaptive || priorCycle?.AdaptivePlanning == true,
            BriefReadyAt = priorCycle?.BriefReadyAt ?? handoff.BriefReadyAt ?? item.CreatedAt,
            PackageAcceptedAt = package.AcceptedAt,
            DesignerSessionId = designerSession.Id,
            TechnicalDirectorSessionId = technicalSession.Id,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        await PersistPlanningCycleAsync(context.Platform, operatingState, priorCycle, cancellationToken);

        if (roleRepair is null && IsTechnicalPlanningGenerationBlock(technicalSession) &&
            (designerSession.Id == technicalSession.Id || designerSession.Status is not (AgentCoordinationStatuses.Blocked or AgentCoordinationStatuses.Cancelled)))
        {
            // The Technical Director's model could not produce a valid page. That may succeed on another
            // attempt, so request a fresh generation on the retry. The runtime's retry budget bounds this
            // and blocks with the specialist's exact diagnostic when it is spent.
            priorCycle = priorCycle with { GenerationRetries = priorCycle.GenerationRetries + 1, UpdatedAt = DateTimeOffset.UtcNow };
            await PersistPlanningCycleAsync(context.Platform, operatingState, priorCycle, cancellationToken);
            return PersonalTodoResult.RetryLater("Technical Director planning generation failed: " + technicalSession.Turns.Last(x =>
                x.SpeakerOrganizationUserId == technicalSession.Target.OrganizationUserId && x.Disposition == "Blocked").Content);
        }
        if (designerSession.Status is AgentCoordinationStatuses.Blocked or AgentCoordinationStatuses.Cancelled ||
            technicalSession.Status is AgentCoordinationStatuses.Blocked or AgentCoordinationStatuses.Cancelled)
            return PersonalTodoResult.Blocked(IsTechnicalPlanningGenerationBlock(technicalSession)
                ? TechnicalPlanningBlockDescription(technicalSession)
                : StoppedPlanningDescription(designerSession, technicalSession));
        if (designerSession.Status != AgentCoordinationStatuses.Completed ||
            technicalSession.Status != AgentCoordinationStatuses.Completed)
            return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                "Waiting for both role authorities to complete their correlated planning proposals.");

        var designerArtifact = designerSession.Turns.LastOrDefault(x =>
            x.Artifact?.Type == "video-game.production.designer-backlog-proposal.v1")?.Artifact;
        var technicalArtifact = technicalSession.Turns.LastOrDefault(x =>
            x.SpeakerOrganizationUserId == technicalSession.Target.OrganizationUserId &&
            x.Artifact is { Type: "video-game.production.technical-delivery-proposal.v1", IsFinalPage: true })?.Artifact;
        var technicalProposal = technicalArtifact?.Payload.Deserialize<GameTechnicalDeliveryProposalV1>();
        // An accepted creative brief supplies design constraints when no dedicated designer is justified.
        // All published leaves still have technical-authority provenance and exact role requirements.
        if (!separateDesignerBacklog) designerArtifact = technicalArtifact;
        var designerProposal = !separateDesignerBacklog
            ? new GameDesignerBacklogProposalV1(cycle, [], ["Preserve the exact accepted creative brief and its non-goals."], [], handoff.RevisionDigest)
            : designerArtifact?.Payload.Deserialize<GameDesignerBacklogProposalV1>();
        if (designerProposal is null || technicalProposal is null ||
            designerProposal.Cycle.PlanningFingerprint != cycle.PlanningFingerprint ||
            technicalProposal.Cycle.PlanningFingerprint != cycle.PlanningFingerprint ||
            technicalProposal.Cycle.ApprovedPackageDigest != cycle.ApprovedPackageDigest)
        {
            // The returned proposal belongs to different inputs. Ask for a fresh one on the retry.
            priorCycle = priorCycle with { GenerationRetries = priorCycle.GenerationRetries + 1, UpdatedAt = DateTimeOffset.UtcNow };
            await PersistPlanningCycleAsync(context.Platform, operatingState, priorCycle, cancellationToken);
            return PersonalTodoResult.RetryLater("The completed planning sessions do not contain current, correlated proposal artifacts.");
        }

        var progressiveMode = ReadProgressiveEvidence(technicalArtifact!) is not null;
        if (adaptive && ReadProgressiveEvidence(technicalArtifact!)?.Adaptive != true)
            return PersonalTodoResult.Blocked("Adaptive game planning needs the Technical Director release with Epic roadmap support. Update the installed agent, then reconcile the accepted brief.");
        var authorityReviewDirectionsDigest = ReadProgressiveEvidence(technicalArtifact!) is { } reviewEvidence
            ? reviewEvidence.ReviewedDirectionsDigest ?? reviewEvidence.DirectionsDigest : null;
        var hasPlanningFollowUps = false;
        if (progressiveMode)
        {
            try
            {
                hasPlanningFollowUps = await ReconcilePlanningFollowUpsAsync(cycle, handoff, technicalProposal,
                    ReadProgressiveEvidence(technicalArtifact!)?.PlanningFollowUps ?? [], context, cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                hasPlanningFollowUps = true;
                await context.ReportProgressAsync(new { planningChecks = "reconciliation pending", boardId, reason = error.Message }, cancellationToken);
            }
        }
        IReadOnlyList<string>? reviewedAuthorityQuestions = null;
        OwnershipReview? ownership = null;
        string? ownershipFailure = null;
        if (adaptive && ReadProgressiveEvidence(technicalArtifact!) is { } roadmap)
        {
            try {
                var contributions = await ReadOwnershipContributionsAsync(priorCycle, roadmap, handoff, context, cancellationToken);
                ownership = await ReviewOwnershipAsync(cycle, technicalProposal, roadmap, ledger, managerDirections, context, cancellationToken, contributions);
            }
            catch (InvalidOperationException ex)
            {
                // The ownership review is advisory. Its failure is reported and judged again on the next pass;
                // recorded holds still apply and final acceptance still requires a completed review.
                ownershipFailure = ex.Message;
                await context.ReportProgressAsync(new { ownershipReview = "deferred", boardId, reason = ex.Message }, cancellationToken);
                ownership = new OwnershipReview([], priorCycle.OwnershipHeldProposalKeys.Count == 0 ? [] :
                    [new BoundOwnershipGap("Recorded planning direction is being incorporated", "The issue remains open until its authoritative dependencies are satisfied.",
                        priorCycle.OwnershipHeldProposalKeys) { RecordedHold = true }]);
            }
            if (ownershipFailure is null) try
            {
                ownership = await CarryRecordedResolutionsAsync(ownership, boardId, handoff, context, cancellationToken);
                priorCycle = await ReconcileOwnershipFindingsAsync(cycle, priorCycle, roadmap, ownership, technicalProposal,
                    technicalDirector, handoff, context, cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // Issue tracking runs beside planning. The reviewed gaps and previously recorded holds still
                // restrict their affected scope below; a failed tracking update is retried on the next pass
                // and must not stop independent work from being reviewed and published.
                await context.ReportProgressAsync(new { ownershipReconciliation = "deferred", boardId, reason = error.Message }, cancellationToken);
            }
            var currentHeld = priorCycle.OwnershipHeldProposalKeys.Except(ownership.Gaps.Where(g => g.HoldsScope).SelectMany(g => g.AffectedProposalKeys)).ToArray();
            if (currentHeld.Length > 0) ownership = ownership with { Gaps = [.. ownership.Gaps,
                new BoundOwnershipGap("Recorded planning direction is being incorporated", "The issue remains open until its authoritative dependencies are satisfied.", currentHeld) { RecordedHold = true }] };
            await PersistPlanningCycleAsync(context.Platform, operatingState, priorCycle, cancellationToken);

        }
        if (progressiveMode && roleRepair is null && !separateDesignerBacklog)
        {
            var advance = await AdvanceProgressivePlanningAsync(boardId, roster, cycle, memberDigests, technicalDirector,
                technicalSession, technicalArtifact!, technicalProposal, priorCycle.Progressive, context, cancellationToken,
                (progress, choices, board, plans, sprints, draft) =>
                    ReviewAdaptivePlanAsync(cycle, roster, progress, choices, board, plans, sprints,
                        ReadProgressiveEvidence(technicalArtifact!)!, handoff, context, cancellationToken, ownership, draft,
                        outlineConstraints: technicalProposal.TechnicalConstraints), ownership);
            priorCycle = priorCycle with { Progressive = advance.Progress, UpdatedAt = DateTimeOffset.UtcNow };
            if (advance.Session is null)
                await PersistPlanningCycleAsync(context.Platform, operatingState, priorCycle, cancellationToken);
            // The saved Story attempt owns its retry budget. Its scheduled continuation must survive
            // an exhausted transport retry from a preceding package or publication failure.
            if (advance.Retry is not null) return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(OwnNextStepDelay), advance.Retry);
            if (advance.Blocker is not null) return PersonalTodoResult.Blocked(advance.Blocker);
            if (advance.Complete && ownershipFailure is not null)
                return PersonalTodoResult.RetryLater("Final acceptance needs a completed scope-ownership review: " + ownershipFailure);
            if (advance.Complete && hasPlanningFollowUps)
            {
                await CommissionUnassignedChecksAsync(cycle, handoff, context, cancellationToken);
                return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                    "Open planning checks need recorded evidence and follow-through before final product acceptance.");
            }
            if (advance.Complete) return await ReconcileFinalProductAsync(cycle,handoff,ownership!,context,cancellationToken);
            if (advance.Waiting is not null) return PersonalTodoResult.WaitingUntil(
                DateTimeOffset.UtcNow.Add(advance.OwnNextStep ? OwnNextStepDelay : CoordinationReviewDelay), advance.Waiting, null, advance.Dependency);
            technicalSession = advance.Session!;
            reviewedAuthorityQuestions = advance.ReviewedAuthorityQuestions;
            technicalArtifact = technicalSession.Turns.Last(x => x.SpeakerOrganizationUserId == technicalSession.Target.OrganizationUserId &&
                x.Artifact?.Type == "video-game.production.technical-delivery-proposal.v1").Artifact!;
            technicalProposal = technicalArtifact.Payload.Deserialize<GameTechnicalDeliveryProposalV1>()!;
            designerSession = technicalSession; designerArtifact = technicalArtifact;
        }

        var engineeringPrerequisites = ReadEngineeringPrerequisites(technicalProposal, technicalArtifact!);
        var questions = UnresolvedPlanningQuestions(
            designerProposal.OpenCreativeDecisions.Concat(reviewedAuthorityQuestions ?? technicalProposal.OpenFeasibilityDecisions).ToArray(),
            planningDecisions, workstreamId, handoff.RevisionDigest);
        var currentPlanningDecisions = await EnsurePlanningDecisionsAsync(workstreamId, boardId, questions,
            handoff, context, cancellationToken);
        if (roleRepair is not null && !roleRepairPublished)
        {
            if (questions.Count > 0)
                return PersonalTodoResult.Blocked("Resolve the corrected proposal's authority questions before replacing the active sprint.");
            try
            {
                ValidateRoleRepairCoverage(roleRepair, technicalProposal.DeliveryItems.Concat(designerProposal.PlayerOutcomes)
                    .GroupBy(x => x.ProposalKey, StringComparer.Ordinal).Select(x => x.First()).ToArray(),
                    technicalProposal.TechnicalConstraints.Concat(designerProposal.DesignConstraints).Concat(RetainedRoleRepairConstraints(roleRepair)).ToArray());

            }
            catch (InvalidOperationException error)
            {
                return PersonalTodoResult.Blocked("Role repair requires correction: " + error.Message);
            }
            var sourceExecution = await context.Platform.Work.ReadOrchestrationAsync(new(boardId, SprintId: roleRepair.SprintId), cancellationToken);
            if (sourceExecution?.Items.Any(x => x.Status == "Running" || x.Stages.Any(s => s.Status is "Running" or "Dispatching" || roleRepair.ScopeDirection is not null && s.Id != roleRepair.ReviewStageId && s.Status == "WaitingForApproval")) == true)
                return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                    "The corrected plan is ready; let current work finish before carrying unfinished scope into the replacement sprint.");
            await PrepareRoleRepairSprintAsync(roleRepair, context, cancellationToken);
        }
        var published = roleRepairPublished ? roleRepair!.OriginalItems.Count : roleRepair?.ScopeDirection is not null
            ? await PublishAmendedPlanningAsync(roleRepair, technicalSession.Id, technicalArtifact!.Digest, context, cancellationToken)
            : await PublishCanonicalBacklogAsync(boardId, roster, cycle, memberDigests,
            designerSession, designerArtifact!, designerProposal,
            technicalSession, technicalArtifact!, technicalProposal,
            context, cancellationToken, roleRepair?.OriginalItems, ledger, ownership, ResolveBrowserSurfaceAsync);
        if (adaptive && priorCycle.FirstExecutableTicketAt == null &&
            technicalProposal.DeliveryItems.Any(i => !IsScopeContainer(i) && !OwnershipHolds(technicalProposal.DeliveryItems, ownership).Contains(i.ProposalKey)))
        {
            priorCycle = priorCycle with { FirstExecutableTicketAt = DateTimeOffset.UtcNow };
            await context.ReportProgressAsync(new { adaptivePlanning = "first executable tickets published", workstreamId, boardId,
                priorCycle.BriefReadyAt, priorCycle.PackageAcceptedAt, priorCycle.FirstExecutableTicketAt, technicalArtifact!.Digest }, cancellationToken);
        }
        var reconciledDigest = roleRepairPublished ? priorCycle.ReconciledDigest! : ProducerPolicyFingerprint.Digest(string.Join("|",
            designerArtifact!.Digest, technicalArtifact!.Digest, published));
        priorCycle = priorCycle with
        {
            DesignerProposalDigest = designerArtifact!.Digest,
            TechnicalProposalDigest = technicalArtifact!.Digest,
            OwnershipHeldProposalKeys = OwnershipHolds(technicalProposal.DeliveryItems, ownership).ToArray(),
            ReconciledDigest = reconciledDigest,
            Progressive = reviewedAuthorityQuestions is not null && priorCycle.Progressive is not null
                ? priorCycle.Progressive with { ReviewedDirectionsDigest = authorityReviewDirectionsDigest }
                : priorCycle.Progressive,
            OutstandingAuthorityQuestions = questions,
            EngineeringPrerequisiteKeys = engineeringPrerequisites,
            AuthorityDecisionFingerprint = PlanningDecisionFingerprint(questions, currentPlanningDecisions,
                workstreamId, handoff.RevisionDigest),
            UpdatedAt = DateTimeOffset.UtcNow
        };
        await PersistPlanningCycleAsync(context.Platform, operatingState, priorCycle, cancellationToken);
        await BindAvailableWorkAsync(boardId, roster, cycle.ProfileDigest, context, cancellationToken);
        await RefreshAmendedDeliveriesAsync(roleRepair, boardId, context, cancellationToken);
        await MarkScopeAppliedAsync(roleRepair, context, cancellationToken);
        var currentBoard = await context.Platform.Work.ReadBoardAsync(boardId, cancellationToken);
        priorCycle = await ReadScopedPlanningGatesAsync(priorCycle, operatingState, currentBoard, context, cancellationToken);
        var unassigned = currentBoard.Items.Where(x =>
                x.ExecutionMode == WorkItemExecutionModes.Executable &&
                x.ProposalProvenance is not null && MissingDelegations(x).Count > 0)
            .ToList();
        foreach (var gap in unassigned)
        {
            var requiredRole = MissingDelegations(gap).FirstOrDefault()?.RequiredRoleKey ?? "unknown-role";
            _ = await EnsureCommitmentAsync(
                $"{StaffingGapCommitmentPrefix}{teamId:N}:{requiredRole}:{reconciledDigest}",
                $"Resolve {requiredRole} delivery coverage",
                $"Ticket {gap.Identifier ?? gap.Id.ToString("D")} remains in Backlog until an exact eligible installation satisfies its role, skill, and capability requirements.",
                "High",
                source with { WorkItemId = gap.Id, SourceFingerprint = reconciledDigest },
                context, cancellationToken);
        }
        await EnsureDraftSprintAsync(boardId, workstream.Name, context, cancellationToken);
        await PopulateDraftScopeAsync(boardId, context, cancellationToken);
        var estimationSprints = await context.Platform.Work.ListSprintsAsync(boardId, cancellationToken);
        var estimateScope = PendingSprintCandidates((await context.Platform.Work.ReadBoardAsync(boardId, cancellationToken)).Items,
            estimationSprints).Where(x => CanPrepareWithPlanningDecisions(x, priorCycle)).ToArray();
        var scheduled = false;
        if (estimateScope.Length > 0)
        {
            var estimation = await EnsureCommitmentAsync(
                SprintEstimationCorrelation(boardId, reconciledDigest, PlanningSprintSequence(estimationSprints)),
                "Estimate draft scope and reconcile sprint staffing",
                questions.Count == 0
                    ? "Collect owner estimates, resolve staffing gaps or narrow the scope, then request any verification the selected work needs."
                    : "Collect estimates and QA readiness only for declared engineering prerequisites and research spikes. Keep decision-dependent implementation out of the sprint; completing a prerequisite does not approve a pending decision.",
                WorkPriorities.Critical,
                source with { SourceFingerprint = reconciledDigest },
                context, cancellationToken, estimateScope: estimateScope);
            scheduled = estimation.Status is PersonalTodoStatuses.Ready or PersonalTodoStatuses.Running;
            if (roleRepair?.ScopeDirection is not null && estimation.Status == "Blocked" &&
                estimation.BlockReason?.Contains("The candidate planning evidence changed.", StringComparison.Ordinal) == true)
                await context.Platform.PersonalTodo.RequeueAsync(new(estimation.Id, estimation.Revision,
                    BoundedMutationKey($"scope-readiness-recovered:{estimation.Id:N}:{estimation.Revision}")), cancellationToken);
        }
        if (progressiveMode && priorCycle.Progressive is { } progress)
        {
            await PersistPlanningCycleAsync(context.Platform, operatingState, priorCycle with {
                Progressive = RetirePublishedDrafts(progress with { ScheduledArtifactDigest = scheduled ? technicalArtifact!.Digest : progress.ScheduledArtifactDigest, LastPublishedSessionId = technicalSession.Id,
                    ScheduledSprintSequence = scheduled ? PlanningSprintSequence(estimationSprints) : progress.ScheduledSprintSequence }), UpdatedAt = DateTimeOffset.UtcNow }, cancellationToken);
            if (questions.Count > 0) return PersonalTodoResult.Blocked(DescribePlanningBlocker(questions, currentPlanningDecisions,
                workstreamId, handoff.RevisionDigest, roster.LeadDisplayName));
            return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                !scheduled ? "The current increment has no new work queued for estimates. The team will resume when eligible work is available." :
                "The detailed increment is published and queued for estimates and readiness. Later Stories remain visible for review as delivery progresses.");
        }
        return questions.Count == 0
            ? PersonalTodoResult.Completed($"Published {published} canonical Backlog items from the accepted brief and technical planning evidence.")
            : PersonalTodoResult.Blocked(DescribePlanningBlocker(questions, currentPlanningDecisions,
                workstreamId, handoff.RevisionDigest, roster.LeadDisplayName));
    }

    private sealed record ActivePreparation(Guid Sprint, IReadOnlySet<Guid> Inputs, Func<Task<PersonalTodoResult>> Continue);

    private async Task<PersonalTodoResult> ReconcileEstimatesAndQaReadinessAsync(
        PersonalTodoItem item,
        AgentRuntimeContext context,
        CancellationToken cancellationToken,
        ActivePreparation? preparation = null)
    {
        var source = item.WorkContext;
        if (source?.WorkstreamId is not { } workstreamId || source.TeamId is not { } teamId ||
            source.BoardId is not { } boardId || string.IsNullOrWhiteSpace(source.SourceFingerprint))
            return PersonalTodoResult.Blocked("The estimation commitment is missing authoritative workstream, team, board, or planning-digest context.");

        var planningSprints = await context.Platform.Work.ListSprintsAsync(boardId, cancellationToken);
        if (preparation == null && IsScopedEstimate(item) && planningSprints.Any(s => s.Sequence.HasValue &&
            s.Status is "Active" or "AwaitingAcceptance" or "Completed") &&
            EstimateAlreadyCommitted(item, planningSprints, (await context.Platform.Work.ReadBoardAsync(boardId, cancellationToken)).Items))
            return PersonalTodoResult.Completed("The sprint already contains this work and its accepted estimates.");
        if (preparation != null && !planningSprints.Any(x => x.Id == preparation.Sprint && x.Status == "Active"))
            return PersonalTodoResult.Blocked("The original sprint is no longer active. Reassess the input request.");
        if (preparation == null && planningSprints.Any(x => x.Status == "Active" || x.Status == "AwaitingAcceptance" && !source.WorkItemId.HasValue))
            return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                "Waiting for the active sprint to finish before preparing its successor.");
        var repairSprint = source.WorkItemId.HasValue
            ? planningSprints.SingleOrDefault(s => s.Status == "AwaitingAcceptance") : null;
        var sequence = planningSprints.SingleOrDefault(s => s.Id == preparation?.Sprint)?.Sequence ?? repairSprint?.Sequence ?? PlanningSprintSequence(planningSprints);

        var roster = await ReadManagerTeamAsync(teamId, context, cancellationToken, workstreamId);
        if (roster is null)
            return PersonalTodoResult.RetryLater("The current team roster is unavailable.");
        var workstream = await context.Platform.ReadWorkstreamAsync(new ReadWorkstreamRequest(workstreamId), cancellationToken);
        var planningState = await context.Platform.ReadOperatingStateAsync<ProducerOperatingState>(ProjectStateKeys.Portfolio("producer"), cancellationToken);
        if (planningState?.Payload.PlanningCycles.TryGetValue(workstreamId, out var currentCycle) != true ||
            currentCycle is null)
            return PersonalTodoResult.RetryLater("The candidate planning evidence changed.");
        if (currentCycle.ReconciledDigest != source.SourceFingerprint)
        {
            // Supersede ordinary estimates only when a scheduled replacement owns this exact sprint.
            // A corrective, directed or prerequisite commitment carries its own continuation.
            if (preparation is null && source.WorkItemId is null && source.DecisionId is null &&
                currentCycle.ReconciledDigest is { Length: > 0 } digest &&
                item.CorrelationId == SprintEstimationCorrelation(boardId, source.SourceFingerprint, sequence))
            {
                var current = SprintEstimationCorrelation(boardId, digest, sequence);
                var directory = await context.Platform.PersonalTodo.ListAsync(cancellationToken);
                if (directory.Boards.SelectMany(b => b.Items).Any(other =>
                    other.OwnerOrganizationUserId == item.OwnerOrganizationUserId && other.ArchivedAt is null &&
                    other.CorrelationId == current && other.Status is PersonalTodoStatuses.Ready or PersonalTodoStatuses.Running &&
                    other.WorkContext is { WorkItemId: null, DecisionId: null } replacement &&
                    replacement.SourceFingerprint == digest && replacement.WorkstreamId == workstreamId &&
                    replacement.TeamId == teamId && replacement.BoardId == boardId))
                    return PersonalTodoResult.Completed("A current estimate commitment already covers the revised sprint scope.");
            }
            return PersonalTodoResult.RetryLater("The candidate planning evidence changed.");
        }
        await BindAvailableWorkAsync(boardId, roster, workstream.ProfileDefinitionDigest ?? string.Empty, context, cancellationToken, preparation?.Inputs);
        var board = await context.Platform.Work.ReadBoardAsync(boardId, cancellationToken);
        IReadOnlySet<Guid> authorizedCorrections = source.WorkItemId is Guid anchor
            ? await ReadAuthorizedCorrectiveItemsAsync(workstreamId, boardId, anchor, context, cancellationToken) : new HashSet<Guid>();
        if (source.WorkItemId.HasValue && authorizedCorrections.Count == 0)
            return PersonalTodoResult.Completed("No active correction still owns this preparation request.");
        var plannedSprint = preparation == null ? repairSprint ?? PlannedSprint(planningSprints) : null;
        IReadOnlyList<WorkItem> pendingCandidates = preparation == null
            ? PendingSprintCandidates(board.Items, planningSprints, authorizedCorrections)
            : board.Items.Where(t => preparation.Inputs.Contains(t.Id) && t.SprintId == null &&
                IsSprintCandidate(t, planningSprints)).ToArray();
        if (preparation != null && pendingCandidates.Count != preparation.Inputs.Count)
            return PersonalTodoResult.Blocked("Reconcile prerequisite ownership and scope before preparing it.");
        var holds = await InputHoldsAsync(board, planningSprints, context, cancellationToken);
        if (holds.Problem != null) return PersonalTodoResult.Blocked(holds.Problem);
        pendingCandidates = pendingCandidates.Where(t => !holds.Items.Contains(t.Id)).ToArray();
        if (repairSprint is null && authorizedCorrections.Count > 0 && plannedSprint is not null && board.Items.Any(t => t.SprintId == plannedSprint.Id &&
            t.ExecutionMode == WorkItemExecutionModes.Executable && !authorizedCorrections.Contains(t.Id)))
            return PersonalTodoResult.Blocked("The planned sprint already contains other work. Its manager must reconcile that scope before corrective scheduling.");
        currentCycle = await ReadScopedPlanningGatesAsync(currentCycle, planningState.Payload, board, context, cancellationToken);
        var candidates = pendingCandidates.Where(x =>
                CanPrepareWithPlanningDecisions(x, currentCycle))
            .OrderBy(x => x.Rank).ThenBy(x => x.Id).ToList();
        if (candidates.Count == 0)
        {
            var decisions = pendingCandidates.Count == 0 ? [] : await context.Platform.ReadDecisionsAsync(
                new ReadDecisionRequest(WorkstreamId: workstreamId), cancellationToken);
            var digest = planningState.Payload.AcceptedHandoffs.TryGetValue(workstreamId, out var acceptedHandoff)
                ? acceptedHandoff.RevisionDigest : string.Empty;
            return EmptySprintCandidateScope(pendingCandidates, currentCycle, decisions, digest, roster.LeadDisplayName);
        }
        var draft = candidates.ToDictionary(t => t.Id);
        var gapsBeforeEstimation = candidates.SelectMany(ticket => MissingDelegations(ticket)
            .Select(requirement => new SprintGap(ticket.Id, SprintTicketEvidence(ticket, requirement, SprintAuthorRole(ticket))))).ToArray();
        candidates = EligibleCandidateScope(candidates, board.Items, estimationOnly: true).ToList();
        if (candidates.Count == 0)
            return await WaitForSprintStaffingAsync(workstreamId, boardId, teamId, plannedSprint, roster,
                draft, gapsBeforeEstimation, context, cancellationToken);

        var planningDigest = source.SourceFingerprint;
        var capacityDirection = await ReadCapacityDirectionAsync(item, workstreamId, boardId, planningDigest, context, cancellationToken);
        if (source.DecisionId is Guid linkedId && capacityDirection is null)
        {
            var linked = (await context.Platform.ReadDecisionsAsync(new(linkedId), cancellationToken))
                .SingleOrDefault(d => d.Id == linkedId && d.WorkstreamId == workstreamId);
            if (linked is null || IsCapacityDecision(linked))
                return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                    "The linked capacity direction is unavailable for the current planning scope. Its owner must reconcile the decision.");
        }
        if (capacityDirection is { Status: DecisionStatuses.Pending })
            return WaitForCapacityDecision(item, capacityDirection, context);
        if (capacityDirection is { Status: not DecisionStatuses.Decided })
            return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                "The linked capacity decision has no current scheduling direction.");
        if (capacityDirection is { Status: DecisionStatuses.Decided })
        {
            var follow = await RequirementDecisions.FollowThroughAsync(capacityDirection,
                await ReadCapacityScopeAsync(workstreamId, planningState.Payload, context, cancellationToken),
                JsonSerializer.SerializeToElement(new { candidates = candidates.Select(c => new { c.Id, c.Title, c.PlanningRevision }) }),
                context, new(Settings.GetGuid("llmProviderId") ?? throw new InvalidOperationException("Configure the planning provider."),
                    Settings.GetString("llmModel")), ResponseOptions(), cancellationToken);
            if (follow.HoldAffectedWork)
            {
                var schedulableUnderDirection = new List<WorkItem>();
                var held = new List<string>();
                foreach (var candidate in candidates)
                {
                    var direction = await AssessSchedulingHoldAsync(capacityDirection, follow, candidate, planningDigest, context, cancellationToken);
                    if (direction.HoldScheduling == false) schedulableUnderDirection.Add(candidate);
                    else held.Add($"{candidate.Identifier ?? candidate.Title}: {direction.Reason}");
                }
                var heldScope = candidates;
                candidates = EligibleCandidateScope(schedulableUnderDirection, board.Items, estimationOnly: true).ToList();
                if (candidates.Count == 0 && schedulableUnderDirection.Count == 0 && preparation is null &&
                    repairSprint is null && !source.WorkItemId.HasValue && currentCycle.OutstandingAuthorityQuestions.Count == 0 &&
                    plannedSprint?.CapacityPoints is null or 0 &&
                    await PrepareDecisionCheckAsync(capacityDirection, follow, heldScope, board, roster,
                        workstream.ProfileDefinitionDigest ?? string.Empty, context, cancellationToken) is { } check)
                    candidates = [check];
                if (candidates.Count == 0)
                    return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                        SchedulingWait + string.Join(" ", held), capacityDirection.DecidedByOrganizationUserId);
            }
        }
        var boundaries = await EstimateBoundariesAsync(candidates, boardId, context, cancellationToken);
        var planningRevision = candidates.Max(x => x.PlanningRevision);
        var roleProposals = new List<(AgentCoordinationSession? Session, AgentCoordinationParticipant Author, EstimateProposalEvidence Evidence,
            GameRoleEstimateCapacityProposalV1 Proposal)>();
        var pendingRoles = new List<string>();
        foreach (var group in candidates.GroupBy(x => (Role: PrimaryExecutionAssignment(x)!.Requirements!.RequiredRoleKey,
                     Installation: PrimaryExecutionAssignment(x)!.AgentInstallationId)).OrderBy(x => x.Key.Role).ThenBy(x => x.Key.Installation))
        {
            var role = group.Key.Role;
            var installationId = group.Key.Installation;
            var teammate = roster.Members.SingleOrDefault(x => x.AgentInstallationId == installationId);
            if (teammate is null)
                return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay), $"The selected {role} installation is no longer on the current roster.");
            var (requestFingerprint, requestPayload) = EstimateRequest(boardId, teamId, sequence, planningRevision,
                planningDigest, role, installationId, group, capacityDirection, boundaries);
            if(installationId?.ToString()==context.InstallationId)
            {
                var payload=requestPayload;
                var generated=await WorkPlanningJudgments.EstimateAsync(payload,requestFingerprint,context,
                    new AgentLlmSelection(Settings.GetGuid("llmProviderId")??throw new InvalidOperationException("Configure the planning provider."),Settings.GetString("llmModel")),ResponseOptions(),cancellationToken);
                var submission=generated.Artifact??throw new InvalidOperationException("The owner assessment is unavailable.");
                var selfProposal=submission.Payload.Deserialize<GameRoleEstimateCapacityProposalV1>()!;
                var assessmentKey = submission.Payload.GetProperty("AssessmentStateKey").GetString()!;
                var evidence=new EstimateProposalEvidence(submission.Key,selfProposal.ProposalDigest,assessmentKey);
                roleProposals.Add((null,new(Guid.Parse(teammate.EmployeeId),teammate.AgentInstallationId!.Value,teammate.DisplayName,role),evidence,selfProposal));
                continue;
            }
            var partner = EstimatePartner(teammate, roster, context.InstallationId);
            if (partner is null)
                return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                    "Waiting for an available estimate-review partner for the Producer-owned work.");
            var (estimateScope, estimateAttempt, session) = await RequestEstimateAsync(partner, boardId, role,
                requestFingerprint, requestPayload, context, cancellationToken);
            if (session.Status is AgentCoordinationStatuses.Blocked or "Failed")
            {
                // A failed estimate request used to be reported as pending and polled forever.
                await RecordRegenerationAsync(estimateScope, estimateAttempt, context, cancellationToken);
                return PersonalTodoResult.RetryLater($"The {role} estimate request failed: {CollaboratorDiagnostic(session)}");
            }
            if (session.Status != AgentCoordinationStatuses.Completed)
            {
                pendingRoles.Add($"{role} ({session.Status})");
                continue; // Start every role's estimation and keep independent completed proposals usable.
            }
            var author = session.Initiator.AgentInstallationId == installationId ? session.Initiator : session.Target;
            var artifact = OwnedEstimateArtifact(session, installationId);
            var proposal = artifact?.Payload.Deserialize<GameRoleEstimateCapacityProposalV1>();
            var expectedIds = group.Select(x => x.Id).OrderBy(x => x).ToList();
            if (artifact is null || proposal is null || proposal.RoleKey != role ||
                proposal.BoardId != boardId || proposal.PlanningRevision != planningRevision ||
                proposal.PlanningDigest != planningDigest ||
                !proposal.Estimates.Select(x => x.WorkItemId).OrderBy(x => x).SequenceEqual(expectedIds) ||
                proposal.Estimates.Any(x => x.EstimatePoints <= 0))
            {
                await RecordRegenerationAsync(estimateScope, estimateAttempt, context, cancellationToken);
                return PersonalTodoResult.RetryLater($"The {role} estimate proposal is stale, incomplete, or not bound to the candidate scope.");
            }
            roleProposals.Add((session, author, new(artifact.Key,artifact.Digest,null), proposal));
        }


        foreach (var sourceProposal in roleProposals)
        {
            foreach (var estimate in sourceProposal.Proposal.Estimates)
            {
                var current = (await context.Platform.Work.ReadBoardAsync(boardId, cancellationToken)).Items
                    .Single(x => x.Id == estimate.WorkItemId);
                var selected = candidates.Single(t => t.Id == current.Id);
                if (current.PlanningRevision != selected.PlanningRevision || PrimaryExecutionAssignment(current)?.SelectionEvidence?.DecisionFingerprint != PrimaryExecutionAssignment(selected)?.SelectionEvidence?.DecisionFingerprint ||
                    PrimaryExecutionAssignment(current)?.AgentInstallationId != sourceProposal.Author.AgentInstallationId)
                    return PersonalTodoResult.RetryLater("The estimate owner or planned work changed. Reconcile only the affected items.");
                if (current.EstimatePoints == estimate.EstimatePoints && current.EstimateProvenance?.SourceDigest == sourceProposal.Evidence.Digest &&
                    current.EstimateProvenance.PlanningRevision == current.PlanningRevision)
                    continue;
                _ = await context.Platform.Work.EstimateAsync(new EstimateWorkItemRequest(boardId, current.Id,
                    estimate.EstimatePoints, current.Revision,
                    $"producer-estimate:{current.Id:N}:{sourceProposal.Evidence.Digest}")
                {
                    Provenance = new WorkEstimateProvenance(sourceProposal.Author.OrganizationUserId,
                        sourceProposal.Author.AgentInstallationId, sourceProposal.Session?.Id??Guid.Empty,
                        sourceProposal.Session?.Revision??0, sourceProposal.Evidence.Digest,
                        ConfidenceValue(estimate.Confidence)) {
                            AssessmentStateKey=sourceProposal.Evidence.AssessmentStateKey,
                            PlanningRevision=candidates.Single(t=>t.Id==estimate.WorkItemId).PlanningRevision
                        }
                }, cancellationToken);
            }
        }

        if (pendingRoles.Count > 0)
            return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                $"Role estimation is pending: {string.Join(", ", pendingRoles)}.");
        var actual = await ReadManagerTeamAsync(teamId, context, cancellationToken, workstreamId);
        if (actual is null || actual.Revision != roster.Revision)
            return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                "Staffing changed during estimation. Reconcile the draft against the current team.", null, RosterWait(teamId, roster));
        board = await context.Platform.Work.ReadBoardAsync(boardId, cancellationToken);
        var estimated = candidates.ToDictionary(c => c.Id);
        candidates = board.Items.Where(t => estimated.TryGetValue(t.Id, out var prior) &&
            t.PlanningRevision == prior.PlanningRevision && PrimaryExecutionAssignment(t)?.AgentInstallationId ==
                PrimaryExecutionAssignment(prior)?.AgentInstallationId && IsSprintCandidate(t, planningSprints,authorizedCorrections)).ToList();
        var gaps = new List<SprintGap>();
        var staffed = new List<WorkItem>();
        var unspecified = new HashSet<string>();
        var groupByStory = currentCycle.AdaptivePlanning && authorizedCorrections.Count == 0;
        var selectedByStory = board.Items.Where(t => draft.ContainsKey(t.Id) && t.ParentItemId.HasValue &&
                t.ExecutionMode == WorkItemExecutionModes.Executable && t.Status is not ("Completed" or "Done" or "Cancelled"))
            .ToLookup(t => t.ParentItemId!.Value);
        foreach (var group in candidates.GroupBy(t => groupByStory ? t.ParentItemId ?? t.Id : t.Id))
        {
            // Check each selected Story once. Include provisional siblings awaiting estimates,
            // but leave the rest of the Story to the separate delivery plan.
            var scope = groupByStory && group.First().ParentItemId.HasValue ? selectedByStory[group.Key] : group;
            var unknown = scope.Where(t => PrimaryExecutionAssignment(t)?.Requirements is null &&
                t.Planning?.DelegationRecommendations.Any(d => d.StageKey == "specialist-execution") != true).ToArray();
            if (unknown.Length > 0)
            {
                foreach (var t in unknown) unspecified.Add(t.Identifier ?? t.Title);
                continue;
            }
            var missing = scope.SelectMany(t => MissingSprintStaff(t, actual, board.Board.ManagerOrganizationUserId,
                currentCycle.AdaptivePlanning).Select(g => new SprintGap(t.Id, g))).ToArray();
            if (missing.Length == 0) staffed.AddRange(group);
            else gaps.AddRange(missing);
        }
        var schedulable = new List<WorkItem>();
        foreach (var candidate in staffed)
        {
            var assigned = PrimaryExecutionAssignment(candidate)!;
            var owner = roleProposals.Single(p => p.Author.AgentInstallationId == assigned.AgentInstallationId &&
                p.Proposal.RoleKey == assigned.Requirements!.RequiredRoleKey);
            if (owner.Proposal.Blockers.Count > 0 &&
                await PreventsSchedulingAsync(candidate, owner.Proposal, owner.Evidence.Digest,
                    boundaries.GetValueOrDefault(candidate.Id), context, cancellationToken))
                continue;
            schedulable.Add(candidate);
        }
        var eligible = EligibleCandidateScope(schedulable, board.Items);
        var selectedCandidates = SelectDependencyOrderedScope(eligible, repairSprint is null ? plannedSprint?.CapacityPoints : null);
        if (selectedCandidates.Count == 0)
        {
            if (gaps.Count == 0 && unspecified.Count > 0)
                return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                    "Assign an accountable role or revise the draft for: " + string.Join(", ", unspecified));
            if (gaps.Count == 0)
                return await ResolveCapacityShortfallAsync(item, workstreamId, boardId, planningDigest,
                    planningState.Payload, JsonSerializer.SerializeToElement(new { candidates = candidates.Select(c => new { c.Id, c.Title, c.EstimatePoints }),
                        assignedAgents = roleProposals.Select(p => new { p.Author, p.Proposal.Assumptions, p.Proposal.Blockers,
                            sourceSession = p.Session?.Id, sourceDigest = p.Evidence.Digest }) }), context, cancellationToken,
                    // Keep identities in the decision receipt. Present the owner evidence
                    // alongside the affected assignments in reproducible order.
                    JsonSerializer.SerializeToElement(new {
                        assessments = roleProposals.Select(p => new {
                            work = candidates.Where(c => p.Proposal.Estimates.Any(e => e.WorkItemId == c.Id))
                                .Select(c => new { c.Title, c.EstimatePoints, scope = boundaries.GetValueOrDefault(c.Id)?.Assignment })
                                .OrderBy(c => c.Title, StringComparer.Ordinal).ThenBy(c => c.EstimatePoints)
                                .ThenBy(c => c.scope, StringComparer.Ordinal),
                            p.Proposal.Assumptions, p.Proposal.Blockers
                        }).OrderBy(a => JsonSerializer.Serialize(a), StringComparer.Ordinal)
                    }));
            return await WaitForSprintStaffingAsync(workstreamId, boardId, teamId, plannedSprint, actual,
                draft, gaps.Concat(gapsBeforeEstimation).ToArray(), context, cancellationToken);
        }
        var structuralIssues=WorkPlanningReadiness.Validate(selectedCandidates);
        if(structuralIssues.Count>0)
            return PersonalTodoResult.Blocked("Reconcile current planning: "+string.Join(" ",structuralIssues.Select(i=>$"{i.ItemId:D} {i.Code}: {i.Message}")));
        // Semantic advice is commissioned by the adaptive review when its question
        // calls for it. Structure/provenance is shared validation, not a QA judgment.
        // Retain the older protocol for non-adaptive projects already using it.
        var reviewScope = selectedCandidates.Where(t => !currentCycle.AdaptivePlanning).ToArray();
        var qaFingerprint = ProducerPolicyFingerprint.Digest(string.Join("|", boardId, sequence, planningRevision, actual.Revision,
            planningDigest, string.Join(",", selectedCandidates.OrderBy(x => x.Id).Select(x =>
                $"{x.Id}:{x.PlanningRevision}:{x.EstimateProvenance?.SourceDigest}:{PrimaryExecutionAssignment(x)?.AgentInstallationId}"))));
        AgentCoordinationSession? qaSession = null;
        string readinessDigest = qaFingerprint;
        if (reviewScope.Length > 0)
        {
            var qa = SelectRoleMember(actual, VideoGameRoleKeys.QualityAssurance);
            if (qa is null)
                return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay), "The selected verification work awaits an eligible QA reviewer.");
            var qaRequest = new GameQaSprintReadinessRequestV1(boardId, planningRevision, planningDigest,
                reviewScope.Select(ToSprintCandidate).OrderBy(x => x.WorkItemId).ToList(), qaFingerprint);
            qaSession = await EnsureTypedBoardSessionAsync(qa, boardId, "QA sprint-readiness assessment",
                "Assess the exact estimated candidate scope for testable requirements, acceptance criteria, dependencies, artifact integrity, assignment coverage, and sprint readiness.",
                ["Every candidate receives an explicit readiness decision.", "Blocking findings remain visible.",
                    "The assessment binds the exact planning revision and digest."],
                "video-game.production.qa-readiness-request.v1", qaFingerprint, qaRequest,
                $"producer-qa-readiness:{qaFingerprint}", context, cancellationToken);
            if (qaSession.Status is AgentCoordinationStatuses.Blocked or AgentCoordinationStatuses.Cancelled)
                return PersonalTodoResult.Blocked("QA readiness is blocked and the candidate work remains in Backlog.");
            if (qaSession.Status != AgentCoordinationStatuses.Completed)
                return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                    "Waiting for QA sprint-readiness evidence.");
            var qaArtifact = qaSession.Turns.LastOrDefault(x =>
                x.SpeakerOrganizationUserId == qaSession.Target.OrganizationUserId && x.Artifact is { IsFinalPage: true } &&
                x.Artifact.Type == "video-game.production.qa-sprint-readiness-assessment.v1")?.Artifact;
            var assessment = qaArtifact?.Payload.Deserialize<GameQaSprintReadinessAssessmentV1>();
            if (qaArtifact is null || assessment is null || !assessment.Ready ||
                assessment.PlanningRevision != planningRevision || assessment.PlanningDigest != planningDigest ||
                !assessment.ReadyWorkItemIds.OrderBy(x => x).SequenceEqual(reviewScope.Select(x => x.Id).OrderBy(x => x)) ||
                assessment.Findings.Any(x => x.Blocking))
                return PersonalTodoResult.Blocked("QA did not approve the exact current candidate scope for Ready.");
            readinessDigest = qaArtifact.Digest;
        }

        var beforeCommit = await context.Platform.Work.ReadBoardAsync(boardId, cancellationToken);
        var teamBeforeCommit = await ReadManagerTeamAsync(teamId, context, cancellationToken, workstreamId);
        if (capacityDirection is not null && !await CapacityDirectionCurrentAsync(capacityDirection.Id, capacityDirection.Revision,
            workstreamId, context, cancellationToken))
            return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                "The manager's capacity direction changed during preparation. Reassess the current decision.");
        if (teamBeforeCommit?.Revision != actual.Revision || selectedCandidates.Any(t => !beforeCommit.Items.Any(now =>
            now.Id == t.Id && now.Revision == t.Revision && now.PlanningRevision == t.PlanningRevision)))
            return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                "The team or candidate tickets changed during review. Reconcile the draft again.");
        var readyColumn = board.Columns.SingleOrDefault(x => string.Equals(x.Name, "Ready", StringComparison.OrdinalIgnoreCase));
        if (readyColumn is null)
            return PersonalTodoResult.Blocked("The pinned profile does not expose a Ready column.");

        var sprints = await context.Platform.Work.ListSprintsAsync(boardId, cancellationToken);
        async Task<PersonalTodoResult?> MarkReadyAsync()
        {
            foreach (var candidate in selectedCandidates)
            {
                var current = (await context.Platform.Work.ReadBoardAsync(boardId, cancellationToken)).Items.Single(x => x.Id == candidate.Id);
                if (current.PlanningRevision != candidate.PlanningRevision || current.EstimateProvenance?.SourceDigest != candidate.EstimateProvenance?.SourceDigest)
                    return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay), "Candidate planning changed before commitment.");
                if (current.ColumnId != readyColumn.Id)
                    current = await context.Platform.Work.MoveItemAsync(new MoveWorkItemRequest(boardId, current.Id,
                        readyColumn.Id, current.Revision, $"producer-ready:{current.Id:N}:{readinessDigest}"), cancellationToken);
                if (qaSession is not null && reviewScope.Any(t => t.Id == current.Id))
                {
                    _ = await context.Platform.Work.CommentAsync(new CommentOnWorkItemRequest(boardId, current.Id,
                        "QA approved this planning revision for sprint readiness.",
                        $"producer-ready-evidence:{current.Id:N}:{readinessDigest}")
                    {
                        Kind = "qa-sprint-readiness", CoordinationSessionId = qaSession.Id, ArtifactDigest = readinessDigest
                    }, cancellationToken);
                }
            }
            return null;
        }

        if (preparation != null)
        {
            if (!sprints.Any(s => s.Id == preparation.Sprint && s.Status == "Active") ||
                !preparation.Inputs.SetEquals(selectedCandidates.Select(t => t.Id)))
                return PersonalTodoResult.Blocked("Complete planning, estimates and staffing for all active sprint prerequisites.");
            // Membership and dependency changes belong exclusively to the atomic replan.
            return await MarkReadyAsync() ?? await preparation.Continue();
        }
        var retained = sprints.SingleOrDefault(s => s.Status == "AwaitingAcceptance");
        if (sprints.Any(x => x.Status == "Active") || retained?.Id != repairSprint?.Id ||
            (retained?.Sequence ?? PlanningSprintSequence(sprints)) != sequence)
            return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                "The sprint sequence changed during readiness review; re-read current scope before committing work.");
        if (retained is not null && !authorizedCorrections.SetEquals(selectedCandidates.Select(t => t.Id)))
            return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                "Complete estimates and staffing for all linked repairs before resuming the original sprint.");
        var sprint = retained ?? PlannedSprint(sprints);
        if (sprint is null)
            sprint = await context.Platform.Work.CreateSprintAsync(new CreateWorkSprintRequest(boardId,
                $"Production Sprint {sequence}", selectedCandidates.Count == 1
                    ? selectedCandidates[0].Title
                    : $"Deliver the next increment for {board.Board.Name}.",
                null, null,
                SprintCreationKey(boardId, planningDigest, sequence)) { Sequence = sequence }, cancellationToken);
        if ((retained is null && sprint.Status != "Planned") || sprint.Sequence is { } returnedSequence && returnedSequence != sequence)
            return PersonalTodoResult.RetryLater("Sprint creation returned a historical or conflicting sprint; no candidate scope was changed.");
        if (retained is null && sprint.CapacityPoints > 0 && selectedCandidates.Sum(t => t.EstimatePoints) > sprint.CapacityPoints)
            return PersonalTodoResult.RetryLater("Sprint capacity changed before commitment.");
        if (await MarkReadyAsync() is { } problem) return problem;

        // Tentative draft tickets that cannot be committed return to the unscheduled backlog.
        foreach (var deferred in board.Items.Where(x => retained is null && x.SprintId == sprint.Id && !selectedCandidates.Any(s => s.Id == x.Id)))
            await context.Platform.Work.SetItemSprintAsync(new SetWorkItemSprintRequest(boardId, deferred.Id, null,
                deferred.Revision, $"producer-defer-draft:{sprint.Id:N}:{deferred.Id:N}:{deferred.Revision}"), cancellationToken);
        foreach (var candidate in selectedCandidates)
        {
            var current = (await context.Platform.Work.ReadBoardAsync(boardId, cancellationToken)).Items.Single(x => x.Id == candidate.Id);
            if (current.SprintId is null)
                _ = await context.Platform.Work.SetItemSprintAsync(new SetWorkItemSprintRequest(boardId,
                    current.Id, sprint.Id, current.Revision, $"producer-scope:{sprint.Id:N}:{current.Id:N}:{current.Revision}"), cancellationToken);
        }
        if (currentCycle.AdaptivePlanning)
        {
            var receipt = new SprintPreparation(PreparedScope(selectedCandidates, actual.Revision), readinessDigest) {
                CapacityDecisionId = capacityDirection?.Id, CapacityDecisionRevision = capacityDirection?.Revision
            };
            await new RevisionSafeProjectState(context.Platform).MergeAsync<SprintPreparation>(PreparationKey(sprint.Id),
                "producer.sprint-preparation.v1", 1, _ => receipt, new Dictionary<string, string>(),
                $"prepare-scope:{sprint.Id:N}:{readinessDigest}:{sprint.Revision}", cancellationToken);
        }
        // The board's numeric field records the prepared scope. An AI owner's workload never limits selection.
        var plannedPoints = selectedCandidates.Sum(t => t.EstimatePoints!.Value);
        if (retained is null && !(sprint.CapacityPoints > 0))
            sprint = await context.Platform.Work.SetSprintCapacityAsync(new SetWorkSprintCapacityRequest(boardId,
                sprint.Id, plannedPoints, sprint.Revision, $"producer-capacity:{sprint.Id:N}:{readinessDigest}"), cancellationToken);
        _ = await EnsureCommitmentAsync(
            retained is null ? $"{SprintReadinessCommitmentPrefix}{sprint.Id:N}:{planningRevision}" :
                $"{SprintReadinessCommitmentPrefix}{sprint.Id:N}:repair:{readinessDigest}",
            $"Preflight sprint {sprint.Name}",
            "Revalidate any required review, exact staffing and assignment evidence, estimates, dependencies, and artifact package before starting execution.",
            WorkPriorities.Critical, source with { SprintId = sprint.Id, CoordinationSessionId = qaSession?.Id,
                SourceFingerprint = $"{planningRevision}:{readinessDigest}" }, context, cancellationToken);
        return PersonalTodoResult.Completed($"Reconciled estimates and staffing, and planned {sprint.Name} with {selectedCandidates.Count} executable tickets totaling {plannedPoints} estimated points.");
    }

    private async Task<PersonalTodoResult> ReconcileSprintReadinessAsync(
        PersonalTodoItem item,
        AgentRuntimeContext context,
        CancellationToken cancellationToken)
    {
        if (item.WorkContext?.BoardId is not { } boardId || item.WorkContext.SprintId is not { } sprintId)
            return PersonalTodoResult.Blocked("The sprint-readiness commitment is missing board or sprint context.");
        var sprints = await context.Platform.Work.ListSprintsAsync(boardId, cancellationToken);
        var sprint = sprints.SingleOrDefault(x => x.Id == sprintId);
        if (sprint is null) return PersonalTodoResult.Blocked("The authoritative sprint no longer exists.");
        var returning = sprint.Status == "AwaitingAcceptance" && item.WorkContext.WorkItemId.HasValue;
        if (!returning && !string.Equals(sprint.Status, "Planned", StringComparison.OrdinalIgnoreCase))
            return PersonalTodoResult.Completed($"Sprint {sprint.Name} is already {sprint.Status}.");
        if (!returning && !(sprint.CapacityPoints > 0))
            return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay), "This sprint is still a provisional draft awaiting estimates and staffing.");
        // Authority can change between QA preparation and start. Recheck the current scope,
        // rather than letting an old readiness callback start decision-dependent work.
        var state = await context.Platform.ReadOperatingStateAsync<ProducerOperatingState>(ProjectStateKeys.Portfolio("producer"), cancellationToken);
        if (item.WorkContext.WorkstreamId is not { } project || state?.Payload.PlanningCycles.TryGetValue(project, out var cycle) != true || cycle is null)
            return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                "Current planning evidence is required before finalizing sprint scope.");
        var current = await context.Platform.Work.ReadBoardAsync(boardId, cancellationToken);
        var holds = await InputHoldsAsync(current, sprints, context, cancellationToken);
        if (holds.Problem != null || current.Items.Any(t => t.SprintId == sprintId && holds.Items.Contains(t.Id)))
            return PersonalTodoResult.Blocked(holds.Problem ?? "The proposed sprint contains a ticket awaiting an unfinished prerequisite.");
        var fixes = returning ? await ReadAuthorizedCorrectiveItemsAsync(project, boardId, item.WorkContext.WorkItemId!.Value,
            context, cancellationToken) : null;
        if (fixes is not null && (fixes.Count == 0 || !fixes.SetEquals(current.Items.Where(t => t.SprintId == sprintId &&
            t.ExecutionMode == WorkItemExecutionModes.Executable && t.Status is not ("Completed" or "Cancelled")).Select(t => t.Id))))
            return PersonalTodoResult.Completed("This repair preparation is no longer the current pending scope.");
        cycle = await ReadScopedPlanningGatesAsync(cycle, state.Payload, current, context, cancellationToken);
        var heldTickets = current.Items.Where(x => x.SprintId == sprintId && (fixes is null || fixes.Contains(x.Id)) && cycle.ConfirmedHoldItems.Contains(x.Id)).ToArray();
        if (heldTickets.Length > 0)
        {
            if (returning) return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                "The assigned repairs await a planning decision.");
            foreach (var held in heldTickets)
                await context.Platform.Work.SetItemSprintAsync(new(boardId, held.Id, null, held.Revision,
                    $"ceo-hold:{sprintId:N}:{held.Id:N}:{held.Revision}"), cancellationToken);
            return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                "Marcus confirmed a scoped CEO hold. Recheck readiness for the remaining sprint work.");
        }
        if (current.Items.Any(x => x.SprintId == sprintId && (fixes is null || fixes.Contains(x.Id)) && x.ExecutionMode == WorkItemExecutionModes.Executable &&
            !CanPrepareWithPlanningDecisions(x, cycle)))
            return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                "Sprint scope includes implementation that still depends on an unresolved planning decision.");
        SprintPreparation? preparation = null;
        if (cycle.AdaptivePlanning && item.WorkContext.TeamId is Guid teamId)
        {
            var team = await ReadManagerTeamAsync(teamId, context, cancellationToken, project);
            var receipt = await context.Platform.ReadOperatingStateAsync<SprintPreparation>(PreparationKey(sprintId), cancellationToken);
            preparation = receipt?.Payload;
            var scope = current.Items.Where(t => t.SprintId == sprintId && (fixes is null || fixes.Contains(t.Id)) && t.ExecutionMode == WorkItemExecutionModes.Executable).ToArray();
            if (team is null) return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay), "Waiting for the current project roster.");
            if (scope.Length == 0 || receipt?.Payload.Scope != PreparedScope(scope, team.Revision) ||
                scope.Any(t => MissingSprintStaff(t, team, current.Board.ManagerOrganizationUserId, true).Count != 0) ||
                (receipt.Payload.CapacityDecisionId is Guid decisionId && !await CapacityDirectionCurrentAsync(decisionId,
                    receipt.Payload.CapacityDecisionRevision, project, context, cancellationToken)))
            {
                if (returning)
                {
                    await EnsureCommitmentAsync($"{EstimationCommitmentPrefix}repair:{sprintId:N}:{team.Revision}:{item.WorkContext.WorkItemId:N}",
                        "Reassess repair scope", "Recheck estimates and staffing for the assigned repairs.", WorkPriorities.Critical,
                        item.WorkContext with { SprintId = null, SourceFingerprint = cycle.ReconciledDigest }, context, cancellationToken);
                    return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay), "Repair staffing or scope changed.");
                }
                var renewed = await context.Platform.Work.SetSprintCapacityAsync(new(boardId, sprintId, null, sprint.Revision,
                    $"reassess-staff:{sprintId:N}:{sprint.Revision}"), cancellationToken);
                await EnsureCommitmentAsync(SprintEstimationCorrelation(boardId, cycle.ReconciledDigest!, renewed.Sequence ?? 1) + ":" + renewed.Revision,
                    "Reassess staffing and scope", "Reconcile the current estimates, team and selected work before readiness.", WorkPriorities.Critical,
                    item.WorkContext with { SprintId = null, SourceFingerprint = cycle.ReconciledDigest,
                        DecisionId = receipt?.Payload.CapacityDecisionId ?? item.WorkContext.DecisionId }, context, cancellationToken);
                return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay), "The sprint preparation evidence changed. Reassess the selected work and staffing.");
            }
        }
        var deliveryWait = await FinalizeSprintDeliveriesAsync(item, boardId, sprintId, context, cancellationToken);
        if (deliveryWait is not null)
            return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(StaffingRecheckDelay(deliveryWait, CoordinationReviewDelay)), deliveryWait);
        var start = new StartWorkSprintExecutionRequest(boardId, sprintId, sprint.Revision,
            $"producer-readiness:{sprintId:N}:{sprint.Revision}");
        var preflight = await context.Platform.Work.PreflightSprintAsync(start, cancellationToken);
        PersonalTodoDependency? dependency = null;
        if (!preflight.IsValid && preflight.Errors.Any(x => x.Code == "item.pipeline_readiness"))
        {
            var snapshot = await context.Platform.Pipelines.ReadAsync(project, cancellationToken);
            var latest = snapshot.Definitions.OrderByDescending(p => p.Revision).FirstOrDefault();
            // Activation can race preflight. Never start from the event or snapshot alone.
            if (latest?.Status == "Active" || snapshot.Readiness?.Status == "SourceOnly")
                preflight = await context.Platform.Work.PreflightSprintAsync(start, cancellationToken);
            if (preflight.Errors.Any(x => x.Code == "item.pipeline_readiness"))
                dependency = new(ProjectPipelineCapabilities.Changed, project,
                    latest == null ? "missing" : $"{latest.Revision}:{latest.Status}");
        }
        if (!preflight.IsValid)
            return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                "Sprint preflight is waiting: " + string.Join("; ", preflight.Errors.Select(x => x.Message)), null, dependency);
        if (preparation?.CapacityDecisionId is Guid selectedDirection && !await CapacityDirectionCurrentAsync(selectedDirection,
            preparation.CapacityDecisionRevision, project, context, cancellationToken))
            return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                "The manager's capacity direction changed during preflight. Reassess before starting the sprint.");
        if (!returning && cycle.AdaptivePlanning && current.Items.Any(t => t.SprintId == sprintId &&
            (t.Delivery?.DeliveryKind == "Artifact" || t.Planning?.DeliveryKind == "Artifact")))
            await CoordinateDocumentInputsAsync(boardId, sprintId, context, cancellationToken);
        _ = await context.Platform.Work.StartSprintExecutionAsync(start, cancellationToken);
        return PersonalTodoResult.Completed($"Started sprint {sprint.Name} after authoritative preflight passed.");
    }

    private static AgentTeammate? SelectRoleMember(AgentTeamContext roster, string roleKey) =>
        roster.Members.Where(x => x.IsAvailable && x.AgentInstallationId.HasValue &&
                string.Equals(x.RuntimeEligibility, "Eligible", StringComparison.OrdinalIgnoreCase) &&
                RoleTaxonomy.SatisfiesRole(x.DeclaredRoleKeys, roleKey))
            .OrderBy(x => x.AgentInstallationId).FirstOrDefault();

    internal static async Task<AgentCoordinationSession> EnsurePlanningSessionAsync(
        AgentTeammate teammate,
        Guid boardId,
        GameProductionPlanningCycleV1 cycle,
        string subject,
        string objective,
        string expectedArtifactType,
        IReadOnlyList<ArtifactPackageMemberDigest> members,
        IReadOnlyList<string> managerDirections,
        AgentRuntimeContext context,
        CancellationToken cancellationToken, string? additionalContext = null, Guid? existingSessionId = null, bool progressivePlanning = false,
        RoleRepairRequest? roleRepair = null, ProgressivePlanningProgress? retainedProgress = null, bool adaptive = false, int generationRetry = 0)
    {
        var reviewDigest = ProducerPolicyFingerprint.Digest(JsonSerializer.Serialize(managerDirections));
        var directionReview = progressivePlanning && retainedProgress is not null &&
            retainedProgress.DirectionsDigest != reviewDigest;
        if (!Guid.TryParse(teammate.EmployeeId, out var targetUserId))
            throw new InvalidOperationException($"{subject} target has no authoritative organization-user identity.");
        if (existingSessionId is { } retainedId)
        {
            var retained = await context.Platform.Communication.ReadCoordinationAsync(retainedId, cancellationToken);
            var artifact = retained.Turns.LastOrDefault(x => x.Artifact?.Type == expectedArtifactType)?.Artifact;
            var retainedCycle = expectedArtifactType == "video-game.production.technical-delivery-proposal.v1"
                ? artifact?.Payload.Deserialize<GameTechnicalDeliveryProposalV1>()?.Cycle
                : artifact?.Payload.Deserialize<GameDesignerBacklogProposalV1>()?.Cycle;
            if (retained.Status == "Completed" && retained.Target.OrganizationUserId == targetUserId &&
                retained.BoardSource?.BoardId == boardId && retainedCycle is not null &&
                retainedCycle.PlanningFingerprint == cycle.PlanningFingerprint && retainedCycle.ApprovedPackageId == cycle.ApprovedPackageId &&
                retainedCycle.ApprovedPackageVersion == cycle.ApprovedPackageVersion && retainedCycle.ApprovedPackageDigest == cycle.ApprovedPackageDigest &&
                (!progressivePlanning || artifact?.Payload.TryGetProperty("progressivePlanning", out _) == true) &&
                (!directionReview || ReadProgressiveEvidence(artifact!) is { Phase: "Direction" } exactReview &&
                    exactReview.ReviewedDirectionsDigest == reviewDigest && exactReview.ScopeKey == retainedProgress!.ScopeKey))
                return retained;
        }
        var message = $"Planning cycle {cycle.PlanningFingerprint}. {objective}" +
            PlanningResponseRequirements(expectedArtifactType, progressivePlanning) + " " +
            "The exact supplied source package is accepted for planning; historical pending-approval text does not reopen its approval. Delegated design work and future evidence are work, not new approval requirements.";
        if (!string.IsNullOrWhiteSpace(additionalContext)) message += "\n" + additionalContext;
        if (!progressivePlanning && managerDirections.Count > 0)
            message += " Incorporate these recorded Video Game Director decisions into the proposal and close only the questions they resolve: " +
                string.Join(" ", managerDirections);
        var sessionKey = managerDirections.Count == 0
            ? $"producer-planning-session:{cycle.PlanningFingerprint}:{targetUserId:N}"
            : $"producer-planning-session:direction:{ProducerPolicyFingerprint.Digest(
                JsonSerializer.Serialize(new { cycle.PlanningFingerprint, targetUserId, managerDirections }))}:directions-v2";
        // The board coordination request carries this message durably to the
        // specialist. A parallel direct chat turn can block the same agent.
        async Task<AgentCoordinationSession> StartAsync(StartBoardCoordinationRequest candidate)
        {
            var attachment = candidate.Artifact!;
            if (progressivePlanning && managerDirections.Count > 0)
                attachment = await ReferenceDirectionsAsync(attachment, cycle, managerDirections, context.Platform.Artifacts, cancellationToken);
            var handoff = BoundPlanningHandoff(candidate.InitialMessage, attachment);
            return await context.Platform.Communication.StartBoardCoordinationAsync(candidate with
                { InitialMessage = handoff.Message, Artifact = handoff.Artifact }, cancellationToken);
        }
        var start = new StartBoardCoordinationRequest(targetUserId, boardId, subject, objective,
                ["Proposal binds the exact planning cycle.", "Every leaf has testable acceptance criteria and one accountable role.",
                    "Required and preferred skills are explicit; estimates are not invented."],
                message, sessionKey, roleRepair is null ? PlanningArtifact(cycle, members) : RoleRepairArtifact(cycle, members, roleRepair));
        if (directionReview)
            start = start with { IdempotencyKey = BoundedMutationKey(start.IdempotencyKey + ":direction-review-v2"),
                InitialMessage = "Review the recorded direction against the existing frozen scope. Do not regenerate containers, dependencies, coverage or task briefs. " + start.InitialMessage,
                Artifact = ProgressiveRequestArtifact(cycle, members, new("Direction", retainedProgress!.DirectionsDigest,
                    retainedProgress.ScopeKey, retainedProgress.OutlineDigest, DetailedStoryKeys: [], ReviewDirectionsDigest: reviewDigest, ManagerDirections: managerDirections, Adaptive: adaptive)) };
        else if (progressivePlanning)
            start = start with { IdempotencyKey = BoundedMutationKey(start.IdempotencyKey + (adaptive ? ":adaptive-v2" : ":progressive-v2")),
                InitialMessage = "Publish the complete approved scope as an outline first. Do not detail the entire game. " + start.InitialMessage,
                Artifact = ProgressiveRequestArtifact(cycle, members, new("Outline", reviewDigest,
                    ManagerDirections: managerDirections.Count == 0 ? null : managerDirections, Adaptive: adaptive)) };
        // After a failed generation the same request key would return the same failed session forever.
        if (generationRetry > 0)
            start = start with { IdempotencyKey = BoundedMutationKey(start.IdempotencyKey + ":generation-retry-" + generationRetry) };
        var session = await StartAsync(start);
        if (NeedsPlanningContextRecovery(session))
            session = await StartAsync(
                start with { IdempotencyKey = start.IdempotencyKey + ":context-v2" });
        if (NeedsPlanningDocumentRecovery(session))
            session = await StartAsync(
                start with { IdempotencyKey = start.IdempotencyKey + ":documents-v1" });
        if (NeedsPlanningFormatRecovery(session))
            session = await StartAsync(
                start with { IdempotencyKey = start.IdempotencyKey + ":format-v1" });
        if (NeedsCompactPlanningRecovery(session))
            session = await StartAsync(
                start with {
                    IdempotencyKey = start.IdempotencyKey + ":compact-v1",
                    InitialMessage = message + " The prior technical proposal had malformed JSON in a large deliveryItems array. " +
                        "Regenerate a complete Epic > Story > Task proposal with concise text; never combine independently deliverable tasks to reduce the count. " +
                        "Preserve every accepted deliverable, including independently testable engineering and QA work; " +
                        "use concise descriptions and return the typed artifact only after validation."
                });
        if (NeedsDesignerHierarchyRecovery(session))
            session = await StartAsync(
                start with {
                    IdempotencyKey = start.IdempotencyKey + ":hierarchy-v1",
                    InitialMessage = message + " Correct the previous proposal: every feature must name a milestone parent included in this proposal. Preserve the accepted scope."
                });
        if (NeedsTechnicalHierarchyRecovery(session))
        {
            var prior = session.Turns.Last(x => x.Artifact?.Type == expectedArtifactType).Artifact!
                .Payload.Deserialize<GameTechnicalDeliveryProposalV1>()!;
            var retained = string.Join("; ", prior.DeliveryItems.Select(x =>
                $"{x.ProposalKey} ({x.WorkItemTypeKey}: {x.Title})"));
            session = await StartAsync(
                start with {
                    IdempotencyKey = start.IdempotencyKey + ":hierarchy-v1",
                    InitialMessage = message + " Correct the previous proposal into an Epic > Story > Task hierarchy. " +
                        "Keep these existing proposal keys and work types so published tickets can be reparented without duplication: " +
                        retained + ". Add testable Story containers under Epics, then parent every Task and spike under a Story."
                });
        }
        return session;
    }

    private static async Task<AgentCoordinationSession> EnsureTypedBoardSessionAsync<T>(
        AgentTeammate teammate,
        Guid boardId,
        string subject,
        string objective,
        IReadOnlyList<string> successCriteria,
        string artifactType,
        string artifactKey,
        T payload,
        string idempotencyKey,
        AgentRuntimeContext context,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(teammate.EmployeeId, out var targetUserId))
            throw new InvalidOperationException($"{subject} target has no authoritative organization-user identity.");
        return await context.Platform.Communication.StartBoardCoordinationAsync(
            new StartBoardCoordinationRequest(targetUserId, boardId, subject, objective, successCriteria,
                objective + BoardResponseRequirements(artifactType), idempotencyKey,
                new AgentCoordinationArtifactSubmission(artifactType, "1.0", artifactKey, 1, true,
                    JsonSerializer.SerializeToElement(payload))), cancellationToken);
    }

    private static decimal ConfidenceValue(string confidence) => confidence.Trim().ToLowerInvariant() switch
    {
        "high" => 0.9m,
        "medium" => 0.7m,
        "low" => 0.4m,
        _ => 0.5m
    };

    private static GameSprintCandidateV1 ToSprintCandidate(WorkItem item)
    {
        var assignment = PrimaryExecutionAssignment(item)!;
        return new GameSprintCandidateV1(item.Id, item.Title,
            assignment.Requirements!.RequiredRoleKey,
            item.Planning?.Requirements ?? [], item.Planning?.AcceptanceCriteria ?? [],
            item.Planning?.Constraints ?? [], item.Planning?.DependencyItemIds ?? [],
            item.Planning?.ArtifactPackageDigest?.Sha256 ?? string.Empty,
            assignment.SelectionEvidence!.DecisionFingerprint,
            item.EstimatePoints, item.EstimateProvenance?.SourceDigest);
    }

    internal static IReadOnlyList<WorkItem> SelectDependencyOrderedScope(IReadOnlyList<WorkItem> candidates, decimal? capacity = null)
    {
        var candidateIds = candidates.Select(x => x.Id).ToHashSet();
        var selected = new List<WorkItem>();
        var selectedIds = new HashSet<Guid>();
        decimal selectedPoints = 0;
        var remaining = candidates.OrderBy(x => x.Rank).ThenBy(x => x.Id).ToList();
        while (remaining.Count > 0)
        {
            var progressed = false;
            foreach (var candidate in remaining.ToList())
            {
                if (SchedulingInputs(candidate).Any(id => candidateIds.Contains(id) && !selectedIds.Contains(id)))
                    continue;
                if (capacity > 0 && selectedPoints + candidate.EstimatePoints > capacity)
                    continue;
                selectedPoints += candidate.EstimatePoints ?? 0;
                selected.Add(candidate);
                selectedIds.Add(candidate.Id);
                remaining.Remove(candidate);
                progressed = true;
            }
            if (!progressed) break;
        }
        return selected;
    }

    private static async Task PersistPlanningCycleAsync(
        PlatformCapabilityClient platform,
        ProducerOperatingState current,
        ProducerPlanningCycleState cycle,
        CancellationToken cancellationToken)
    {
        await DurableAgentState.UpdateAsync<ProducerOperatingState>(platform, ProjectStateKeys.Portfolio("producer"),
            "com.csweet.video-game.producer-operating-state.v1", 1,
            latest => (latest ?? current) with {
                PlanningCycles = new Dictionary<Guid, ProducerPlanningCycleState>(latest?.PlanningCycles ?? current.PlanningCycles) { [cycle.WorkstreamId] = cycle },
                UpdatedAt = cycle.UpdatedAt
            }, cancellationToken);
    }

    internal static string PlanningStateMutationKey(Guid project, string fingerprint, DateTimeOffset updated) =>
        BoundedMutationKey($"producer-planning-state:{project:N}:{fingerprint}:{updated.UtcTicks}");

    internal static async Task<int> PublishCanonicalBacklogAsync(
        Guid boardId,
        AgentTeamContext roster,
        GameProductionPlanningCycleV1 cycle,
        IReadOnlyList<ArtifactPackageMemberDigest> memberDigests,
        AgentCoordinationSession designerSession,
        AgentCoordinationArtifact designerArtifact,
        GameDesignerBacklogProposalV1 designer,
        AgentCoordinationSession technicalSession,
        AgentCoordinationArtifact technicalArtifact,
        GameTechnicalDeliveryProposalV1 technical,
        AgentRuntimeContext context,
        CancellationToken cancellationToken, IReadOnlyList<WorkItem>? originalItems = null,
        IReadOnlyList<GameOutcomeSource>? outcomes = null, OwnershipReview? ownership = null,
        SurfaceResolver? resolveSurface = null)
    {
        var evidence = ReadProgressiveEvidence(technicalArtifact);
        var approved = (outcomes ?? []).ToDictionary(o => o.Key, StringComparer.Ordinal);
        var retainedByKey = (originalItems ?? []).Where(i => i.Status != "Cancelled" && ProposalKey(i) is not null)
            .ToLookup(i => ProposalKey(i)!, StringComparer.Ordinal);
        IEnumerable<string> Constraints(GameProposedWorkItemV1 item)
        {
            var shared = designer.DesignConstraints.Concat(technical.TechnicalConstraints);
            // A non-adaptive outline publishes its shared constraints to every task.
            // Keep the repository setup instructions scoped to their selected owner.
            if (evidence is { Adaptive: false, RepositorySetupTaskKey: { } setupOwner } &&
                item.ProposalKey == setupOwner)
                shared = shared.Concat(evidence.TaskConstraints?.GetValueOrDefault(setupOwner) ?? []);
            if (evidence?.Adaptive == true && !IsScopeContainer(item))
            {
                // The brief and its acceptance criteria travel with the ticket, including for older proposals.
                // Only separately assigned technical rules belong in its constraints.
                var selected = evidence.TaskConstraints?.GetValueOrDefault(item.ProposalKey) ?? [];
                shared = shared.Where(rule => selected.Contains(rule, StringComparer.Ordinal) ||
                    item.AcceptanceCriteria.Contains(rule, StringComparer.Ordinal));
            }
            var retained = retainedByKey[item.ProposalKey].SelectMany(i => i.Planning?.Constraints ?? []);
            var constraints = shared.Concat(retained).Concat(TicketVerification.ApprovedCriterionEvidence(item));
            if (evidence?.Adaptive != true) return constraints.Distinct();
            if (ownership != null)
                return constraints.Concat(ownership.Commitments.Where(c => c.Owners.Any(o => o.ScopeKeys.Contains(item.ProposalKey)))
                    .Select(c => c.Statement)).Distinct();
            var obligations = evidence.ScopeCoverage.Where(s => s.ProposalKeys.Contains(item.ProposalKey) && approved.ContainsKey(s.SourceKey))
                .Select(s => approved[s.SourceKey]).Select(o => $"Approved {o.Key} ({o.AuthorRole}): {o.ApprovedText}");
            return constraints.Concat(obligations).Distinct();
        }
        var held = OwnershipHolds(technical.DeliveryItems, ownership);
        var proposals = designer.PlayerOutcomes.Concat(technical.DeliveryItems)
            .Where(i => IsScopeContainer(i) || !held.Contains(i.ProposalKey))
            .GroupBy(x => x.ProposalKey, StringComparer.Ordinal)
            .Select(group => group.Last()).ToList();
        if (proposals.Count == 0 || proposals.Any(x => string.IsNullOrWhiteSpace(x.ProposalKey) ||
                string.IsNullOrWhiteSpace(x.Title) || x.AcceptanceCriteria.Count == 0))
            throw new InvalidOperationException("Reconciled planning must contain substantive, testable work proposals.");
        var known = proposals.Select(x => x.ProposalKey).ToHashSet(StringComparer.Ordinal);
        // Add the build prerequisite only to new site consumers in the same Story.
        // Preserve retained tickets, standalone tools and the approved criteria.
        if (evidence?.RepositorySetupTaskKey is string setupKey)
            TicketVerification.OrderBuildConsumers(proposals, setupKey, retainedByKey.Contains);
        if (proposals.Any(x => x.DependencyProposalKeys.Any(key => !known.Contains(key)) ||
                               (x.ParentProposalKey is not null && !known.Contains(x.ParentProposalKey))))
            throw new InvalidOperationException("Reconciled planning contains unresolved dependency or parent keys.");

        var board = await context.Platform.Work.ReadBoardAsync(boardId, cancellationToken);
        var byKey = board.Items.Where(x => x.Status != WorkStatuses.Cancelled)
            .Select(x => (Key: ProposalKey(x), Item: x))
            .Where(x => x.Key is not null)
            .GroupBy(x => x.Key!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(x => x.Item.Revision).First().Item,
                StringComparer.Ordinal);
        // Check the complete increment first, including previously admitted drafts. No new
        // ticket should be published before a later task reveals an unsupported QA requirement.
        var checks = new Dictionary<string, IReadOnlyList<WorkItemVerificationRequirement>?>(StringComparer.Ordinal);
        foreach (var proposal in proposals.Where(p => !IsScopeContainer(p)))
        {
            byKey.TryGetValue(proposal.ProposalKey, out var existing);
            if (existing?.Status is "Done" or "Completed" or "InProgress") continue;
            var verifications = TicketVerification.ForPublication(proposal, existing?.Planning);
            var draft = new WorkItemPlanningSpecification([proposal.Description], proposal.AcceptanceCriteria,
                Constraints(proposal).ToList()) { Verifications = verifications };
            if (existing?.Planning is { } prior && verifications?.Any(v => v.RequiredSurfaces is { Count: > 0 }) == true &&
                (!prior.AcceptanceCriteria.SequenceEqual(draft.AcceptanceCriteria) || existing.Description != proposal.Description) &&
                WorkItemVerifications.VerificationGap(draft with { Verifications = TicketVerification.FromProposal(proposal) }) != null)
                throw new VerificationBlock($"The technical owner must reconcile the changed preview criteria with the existing QA environment on {proposal.ProposalKey}.");
            if (WorkItemVerifications.VerificationGap(draft) is { } gap && resolveSurface != null &&
                verifications != null && !verifications.Any(v => v.RequiredSurfaces is { Count: > 0 }))
                draft = await resolveSurface(boardId, proposal, draft, gap, context, cancellationToken);
            ValidateVerification(proposal, draft);
            checks[proposal.ProposalKey] = draft.Verifications;
        }
        var assignedLoad = board.Items.Where(item => item.ExecutionMode == WorkItemExecutionModes.Executable &&
                item.Status is not ("Done" or "Completed" or "Cancelled"))
            .Select(item => PrimaryExecutionAssignment(item)?.AgentInstallationId).OfType<Guid>()
            .GroupBy(id => id).ToDictionary(group => group.Key, group => group.Count());
        var remaining = proposals.Where(x => !byKey.ContainsKey(x.ProposalKey)).ToList();
        var package = new ArtifactPackageDigest(cycle.ApprovedPackageId, cycle.ApprovedPackageVersion,
            cycle.ApprovedPackageDigest, DateTimeOffset.UtcNow, memberDigests);
        while (remaining.Count > 0)
        {
            var ready = remaining.Where(x => x.DependencyProposalKeys.All(byKey.ContainsKey) &&
                                              (x.ParentProposalKey is null || byKey.ContainsKey(x.ParentProposalKey)))
                .OrderBy(x => x.ProposalKey, StringComparer.Ordinal).ToList();
            if (ready.Count == 0) throw new InvalidOperationException("Reconciled planning contains a cycle.");
            foreach (var proposal in ready)
            {
                var executable = proposal.WorkItemTypeKey is VideoGameWorkItemTypeKeys.Task or
                    VideoGameWorkItemTypeKeys.Bug or VideoGameWorkItemTypeKeys.ResearchSpike or
                    VideoGameWorkItemTypeKeys.CreativeReview;
                IReadOnlyList<WorkStageAssignment> assignments = [];
                Guid? accountable = null;
                if (executable)
                {
                    var requirements = new WorkAssignmentRequirements(proposal.AccountableRoleKey,
                        proposal.RequiredSpecializationKeys, proposal.PreferredSpecializationKeys,
                        proposal.RequiredCapabilityKeys.Append("work.execution.run").Distinct(StringComparer.Ordinal).ToList());
                    var idle = roster.Members.Where(m => m.AgentInstallationId is Guid id && assignedLoad.GetValueOrDefault(id) == 0);
                    var selected = RoleTaxonomy.SelectAssignment(idle, requirements)
                        ?? RoleTaxonomy.SelectAssignment(roster.Members, requirements, assignedLoad);
                    if (selected is not null && Guid.TryParse(selected.Teammate.EmployeeId, out var userId))
                    {
                        accountable = userId;
                        var installation = selected.Teammate.AgentInstallationId!.Value;
                        assignedLoad[installation] = assignedLoad.GetValueOrDefault(installation) + 1;
                        var matched = requirements.RequiredSpecializationKeys.Concat(
                                requirements.PreferredSpecializationKeys.Where(key =>
                                    selected.Teammate.SpecializationKeys.Contains(key, StringComparer.Ordinal)))
                            .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
                        var decision = ProducerPolicyFingerprint.Digest(JsonSerializer.Serialize(new
                        {
                            proposal.ProposalKey, selected.Teammate.AgentInstallationId, roster.Revision,
                            cycle.ProfileDigest, requirements, matched
                        }));
                        assignments = [new WorkStageAssignment("specialist-execution", "AgentInstallation", userId,
                            selected.Teammate.AgentInstallationId)
                        {
                            Requirements = requirements,
                            SelectionEvidence = new WorkAssignmentSelectionEvidence(
                                selected.Teammate.AgentInstallationId!.Value, roster.Revision, cycle.ProfileDigest,
                                matched, decision, DateTimeOffset.UtcNow)
                        }];
                    }
                }
                var sourceIsTechnical = technical.DeliveryItems.Any(x => x.ProposalKey == proposal.ProposalKey);
                var sourceSession = sourceIsTechnical ? technicalSession : designerSession;
                var sourceArtifact = sourceIsTechnical ? technicalArtifact : designerArtifact;
                var request = new CreateWorkItemRequest(
                    boardId, ProposalTitle(proposal.Title, proposal.ProposalKey), proposal.Description,
                    KindFor(proposal.WorkItemTypeKey), WorkPriorities.High, null,
                    proposal.ParentProposalKey is null ? null : byKey[proposal.ParentProposalKey].Id,
                    null, BoundedMutationKey($"producer-ticket:{cycle.WorkstreamId:N}:{proposal.ProposalKey}"))
                {
                    TypeKey = proposal.WorkItemTypeKey,
                    AccountableOrganizationUserId = accountable,
                    Planning = new WorkItemPlanningSpecification(
                        [proposal.Description], proposal.AcceptanceCriteria,
                        Constraints(proposal).ToList())
                    {
                        DeliveryKind = ProposalDeliveryKind(proposal.AccountableRoleKey),
                        DependencyItemIds = proposal.DependencyProposalKeys.Select(key => byKey[key].Id).ToList(),
                        DelegationRecommendations = executable
                            ? [AuthorRequirement(proposal)]
                            : [],
                        ArchitectureArtifactDigest = technicalArtifact.Digest,
                        ArtifactPackageDigest = package,
                        Verifications = executable ? checks[proposal.ProposalKey] : null
                    },
                    StageAssignments = assignments,
                    ProposalProvenance = new WorkItemProposalProvenance(sourceSession.Id, sourceArtifact.Digest,
                        proposal.ProposalKey)
                };
                var item = await PublishVerifiedAsync(proposal, request.Planning,
                    () => context.Platform.Work.CreateItemAsync(request, cancellationToken));
                byKey[proposal.ProposalKey] = item;
                remaining.Remove(proposal);
            }
        }
        // A corrected specialist proposal may add Story containers after its old
        // tasks were already published. Reparent matching tickets in place.
        foreach (var proposal in proposals)
        {
            var existing = byKey[proposal.ProposalKey];
            if (existing.Planning is null || existing.Status is "Done" or "Completed" or "InProgress") continue;
            if (ReadProgressiveEvidence(technicalArtifact)?.Adaptive == true && existing.Planning.ArtifactPackageDigest?.Sha256 == cycle.ApprovedPackageDigest &&
                existing.ParentItemId == (proposal.ParentProposalKey == null ? (Guid?)null : byKey[proposal.ParentProposalKey].Id) &&
                existing.Description == proposal.Description && existing.Planning.AcceptanceCriteria.SequenceEqual(proposal.AcceptanceCriteria) &&
                ((IsScopeContainer(proposal) && ownership is null) || (existing.Planning.Constraints ?? []).SequenceEqual(Constraints(proposal)) &&
                    JsonSerializer.Serialize(existing.Planning.Verifications) == JsonSerializer.Serialize(checks.GetValueOrDefault(proposal.ProposalKey)) &&
                    existing.Planning.DependencyItemIds.SequenceEqual(proposal.DependencyProposalKeys.Select(key => byKey[key].Id))))
                continue;
            var parentId = proposal.ParentProposalKey is null ? (Guid?)null : byKey[proposal.ParentProposalKey].Id;
            var sourceIsTechnical = technical.DeliveryItems.Any(x => x.ProposalKey == proposal.ProposalKey);
            var sourceSession = sourceIsTechnical ? technicalSession : designerSession;
            var sourceArtifact = sourceIsTechnical ? technicalArtifact : designerArtifact;
            var planning = existing.Planning with
            {
                DeliveryKind = existing.Delivery?.DeliveryKind ?? (existing.ExecutionMode == WorkItemExecutionModes.Executable &&
                    existing.Status is "Ready" or "Open" or "Backlog" or "Planned" && ProposalDeliveryKind(proposal.AccountableRoleKey) == "Artifact"
                        ? "Artifact" : existing.Planning.DeliveryKind),
                Requirements = [proposal.Description],
                AcceptanceCriteria = proposal.AcceptanceCriteria,
                Constraints = Constraints(proposal).ToList(),
                DependencyItemIds = proposal.DependencyProposalKeys.Select(key => byKey[key].Id).ToList(),
                ArtifactPackageDigest = existing.Planning.ArtifactPackageDigest is { } acceptedPackage &&
                    acceptedPackage.PackageId == package.PackageId && acceptedPackage.Version == package.Version &&
                    acceptedPackage.Sha256 == package.Sha256 ? acceptedPackage : package
            };
            if (sourceIsTechnical && proposal.WorkItemTypeKey is VideoGameWorkItemTypeKeys.Task or
                VideoGameWorkItemTypeKeys.Bug or VideoGameWorkItemTypeKeys.ResearchSpike or
                VideoGameWorkItemTypeKeys.CreativeReview)
            {
                var recommendations = planning.DelegationRecommendations
                    .Where(x => x.StageKey != "specialist-execution").ToList();
                recommendations.Add(new WorkTechnicalDelegationRecommendation("specialist-execution",
                    proposal.AccountableRoleKey,
                    proposal.RequiredCapabilityKeys.Append("work.execution.run").Distinct().ToList(),
                    null, true, "Corrected Technical Director proposal.")
                {
                    RequiredSpecializationKeys = proposal.RequiredSpecializationKeys,
                    PreferredSpecializationKeys = proposal.PreferredSpecializationKeys
                });
                planning = planning with
                {
                    DelegationRecommendations = recommendations,
                    Verifications = checks[proposal.ProposalKey],
                    ArchitectureArtifactDigest = technicalArtifact.Digest
                };
            }
            // Reconcile assignments against the new requirements in this same mutation.
            // Submitting old requirements first is rejected before the later binding pass can run.
            var revisedAssignments = existing.Delivery?.DeliveryPlanId is not null &&
                JsonSerializer.Serialize(existing.Planning) == JsonSerializer.Serialize(planning)
                ? existing.StageAssignments : RefreshAssignments(existing with { Planning = planning }, roster, cycle.ProfileDigest);
            var revisedOwner = revisedAssignments.SingleOrDefault(x => x.StageKey == "specialist-execution")?.OrganizationUserId;
            var title = ProposalTitle(proposal.Title, proposal.ProposalKey);
            if (existing.ParentItemId == parentId && ProposalTitle(existing.Title, proposal.ProposalKey) == title &&
                existing.Description == proposal.Description && existing.ProposalProvenance?.ArtifactDigest == sourceArtifact.Digest &&
                JsonSerializer.Serialize(existing.Planning) == JsonSerializer.Serialize(planning) &&
                revisedAssignments.SequenceEqual(existing.StageAssignments)) continue;
            var revision = new ReviseWorkItemPlanningRequest(
                boardId, existing.Id, title, proposal.Description, parentId, planning,
                existing.Revision, existing.PlanningRevision,
                BoundedMutationKey($"producer-hierarchy:{cycle.PlanningFingerprint}:{sourceArtifact.Digest}:{proposal.ProposalKey}:planning-v2"))
            {
                ProposalProvenance = new WorkItemProposalProvenance(sourceSession.Id, sourceArtifact.Digest,
                    proposal.ProposalKey),
                AccountableOrganizationUserId = revisedOwner,
                StageAssignments = revisedAssignments
            };
            var revised = await PublishVerifiedAsync(proposal, planning,
                () => context.Platform.Work.RevisePlanningAsync(revision, cancellationToken));
            byKey[proposal.ProposalKey] = revised;
        }
        if (ReadProgressiveEvidence(technicalArtifact)?.Adaptive == true) return proposals.Count;
        var reconciledBoard = await context.Platform.Work.ReadBoardAsync(boardId, cancellationToken);
        foreach (var stale in SupersededPlanningItems(reconciledBoard.Items, known))
        {
            await context.Platform.Work.CancelItemAsync(new TransitionWorkItemRequest(
                boardId, stale.Id, stale.Revision,
                $"producer-supersede:{cycle.WorkstreamId:N}:{cycle.PlanningFingerprint}:{stale.Id:N}"),
                cancellationToken);
        }
        return proposals.Count;
    }

    // Retain previously accepted keys so retries address the same mutation.
    internal static string BoundedMutationKey(string key) =>
        key.Length <= 160 ? key : $"producer-mutation:{ProducerPolicyFingerprint.Digest(key)}";

    internal static IReadOnlyList<WorkItem> SupersededPlanningItems(
        IReadOnlyList<WorkItem> boardItems,
        IReadOnlySet<string> currentProposalKeys)
    {
        var byId = boardItems.ToDictionary(x => x.Id);
        var cancellable = boardItems.Where(x =>
                x.ProposalProvenance is not null &&
                x.Planning?.ArtifactPackageDigest is not null &&
                x.SprintId is null &&
                x.Status is WorkStatuses.Backlog or WorkStatuses.Ready &&
                ProposalKey(x) is { } key && !currentProposalKeys.Contains(key))
            .Select(x => x.Id).ToHashSet();
        var protectedIds = boardItems.Where(x => !cancellable.Contains(x.Id))
            .Select(x => x.Id).ToHashSet();
        foreach (var item in boardItems.Where(x => protectedIds.Contains(x.Id)).ToList())
        {
            var parentId = item.ParentItemId;
            while (parentId is { } id && byId.TryGetValue(id, out var parent))
            {
                if (!protectedIds.Add(id)) break;
                parentId = parent.ParentItemId;
            }
        }

        int Depth(WorkItem item)
        {
            var depth = 0;
            var parentId = item.ParentItemId;
            while (parentId is { } id && byId.TryGetValue(id, out var parent))
            {
                depth++;
                parentId = parent.ParentItemId;
            }
            return depth;
        }

        return boardItems.Where(x => cancellable.Contains(x.Id) && !protectedIds.Contains(x.Id))
            .OrderByDescending(Depth).ThenBy(x => x.Id).ToList();
    }

    private static string? ProposalKey(WorkItem item) =>
        item.TypeKey == "work.workflow-ticket.v1" ? null : item.ProposalProvenance?.ProposalItemKey ?? ExtractKey(item.Title);

    private static string ProposalTitle(string title, string proposalKey)
    {
        var prefix = $"[{proposalKey}] ";
        if (!title.StartsWith(prefix, StringComparison.Ordinal)) return title;
        var remainder = title[prefix.Length..].TrimStart();
        return remainder.Length == 0 ? title : remainder;
    }

    private static string? ExtractKey(string title)
    {
        if (!title.StartsWith("[", StringComparison.Ordinal)) return null;
        var end = title.IndexOf(']');
        return end > 1 ? title[1..end] : null;
    }

    private static string KindFor(string typeKey) => typeKey switch
    {
        VideoGameWorkItemTypeKeys.Milestone => WorkItemKinds.Epic,
        VideoGameWorkItemTypeKeys.Feature or VideoGameWorkItemTypeKeys.Content => WorkItemKinds.Story,
        VideoGameWorkItemTypeKeys.Bug => WorkItemKinds.Bug,
        _ => WorkItemKinds.Task
    };

    private static string TargetMilestone(string phase) => phase switch
    {
        "concept" => VideoGameMilestoneKeys.VisionApproved,
        "pre-production" => VideoGameMilestoneKeys.PreProductionReady,
        "prototype" => VideoGameMilestoneKeys.PrototypeValidated,
        "vertical-slice" => VideoGameMilestoneKeys.VerticalSliceApproved,
        "production" => VideoGameMilestoneKeys.ProductionReady,
        "alpha" => VideoGameMilestoneKeys.AlphaExit,
        "beta" => VideoGameMilestoneKeys.BetaExit,
        "release-candidate" => VideoGameMilestoneKeys.ReleaseCandidateApproved,
        "launch" => VideoGameMilestoneKeys.LaunchApproved,
        _ => VideoGameMilestoneKeys.StabilizationExit
    };


    private static ManagementStatusReport BuildManagementReport(
        Guid cycleId, Guid? requestId, ProducerOperatingState state) =>
        new(cycleId, $"Video-game delivery is in {state.Phase}.", [], state.PhaseCommitments,
            state.OpenRisks, state.OpenRisks, [], [], [],
            state.MetricSnapshots.Count == 0 ? 0.35m : 0.9m, DateTimeOffset.UtcNow)
        {
            RequestId = requestId,
            ReporterRole = "game-producer",
            ImmediateActions = state.PhaseCommitments,
            Markdown = BuildMetricsMarkdown(state)
        };

    private static string BuildMetricsMarkdown(ProducerOperatingState state)
    {
        var lines = new List<string> { $"# Producer delivery report", $"Phase: {state.Phase}" };
        foreach (var snapshot in state.MetricSnapshots)
            lines.Add($"- Board {snapshot.BoardId:D}: velocity {snapshot.Team.AverageVelocity:F1}; throughput {snapshot.Team.ThroughputPerWeek:F1}/week; WIP {snapshot.Team.CurrentWorkInProgress}; backlog {snapshot.Team.PendingDemand}; carryover {snapshot.Team.CarryoverItemCount}; P85 {snapshot.Team.P85CycleTimeHours:F1}h; blockers {snapshot.Team.BlockedCount}.");
        lines.Add($"- Producer commitments (not delivery velocity): open {state.PersonalCommitments.Open}; ready {state.PersonalCommitments.Ready}; running {state.PersonalCommitments.Running}; blocked {state.PersonalCommitments.Blocked}; waiting {state.PersonalCommitments.Waiting}; aging {state.PersonalCommitments.Aging}.");
        return string.Join(Environment.NewLine, lines);
    }

    private static IReadOnlyList<string> BuildMetricRisks(string name, WorkFlowMetricsReport metrics)
    {
        var risks = new List<string>();
        if (metrics.Team.IsOverCapacity) risks.Add($"{name}: capacity utilization exceeds the trusted limit.");
        if (metrics.Team.BlockedCount > 0) risks.Add($"{name}: {metrics.Team.BlockedCount} blocked flow items ({metrics.Team.BlockedDurationHours:F1}h). ");
        if (metrics.Team.CarryoverItemCount > 0) risks.Add($"{name}: {metrics.Team.CarryoverItemCount} carryover items.");
        risks.AddRange(metrics.ConditionCodes.Select(x => $"{name}: metrics condition {x}."));
        return risks;
    }

    private static bool ShouldPublishWeekly(DateTimeOffset? prior, DateTimeOffset now) =>
        prior is null || now - prior >= TimeSpan.FromDays(7);
}
