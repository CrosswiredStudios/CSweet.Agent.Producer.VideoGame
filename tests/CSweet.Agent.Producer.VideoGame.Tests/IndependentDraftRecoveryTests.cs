using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.Agent.Testing;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed class IndependentDraftRecoveryTests
{
    [Theory, Trait("Category", "AgentHarness")]
    [InlineData("La entrega necesita una corrección local.")]
    [InlineData("別の書式で再作成できます。")]
    public async Task External_author_requests_one_retry_despite_redelivery_and_rewording(string summary)
    {
        var now = DateTimeOffset.UtcNow;
        var manager = Guid.NewGuid();
        var board = new WorkBoardSummary(Guid.NewGuid(), "Game", "", false, false, 1, []) { ManagerOrganizationUserId = manager };
        var sprint = new WorkSprint(Guid.NewGuid(), board.Id, "Sprint", "", "Active", null,null,now,null,null,2,1,2,1,1);
        var id = Guid.NewGuid();
        // A third party implements the JSON contract without referencing the producer's classes.
        var external = JsonSerializer.SerializeToElement(new {
            stageExecutionId = id, attemptId = Guid.NewGuid(), disposition = "Blocked", outcomeCode = "blocked",
            summary, diagnostics = new[] { "draft-correction-required:v1" }, output = new {}, evidence = Array.Empty<object>()
        });
        var outcome = external.Deserialize<WorkExecutionOutcomeV1>(JsonSerializerOptions.Web)!;
        var stage = new WorkStageExecutionResponse(id, "specialist-execution", "AgentExecution", 0, "Blocked",
            "AgentInstallation", Guid.NewGuid(), Guid.NewGuid(), null, 1, "blocked", summary, null, null, now)
            { AssignmentRevision = 7, MaximumAttempts = 3, LatestOutcome = outcome };
        var stopped = new WorkItemExecutionResponse(Guid.NewGuid(), Guid.NewGuid(), "EXT-9", stage.StageKey,
            0, "Blocked", summary, [stage], now);
        var run = new WorkSprintExecutionResponse(Guid.NewGuid(), board.Id, sprint.Id, Guid.NewGuid(), manager,
            "Active", 1, now, now, null, [stopped]);
        var accepted = new List<RetryWorkStageExecutionRequest>();
        var runtime = new AgentTestRuntime()
            .RegisterCapability<ClaimPersonalTodoItemRequest,PersonalTodoClaim>(PersonalTodoCapabilities.Claim,(_,_)=>Task.FromResult(new PersonalTodoClaim(null)))
            .RegisterCapability<JsonElement,PersonalTodoDirectory>(PersonalTodoCapabilities.Read,(_,_)=>Task.FromResult(new PersonalTodoDirectory([],Guid.NewGuid())))
            .RegisterCapability<ReadManagementIncidents,ManagementIncidentPage>(ProjectHealthCapabilities.Incidents,(_,_)=>Task.FromResult(new ManagementIncidentPage([],null)))
            .RegisterCapability<WorkBoardListRequest,IReadOnlyList<WorkBoardSummary>>(WorkBoardCapabilities.Read,(_,_)=>Task.FromResult<IReadOnlyList<WorkBoardSummary>>([board]))
            .RegisterCapability<WorkBoardReference,IReadOnlyList<WorkSprint>>(WorkSprintCapabilities.Read,(_,_)=>Task.FromResult<IReadOnlyList<WorkSprint>>([sprint]))
            .RegisterCapability<ReadWorkOrchestrationRequest,WorkSprintExecutionResponse>(WorkOrchestrationCapabilities.Read,(_,_)=>Task.FromResult(run))
            .RegisterCapability<RetryWorkStageExecutionRequest,WorkStageExecutionResponse>(WorkOrchestrationCapabilities.Retry,(request,_)=>{
                accepted.Add(request);
                var resumed = stage with { Status = "Pending" };
                run = run with { Items = [stopped with { Status = "Pending", Stages = [resumed] }] };
                return Task.FromResult(resumed);
            });
        var wake = new AgentAttentionReviewDueEvent(Guid.NewGuid(),now,now.AddMinutes(5),"stage stopped")
            { TriggerCategory = "work.stage-stopped", CorrelationId = id };
        for(var i=0;i<2;i++)
        {
            var host = new AgentTestHost(new SpecialistAgent(),runtime,new AgentIdentity(manager.ToString(),"Gabriel",null,"game-producer",null,[],null,null,null));
            var result = await host.DeliverEventAsync(AgentAttentionEvents.ReviewDue,wake,wake.ReviewId);
            Assert.True(result.Succeeded,result.Error);
        }
        var retry = Assert.Single(accepted);
        Assert.Equal(id, retry.StageExecutionId);
        Assert.Equal(7, retry.ExpectedAssignmentRevision);
        var rephrased = stage with { AttemptCount = 2, LatestOutcome = outcome with { Summary = "Changed words." } };
        Assert.Equal(retry.IdempotencyKey, SpecialistAgent.CorrectableDeliveryRetry(board.Id, run.Id, rephrased)!.IdempotencyKey);
        Assert.Null(SpecialistAgent.CorrectableDeliveryRetry(board.Id, run.Id, stage with { AttemptCount = 3 }));
        Assert.NotNull(SpecialistAgent.UnhandledBlockerEscalation(board.Id,run.Id,
            stopped with { Stages = [rephrased] },rephrased,now.AddHours(1)));
    }
}
