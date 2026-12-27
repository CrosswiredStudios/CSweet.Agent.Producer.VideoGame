using System.Text.Json;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame;

// Match only an accepted verification failure on the current assignment. Never run a
// command from the outcome or treat a user comment, shell diagnostic or wake as authorization.
internal static class VerificationRecovery
{
    internal static RetryWorkStageExecutionRequest? Repair(Guid board, Guid run, WorkStageExecutionResponse stage)
    {
        if (stage is not { Status: "Blocked", StageKey: "specialist-execution" or "development",
                StageType: "AgentExecution", PrincipalKind: "AgentInstallation", AgentInstallationId: { } worker,
                AssignmentRevision: > 0, AttemptCount: 1, MaximumAttempts: > 1,
                LatestOutcome: { Disposition: WorkExecutionDispositions.Blocked, OutcomeCode: "blocked" } result } ||
            worker == Guid.Empty || result.StageExecutionId != stage.Id || result.AttemptId == Guid.Empty ||
            result.Output.ValueKind != JsonValueKind.Object) return null;

        string retained;
        if (result.Diagnostics is ["development.verification_mutation"] && Checkpoint(stage, result) is { } saved)
            retained = saved;
        else if (LegacyMutation(result))
            retained = "retained by this assignment";
        else return null;

        return new(board, run, stage.Id, $"producer-verification-repair:{stage.Id:N}:{stage.AssignmentRevision}",
            $"Repair final verification from checkpoint {retained}\n" +
            "Keep the current work and acceptance criteria. A final check changed source or evidence. " +
            "Separate preparation from validation. Replace the mutating command with read-only assertions covering the same requirement. " +
            "For browser evidence use the SDK as the only writer of the generated block. Remove competing writers, derive any extra view " +
            "from that capture and prove agreement with a negative control. Preserve technical review and independent QA.")
            { ExpectedAssignmentRevision = stage.AssignmentRevision };
    }

    // Re-read the accepted result. A wake, a comment or an error excerpt cannot request a retry.
    internal static RetryWorkStageExecutionRequest? RepairValidation(Guid board, Guid run,
        WorkItemExecutionResponse item, WorkStageExecutionResponse stage)
    {
        if (stage is not { Status: "Blocked", StageKey: "specialist-execution" or "development",
                StageType: "AgentExecution", PrincipalKind: "AgentInstallation", AgentInstallationId: { } worker,
                AssignmentRevision: > 0, AttemptCount: > 0, RetryAt: null,
                LatestOutcome: { Disposition: WorkExecutionDispositions.Blocked, OutcomeCode: "blocked" } result } ||
            worker == Guid.Empty || stage.AttemptCount >= stage.MaximumAttempts ||
            item.Status != "Blocked" || item.CurrentStageKey != stage.StageKey || item.Traversal != stage.Traversal ||
            result.StageExecutionId != stage.Id || result.AttemptId == Guid.Empty ||
            result.Output.ValueKind != JsonValueKind.Object) return null;

        // The older browser verifier did not resolve declared output identities. Only
        // revisit that generation once, with a retained checkpoint and budget left.
        if (stage.AttemptCount == 2 && result.Diagnostics is ["development.validation_failed.exhausted"] &&
            !result.Output.TryGetProperty("browserOutputResolution", out _) &&
            Checkpoint(stage, result) is { } checkpoint && LegacyBrowserSubmission(result.Summary))
            return new(board, run, stage.Id, $"producer-browser-output-recheck:{stage.Id:N}:{stage.AssignmentRevision}",
                $"Repair failed validation from checkpoint {checkpoint}\nRecheck declared browser output IDs. " +
                "Inspect the retained feature and pipeline declarations. Use the physical build directory for the SDK capture. " +
                "Keep all acceptance checks, technical review and independent QA.")
                { ExpectedAssignmentRevision = stage.AssignmentRevision };

        string retained;
        if (result.Diagnostics is ["development.validation_failed"] && Checkpoint(stage, result) is { } saved)
            retained = saved;
        else if (LegacyValidation(result, out var detail) && IsFailedCheck(detail) &&
                 !LegacyMutation(result) && !BrowserRecordRecovery.LegacyMismatch(result))
            retained = "retained by this assignment";
        else return null;

        // One manager intervention per assignment, even if the worker is still on the old version.
        return new(board, run, stage.Id, $"producer-validation-repair:{stage.Id:N}:{stage.AssignmentRevision}",
            $"Repair failed validation from checkpoint {retained}\n" +
            "Resume the saved work. Inspect the failed check and its inputs, identify the cause and make a focused correction. " +
            "Keep all acceptance criteria and required checks. Reverify before submitting for technical review and independent QA.")
            { ExpectedAssignmentRevision = stage.AssignmentRevision };
    }

