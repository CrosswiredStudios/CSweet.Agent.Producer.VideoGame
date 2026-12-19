using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.Agent.Testing;
using CSweet.WorkManagement.Contracts;
using CrosswiredStudios.VideoGame.AgentKit;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed partial class BrickstormDeliveryTests
{
    [Fact]
    public void Draft_limit_keeps_prerequisites_before_consumers_and_skips_unresolvable_inputs()
    {
        var ids = Enumerable.Range(1, 16).ToDictionary(i => i, _ => Guid.NewGuid());
        var board = Guid.NewGuid();
        WorkItem Ticket(int number, params int[] inputs) =>
            new(ids[number], board, null, null, "Task", $"Ticket {number}", "", "Ready", "High", null, number, 1, null)
            {
                ProposalProvenance = new(Guid.NewGuid(), "accepted", number.ToString()),
                Planning = new(["Implement"], ["Verify"]) { DependencyItemIds = inputs.Select(n => ids[n]).ToArray() }
            };
        // 9 has fewer direct dependencies than 8 but requires 8. Missing, circular and
        // already scheduled inputs must not consume a slot in the provisional eight.
        WorkItem[] boardItems = [Ticket(1), Ticket(2), Ticket(3), Ticket(4), Ticket(5), Ticket(6), Ticket(7, 10),
            Ticket(8, 1, 2, 3, 4, 5), Ticket(9, 1, 2, 3, 8), Ticket(10) with { Status = "Completed" },
            Ticket(11, 12), Ticket(12, 11), Ticket(13, 16), Ticket(14, 15), Ticket(15) with { SprintId = Guid.NewGuid() }];
        var selected = SpecialistAgent.DraftScope(boardItems.Reverse().ToArray()).ToArray();
        Assert.Equal(Enumerable.Range(1, 8).Select(n => ids[n]), selected.Select(t => t.Id));
        var available = new HashSet<Guid> { ids[10] };
        foreach (var ticket in selected)
        {
            Assert.All(ticket.Planning!.DependencyItemIds, id => Assert.Contains(id, available));
            Assert.True(available.Add(ticket.Id));
        }
    }

    [Theory, Trait("Category", "AgentHarness")]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Prism_Breaker_returned_QA_request_revises_on_unchanged_metrics_once_and_waits_for_the_hire(bool proseFirst, bool support)
    {
        var fixture = new SprintStaffingFixture(true, qualityStageOnly: true);
        var queue = new PlanningCard(fixture.Card, fixture.Runtime);
        const string feedback = "Name the tickets, pass criteria and evidence. Explain why the technical reviewer cannot cover independent QA.";
        var returned = fixture.AddReview("game-quality-assurance", "RevisionRequested") with {
            DecisionComment = feedback, Evidence = [new("scope-capability-gap", SprintStaffingFixture.CurrentRevision,
                "BRICK-11: Independent verification is required for this deliverable.")] };
        fixture.Reviews[^1] = returned;
        const string response = "The build needs an independent recorded quality result before the sprint can deliver it.";
        int judgments = 0;
        fixture.Runtime.RegisterCapability<JsonElement, object>(PlatformCapabilities.LlmChatStream, (input, _) => {
            judgments++;
            var systemPrompt = input.GetProperty("messages")[0].GetProperty("text").GetString()!;
            Assert.Contains("\"alternatives\":[", systemPrompt);
            var prompt = input.GetProperty("messages")[1].GetProperty("text").GetString()!;
            Assert.Contains(feedback, prompt);
            Assert.Contains("Produce the initial Chromium build", prompt);
            Assert.Contains("Record the result", prompt);
            Assert.DoesNotContain("BRICK-99", prompt);
            Assert.Contains("proposedRoles", prompt);
            var facts = JsonSerializer.Deserialize<JsonElement>(prompt);
            Assert.Equal(new[] { "BRICK-11", "BRICK-12" }, facts.GetProperty("recordedQualityDelegations").EnumerateArray().Select(k => k.GetString()));
            Assert.Equal(2, facts.GetProperty("assessedAlternatives").GetArrayLength());
            var revised = Assert.Single(facts.GetProperty("proposedRoles").EnumerateArray());
            Assert.Contains("compute.execute.v1", revised.GetProperty("RequiredCapabilities").EnumerateArray().Select(x => x.GetString()));
            Assert.Contains("Verify each named candidate when available", prompt);
            if (proseFirst && judgments == 1)
                return Task.FromResult<object>(new { text = """
                    ## Response to Marcus Vale's revision request — staffing package for `game-quality-assurance`

                    **canSupportRequest: false — not because independent verification isn't needed, but because the headcount can't be justified against Sprint 1's actual work.**
                    """ });
            return Task.FromResult<object>(new { text = JsonSerializer.Serialize(new { canSupportRequest = support, rationale = support ? response : "The Producer needs a named deliverable before requesting this role.",
                alternatives = new[] { "The technical reviewer lacks the QA role; delaying the verifier also delays sprint readiness." } }) });
        });
        var wake = new PersonalTodoAvailableEvent(fixture.Owner, fixture.Card.BoardId, fixture.Card.Id);
        var delivery = Guid.NewGuid();
        async Task Deliver(Guid id)
        {
            var host = new AgentTestHost(new SpecialistAgent(), fixture.Runtime, fixture.Identity, fixture.Business.ToString());
            var configured = await host.ExecuteCapabilityAsync(AgentConfigurationCapabilities.Update,
                new UpdateAgentConfigurationRequest(new Dictionary<string,JsonElement> { ["llmProviderId"] = JsonSerializer.SerializeToElement(fixture.Owner),
                    ["llmModel"] = JsonSerializer.SerializeToElement("staffing-review-fixture") }));
            Assert.True(configured.Succeeded, configured.Error);
            var result = await host.DeliverEventAsync(PersonalTodoEvents.Available, wake, id);
            Assert.True(result.Succeeded, result.Error);
        }
        await Deliver(delivery);
        var revision = Assert.Single(fixture.PlanningChanges);
        Assert.Equal("Verify the pinned dependency set", revision.Title);
        Assert.Null(revision.StageAssignments);
        Assert.Contains(revision.Planning.DelegationRecommendations, d => d.StageKey == "specialist-execution" && d.RequiredRoleKey == "game-engineer");
        Assert.Contains(revision.Planning.DelegationRecommendations, d => d.StageKey == "quality" && d.RequiredRoleKey == "game-quality-assurance");
        if (!support)
        {
            Assert.Empty(fixture.Proposals);
            Assert.Equal(PersonalTodoStatuses.Blocked, queue.Card.Status);
            Assert.Contains("named deliverable", queue.Card.BlockReason);
            Assert.Equal(2, judgments);
            return;
        }
        await Deliver(delivery);
        var proposal = Assert.Single(fixture.Proposals);
        Assert.Equal(returned.Id, proposal.RevisesRequestId);
        Assert.Equal(fixture.Baseline.Id, proposal.SupersedesRequestId);
        Assert.Equal(response, proposal.Rationale);
        var qa = Assert.Single(proposal.Roles, r => r.RoleKey == "game-quality-assurance");
        Assert.Contains("build-validation", qa.PreferredSpecializationKeys);
        Assert.Subset(qa.RequiredCapabilities.ToHashSet(), new HashSet<string> { "work.execution.run", "work.delivery.read.v1",
            "work.delivery.evidence.read.v1", "compute.execute.v1", "compute.read.v1" });
        Assert.Contains("quality", qa.Purpose);
        Assert.Contains("Record the result", qa.Purpose);
        Assert.Equal(SprintStaffingFixture.CurrentRevision, Assert.Single(proposal.Evidence).SourceRevision);
        var replacement = fixture.Reviews[^1];
        Assert.Equal(StaffingReviews.Dependency(replacement), queue.Card.Wait?.Dependency);
        fixture.Decide(replacement, "Approved");
        Assert.True(queue.ReleaseDependency(PersonalTodoDependencyKinds.ResourceChange, replacement.Id, "Approved"));
        await Deliver(Guid.NewGuid());
        Assert.Equal(new PersonalTodoDependency(WorkforceEvents.Changed, fixture.Team, "4"), queue.Card.Wait?.Dependency);
        Assert.Single(fixture.Proposals);
        Assert.Single(fixture.PlanningChanges);
        Assert.Equal(proseFirst ? 2 : 1, judgments);
    }

    [Theory, Trait("Category", "AgentHarness")]
    [InlineData("pending-and-returned", true)]
    [InlineData("already-returned", true)]
    [InlineData("unrelated-newer-return", true)]
    [InlineData("already-returned", false)]
    public async Task Selected_sprint_tickets_drive_staffing_revision_and_wake_once(string scenario, bool needsQa)
    {
        var fixture = new SprintStaffingFixture(needsQa);
        var queue = new PlanningCard(fixture.Card, fixture.Runtime);
        var wake = new PersonalTodoAvailableEvent(fixture.Owner, fixture.Card.BoardId, fixture.Card.Id);
        var returned = fixture.AddReview("game-engineer",
            scenario == "pending-and-returned" ? "Pending" : "RevisionRequested");
        if (scenario == "unrelated-newer-return") fixture.AddReview("game-designer", "RevisionRequested");

        async Task Deliver(Guid deliveryId)
        {
            var host = new AgentTestHost(new SpecialistAgent(), fixture.Runtime, fixture.Identity, fixture.Business.ToString());
            var result = await host.DeliverEventAsync(PersonalTodoEvents.Available, wake, deliveryId);
            Assert.True(result.Succeeded, result.Error);
        }

        if (scenario == "pending-and-returned")
        {
            var first = Guid.NewGuid();
            await Deliver(first);
            Assert.Equal(StaffingReviews.Dependency(returned), queue.Card.Wait?.Dependency);
            Assert.Empty(fixture.Proposals);
            Assert.False(queue.ReleaseDependency(PersonalTodoDependencyKinds.ResourceChange, Guid.NewGuid(), "RevisionRequested"));
            returned = fixture.Decide(returned, "RevisionRequested");
            Assert.True(queue.ReleaseDependency(PersonalTodoDependencyKinds.ResourceChange, returned.Id, returned.Status));
            Assert.False(queue.ReleaseDependency(PersonalTodoDependencyKinds.ResourceChange, returned.Id, returned.Status));
        }

        var pickup = Guid.NewGuid();
        await Deliver(pickup);
        var proposal = Assert.Single(fixture.Proposals);
        var replacement = fixture.Reviews.Last();
        Assert.Equal(scenario == "unrelated-newer-return" ? (Guid?)null : returned.Id, proposal.RevisesRequestId);
        Assert.Equal(fixture.Baseline.Id, proposal.SupersedesRequestId);
        Assert.Equal(fixture.Project, proposal.WorkstreamId);
        Assert.Equal(fixture.Team, proposal.TeamId);
        Assert.Equal(needsQa ? ["game-engineer", "game-quality-assurance"] : new[] { "game-engineer" },
            replacement.Deltas.Select(d => d.Role.RoleKey).Order(StringComparer.Ordinal));
        var evidence = Assert.Single(proposal.Evidence);
        Assert.Equal(SprintStaffingFixture.CurrentRevision, evidence.SourceRevision);
        Assert.Contains(fixture.Sprint.Id.ToString("D"), evidence.Summary);
        Assert.Contains("BRICK-11", evidence.Summary);
        if (needsQa) Assert.Contains("BRICK-15", evidence.Summary);
        Assert.DoesNotContain("BRICK-99", evidence.Summary);
        Assert.Equal(StaffingReviews.Dependency(replacement), queue.Card.Wait?.Dependency);
        await Deliver(pickup);
        Assert.Single(fixture.Proposals);

        // A second return with identical evidence and requested coverage needs direction.
        // It must not open a duplicate application for the same work.
        if (scenario == "unrelated-newer-return")
        {
            replacement = fixture.Decide(replacement, "RevisionRequested");
            Assert.True(queue.ReleaseDependency(PersonalTodoDependencyKinds.ResourceChange, replacement.Id, replacement.Status));
            await Deliver(Guid.NewGuid());
            Assert.Contains(replacement.Id.ToString("D"), queue.Card.Wait?.Reason);
            Assert.Single(fixture.Proposals);
            return;
        }

        var approved = fixture.Decide(replacement, "Approved");
        Assert.True(queue.ReleaseDependency(PersonalTodoDependencyKinds.ResourceChange, approved.Id, approved.Status));
        var approvedWake = Guid.NewGuid();
        await Deliver(approvedWake);
        await Deliver(approvedWake);
        Assert.Single(fixture.Proposals);
        Assert.Equal(new PersonalTodoDependency(WorkforceEvents.Changed, fixture.Team, "4"), queue.Card.Wait?.Dependency);
    }

    private sealed class SprintStaffingFixture
    {
        private const string ReturnedMessage = "Refresh the proposal with the current trusted flow-metrics source revision.";
        private const string PreviousRevision = "9a4a7fb13c36ea6e5eef0b639bd7199124563828e58c09db9dc741c460fd111a";
        public const string CurrentRevision = "7bd88040dc95c57605be66a1d9db51bcc35afe8df16bc6d48fd61ac0055ec568";

        public readonly Guid Owner = Guid.NewGuid();
        public readonly Guid Project = Guid.NewGuid();
        public readonly Guid Team = Guid.NewGuid();
        public readonly Guid Business = Guid.NewGuid();
        private readonly Guid _manager = Guid.NewGuid();
        private readonly Guid _installation = Guid.NewGuid();
        private readonly DateTimeOffset _created = DateTimeOffset.UtcNow.AddHours(-1);
        private readonly Guid _chat = Guid.NewGuid();
        public WorkSprint Sprint { get; }
        public PersonalTodoItem Card { get; }
        public AgentIdentity Identity => new(Owner.ToString(), "Gabriel", null, "Producer", null, [], null, _manager.ToString(), "Marcus");
        public AgentTestRuntime Runtime { get; } = new();
        public List<ResourceChangeRequestResponse> Reviews { get; } = [];
        public List<ResourceChangeProposalRequest> Proposals { get; } = [];
        public List<ReviseWorkItemPlanningRequest> PlanningChanges { get; } = [];
        public ResourceChangeRequestResponse Baseline { get; }

        public SprintStaffingFixture(bool needsQa, bool qualityStageOnly = false)
        {
            const string digest = "accepted-increment";
            var boardId = Guid.NewGuid();
            Sprint = new(Guid.NewGuid(), boardId, "Production Sprint 1", "First increment", "Planned",
                null, null, null, null, null, 0, 0, 0, 0, 1) { Sequence = 1 };
            var board = new WorkBoardSummary(boardId, "BRICK", "Brickstorm", false, false, 1, [])
                { TeamId = Team, WorkstreamId = Project, ManagerOrganizationUserId = Owner };
            var development = Ticket("BRICK-11", "Produce the initial Chromium build", "game-engineer", Sprint.Id);
            var qa = Ticket("BRICK-15", "Run the independent Chromium verification", "game-quality-assurance", Sprint.Id, development.Id);
            var later = Ticket("BRICK-99", "Design a later level", "game-designer", null);
            WorkItem[] items = needsQa ? [development, qa, later] : [development, later];
            if (qualityStageOnly)
                items = [development with { Planning = development.Planning! with { DelegationRecommendations =
                    [.. development.Planning.DelegationRecommendations, new("quality", "game-quality-assurance", ["work.execution.run"], null, true, "Independent verification is required for this deliverable.")] } },
                    Ticket("BRICK-12", "Verify the pinned dependency set", "game-engineer", Sprint.Id), later];
            WorkItem Ticket(string label, string title, string role, Guid? sprintId, params Guid[] dependsOn) =>
                new(Guid.NewGuid(), boardId, null, sprintId, "Task", title, title, "Ready", "High", null, 0, 1, null)
                {
                    Identifier = label, ExecutionMode = WorkItemExecutionModes.Executable,
                    ProposalProvenance = new(Guid.NewGuid(), digest, label),
                    Planning = new([title], ["Record the result"]) { DependencyItemIds = dependsOn,
                        DelegationRecommendations = [new("specialist-execution", role, ["work.execution.run"], null, true, title)] }
                };
            Card = JsonSerializer.Deserialize<PersonalTodoItem>("{}")! with
            {
                Id = Guid.NewGuid(), BoardId = Guid.NewGuid(), OwnerOrganizationUserId = Owner, Revision = 1, Status = PersonalTodoStatuses.Ready,
                CorrelationId = SpecialistAgent.SprintEstimationCorrelation(boardId, digest, 1),
                WorkContext = new(Project, Team, boardId, SourceFingerprint: digest)
            };
            var cycle = new ProducerPlanningCycleState(Project, boardId, Team, "brief", null, null, null,
                null, digest, digest, _created) { AdaptivePlanning = true };
            var state = JsonSerializer.Deserialize<AgentOperatingStateResponse>("{}")! with
            {
                Payload = JsonSerializer.SerializeToElement(new ProducerOperatingState
                    { PlanningCycles = new Dictionary<Guid, ProducerPlanningCycleState> { [Project] = cycle } })
            };
            var roster = new AgentTeamContext(Team.ToString(), "games", "Games", 4, _manager.ToString(), "Marcus", [], [], 0, false);
            Baseline = Review("Approved", qualityStageOnly ? [Role("game-producer"), Role("game-engineer")] : [Role("game-producer")], []) with
                { RequesterOrganizationUserId = _manager, WorkstreamId = null };
            Reviews.Add(Baseline);
            var states = new Dictionary<string, AgentOperatingStateResponse> { [ProjectStateKeys.Portfolio("producer")] = state };
            Runtime.RegisterCapability<AgentOperatingStateReadRequest, AgentOperatingStateReadResponse>(
                    PlatformCapabilities.AgentOperatingStateRead, (r, _) => Task.FromResult(new AgentOperatingStateReadResponse(states.GetValueOrDefault(r.StateKey))))
                .RegisterCapability<AgentOperatingStateWriteRequest, AgentOperatingStateResponse>(PlatformCapabilities.AgentOperatingStateWrite,
                    (r, _) => Task.FromResult(states[r.StateKey] = state with { StateKey = r.StateKey, Payload = r.Payload }))
                .RegisterCapability<ReadWorkstreamRequest, WorkstreamDetail>(PlatformCapabilities.WorkstreamRead,
                    (_, _) => Task.FromResult(JsonSerializer.Deserialize<WorkstreamDetail>("{}")! with { Id = Project }))
                .RegisterCapability<WorkBoardReference, WorkBoardDetail>(WorkItemCapabilities.Read,
                    (_, _) => Task.FromResult(new WorkBoardDetail(board, [], items)))
                .RegisterCapability<ReviseWorkItemPlanningRequest, WorkItem>(WorkItemCapabilities.RevisePlanning, (r, _) => {
                    var index = Array.FindIndex(items, t => t.Id == r.ItemId);
                    var ticket = items[index];
                    Assert.Equal(ticket.Revision, r.ExpectedRevision);
                    Assert.Equal(ticket.PlanningRevision, r.ExpectedPlanningRevision);
                    PlanningChanges.Add(r);
                    return Task.FromResult(items[index] = ticket with { Planning = r.Planning, Revision = ticket.Revision + 1,
                        PlanningRevision = ticket.PlanningRevision + 1 });
                })
                .RegisterCapability<WorkBoardReference, IReadOnlyList<WorkSprint>>(WorkSprintCapabilities.Read,
                    (_, _) => Task.FromResult<IReadOnlyList<WorkSprint>>([Sprint]))
                .RegisterCapability<TeamRosterV2Request, TeamRosterV2Response>(PlatformCapabilities.TeamRosterReadV2,
                    (_, _) => Task.FromResult(new TeamRosterV2Response(roster, Project)))
                .RegisterCapability<ResourceChangeReadRequest, ResourceChangeReadResponse>(PlatformCapabilities.ResourceChangeRead,
                    (_, _) => Task.FromResult(new ResourceChangeReadResponse(Reviews.ToArray())))
                .RegisterCapability<ReadWorkFlowMetricsRequest, WorkFlowMetricsReport>(WorkFlowMetricCapabilities.Read,
                    (request, _) =>
                    {
                        Assert.Equal(boardId, request.BoardId);
                        Assert.Equal(Team, request.TeamId);
                        Assert.Equal(Project, request.WorkstreamId);
                        return Task.FromResult(JsonSerializer.Deserialize<WorkFlowMetricsReport>("{}")! with { SourceRevision = CurrentRevision });
                    })
                .RegisterCapability<CreateCommunicationChat, object>(CommunicationCapabilities.ChatCreate,
                    (_, _) => Task.FromResult<object>(new { chat = new { id = _chat } }))
                .RegisterCapability<ResourceChangeProposalRequest, ResourceChangeRequestResponse>(PlatformCapabilities.ResourceChangePropose,
                    (request, _) => Task.FromResult(Accept(request)));
        }

        public ResourceChangeRequestResponse AddReview(string roleKey, string status)
        {
            var role = Role(roleKey);
            var review = Review(status, [.. Baseline.Roles, role], [new("Add", role, null)]);
            Reviews.Add(review);
            return review;
        }

        public ResourceChangeRequestResponse Decide(ResourceChangeRequestResponse review, string status)
        {
            var decided = review with { Status = status, DecidedAt = DateTimeOffset.UtcNow,
                DecisionComment = status == "RevisionRequested" ? ReturnedMessage : null };
            return Reviews[Reviews.FindIndex(r => r.Id == review.Id)] = decided;
        }

        private ResourceChangeRequestResponse Accept(ResourceChangeProposalRequest request)
        {
            var deltas = request.Roles.Where(r => Baseline.Roles.All(b => b.RoleKey != r.RoleKey))
                .Select(r => new ResourceChangeRoleDelta("Add", r, null)).ToArray();
            if (request.RevisesRequestId is Guid revises) Assert.Equal(Reviews.Last().Id, revises);
            var proposal = Review("Pending", request.Roles, deltas) with
            {
                RevisesRequestId = request.RevisesRequestId, SupersedesRequestId = request.SupersedesRequestId,
                Evidence = request.Evidence
            };
            Proposals.Add(request);
            Reviews.Add(proposal);
            return proposal;
        }

        private ResourceChangeRequestResponse Review(string status, IReadOnlyList<ResourceChangeRole> roles,
            IReadOnlyList<ResourceChangeRoleDelta> deltas) =>
            new(Guid.NewGuid(), Business, Owner, _installation, _manager, _chat, Guid.Empty, "Develop the game",
                "Staff the accepted increment", 4, roles, deltas, [], [], null, status, "Delivered",
                status == "RevisionRequested" ? ReturnedMessage : null, _created.AddMinutes(Reviews.Count), null)
            {
                TeamId = Team, WorkstreamId = Project,
                Evidence = [new("scope-capability-gap", PreviousRevision, "First delivery capability gap.")]
            };

        private ResourceChangeRole Role(string key) => new(key, "games", key, "Delivery", 1, 3, "Next increment",
            ["work.execution.run"], false, Owner, null);
    }
}
