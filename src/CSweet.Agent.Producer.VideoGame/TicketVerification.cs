using CSweet.Agent.SDK.VideoGame.Contracts;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame;

/// <summary>
/// Records a plan's per-task browser choice on the ticket, where the engineer binds it, the technical reviewer checks it
/// and QA reproduces it. Super Awesome Games (2026-11-10): without one shared declaration each role read different text.
/// </summary>
internal static class TicketVerification
{
    internal static void OrderBuildConsumers(List<GameProposedWorkItemV1> proposals,
        string ownerKey, Func<string, bool> retained)
    {
        var web = proposals.Where(x => x.BrowserVerification is GameBrowserVerification.Canvas or GameBrowserVerification.Page &&
            SpecialistAgent.ProposalDeliveryKind(x.AccountableRoleKey) == "Code").ToArray();
        if (web.FirstOrDefault(x => x.ProposalKey == ownerKey) is not { ParentProposalKey: not null } owner) return;
        // Never turn a transitive prerequisite into its own consumer.
        var upstream = new HashSet<string>(StringComparer.Ordinal) { ownerKey };
        var pending = new Stack<string>(owner.DependencyProposalKeys);
        var byKey = proposals.ToDictionary(t => t.ProposalKey, StringComparer.Ordinal);
        while (pending.TryPop(out var key))
            if (upstream.Add(key) && byKey.TryGetValue(key, out var source))
                foreach (var dependency in source.DependencyProposalKeys) pending.Push(dependency);
        foreach (var task in web.Where(t => t.ParentProposalKey == owner.ParentProposalKey &&
            !upstream.Contains(t.ProposalKey) && !retained(t.ProposalKey) && !t.DependencyProposalKeys.Contains(ownerKey)))
            proposals[proposals.IndexOf(task)] = task with { DependencyProposalKeys = [.. task.DependencyProposalKeys, ownerKey] };
    }

    internal static IReadOnlyList<WorkItemVerificationRequirement>? ForPublication(
        GameProposedWorkItemV1 task, WorkItemPlanningSpecification? prior)
    {
        var proposed = FromProposal(task);
        if (prior?.Verifications is not { } existing) return proposed;
        if (task.CriterionBindings is null && task.BrowserVerification is null) return existing;
        // Rebinding interaction indexes must not remove an explicit service or deployment obligation.
        foreach (var check in existing.Where(v => v.RequiredSurfaces is { Count: > 0 }))
        {
            if (proposed?.Any(v => v.Kind == check.Kind) != true)
                throw new SpecialistAgent.VerificationBlock($"The technical owner must reconcile the removed QA requirement on {task.ProposalKey}.");
            proposed = proposed.Select(v => v.Kind == check.Kind ? v with { RequiredSurfaces = check.RequiredSurfaces } : v).ToArray();
        }
        return proposed;
    }

    /// <summary>Null (a proposal from before the field existed) stays undeclared so agents keep their previous rules.</summary>
    internal static IReadOnlyList<WorkItemVerificationRequirement>? FromProposal(string? browserVerification) => browserVerification switch
    {
        GameBrowserVerification.Canvas => [new(WorkItemVerificationKinds.BrowserSmoke) { RequireCanvas = true }],
        GameBrowserVerification.Page => [new(WorkItemVerificationKinds.BrowserSmoke)],
        GameBrowserVerification.None => [],
        _ => null
    };

    /// <summary>
    /// The browser choice plus, when the plan names criteria needing live interaction evidence, a
    /// <see cref="WorkItemVerificationKinds.BrowserInteraction"/> requirement for exactly those criteria. Indexes that do
    /// not name one of the proposal's criteria, or interaction without a browser build, are dropped rather than recorded.
    /// </summary>
    internal static IEnumerable<string> ApprovedCriterionEvidence(GameProposedWorkItemV1 proposal) =>
        (proposal.CriterionBindings ?? []).Select(b => $"Approved criterion {b.Key} [{b.SourceProposalKey}]: {b.ApprovedText} | Evidence: " +
            (b.RequiresInteraction ? "live browser interaction on the candidate" : "independent candidate verification"));

    internal static IReadOnlyList<WorkItemVerificationRequirement>? FromProposal(GameProposedWorkItemV1 proposal)
    {
        var verifications = FromProposal(proposal.BrowserVerification);
        var indexes = (proposal.InteractionCriteria ?? []).Where(i => i >= 0 && i < proposal.AcceptanceCriteria.Count).Distinct().Order().ToArray();
        if (proposal.CriterionBindings is { } bindings)
        {
            if (bindings.Count != proposal.AcceptanceCriteria.Count ||
                bindings.Select(b => b.Key).Distinct(StringComparer.Ordinal).Count() != bindings.Count ||
                bindings.Any(b => string.IsNullOrWhiteSpace(b.Key) || string.IsNullOrWhiteSpace(b.SourceProposalKey) ||
                    proposal.AcceptanceCriteria.Count(text => text == b.ApprovedText) != 1) ||
                bindings.Select(b => b.ApprovedText).Distinct(StringComparer.Ordinal).Count() != bindings.Count)
                throw new InvalidOperationException("Ticket acceptance criteria differ from their bound wording.");
            var interaction = bindings.Where(b => b.RequiresInteraction).Select(b => b.ApprovedText).ToHashSet(StringComparer.Ordinal);
            indexes = proposal.AcceptanceCriteria.Select((text, index) => (text, index))
                .Where(pair => interaction.Contains(pair.text)).Select(pair => pair.index).ToArray();
            if (indexes.Length > 0 && verifications is not { Count: > 0 })
                throw new InvalidOperationException("Interaction evidence needs a runnable browser candidate.");
        }
        if (verifications is not { Count: > 0 } || indexes.Length == 0) return verifications;
        return [.. verifications, new(WorkItemVerificationKinds.BrowserInteraction) { CriterionIndexes = indexes }];
    }
}
