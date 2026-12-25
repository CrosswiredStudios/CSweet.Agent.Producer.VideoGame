using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.Agent.Testing;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed class SprintProgressionTests
{
    [Theory, Trait("Category", "AgentHarness")]
    [InlineData("scheduled", true)]
    [InlineData("blocked", false)]
    [InlineData("other-owner", false)]
    [InlineData("other-sprint", false)]
    [InlineData("repair", false)]
    public async Task Superseded_estimation_requires_an_active_replacement_for_the_same_scope(string scenario, bool retire)
    {
        var now = DateTimeOffset.UtcNow;
        var manager = Guid.NewGuid();
        var project = Guid.NewGuid();
        var board = Guid.NewGuid();
        var team = Guid.NewGuid();
        var roster = new AgentTeamContext(team.ToString(), "Game", "Game", 1, manager.ToString(), "Producer", [], [], 0, false);
        var cycle = new ProducerPlanningCycleState(project, board, team, "planning", null, null, null, null, null, "current", now);
        var card = new PersonalTodoItem(Guid.NewGuid(), Guid.NewGuid(), manager, manager, "Producer", "Estimate", "",
            PersonalTodoStatuses.Ready, "High", 0, 1, null, null, null, [], null, null, now, now) {
            CorrelationId = SpecialistAgent.SprintEstimationCorrelation(board, "old", 3),
            WorkContext = new(WorkstreamId: project, TeamId: team, BoardId: board, SourceFingerprint: "old",
                WorkItemId: scenario == "repair" ? Guid.NewGuid() : null)
        };
        var replacement = card with {
            Id = Guid.NewGuid(), OwnerOrganizationUserId = scenario == "other-owner" ? Guid.NewGuid() : manager,
            Status = scenario == "blocked" ? PersonalTodoStatuses.Blocked : PersonalTodoStatuses.Running,
            CorrelationId = SpecialistAgent.SprintEstimationCorrelation(board, "current", scenario == "other-sprint" ? 4 : 3),
            WorkContext = card.WorkContext with { SourceFingerprint = "current", WorkItemId = null }
        };
        var completed = new List<Guid>();
        var deferred = new List<Guid>();
        var claimed = false;
        var runtime = new AgentTestRuntime()
            .RegisterCapability<WorkBoardReference, IReadOnlyList<WorkSprint>>(WorkSprintCapabilities.Read,
                (_, _) => Task.FromResult<IReadOnlyList<WorkSprint>>([Sprint(board, 3, "Planned")]))
            .RegisterCapability<TeamRosterV2Request, TeamRosterV2Response>(PlatformCapabilities.TeamRosterReadV2,
                (_, _) => Task.FromResult(new TeamRosterV2Response(roster, project)))
            .RegisterCapability<ReadWorkstreamRequest, WorkstreamDetail>(PlatformCapabilities.WorkstreamRead,
                (_, _) => Task.FromResult(JsonSerializer.Deserialize<WorkstreamDetail>("{}")! with { Id = project }))
            .RegisterCapability<object, PersonalTodoDirectory>(PersonalTodoCapabilities.Read, (_, _) =>
                Task.FromResult(new PersonalTodoDirectory([new(card.BoardId, manager, "Producer", null, null, 1, [card, replacement])], manager)))
            .RegisterCapability<ClaimPersonalTodoItemRequest, PersonalTodoClaim>(PersonalTodoCapabilities.Claim, (_, _) =>
            {
                if (claimed) return Task.FromResult(new PersonalTodoClaim(null));
                claimed = true;
                return Task.FromResult(new PersonalTodoClaim(card));
            })
            .RegisterCapability<CompletePersonalTodoItemRequest, PersonalTodoItem>(PersonalTodoCapabilities.Complete,
                (r, _) => { completed.Add(r.ItemId); return Task.FromResult(card with { Status = PersonalTodoStatuses.Completed }); })
            .RegisterCapability<DeferPersonalTodoItemRequest, PersonalTodoItem>(PersonalTodoCapabilities.Defer,
                (r, _) => { deferred.Add(r.ItemId); return Task.FromResult(card with { Status = PersonalTodoStatuses.Running }); });
        new OperatingStateFixture(runtime).Seed("video-game/producer/portfolio", new ProducerOperatingState {
            PlanningCycles = new Dictionary<Guid, ProducerPlanningCycleState> { [project] = cycle }
        });
        var identity = new AgentIdentity(manager.ToString(), "Producer", null, "game-producer", null, [], null, null, null);
        var wake = new PersonalTodoAvailableEvent(manager, card.BoardId, card.Id);
        var id = Guid.NewGuid();
        for (var i = 0; i < 2; i++)
        {
            var host = new AgentTestHost(new SpecialistAgent(), runtime, identity);
            var result = await host.DeliverEventAsync(PersonalTodoEvents.Available, wake, id);
            Assert.True(result.Succeeded, result.Error);
            Assert.Equal(card.Id, Assert.Single(retire ? completed : deferred));
            Assert.Empty(retire ? deferred : completed);
        }
    }

    [Fact]
    public async Task Replayed_estimation_waits_for_active_sprint_before_any_planning_effect()
    {
        var board = Guid.NewGuid();
        var commitment = JsonSerializer.Deserialize<PersonalTodoItem>("{}")! with
        {
            CorrelationId = "producer-estimation:legacy-premature-successor",
            WorkContext = new(WorkstreamId: Guid.NewGuid(), TeamId: Guid.NewGuid(), BoardId: board, SourceFingerprint: "digest")
        };
        var runtime = new AgentTestRuntime().RegisterCapability<WorkBoardReference, IReadOnlyList<WorkSprint>>(
            WorkSprintCapabilities.Read, (_, _) => Task.FromResult<IReadOnlyList<WorkSprint>>([Sprint(board, 1, "Active")]));
        // No roster, estimation, QA or mutation capabilities exist in this runtime.
        var result = await new SpecialistAgent().HandlePersonalTodoAsync(commitment, runtime.CreateContext(), default);
        var reviewAt = Assert.IsType<DateTimeOffset>(typeof(PersonalTodoResult)
            .GetProperty("NextReviewAt", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(result));
        Assert.True(reviewAt > DateTimeOffset.UtcNow);
        Assert.Equal(PersonalTodoResult.WaitingUntil(reviewAt,
            "Waiting for the active sprint to finish before preparing its successor."), result);
    }

    [Fact]
    public void Completed_sprint_advances_sequence_and_gets_distinct_replay_safe_creation_identity()
    {
        var board = Guid.NewGuid();
        var receipts = new Dictionary<string, WorkSprint>();
        WorkSprint Create(int sequence)
        {
            var key = SpecialistAgent.SprintCreationKey(board, "approved-scope", sequence);
            if (!receipts.TryGetValue(key, out var sprint)) receipts[key] = sprint = Sprint(board, sequence, "Planned");
            return sprint;
        }
        var first = Create(SpecialistAgent.PlanningSprintSequence([]));
        var secondSequence = SpecialistAgent.PlanningSprintSequence([first with { Status = "Completed" }]);
        var second = Create(secondSequence);
        Assert.Equal(2, second.Sequence);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(second.Id, Create(secondSequence).Id);
        Assert.Equal(2, receipts.Count);
        Assert.Equal(2, SpecialistAgent.PlanningSprintSequence([first with { Status = "Completed" }, second]));
        Assert.Equal(3, SpecialistAgent.PlanningSprintSequence([first with { Status = "Completed" }, second with { Status = "Cancelled" }]));
    }

    [Fact]
    public async Task Reconnect_discovery_ignores_legacy_completed_successor_and_deduplicates_recovery()
    {
        var board = Guid.NewGuid(); var digest = new string('a', 64);
        var legacy = JsonSerializer.Deserialize<PersonalTodoItem>("{}")! with
        {
            Id = Guid.NewGuid(), Status = PersonalTodoStatuses.Completed,
            CorrelationId = $"producer-estimation:{board:N}:{digest}:2"
        };
        var items = new List<PersonalTodoItem> { legacy }; var adds = 0;
        var runtime = new AgentTestRuntime()
            .RegisterCapability<object, PersonalTodoDirectory>(PersonalTodoCapabilities.Read, (_, _) =>
                Task.FromResult(new PersonalTodoDirectory([new(Guid.NewGuid(), Guid.NewGuid(), "Producer", null, null, 1, items)])))
            .RegisterCapability<AddPersonalTodoItemRequest, PersonalTodoItem>(PersonalTodoCapabilities.Add, (r, _) =>
            {
                adds++;
                var created = legacy with { Id = Guid.NewGuid(), Status = PersonalTodoStatuses.Ready, CorrelationId = r.CorrelationId };
                items.Add(created); return Task.FromResult(created);
            });
        var correlation = SpecialistAgent.SprintEstimationCorrelation(board, digest, 2);
        Assert.True(SpecialistAgent.CommitmentIdempotencyKey(correlation).Length <= 160);
        var context = runtime.CreateContext();
        var first = await SpecialistAgent.EnsureCommitmentAsync(correlation, "Prepare Sprint 2", "Current scope", "Critical", new(BoardId: board), context, default);
        var replay = await SpecialistAgent.EnsureCommitmentAsync(correlation, "Prepare Sprint 2", "Current scope", "Critical", new(BoardId: board), context, default);
        Assert.NotEqual(legacy.Id, first.Id); Assert.Equal(first.Id, replay.Id); Assert.Equal(1, adds);
        Assert.Equal(PersonalTodoStatuses.Completed, legacy.Status);
    }

    [Theory]
    [InlineData("Completed", false)]
    [InlineData("Done", false)]
    [InlineData("Cancelled", false)]
    [InlineData("Backlog", true)]
    public void Candidate_discovery_excludes_terminal_work_even_after_scope_is_cleared(string status, bool eligible)
    {
        var item = JsonSerializer.Deserialize<WorkItem>("{}")! with
        {
            ExecutionMode = WorkItemExecutionModes.Executable, Status = status,
            ProposalProvenance = new(Guid.NewGuid(), "evidence", "task")
        };
        Assert.Equal(eligible, SpecialistAgent.IsSprintCandidate(item, []));
        Assert.False(SpecialistAgent.IsSprintCandidate(item with { SprintId = Guid.NewGuid() }, []));
    }

    private static WorkSprint Sprint(Guid board, int sequence, string status) =>
        new(Guid.NewGuid(), board, $"Sprint {sequence}", "Deliver", status, null, null, null, null, null, 0, 0, 0, 0, 1) { Sequence = sequence };
}
