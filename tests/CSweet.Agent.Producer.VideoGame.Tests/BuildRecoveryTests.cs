using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.Agent.Testing;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame.Tests;

[Trait("Category", "AgentHarness")]
public sealed class BuildRecoveryTests
{
    [Theory]
    [InlineData(false, "repair")]
    [InlineData(true, "review")]
    public async Task CoordinateRepositoryRepairOnlyForCurrentDeclaration(bool changed, string action)
    {
        var failure = new PipelineFailure(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            new string('a', 40), ".csweet/pipeline.json", "12", "pipeline-declaration-missing", "Missing declaration", 0);
        var runtime = new AgentTestRuntime().RegisterCapability<ReadProjectPipeline, ProjectPipelineSnapshot>(
            ProjectPipelineCapabilities.Read, (request, _) => Task.FromResult(new ProjectPipelineSnapshot(request.WorkstreamId,
                [new(failure.RepositoryId, 1, "Active", null, ".") { Execution = new(changed ? "changed.json" : failure.RecipeKey) }],
                [new(failure.RunId, failure.RepositoryId, failure.CommitSha, "Task", "Failed", failure.BuildId, null, DateTimeOffset.UtcNow)],
                null, null, null, 1)));
        var result = await new AgentTestHost(new SpecialistAgent(), runtime).ExecuteCapabilityAsync(ProjectPipelineCapabilities.Coordinate,
            new CoordinatePipelineRecovery(failure.BoardId, failure, new("repair")));
        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(action, result.Value!.Value.GetProperty("action").GetString());
    }

    [Theory]
    [InlineData(false, 0, "retry", "retry")]
    [InlineData(false, 0, "repair", "repair")]
    [InlineData(false, 1, "retry", "review")]
    [InlineData(true, 0, "repair", "review")]
    public async Task VerifyCurrentCandidate(bool stale, int retry, string recommendation, string action)
    {
        var f = new PipelineFailure(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            new string('a', 40), "web", "12", "build-command-failed", "Command failed", retry);
        var runtime = new AgentTestRuntime().RegisterCapability<ReadProjectPipeline, ProjectPipelineSnapshot>(
            ProjectPipelineCapabilities.Read, (request, _) => Task.FromResult(new ProjectPipelineSnapshot(request.WorkstreamId,
                [new(f.RepositoryId, 1, "Active", new(Guid.NewGuid(), Guid.NewGuid(), f.RecipeKey, "web", JsonSerializer.SerializeToElement(new {})), null)],
                [new(f.RunId, f.RepositoryId, f.CommitSha, "QA", "Failed", stale ? Guid.NewGuid() : f.BuildId, null, DateTimeOffset.UtcNow)],
                null, null, null, 1)));
        var reply = await new AgentTestHost(new SpecialistAgent(), runtime).ExecuteCapabilityAsync(ProjectPipelineCapabilities.Coordinate,
            new CoordinatePipelineRecovery(f.BoardId, f, new(recommendation)));
        Assert.True(reply.Succeeded, reply.Error);
        Assert.Equal(action, reply.Value!.Value.GetProperty("action").GetString());
    }
}
