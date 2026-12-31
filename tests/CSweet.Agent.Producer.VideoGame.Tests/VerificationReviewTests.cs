using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.Agent.Testing;
using CSweet.WorkManagement.Contracts;
using Microsoft.Extensions.AI;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed class VerificationReviewTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record Fixture(WorkItemPlanningSpecification Planning, WorkItemDeliverySpecification Delivery,
        ArtifactDocument Artifact, WorkExecutionOutcomeV1 Outcome, string SourceText);

    [Theory, Trait("Category","AgentHarness")]
    [InlineData("verified")]
    [InlineData("wrong-revision")]
    [InlineData("changed-measurements")]
    public Task Submitted_run_is_checked_before_independent_review(string mode) => Review(mode);

    private sealed class LiveReviewFactAttribute : FactAttribute
    {
        public LiveReviewFactAttribute()
        {
            if (TestModelEndpoint.FromEnvironment("CSWEET_RECORD") is null)
                Skip = "Set CSWEET_RECORD_URL and CSWEET_RECORD_MODEL for synthetic review.";
        }
    }

    [LiveReviewFact, Trait("Category","AgentHarness")]
    public Task Live_Producer_reviews_the_versioned_measurements_despite_stale_author_prose() => Review("live");

    private static async Task Review(string mode)
    {
        // Exported from the QA AgentTestHost after a lost reply and restart.
        var path = Environment.GetEnvironmentVariable("CSWEET_RECORD_EXPORT")
            ?? Path.Combine(AppContext.BaseDirectory, "Fixtures", "verification-delivery.json");
        var fixture = JsonSerializer.Deserialize<Fixture>(await File.ReadAllTextAsync(path), Json)!;
        var installation = Guid.NewGuid();
        var document = fixture.Artifact;
        var revision = document.Revisions.Single();
        var source = fixture.Planning.ArtifactPackageDigest!.Members.Single();
        var approved = new ArtifactDocument(source.ArtifactId, "Input brief", "brief", "Accepted", source.AcceptedRevisionId,
            null, source.AcceptedRevisionId, null, null, [new(source.AcceptedRevisionId, 1, null, fixture.SourceText,
                source.Sha256, "Accepted", revision.CreatedAt, revision.CreatedAt, revision.CreatedAt)]);
        var assignment = JsonSerializer.Deserialize<WorkExecutionAssignment>("{}", Json)! with
        {
            StageKey = "quality", StageExecutionId = Guid.NewGuid(), AttemptId = Guid.NewGuid(), ExecutionId = Guid.NewGuid(),
            Scope = "Task", OrganizationId = Guid.NewGuid(), ItemId = document.OriginWorkItemId, BoardId = Guid.NewGuid(),
            SprintExecutionId = Guid.NewGuid(), SprintId = Guid.NewGuid(), PolicyRevisionId = Guid.NewGuid(),
            AgentInstallationId = installation, PlanningRevision = 1, AssignmentRevision = 4,
            Item = JsonSerializer.SerializeToElement(new { deliverySpecificationJson = JsonSerializer.Serialize(fixture.Delivery, Json) }),
            Input = JsonSerializer.SerializeToElement(new WorkExecutionInputV1(Guid.NewGuid(), Guid.NewGuid(), 1, fixture.Planning), Json),
            PriorOutcomes = [fixture.Outcome], Evidence = [new("input", "Approved brief", approved.Id.ToString())]
        };
        if (mode == "wrong-revision") document = document with { SubmittedRevisionId = Guid.NewGuid() };
        if (mode == "changed-measurements") document = document with { Revisions = [revision with
            { Content = revision.Content.Replace("event 7", "event 0", StringComparison.Ordinal) }] };
        int calls = 0;
        var runtime = new AgentTestRuntime()
            .RegisterCapability<WorkItemReference, WorkItem>(WorkItemCapabilities.Read, (_, _) =>
                Task.FromResult(JsonSerializer.Deserialize<WorkItem>("{}", Json)! with
                {
                    Id = assignment.TaskItemId, PlanningRevision = 1, Planning = fixture.Planning, Delivery = fixture.Delivery,
                    StageAssignments = [new("quality", "AgentInstallation", AgentInstallationId: installation)]
                }))
            .RegisterCapability<JsonElement, ArtifactDocument>(PlatformCapabilities.ArtifactRead, (r, _) =>
                Task.FromResult(r.GetProperty("artifactId").GetGuid() == approved.Id ? approved : document))
            .RegisterCapability<JsonElement, JsonElement>(PlatformCapabilities.LlmChatStream, async (r, token) =>
            {
                calls++;
                var messages = r.GetProperty("messages").EnumerateArray().Select(m =>
                    new ChatMessage(new ChatRole(m.GetProperty("role").GetString()!), m.GetProperty("text").GetString())).ToList();
                var prompt = string.Join("\n", messages.Select(m => m.Text));
                Assert.Contains("submitted-artifact", prompt);
                Assert.Contains("event 7", prompt);
                Assert.Contains(revision.Id.ToString(), prompt);
                Assert.Contains("QA cannot publish artifacts", prompt);
                Assert.Contains(approved.Id.ToString(), prompt);
                var text = JsonSerializer.Serialize(new { summary = "Verified the submitted record", findings = Array.Empty<string>(),
                    criteria = new[] { new { satisfied = true, evidence = "All seven event checks match their measured output." } } });
                if (mode == "live")
                {
                    using var client = TestModelEndpoint.FromEnvironment("CSWEET_RECORD")!.CreateChatClient();
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromMinutes(3));
                    var answer = await client.GetResponseAsync(messages, new ChatOptions { ResponseFormat = ChatResponseFormat.Json,
                        MaxOutputTokens = 8192, Instructions = r.TryGetProperty("instructions", out var s) ? s.GetString() : null }, deadline.Token);
                    text = answer.Text;
                    await LiveJudgmentTrace.RecordAsync("measurement",calls,r,text);
                }
                return JsonSerializer.SerializeToElement(new { role = "assistant", text });
            });
        var host = new AgentTestHost(new SpecialistAgent(), runtime, businessId: assignment.OrganizationId.ToString(),
            installationId: installation.ToString());
        var settings = new Dictionary<string, JsonElement> { ["llmProviderId"] = JsonSerializer.SerializeToElement(Guid.NewGuid()),
            ["llmModel"] = JsonSerializer.SerializeToElement("fixture") };
        var configured = await host.ApplyConfigurationAsync(new(installation, "1", settings, [.. settings.Keys], 1, new string('a',64)));
        Assert.True(configured.Succeeded, configured.Error);
        if (mode is "wrong-revision" or "changed-measurements")
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                host.ExecuteCapabilityAsync(WorkManagementCapabilityNames.ExecutionRun, assignment));
            Assert.Contains(mode == "wrong-revision" ? "submitted ticket revision" : "measured output", error.Message);
            Assert.Equal(0, calls);
            return;
        }
        var result = await host.ExecuteCapabilityAsync(WorkManagementCapabilityNames.ExecutionRun, assignment);
        Assert.True(result.Succeeded, result.Error);
        var verdict = result.Value!.Value.Deserialize<WorkExecutionOutcomeV1>(Json)!;
        Assert.True(verdict.OutcomeCode == "passed", verdict.Summary + " " + string.Join(" ", verdict.Diagnostics));
        Assert.Equal(revision.Id, verdict.Output.GetProperty("revisionId").GetGuid());
        Assert.Equal(revision.ContentSha256, verdict.Output.GetProperty("sha256").GetString());
        Assert.Equal(1, calls);
    }
}
