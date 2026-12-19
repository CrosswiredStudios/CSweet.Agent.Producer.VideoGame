using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    private static async Task<AgentWorkResult> CoordinateRecoveryAsync(CoordinatePipelineRecovery? request,
        AgentRuntimeContext context, CancellationToken token)
    {
        var action = PipelineRecovery.Review;
        if (request?.Failure is { } failure && request.BoardId == failure.BoardId &&
            request.Recommendation?.Action is PipelineRecovery.Retry or PipelineRecovery.Repair &&
            (request.Recommendation.Action != PipelineRecovery.Retry || failure.Retry == 0))
        {
            var snapshot = await context.Platform.Pipelines.ReadAsync(failure.WorkstreamId, token);
            if (snapshot.WorkstreamId == failure.WorkstreamId &&
                snapshot.Definitions.Any(p => p.RepositoryId == failure.RepositoryId && p.Status == "Active" &&
                    (failure.FailureCode is not ("pipeline-declaration-missing" or "pipeline-declaration-invalid") ||
                        p.Execution != null && p.WebRoot != null && request.Recommendation.Action == PipelineRecovery.Repair) &&
                    (p.Execution != null ? p.Build == null && p.Execution.Path == failure.RecipeKey
                        : p.Build != null && p.Build.RecipeKey == failure.RecipeKey)) &&
                snapshot.Runs.Any(r => r.Id == failure.RunId && r.RepositoryId == failure.RepositoryId &&
                    r.Status == "Failed" && r.BuildId == failure.BuildId && r.CommitSha == failure.CommitSha))
                action = request.Recommendation.Action;
        }
        return AgentWorkResult.Success(new PipelineRecovery(action));
    }
}