    private static bool LegacyBrowserSubmission(string summary)
    {
        // Only this agent-owned verifier envelope, never a project command's output.
        const string prefix = "The check still fails after a directed repair. ### Technical details";
        const string check = "- [application-validation-failed] browser submission exited -1: Bind ";
        if (!summary.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var detail = summary.AsSpan(prefix.Length).TrimStart();
        return detail.StartsWith(check, StringComparison.Ordinal) &&
            detail.Contains(" to exactly one browser output.", StringComparison.Ordinal) &&
            !detail[check.Length..].Contains(" - [", StringComparison.Ordinal);
    }

    private static bool IsFailedCheck(string detail)
    {
        var separator = detail.IndexOf(" exited ", StringComparison.Ordinal);
        if (separator <= 0 || detail.Contains(" - [", StringComparison.Ordinal)) return false;
        var exit = detail.AsSpan(separator + " exited ".Length);
        var end = exit.IndexOf(": ", StringComparison.Ordinal);
        return end > 0 && exit.Length > end + 2 && int.TryParse(exit[..end], out var code) && code != 0;
    }

    private static string? Checkpoint(WorkStageExecutionResponse stage, WorkExecutionOutcomeV1 result)
    {
        if (result.Evidence is [{ Kind: "checkpoint", Value: { Length: 40 or 64 } digest }] && digest.All(Uri.IsHexDigit) &&
            result.Output.TryGetProperty("checkpoint", out var checkpoint) && checkpoint.ValueKind == JsonValueKind.String &&
            checkpoint.GetString() == digest && result.Output.TryGetProperty("sourceFingerprint", out var hash) &&
            hash.ValueKind == JsonValueKind.String && hash.GetString() is { Length: 64 } fingerprint && fingerprint.All(Uri.IsHexDigit) &&
            result.Output.TryGetProperty("assignmentRevision", out var revision) && revision.ValueKind == JsonValueKind.Number &&
            revision.TryGetInt64(out var observed) && observed == stage.AssignmentRevision)
            return $"{digest} source {fingerprint}";
        return null;
    }

    internal static bool LegacyValidation(WorkExecutionOutcomeV1 result, out string detail)
    {
        // Pre-upgrade agents emitted this fixed verifier envelope without a checkpoint reference.
        const string prefix = "A required check failed, so I couldn't verify that this work is ready.  " +
            "Please review the failing checks in the technical details and correct the cause. Then retry the ticket so I can run the checks again.  " +
            "### Technical details  - [application-validation-failed] ";
        detail = "";
        // Sanitizing two newlines produces two spaces on Unix and four on Windows.
        var windows = prefix.Replace("  ", "    ", StringComparison.Ordinal);
        if (result.Evidence is not [] || result.Output.ValueKind != JsonValueKind.Object || result.Output.EnumerateObject().Any() ||
            result.Diagnostics is not [string message] || message != result.Summary) return false;
        if (message.StartsWith(prefix, StringComparison.Ordinal)) detail = message[prefix.Length..];
        else if (message.StartsWith(windows, StringComparison.Ordinal)) detail = message[windows.Length..];
        else return false;
        return true;
    }

    private static bool LegacyMutation(WorkExecutionOutcomeV1 result)
    {
        const string suffix = " exited -1: This check rewrote source or evidence during final verification. " +
            "Keep the generated output and use a read-only validation on it, or direct fresh captures to temporary storage.";
        return LegacyValidation(result, out var detail) && detail.Length > suffix.Length &&
            detail.EndsWith(suffix, StringComparison.Ordinal) &&
            !detail[..^suffix.Length].Contains(" exited ", StringComparison.Ordinal);
    }
}
