using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.Agent.SDK.VideoGame.Contracts;
using CSweet.WorkManagement.Contracts;
using CrosswiredStudios.VideoGame.AgentKit;
using Phase = CSweet.Agent.SDK.VideoGame.Contracts.VideoGameLifecyclePhases;
using Gate = CSweet.WorkManagement.Contracts.WorkstreamGateStatuses;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    // The production profile reserves launch and subsequent operational decisions.
    private static readonly string[] ProductionPhases =
    [
        Phase.Concept, Phase.PreProduction, Phase.Prototype, Phase.VerticalSlice,
        Phase.Production, Phase.Alpha, Phase.Beta, Phase.ReleaseCandidate
    ];

    private static async Task<(WorkstreamDetail Project, string? Risk)> ReconcileLifecycleAsync(
        PortfolioWorkstream entry, AgentRuntimeContext context, CancellationToken ct)
    {
        var project = entry.Workstream;
        if (project.ProfileKey != VideoGameProfileKeys.ProductionV2 || string.IsNullOrWhiteSpace(project.ProfileDefinitionDigest) ||
            project.Status is not ("Approved" or "Active") || !Guid.TryParse(context.Identity?.EmployeeId, out var actor) ||
            actor != project.AccountableManagerOrganizationUserId)
            return (project, null);

        WorkstreamGateSummary? ForPhase(string phase)
        {
            var matches = entry.Gates.Where(g => g.WorkstreamId == project.Id && g.LifecycleStage == phase).Take(2).ToArray();
            return matches.Length == 1 && matches[0].Key == TargetMilestone(phase) ? matches[0] : null;
        }

        try
        {
            // At most one pass over the profile. Each accepted receipt is the revision for the next command.
            var phases = entry.Gates.Any(g => g.SupportsReview)
                ? ProductionPhases.Where(p => ForPhase(p) is { Status: not Gate.NotApplicable }).ToArray()
                : ProductionPhases;
            var start = Array.IndexOf(phases, project.LifecycleStage);
            for (var i = start; i >= 0 && i + 1 < phases.Length; i++)
            {
                var from = ForPhase(phases[i]);
                var to = ForPhase(phases[i + 1]);
                if (from is null || to is null || to.Status is not (Gate.Approved or Gate.Pending) ||
                    from.Status is not (Gate.Pending or Gate.Approved) && !(from.Status == Gate.Submitted && from.HasInitialSubmission))
                    break;

                var proof = to;
                EvaluatedBuildMilestone? evaluated = null;
                if (to.Status != Gate.Approved)
                {
                    if (to.LifecycleStage == Phase.PreProduction &&
                        (from.Status == Gate.Approved || from.Status == Gate.Submitted && from.HasInitialSubmission))
                        proof = from;
                    else if (to.LifecycleStage == Phase.Prototype)
                    {
                        evaluated = await ReadPrototypeEvidenceAsync(entry, context, ct);
                        if (evaluated is null) break;
                    }
                    else break;
                }

                var key = AgentOperatingStateKey.Create("game-phase-v1", new
                {
                    project.Id, project.Revision, project.ProfileDefinitionDigest, from = from.LifecycleStage,
                    to = to.LifecycleStage, gate = proof.Id, gateRevision = proof.Revision, evaluated
                });
                var result = await context.Platform.AdvanceWorkstreamLifecycleAsync(
                    new(project.Id, project.Revision, project.ProfileDefinitionDigest, from.LifecycleStage,
                        to.LifecycleStage, proof.Id, proof.Revision, key) { EvaluatedBuild = evaluated }, ct);
                if (!result.Applied || result.Revision != project.Revision + 1)
                    return (project, $"{project.Name}: phase update needs review. {result.Message}");
                project = project with { LifecycleStage = to.LifecycleStage, Revision = result.Revision };
            }
        }
        catch (PlatformCapabilityException ex) when (ex.Code is PlatformCapabilityErrorCode.Conflict or
            PlatformCapabilityErrorCode.ApprovalRequired or PlatformCapabilityErrorCode.Denied or PlatformCapabilityErrorCode.NotFound)
        {
            // A concurrent change or reserved decision must not hold delivery. The next review re-reads the portfolio.
            return (project, $"{project.Name}: could not record the next project phase. {ex.Message}");
        }
        return (project, null);
    }

    private static async Task<EvaluatedBuildMilestone?> ReadPrototypeEvidenceAsync(
        PortfolioWorkstream entry, AgentRuntimeContext context, CancellationToken ct)
    {
        var id = entry.Workstream.Id;
        var state = await context.Platform.ReadOperatingStateAsync<ProducerOperatingState>(ProjectStateKeys.Portfolio("producer"), ct);
        if (state?.Payload.AcceptedHandoffs.GetValueOrDefault(id) is not { } handoff || handoff.WorkstreamId != id) return null;
        var sessions = await context.Platform.ReadEvaluationSessionsAsync(new(WorkstreamId: id), ct);
        var playtest = sessions.Where(e => e.WorkstreamId == id && e.BuildId.HasValue &&
                e.TypeKey == VideoGameEvaluationTypeKeys.Playtest && e.Status == "Completed")
            .OrderByDescending(e => e.UpdatedAt).ThenByDescending(e => e.Id).FirstOrDefault();
        if (playtest == null) return null;
        var build = (await context.Platform.ReadBuildsAsync(new(playtest.BuildId, id), ct))
            .SingleOrDefault(b => b.Id == playtest.BuildId && b.WorkstreamId == id);
        if (build is null || build.TeamId.HasValue && build.TeamId != entry.ActiveTeam?.TeamId ||
            build.Status != DeliveryBuildStatuses.Succeeded || string.IsNullOrWhiteSpace(build.SourceRevision) ||
            build.Provenance?.SourceRevision != build.SourceRevision || build.Outputs is not { Count: > 0 } ||
            !PassedPlaytest(playtest, build)) return null;
        var validations = await context.Platform.ReadValidationsAsync(new(BuildId: build.Id, WorkstreamId: id), ct);
        if (validations.Any(v => v.WorkstreamId != id || v.BuildId != build.Id || v.Status is "Failed" or "Blocked")) return null;
        var package = await context.Platform.Artifacts.GetPackageAsync(handoff.PlanningPackageId, ct);
        if (package.WorkstreamId != id || package.Id != handoff.PlanningPackageId || package.Version != handoff.PlanningPackageVersion ||
            package.Status is not ("Accepted" or "Approved") || package.AcceptedAt is null || playtest.UpdatedAt < package.AcceptedAt ||
            !package.Members.Any(m => m.ArtifactId == handoff.ArtifactId && m.AcceptedRevisionId == handoff.AcceptedRevisionId)) return null;
        return new(package.Id, package.Version, build.Id, build.SourceRevision, playtest.Id, playtest.Revision);
    }

    private static bool PassedPlaytest(EvaluationSession evaluation, DeliveryBuildV2 build) =>
        PassedPlaytest(evaluation, new BrowserCandidate(build.WorkstreamId, build.Id, build.RepositoryId, build.SourceRevision));

    private static bool PassedPlaytest(EvaluationSession evaluation, BrowserCandidate build) =>
        evaluation.WorkstreamId == build.WorkstreamId && evaluation.BuildId == build.Id && evaluation.Status == "Completed" &&
        evaluation.TypeKey == VideoGameEvaluationTypeKeys.Playtest && evaluation.Report.ValueKind == JsonValueKind.Object &&
        evaluation.Evidence.Any(r => r.Kind == "build" && r.ResourceId == build.Id && r.Digest == build.SourceRevision && r.Status == "Passed") &&
        !evaluation.Evidence.Any(r => r.ResourceId == build.Id && r.Status is "Failed" or "Blocked");
}
