using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.Agent.Testing;
using CSweet.WorkManagement.Contracts;
using TicketConversations;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed class ScaffoldRecoveryTests
{
    [Fact, Trait("Category", "AgentHarness")]
    public async Task Prism_scaffold_qa_unblocks_the_original_contract_once_after_restart()
    {
        var now = DateTimeOffset.UtcNow;
        var manager = Guid.NewGuid();
        var board = new WorkBoardSummary(Guid.NewGuid(), "Game", "", false, false, 1, []) { ManagerOrganizationUserId = manager };
        var sprint = new WorkSprint(Guid.NewGuid(), board.Id, "Sprint", "", "Active", null,null,now,null,null,2,1,2,1,1);
        var story = Guid.NewGuid();
        var delivery = new WorkItemDeliverySpecification(Guid.NewGuid(), ["deliver"], ["test"]) {
            BaseBranch = $"csweet/story/{story:N}", DeliveryPlanId = Guid.NewGuid() };
        var module = new WorkItem(Guid.NewGuid(), Guid.NewGuid(), story, sprint.Id, "Task", "Declare contracts", "", "Blocked",
            "High", 1, 1, 1, null) { PlanningRevision = 3, Planning = new(["Context: relying on the scaffold ticket strict tsconfig."], ["test"]), Delivery = delivery };
        var scaffold = module with { Id = Guid.NewGuid(), Title = "Pin the scaffold and prove a clean restore",
            Planning = new(["Commit package-lock.json"], ["test"]), Status = "Completed" };
        var ready = scaffold with { Status = "Ready" };
        Assert.True(SpecialistAgent.WaitingForScaffold(module, [ready]));
        Assert.True(SpecialistAgent.WaitingForScaffold(module with { Planning = new(["Consumes the scaffold ticket committed lockfile"], ["test"]) }, [ready]));
        Assert.False(SpecialistAgent.WaitingForScaffold(module, [scaffold]));
        Assert.False(SpecialistAgent.WaitingForScaffold(module, [ready with { ParentItemId = Guid.NewGuid() }]));
        var detail = new WorkBoardDetail(board, [], [module, scaffold]);
        var branch = $"csweet/task/{scaffold.Id:N}/r1";
        var author = Guid.NewGuid(); var victor = Guid.NewGuid();
        var question = new WorkItemComment(Guid.NewGuid(), module.Id, "AgentInstallation", author, "Adrian",
            $"@Victor: [task-revision-request:v1]\nTask revision requested (planning revision 3). Missing {branch}", 1, now, null)
            { Kind = "discussion.request" };
        var reply = new WorkItemComment(Guid.NewGuid(), module.Id, "AgentInstallation", victor, "Victor",
            $"[task-revision:v1:replace]\nIntegrate {branch}, then resume with unchanged criteria and unchanged deliverables.", 1, now, null)
            { Kind = "discussion.reply", CausationId = Discussion.Correlation(question.Id,1) };
        var wait = new Discussion.ResponseWait(board.Id, module.Id, question.Id, 1, victor) { RequiresRevision = true };
        var id = Guid.NewGuid();
        var stage = new WorkStageExecutionResponse(id, "specialist-execution", "AgentExecution", 0, "Blocked",
            "AgentInstallation", null, author, null, 1, "blocked", "Waiting", null, null, now) {
            AssignmentRevision = 1, MaximumAttempts = 3, LatestOutcome = new(id,Guid.NewGuid(),"Blocked","blocked","Waiting",
                JsonSerializer.SerializeToElement(wait,JsonSerializerOptions.Web),[],[Discussion.Waiting]) };
        var stopped = new WorkItemExecutionResponse(Guid.NewGuid(),module.Id,"GAME-15",stage.StageKey,0,"Blocked","Waiting",[stage],now);
        var code = stage with { Id = Guid.NewGuid(), Status = "Completed", LastOutcomeCode = "code-published", LatestOutcome = null };
        var qaId = Guid.NewGuid(); var sha = new string('a',40);
        var qa = code with { Id = qaId, StageKey = "quality", AgentInstallationId = Guid.NewGuid(), UpdatedAt = now.AddMinutes(1),
            LastOutcomeCode = "passed", LatestOutcome = new(qaId,Guid.NewGuid(),"Completed","passed","Passed",
                JsonSerializer.SerializeToElement(new {}),[new("commit","Tested source",sha)],[]) };
        var source = new WorkItemExecutionResponse(Guid.NewGuid(),scaffold.Id,"GAME-14","done",0,"Completed",null,
            [code,code with { Id=Guid.NewGuid(),StageKey="task-integration",LastOutcomeCode="merged" },qa],qa.UpdatedAt);
        var run = new WorkSprintExecutionResponse(Guid.NewGuid(), board.Id,sprint.Id,Guid.NewGuid(),manager,"Active",1,now,now,null,[source,stopped]);
        Assert.Null(SpecialistAgent.IntegratedScaffoldRetry(detail,run with { Items=[stopped] },stopped,stage,[question,reply]));
        Assert.Null(SpecialistAgent.IntegratedScaffoldRetry(detail,run,stopped,stage,[question,reply with { Body="[task-revision:v1:replace]\nChange scope" }]));
        var accepted = new List<RetryWorkStageExecutionRequest>();
        var runtime = new AgentTestRuntime()
            .RegisterCapability<ClaimPersonalTodoItemRequest,PersonalTodoClaim>(PersonalTodoCapabilities.Claim,(_,_)=>Task.FromResult(new PersonalTodoClaim(null)))
            .RegisterCapability<JsonElement,PersonalTodoDirectory>(PersonalTodoCapabilities.Read,(_,_)=>Task.FromResult(new PersonalTodoDirectory([],Guid.NewGuid())))
            .RegisterCapability<ReadManagementIncidents,ManagementIncidentPage>(ProjectHealthCapabilities.Incidents,(_,_)=>Task.FromResult(new ManagementIncidentPage([],null)))
            .RegisterCapability<WorkBoardListRequest,IReadOnlyList<WorkBoardSummary>>(WorkBoardCapabilities.Read,(_,_)=>Task.FromResult<IReadOnlyList<WorkBoardSummary>>([board]))
            .RegisterCapability<WorkBoardReference,IReadOnlyList<WorkSprint>>(WorkSprintCapabilities.Read,(_,_)=>Task.FromResult<IReadOnlyList<WorkSprint>>([sprint]))
            .RegisterCapability<WorkBoardReference,WorkBoardDetail>(WorkItemCapabilities.Read,(_,_)=>Task.FromResult(detail))
            .RegisterCapability<ReadWorkItemCommentsRequest,WorkItemCommentPage>(WorkItemCapabilities.ReadComments,(_,_)=>Task.FromResult(new WorkItemCommentPage([question,reply],1,100,false,1)))
            .RegisterCapability<ReadWorkOrchestrationRequest,WorkSprintExecutionResponse>(WorkOrchestrationCapabilities.Read,(_,_)=>Task.FromResult(run))
            .RegisterCapability<RetryWorkStageExecutionRequest,WorkStageExecutionResponse>(WorkOrchestrationCapabilities.Retry,(request,_)=>{
                accepted.Add(request);
                var resumed = stage with { Status = "Pending" };
                run = run with { Items = [source, stopped with { Status = "Pending", Stages = [resumed] }] };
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
        Assert.Equal(id,retry.StageExecutionId);
        Assert.Equal(1,retry.ExpectedAssignmentRevision);
        Assert.Contains(sha,retry.Reason);
    }
}
