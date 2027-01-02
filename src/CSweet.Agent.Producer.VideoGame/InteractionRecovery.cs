using System.Text.Json;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    private const string InteractionSkill = "chromium-local-45s-v1";
    private sealed record InteractionReadiness(bool HasAllowance, string Description);
    private sealed record InteractionCapacity(string SourceCommitSha, int TimeoutSeconds, int OrdinaryRunsRemaining, bool CorrectionAvailable);

    private static bool InteractionGap(WorkItemPlanningSpecification? plan, EnvironmentReport report)
    {
        var required = WorkItemVerifications.InteractionCriteria(plan);
        return plan is not null && required.Count > 0 &&
            plan.Constraints?.Contains("Browser verification requires separate compute.") != true &&
            report.Criteria.Where(c => c.Unverifiable).All(c =>
                required.Any(i => i >= 0 && i < plan.AcceptanceCriteria.Count && plan.AcceptanceCriteria[i] == c.Criterion));
    }

    // A runner capability says how long a run can last. Only the stopped QA worker
    // can report whether any allowance remains on this source and stage.
    private static InteractionReadiness? InteractionFacts(WorkExecutionOutcomeV1 outcome, string commit)
    {
        const string runner = "The assigned local Chromium runner allows 45 seconds including startup and evidence capture. " +
            "The complete ordered journey must fit one normal session. No new budget or approval is granted. ";
        var facts = outcome.Evidence.Where(e => e.Kind == "qa-interaction-capacity").ToArray();
        if (facts.Length == 0) return new(false, runner + "The earlier worker did not record a remaining allowance. Keep the hold and identify the missing prerequisite.");
        if (facts is not [{ Name: InteractionSkill } receipt]) return null;
        try
        {
            var capacity = JsonSerializer.Deserialize<InteractionCapacity>(receipt.Value, AcceptanceJson);
            if (capacity is not { TimeoutSeconds: 45, OrdinaryRunsRemaining: >= 0 } || capacity.SourceCommitSha != commit) return null;
            if (capacity.OrdinaryRunsRemaining > 0)
                return new(true, runner + $"QA retained {capacity.OrdinaryRunsRemaining} ordinary runs.");
            return capacity.CorrectionAvailable
                ? new(true, runner + "Only the original measurement correction remains. It must retain the required assertions.")
                : null;
        }
        catch (JsonException) { return null; }
    }
}
