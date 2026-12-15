using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.Agent.Testing;
using CSweet.WorkManagement.Contracts;
using Microsoft.Extensions.AI;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed class RestoreDecisionTests
{
    [Theory, Trait("Category", "AgentHarness")]
    [InlineData("allowed")]
    [InlineData("denied")]
    [InlineData("hold")]
    [InlineData("reconnect")]
    public Task Decided_repair_requests_validation_without_claiming_completion_on_replay(string scenario) =>
        ReplayAsync(scenario, false);

    private sealed class LiveFactAttribute : FactAttribute
    {
        public LiveFactAttribute()
        {
            if (TestModelEndpoint.FromEnvironment("CSWEET_INPUT") == null) Skip = "Set CSWEET_INPUT_URL and CSWEET_INPUT_MODEL.";
        }
    }

    [LiveFact, Trait("Category", "LiveModel"), Trait("Category", "AgentHarness")]
    public async Task Live_restore_direction_revalidates_only_an_approved_unchanged_repair()
    {
        await ReplayAsync("allowed", true);
        await ReplayAsync("hold", true);
    }

    private static async Task ReplayAsync(string scenario, bool live)
    {
        var f = new BrickstormFixture();
        var self = f.Card.OwnerOrganizationUserId;
        var board = f.Card.BoardId;
        var project = f.Handoff.WorkstreamId;
        var item = Guid.NewGuid();
        var sprint = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        const string brief = "Use the pinned dependencies and verify the toolchain.";
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(brief)));
        const string verification = "Retained candidate re-verified in full on current source with no code changes. npm ci and verify-toolchain both exit 0. Nothing new can be published.";
        var stage = new WorkStageExecutionResponse(Guid.NewGuid(), "specialist-execution", "AgentExecution", 1, "Blocked",
            "AgentInstallation", Guid.NewGuid(), Guid.NewGuid(), null, 1, "blocked", verification, verification, null, now);
        stage = stage with { LatestOutcome = new(stage.Id, Guid.NewGuid(), WorkExecutionDispositions.Blocked, "blocked",
            verification, JsonSerializer.SerializeToElement(new { }), [], [WorkExecutionDiagnostics.DecisionRequired]) };
        var decision = new DecisionRecord(Guid.NewGuid(), project, "video-game.management-direction.v1", "Is the repair still required?",
            "work-planning", [new("selected", scenario == "hold" ? "Keep waiting" : "Close as already satisfied", null)],
            "selected", "selected", DecisionStatuses.Decided, scenario == "hold" ? "Pause until I approve." : "Close it. No code change is owed.",
            [new("artifact", f.Handoff.ArtifactId, f.Handoff.AcceptedRevisionId, sha, "video-game.production-plan.v1", "Accepted")],
            null, null, null, 2, now, now, JsonSerializer.SerializeToElement(new { contract = RequirementDecisions.Contract,
                facts = new { boardId = board, workItemId = item, stageId = stage.Id, latestOutcome = stage.LatestOutcome } }, JsonSerializerOptions.Web))
            { RequestedByOrganizationUserId = self };
        var wake = new GenericResourceEvent(Guid.NewGuid(), now, new(Guid.Parse(f.BusinessId), project, null, board, item,
            null, null, Guid.NewGuid(), null, null), "Decision", decision.Id, 2, decision.TypeKey, "decided", JsonSerializer.SerializeToElement(new { }));
        const string reason = "Compute validation failed or its result is unknown: dependency-fetch-failed";
        var rejected = new WorkDeliveryExecutionResponse(Guid.NewGuid(), "Release", null, board, "Blocked", "build-readiness",
            7, new("digest", 1, [], []), reason, [], []);
        var finding = new WorkDeliveryFindingResponse(Guid.NewGuid(), rejected.Id, "digest", reason, "Open", [], null);
        var next = new WorkDeliveryPlanResponse(Guid.NewGuid(), project, "Repair", self, "Active", 1, 1, [], [], [], [], now, now);
        var link = new WorkDeliveryCorrection(Guid.NewGuid(), rejected.Id, "digest", board, self, "Assigned", 3,
            [finding.Id], Guid.NewGuid(), next.Id, [item]);
        var parent = next with { Id = Guid.NewGuid(), Status = "Paused", Executions = [rejected], Corrections = [link], Findings = [finding] };
        var judgments = 0;
        var requests = new List<string>();
        var comments = new Dictionary<string, string>();
        var messages = new Dictionary<string, string>();
        var chat = Guid.NewGuid();
        f.Runtime.RegisterCapability<ReadPortfolioRequest, PortfolioResponse>(PlatformCapabilities.PortfolioRead,
                (_, _) => Task.FromResult(new PortfolioResponse([])))
            .RegisterCapability<ReadManagementIncidents, ManagementIncidentPage>(ProjectHealthCapabilities.Incidents,
                (_, _) => Task.FromResult(new ManagementIncidentPage([], null)))
            .RegisterCapability<ClaimPersonalTodoItemRequest, PersonalTodoClaim>(PersonalTodoCapabilities.Claim,
                (_, _) => Task.FromResult(new PersonalTodoClaim(null)))
            .RegisterCapability<object, PersonalTodoDirectory>(PersonalTodoCapabilities.Read, (_, _) =>
                Task.FromResult(new PersonalTodoDirectory([new(Guid.NewGuid(), self, "Manager", null, null, 1, [])], self)))
            .RegisterCapability<ReadDecisionRequest, DecisionRecord[]>(PlatformCapabilities.DecisionRead, (_, _) => Task.FromResult(new[] { decision }))
            .RegisterCapability<object, WorkBoardSummary[]>(WorkBoardCapabilities.Read, (_, _) => Task.FromResult(new[] {
                new WorkBoardSummary(board, "Game", "", false, false, 1, []) { WorkstreamId = project, ManagerOrganizationUserId = self } }))
            .RegisterCapability<JsonElement, object>(WorkItemCapabilities.Read, (r, ct) => Task.FromResult<object>(
                r.TryGetProperty("itemId", out _)
                    ? new WorkItem(item, Guid.NewGuid(), null, sprint, "Task", "Repair", "", "Blocked", "High", 3, 1, 1, null)
                    : new WorkBoardDetail(new WorkBoardSummary(board, "Game", "", false, false, 1, [])
                        { WorkstreamId = project, ManagerOrganizationUserId = self }, [], [])))
            .RegisterCapability<object, WorkSprintExecutionResponse>(WorkOrchestrationCapabilities.Read, (_, _) => Task.FromResult(
                new WorkSprintExecutionResponse(Guid.NewGuid(), board, sprint, Guid.NewGuid(), self, "Active", 1, now, now, null,
                    [new(Guid.NewGuid(), item, "GAME-19", stage.StageKey, 1, parent.Status == "Paused" ? "Blocked" : "Cancelled", verification, [stage], now)])))
            .RegisterCapability<object, ArtifactDocument>(PlatformCapabilities.ArtifactRead, (_, _) => Task.FromResult(
                new ArtifactDocument(f.Handoff.ArtifactId, "Brief", "scope", "Accepted", f.Handoff.AcceptedRevisionId, null, null, null, null,
                    [new(f.Handoff.AcceptedRevisionId, 1, null, brief, sha, "Accepted", now, null, null)]) { WorkstreamId = project }))
            .RegisterCapability<object, WorkDeliveryPlanResponse[]>(WorkDeliveryCapabilities.Read, (_, _) => Task.FromResult(new[] { parent, next }))
            .RegisterCapability<JsonElement, object>(PlatformCapabilities.LlmChatStream, async (input, ct) =>
            {
                judgments++;
                Assert.Contains(verification, input.GetRawText());
                var text = JsonSerializer.Serialize(new { action = scenario == "hold" ? "hold" : "revalidate" });
                if (live)
                {
                    using var client = TestModelEndpoint.FromEnvironment("CSWEET_INPUT")!.CreateChatClient();
                    var prompt = input.GetProperty("messages").EnumerateArray().Select(m =>
                        new ChatMessage(new ChatRole(m.GetProperty("role").GetString()!), m.GetProperty("text").GetString())).ToList();
                    text = (await client.GetResponseAsync(prompt, new ChatOptions { ResponseFormat = ChatResponseFormat.Json,
                        Instructions = input.TryGetProperty("instructions", out var instructions) ? instructions.GetString() : null }, ct)).Text;
                }
                return new { text };
            })
            .RegisterCapability<RecoverWorkDeliveryRequest, WorkDeliveryPlanResponse>(WorkDeliveryCapabilities.Recover, (r, _) =>
            {
                requests.Add(r.IdempotencyKey);
                Assert.Equal((parent.Id, rejected.Id, rejected.Revision), (r.PlanId, r.ExecutionId, r.ExpectedRevision));
                var resolution = Assert.Single(r.Resolutions);
                Assert.Equal((finding.Id, item, $"decision:{decision.Id:D}:2"),
                    (resolution.FindingId, Assert.Single(resolution.RemediationTaskIds), resolution.Evidence));
                if (scenario == "denied") throw new PlatformCapabilityException(WorkDeliveryCapabilities.Recover, PlatformCapabilityErrorCode.Denied, "Recovery denied");
                parent = parent with { Status = "Active", Corrections = [link with { Status = "Completed" }],
                    Findings = [finding with { Status = "Superseded" }] };
                return Task.FromResult(parent);
            })
            .RegisterCapability<CommentOnWorkItemRequest, WorkItemComment>(WorkItemCapabilities.Comment, (r, _) =>
            {
                comments[r.IdempotencyKey] = r.Body;
                return Task.FromResult(new WorkItemComment(Guid.NewGuid(), item, "AgentInstallation", self, "Gabriel", r.Body, 1, now, null));
            })
            .RegisterCapability<JsonElement, JsonElement>(CommunicationCapabilities.ChatCreate, (_, _) =>
                Task.FromResult(JsonSerializer.SerializeToElement(new { succeeded = true, message = "Created", chat = new { id = chat,
                    isDirect = true, isPrivate = true, participants = new[] { new { organizationUserId = Guid.Parse(f.Identity.ManagerEmployeeId!),
                        employeeType = "Agent", displayName = "Manager", role = "Member" } } } })))
            .RegisterCapability<JsonElement, CommunicationMessage>("communication.message.send.v1", (r, _) =>
            {
                var body = r.GetProperty("content").GetString()!;
                messages[r.GetProperty("idempotencyKey").GetString()!] = body;
                return Task.FromResult(new CommunicationMessage(Guid.NewGuid(), 1, chat, self, "Gabriel", "Agent", body, now, Guid.NewGuid(), null, []));
            });
        var installation = Guid.NewGuid();
        for (var delivery = 0; delivery < 2; delivery++)
        {
            var identity = f.Identity with { AssignedProject = new(project, "Project", null, board, "Producer", 1, now) };
            var host = new AgentTestHost(new SpecialistAgent(), f.Runtime, identity, f.BusinessId, installation.ToString());
            var settings = new Dictionary<string, JsonElement> { ["llmProviderId"] = JsonSerializer.SerializeToElement(installation),
                ["llmModel"] = JsonSerializer.SerializeToElement("fixture") };
            var configured = await host.ApplyConfigurationAsync(new(installation, "1", settings, [..settings.Keys], 1, new string('a',64)));
            Assert.True(configured.Succeeded, configured.Error);
            var result = scenario == "reconnect" && delivery == 0
                ? await host.DeliverEventAsync(AgentAttentionEvents.ReviewDue,
                    new AgentAttentionReviewDueEvent(wake.EventId, now, now.AddMinutes(5), "delivery.changed"), wake.EventId)
                : await host.DeliverEventAsync(WorkstreamEventNames.DecisionDecidedV1, wake, wake.EventId);
            Assert.True(result.Succeeded, result.Error);
            if (scenario == "reconnect") Assert.Equal("Active", parent.Status);
        }
        Assert.Equal(1, judgments);
        Assert.Equal(scenario == "hold" ? 0 : 1, requests.Count);
        Assert.Equal(scenario is "allowed" or "reconnect" ? "Active" : "Paused", parent.Status);
        if (scenario == "denied")
        {
            Assert.Contains("not confirmed", Assert.Single(comments).Value);
            Assert.Contains("Recovery denied", Assert.Single(messages).Value);
        }
        else { Assert.Empty(comments); Assert.Empty(messages); }
    }
}
