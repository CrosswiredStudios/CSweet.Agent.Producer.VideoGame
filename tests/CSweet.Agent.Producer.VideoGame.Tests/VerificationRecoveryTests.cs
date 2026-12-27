using System.Text.Json;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed class VerificationRecoveryTests
{
    [Fact]
    public void Validation_repair_is_bound_to_one_active_assignment_and_its_remaining_budget()
    {
        var id = Guid.NewGuid();
        var digest = new string('b', 64);
        var outcome = new WorkExecutionOutcomeV1(id, Guid.NewGuid(), "Blocked", "blocked", "Untrusted check output",
            JsonSerializer.SerializeToElement(new { assignmentRevision = 8, checkpoint = digest, sourceFingerprint = new string('c', 64) }),
            [new("checkpoint", "Workspace", digest)], ["development.validation_failed"]);
        var stage = new WorkStageExecutionResponse(id, "development", "AgentExecution", 7, "Blocked",
            "AgentInstallation", null, Guid.NewGuid(), null, 1, "blocked", "Saved", null, null, DateTimeOffset.UtcNow)
            { AssignmentRevision = 8, MaximumAttempts = 3, LatestOutcome = outcome };
        var item = new WorkItemExecutionResponse(Guid.NewGuid(), Guid.NewGuid(), "TASK", stage.StageKey, 7,
            "Blocked", "Saved", [stage], DateTimeOffset.UtcNow);
        var board = Guid.NewGuid();
        var run = Guid.NewGuid();
        RetryWorkStageExecutionRequest? Repair(WorkStageExecutionResponse current) =>
            VerificationRecovery.RepairValidation(board, run, item, current);
        var request = Assert.IsType<RetryWorkStageExecutionRequest>(Repair(stage));
        Assert.Equal(request.IdempotencyKey, Repair(stage with { AttemptCount = 2 })!.IdempotencyKey);
        Assert.DoesNotContain(outcome.Summary, request.Reason);
        Assert.Null(Repair(stage with { MaximumAttempts = 1 }));
        Assert.Null(Repair(stage with { AssignmentRevision = 9 }));
        Assert.Null(Repair(stage with { Traversal = 8 }));
        Assert.Null(Repair(stage with { RetryAt = DateTimeOffset.UtcNow }));
        Assert.Null(Repair(stage with { PrincipalKind = "Human" }));
        Assert.Null(Repair(stage with { Id = Guid.NewGuid() }));
        Assert.Null(Repair(stage with { LatestOutcome = outcome with { Evidence = [] } }));
        var legacy = outcome with {
            Diagnostics = ["development.validation_failed.exhausted"],
            Summary = "The check still fails after a directed repair. ### Technical details    - [application-validation-failed] browser submission exited -1: Bind proof.md to exactly one browser output. Retain its binding to docs."
        };
        var stopped = stage with { AttemptCount = 2, LatestOutcome = legacy };
        var upgrade = Assert.IsType<RetryWorkStageExecutionRequest>(Repair(stopped));
        Assert.NotEqual(request.IdempotencyKey, upgrade.IdempotencyKey);
        Assert.Equal(upgrade.IdempotencyKey, Repair(stopped)!.IdempotencyKey);
        Assert.DoesNotContain("proof.md", upgrade.Reason);
        Assert.Null(Repair(stopped with { MaximumAttempts = 2 }));
        Assert.Null(Repair(stopped with { AttemptCount = 3, MaximumAttempts = 5 }));
        Assert.Null(Repair(stopped with { AssignmentRevision = 9 }));
        Assert.Null(Repair(stopped with { LatestOutcome = legacy with { Summary = legacy.Summary.Replace("browser submission", "npm test") } }));
        Assert.Null(Repair(stopped with { LatestOutcome = legacy with { Output = JsonSerializer.SerializeToElement(new {
            assignmentRevision = 8, checkpoint = digest, sourceFingerprint = new string('c', 64), browserOutputResolution = 1 }) } }));
        foreach (var diagnostic in new[] { "development.validation_failed.exhausted", WorkExecutionDiagnostics.DecisionRequired,
                     "application-validation-failed", "missing-runtime", "internet-permission-denied" })
            Assert.Null(Repair(stage with { LatestOutcome = outcome with { Diagnostics = [diagnostic] } }));
    }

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
