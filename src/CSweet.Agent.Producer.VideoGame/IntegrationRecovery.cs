using CSweet.WorkManagement.Contracts;
using System.Text.Json;

namespace CSweet.Agent.Producer.VideoGame;

/// <summary>One repair of a stopped author on an existing platform-produced conflict workspace.</summary>
internal static class IntegrationRecovery
{
    private sealed record Merge(Guid PublicationId, Guid RepositoryId, long AssignmentRevision,
        string SourceCommitSha, string TargetCommitSha, string ReworkCommitSha, string[] ConflictPaths);

    internal static RetryWorkStageExecutionRequest? Repair(Guid board, Guid run, WorkItemExecutionResponse item,
        WorkStageExecutionResponse stage)
    {
        if (item.Status != "Blocked" || item.CurrentStageKey != stage.StageKey || item.Traversal != stage.Traversal ||
            stage is not { Status: "Blocked", StageKey: "development" or "specialist-execution", Traversal: > 0,
                StageType: "AgentExecution", PrincipalKind: "AgentInstallation", AgentInstallationId: { } worker,
                AssignmentRevision: > 1, AttemptCount: > 0, RetryAt: null, LastOutcomeCode: "blocked",
                LatestOutcome: { Disposition: WorkExecutionDispositions.Blocked, OutcomeCode: "blocked" } stopped } ||
            worker == Guid.Empty || stage.AttemptCount >= stage.MaximumAttempts || stopped.StageExecutionId != stage.Id ||
            stopped.AttemptId == Guid.Empty || !Correctable(stopped, stage.AssignmentRevision)) return null;

        var previous = item.Stages.Where(x => x.Traversal == stage.Traversal - 1 && x.StageKey == "task-integration").ToArray();
        if (previous is not [{ Status: "Completed", StageType: "TrustedPlatformAction", PrincipalKind: "PlatformAction",
                PlatformAction: HierarchicalWorkflows.TaskIntegrationAction,
                LastOutcomeCode: "integration_conflicts", LatestOutcome: { Disposition: WorkExecutionDispositions.Completed,
                    OutcomeCode: "integration_conflicts", Output.ValueKind: JsonValueKind.Object } prior }] ||
            prior.StageExecutionId != previous[0].Id || prior.AttemptId == Guid.Empty) return null;
        Merge? merge;
        try { merge = prior.Output.Deserialize<Merge>(JsonSerializerOptions.Web); }
        catch (JsonException) { return null; }
        if (merge is not { ConflictPaths.Length: > 0 and <= 256 } || merge.ConflictPaths.Any(string.IsNullOrWhiteSpace) ||
            merge.AssignmentRevision != stage.AssignmentRevision - 1 ||
            merge.PublicationId == Guid.Empty || merge.RepositoryId == Guid.Empty ||
            !Commit(merge.SourceCommitSha) || !Commit(merge.TargetCommitSha) || !Commit(merge.ReworkCommitSha) ||
            merge.SourceCommitSha == merge.TargetCommitSha || merge.SourceCommitSha == merge.ReworkCommitSha ||
            merge.TargetCommitSha == merge.ReworkCommitSha) return null;

        return new(board, run, stage.Id, $"producer-integration-repair:{stage.Id:N}:{stage.AssignmentRevision}",
            "Resume retained integration repair\nPreserve both inputs and completed edits. Resolve remaining conflicts, " +
            "regenerate generated records from their own targets, verify both features and interactions, then submit " +
            "for fresh independent review and QA. Ask the accountable owner about incompatible requirements.")
            { ExpectedAssignmentRevision = stage.AssignmentRevision };
    }

    private static bool Commit(string? value) => value is { Length: 40 or 64 } && value.All(Uri.IsHexDigit);

    private static bool Correctable(WorkExecutionOutcomeV1 stopped, long revision)
    {
        if (stopped.Diagnostics is ["development.integration_unresolved"])
            return stopped.Evidence is [{ Kind: "checkpoint", Value: { } digest }] && Commit(digest) &&
                stopped.Output.ValueKind == JsonValueKind.Object &&
                stopped.Output.TryGetProperty("checkpoint", out var value) && value.ValueKind == JsonValueKind.String &&
                value.GetString() == digest && stopped.Output.TryGetProperty("assignmentRevision", out var version) &&
                version.ValueKind == JsonValueKind.Number && version.TryGetInt64(out var observed) && observed == revision;
        if (stopped.Diagnostics is not [string message] || message != stopped.Summary) return false;
        if (stopped.Evidence is [] && stopped.Output.ValueKind == JsonValueKind.Object && !stopped.Output.EnumerateObject().Any() &&
            message.EndsWith("Resolve every integration conflict marker before publishing the replacement candidate.",
                StringComparison.Ordinal)) return true;
        return VerificationRecovery.LegacyValidation(stopped, out var detail) &&
            (detail.Contains("conflict marker", StringComparison.OrdinalIgnoreCase) ||
             detail.Contains("<<<<<<< ", StringComparison.Ordinal) ||
             detail.Contains("OBSERVATION RECORD CHECK FAILED", StringComparison.Ordinal) ||
             detail.Contains("SDK capture must contain", StringComparison.Ordinal));
    }
}
