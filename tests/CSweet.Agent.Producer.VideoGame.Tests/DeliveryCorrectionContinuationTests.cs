using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.Agent.Testing;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed class DeliveryCorrectionContinuationTests
{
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
