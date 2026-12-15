using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.Agent.Testing;
using CSweet.WorkManagement.Contracts;
using CrosswiredStudios.VideoGame.AgentKit;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed class CorrectiveSprintPreflightTests
{
    [Fact, Trait("Category", "AgentHarness")]
    public async Task Retained_preflight_starts_only_the_linked_repair_once_after_restart()
    {
        var now = DateTimeOffset.UtcNow;
        var manager = Guid.NewGuid();
        var team = Guid.NewGuid();
        var project = Guid.NewGuid();
        var board = new WorkBoardSummary(Guid.NewGuid(), "Board", "", false, false, 1, [])
            { ManagerOrganizationUserId = manager, TeamId = team, WorkstreamId = project };
        var sprint = new WorkSprint(Guid.NewGuid(), board.Id, "Original", "", "AwaitingAcceptance", null, null,
            now, null, 8, 3, 1, 8, 0, 3) { Sequence = 1 };
        var planId = Guid.NewGuid();
        WorkItem Repair(int points) => JsonSerializer.Deserialize<WorkItem>("{}")! with {
            Id = Guid.NewGuid(), Title = "Repair", SprintId = sprint.Id, Status = "Ready",
            ExecutionMode = WorkItemExecutionModes.Executable, EstimatePoints = points, StageAssignments = [],
            Delivery = new(Guid.NewGuid(), ["Repair"], ["Check"]) { DeliveryPlanId = planId }
        };
        var code = Repair(3);
        var report = Repair(5);
        var prior = Repair(2) with { Status = "Completed", Delivery = null };
        var detail = new WorkBoardDetail(board, [], [code, report, prior]);
        WorkDeliveryScopeSnapshot Scope(string scope, Guid item) => new(scope, Guid.NewGuid(), board.Id, 1, [item], new([], []), [])
            { ChildDeliveryDigests = new Dictionary<Guid, string> { [item] = new string('d', 64) } };
        var active = new WorkDeliveryPlanResponse(planId, project, "Repair", manager, "Active", 1, 1,
            [], [], [Scope("Story", code.Id), Scope("Release", report.Id)], [], now, now);
        var correction = new WorkDeliveryCorrection(Guid.NewGuid(), Guid.NewGuid(), new string('a', 64), board.Id,
            manager, "Assigned", 3, [Guid.NewGuid()], Guid.NewGuid(), planId, [code.Id, report.Id]);
        var original = active with { Id = Guid.NewGuid(), Status = "Paused", Scopes = [], Corrections = [correction],
            Executions = [new(correction.ExecutionId, "Release", null, board.Id, "Blocked", "review", 1, null, "Changes requested", [], [])] };
        var unrelated = active with { Id = Guid.NewGuid() };
        Assert.False(SpecialistAgent.HasBoundCorrectiveScope(detail, [original, unrelated], sprint.Id));
        Assert.False(SpecialistAgent.HasBoundCorrectiveScope(detail, [original, active, unrelated], sprint.Id));
        Assert.False(SpecialistAgent.HasBoundCorrectiveScope(detail, [original, active with { Status = "Draft" }], sprint.Id));
        Assert.False(SpecialistAgent.HasBoundCorrectiveScope(detail, [original, active with { ManagerOrganizationUserId = Guid.NewGuid() }], sprint.Id));
        Assert.False(SpecialistAgent.HasBoundCorrectiveScope(detail, [original with { Corrections = [correction with { Status = "Completed" }] }, active], sprint.Id));
        Assert.False(SpecialistAgent.HasBoundCorrectiveScope(detail with { Items = [code, report, Repair(1) with { Delivery = null }] }, [original, active], sprint.Id));
        Assert.False(SpecialistAgent.HasBoundCorrectiveScope(detail with { Items = [code, report with { Delivery = null }] }, [original, active], sprint.Id));
        Assert.True(SpecialistAgent.HasBoundCorrectiveScope(detail, [active, original], null));

        var cycle = new ProducerPlanningCycleState(project, board.Id, team, "planning", null, null, null, null, null, "digest", now)
            { AdaptivePlanning = true, Progressive = new("scope", "outline", "directions", ["foundation"]) };
        var roster = new AgentTeamContext(team.ToString(), "Game", "Game", 1, manager.ToString(), "Producer", [], [], 0, false);
        var policy = WorkflowStaffingTests.Policy() with { Stages = [.. WorkflowStaffingTests.Policy().Stages,
            new("task-integration", "Integration", "PlatformAction", null, "", "{}", "{}", 60, 1, new())] };
        var portfolio = new ProducerOperatingState { PlanningCycles = new Dictionary<Guid, ProducerPlanningCycleState> { [project] = cycle } };
        var receipt = new SpecialistAgent.SprintPreparation(SpecialistAgent.PreparedScope([code, report], roster.Revision), "ready");
        AgentOperatingStateResponse State(string key, object payload) => new(Guid.NewGuid(), key, "test", 1, "Active",
            new Dictionary<string, string>(), [], "", [], Guid.Empty, JsonSerializer.SerializeToElement(payload), 1, now, now);
        var card = new PersonalTodoItem(Guid.NewGuid(), Guid.NewGuid(), manager, manager, "Gabriel", "Preflight sprint", "",
            PersonalTodoStatuses.Ready, "High", 0, 1, null, null, null, [], null, null, now, now)
        {
            CorrelationId = $"producer-readiness:{sprint.Id:N}:1",
            WorkContext = new(WorkstreamId: project, TeamId: team, BoardId: board.Id, SprintId: sprint.Id, WorkItemId: code.Id)
        };
        var identity = new AgentIdentity(manager.ToString(), "Producer", null, "game-producer", null, [], null, null, null);
        var wake = new PersonalTodoAvailableEvent(manager, card.BoardId, card.Id);
        var eventId = Guid.NewGuid();
        var checks = new List<StartWorkSprintExecutionRequest>();
        var starts = new List<StartWorkSprintExecutionRequest>();
        var valid = false;
        string? wait = null;
        var claimed = false;
        var runtime = new AgentTestRuntime()
            .RegisterCapability<object, PersonalTodoDirectory>(PersonalTodoCapabilities.Read, (_, _) =>
                Task.FromResult(new PersonalTodoDirectory([new(card.BoardId, manager, "Gabriel", null, null, 1,
                    claimed ? [] : [card])], manager)))
            .RegisterCapability<ClaimPersonalTodoItemRequest, PersonalTodoClaim>(PersonalTodoCapabilities.Claim,
                (_, _) => {
                    if (claimed) return Task.FromResult(new PersonalTodoClaim(null));
                    claimed = true;
                    return Task.FromResult(new PersonalTodoClaim(card));
                })
            .RegisterCapability<CompletePersonalTodoItemRequest, PersonalTodoItem>(PersonalTodoCapabilities.Complete,
                (_, _) => Task.FromResult(card with { Status = "Completed" }))
            .RegisterCapability<DeferPersonalTodoItemRequest, PersonalTodoItem>(PersonalTodoCapabilities.Defer,
                (r, _) => { wait = r.Reason; return Task.FromResult(card); })
            .RegisterCapability<WorkBoardReference, WorkBoardDetail>(WorkItemCapabilities.Read, (_, _) => Task.FromResult(detail))
            .RegisterCapability<WorkBoardReference, IReadOnlyList<WorkSprint>>(WorkSprintCapabilities.Read,
                (_, _) => Task.FromResult<IReadOnlyList<WorkSprint>>([sprint]))
            .RegisterCapability<ReadWorkDeliveryPlansRequest, IReadOnlyList<WorkDeliveryPlanResponse>>(WorkDeliveryCapabilities.Read,
                (_, _) => Task.FromResult<IReadOnlyList<WorkDeliveryPlanResponse>>([original, active]))
            .RegisterCapability<AgentOperatingStateReadRequest, AgentOperatingStateReadResponse>(PlatformCapabilities.AgentOperatingStateRead,
                (r, _) => Task.FromResult(new AgentOperatingStateReadResponse(r.StateKey == ProjectStateKeys.Portfolio("producer")
                    ? State(r.StateKey, portfolio) : r.StateKey == $"producer-sprint-preparation:{sprint.Id:N}" ? State(r.StateKey, receipt) : null)))
            .RegisterCapability<TeamRosterV2Request, TeamRosterV2Response>(PlatformCapabilities.TeamRosterReadV2,
                (_, _) => Task.FromResult(new TeamRosterV2Response(roster, project)))
            .RegisterCapability<ReadWorkstreamRequest, WorkstreamDetail>(PlatformCapabilities.WorkstreamRead,
                (_, _) => Task.FromResult(JsonSerializer.Deserialize<WorkstreamDetail>("{}")! with { Id = project, ProfileDefinitionDigest = "profile" }))
            .RegisterCapability<ConfigureProfileOrchestrationRequest, ConfigureProfileOrchestrationResponse>(WorkOrchestrationCapabilities.ConfigureProfile,
                (_, _) => Task.FromResult(new ConfigureProfileOrchestrationResponse(project, board.Id, 1, policy, [])))
            .RegisterCapability<TeamRepositoryOptionsRequest, IReadOnlyList<TeamRepositoryOption>>(SourceControlCapabilities.TeamRepositoryOptions,
                (_, _) => Task.FromResult<IReadOnlyList<TeamRepositoryOption>>([]))
            .RegisterCapability<StartWorkSprintExecutionRequest, WorkSprintPreflightResult>(WorkOrchestrationCapabilities.Preflight, (r, _) => {
                checks.Add(r);
                return Task.FromResult(new WorkSprintPreflightResult(valid, board.Id, sprint.Id, null, valid ? [] : [new("hold", "Still held")]));
            })
            .RegisterCapability<StartWorkSprintExecutionRequest, WorkSprintExecutionResponse>(WorkOrchestrationCapabilities.Start, (r, _) => {
                starts.Add(r);
                sprint = sprint with { Status = "Active" };
                return Task.FromResult(JsonSerializer.Deserialize<WorkSprintExecutionResponse>("{}")! with { Status = "Active" });
            });
        async Task Deliver(Guid id)
        {
            // Even a stale duplicate claim must reread the stored sprint before acting.
            claimed = false;
            var host = new AgentTestHost(new SpecialistAgent(), runtime, identity);
            var result = await host.DeliverEventAsync(PersonalTodoEvents.Available, wake, id);
            Assert.True(result.Succeeded, result.Error);
        }
        await Deliver(Guid.NewGuid());
        Assert.Contains("Still held", wait);
        Assert.Empty(starts);
        valid = true;
        await Deliver(eventId);
        await Deliver(eventId);
        Assert.Equal(2, checks.Count);
        Assert.Equal(checks.Last(), Assert.Single(starts));
        Assert.Equal(sprint.Id, starts.Single().SprintId);
        Assert.Equal("Active", sprint.Status);
    }
}
