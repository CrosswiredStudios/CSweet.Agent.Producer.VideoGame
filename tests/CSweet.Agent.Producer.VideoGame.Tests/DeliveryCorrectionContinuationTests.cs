using System.Text.Json;
using CSweet.Agent.SDK;
using CrosswiredStudios.VideoGame.AgentKit;
using CSweet.Agent.Testing;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed class DeliveryCorrectionContinuationTests
{
    [Fact, Trait("Category", "AgentHarness")]
    public async Task Returned_refinement_queues_one_review_after_restart_and_preserves_failed_and_completed_work()
    {
        var manager = Guid.NewGuid();
        var project = Guid.NewGuid();
        var board = Guid.NewGuid();
        var repository = Guid.NewGuid();
        var story = Guid.NewGuid();
        var planId = Guid.NewGuid();
        var findingId = Guid.NewGuid();
        var execution = Guid.NewGuid();
        var scopeText = "Implement the placeholder scene and sample mapping";
        var summary = "The explosive sample selects the tough brick colour.";
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var planning = new WorkItemPlanningSpecification([scopeText], ["Sample mapping matches documented colours"]);
        var source = JsonSerializer.Deserialize<WorkItem>("{}", json)! with {
            Id = Guid.NewGuid(), Title = "Scene implementation", Kind = "Task", TypeKey = "code-task", Status = "Completed",
            Revision = 1, PlanningRevision = 1, ParentItemId = story, Planning = planning,
            Delivery = new(repository, planning.Requirements, planning.AcceptanceCriteria) { DeliveryKind = "Code", DeliveryPlanId = planId },
            StageAssignments = [new("development", "Human", Guid.NewGuid())]
        };
        var dependency = source with { Id = Guid.NewGuid(), Title = "Dependency pin", Planning = new(["Pin Phaser only; scene code is out of scope."], ["Lockfile matches exact pin"]) };
        var correction = new WorkDeliveryCorrection(Guid.NewGuid(), execution, new string('a', 64), board, manager, "NeedsPlanning", 2, [findingId]);
        var prepare = new WorkDeliveryTicketStep("prepare", "completion", new("prepare", "Human", manager));
        var plan = new WorkDeliveryPlanResponse(planId, project, "Increment", manager, "Active", 1, 1, [],
            [new(repository, "Story", story, "story", "release")],
            [new("Story", story, board, 1, [source.Id, dependency.Id], planning, [prepare.Assignment]) {
                TicketWorkflow = new(Guid.NewGuid(), [prepare]) { Scope = "Story", ScopeItemId = story }
            }, new("Release", null, board, 1, [], planning, [])],
            [new(execution, "Release", null, board, "Blocked", "quality", 1,
                new(new string('a', 64), 1, [new(repository, "release", "integration", "a", "b", "c")], []), summary, [], [])],
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow) {
            Corrections = [correction], Findings = [new(findingId, execution, correction.CandidateDigest, summary, "Open", [], null)]
        };
        var now=DateTimeOffset.UtcNow;
        var team=Guid.NewGuid();
        var sessionId=Guid.NewGuid();
        var package=Guid.NewGuid();
        var owner=new AgentCoordinationParticipant(manager,Guid.NewGuid(),"Manager","Manager");
        var other=new AgentCoordinationParticipant(Guid.NewGuid(),Guid.NewGuid(),"Contributor","Planner");
        var handoff=new ProducerAcceptedHandoff(project,Guid.NewGuid(),Guid.NewGuid(),"accepted","digest",Guid.NewGuid(),package,1,now);
        var state=new ProducerOperatingState {
            AcceptedHandoffs=new Dictionary<Guid,ProducerAcceptedHandoff> { [project]=handoff },
            PlanningCycles=new Dictionary<Guid,ProducerPlanningCycleState> {
                [project]=new(project,board,team,"scope",package,null,null,null,null,"retained",now) }
        };
        var key=SpecialistAgent.RefinementIntentKey(project,handoff.RevisionDigest,$"correction:{correction.Id:N}:{correction.CandidateDigest}");
        var intent=new { sessionId,key,request=new WorkRefinementRequest(project,board,"Review",new(Guid.NewGuid(),Guid.NewGuid(),"accepted"),[],[],[]) };
        var failed=JsonSerializer.Deserialize<PersonalTodoItem>("{}", json)! with {
            Id=Guid.NewGuid(), OwnerOrganizationUserId=manager, BoardId=Guid.NewGuid(),
            Status=PersonalTodoStatuses.Blocked, CorrelationId=$"producer-corrective-planning:{correction.Id:N}",
            WorkContext=new(WorkstreamId:project,TeamId:team,BoardId:board,SourceFingerprint:correction.Id.ToString("D")),
            BlockReason="Repeated issue: agent-failure:v1;exceptionType=AgentModelJsonException"
        };
        var cards=new List<PersonalTodoItem> {failed};
        var session=new AgentCoordinationSession(sessionId,Guid.NewGuid(),Guid.Empty,Guid.Empty,Guid.Empty,owner,other,
            "Review","Review",[],"Completed",3,2,null,true,"Returned",now,now,[
                new(Guid.NewGuid(),1,other.OrganizationUserId,"Completed","Review proposal",now,
                    new(ScopedWorkRefinement.AnswerType,"1.0",key,1,true,JsonSerializer.SerializeToElement(new {}),"proposal"))])
                    { BoardSource=new(board) };
        var runtime=new AgentTestRuntime()
            .RegisterCapability<WorkBoardReference,WorkBoardDetail>(WorkItemCapabilities.Read,(_,_)=>Task.FromResult(
                new WorkBoardDetail(new(board,"Project","",false,false,1,[]) {
                    WorkstreamId=project, TeamId=team, ManagerOrganizationUserId=manager },[],[])))
            .RegisterCapability<AgentOperatingStateReadRequest,AgentOperatingStateReadResponse>(PlatformCapabilities.AgentOperatingStateRead,(r,_)=>{
                object? value = r.StateKey == key ? intent : r.StateKey == ProjectStateKeys.Portfolio("producer") ? state : null;
                return Task.FromResult(new AgentOperatingStateReadResponse(value == null ? null :
                    new(Guid.NewGuid(),r.StateKey,"test",1,"Active",new Dictionary<string,string>(),[],"",[],Guid.Empty,
                        JsonSerializer.SerializeToElement(value,json),1,now,now)));
            })
            .RegisterCapability<ReadAgentCoordinationRequest,AgentCoordinationSession>(CommunicationCapabilities.CoordinationRead,
                (r,_)=>{Assert.Equal(sessionId,r.SessionId); return Task.FromResult(session);})
            .RegisterCapability<ReadWorkDeliveryPlansRequest,IReadOnlyList<WorkDeliveryPlanResponse>>(WorkDeliveryCapabilities.Read,
                (_,_)=>Task.FromResult<IReadOnlyList<WorkDeliveryPlanResponse>>([plan]))
            .RegisterCapability<ReadPortfolioRequest,PortfolioResponse>(PlatformCapabilities.PortfolioRead,
                (_,_)=>throw new IOException("Independent portfolio review"))
            .RegisterCapability<object,PersonalTodoDirectory>(PersonalTodoCapabilities.Read,(_,_)=>Task.FromResult(
                new PersonalTodoDirectory([new(failed.BoardId,manager,"Manager",null,null,1,cards)],manager)))
            .RegisterCapability<AddPersonalTodoItemRequest,PersonalTodoItem>(PersonalTodoCapabilities.Add,(r,_)=>{
                cards.Add(failed with { Id=Guid.NewGuid(),Status=PersonalTodoStatuses.Ready,CorrelationId=r.CorrelationId,WorkContext=r.WorkContext });
                return Task.FromResult(cards.Last());
            });
        var identity = new AgentIdentity(manager.ToString(), "Manager", null, "game-producer", null, [], null, null, null) {
            AssignedProject = new(project, "Project", null, board, "Manager", 1, now)
        };
        var wake = new AgentAttentionReviewDueEvent(Guid.NewGuid(), now, now.AddMinutes(5), "delivery.changed");
        for (int i=0; i<2; i++)
        {
            var host = new AgentTestHost(new SpecialistAgent(), runtime, identity);
            // Only register the recovery boundary. The subsequent portfolio review is independent.
            var stop=await Assert.ThrowsAsync<IOException>(()=>host.DeliverEventAsync(AgentAttentionEvents.ReviewDue,wake,wake.ReviewId));
            Assert.Equal("Independent portfolio review",stop.Message);
            Assert.Equal(2,cards.Count);
            Assert.Equal(failed,cards[0]);
            Assert.Equal($"{failed.CorrelationId}:returned:{sessionId:N}",cards[1].CorrelationId);
            Assert.Equal(failed.WorkContext,cards[1].WorkContext);
        }
    }

    [Theory, Trait("Category", "AgentHarness")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manager_wake_uses_configured_source_planner_and_saves_selection_before_execution_or_reporting(bool equivalent)
    {
        var manager = Guid.NewGuid();
        var project = Guid.NewGuid();
        var board = Guid.NewGuid();
        var repository = Guid.NewGuid();
        var story = Guid.NewGuid();
        var planId = Guid.NewGuid();
        var provider = Guid.NewGuid();
        var findingId = Guid.NewGuid();
        var execution = Guid.NewGuid();
        var scopeText = "Implement the placeholder scene and sample mapping";
        var summary = "The explosive sample selects the tough brick colour.";
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var planning = new WorkItemPlanningSpecification([scopeText], ["Sample mapping matches documented colours"]);
        var source = JsonSerializer.Deserialize<WorkItem>("{}", json)! with {
            Id = Guid.NewGuid(), Title = "Scene implementation", Kind = "Task", TypeKey = "code-task", Status = "Completed",
            Revision = 1, PlanningRevision = 1, ParentItemId = story, Planning = planning,
            Delivery = new(repository, planning.Requirements, planning.AcceptanceCriteria) { DeliveryKind = "Code", DeliveryPlanId = planId },
            StageAssignments = [new("development", "Human", Guid.NewGuid())]
        };
        var dependency = source with { Id = Guid.NewGuid(), Title = "Dependency pin", Planning = new(["Pin Phaser only; scene code is out of scope."], ["Lockfile matches exact pin"]) };
        var correction = new WorkDeliveryCorrection(Guid.NewGuid(), execution, new string('a', 64), board, manager, "NeedsPlanning", 2, [findingId]);
        var prepare = new WorkDeliveryTicketStep("prepare", "completion", new("prepare", "Human", manager));
        var plan = new WorkDeliveryPlanResponse(planId, project, "Increment", manager, "Active", 1, 1, [],
            [new(repository, "Story", story, "story", "release")],
            [new("Story", story, board, 1, [source.Id, dependency.Id], planning, [prepare.Assignment]) {
                TicketWorkflow = new(Guid.NewGuid(), [prepare]) { Scope = "Story", ScopeItemId = story }
            }, new("Release", null, board, 1, [], planning, [])],
            [new(execution, "Release", null, board, "Blocked", "quality", 1,
                new(new string('a', 64), 1, [new(repository, "release", "integration", "a", "b", "c")], []), summary, [], [])],
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow) {
            Corrections = [correction], Findings = [new(findingId, execution, correction.CandidateDigest, summary, "Open", [], null)]
        };
        if (equivalent)
        {
            var duplicate = plan.Findings[0] with { Id = Guid.NewGuid(), Summary = "Tough brick colour appears on the explosive sample." };
            correction = correction with { FindingIds = [findingId, duplicate.Id] };
            plan = plan with { Corrections = [correction], Findings = [plan.Findings[0], duplicate] };
        }
        var modelCalls = 0;
        var effects = new List<string>();
        var creationKeys = new HashSet<string>();
        var states=new Dictionary<string,AgentOperatingStateResponse>();
        var runtime = new AgentTestRuntime()
            .RegisterCapability<AgentOperatingStateReadRequest,AgentOperatingStateReadResponse>(PlatformCapabilities.AgentOperatingStateRead,(r,_)=>Task.FromResult(new AgentOperatingStateReadResponse(states.GetValueOrDefault(r.StateKey))))
            .RegisterCapability<AgentOperatingStateWriteRequest,AgentOperatingStateResponse>(PlatformCapabilities.AgentOperatingStateWrite,(r,_)=> {
                var now=DateTimeOffset.UtcNow;var value=new AgentOperatingStateResponse(Guid.NewGuid(),r.StateKey,r.SchemaId,r.SchemaVersion,r.Status,r.SourceRevisions,r.ConditionCodes,r.DecisionFingerprint,r.OpenCommitmentCorrelations,r.AttentionReviewId,r.Payload,1,now,now);
                states[r.StateKey]=value;return Task.FromResult(value);
            })
            .RegisterCapability<ReadWorkDeliveryPlansRequest, IReadOnlyList<WorkDeliveryPlanResponse>>(WorkDeliveryCapabilities.Read,
                (_, _) => Task.FromResult<IReadOnlyList<WorkDeliveryPlanResponse>>([plan]))
            .RegisterCapability<JsonElement, JsonElement>(WorkItemCapabilities.Read, (request, _) => Task.FromResult(
                request.TryGetProperty("itemId", out var itemId) ? JsonSerializer.SerializeToElement(source, json) :
                JsonSerializer.SerializeToElement(JsonSerializer.Deserialize<WorkBoardDetail>("{}", json)! with { Board=JsonSerializer.Deserialize<WorkBoardSummary>("{}",json)! with {Id=board,WorkstreamId=project,ManagerOrganizationUserId=manager},Items = [dependency, source] }, json)))
            .RegisterCapability<JsonElement, JsonElement>(PlatformCapabilities.LlmChatStream, (request, _) => {
                modelCalls++;
                Assert.Equal(provider, request.GetProperty("providerProfileId").GetGuid());
                Assert.Equal("test-manager-model", request.GetProperty("model").GetString());
                Assert.Equal("delivery-correction-source", request.GetProperty("telemetry").GetProperty("invocationKind").GetString());
                Assert.Equal(0, request.GetProperty("tools").GetArrayLength());
                if (equivalent && modelCalls == 2)
                {
                    Assert.Contains("equivalentGroups", request.GetRawText());
                    return Task.FromResult(JsonSerializer.SerializeToElement(new { role = "assistant", text = """{"equivalentGroups":[[0,1]]}""" }));
                }
                return Task.FromResult(JsonSerializer.SerializeToElement(new { role = "assistant", text = JsonSerializer.Serialize(new {
                    disposition = "repair", rationale = "The finding concerns scene mapping, excluded from dependency scope.",
                    repairs = new[] { new { sourceIndex=1, findingIndexes=equivalent ? new[]{0,1} : new[]{0}, rationale="Scene implementation owns this finding" } }
                }) }));
            })
            .RegisterCapability<CoordinateWorkDeliveryCorrectionRequest, WorkDeliveryPlanResponse>(WorkDeliveryCapabilities.Correct, (request, _) => {
                Assert.Equal(source.Id, request.SourceItemId);
                effects.Add("source-selected");
                plan = plan with { Revision = plan.Revision + 1, Corrections = [correction with { SourceItemId = source.Id,SourceItemIds=request.SourceItemIds, Revision = correction.Revision + 1 }] };
                return Task.FromResult(plan);
            })
            .RegisterCapability<CreateWorkItemRequest, WorkItem>(WorkItemCapabilities.Create, (request, _) => {
                Assert.Equal("source-selected", effects.First());
                Assert.Equal(source.ParentItemId, request.ParentItemId);
                Assert.Equal(planning.AcceptanceCriteria.Count + 1, request.Planning!.AcceptanceCriteria.Count);
                Assert.Equal(equivalent ? 2 : 1, plan.Corrections.Single().FindingIds.Count);
                if (creationKeys.Add(request.IdempotencyKey!)) effects.Add("engineering-create");
                throw new IOException("Stop at the execution boundary; no incident reporting was needed.");
            });
        var identity = new AgentIdentity(manager.ToString(), "Producer", null, "game-producer", null, [], null, null, null) {
            AssignedProject = new(project, "Prism Break", null, board, "Producer", 1, DateTimeOffset.UtcNow)
        };
        var wake = new AgentAttentionReviewDueEvent(Guid.NewGuid(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5), "delivery.changed");
        for (var delivery = 0; delivery < 2; delivery++)
        {
            var host = new AgentTestHost(new SpecialistAgent(), runtime, identity);
            var configured = await host.ExecuteCapabilityAsync(AgentConfigurationCapabilities.Update,
                new UpdateAgentConfigurationRequest(new Dictionary<string, JsonElement> {
                    ["llmProviderId"] = JsonSerializer.SerializeToElement(provider),
                    ["llmModel"] = JsonSerializer.SerializeToElement("test-manager-model")
                }));
            Assert.True(configured.Succeeded, configured.Error);
            await Assert.ThrowsAsync<IOException>(() => host.DeliverEventAsync(AgentAttentionEvents.ReviewDue, wake, wake.ReviewId));
        }
        Assert.Single(creationKeys);
        Assert.Equal(equivalent ? 2 : 1, modelCalls);
        Assert.Equal(new[] { "source-selected", "engineering-create" }, effects);
    }
}
