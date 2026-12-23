using System.Text.Json;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed class BrowserRecordRecoveryTests
{
    [Fact]
    public void Integration_repair_requires_the_current_platform_result_and_a_matching_author_checkpoint()
    {
        var now = DateTimeOffset.UtcNow;
        var digest = new string('d', 64);
        var id = Guid.NewGuid();
        var stopped = new WorkExecutionOutcomeV1(id, Guid.NewGuid(), "Blocked", "blocked", "Conflict",
            JsonSerializer.SerializeToElement(new { checkpoint = digest, assignmentRevision = 8 }),
            [new("checkpoint", "Retained workspace", digest)], ["development.integration_unresolved"]);
        var author = new WorkStageExecutionResponse(id, "development", "AgentExecution", 7, "Blocked",
            "AgentInstallation", null, Guid.NewGuid(), null, 1, "blocked", "Conflict", "Conflict", null, now)
            { AssignmentRevision = 8, MaximumAttempts = 2, LatestOutcome = stopped };
        var mergeId = Guid.NewGuid();
        var conflict = new WorkExecutionOutcomeV1(mergeId, Guid.NewGuid(), "Completed", "integration_conflicts", "Prepared",
            JsonSerializer.SerializeToElement(new { repositoryId = Guid.NewGuid(), publicationId = Guid.NewGuid(),
                assignmentRevision = 7, sourceCommitSha = new string('a', 40), targetCommitSha = new string('b', 40),
                reworkCommitSha = new string('c', 40), conflictPaths = new[] { "bootstrap.ts" } }), [], []);
        var merge = new WorkStageExecutionResponse(mergeId, "task-integration", "TrustedPlatformAction", 6, "Completed",
            "PlatformAction", null, null, HierarchicalWorkflows.TaskIntegrationAction, 1, "integration_conflicts",
            "Prepared", null, null, now) { LatestOutcome = conflict };
        var board = Guid.NewGuid();
        var run = Guid.NewGuid();
        RetryWorkStageExecutionRequest? Repair(WorkStageExecutionResponse current, WorkStageExecutionResponse prior) =>
            IntegrationRecovery.Repair(board, run, new(Guid.NewGuid(), Guid.NewGuid(), "TASK", "development", 7,
                "Blocked", "Conflict", [prior, current], now), current);
        Assert.Equal(8, Repair(author, merge)!.ExpectedAssignmentRevision);
        Assert.Null(Repair(author with { AttemptCount = 2 }, merge));
        Assert.Null(Repair(author with { AssignmentRevision = 9 }, merge));
        Assert.Null(Repair(author with { LatestOutcome = stopped with { Evidence = [] } }, merge));
        Assert.Null(Repair(author with { LatestOutcome = stopped with { Diagnostics = ["development.integration_unresolved.exhausted"] } }, merge));
        Assert.Null(Repair(author with { PrincipalKind = "Human" }, merge));
        Assert.Null(Repair(author, merge with { Traversal = 5 }));
        Assert.Null(Repair(author, merge with { StageType = "AgentExecution" }));
        Assert.Null(Repair(author, merge with { LatestOutcome = conflict with { Output = JsonSerializer.SerializeToElement(new {}) } }));
    }

    [Fact]
    public void Only_a_current_second_stop_with_two_verified_targets_gets_one_stable_repair()
    {
        const string message = "A required check failed, so I couldn't verify that this work is ready.  Please review the failing checks in the technical details and correct the cause. Then retry the ticket so I can run the checks again.  ### Technical details  - [application-validation-failed] node tests/verify-observations.mjs exited 1: OBSERVATION RECORD CHECK FAILED: - Observed run must be the harness fixture build (fixture-passing scenario) - Observed run must not be the site build (neon-arena-shell scenario); regenerate from fixture/ instead of index.html - Observed run must list the fixture emitted events (fixture-result) - Observed run must not contain site-shell events (canvas-inspected, arena-sampled)";
        var now = DateTimeOffset.UtcNow;
        var board = Guid.NewGuid();
        var run = Guid.NewGuid();
        var id = Guid.NewGuid();
        var blocked = new WorkExecutionOutcomeV1(id, Guid.NewGuid(), "Blocked", "blocked", message,
            JsonSerializer.SerializeToElement(new { }), [], [message]);
        var stage = new WorkStageExecutionResponse(id, "specialist-execution", "AgentExecution", 7, "Blocked",
            "AgentInstallation", null, Guid.NewGuid(), null, 2, "blocked", message, message, null, now)
            { AssignmentRevision = 8, MaximumAttempts = 3, LatestOutcome = blocked };
        var previousId = Guid.NewGuid();
        var sha = new string('a', 40);
        var author = new WorkExecutionOutcomeV1(previousId, Guid.NewGuid(), "Completed", "code-published", "Records",
            JsonSerializer.SerializeToElement(new { repositoryId = Guid.NewGuid(), commitSha = sha, validations = new[] {
                new { command = "node .csweet/browser-scenarios.cjs web --record ui.md", succeeded = true, exitCode = 0 },
                new { command = "node .csweet/browser-scenarios.cjs sample --record test.md", succeeded = true, exitCode = 0 }
            } }), [new("commit", "Commit", sha)], []);
        var prior = stage with { Id = previousId, Traversal = 6, Status = "Completed", LastOutcomeCode = "code-published",
            LatestOutcome = author };
        var item = new WorkItemExecutionResponse(Guid.NewGuid(), Guid.NewGuid(), "TASK", stage.StageKey, 7,
            "Blocked", message, [prior, stage], now);
        RetryWorkStageExecutionRequest? Repair(WorkStageExecutionResponse current) =>
            BrowserRecordRecovery.Repair(board, run, item, current);
        var request = Assert.IsType<RetryWorkStageExecutionRequest>(Repair(stage));
        Assert.Equal(8, request.ExpectedAssignmentRevision);
        Assert.Equal(request.IdempotencyKey, Repair(stage)!.IdempotencyKey);
        Assert.DoesNotContain("verify-observations", request.Reason);
        Assert.Null(Repair(stage with { MaximumAttempts = 2 }));
        Assert.Null(Repair(stage with { AttemptCount = 1 }));
        Assert.Null(Repair(stage with { AttemptCount = 3, MaximumAttempts = 4 }));
        Assert.Null(Repair(stage with { RetryAt = now.AddMinutes(2) }));
        Assert.Null(Repair(stage with { Traversal = 6 }));
        Assert.Null(Repair(stage with { Status = "Running" }));
        Assert.Null(Repair(stage with { StageKey = "quality" }));
        Assert.Null(Repair(stage with { AssignmentRevision = 0 }));
        Assert.Null(Repair(stage with { LatestOutcome = blocked with { StageExecutionId = Guid.NewGuid() } }));
        Assert.Null(Repair(stage with { LatestOutcome = blocked with { Diagnostics = ["application-validation-failed"] } }));
        var other = message.Split(" - Observed run")[0] + " - Missing file";
        Assert.Null(Repair(stage with { LatestOutcome = blocked with { Diagnostics = [other], Summary = other } }));
        Assert.Null(BrowserRecordRecovery.Repair(board, run, item with { Stages = [stage] }, stage));
        Assert.Null(BrowserRecordRecovery.Repair(board, run, item with {
            Stages = [prior with { LatestOutcome = author with { Evidence = [] } }, stage] }, stage));
    }
}
