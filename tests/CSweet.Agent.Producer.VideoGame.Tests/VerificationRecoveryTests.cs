using System.Text.Json;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed class VerificationRecoveryTests
{
    [Fact]
    public void Only_current_matching_first_attempt_can_resume()
    {
        var id = Guid.NewGuid();
        var digest = new string('a', 40);
        var outcome = new WorkExecutionOutcomeV1(id, Guid.NewGuid(), "Blocked", "blocked", "Saved",
            JsonSerializer.SerializeToElement(new { assignmentRevision = 8, checkpoint = digest, sourceFingerprint = new string('b', 64) }),
            [new("checkpoint", "Workspace", digest)], ["development.verification_mutation"]);
        var stage = new WorkStageExecutionResponse(id, "specialist-execution", "AgentExecution", 7, "Blocked",
            "AgentInstallation", null, Guid.NewGuid(), null, 1, "blocked", "Saved", null, null, DateTimeOffset.UtcNow)
            { AssignmentRevision = 8, MaximumAttempts = 3, LatestOutcome = outcome };
        var board = Guid.NewGuid();
        var run = Guid.NewGuid();
        RetryWorkStageExecutionRequest? Repair(WorkStageExecutionResponse current) => VerificationRecovery.Repair(board, run, current);
        Assert.Equal(8, Repair(stage)!.ExpectedAssignmentRevision);
        Assert.Null(Repair(stage with { AssignmentRevision = 9 }));
        Assert.Null(Repair(stage with { AttemptCount = 2 }));
        Assert.Null(Repair(stage with { MaximumAttempts = 1 }));
        Assert.Null(Repair(stage with { Status = "Running" }));
        Assert.Null(Repair(stage with { Id = Guid.NewGuid() }));
        Assert.Null(Repair(stage with { StageKey = "quality" }));
        Assert.Null(Repair(stage with { LatestOutcome = outcome with { Evidence = [new("checkpoint", "Workspace", new string('c', 40))] } }));
        Assert.Null(Repair(stage with { LatestOutcome = outcome with { Diagnostics = ["development.verification_mutation.exhausted"] } }));
        Assert.Null(Repair(stage with { LatestOutcome = outcome with { Diagnostics = ["application-validation-failed"] } }));
    }
}
