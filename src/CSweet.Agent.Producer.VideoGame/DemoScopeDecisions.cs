using System.Text.Json;
using CSweet.Agent.SDK;
using CrosswiredStudios.VideoGame.AgentKit;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    private const string DemoDecisionKind = "game-demo-scope.v1";
    private sealed record DemoScopeDecision(string Kind, Guid MessageId, int Version = 1);
    private sealed record DemoDecisionReference(Guid Id);
    private static string PivotKey(AssessedFeedback feedback) => feedback.Version <= 1 ? $"demo-pivot:{feedback.MessageId:N}" : $"demo-pivot:{feedback.MessageId:N}:{feedback.Version}";

    private async Task RecoverDemoDecisionsAsync(Guid project, AgentRuntimeContext context, CancellationToken ct)
    {
        var journal = (await context.Platform.ReadOperatingStateAsync<DemoJournal>(DemoKey(project), ct))?.Payload;
        foreach (var feedback in journal?.Feedback.Where(f => f.Assessment.Disposition == "pivot" && f.Brief != null) ?? [])
        {
            var reference = await context.Platform.ReadOperatingStateAsync<DemoDecisionReference>(PivotKey(feedback), ct);
            if (reference is null) { await RequestDemoPivotAsync(project, feedback, context, ct); continue; }
            var current = await DecisionContinuations.ReadCurrentAsync(context.Platform, reference.Payload.Id, project, ct);
            if (current?.Status == DecisionStatuses.Decided) await ContinueDemoDecisionAsync(project, current.Id, context, ct);
        }
    }

    private static async Task<string> RequestDemoPivotAsync(Guid project, AssessedFeedback feedback,
        AgentRuntimeContext context, CancellationToken ct)
    {
        if (feedback.Brief is not { } source)
            return "Gabriel needs the accepted production brief before requesting a change to the game's scope.";
        var key = PivotKey(feedback);
        var reference = await DurableWorkHandoff.GetOrCreateAsync(key, DemoDecisionKind, async () =>
        {
            var recommendation = feedback.Assessment.NextStep;
            var affected = string.Join(", ", feedback.Affected.Select(t => $"{t.Identifier} (revision {t.PlanningRevision})"));
            var impact = $"{feedback.Assessment.Reason}\n{recommendation}\nAffected work: {affected}" +
                $"\nRetire: {string.Join(", ", feedback.Assessment.Retire)}" +
                string.Concat(feedback.Assessment.Dependencies.Select(d => $"\n{d.Ticket}: replace prerequisite {d.Remove} with {d.ReplaceWith ?? "none"}."));
            var decision = await context.Platform.RequestDecisionAsync(new(project, "video-game.management-direction.v1",
                $"Change the production plan in response to this playtest?\n{feedback.Words}", "material-strategy-change",
                [new("approve-change", "Revise the production plan", recommendation) { Impact = impact },
                 new("keep-requirement", "Keep the current plan", "Continue the accepted requirements."),
                 new("provide-direction", "Give different direction", "Describe the outcome you want the team to assess.")],
                "approve-change", [source, new("board", feedback.BoardId, null, null, "work-board", "Active")],
                null, impact, null, key, JsonSerializer.SerializeToElement(new DemoScopeDecision(DemoDecisionKind, feedback.MessageId, feedback.Version))), ct);
            return new DemoDecisionReference(decision.Id);
        }, context, ct);
        return $"Gabriel requested the owner's direction on the proposed scope change (decision {reference.Id:D}).";
    }

    private async Task<bool> ContinueDemoDecisionAsync(Guid project, Guid id, AgentRuntimeContext context, CancellationToken ct)
    {
        var journal = (await context.Platform.ReadOperatingStateAsync<DemoJournal>(DemoKey(project), ct))?.Payload;
        if (journal is null || !journal.Feedback.Any(f => f.Assessment.Disposition == "pivot")) return false;
        var decision = await DecisionContinuations.ReadCurrentAsync(context.Platform, id, project, ct);
        if (decision is not { Status: DecisionStatuses.Decided, AuthorityRuleKey: "material-strategy-change",
                TypeKey: "video-game.management-direction.v1", TypeData: { } data } || decision.Id != id ||
            data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("Kind", out var kind) ||
            kind.GetString() != DemoDecisionKind || decision.RequestedByOrganizationUserId?.ToString() != context.Identity?.ManagerEmployeeId ||
            decision.DecidedByOrganizationUserId is null) return false;
        var target = data.Deserialize<DemoScopeDecision>()!;
        var feedback = journal.Feedback.SingleOrDefault(f => f.MessageId == target.MessageId && f.Assessment.Disposition == "pivot");
        if (feedback?.Brief is not { RevisionId: { } baseRevision } source ||
            !decision.Evidence.Contains(source) || !Guid.TryParse(context.Identity?.ManagerEmployeeId, out var director)) return false;
        if (journal.Feedback.Any(later => later.ReplacesMessageId == feedback.MessageId)) return true;
        if (target.Version != feedback.Version) return true;
        var reference = await context.Platform.ReadOperatingStateAsync<DemoDecisionReference>(PivotKey(feedback), ct);
        if (reference is null || decision.SupersedesDecisionId != reference.Payload.Id) return false;
        var predecessor = (await context.Platform.ReadDecisionsAsync(new(reference.Payload.Id), ct)).SingleOrDefault();
        if (predecessor?.RequestedByOrganizationUserId?.ToString() != context.Identity?.EmployeeId ||
            predecessor?.SupersededByDecisionId != decision.Id || predecessor.Summary != decision.Summary ||
            !predecessor.Options.SequenceEqual(decision.Options) || predecessor.TypeData is not { } basis || !JsonElement.DeepEquals(basis, data))
            return false;
        var boards = await context.Platform.Work.ListBoardsAsync(cancellationToken: ct);
        var board = boards.SingleOrDefault(b => b.Id == feedback.BoardId && b.WorkstreamId == project &&
            !b.IsArchived && b.ManagerOrganizationUserId.ToString() == context.Identity?.EmployeeId);
        if (board == null) return true;
        var key = $"demo-direction:{decision.Id:N}:{decision.Revision}";
        var receipt = await DurableWorkHandoff.GetOrCreateAsync(key, "game-demo-direction-result.v1", async () =>
        {
            if (decision.SelectedOptionId != "approve-change")
                return new DemoDirectionResult($"The owner chose {decision.Options.Single(o => o.Id == decision.SelectedOptionId).Label}. {decision.Rationale}");
            foreach (var ticket in feedback.Affected)
            {
                if (!boards.Any(b => b.Id == ticket.BoardId && !b.IsArchived && b.WorkstreamId == project &&
                    b.ManagerOrganizationUserId.ToString() == context.Identity?.EmployeeId))
                    return new DemoDirectionResult("Board ownership changed. Gabriel must reassess the affected work.");
                var current = await context.Platform.Work.ReadItemAsync(new(ticket.BoardId, ticket.Id), ct);
                if (current.PlanningRevision != ticket.PlanningRevision ||
                    ticket.Status != null && (ticket.SprintId != current.SprintId || ticket.Status != current.Status))
                    return new DemoDirectionResult($"{ticket.Identifier} has a newer plan or execution state. Gabriel is reassessing this change against the current sprint.", Reassess: true);
            }
            var document = await context.Platform.Artifacts.GetAsync(source.ResourceId, ct);
            var original = document.Revisions.Single(r => r.Id == baseRevision && r.ContentSha256 == source.Digest);
            var content = $"{original.Content}\n\n## Approved playtest revision\n\n{decision.Options.Single(o => o.Id == "approve-change").Impact}\n\n" +
                $"CEO feedback on build {feedback.BuildId:D}: {feedback.Words}\n\nDecision {decision.Id:D}: {decision.Rationale}";
            if (document.WorkstreamId != project || document.AcceptedRevisionId != baseRevision ||
                document.LatestRevisionId != baseRevision && document.Revisions.All(r => r.Id != document.LatestRevisionId ||
                    r.BaseRevisionId != baseRevision || r.Content != content))
                return new DemoDirectionResult("The production brief has changed. Gabriel must reconcile this direction with its current revision.");
            var revised = await context.Platform.Artifacts.ReviseAsync(new(document.Id, baseRevision, content, key + ":revise"), ct);
            await context.Platform.Artifacts.SubmitAsync(new(document.Id, revised.Id, key + ":submit", ReviewerOrganizationUserId: director), ct);
            return new DemoDirectionResult($"The owner approved the change. Gabriel submitted production brief revision {revised.Number} to Marcus for review. {feedback.Assessment.NextStep}", revised.Id);
        }, context, ct);
        var summary = receipt.Summary;
        var phase = "direction";
        if (receipt.SubmittedRevision is Guid submitted &&
            (await context.Platform.Artifacts.GetAsync(source.ResourceId, ct)).AcceptedRevisionId == submitted)
        {
            if (!await AdoptDemoBriefAsync(project, source, submitted, feedback, decision.Id, director, context, ct)) return true;
            summary = await ApplyDemoBacklogAsync(project, feedback, decision.Id, context, ct);
            phase = AgentOperatingStateKey.Create("applied", new { submitted, summary });
            key = BoundedMutationKey(key + ":" + phase);
        }
        var artifact = new AgentCoordinationArtifactSubmission("video-game.demo.assessed.v1", "1.0", key, 1, true,
            JsonSerializer.SerializeToElement(new { ProjectId = project, feedback.MessageId, feedback.BuildId, Summary = summary,
                DecisionId = decision.Id, Phase = phase, SubmittedRevision = phase == "direction" ? receipt.SubmittedRevision : null }));
        await context.Platform.Communication.StartBoardCoordinationAsync(new(director, board.Id, "Owner direction on playtest feedback",
            "Report the result of the scope decision.", ["Deliver the result to the original CEO conversation."], summary, key, artifact), ct);
        if (receipt.Reassess && feedback.SourceSession is Guid sessionId)
        {
            var session = await context.Platform.Communication.ReadCoordinationAsync(sessionId, ct);
            var sourceTurn = session.Turns.FirstOrDefault(t => t.SpeakerOrganizationUserId == director && t.Artifact?.Type == DemoFeedbackType);
            if (session.Id == sessionId && session.Target.OrganizationUserId.ToString() == context.Identity?.EmployeeId &&
                session.Initiator.OrganizationUserId == director && sourceTurn != null && session.Status != "Cancelled")
                await ReceiveDemoFeedbackAsync(new(session.Id, session.Revision, sourceTurn.Ordinal, session.Subject, session.Objective,
                    session.SuccessCriteria, session.Target, session.Initiator, false, [sourceTurn])
                    { SourceKind = "Board", BoardSource = session.BoardSource, WorkContext = session.WorkContext }, context, ct, feedback.Version);
        }
        return true;
    }

    private static async Task<bool> AdoptDemoBriefAsync(Guid project, EvidenceReference source, Guid submitted,
        AssessedFeedback feedback, Guid decision, Guid director, AgentRuntimeContext context, CancellationToken ct)
    {
        var portfolio = ProjectStateKeys.Portfolio("producer");
        var state = await context.Platform.ReadOperatingStateAsync<ProducerOperatingState>(portfolio, ct);
        if (state?.Payload.AcceptedHandoffs.GetValueOrDefault(project) is not { } old || old.ArtifactId != source.ResourceId) return false;
        if (old.AcceptedRevisionId == submitted) return true;
        if (old.AcceptedRevisionId != source.RevisionId) return false;
        var document = await context.Platform.Artifacts.GetAsync(source.ResourceId, ct);
        var revision = document.Revisions.SingleOrDefault(r => r.Id == submitted && r.BaseRevisionId == old.AcceptedRevisionId && r.Status == "Accepted");
        if (document.AcceptedRevisionId != submitted || revision == null) return false;
        var package = await context.Platform.Artifacts.GetPackageAsync(old.PlanningPackageId, ct);
        if (package.WorkstreamId != project || package.Version != old.PlanningPackageVersion) return false;
        var key = $"demo-handoff:{project:N}:{submitted:N}";
        if (package.Members.Any(m => m.ArtifactId == source.ResourceId))
        {
            if (package.Members.Any(m => m.ArtifactId == source.ResourceId && m.AcceptedRevisionId != source.RevisionId)) return false;
            var members = package.Members.Select(m => m.ArtifactId == source.ResourceId ? m with { AcceptedRevisionId = submitted } : m).ToArray();
            package = await context.Platform.Artifacts.CreatePackageAsync(new(package.Name, package.PackageType, members, key + ":package"), ct);
            package = await context.Platform.Artifacts.SubmitPackageAsync(package.Id, key + ":submit", ct);
            if (package.Status is not ("Accepted" or "Approved"))
            {
                var envelope = new AgentCoordinationArtifactSubmission("video-game.demo.assessed.v1", "1.0", key + ":review", 1, true,
                    JsonSerializer.SerializeToElement(new { ProjectId = project, feedback.MessageId, feedback.BuildId, DecisionId = decision,
                        Phase = "package", Summary = "Review the revised production inputs.", SubmittedRevision = submitted,
                        PriorPackage = old.PlanningPackageId, RevisedPackage = package.Id }));
                await context.Platform.Communication.StartBoardCoordinationAsync(new(director, feedback.BoardId, "Review the revised planning inputs",
                    "Accept the exact package for the approved change.", ["Preserve every other accepted source."], envelope.Payload.GetProperty("Summary").GetString()!,
                    key + ":review", envelope), ct);
                return false;
            }
        }
        var successor = old with { AcceptedRevisionId = submitted, RevisionDigest = revision.ContentSha256,
            HandoffDigest = revision.ContentSha256, AcceptedAt = revision.CreatedAt, BriefReadyAt = revision.SubmittedAt ?? revision.CreatedAt,
            PlanningPackageId = package.Id, PlanningPackageVersion = package.Version };
        var result = await new RevisionSafeProjectState(context.Platform).MergeAsync<ProducerOperatingState>(portfolio,
            "com.csweet.video-game.producer-operating-state.v1", 1, current =>
            {
                if (current == null) throw new InvalidOperationException("The production handoff is missing.");
                if (current.AcceptedHandoffs.GetValueOrDefault(project) != old) return current;
                return current with { AcceptedHandoffs = new Dictionary<Guid, ProducerAcceptedHandoff>(current.AcceptedHandoffs) { [project] = successor } };
            }, new Dictionary<string,string> { [submitted.ToString("D")] = revision.ContentSha256 }, key, ct);
        return result.Payload.AcceptedHandoffs.GetValueOrDefault(project)?.AcceptedRevisionId == submitted;
    }

    private sealed record DemoDirectionResult(string Summary, Guid? SubmittedRevision = null, bool Reassess = false);
}
