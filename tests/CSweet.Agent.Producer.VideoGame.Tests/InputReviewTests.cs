using System.Text.Json;
using CrosswiredStudios.VideoGame.AgentKit;
using CSweet.Agent.SDK;
using CSweet.Agent.Testing;
using CSweet.WorkManagement.Contracts;
using Microsoft.Extensions.AI;
using TicketConversations;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed class InputReviewTests
{
    private sealed record Brief(string Key, string Title, string Description);
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;
    private static WorkItem[] Tickets(Guid sprint)
    {
        var story = Guid.NewGuid();
        var briefs = JsonSerializer.Deserialize<Brief[]>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "prism-break-dependencies.json")), Json)!;
        return briefs.Select((b, i) => new WorkItem(Guid.NewGuid(), Guid.NewGuid(), story, i is 1 or 2 ? null : sprint,
            "Task", b.Title, b.Description, i switch { 0 => "Completed", 3 => "Blocked", _ => "Ready" },
            "High", new[] { 3, 5, 8, 5, 2 }[i], i, 1, null) {
                Delivery = new(story, ["Original scope"], ["Verify the brief"]) { BaseBranch = "main" },
                Identifier = $"GAME-{i + 11}", PlanningRevision = 3, Planning = new(["Original scope"], ["Verify the brief"]),
                ProposalProvenance = new(story, new string('a', 64), b.Key) }).ToArray();
    }

    [Fact]
    public void Routing_preserves_parallel_work_capacity_and_plan_revisions()
    {
        var t = Tickets(Guid.NewGuid());
        var assessment = new SpecialistAgent.InputAssessment(true, "missing outputs", [[],[0],[0],[1,2],[3]]);
        var edges = SpecialistAgent.ReviewedEdges(t, assessment, []);
        Assert.Throws<AgentModelJsonException>(() => SpecialistAgent.ReviewedEdges(t, assessment with {
            RequiredInputs = [[],[3],[0],[1,2],[3]] }, []));
        Assert.Throws<AgentModelJsonException>(() => SpecialistAgent.ReviewedEdges(t, assessment with {
            RequiredInputs = [[],[7],[0],[1,2],[3]] }, []));
        Assert.Equal([t[1], t[2]], SpecialistAgent.SelectDependencyOrderedScope([t[1], t[2]], 13));
        Assert.Equal([t[1]], SpecialistAgent.SelectDependencyOrderedScope([t[1], t[2]], 10));
        t[1] = t[1] with { Status = "Completed" };
        Assert.Contains(t[3].Id, SpecialistAgent.InputHolds(t, edges).Items);
        t[2] = t[2] with { Status = "Completed" };
        Assert.Equal(t[4].Id, Assert.Single(SpecialistAgent.InputHolds(t, edges).Items));
        t[3] = t[3] with { PlanningRevision = 4 };
        Assert.NotNull(SpecialistAgent.InputHolds(t, edges).Problem);
    }

    [Fact, Trait("Category","AgentHarness")]
    public Task Clarification_resequences_only_unfinished_work_once_across_restart() => Replay(false);

    [Fact, Trait("Category","AgentHarness")]
    public Task Attention_discovers_the_retained_clarification_when_the_reply_event_was_missed() =>
        Replay(false, missedReply: true);

    [Fact, Trait("Category","AgentHarness")]
    public Task Newly_created_ready_bug_is_reused_without_proposal_provenance() => Replay(false, newBug: true);

    [Fact, Trait("Category","AgentHarness")]
    public Task Capacity_decision_keeps_the_original_sprint_and_refers_to_its_owner() => Replay(false, fixedCapacity: true);

    [Fact, Trait("Category","AgentHarness")]
    public Task Missing_prerequisite_requires_the_approved_package_before_refinement() => Replay(false, missing: true);

    [LiveFact, Trait("Category","LiveModel"), Trait("Category","AgentHarness")]
    public Task Live_absent_producers_require_approved_refinement() => Replay(true, missing: true);

    private sealed class LiveFactAttribute : FactAttribute
    {
        public LiveFactAttribute()
        {
            if (TestModelEndpoint.FromEnvironment("CSWEET_INPUT") == null) Skip = "Set CSWEET_INPUT_URL and CSWEET_INPUT_MODEL.";
        }
    }

    [LiveFact, Trait("Category","LiveModel"), Trait("Category","AgentHarness")]
    public Task Live_clarification_identifies_the_missing_scene_runner_and_readout() => Replay(true);

    private static async Task Replay(bool live, bool missedReply = false, bool newBug = false, bool fixedCapacity = false, bool missing = false)
    {
        var now = DateTimeOffset.UtcNow;
        var manager = Guid.NewGuid();
        var project = Guid.NewGuid();
        var team = Guid.NewGuid();
        var board = new WorkBoardSummary(Guid.NewGuid(), "Game", "", false, false, 1, [])
            { ManagerOrganizationUserId = manager, WorkstreamId = project, TeamId = team };
        var sprint = new WorkSprint(Guid.NewGuid(), board.Id, "Sprint", "", "Active", null,null,now,null,10,3,1,10,3,1) { Sequence = 1 };
        var tickets = Tickets(sprint.Id);
        if (newBug) tickets[1] = tickets[1] with { Kind = "Bug", ProposalProvenance = null };
        var blocked = tickets[3];
        var author = Guid.NewGuid();
        var technical = Guid.NewGuid();
        var question = new WorkItemComment(Guid.NewGuid(), blocked.Id, "AgentInstallation", author, "Worker",
            "@Planner: [task-revision-request:v1]\nThe scene and shared runner are absent in my workspace. My sprint contains only the toolchain, readout and instructions.", 1, now, null)
            { Kind = "discussion.request" };
        var reply = new WorkItemComment(Guid.NewGuid(), blocked.Id, "AgentInstallation", technical, "Planner",
            "[task-revision:v1:clarify]\nDo the scene and runner already exist outside this sprint? If so land them first and resume unchanged.", 1, now, null)
            { Kind = "discussion.reply", CausationId = Discussion.Correlation(question.Id,1) };
        if (missing) reply = reply with { Body = "[task-revision:v1:clarify]\nThe approved brief requires the scene and shared runner. I verified that no current ticket supplies either one. Both must land before the readout. Preserve its acceptance criteria." };
        var wait = new Discussion.ResponseWait(board.Id, blocked.Id, question.Id, 1, technical) { RequiresRevision = true };
        var id = Guid.NewGuid();
        var stage = new WorkStageExecutionResponse(id, "specialist-execution", "AgentExecution", 0, "Blocked",
            "AgentInstallation", null, author, null, 1, "blocked", "Waiting", null, null, now) {
            AssignmentRevision = 1, MaximumAttempts = 3, LatestOutcome = new(id,Guid.NewGuid(),"Blocked","blocked","Waiting",
                JsonSerializer.SerializeToElement(wait,Json),[],[Discussion.Waiting]) };
        var stopped = new WorkItemExecutionResponse(Guid.NewGuid(),blocked.Id,"GAME-14",stage.StageKey,0,"Blocked","Waiting",[stage],now);
        var deferred = stopped with { Id = Guid.NewGuid(), WorkItemId = tickets[4].Id, Status = "Pending",
            Stages = [stage with { Id = Guid.NewGuid(), Status = "Backoff", LastOutcomeCode = "awaiting-work-input", LatestOutcome = null }] };
        var done = stopped with { Id = Guid.NewGuid(), WorkItemId = tickets[0].Id, Status = "Completed", Stages = [] };
        var run = new WorkSprintExecutionResponse(Guid.NewGuid(), board.Id,sprint.Id,Guid.NewGuid(),manager,"Active",1,now,now,null,[done,stopped,deferred]);
        Assert.Null(SpecialistAgent.Clarification(board.Id, stopped, stage, [question, reply with { AuthorSubjectId = author }]));
        Assert.Null(SpecialistAgent.Clarification(board.Id, stopped, stage, [question with { Revision = 2 }, reply]));
        Assert.False(SpecialistAgent.SafeBoundary(run with { Items = [stopped, deferred with { Status = "Running" }] }, blocked.Id, id));
        Assert.False(SpecialistAgent.SafeBoundary(run with { Items = [stopped,
            deferred with { Stages = [deferred.Stages[0] with { Status = "WaitingForApproval" }] }] }, blocked.Id, id));
        Assert.False(SpecialistAgent.SafeBoundary(run with { Items = [stopped with { Stages = [stage with { AttemptCount = 3 }] }] }, blocked.Id, id));
        var cards = new List<PersonalTodoItem>();
        var states = new Dictionary<string,AgentOperatingStateResponse>();
        var portfolio = ProjectStateKeys.Portfolio("producer");
        states[portfolio] = new(Guid.NewGuid(), portfolio,"test",1,"Active",new Dictionary<string,string>(), [], "", [], Guid.Empty,
            JsonSerializer.SerializeToElement(new ProducerOperatingState { PlanningCycles = new Dictionary<Guid,ProducerPlanningCycleState> {
                [project] = new(project,board.Id,team,"plan",null,null,null,null,null,"accepted",now) } },Json),1,now,now);
        var prepKey = $"producer-sprint-preparation:{sprint.Id:N}";
        states[prepKey] = states[portfolio] with { StateKey = prepKey, Payload = JsonSerializer.SerializeToElement(
            new SpecialistAgent.SprintPreparation("previous", "planned") { CapacityDecisionId = fixedCapacity ? Guid.NewGuid() : null }, Json) };
        int cancellations = 0, calls = 0;
        var replans = new List<ReplanWorkSprintRequest>();
        var returned = new List<Guid>();
        PersonalTodoItem? claim = null;
        string? error = null;
        var runtime = new AgentTestRuntime()
            .RegisterCapability<ClaimPersonalTodoItemRequest,PersonalTodoClaim>(PersonalTodoCapabilities.Claim,(_,_)=>{
                var result = claim; claim = null; return Task.FromResult(new PersonalTodoClaim(result)); })
            .RegisterCapability<CompletePersonalTodoItemRequest,PersonalTodoItem>(PersonalTodoCapabilities.Complete,
                (_,_)=> Task.FromResult(cards[0] = cards[0] with { Status = "Completed" }))
            .RegisterCapability<BlockPersonalTodoItemRequest,PersonalTodoItem>(PersonalTodoCapabilities.Block,
                (r,_)=> { error = r.Reason; return Task.FromResult(cards[0]); })
            .RegisterCapability<DeferPersonalTodoItemRequest,PersonalTodoItem>(PersonalTodoCapabilities.Defer,
                (r,_)=> { error = r.Reason; return Task.FromResult(cards[0]); })
            .RegisterCapability<JsonElement,PersonalTodoDirectory>(PersonalTodoCapabilities.Read,(_,_)=>Task.FromResult(
                new PersonalTodoDirectory([new(Guid.NewGuid(), manager, "Manager", null, null, 1, cards)], manager)))
            .RegisterCapability<AddPersonalTodoItemRequest,PersonalTodoItem>(PersonalTodoCapabilities.Add,(r,_)=>{
                cards.Add(JsonSerializer.Deserialize<PersonalTodoItem>("{}")! with { Id = Guid.NewGuid(), BoardId = board.Id,
                    Title = r.Title, OwnerOrganizationUserId = manager, Status = "Ready", Revision = 1, CorrelationId = r.CorrelationId, WorkContext = r.WorkContext });
                return Task.FromResult(cards.Last()); })
            .RegisterCapability<AgentOperatingStateReadRequest,AgentOperatingStateReadResponse>(PlatformCapabilities.AgentOperatingStateRead,
                (r,_)=>Task.FromResult(new AgentOperatingStateReadResponse(states.GetValueOrDefault(r.StateKey))))
            .RegisterCapability<AgentOperatingStateWriteRequest,AgentOperatingStateResponse>(PlatformCapabilities.AgentOperatingStateWrite,
                (r,_)=>Task.FromResult(states[r.StateKey]=new(Guid.NewGuid(),r.StateKey,r.SchemaId,r.SchemaVersion,r.Status,r.SourceRevisions,
                    r.ConditionCodes,r.DecisionFingerprint,r.OpenCommitmentCorrelations,r.AttentionReviewId,r.Payload,
                    (states.GetValueOrDefault(r.StateKey)?.Revision??0)+1,now,now)))
            .RegisterCapability<ReadManagementIncidents,ManagementIncidentPage>(ProjectHealthCapabilities.Incidents,(_,_)=>Task.FromResult(new ManagementIncidentPage([],null)))
            .RegisterCapability<WorkBoardListRequest,IReadOnlyList<WorkBoardSummary>>(WorkBoardCapabilities.Read,(_,_)=>Task.FromResult<IReadOnlyList<WorkBoardSummary>>([board]))
            .RegisterCapability<WorkBoardReference,IReadOnlyList<WorkSprint>>(WorkSprintCapabilities.Read,(_,_)=>Task.FromResult<IReadOnlyList<WorkSprint>>([sprint]))
            .RegisterCapability<WorkBoardReference,WorkBoardDetail>(WorkItemCapabilities.Read,(_,_)=>Task.FromResult(new WorkBoardDetail(board, [], missing ? [tickets[0], tickets[3], tickets[4]] : tickets)))
            .RegisterCapability<ReadWorkItemCommentsRequest,WorkItemCommentPage>(WorkItemCapabilities.ReadComments,(_,_)=>Task.FromResult(new WorkItemCommentPage([question,reply],1,100,false,1)))
            .RegisterCapability<ReadWorkOrchestrationRequest,WorkSprintExecutionResponse>(WorkOrchestrationCapabilities.Read,(_,_)=>Task.FromResult(run))
            .RegisterCapability<ReplanWorkSprintRequest,WorkSprintExecutionResponse>(WorkManagementCapabilityNames.OrchestrationReplanV1,(r,_)=>{
                Assert.Equal("Pending", states[$"producer-input-schedule:{board.Id:N}"].Status);
                replans.Add(r);
                Assert.Equal(sprint.Id, r.SprintId);
                Assert.Equal(stage.LatestOutcome!.AttemptId, r.ExpectedAttemptId);
                Assert.Equal(23m, r.RevisedCapacityPoints);
                Assert.Equal($"producer-capacity:{sprint.Id:N}:planned", r.PreviousCapacityKey);
                Assert.Contains(r.Inputs, e => e.ConsumerId == blocked.Id && e.SourceId == tickets[1].Id);
                Assert.Contains(r.Inputs, e => e.ConsumerId == blocked.Id && e.SourceId == tickets[2].Id);
                Assert.Contains(r.Inputs, e => e.ConsumerId == tickets[4].Id && e.SourceId == blocked.Id);
                var added = tickets.Where(t=>t.SprintId == null).Select(t => stopped with { Id = Guid.NewGuid(),
                    WorkItemId = t.Id, Status = "Pending", Stages = [] }).ToList();
                return Task.FromResult(run = run with { Items = [..run.Items, ..added], Revision = run.Revision + 1 }); })
            .RegisterCapability<ControlWorkSprintExecutionRequest,WorkSprintExecutionResponse>(WorkOrchestrationCapabilities.Cancel,(r,_)=>{
                Assert.Equal("Pending", states[$"producer-input-schedule:{board.Id:N}"].Status);
                Assert.Equal(sprint.Id, r.SprintId);
                cancellations++;
                sprint = sprint with { Status = "Cancelled" };
                return Task.FromResult(run = run with { Status = "Cancelled" }); })
            .RegisterCapability<SetWorkItemSprintRequest,WorkItem>(WorkSprintCapabilities.ManageScope,(r,_)=>{
                Assert.Null(r.SprintId);
                var i = Array.FindIndex(tickets,t => t.Id == r.ItemId);
                returned.Add(r.ItemId);
                return Task.FromResult(tickets[i] = tickets[i] with { SprintId = null }); })
            .RegisterCapability<JsonElement,JsonElement>(PlatformCapabilities.LlmChatStream,async (r,ct)=>{
                calls++;
                var user = r.GetProperty("messages").EnumerateArray().First(m => m.GetProperty("role").GetString() == "user");
                using var prompt = JsonDocument.Parse(user.GetProperty("text").GetString()!);
                var order = prompt.RootElement.GetProperty("catalog").EnumerateArray()
                    .Select(t => t.GetProperty("Identifier").GetString()).ToList();
                int Index(int id) => order.IndexOf($"GAME-{id}");
                int[] Row(string? id) => id switch {
                    "GAME-12" or "GAME-13" => [Index(11)], "GAME-14" => [Index(12), Index(13)], "GAME-15" => [Index(14)], _ => [] };
                var text = missing
                    ? """{"existingPlanSufficient":false,"missingApprovedWork":true,"reason":"The scene and runner have no producers.","requiredInputs":[]}"""
                    : JsonSerializer.Serialize(new { existingPlanSufficient = true, missingApprovedWork = false,
                        reason = "Both exist in the backlog", requiredInputs = order.Select(Row) });
                if (live)
                {
                    using var client = TestModelEndpoint.FromEnvironment("CSWEET_INPUT")!.CreateChatClient();
                    var messages = r.GetProperty("messages").EnumerateArray().Select(m =>
                        new ChatMessage(new ChatRole(m.GetProperty("role").GetString()!),m.GetProperty("text").GetString())).ToList();
                    text = (await client.GetResponseAsync(messages,new ChatOptions { ResponseFormat = ChatResponseFormat.Json,
                        Instructions = r.TryGetProperty("instructions",out var instructions) ? instructions.GetString() : null,
                        MaxOutputTokens = 8192 },ct)).Text;
                }
                return JsonSerializer.SerializeToElement(new { role = "assistant", text });
            });
        var identity = new AgentIdentity(manager.ToString(),"Manager",null,"game-producer",null,[],null,null,null);
        var installation = Guid.NewGuid();
        async Task<AgentTestHost> Restart()
        {
            var host = new AgentTestHost(new SpecialistAgent(), runtime, identity, installationId: installation.ToString());
            var settings = new Dictionary<string,JsonElement> { ["llmProviderId"] = JsonSerializer.SerializeToElement(installation),
                ["llmModel"] = JsonSerializer.SerializeToElement("fixture") };
            var configured = await host.ApplyConfigurationAsync(new(installation,"1",settings,[..settings.Keys],1,new string('a',64)));
            Assert.True(configured.Succeeded,configured.Error);
            return host;
        }
        var hint = new Discussion.Hint(board.Id, blocked.Id, reply.Id, 1, false);
        var eventId = Guid.NewGuid();
        for (int i = 0; i < 2; i++)
        {
            var host = await Restart();
            var result = missedReply
                ? await host.DeliverEventAsync(AgentAttentionEvents.ReviewDue,
                    new AgentAttentionReviewDueEvent(eventId, now, now.AddMinutes(5), "stage stopped")
                    { TriggerCategory = "work.stage-stopped", CorrelationId = stage.Id }, eventId)
                : await host.DeliverEventAsync(Discussion.Changed,hint,eventId);
            Assert.True(result.Succeeded,result.Error);
        }
        var first = Assert.Single(cards);
        var pickup = new PersonalTodoAvailableEvent(manager,board.Id,first.Id);
        var pickupId = Guid.NewGuid();
        for (int i = 0; i < 2; i++)
        {
            claim = first with { Status = "Running" };
            var result = await (await Restart()).DeliverEventAsync(PersonalTodoEvents.Available,pickup,pickupId);
            Assert.True(result.Succeeded,result.Error);
            if (missing || fixedCapacity)
            {
                Assert.True(error?.Contains(missing ? "approved package" : "existing capacity") == true, error);
                Assert.Equal("Active", run.Status);
                Assert.Empty(replans);
                Assert.Empty(returned);
                Assert.Equal(0, cancellations);
                return;
            }
            Assert.True(error == null, error);
        }
        Assert.Equal(0,cancellations);
        Assert.Single(replans);
        Assert.Equal("Active",run.Status);
        Assert.InRange(calls,1,live ? 2 : 1);
        Assert.Empty(returned);
        Assert.Equal(sprint.Id,tickets[0].SprintId);
        Assert.Equal("Completed",cards[0].Status);
        Assert.Single(cards);
        var schedule = states[$"producer-input-schedule:{board.Id:N}"];
        Assert.Equal("Applied",schedule.Status);
        var edges = schedule.Payload.GetProperty("edges").Deserialize<SpecialistAgent.InputEdge[]>(Json)!;
        Assert.Contains(edges,e => e.Consumer == blocked.Id && e.Source == tickets[1].Id);
        Assert.Contains(edges,e => e.Consumer == blocked.Id && e.Source == tickets[2].Id);
        Assert.Contains(edges,e => e.Consumer == tickets[4].Id && e.Source == blocked.Id);
    }
}
