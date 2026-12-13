using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.Agent.Testing;
using CSweet.WorkManagement.Contracts;
using CrosswiredStudios.VideoGame.AgentKit;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed class CorrectiveSprintRecoveryTests
{
    [Theory, Trait("Category", "AgentHarness")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Assigned_correction_survives_restart_and_replay_without_duplicate_preparation(bool retainedDraft)
    {
        var now = DateTimeOffset.UtcNow;
        var manager = Guid.NewGuid();
        var project = Guid.NewGuid();
        var team = Guid.NewGuid();
        var board = new WorkBoardSummary(Guid.NewGuid(), "Board", "", false, false, 1, [])
            { ManagerOrganizationUserId = manager, TeamId = team, WorkstreamId = project };
        var sprint = new WorkSprint(Guid.NewGuid(), board.Id, "Sprint", "", "AwaitingAcceptance", null, null,
            now, null, null, 4, 4, 4, 4, 1) { Sequence = 1 };
        var plan = new WorkDeliveryPlanResponse(Guid.NewGuid(), project, "Repair", manager, "Active", 1, 1,
            [], [], [], [], now, now);
        var task = new WorkItem(Guid.NewGuid(), Guid.NewGuid(), null, null, "Task", "Repair", "", "Ready", "High", 1, 1, 1, null)
        {
            ExecutionMode = WorkItemExecutionModes.Executable,
            Delivery = new(Guid.NewGuid(), ["Repair"], ["Check"]) { DeliveryPlanId = plan.Id }
        };
        var second = task with { Id = Guid.NewGuid() };
        var detail = new WorkBoardDetail(board, [], [task, second]);
        var correction = new WorkDeliveryCorrection(Guid.NewGuid(), Guid.NewGuid(), new string('a', 64), board.Id,
            manager, "Assigned", 3, [Guid.NewGuid()], Guid.NewGuid(), plan.Id, [task.Id, second.Id]);
        var old = plan with { Id = Guid.NewGuid(), Status = "Paused", Corrections = [correction] };
        var activations = 0;
        if (retainedDraft)
        {
            plan = plan with { Status = "Draft" };
            old = old with { Corrections = [correction with { Status = "NeedsPlanning" }] };
        }
        var digest = new string('d', 64);
        var cycle = new ProducerPlanningCycleState(project, board.Id, team, "planning", null, null, null,
            null, null, digest, now);
        var state = new AgentOperatingStateResponse(Guid.NewGuid(), ProjectStateKeys.Portfolio("producer"), "portfolio", 1,
            "Active", new Dictionary<string,string>(), [], "binding", [], Guid.NewGuid(), JsonSerializer.SerializeToElement(
                new ProducerOperatingState { PlanningCycles = new Dictionary<Guid, ProducerPlanningCycleState> { [project] = cycle } }), 1, now, now);
        var todos = new List<PersonalTodoItem>();
        var writes = new List<AddPersonalTodoItemRequest>();
        var runtime = new AgentTestRuntime()
            .RegisterCapability<CoordinateWorkDeliveryCorrectionRequest, WorkDeliveryPlanResponse>(WorkDeliveryCapabilities.Correct,
                (request, _) => {
                    Assert.Equal(plan.Id, request.FollowUpPlanId);
                    Assert.Equal(correction.RemediationTaskIds, request.RemediationTaskIds);
                    return Task.FromResult(old = old with { Corrections = [correction] });
                })
            .RegisterCapability<ControlWorkDeliveryPlanRequest, WorkDeliveryPlanResponse>(WorkDeliveryCapabilities.Control,
                (request, _) => {
                    Assert.Equal("Assigned", Assert.Single(old.Corrections).Status);
                    Assert.Equal(plan.Id, request.PlanId);
                    Assert.Equal("activate", request.Action);
                    activations++;
                    return Task.FromResult(plan = plan with { Status = "Active" });
                })
            .RegisterCapability<ReadWorkItemCommentsRequest, WorkItemCommentPage>(WorkItemCapabilities.ReadComments,
                (_, _) => Task.FromResult(new WorkItemCommentPage([], 1, 20, false, 1)))
            .RegisterCapability<ReadPortfolioRequest, PortfolioResponse>(PlatformCapabilities.PortfolioRead, (_, _) =>
                Task.FromResult(JsonSerializer.Deserialize<PortfolioResponse>("{}")! with { Workstreams = [] }))
            .RegisterCapability<AgentOperatingStateReadRequest, AgentOperatingStateReadResponse>(PlatformCapabilities.AgentOperatingStateRead,
                (r, _) => Task.FromResult(new AgentOperatingStateReadResponse(r.StateKey == state.StateKey ? state : null)))
            .RegisterCapability<ReadWorkDeliveryPlansRequest, IReadOnlyList<WorkDeliveryPlanResponse>>(WorkDeliveryCapabilities.Read,
                (_, _) => Task.FromResult<IReadOnlyList<WorkDeliveryPlanResponse>>([old, plan]))
            .RegisterCapability<WorkBoardReference, WorkBoardDetail>(WorkItemCapabilities.Read, (_, _) => Task.FromResult(detail))
            .RegisterCapability<WorkBoardReference, IReadOnlyList<WorkSprint>>(WorkSprintCapabilities.Read,
                (_, _) => Task.FromResult<IReadOnlyList<WorkSprint>>([sprint]))
            .RegisterCapability<WorkBoardListRequest, IReadOnlyList<WorkBoardSummary>>(WorkBoardCapabilities.Read,
                (_, _) => Task.FromResult<IReadOnlyList<WorkBoardSummary>>([]))
            .RegisterCapability<ReadManagementIncidents, ManagementIncidentPage>(ProjectHealthCapabilities.Incidents,
                (_, _) => Task.FromResult(new ManagementIncidentPage([], null)))
            .RegisterCapability<ClaimPersonalTodoItemRequest, PersonalTodoClaim>(PersonalTodoCapabilities.Claim,
                (_, _) => Task.FromResult(new PersonalTodoClaim(null)))
            .RegisterCapability<JsonElement, PersonalTodoDirectory>(PersonalTodoCapabilities.Read, (_, _) =>
                Task.FromResult(new PersonalTodoDirectory([new(Guid.NewGuid(), manager, "Manager", null, null, 1, todos)], manager)))
            .RegisterCapability<AddPersonalTodoItemRequest, PersonalTodoItem>(PersonalTodoCapabilities.Add, (request, _) =>
            {
                Assert.InRange(request.CorrelationId!.Length, 1, 160);
                Assert.InRange(request.IdempotencyKey.Length, 1, 160);
                writes.Add(request);
                var saved = JsonSerializer.Deserialize<PersonalTodoItem>("{}")! with {
                    Id = Guid.NewGuid(), Status = "Ready", CorrelationId = request.CorrelationId, WorkContext = request.WorkContext };
                todos.Add(saved);
                return Task.FromResult(saved);
            });
        var identity = new AgentIdentity(manager.ToString(), "Manager", null, "game-producer", null, [], null, null, null)
            { AssignedProject = new(project, "Project", null, board.Id, "Producer", 1, now) };
        var wake = new AgentAttentionReviewDueEvent(Guid.NewGuid(), now, now.AddMinutes(5), "delivery.changed");
        for (int i = 0; i < 2; i++)
        {
            var host = new AgentTestHost(new SpecialistAgent(), runtime, identity);
            var result = await host.DeliverEventAsync(AgentAttentionEvents.ReviewDue, wake, wake.ReviewId);
            Assert.True(result.Succeeded, result.Error);
        }
        var write = Assert.Single(writes);
        Assert.Equal(173, (SpecialistAgent.SprintEstimationCorrelation(board.Id, digest, 2) + ":correction:" + correction.Id.ToString("N")).Length);
        Assert.Equal(retainedDraft ? 1 : 0, activations);
        Assert.Equal(SpecialistAgent.CorrectionEstimationCorrelation(board.Id, digest, 1, correction.Id), write.CorrelationId);
        Assert.NotEqual(SpecialistAgent.CorrectionEstimationCorrelation(board.Id, digest, 2, Guid.NewGuid()), write.CorrelationId);
        Assert.Equal(digest, write.WorkContext!.SourceFingerprint);
        Assert.Contains(write.WorkContext.WorkItemId!.Value, correction.RemediationTaskIds!);
        Assert.Equal(write.CorrelationId, Assert.Single(todos).CorrelationId);
        var ordinary = task with { Id = Guid.NewGuid(), ProposalProvenance = new(Guid.NewGuid(), digest, "ordinary") };
        var pending = SpecialistAgent.PendingSprintCandidates([ordinary, task, second], [sprint], correction.RemediationTaskIds!.ToHashSet());
        Assert.Equal([task.Id, second.Id], pending.Select(t => t.Id));
        Assert.Equal([task.Id, second.Id], SpecialistAgent.PendingSprintCandidates(
            [task with { SprintId = sprint.Id }, second, ordinary], [sprint], correction.RemediationTaskIds!.ToHashSet()).Select(t => t.Id));
    }
}
