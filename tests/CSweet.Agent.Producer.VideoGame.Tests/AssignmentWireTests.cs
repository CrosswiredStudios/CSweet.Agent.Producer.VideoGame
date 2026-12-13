using CSweet.Agent.SDK;
using CSweet.Agent.Testing;
using System.Text.Json;
using CSweet.WorkManagement.Contracts;
using CrosswiredStudios.VideoGame.AgentKit;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed class AssignmentWireTests
{
    [Theory, Trait("Category", "AgentHarness")]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    [InlineData(false, 2)]
    public async Task Specialist_accepts_initial_and_later_traversals_and_persists_exact_inputs(bool camelCase, int traversal)
    {
        var digest = new string('a', 64);
        var members = new[] { new ArtifactPackageMemberDigest(Guid.NewGuid(), Guid.NewGuid(), "brief", digest) };
        var package = Guid.NewGuid();
        var input = new WorkExecutionInputV1(Guid.NewGuid(), Guid.NewGuid(), 1,
            new WorkItemPlanningSpecification(["Move"], ["Moves"], [])
            {
                DelegationRecommendations = [new("specialist-execution", "game-producer", ["work.execution.run"], null, true, "Engineering")],
                ArtifactPackageDigest = new(package, 1, ArtifactPackageDigestCalculator.Calculate(package, 1, members), DateTimeOffset.UtcNow, members)
            })
        {
            AssignmentRequirements = new("game-producer", [], [], ["work.execution.run"]),
            AssignmentSelection = new(Guid.NewGuid(), 1, digest, [], digest, DateTimeOffset.UtcNow)
        };
        var assignment = JsonSerializer.Deserialize<WorkExecutionAssignment>("{}")! with
        {
            Item = JsonSerializer.SerializeToElement(new { }), PriorOutcomes = [], Evidence = [], Scope = "Task", PolicyRevisionId = Guid.NewGuid(),
            SprintExecutionId = Guid.NewGuid(), ExecutionId = Guid.NewGuid(), StageExecutionId = Guid.NewGuid(), AttemptId = Guid.NewGuid(),
            OrganizationId = Guid.NewGuid(), BoardId = Guid.NewGuid(), SprintId = Guid.NewGuid(), ItemId = Guid.NewGuid(),
            AssignmentRevision = 1, Traversal = traversal, Attempt = 1, Deadline = DateTimeOffset.UtcNow.AddMinutes(5), StageKey = "specialist-execution",
            Input = JsonSerializer.SerializeToElement(input, new JsonSerializerOptions(camelCase ? JsonSerializerDefaults.Web : JsonSerializerDefaults.General))
        };
        var result = SpecialistAssignmentValidator.Validate(assignment, "game-producer");
        Assert.Throws<ArgumentException>(() => SpecialistAssignmentValidator.Validate(assignment with { Traversal = -1 }, "game-producer"));
        Assert.Throws<ArgumentException>(() => SpecialistAssignmentValidator.Validate(assignment with { AssignmentRevision = 0 }, "game-producer"));
        Assert.Throws<ArgumentException>(() => SpecialistAssignmentValidator.Validate(assignment with { Attempt = 0 }, "game-producer"));
        Assert.Equal(input.WorkstreamId, result.WorkstreamId);
        Assert.Equal(input.Planning!.ArtifactPackageDigest!.Sha256, result.Planning!.ArtifactPackageDigest!.Sha256);
        Assert.Throws<UnauthorizedAccessException>(() => SpecialistAssignmentValidator.Validate(assignment, "game-engineer"));

        AgentOperatingStateResponse? saved = null;
        var runtime = new AgentTestRuntime()
            .RegisterCapability<AgentOperatingStateReadRequest, AgentOperatingStateReadResponse>(PlatformCapabilities.AgentOperatingStateRead,
                (_, _) => Task.FromResult(new AgentOperatingStateReadResponse(saved)))
            .RegisterCapability<AgentOperatingStateWriteRequest, AgentOperatingStateResponse>(PlatformCapabilities.AgentOperatingStateWrite, (r, _) =>
            {
                var now = DateTimeOffset.UtcNow;
                saved = new(Guid.NewGuid(), r.StateKey, r.SchemaId, r.SchemaVersion, r.Status, r.SourceRevisions,
                    r.ConditionCodes, r.DecisionFingerprint, r.OpenCommitmentCorrelations, r.AttentionReviewId, r.Payload, 1, now, now);
                return Task.FromResult(saved);
            })
            .RegisterCapability<CommentOnWorkItemRequest, WorkItemComment>(WorkItemCapabilities.Comment,
                (_, _) => throw new OperationCanceledException("Stop after durable pickup"));
        var host = new AgentTestHost(new SpecialistAgent(), runtime, businessId: assignment.OrganizationId.ToString());
        try { await host.ExecuteCapabilityAsync(WorkManagementCapabilityNames.ExecutionRun, assignment); }
        catch (OperationCanceledException e) when (e.Message == "Stop after durable pickup") { }
        Assert.NotNull(saved);
        var state = saved.Payload.Deserialize<SpecialistOperatingState>(JsonSerializerOptions.Web)!;
        Assert.Equal("InProgress", state.Status);
        Assert.Equal(assignment.AttemptId, state.AttemptId);
        Assert.Equal(assignment.StageExecutionId, state.StageExecutionId);
        Assert.Equal(digest, state.ExactInputDigests[members[0].AcceptedRevisionId]);
    }
}
