using System.Text.Json;
using CSweet.Agent.SDK.VideoGame.Contracts;
using CSweet.Agent.SDK;
using CSweet.Agent.Testing;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed partial class ProgressivePlanningTests
{
    // One retained board, proposal, planning commitment and sprint history across
    // acceptance, recovery, refinement, estimates, QA readiness and real agent start callbacks.
    [Theory, Trait("Category", "AgentHarness")]
    [InlineData(false, false, false, false, true)]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(false, true, false, true)]
    [InlineData(false, true, false, false, false, true)]
    public async Task Accepted_increment_recovers_planning_and_starts_successor_once_across_restart_and_duplicate_wakes(bool pendingAuthority, bool documentOnly, bool verify, bool availabilityChanges, bool independent = false, bool corrected = false)
    {
        var f = new Fixture(independent: independent);
        var initial = await f.Advance(null); f.CompleteRefinement();
        var refined = await f.Advance(initial.Progress);
        await Publish(f.Roster);
        var progress = refined.Progress with { ScheduledArtifactDigest = f.DetailArtifact!.Digest };
        for (var i = 0; i < f.Items.Count; i++)
            if (f.Items[i].ExecutionMode == WorkItemExecutionModes.Executable) f.Items[i] = f.Items[i] with { Status = "Completed" };
        var completedIds = f.Items.Where(x => x.ExecutionMode == WorkItemExecutionModes.Executable).Select(x => x.Id).ToArray();
        var epic = f.Items.Single(x => x.Kind == "Epic" && x.ProposalProvenance!.ProposalItemKey == "prototype");
        var followup = epic with { Id = Guid.NewGuid(), Title = "[release-qa-follow-up] Deferred", ProposalProvenance = null };
        f.Items.AddRange([followup, followup with { Id = Guid.NewGuid(), Kind = "Story" }, followup with { Id = Guid.NewGuid(), Kind = "Task" }]);
        var plan = JsonSerializer.Deserialize<WorkDeliveryPlanResponse>("{}")! with { Id = Guid.NewGuid(), Status = "Active", EpicItemIds = [epic.Id] };
        f.Plans.Add(plan);
        Assert.NotNull((await f.Advance(progress)).Waiting); Assert.Single(f.Starts);

        var states = new Dictionary<string, AgentOperatingStateResponse>();
        var adaptivePreparation = false;
        ProducerOperatingState Portfolio() => new() { PlanningCycles = new Dictionary<Guid, ProducerPlanningCycleState> {
            [f.Cycle.WorkstreamId] = new(f.Cycle.WorkstreamId, f.Cycle.BoardId, f.Cycle.TeamId, f.Cycle.PlanningFingerprint,
                null, null, null, null, f.DetailArtifact!.Digest, "reconciled", DateTimeOffset.UtcNow) {
                Progressive = progress, AdaptivePlanning = adaptivePreparation,
                OutstandingAuthorityQuestions = pendingAuthority ? ["Specific Phaser version selection for particle performance"] : [],
                EngineeringPrerequisiteKeys = pendingAuthority ? ["next-implementation"] : []
            } } };
        f.Runtime.RegisterCapability<AgentOperatingStateReadRequest, AgentOperatingStateReadResponse>(PlatformCapabilities.AgentOperatingStateRead,
            (r, _) => Task.FromResult(new AgentOperatingStateReadResponse(r.StateKey.Contains("portfolio") ? State(r.StateKey, JsonSerializer.SerializeToElement(Portfolio())) : states.GetValueOrDefault(r.StateKey))));
        f.Runtime.RegisterCapability<AgentOperatingStateWriteRequest, AgentOperatingStateResponse>(PlatformCapabilities.AgentOperatingStateWrite,
            (r, _) => Task.FromResult(states[r.StateKey] = State(r.StateKey, r.Payload)));
        var root = JsonSerializer.Deserialize<PersonalTodoItem>("{}")! with { Id = Guid.NewGuid(), Revision = 10, Status = "Blocked",
            CorrelationId = "producer-planning:retained", BlockReason = "Repeated issue: I couldn’t finish this attempt because execution stopped unexpectedly." };
        var todos = new List<PersonalTodoItem> { root }; var requeues = 0;
        f.Runtime.RegisterCapability<object, PersonalTodoDirectory>(PersonalTodoCapabilities.Read, (_, _) => Task.FromResult(
            new PersonalTodoDirectory([new(Guid.NewGuid(), Guid.NewGuid(), "Producer", null, null, 1, todos)])));
        f.Runtime.RegisterCapability<RequeuePersonalTodoItemRequest, PersonalTodoItem>(PersonalTodoCapabilities.Requeue, (r, _) => {
            var index = todos.FindIndex(x => x.Id == r.ItemId); Assert.Equal(todos[index].Revision, r.ExpectedRevision);
            requeues++; return Task.FromResult(todos[index] = todos[index] with { Status = "Ready", Wait = null, Revision = todos[index].Revision + 1 }); });
        async Task Discover()
        {
            var continuation = await SpecialistAgent.ReadProgressiveContinuationAsync(f.Cycle.WorkstreamId, f.Cycle.BoardId,
                f.Cycle.PlanningFingerprint, f.Runtime.CreateContext(), default);
            await SpecialistAgent.EnsureCommitmentAsync(root.CorrelationId!, "Plan", "Continue", "High", new(),
                f.Runtime.CreateContext(), default, progressiveContinuation: continuation);
        }
        await Discover(); Assert.Equal(0, requeues); // Tasks complete does not mean accepted.
        var story = f.Items.Single(x => x.Kind == "Story" && x.ProposalProvenance?.ProposalItemKey == "playable");
        var b = f.Cycle.BoardId;
        var release = JsonSerializer.Deserialize<WorkDeliveryExecutionResponse>("{}")! with {
            Id = Guid.NewGuid(), Scope = "Release", BoardId = b, Status = "WaitingForEvidence",
            CurrentStageKey = "build-readiness", Candidate = JsonSerializer.Deserialize<WorkDeliveryCandidate>("{}")! };
        var validating = plan with {
            WorkstreamId = f.Cycle.WorkstreamId,
            Scopes = [new("Story", story.Id, b, 1, [], new(["A"], ["B"]), []),
                new("Release", null, b, 1, [], new(["A"], ["B"]), [])],
            Executions = [release with { Scope = "Story", ItemId = story.Id, Id = Guid.NewGuid(), Status = "Completed" }, release] };
        f.Plans[0] = validating;
        if (!independent)
        {
            Assert.NotNull((await f.Advance(progress)).Waiting);
            Assert.Single(f.Starts);
            if (!corrected) f.Plans[0] = plan with { Status = "Completed" };
            else
            {
                var accepted = validating with { Id = Guid.NewGuid(), Status = "Completed", EpicItemIds = [],
                    Scopes = [validating.Scopes.Last()], Executions = [release with { Id = Guid.NewGuid(),
                        Status = "Completed", Candidate = new("new", 1, [], []) }] };
                var correction = new WorkDeliveryCorrection(Guid.NewGuid(), release.Id, "old", b, validating.ManagerOrganizationUserId,
                    "Completed", 2, [Guid.NewGuid()], FollowUpPlanId: accepted.Id);
                var prior = validating with { Status = "Cancelled", Corrections = [correction],
                    Findings = [new(correction.FindingIds.Single(), release.Id, "old", "Reconcile sections", "Resolved", [], "New release")],
                    Executions = [validating.Executions.First(), release with {
                        Status = "Superseded", Candidate = new("old", 1, [], []) }] };
                f.Plans[0] = prior;
                await Discover();
                Assert.Equal(0, requeues);
                f.Plans.Add(accepted);
                var receipt = Assert.Single(SpecialistAgent.AcceptedIncrements(f.Plans), p => p.Scope.Id == prior.Id);
                Assert.Equal(accepted.Id, receipt.Receipt.Id);
                foreach (var invalid in new[] {
                    prior with { Corrections = [correction with { Status = "Assigned" }] },
                    prior with { Corrections = [correction with { CandidateDigest = "wrong" }] },
                    prior with { Findings = [prior.Findings.Single() with { Status = "Open" }] },
                    prior with { WorkstreamId = Guid.NewGuid() } })
                    Assert.DoesNotContain(SpecialistAgent.AcceptedIncrements([invalid, accepted]), p => p.Scope.Id == invalid.Id);
            }
        }
        await Discover(); await Discover(); Assert.Equal(1, requeues);
        // Another crash cannot reset its budget just because the same acceptance event replays.
        todos[0] = todos[0] with { Status = "Blocked", Revision = 12 };
        await Discover(); Assert.Equal(1, requeues);
        var next = await f.Advance(progress); Assert.Equal("remaining", next.Progress.PendingStoryKey); Assert.Equal(2, f.Starts.Count);
        await f.Advance(next.Progress); Assert.Equal(2, f.Starts.Count);

        var nextStory = f.Outline.DeliveryItems.Single(x => x.ProposalKey == "remaining");
        var task = nextStory with { ProposalKey = "next-implementation", WorkItemTypeKey = VideoGameWorkItemTypeKeys.Task,
            ParentProposalKey = "remaining", AccountableRoleKey = documentOnly ? "game-technical-director" : "game-engineer" };
        f.Detail = f.Detail! with { DeliveryItems = [.. f.Detail!.DeliveryItems, task] };
        var evidence = f.Evidence with { Phase = "Story", DetailedStoryKeys = ["playable", "remaining"] };
        var payload = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(f.Detail))!.AsObject();
        payload["progressivePlanning"] = JsonSerializer.SerializeToNode(evidence, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        f.DetailArtifact = new("video-game.production.technical-delivery-proposal.v1", "1.0", "plan", 1, true, JsonSerializer.SerializeToElement(payload), "next-details");
        f.Refinement = f.Refinement! with { Status = "Completed", Turns = [new(Guid.NewGuid(), 1, f.Person.OrganizationUserId,
            "complete", "Complete", DateTimeOffset.UtcNow, f.DetailArtifact)] };
        var nextRefined = await f.Advance(next.Progress); Assert.NotNull(nextRefined.Session);
        AgentTeammate Member(string role) => new(Guid.NewGuid().ToString(), role, "Agent", null, null, "Peer", "Online") {
            AgentInstallationId = Guid.NewGuid(), IsAvailable = true, RuntimeEligibility = "Eligible", DeclaredRoleKeys = [role], EffectiveCapabilities = ["work.execution.run"] };
        var engineer = Member(task.AccountableRoleKey); var qa = Member("game-quality-assurance");
        var manager = Member("manager");
        var roster = f.Roster with { Members = documentOnly && !verify ? [engineer, manager] : [engineer, manager, qa] };
        adaptivePreparation = documentOnly;
        await Publish(roster); progress = nextRefined.Progress with { ScheduledArtifactDigest = f.DetailArtifact.Digest };
        if (verify)
        {
            var ix = f.Items.FindIndex(t => t.ProposalProvenance?.ProposalItemKey == task.ProposalKey);
            f.Items[ix] = f.Items[ix] with { Planning = f.Items[ix].Planning! with { Verifications = [new("audio-playback")] } };
        }
        var now = DateTimeOffset.UtcNow; var ready = Guid.NewGuid(); var repository = Guid.NewGuid();
        var board = new WorkBoardSummary(f.Cycle.BoardId, "GAME", "Game", false, false, 1, []) { TeamId = f.Cycle.TeamId, WorkstreamId = f.Cycle.WorkstreamId, ManagerOrganizationUserId = Guid.Parse(manager.EmployeeId) };
        var sprint1 = new WorkSprint(Guid.NewGuid(), board.Id, "Production Sprint 1", "First increment", "Completed", null, null, null, now, null, 0, 0, 0, 0, 1) { Sequence = 1 };
        var sprints = new List<WorkSprint> { sprint1 }; var starts = 0; var preflightValid = false; var preflights = 0; var qaConsults = 0;
        var calendarRevision = 1L; var calendarId = Guid.NewGuid();
        f.Runtime.RegisterCapability<CalendarQuery, BusinessCalendarView>(CalendarCapabilities.Read, (r, _) => {
            var entry = new CalendarEventInput("Existing commitment", r.From.UtcDateTime.AddHours(1), r.From.UtcDateTime.AddHours(2));
            return Task.FromResult(new BusinessCalendarView("UTC", calendarRevision, Guid.Parse(manager.EmployeeId), true, true, [],
                [new(calendarId, entry.StartLocal, r.From.AddHours(1), r.From.AddHours(2),
                    new(calendarId, calendarRevision, Guid.Parse(engineer.EmployeeId), entry, false, true), entry)]));
        });
        WorkItem Update(Guid id, Func<WorkItem, WorkItem> change) { var index = f.Items.FindIndex(x => x.Id == id); return f.Items[index] = change(f.Items[index]); }
        f.Runtime.RegisterCapability<WorkBoardReference, WorkBoardDetail>(WorkItemCapabilities.Read, (_, _) => Task.FromResult(new WorkBoardDetail(board,
            [new(ready, "Ready", "ToDo", 0, "None", null)], f.Items)));
        f.Runtime.RegisterCapability<WorkBoardReference, IReadOnlyList<WorkSprint>>(WorkSprintCapabilities.Read, (_, _) => Task.FromResult<IReadOnlyList<WorkSprint>>(sprints));
        f.Runtime.RegisterCapability<CreateWorkSprintRequest, WorkSprint>(WorkSprintCapabilities.Create, (r, _) => {
            Assert.Equal(2, r.Sequence);
            Assert.Null(r.StartsAt);
            Assert.Null(r.EndsAt);
            Assert.DoesNotContain("reconciled", r.Goal!);
            var created = sprint1 with { Id = Guid.NewGuid(), Name = r.Name, Goal = r.Goal!, Status = "Planned", Sequence = 2 };
            sprints.Add(created); return Task.FromResult(created); });
        f.Runtime.RegisterCapability<TeamRosterV2Request, TeamRosterV2Response>(PlatformCapabilities.TeamRosterReadV2, (_, _) => Task.FromResult(new TeamRosterV2Response(roster, f.Cycle.WorkstreamId)));
        f.Runtime.RegisterCapability<ReadWorkstreamRequest, WorkstreamDetail>(PlatformCapabilities.WorkstreamRead, (_, _) => Task.FromResult(JsonSerializer.Deserialize<WorkstreamDetail>("{}")! with {
            Id = f.Cycle.WorkstreamId, ProfileDefinitionDigest = f.Cycle.ProfileDigest }));
        var sessions = new Dictionary<string, AgentCoordinationSession>();
        f.Runtime.RegisterCapability<StartBoardCoordinationRequest, AgentCoordinationSession>(CommunicationCapabilities.CoordinationStartBoard, (r, _) => {
            if (sessions.TryGetValue(r.IdempotencyKey, out var existing)) return Task.FromResult(existing);
            object result; string type;
            if (r.Artifact!.Type == "video-game.production.role-estimate-request.v1") {
                Assert.Contains("video-game.production.role-estimate-capacity-proposal.v1", r.InitialMessage);
                Assert.Contains("AvailableSprintCapacity", r.InitialMessage);
                var request = r.Artifact.Payload.Deserialize<GameRoleEstimateCapacityRequestV1>()!;
                result = new GameRoleEstimateCapacityProposalV1(request.BoardId, request.RoleKey, request.PlanningRevision, request.PlanningDigest,
                    request.WorkItems.Select(x => new GameWorkItemEstimateV1(x.WorkItemId, 3, "high")).ToArray(), 8, [], [], "estimates");
                type = "video-game.production.role-estimate-capacity-proposal.v1";
            } else {
                qaConsults++;
                Assert.Contains("video-game.production.qa-sprint-readiness-assessment.v1", r.InitialMessage);
                Assert.Contains("ReadyWorkItemIds", r.InitialMessage);
                var request = r.Artifact.Payload.Deserialize<GameQaSprintReadinessRequestV1>()!;
                result = new GameQaSprintReadinessAssessmentV1(Guid.Empty, request.PlanningRevision, request.PlanningDigest, true,
                    request.Candidates.Select(x => x.WorkItemId).ToArray(), [], "readiness"); type = "video-game.production.qa-sprint-readiness-assessment.v1";
            }
            var author = roster.Members.Single(x => x.EmployeeId == r.TargetOrganizationUserId.ToString());
            var person = new AgentCoordinationParticipant(Guid.Parse(author.EmployeeId), author.AgentInstallationId!.Value, author.DisplayName, "Specialist");
            return Task.FromResult(sessions[r.IdempotencyKey] = f.Session with { Id = Guid.NewGuid(), Target = person, Status = "Completed",
                Turns = [new(Guid.NewGuid(), 1, person.OrganizationUserId, "Complete", "Evidence", now,
                    new(type, "1.0", "evidence", 1, true, JsonSerializer.SerializeToElement(result), r.IdempotencyKey))] }); });
        f.Runtime.RegisterCapability<EstimateWorkItemRequest, WorkItem>(WorkItemCapabilities.Estimate, (r, _) => Task.FromResult(Update(r.ItemId,
            x => x with { EstimatePoints = r.EstimatePoints, EstimateProvenance = r.Provenance, Revision = x.Revision + 1 })));
        f.Runtime.RegisterCapability<MoveWorkItemRequest, WorkItem>(WorkItemCapabilities.Move, (r, _) => Task.FromResult(Update(r.ItemId, x => x with { ColumnId = ready, Status = "Ready" })));
        f.Runtime.RegisterCapability<CommentOnWorkItemRequest, WorkItemComment>(WorkItemCapabilities.Comment, (r, _) => Task.FromResult(new WorkItemComment(Guid.NewGuid(), r.ItemId, "Agent", Guid.NewGuid(), "QA", r.Body, 1, now, null)));
        f.Runtime.RegisterCapability<SetWorkItemSprintRequest, WorkItem>(WorkSprintCapabilities.ManageScope, (r, _) => Task.FromResult(Update(r.ItemId, x => x with { SprintId = r.SprintId })));
        f.Runtime.RegisterCapability<SetWorkSprintCapacityRequest, WorkSprint>(WorkSprintCapabilities.ManageCapacity, (r, _) => { sprints[1] = sprints[1] with { CapacityPoints = r.CapacityPoints }; return Task.FromResult(sprints[1]); });
        f.Runtime.RegisterCapability<AddPersonalTodoItemRequest, PersonalTodoItem>(PersonalTodoCapabilities.Add, (r, _) => {
            var item = root with { Id = Guid.NewGuid(), CorrelationId = r.CorrelationId, Status = "Ready", WorkContext = r.WorkContext }; todos.Add(item); return Task.FromResult(item); });
        f.Runtime.RegisterCapability<TeamRepositoryOptionsRequest, IReadOnlyList<TeamRepositoryOption>>(SourceControlCapabilities.TeamRepositoryOptions, (_, _) => Task.FromResult<IReadOnlyList<TeamRepositoryOption>>([new(repository, "Game", "InternalGit", "game", "main", "PullRequest")]));
        f.Runtime.RegisterCapability<FinalizeWorkItemDeliveryRequest, WorkItem>(WorkItemCapabilities.FinalizeDelivery, (r, _) => Task.FromResult(Update(r.ItemId, x => x with { Delivery = r.Delivery })));
        f.Runtime.RegisterCapability<ReadProjectPipeline, ProjectPipelineSnapshot>(ProjectPipelineCapabilities.Read, (r, _) =>
            Task.FromResult(new ProjectPipelineSnapshot(r.WorkstreamId, [], [], null, null, null, 0)));
        f.Runtime.RegisterCapability<StartWorkSprintExecutionRequest, WorkSprintPreflightResult>(WorkOrchestrationCapabilities.Preflight, (_, _) => {
            preflights++; Assert.All(f.Items.Where(x => x.SprintId == sprints[1].Id), x => Assert.NotNull(x.Delivery));
            return Task.FromResult(new WorkSprintPreflightResult(preflightValid, board.Id, sprints[1].Id, null, preflightValid ? [] : [new(documentOnly ? "gate.pending" : "item.pipeline_readiness", "Readiness changed.")])); });
        f.Runtime.RegisterCapability<StartWorkSprintExecutionRequest, WorkSprintExecutionResponse>(WorkOrchestrationCapabilities.Start, (_, _) => {
            starts++; sprints[1] = sprints[1] with { Status = "Active" }; return Task.FromResult(JsonSerializer.Deserialize<WorkSprintExecutionResponse>("{}")! with { Status = "Active" }); });
        var preview = !pendingAuthority && !verify;
        if (preview)
        {
            sprints[0] = sprint1 with { Status = "Active" };
            var candidate = f.Items.Single(t => t.ProposalProvenance?.ProposalItemKey == task.ProposalKey);
            Update(candidate.Id, t => t with { Status = "Ready" });
            var started = new GenericResourceEvent(Guid.NewGuid(), now,
                new(Guid.NewGuid(), f.Cycle.WorkstreamId, f.Cycle.TeamId, board.Id, null, null, null, Guid.NewGuid(), null, null),
                "Sprint", sprint1.Id, 1, "work-sprint", "started", JsonSerializer.SerializeToElement(new { }));
            for (int replay = 0; replay < 2; replay++)
            {
                var host = new AgentTestHost(new SpecialistAgent(), f.Runtime,
                    new(manager.EmployeeId, "Producer", null, null, null, [], null, null, null),
                    installationId: manager.AgentInstallationId.ToString()!);
                var result = await host.DeliverEventAsync(WorkstreamEventNames.SprintChangedV1, started, started.EventId);
                Assert.True(result.Succeeded, result.Error);
                Assert.Single(sessions);
                Assert.Single(sprints);
                Assert.Equal(0, starts);
                Assert.Null(f.Items.Single(t => t.Id == candidate.Id).SprintId);
                Assert.Equal(candidate.EstimatePoints, f.Items.Single(t => t.Id == candidate.Id).EstimatePoints);
            }
            sprints[0] = sprint1;
            if (availabilityChanges)
                Update(candidate.Id, t => t with { PlanningRevision = t.PlanningRevision + 1 });
        }
        if (!independent) await SpecialistAgent.EnsureDraftSprintAsync(board.Id, "Orbit", f.Runtime.CreateContext(), default);
        var estimate = root with { CorrelationId = SpecialistAgent.SprintEstimationCorrelation(board.Id, "reconciled", 2),
            WorkContext = new(f.Cycle.WorkstreamId, f.Cycle.TeamId, board.Id, SourceFingerprint: "reconciled") };
        if (documentOnly && verify)
        {
            var completeTeam = roster;
            roster = roster with { Members = [engineer, manager], Revision = roster.Revision + 1 };
            // An already approved slot is still absent from this roster.
            var producer = new AgentIdentity(manager.EmployeeId, "Gabriel", null, null, null, [], null, Guid.NewGuid().ToString(), "Marcus");
            var approved = JsonSerializer.Deserialize<ResourceChangeRequestResponse>("{}")! with {
                Id = Guid.NewGuid(), RequesterOrganizationUserId = Guid.Parse(producer.EmployeeId), ManagerOrganizationUserId = Guid.Parse(producer.ManagerEmployeeId!),
                TeamId = f.Cycle.TeamId, Status = "Approved", Roles =
                    [new("game-quality-assurance", "team", "QA", "Verify output", 1, 1, "This sprint", ["work.execution.run"], false, null, null)] };
            f.Runtime.RegisterCapability<ResourceChangeReadRequest, ResourceChangeReadResponse>(PlatformCapabilities.ResourceChangeRead,
                (_, _) => Task.FromResult(new ResourceChangeReadResponse([approved])));
            await new SpecialistAgent().HandlePersonalTodoAsync(estimate, f.Runtime.CreateContext(identity: producer), default);
            Assert.True(f.Items.Single(t => t.ProposalProvenance?.ProposalItemKey == task.ProposalKey).EstimatePoints > 0);
            Assert.Equal(0, qaConsults);
            Assert.DoesNotContain(todos, t => t.CorrelationId!.StartsWith("producer-readiness:"));
            roster = completeTeam with { Revision = roster.Revision + 1 };
        }
        await new SpecialistAgent().HandlePersonalTodoAsync(estimate, f.Runtime.CreateContext(), default);
        if (preview)
            Assert.Equal(availabilityChanges ? 2 : 1, sessions.Count(s => s.Key.StartsWith("producer-estimation-session:")));
        var readiness = Assert.Single(todos, x => x.CorrelationId!.StartsWith("producer-readiness:"));
        Assert.Equal(documentOnly?0:1, qaConsults); // Adaptive structure is local validation; the legacy protocol remains compatible.
        Assert.Single(f.Items, x => x.SprintId == sprints[1].Id); Assert.Equal(0, starts);
        var held = await new SpecialistAgent().HandlePersonalTodoAsync(readiness, f.Runtime.CreateContext(), default);
        Assert.Equal(0, starts);
        if (documentOnly) Assert.Null(held.Dependency);
        else Assert.Equal(new PersonalTodoDependency(ProjectPipelineCapabilities.Changed, readiness.WorkContext!.WorkstreamId!.Value, "missing"), held.Dependency);
        if (documentOnly && verify)
        {
            var snapshot = roster;
            roster = roster with { Members = [engineer, manager], Revision = roster.Revision + 1 };
            await new SpecialistAgent().HandlePersonalTodoAsync(readiness, f.Runtime.CreateContext(), default);
            Assert.Null(sprints[1].CapacityPoints);
            Assert.Equal(0, starts);
            Assert.Equal(1, preflights);
            roster = snapshot with { Revision = roster.Revision + 1 };
            await new SpecialistAgent().HandlePersonalTodoAsync(estimate, f.Runtime.CreateContext(), default);
        }
        preflightValid = true;
        if (availabilityChanges)
        {
            calendarRevision++;
            await new SpecialistAgent().HandlePersonalTodoAsync(readiness, f.Runtime.CreateContext(), default);
            Assert.Equal(1, starts);
            Assert.True(sprints[1].CapacityPoints > 0);
        }
        await new SpecialistAgent().HandlePersonalTodoAsync(readiness, f.Runtime.CreateContext(), default);
        await new SpecialistAgent().HandlePersonalTodoAsync(readiness, f.Runtime.CreateContext(), default);
        Assert.Equal(1, starts); Assert.Equal(2, preflights); Assert.Equal(2, sprints.Count);
        Assert.All(f.Items.Where(x => completedIds.Contains(x.Id)), x => Assert.Equal("Completed", x.Status));
        Assert.Equal(3, f.Items.Count(x => x.ProposalProvenance is null));

        Task Publish(AgentTeamContext roster) => SpecialistAgent.PublishCanonicalBacklogAsync(f.Cycle.BoardId, roster, f.Cycle, [], f.Refinement!, f.DetailArtifact!,
            new(f.Cycle, [], [], [], "accepted"), f.Refinement!, f.DetailArtifact!, f.Detail!, f.Runtime.CreateContext(), default);
        static AgentOperatingStateResponse State(string key, JsonElement payload) => new(Guid.NewGuid(), key, "test", 1, "Active", new Dictionary<string, string>(), [], "", [], Guid.Empty, payload, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
    }
}
