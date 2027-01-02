using System.Text.Json;
using CrosswiredStudios.VideoGame.AgentKit;
using CSweet.Agent.SDK;
using CSweet.Agent.Testing;
using CSweet.WorkManagement.Contracts;
using Microsoft.Extensions.AI;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed partial class ProgressivePlanningTests
{
    [Theory, Trait("Category", "AgentHarness")]
    [InlineData("fresh")]
    [InlineData("retained")]
    [InlineData("ticket")]
    [InlineData("unrelated")]
    [InlineData("explicit")]
    [InlineData("withdrawn")]
    public Task Planning_wait_survives_advice_and_restart_until_execution_changes(string scenario) =>
        RunPlanningConsultationAsync(scenario);

    private sealed class LiveRoutingFactAttribute : FactAttribute
    {
        public LiveRoutingFactAttribute()
        {
            if (TestModelEndpoint.FromEnvironment("CSWEET_ROUTING") == null)
                Skip = "Set CSWEET_ROUTING_URL and CSWEET_ROUTING_MODEL.";
        }
    }

    [LiveRoutingFact, Trait("Category", "AgentHarness"), Trait("Category", "LiveModel")]
    public Task Live_A3_replace_the_withdrawn_reviewer() =>
        RunPlanningConsultationAsync("withdrawn", TestModelEndpoint.FromEnvironment("CSWEET_ROUTING")!);

    private static async Task RunPlanningConsultationAsync(string scenario, TestModelEndpoint? endpoint = null)
    {
        var f = new Fixture(adaptive: true);
        var runtime = f.Runtime;
        runtime.RegisterCapability<ReadWorkFlowMetricsRequest, WorkFlowMetricsReport>(WorkFlowMetricCapabilities.Read, (request, _) =>
        {
            Assert.True(request.IncludePlanning);
            throw new PlatformCapabilityException(WorkFlowMetricCapabilities.Read, PlatformCapabilityErrorCode.Denied,
                "This installation has no grant for optional flow observations.");
        });
        _ = new IssueRegistry(runtime);
        var state = new OperatingStateFixture(runtime);
        var owner = Guid.NewGuid();
        var project = f.Cycle.WorkstreamId;
        var board = f.Cycle.BoardId;
        var now = DateTimeOffset.UtcNow;
        var handoff = new ProducerAcceptedHandoff(project, Guid.NewGuid(), Guid.NewGuid(), new string('b',64),
            "handoff", Guid.NewGuid(), f.Cycle.ApprovedPackageId, 1, now);
        var digest = ArtifactPackageDigestCalculator.Calculate(handoff.PlanningPackageId, 1,
            [new(handoff.ArtifactId, handoff.AcceptedRevisionId, "brief", handoff.RevisionDigest)]);
        var cycle = f.Cycle with { ApprovedPackageDigest = digest };
        var directions = ProducerPolicyFingerprint.Digest("[]");
        var outline = Fixture.Wrap(f.Outline with { Cycle = cycle }, f.Evidence with {
            DirectionsDigest = directions, ScopeKey = "adaptive:" + SpecialistAgent.ProgressiveScopeKey(cycle, directions)
        }, "outline-artifact");
        var session = f.Session with { Initiator = new(owner, Guid.NewGuid(), "Producer", "Producer"),
            Turns = [new(Guid.NewGuid(), 1, f.Person.OrganizationUserId, "Completed", "Plan", now, outline)] };
        state.Seed(ProjectStateKeys.Portfolio("producer"), new ProducerOperatingState {
            AcceptedHandoffs = new Dictionary<Guid, ProducerAcceptedHandoff> { [project] = handoff },
            PlanningCycles = new Dictionary<Guid, ProducerPlanningCycleState> {
                [project] = new(project, board, cycle.TeamId, cycle.PlanningFingerprint, handoff.PlanningPackageId,
                    session.Id, session.Id, null, null, null, now) { AdaptivePlanning = true }
            }
        });
        var roster = f.Roster with { Members = [f.Member with { DeclaredRoleKeys = ["game-technical-director"],
            RuntimeEligibility = "Eligible", IsAvailable = true, EffectiveCapabilities = ["work.execution.run"] }], TotalMemberCount = 1 };
        const string denied = "Reviewer access withdrawn before the eligibility check.";
        var withdrawn = scenario == "withdrawn";
        // A second planner would sometimes change the original outline's owner
        // before a consultation was requested. Keep the specialist independent.
        var retired = roster.Members.Single() with { EmployeeId = Guid.NewGuid().ToString(), AgentInstallationId = Guid.NewGuid(),
            DisplayName = "First reviewer", DeclaredRoleKeys = ["internal-controls-reviewer"] };
        var refused = 0;
        var routes = 0;
        if (withdrawn) roster = roster with { Members = [roster.Members.Single() with {
            SpecializationKeys = ["audit-records"] }, retired], TotalMemberCount = 2 };
        async Task<object> RouteAsync(JsonElement request, CancellationToken token)
        {
            using var client = endpoint!.CreateChatClient();
            var messages = request.GetProperty("messages").EnumerateArray().Select(m =>
                new ChatMessage(new ChatRole(m.GetProperty("role").GetString()!), m.GetProperty("text").GetString())).ToList();
            var reply = await client.GetResponseAsync(messages, new ChatOptions {
                Instructions = request.TryGetProperty("instructions", out var guidance) ? guidance.GetString() : null,
                Temperature = 0, MaxOutputTokens = 2048 }, token);
            return new { text = reply.Text };
        }
        var queue = new BrickstormDeliveryTests.PlanningCard(JsonSerializer.Deserialize<PersonalTodoItem>("{}")! with {
            Id = Guid.NewGuid(), BoardId = Guid.NewGuid(), OwnerOrganizationUserId = owner, Revision = 1,
            Status = "Ready", IsExecutable = true, CorrelationId = $"producer-planning:{project:N}:{cycle.PlanningFingerprint}",
            WorkContext = new(WorkstreamId: project, TeamId: cycle.TeamId, BoardId: board, SourceFingerprint: cycle.PlanningFingerprint)
        }, runtime);
        var sprint = JsonSerializer.Deserialize<WorkSprint>("{}")! with { Id = Guid.NewGuid(), BoardId = board, Status = "Active" };
        var executions = new List<WorkItemExecutionResponse>();
        foreach (var (name, status) in new[] { ("Life loss", "Blocked"), ("Game over", "Pending"), ("Restart", "Pending") })
        {
            var ticket = new WorkItem(Guid.NewGuid(), Guid.NewGuid(), null, sprint.Id, "Task", name, name,
                status == "Blocked" ? "Blocked" : "Ready", "High", 1, 1, 1, null);
            f.Items.Add(ticket);
            var stage = new WorkStageExecutionResponse(Guid.NewGuid(), status == "Blocked" ? "technical-review" : "development",
                "AgentExecution", 1, status, "AgentInstallation", null, Guid.NewGuid(), null, 1, null, null,
                status == "Blocked" ? "Independent evidence required" : null, null, now);
            executions.Add(new(Guid.NewGuid(), ticket.Id, name, stage.StageKey, 1, status, stage.LastError, [stage], now));
        }
        var run = new WorkSprintExecutionResponse(Guid.NewGuid(), board, sprint.Id, Guid.NewGuid(), owner, "Active", 1, now, now, null, executions);
        var sessions = new Dictionary<Guid, AgentCoordinationSession> { [session.Id] = session };
        var cards = new List<AddPersonalTodoItemRequest>();
        var reviews = 0;
        var changed = false;
        var brief = new ArtifactDocument(handoff.ArtifactId, "Brief", "brief", "Accepted", handoff.AcceptedRevisionId,
            null, handoff.AcceptedRevisionId, null, null, [new(handoff.AcceptedRevisionId, 1, null,
            "Implement the playable loop with lives, game over and restart.", handoff.RevisionDigest, "Accepted", now, null, null)]) { WorkstreamId = project };
        runtime.RegisterCapability<ReadWorkstreamRequest, WorkstreamDetail>(PlatformCapabilities.WorkstreamRead, (_, _) =>
                Task.FromResult(JsonSerializer.Deserialize<WorkstreamDetail>("{}")! with { Id = project, LifecycleStage = "concept", ProfileDefinitionDigest = cycle.ProfileDigest }))
            .RegisterCapability<TeamRosterV2Request, TeamRosterV2Response>(PlatformCapabilities.TeamRosterReadV2,
                (_, _) => Task.FromResult(new TeamRosterV2Response(roster, project)))
            .RegisterCapability<ResourceChangeReadRequest, ResourceChangeReadResponse>(PlatformCapabilities.ResourceChangeRead,
                (_, _) => Task.FromResult(new ResourceChangeReadResponse([])))
            .RegisterCapability<ResourceRead, IReadOnlyList<ResourceRequestState>>(ResourceCapabilities.Read,
                (_, _) => Task.FromResult<IReadOnlyList<ResourceRequestState>>([]))
            .RegisterCapability<ReadDecisionRequest, IReadOnlyList<DecisionRecord>>(PlatformCapabilities.DecisionRead,
                (_, _) => Task.FromResult<IReadOnlyList<DecisionRecord>>([]))
            .RegisterCapability<object, ArtifactPackage>(PlatformCapabilities.ArtifactPackageRead, (_, _) => Task.FromResult(
                new ArtifactPackage(handoff.PlanningPackageId, "Package", "video-game.production", 1, "Accepted",
                    [new(brief.Id, 1, "brief", handoff.AcceptedRevisionId)], now) { WorkstreamId = project, TeamId = cycle.TeamId }))
            .RegisterCapability<JsonElement, ArtifactDocument>(PlatformCapabilities.ArtifactRead, (r, _) => {
                var id = r.GetProperty("artifactId").GetGuid();
                return Task.FromResult(id == brief.Id ? brief : f.ReviewDocuments.Values.Single(d => d.Id == id));
            })
            .RegisterCapability<WorkBoardReference, WorkBoardDetail>(WorkItemCapabilities.Read, (_, _) =>
                Task.FromResult(new WorkBoardDetail(new(board, "GAME", "Game", false, false, 1, [])
                    { WorkstreamId = project, ManagerOrganizationUserId = owner }, [], f.Items)))
            .RegisterCapability<WorkBoardReference, IReadOnlyList<WorkSprint>>(WorkSprintCapabilities.Read,
                (_, _) => Task.FromResult<IReadOnlyList<WorkSprint>>([sprint]))
            .RegisterCapability<ReadWorkOrchestrationRequest, WorkSprintExecutionResponse>(WorkOrchestrationCapabilities.Read,
                (_, _) => Task.FromResult(run))
            .RegisterCapability<ReadAgentCoordinationRequest, AgentCoordinationSession>(CommunicationCapabilities.CoordinationRead,
                (r, _) => Task.FromResult(sessions[r.SessionId]))
            .RegisterCapability<StartBoardCoordinationRequest, AgentCoordinationSession>(CommunicationCapabilities.CoordinationStartBoard, (r, _) => {
                if (withdrawn && refused == 0)
                {
                    Assert.Equal(retired.EmployeeId, r.TargetOrganizationUserId.ToString());
                    refused++;
                    roster = roster with { Members = [retired with { IsAvailable = false, RuntimeEligibility = "Ineligible" },
                        roster.Members.Single(m => m.EmployeeId == f.Person.OrganizationUserId.ToString())] };
                    throw new PlatformCapabilityException(CommunicationCapabilities.CoordinationStartBoard,
                        PlatformCapabilityErrorCode.Denied,denied,retryable:false);
                }
                if(withdrawn) Assert.Equal(f.Person.OrganizationUserId,r.TargetOrganizationUserId);
                f.Starts.Add(r);
                var a = r.Artifact!;
                var sent = session with { Id = Guid.NewGuid(), Status = "Active", SourceKind = "Board",
                    Turns = [new(Guid.NewGuid(), 0, owner, "Continue", r.InitialMessage, now,
                        new(a.Type, a.SchemaVersion, a.Key, a.PageOrdinal, a.IsFinalPage, a.Payload, "sent"))] };
                return Task.FromResult(sessions[sent.Id] = sent);
            })
            .RegisterCapability<AddPersonalTodoItemRequest, PersonalTodoItem>(PersonalTodoCapabilities.Add, (r, _) => {
                cards.Add(r);
                return Task.FromResult(queue.Card with { Id = Guid.NewGuid(), WorkContext = r.WorkContext });
            })
            .RegisterCapability<JsonElement, object>(PlatformCapabilities.LlmChatStream, (r, token) => {
                var input = JsonSerializer.Deserialize<JsonElement>(r.GetProperty("messages")[1].GetProperty("text").GetString()!);
                if (withdrawn && input.TryGetProperty("previousRejection",out var refusal))
                {
                    Assert.Empty(cards);
                    Assert.Empty(f.Starts);
                    Assert.Equal(routes==0 ? null : denied,refusal.GetString());
                    var candidates=input.GetProperty("candidates").EnumerateArray().ToArray();
                    if(routes>0) Assert.Single(candidates);
                    var name = routes++ == 0 ? "First reviewer" : f.Member.DisplayName;
                    if (endpoint != null) return RouteAsync(r, token);
                    var selected=Array.FindIndex(candidates,c=>c.GetRawText().Contains(name));
                    Assert.True(selected>=0,input.GetRawText());
                    return Task.FromResult<object>(new { text=JsonSerializer.Serialize(new {candidate=selected,reason="Qualified to resolve the outstanding review."}) });
                }
                if (input.TryGetProperty("existingObligations", out var existing))
                    return Task.FromResult<object>(new { text = JsonSerializer.Serialize(new SpecialistAgent.OwnershipDraft(
                        [new("Playable loop", [0], [0]) { ExistingObligationIndex = existing.GetArrayLength() == 0 ? null : 0 }], [])) });
                var facts = input.GetProperty("evidence").Deserialize<SpecialistAgent.ReviewFact[]>()!;
                reviews++;
                if (changed) return Task.FromResult<object>(new { text = PlanningJourney.Reply(0) });
                var wait = JsonSerializer.Deserialize<SpecialistAgent.ReviewChoice>(File.ReadAllText(Path.Combine(
                    AppContext.BaseDirectory, "Fixtures", "muse-blocked-sprint-wait.json")), JsonSerializerOptions.Web)!;
                // Saved decisions compact the cited indexes. Restore their positions in this synthetic board.
                var blocked = executions[0].WorkItemId;
                int Index(string kind, Guid id) => Array.FindIndex(facts, f => f.Kind == kind && f.Id == id);
                int[] indexes = scenario switch {
                    "ticket" => [Index("item", blocked)],
                    "unrelated" => reviews == 1 ? [0] : [Index("current-execution", executions[1].WorkItemId)],
                    "explicit" => [Index("current-execution", blocked)],
                    _ => executions.Select(t => Index("current-execution", t.WorkItemId)).ToArray()
                };
                if (scenario == "retained" || reviews > 1) Assert.Single(facts, x => x.Kind == "design");
                var action = wait.Actions[0] with { EvidenceIndexes = indexes };
                if (withdrawn) action=action with {Kind="consult",Capability="TechnicalDirector",
                    Rationale="Ask the internal controls specialist which records to retain for compliance. An audit records specialist can advise if the primary reviewer is unavailable."};
                if (scenario == "explicit")
                    action = action with { Kind = "refine", Rationale = reviews == 1 ? "Which evidence is missing?" : "What evidence do we need?" };
                return Task.FromResult<object>(new { text = JsonSerializer.Serialize(wait with {
                    Actions = [action], NextGoal = reviews == 1 ? wait.NextGoal : "Reconsider the same question"
                }) });
            });
        void Answer(AgentCoordinationSession sent)
        {
            var key = sent.Turns[0].Artifact!.Key;
            sessions[sent.Id] = sent with { Status = "Completed", Turns = [.. sent.Turns,
                new(Guid.NewGuid(), 1, f.Person.OrganizationUserId, "Completed", "Requires independent evidence", now,
                    new(WorkContributions.AnswerType, "1.0", key, 1, true, JsonSerializer.SerializeToElement(
                        new WorkContributionAnswer("Evidence missing", "Wait for the assigned verifier", "A current measurement")), "reply"))] };
        }
        if (scenario == "retained")
        {
            var prior = session with { Id = Guid.NewGuid(), Turns = [new(Guid.NewGuid(), 0, owner, "Continue", "Verify", now,
                new(WorkContributions.RequestType, "1.0", "old", 1, true, JsonSerializer.SerializeToElement(
                    new WorkContributionRequest(project, board, "project", "Verify", [new(brief.Id, handoff.AcceptedRevisionId, handoff.RevisionDigest)])), "sent"))] };
            Answer(prior);
            state.Seed("design-consults:" + project.ToString("N"), new { requests = new[] {
                new { sessionId = prior.Id, story = "project", specialistId = f.Person.OrganizationUserId, artifactKey = "old" } } });
        }
        var delivery = Guid.NewGuid();
        async Task Deliver(Guid id)
        {
            var host = new AgentTestHost(new SpecialistAgent(), runtime,
                new(owner.ToString(), "Producer", null, null, null, [], null, null, null));
            var configured = await host.ExecuteCapabilityAsync(AgentConfigurationCapabilities.Update, new UpdateAgentConfigurationRequest(
                new Dictionary<string, JsonElement> { ["llmProviderId"] = JsonSerializer.SerializeToElement(owner),
                    ["llmModel"] = JsonSerializer.SerializeToElement("scripted") }));
            Assert.True(configured.Succeeded, configured.Error);
            var result = await host.DeliverEventAsync(PersonalTodoEvents.Available,
                new PersonalTodoAvailableEvent(owner, queue.Card.BoardId, queue.Card.Id), id);
            Assert.True(result.Succeeded, result.Error);
            Assert.True(queue.Card.Wait != null, queue.Card.BlockReason);
        }
        await Deliver(delivery);
        if(withdrawn)
        {
            await Deliver(delivery);
            Assert.Equal(1,refused);
            Assert.True(routes==2,$"Reviews={reviews}, routes={routes}, reason={queue.Card.Wait?.Reason}");
            var accepted=Assert.Single(f.Starts);
            Assert.Equal(f.Person.OrganizationUserId,accepted.TargetOrganizationUserId);
            Assert.Equal(Assert.Single(sessions.Values,s=>s.Status=="Active").Id,Assert.Single(cards).WorkContext!.CoordinationSessionId);
            return;
        }
        Assert.Contains("story-2", queue.Card.Wait!.Reason);
        var consultations = scenario is "unrelated" or "explicit" ? 1 : 0;
        Assert.Equal(consultations, f.Starts.Count);
        Assert.Equal(consultations, cards.Count);
        if (consultations == 1)
        {
            var sent = Assert.Single(sessions.Values, x => x.Status == "Active");
            Assert.Equal(sent.Id, cards.Single().WorkContext!.CoordinationSessionId);
            Answer(sent);
            Assert.True(queue.MakeReadyIfDue(queue.Card.Wait.NextReviewAt));
            await Deliver(Guid.NewGuid());
        }
        await Deliver(delivery);
        Assert.True(queue.MakeReadyIfDue(queue.Card.Wait!.NextReviewAt));
        await Deliver(Guid.NewGuid());
        Assert.Equal(1 + consultations, reviews);
        Assert.Equal(consultations, f.Starts.Count);
        Assert.Equal(consultations, cards.Count);
        if (scenario == "explicit")
        {
            // A different review finding at the same stage permits a new scoped question.
            var blocked = executions[0];
            executions[0] = blocked with { Stages = [blocked.Stages.Single() with { LastError = "Missing reset evidence" }] };
            Assert.True(queue.MakeReadyIfDue(queue.Card.Wait!.NextReviewAt));
            await Deliver(Guid.NewGuid());
            consultations++;
            Assert.Equal(consultations, f.Starts.Count);
            Assert.Equal(consultations, cards.Count);
            Assert.NotEqual(f.Starts[0].IdempotencyKey, f.Starts[1].IdempotencyKey);
            Answer(Assert.Single(sessions.Values, x => x.Status == "Active"));
        }
        changed = true;
        for (var i = 0; i < executions.Count; i++)
        {
            var item = executions[i];
            executions[i] = item with { Status = "Completed", BlockedReason = null,
                Stages = [item.Stages.Single() with { Status = "Completed", LastError = null }] };
            f.Items[i] = f.Items[i] with { Status = "Completed" };
        }
        Assert.True(queue.MakeReadyIfDue(queue.Card.Wait!.NextReviewAt));
        var resumed = Guid.NewGuid();
        await Deliver(resumed);
        await Deliver(resumed);
        Assert.Equal(2 + consultations, reviews);
        Assert.Equal(consultations + 1, f.Starts.Count);
        Assert.Equal(f.Person.OrganizationUserId, f.Starts[^1].TargetOrganizationUserId);
        var next = f.Starts[^1].Artifact!;
        Assert.Equal("video-game.production.planning-cycle.v1", next.Type);
        Assert.Equal("prototype.story-1", next.Payload.GetProperty("progressivePlanning").GetProperty("storyKey").GetString());
    }
}
