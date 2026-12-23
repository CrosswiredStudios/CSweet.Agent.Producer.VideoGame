using System.Text.Json;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame;

// Match only an accepted final-verification mutation on the current assignment. Never run a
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
        if (result.Diagnostics is ["development.verification_mutation"] &&
            result.Evidence is [{ Kind: "checkpoint", Value: { Length: 40 or 64 } digest }] && digest.All(Uri.IsHexDigit) &&
            result.Output.TryGetProperty("checkpoint", out var checkpoint) && checkpoint.ValueKind == JsonValueKind.String &&
            checkpoint.GetString() == digest && result.Output.TryGetProperty("sourceFingerprint", out var hash) &&
            hash.ValueKind == JsonValueKind.String && hash.GetString() is { Length: 64 } fingerprint && fingerprint.All(Uri.IsHexDigit) &&
            result.Output.TryGetProperty("assignmentRevision", out var revision) && revision.ValueKind == JsonValueKind.Number &&
            revision.TryGetInt64(out var observed) && observed == stage.AssignmentRevision)
            retained = $"{digest} source {fingerprint}";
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

    internal static bool LegacyValidation(WorkExecutionOutcomeV1 result, out string detail)
    {
        // Pre-upgrade agents emitted this fixed verifier envelope without a checkpoint reference.
        const string prefix = "A required check failed, so I couldn't verify that this work is ready.  " +
            "Please review the failing checks in the technical details and correct the cause. Then retry the ticket so I can run the checks again.  " +
            "### Technical details  - [application-validation-failed] ";
        detail = "";
        if (result.Evidence is not [] || result.Output.ValueKind != JsonValueKind.Object || result.Output.EnumerateObject().Any() ||
            result.Diagnostics is not [string message] || message != result.Summary ||
            !message.StartsWith(prefix, StringComparison.Ordinal)) return false;
        detail = message[prefix.Length..];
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
