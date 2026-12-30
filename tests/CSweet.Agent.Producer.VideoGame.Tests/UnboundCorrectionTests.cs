using System.Text.Json;
using Microsoft.Extensions.AI;
using CSweet.Agent.SDK;
using CSweet.Agent.Testing;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed partial class BrickstormDeliveryTests
{
    [Theory, Trait("Category", "AgentHarness")]
    [InlineData("successor")]
    [InlineData("missing")]
    [InlineData("unrelated-overlap")]
    [InlineData("publish")]
    [InlineData("independent")]
    [InlineData("changed-during-review")]
    [InlineData("stale")]
    [InlineData("changed-owner")]
    public Task Unbound_rejection_after_restart_continues_once_with_the_current_owner(string route) => RunCorrectionAsync(route);

    private sealed class CorrectionModelFactAttribute : FactAttribute
    {
        public CorrectionModelFactAttribute()
        {
            if (TestModelEndpoint.FromEnvironment("CSWEET_CORRECTION") == null)
                Skip = "Set CSWEET_CORRECTION_URL and CSWEET_CORRECTION_MODEL to review the proposed amendment.";
        }
    }

    [CorrectionModelFact, Trait("Category", "LiveModel"), Trait("Category", "AgentHarness")]
    public Task Live_corrective_scope_judgment_publishes_only_the_missing_implementation() =>
        RunCorrectionAsync("publish", live: true);

    private static async Task RunCorrectionAsync(string route, bool live = false)
    {
        var f = new BrickstormFixture(stoppedStatus: "Active", acceptedCycle: true);
        var manager = f.Card.OwnerOrganizationUserId;
        var project = f.Handoff.WorkstreamId;
        var board = f.Card.BoardId;
        var failed = Guid.NewGuid();
        var digest = new string('a', 64);
        var correction = new WorkDeliveryCorrection(Guid.NewGuid(), Guid.NewGuid(), digest, board, manager,
            "NeedsPlanning", 2, [failed], WaitingReason: "No research input owns the implementation.");
        var seed = f.Card with { CorrelationId = $"producer-corrective-planning:{correction.Id:N}",
            WorkContext = f.Card.WorkContext! with { SourceFingerprint = correction.Id.ToString() } };
        const string check = "The Technical Director records the engine, language and library selection, and the desktop Chromium build uses that selected stack in a browser-playable fixed 2D arcade view.";
        var planning = new WorkItemPlanningSpecification(["Research"], ["Record the decision", check]);
        var story = new WorkItem(Guid.NewGuid(), Guid.NewGuid(), null, null, "Story", "Research", "", "Ready", "High", 1, 1, 1, null)
        {
            ParentItemId = Guid.NewGuid(), Planning = planning,
            ProposalProvenance = new(Guid.NewGuid(), new string('b',64), "one")
        };
        var successor = story with { Id = Guid.NewGuid(), Title = "Demonstrate the result",
            ProposalProvenance = story.ProposalProvenance with { ProposalItemKey = "two" },
            Planning = planning with { DependencyItemIds = [story.Id], AcceptanceCriteria = [route == "unrelated-overlap" ? "Record the decision" : check] } };
        var summary = new WorkBoardSummary(board, "Board", "", false, false, 1, []) { WorkstreamId = project,
            TeamId = seed.WorkContext.TeamId, ManagerOrganizationUserId = route == "changed-owner" ? Guid.NewGuid() : manager };
        var review = route is "publish" or "independent" or "changed-during-review";
        var detail = new WorkBoardDetail(summary, [], route == "missing" || review ? [story] : [story, successor]);
        var release = new WorkDeliveryScopeSnapshot("Release", null, board, 1, [], planning, []) {
            TicketWorkflow = new(Guid.NewGuid(), []) { CompleteContainerItemIds = [story.Id] } };
        var candidate = new WorkDeliveryCandidate(route == "stale" ? "different" : digest, 1, [],
            [new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), digest)]);
        var stageId = Guid.NewGuid();
        var verdict = new WorkDeliveryReviewResult(digest, false, "Missing build",
            [new("Record the decision",true,"Recorded"), new(check,false,"No build")], ["Supply the executable build"]);
        var stage = new WorkStageExecutionResponse(stageId, "technical-review", "Review", 1, "Completed",
            "AgentInstallation", Guid.NewGuid(), Guid.NewGuid(), null, 1, "changes_requested", verdict.Summary, null, null, DateTimeOffset.UtcNow)
        {
            LatestOutcome = new(stageId, Guid.NewGuid(), "Completed", "changes_requested", verdict.Summary,
                JsonSerializer.SerializeToElement(verdict, JsonSerializerOptions.Web), [], verdict.Findings)
        };
        var plan = new WorkDeliveryPlanResponse(Guid.NewGuid(), project, "Research", manager, "Active", 7, 1, [], [], [release],
            [new(correction.ExecutionId, "Release", null, board, "Blocked", "technical-review", 1, candidate, "Missing build", [stage], [])],
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow) {
                Corrections = [correction], Findings = [new(failed, correction.ExecutionId, digest, "Supply the executable build", "Open", [], null)] };
        if (route == "independent")
            plan = plan with { Corrections = [correction, correction with {
                Id=Guid.NewGuid(), ExecutionId=Guid.NewGuid(), CandidateDigest=new string('b',64), FindingIds=[Guid.NewGuid()] }] };
        var calls = 0;
        f.Runtime.RegisterCapability<ReadWorkItemTypesRequest, WorkItemTypeCatalog>(WorkItemCapabilities.ReadTypes,
            (input, _) => Task.FromResult(new WorkItemTypeCatalog(1, [], [
                new("video-game.milestone.v1","Milestone","Epic",[],[],"game",[]),
                new("video-game.feature.v1","Feature","Story",[],["video-game.milestone.v1"],"game",[]) { ExecutionMode = WorkItemExecutionModes.Container },
                new("video-game.task.v1","Task","Task",[],["video-game.feature.v1"],"game",[]),
                new("video-game.bug.v1","Bug","Bug",[],["video-game.feature.v1"],"game",[])], [])));
        f.Runtime.RegisterCapability<ReadWorkDeliveryPlansRequest, IReadOnlyList<WorkDeliveryPlanResponse>>(WorkDeliveryCapabilities.Read,
            (_, _) => Task.FromResult<IReadOnlyList<WorkDeliveryPlanResponse>>([plan]))
            .RegisterCapability<WorkBoardReference, WorkBoardDetail>(WorkItemCapabilities.Read, (_, _) => Task.FromResult(detail))
            .RegisterCapability<ControlWorkDeliveryPlanRequest, WorkDeliveryPlanResponse>(WorkDeliveryCapabilities.Control, (r, _) => {
                Assert.Equal("defer-evidence", r.Action);
                Assert.Equal(plan.Id, r.PlanId);
                Assert.Equal(7, r.ExpectedRevision);
                calls++;
                plan = plan with { ScopeRevision = 2, Revision = 8, Corrections = [correction with { Status = "Completed" }] };
                return Task.FromResult(plan);
            })
            .RegisterCapability<CompletePersonalTodoItemRequest, PersonalTodoItem>(PersonalTodoCapabilities.Complete,
                (_, _) => Task.FromResult(seed with { Status = "Completed" }))
            .RegisterCapability<AddPersonalTodoItemRequest, PersonalTodoItem>(PersonalTodoCapabilities.Add,
                (_, _) => Task.FromResult(seed with { Id = Guid.NewGuid() }));
        var created = new List<WorkItem>();
        if (live)
        {
            var research = story with { Status = "Completed", Planning = new(["Document only the stack decision. This work excludes implementation."],
                ["Record the decision"]) { DeliveryKind = "Artifact" } };
            detail = detail with { Items = [research] };
        }
        var estimates = new HashSet<string>();
        var reviews = 0;
        if (review)
        {
            var required = live ? "The selected stack runs a browser-playable fixed 2D arcade view in desktop Chromium." : check;
            var draft = new WorkRefinementDraft("The research has recorded the selection. Supply only the missing playable result.", [
                new("Epic","Playable loop","Use the recorded stack to produce the approved arcade view.", [required], null, [], null),
                new("Story","Run the loop","Prove the selected stack in desktop Chromium.", [required], 0, [], null),
                new("Task","Implement the loop","Use the recorded engine, language and libraries unchanged. Implement the fixed 2D arcade view and its input loop, build from a clean checkout and launch in desktop Chromium. Capture the build log and a dated observation of input changing the rendered scene for independent verification.", [required], 1, [], "game-engineer")]);
            f.Runtime.RegisterCapability<ReadAgentCoordinationRequest, AgentCoordinationSession>(CommunicationCapabilities.CoordinationRead, (r, _) => {
                var session = Assert.Single(f.AcceptedSessions).Value;
                Assert.Equal(r.SessionId, session.Id);
                return Task.FromResult(session with { Status = "Completed", Turns = [
                    new(Guid.NewGuid(), 1, session.Target.OrganizationUserId, "Completed", "Plan", DateTimeOffset.UtcNow,
                        new(ScopedWorkRefinement.AnswerType, "1.0", Assert.Single(f.Requests).Artifact!.Key, 1, true,
                            JsonSerializer.SerializeToElement(draft), "retained-answer"))] });
            })
            .RegisterCapability<object, ArtifactDocument>(PlatformCapabilities.ArtifactRead, (_, _) =>
                Task.FromResult(new ArtifactDocument(f.Handoff.ArtifactId,"Game","scope","Accepted",f.Handoff.AcceptedRevisionId,
                    null,f.Handoff.AcceptedRevisionId,null,null,[new(f.Handoff.AcceptedRevisionId,1,null,check,f.Handoff.RevisionDigest,
                    "Accepted",DateTimeOffset.UtcNow,null,null)]) { WorkstreamId = project }))
            .RegisterCapability<JsonElement, object>(PlatformCapabilities.LlmChatStream, async (request, ct) => {
                reviews++;
                if (live)
                {
                    using var client = TestModelEndpoint.FromEnvironment("CSWEET_CORRECTION")!.CreateChatClient();
                    var messages = request.GetProperty("messages").EnumerateArray().Select(m =>
                        new ChatMessage(new ChatRole(m.GetProperty("role").GetString()!), m.GetProperty("text").GetString())).ToArray();
                    var response = await client.GetResponseAsync(messages, new ChatOptions {
                        ResponseFormat = ChatResponseFormat.Json, MaxOutputTokens = 8192,
                        Instructions = request.TryGetProperty("instructions",out var instructions) ? instructions.GetString() : null }, ct);
                    return new { text = response.Text };
                }
                if (route == "changed-during-review") plan = plan with { ScopeRevision = 3 };
                return new { text = """{"withinApprovedScope":true,"reason":"The brief calls for this missing executable."}""" };
            })
            .RegisterCapability<CreateWorkItemRequest, WorkItem>(WorkItemCapabilities.Create, (r, _) => {
                var saved = story with { Id = Guid.NewGuid(), ParentItemId = r.ParentItemId, Title = r.Title, Kind = r.Kind,
                    ExecutionMode = r.Kind == "Task" ? WorkItemExecutionModes.Executable : "Container",
                    Description = r.Description, TypeKey = r.TypeKey, Planning = r.Planning, ProposalProvenance = r.ProposalProvenance };
                created.Add(saved);
                detail = detail with { Items = [.. detail.Items, saved] };
                return Task.FromResult(saved);
            })
            .RegisterCapability<AddPersonalTodoItemRequest, PersonalTodoItem>(PersonalTodoCapabilities.Add, (r, _) => {
                if (r.CorrelationId?.StartsWith("producer-estimation:") == true)
                {
                    Assert.Null(r.WorkContext!.WorkItemId);
                    estimates.Add(r.CorrelationId);
                }
                return Task.FromResult(seed with { Id = Guid.NewGuid() });
            });
        }
        var wake = new PersonalTodoAvailableEvent(manager, board, seed.Id);
        var eventId = Guid.NewGuid();
        for (var replay = 0; replay < 2; replay++)
        {
            // Simulate a lost response to the original personal claim. Keep the accepted
            // delivery and coordination effects across fresh agent instances.
            var queue = new PlanningCard(seed, f.Runtime);
            var host = new AgentTestHost(new SpecialistAgent(), f.Runtime, f.Identity, f.BusinessId);
            if (review)
            {
                var configured = await host.ExecuteCapabilityAsync(AgentConfigurationCapabilities.Update,
                    new UpdateAgentConfigurationRequest(new Dictionary<string, JsonElement> {
                        ["llmProviderId"] = JsonSerializer.SerializeToElement(Guid.NewGuid()),
                        ["llmModel"] = JsonSerializer.SerializeToElement("test-model") }));
                Assert.True(configured.Succeeded, configured.Error);
            }
            var result = await host.DeliverEventAsync(PersonalTodoEvents.Available, wake, eventId);
            Assert.True(result.Succeeded, result.Error);
            if (route is "changed-owner" or "stale" or "changed-during-review") Assert.Equal("Blocked", queue.Card.Status);
            else Assert.Null(queue.Card.BlockReason);
        }
        Assert.Equal(route == "successor" ? 1 : 0, calls);
        Assert.Equal(review ? 1 : 0, reviews);
        if (route is "publish" or "independent")
        {
            Assert.Equal(["Epic", "Story", "Task"], created.Select(i => i.Kind));
            Assert.Equal(created[1].Id, created[2].ParentItemId);
            Assert.Equal("Code", created[2].Planning!.DeliveryKind);
            Assert.Equal(f.Handoff.PlanningPackageId, created[2].Planning!.ArtifactPackageDigest!.PackageId);
            Assert.Single(estimates);
        }
        else Assert.Empty(created);
        if (route is "missing" or "unrelated-overlap" || review)
        {
            var request = Assert.Single(f.Requests);
            Assert.Equal(ScopedWorkRefinement.RequestType, request.Artifact!.Type);
            Assert.Contains("Supply the executable build", request.InitialMessage);
            Assert.Equal(board, request.BoardId);
            Assert.Single(f.AcceptedSessions);
        }
        else Assert.Empty(f.Requests);
    }
}
