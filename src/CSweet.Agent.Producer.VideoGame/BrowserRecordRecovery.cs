using System.Text.Json;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame;

/// <summary>One bounded upgrade repair for an accepted, cross-target observation failure.</summary>
internal static class BrowserRecordRecovery
{
    private sealed record Receipt(string Command, bool Succeeded, int ExitCode);
    private sealed record Publication(Guid RepositoryId, string CommitSha, Receipt[] Validations);

    internal static RetryWorkStageExecutionRequest? Repair(Guid board, Guid run, WorkItemExecutionResponse item,
        WorkStageExecutionResponse stage)
    {
        if (stage is not { Status: "Blocked", StageKey: "specialist-execution" or "development",
                StageType: "AgentExecution", PrincipalKind: "AgentInstallation", AgentInstallationId: { } worker,
                AssignmentRevision: > 0, AttemptCount: 2, MaximumAttempts: > 2, RetryAt: null,
                LatestOutcome: { Disposition: WorkExecutionDispositions.Blocked, OutcomeCode: "blocked" } outcome } ||
            worker == Guid.Empty || item.Status != "Blocked" || item.CurrentStageKey != stage.StageKey ||
            item.Traversal != stage.Traversal || outcome.StageExecutionId != stage.Id || outcome.AttemptId == Guid.Empty ||
            !LegacyMismatch(outcome)) return null;

        // The developer checks the repository and actual workspace base again on pickup.
        var previous = item.Stages.Where(s => s.StageKey == stage.StageKey && s.Traversal < stage.Traversal)
            .MaxBy(s => s.Traversal);
        if (previous is not { Status: "Completed", LatestOutcome: { Disposition: WorkExecutionDispositions.Completed,
                OutcomeCode: "code-published" } accepted } || accepted.StageExecutionId != previous.Id ||
            !SeparateOutputs(accepted)) return null;

        return new(board, run, stage.Id, $"producer-browser-record-repair:{stage.Id:N}:{stage.AssignmentRevision}",
            "Repair browser record targets from the retained assignment\n" +
            "Preserve the assignment and acceptance criteria. Use the assigned base publication's separate SDK targets. " +
            "Verify each refreshed record read-only against its own entry point. Preserve the negative controls, technical review and independent QA.")
            { ExpectedAssignmentRevision = stage.AssignmentRevision };
    }

    // Older agents returned only a fixed validation envelope. Never pass a command or prose from it to a worker.
    internal static bool LegacyMismatch(WorkExecutionOutcomeV1 outcome)
    {
        const string failure = " exited 1: OBSERVATION RECORD CHECK FAILED: - Observed run must be the ";
        if (!VerificationRecovery.LegacyValidation(outcome, out var detail)) return false;
        var end = detail.IndexOf(failure, StringComparison.Ordinal);
        return end > 0 && !detail[..end].Contains(" exited ", StringComparison.Ordinal) &&
            detail[end..].Contains(" - Observed run must not be the ", StringComparison.Ordinal) &&
            detail[end..].Contains(" - Observed run must list the ", StringComparison.Ordinal) &&
            detail[end..].Contains(" - Observed run must not contain ", StringComparison.Ordinal);
    }

    private static bool SeparateOutputs(WorkExecutionOutcomeV1 accepted)
    {
        if (accepted.Output.ValueKind != JsonValueKind.Object) return false;
        Publication? prior;
        try { prior = accepted.Output.Deserialize<Publication>(JsonSerializerOptions.Web); }
        catch (JsonException) { return false; }
        if (prior?.CommitSha is not { Length: 40 or 64 } sha || !sha.All(Uri.IsHexDigit) ||
            prior.RepositoryId == Guid.Empty || prior.Validations is null ||
            accepted.Evidence?.Any(e => e.Kind == "commit" && e.Value == sha) != true) return false;
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var check in prior.Validations)
        {
            if (check is null || !WorkItemVerifications.IsBrowserScenariosReceipt(check.Command, check.Succeeded, check.ExitCode)) continue;
            var target = check.Command.Split(' ', StringSplitOptions.RemoveEmptyEntries)[2];
            foreach (var path in WorkItemVerifications.ScenarioRecords(check.Command))
                if (!owners.TryAdd(path, target) && owners[path] != target) return false;
        }
        return owners.Values.Distinct(StringComparer.Ordinal).Skip(1).Any();
    }
}
