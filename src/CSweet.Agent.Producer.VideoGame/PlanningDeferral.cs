using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.Agent.SDK.VideoGame.Contracts;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    private const string DeferralType = WorkPlanningDeferral.ArtifactType;

    private static WorkPlanningDeferral? ReadDeferral(AgentCoordinationArtifact? request, AgentCoordinationArtifact? reply)
    {
        if (request is not { Type: "video-game.production.planning-cycle.v1", IsFinalPage: true } ||
            reply is not { Type: DeferralType, IsFinalPage: true, SchemaVersion: "1.0", PageOrdinal: 1 } ||
            request.Key != reply.Key || request.Payload.ValueKind != JsonValueKind.Object ||
            !request.Payload.TryGetProperty("progressivePlanning", out var payload)) return null;
        try
        {
            if (payload.Deserialize<ProgressiveRequest>(ProgressiveJson) is not
                { Phase: "Story", Adaptive: true, Provisional: true, DraftBasis.Length: 64, StoryKey.Length: > 0 } scope ||
                reply.Payload.Deserialize<WorkPlanningDeferral>(ProgressiveJson) is not { } note ||
                note.Revision != scope.DraftBasis || note.Key != scope.StoryKey ||
                string.IsNullOrWhiteSpace(note.Rationale) || note.Rationale.Length > 500 ||
                string.IsNullOrWhiteSpace(note.RevisitWhen) || note.RevisitWhen.Length > 300) return null;
            return note;
        }
        catch (JsonException) { return null; }
    }

    private static TechnicalPlanningAdvice? BoundDeferral(AgentCoordinationSession session,
        GameProductionPlanningCycleV1 cycle, string key, string basis)
    {
        var reply = session.Turns.LastOrDefault(t => t.SpeakerOrganizationUserId == session.Target.OrganizationUserId)?.Artifact;
        if (reply?.Type != DeferralType) return null;
        var request = session.Turns.SingleOrDefault(t => t.Ordinal == 0 &&
            t.SpeakerOrganizationUserId == session.Initiator.OrganizationUserId)?.Artifact;
        if (request?.Key != cycle.PlanningFingerprint || ReadDeferral(request, reply) is not { } note ||
            note.Key != key || note.Revision != basis)
            throw new InvalidOperationException("The returned technical advice does not match the requested draft.");
        return new(basis, note.Rationale, note.RevisitWhen);
    }

    // Keep advice for the next material change. A deferral alone must not start a paid feedback loop.
    private static async Task<ProgressivePlanningProgress> ReadTechnicalAdviceAsync(ProgressivePlanningProgress progress,
        GameProductionPlanningCycleV1 cycle, AgentCoordinationSession authority, string direction,
        IReadOnlyList<GameProposedWorkItemV1> candidates, AgentRuntimeContext context, CancellationToken token)
    {
        var eligible = candidates.Select(c => c.ProposalKey).ToHashSet(StringComparer.Ordinal);
        var advice = (progress.TechnicalAdvice ?? new Dictionary<string, TechnicalPlanningAdvice>())
            .Where(pair => eligible.Contains(pair.Key)).ToDictionary();
        var extras = new Dictionary<string, ProvisionalStory>(progress.AdditionalDrafts);
        async Task<bool> Deferred(string key, Guid id, string basis)
        {
            if (!eligible.Contains(key)) return false;
            var session = await context.Platform.Communication.ReadCoordinationAsync(id, token);
            if (session.Status != "Completed" || session.BoardSource?.BoardId != cycle.BoardId ||
                session.Initiator.OrganizationUserId != authority.Initiator.OrganizationUserId ||
                session.Target.OrganizationUserId != authority.Target.OrganizationUserId) return false;
            if (BoundDeferral(session, cycle, key, basis) is not { } note)
            {
                advice.Remove(key);
                return false;
            }
            advice[key] = note;
            return true;
        }
        if (progress.DraftStoryKey is { } key && progress.DraftSessionId is Guid id && progress.DraftBasis is { } basis &&
            progress.DraftDirection == direction && await Deferred(key, id, basis))
        {
            extras.Remove(key);
            progress = progress with { DraftStoryKey = null, DraftSessionId = null, DraftBasis = null, DraftDirection = null };
        }
        foreach (var (story, saved) in progress.AdditionalDrafts)
            if (saved.Direction == direction && await Deferred(story, saved.SessionId, saved.Basis))
                extras.Remove(story);
        return progress with { TechnicalAdvice = advice.Count == 0 ? null : advice, AdditionalDrafts = extras };
    }
}
