using CSweet.Agent.SDK;
using CSweet.Agent.SDK.VideoGame.Contracts;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    // Indexes refer to the complete story, even when a correction revisits only part of it.
    internal static IReadOnlyList<TicketCorrection> MissingInputs(IReadOnlyList<GameProposedWorkItemV1> catalog,
        IReadOnlyList<GameProposedWorkItemV1> reviewed, IReadOnlyList<IReadOnlyList<int>>? inputs)
    {
        if (catalog.Count <= 1) return [];
        if (inputs?.Count != reviewed.Count)
            throw new AgentModelJsonException("Return requiredInputs with one list of inputCatalog indexes per provisional ticket. Use [] for an independent ticket.");
        var result = new List<TicketCorrection>();
        var byKey = catalog.ToDictionary(t => t.ProposalKey, StringComparer.Ordinal);
        for (var i = 0; i < reviewed.Count; i++)
        {
            var consumer = reviewed[i];
            var row = inputs[i];
            if (row == null || row.Distinct().Count() != row.Count ||
                row.Any(j => j < 0 || j >= catalog.Count || catalog[j].ProposalKey == consumer.ProposalKey))
                throw new AgentModelJsonException($"requiredInputs[{i}] must contain distinct indexes of other tickets from inputCatalog.");
            var reachable = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>(consumer.DependencyProposalKeys);
            while (pending.TryPop(out var key))
                if (reachable.Add(key) && byKey.TryGetValue(key, out var task))
                    foreach (var next in task.DependencyProposalKeys) pending.Push(next);

            // A concrete, machine-issued reference in a brief needs an explanation even when the
            // reviewer missed it. Do not guess an edge from a substring or edit the approved scope.
            var references = System.Text.RegularExpressions.Regex.Matches(
                string.Join("\n", consumer.AcceptanceCriteria.Prepend(consumer.Description)), @"[a-zA-Z0-9_-]+(?:\.[a-zA-Z0-9_-]+)+")
                .Select(m => m.Value).Where(k => k != consumer.ProposalKey && byKey.ContainsKey(k));
            var missing = row.Select(j => catalog[j].ProposalKey).Concat(references)
                .Except(reachable, StringComparer.Ordinal).ToArray();
            if (missing.Length > 0)
                result.Add(new(i, "Reconcile missing inputs from " + string.Join(", ", missing.Select(k => k + " (" + byKey[k].Title + ")")) +
                    ". Route the consumed outputs in the dependency graph. If a reference is unrelated, clarify the boundary without assuming that output."));
        }
        return result;
    }
}
