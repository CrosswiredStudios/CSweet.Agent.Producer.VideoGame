using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;
using CrosswiredStudios.VideoGame.PitchCollaboration;
using Keys = CSweet.Agent.SDK.VideoGame.Contracts.VideoGameMilestoneKeys;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    private const string GateScopeInstructions = """
        gateScope must be an object with a boolean for each of preProduction, prototype, verticalSlice,
        production, alpha, beta, releaseCandidate, launch and stabilization. Select only meaningful
        checkpoints for this project. A short proof of concept may need just prototype. A private demo
        does not require public release. Include launch for public distribution and stabilization only
        for post-launch work. The accepted vision is always included. Select at least one delivery checkpoint.
        """;

    private sealed record GateScope(bool? PreProduction, bool? Prototype, bool? VerticalSlice, bool? Production,
        bool? Alpha, bool? Beta, bool? ReleaseCandidate, bool? Launch, bool? Stabilization)
    {
        internal bool Complete => new[] { PreProduction, Prototype, VerticalSlice, Production, Alpha, Beta,
            ReleaseCandidate, Launch, Stabilization }.All(x => x.HasValue) &&
            (Stabilization != true || Launch == true) &&
            new[] { Prototype, VerticalSlice, Production, Alpha, Beta, ReleaseCandidate }.Contains(true);

        internal bool Applies(string key) => key switch
        {
            Keys.PreProductionReady => PreProduction == true,
            Keys.PrototypeValidated => Prototype == true,
            Keys.VerticalSliceApproved => VerticalSlice == true,
            Keys.ProductionReady => Production == true,
            Keys.AlphaExit => Alpha == true,
            Keys.BetaExit => Beta == true,
            Keys.ReleaseCandidateApproved => ReleaseCandidate == true,
            Keys.LaunchApproved => Launch == true,
            Keys.StabilizationExit => Stabilization == true,
            _ => true
        };
    }

    // A revision may add a previously omitted checkpoint, but only from the original Director offer.
    private sealed record GateOffer(IReadOnlyList<WorkstreamMilestoneProposal> Candidates, IReadOnlyList<string> Actions);

    private static async Task RememberOfferAsync(Guid proposal, WorkstreamPlanProposalV2Request template,
        AgentRuntimeContext context, CancellationToken ct)
    {
        if (Scoped(template))
            await PitchProtocol.CachedAsync($"gate-offer:{proposal:N}", context,
                () => Task.FromResult(new GateOffer(template.InitialMilestones, template.AuthorityEnvelope.AgentAuthorizedActionKeys)), ct);
    }

    private static async Task<WorkstreamPlanProposalV2Request> RevisionTemplateAsync(Guid proposal,
        WorkstreamPlanProposalV2Request prior, AgentRuntimeContext context, CancellationToken ct)
    {
        if (!Scoped(prior)) return prior;
        var offer = await context.Platform.ReadOperatingStateAsync<GateOffer>($"gate-offer:{proposal:N}", ct);
        if (offer == null) return prior;
        return prior with
        {
            InitialMilestones = offer.Payload.Candidates,
            AuthorityEnvelope = prior.AuthorityEnvelope with { AgentAuthorizedActionKeys = offer.Payload.Actions }
        };
    }

    private static bool Scoped(WorkstreamPlanProposalV2Request template) =>
        template.AuthorityEnvelope.AgentAuthorizedActionKeys.Contains(WorkstreamGatePolicy.Managed);

    private static IReadOnlyList<WorkstreamMilestoneProposal> SelectMilestones(
        WorkstreamPlanProposalV2Request template, ProjectDraft draft) =>
        !Scoped(template) ? MergeMilestoneNames(template, draft.InitialMilestones) :
        draft.GateScope is { Complete: true } scope ? template.InitialMilestones.Where(m => scope.Applies(m.Key)).ToArray() : [];

    private static bool ValidSelection(WorkstreamPlanProposalV2Request template, IReadOnlyList<WorkstreamMilestoneProposal> selected)
    {
        if (!Scoped(template)) return selected.Count == template.InitialMilestones.Count;
        var keys = selected.Select(m => m?.Key).ToHashSet();
        return keys.Contains(Keys.VisionApproved) && keys.Any(k => k is Keys.PrototypeValidated or Keys.VerticalSliceApproved
            or Keys.ProductionReady or Keys.AlphaExit or Keys.BetaExit or Keys.ReleaseCandidateApproved) &&
            (!keys.Contains(Keys.StabilizationExit) || keys.Contains(Keys.LaunchApproved)) &&
            template.InitialMilestones.Where(m => keys.Contains(m.Key)).Select(m => m.Key).SequenceEqual(selected.Select(m => m?.Key));
    }

    private static WorkstreamAuthorityEnvelope ScopedAuthority(WorkstreamPlanProposalV2Request template,
        IReadOnlyList<WorkstreamMilestoneProposal> selected)
    {
        var authority = template.AuthorityEnvelope;
        if (!Scoped(template)) return authority;
        var allowed = selected.Where(m => !m.RequiredReviewerRoleKeys.Contains("human-owner"))
            .Select(m => WorkstreamGatePolicy.Decide(m.Key)).ToHashSet();
        return authority with { AgentAuthorizedActionKeys = authority.AgentAuthorizedActionKeys
            .Where(k => !k.StartsWith("gate:", StringComparison.Ordinal) || allowed.Contains(k)).ToArray() };
    }
}
