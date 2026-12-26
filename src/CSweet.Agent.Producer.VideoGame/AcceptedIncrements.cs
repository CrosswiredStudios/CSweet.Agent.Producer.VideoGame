using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    // A superseded plan owns the Story scopes. Only its accepted successor supplies
    // the release receipt. Keep both identities intact for coverage and staffing.
    internal static IEnumerable<(WorkDeliveryPlanResponse Scope, WorkDeliveryPlanResponse Receipt)> AcceptedIncrements(
        IReadOnlyList<WorkDeliveryPlanResponse> plans, DateTimeOffset? cutoff = null)
    {
        var history = plans.Where(p => !cutoff.HasValue || p.UpdatedAt <= cutoff).ToLookup(p => p.Id);
        foreach (var original in history.SelectMany(group => group))
        {
            var current = original;
            var seen = new HashSet<Guid>();
            while (current.Status == "Cancelled" && seen.Add(current.Id) &&
                   AcceptedSuccessor(current, history) is { } next)
                current = next;
            if (current.Status == "Completed")
                yield return (original, current);
        }
    }

    private static WorkDeliveryPlanResponse? AcceptedSuccessor(WorkDeliveryPlanResponse plan,
        ILookup<Guid, WorkDeliveryPlanResponse> history)
    {
        if (plan.Executions is not { Count: > 0 } executions ||
            executions.Any(e => e.Status is not ("Completed" or "Superseded")) ||
            executions.Where(e => e.Scope == WorkExecutionScopes.Release).ToArray() is not
                [{ Status: "Superseded", Candidate: { } prior } release]) return null;

        if (plan.Corrections.Where(c => c.ExecutionId == release.Id).ToArray() is not
                [{ Status: "Completed", FollowUpPlanId: Guid successor, FindingIds.Count: > 0 } link] ||
            link.BoardId != release.BoardId || link.CandidateDigest != prior.Digest ||
            link.OwnerOrganizationUserId != plan.ManagerOrganizationUserId ||
            plan.Findings.Any(f => f.Status != "Resolved") ||
            link.FindingIds.Any(id => !plan.Findings.Any(f => f.Id == id && f.ExecutionId == release.Id &&
                f.CandidateDigest == prior.Digest && !string.IsNullOrWhiteSpace(f.ResolutionEvidence)))) return null;

        return history[successor].ToArray() is [var next] && next.WorkstreamId == plan.WorkstreamId &&
            next.ManagerOrganizationUserId == plan.ManagerOrganizationUserId &&
            next.Executions?.Any(e => e.BoardId == release.BoardId && e.Scope == WorkExecutionScopes.Release &&
                e.Status is "Completed" or "Superseded" && e.Candidate != null) == true ? next : null;
    }
}
