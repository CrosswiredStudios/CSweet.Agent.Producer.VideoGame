using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.Agent.SDK.VideoGame.Contracts;
using CSweet.WorkManagement.Contracts;
using CrosswiredStudios.VideoGame.AgentKit;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    private const string ReviewDecision = "review-reconciliation.v1";
    private sealed record ReviewSession(Guid Id, bool RequiresRuntimeCheck = false);
    private sealed record ReviewTarget(Guid BoardId, Guid ItemId, Guid StageId, Guid AttemptId,
        long AssignmentRevision, string Commit, Guid? PriorDirection, long? PriorRevision);

    // Older planning escalations kept a snapshot of several stages, with a null LatestOutcome
    // for policy stops. Bind the original direction by stage and ticket, never by its wording.
    internal static bool ReferencesReview(DecisionRecord decision, Guid board, Guid ticket, Guid stage)
    {
        if (decision.TypeData is not { ValueKind: JsonValueKind.Object } data ||
            !data.TryGetProperty("facts", out var facts) || facts.ValueKind != JsonValueKind.Object) return false;
        static bool Matches(JsonElement element, string field, Guid value) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(field, out var id) &&
            id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var found) && found == value;
        if (Matches(facts, "boardId", board) && Matches(facts, "workItemId", ticket) && Matches(facts, "stageId", stage))
            return true;
        return facts.TryGetProperty("observations", out var observations) && observations.ValueKind == JsonValueKind.Array &&
            observations.EnumerateArray().Any(o => Matches(o, "WorkItemId", ticket) && Matches(o, "Id", stage) &&
                o.TryGetProperty("Status", out var status) && status.ValueKind == JsonValueKind.String && status.GetString() == "Blocked");
    }

    private static ReviewTarget? ReviewDecisionTarget(DecisionRecord decision)
    {
        if (decision.TypeData is not { ValueKind: JsonValueKind.Object } data ||
            !data.TryGetProperty("contract", out var kind) || kind.ValueKind != JsonValueKind.String || kind.GetString() != ReviewDecision ||
            !data.TryGetProperty("target", out var target) || target.ValueKind != JsonValueKind.Object) return null;
        try { return target.Deserialize<ReviewTarget>(JsonSerializerOptions.Web); }
        catch (JsonException) { return null; }
    }

    private static string ClipReview(string? value, int length) => value is null ? "" :
        value.Length <= length ? value : value[..length] + "…";

    private static string ReviewEvidence(WorkItemExecutionResponse item, WorkExecutionOutcomeV1 outcome)
    {
        WorkExecutionOutcomeV1? Latest(params string[] keys) => item.Stages.SingleOrDefault(s =>
            keys.Contains(s.StageKey) && s.Traversal == item.Traversal && s.Status == "Completed")?.LatestOutcome;
        var author = Latest("specialist-execution", "development");
        var technical = Latest("technical-review");
        static string Field(WorkExecutionOutcomeV1? result, string field) =>
            result?.Output is { ValueKind: JsonValueKind.Object } output
                ? output.EnumerateObject().FirstOrDefault(p => p.Name.Equals(field, StringComparison.OrdinalIgnoreCase)).Value.ToString() : "";
        static string Summary(WorkExecutionOutcomeV1? result)
        {
            if (result?.Output is not { ValueKind: JsonValueKind.Object } output) return result?.Summary ?? "";
            return (output.TryGetProperty("summary", out var summary) || output.TryGetProperty("Summary", out summary)) && summary.ValueKind == JsonValueKind.String
                ? summary.GetString()! : result.Summary;
        }
        static string Checks(WorkExecutionOutcomeV1? result)
        {
            if (result?.Output is not { ValueKind: JsonValueKind.Object } output) return "";
            var checks = output.EnumerateObject().FirstOrDefault(p => p.Name.Equals("validations", StringComparison.OrdinalIgnoreCase)).Value;
            if (checks.ValueKind != JsonValueKind.Array) return "";
            // Preserve commands even when an earlier validation includes a large build log.
            var rows = checks.EnumerateArray().Select(check =>
            {
                if (check.ValueKind != JsonValueKind.Object) return ClipReview(check.ToString(), 240);
                string Field(string name) => check.EnumerateObject().FirstOrDefault(p =>
                    p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value.ToString();
                var excerpt = Field("diagnosticExcerpt");
                return $"{Field("command")} (exit {Field("exitCode")}): {ClipReview(excerpt.Length > 0 ? excerpt : Field("output"), 350)}";
            });
            return ClipReview(string.Join("\n", rows.OrderByDescending(row => row.Contains("scenario", StringComparison.OrdinalIgnoreCase))), 2400);
        }
        return $"Author commit {Field(author, "commitSha")}: {ClipReview(Summary(author), 900)}\nAuthor checks: {Checks(author)}\n" +
            $"Technical review: {ClipReview(Summary(technical), 900)}\nIntegration commit: {Field(Latest("task-integration"), "mergeCommitSha")}\n" +
            $"Independent review: {ClipReview(Summary(outcome), 3400)}\nIndependent checks: {Checks(outcome)}";
    }

    // Called by both stopped-stage delivery and the existing recovery commitment on reconnect.
    // Completed negative reviews are different from transient failures and pre-verdict blockers.
    private async Task<bool> ReconcileReviewAsync(WorkBoardSummary board, WorkSprintExecutionResponse execution,
        WorkItemExecutionResponse item, WorkStageExecutionResponse stage, AgentRuntimeContext context, CancellationToken ct)
    {
        if (stage is not { StageKey: "quality", Status: "Blocked", AssignmentRevision: > 0,
                LatestOutcome: { Disposition: WorkExecutionDispositions.Completed, OutcomeCode: "failed" or "changes_requested" } verdict } ||
            verdict.StageExecutionId != stage.Id || verdict.AttemptId == Guid.Empty || item.Status != "Blocked" ||
            board.WorkstreamId is not Guid project || board.TeamId is not Guid team ||
            !Guid.TryParse(context.Identity?.EmployeeId, out var self) || board.ManagerOrganizationUserId != self ||
            !Guid.TryParse(context.Identity.ManagerEmployeeId, out var supervisor)) return false;
        var commits = verdict.Evidence?.Where(e => e.Kind == "commit").Select(e => e.Value).Distinct().ToArray();
        if (commits is not [{ Length: 40 or 64 } commit] || !commit.All(Uri.IsHexDigit)) return false;
        var state = await context.Platform.ReadOperatingStateAsync<ProducerOperatingState>(ProjectStateKeys.Portfolio("producer"), ct);
        if (state?.Payload.AcceptedHandoffs.GetValueOrDefault(project) is not { } handoff) return false;
        var document = await context.Platform.Artifacts.GetAsync(handoff.ArtifactId, ct);
        if (document.WorkstreamId != project || document.AcceptedRevisionId != handoff.AcceptedRevisionId ||
            !document.Revisions.Any(r => r.Id == handoff.AcceptedRevisionId && r.Status == "Accepted" &&
                r.ContentSha256 == handoff.RevisionDigest && DocumentEvidence.Verify(r.Content, r.ContentSha256))) return false;
        var decisions = (await context.Platform.ReadDecisionsAsync(new(WorkstreamId: project), ct))
            .Where(d => d.WorkstreamId == project && d.TypeKey == "video-game.management-direction.v1").ToArray();
        var previous = decisions.Where(d => ReferencesReview(d, board.Id, item.WorkItemId, stage.Id)).ToArray();
        if (previous.Any(d => d.SupersededByDecisionId != null || d.Status != DecisionStatuses.Decided ||
                d.AuthorityRuleKey != "work-planning" || d.RequestedByOrganizationUserId != self ||
                d.DecidedByOrganizationUserId != supervisor || !IsPlanningDirection(d, project, handoff.RevisionDigest)))
            return true; // Never bypass pending, replaced or human direction.
        var prior = previous.OrderByDescending(d => d.UpdatedAt).FirstOrDefault();
        var target = new ReviewTarget(board.Id, item.WorkItemId, stage.Id, verdict.AttemptId,
            stage.AssignmentRevision, commit, prior?.Id, prior?.Revision);
        var basis = AgentOperatingStateKey.Create("review-investigation", target);
        var existing = decisions.Where(d => ReviewDecisionTarget(d) == target).ToArray();
        if (existing.Length != 0)
        {
            if (existing is [var answer] && answer is { Status: DecisionStatuses.Decided, SelectedOptionId: "resume-rework",
                SupersededByDecisionId: null, AuthorityRuleKey: "work-planning" } && answer.RequestedByOrganizationUserId == self &&
                answer.DecidedByOrganizationUserId == supervisor && IsBriefDirection(answer, project, handoff.RevisionDigest) &&
                answer.Evidence.Any(e => e.ResourceId == handoff.ArtifactId && e.RevisionId == handoff.AcceptedRevisionId))
                await ResumeReviewedWorkAsync(execution, target, answer, context, ct);
            return true;
        }
        // One investigation per reviewed candidate. A repeat after directed rework needs the
        // manager's attention, not another automatic round on identical evidence.
        if (decisions.Any(d => ReviewDecisionTarget(d) is { } other && other.BoardId == board.Id &&
            other.ItemId == item.WorkItemId && other.Commit == commit)) return false;

        var roster = await ReadManagerTeamAsync(team, context, ct, project);
        if (roster is null) return false;
        var reviewer = item.Stages.Where(s => s.StageKey == "technical-review" && s.Traversal <= stage.Traversal)
            .MaxBy(s => s.Traversal);
        AgentTeammate? Participant(WorkStageExecutionResponse? assigned, string role) =>
            roster.Members.FirstOrDefault(m => m.AgentInstallationId is not null && m.AgentInstallationId == assigned?.AgentInstallationId &&
                RoleTaxonomy.SatisfiesRole(m.DeclaredRoleKeys, role)) ?? SelectRoleMember(roster, role);
        var quality = Participant(stage, VideoGameRoleKeys.QualityAssurance);
        var technical = Participant(reviewer, VideoGameRoleKeys.TechnicalDirector);
        if (quality is null || technical is null || quality.EmployeeId == technical.EmployeeId) return false;
        var evidence = ReviewEvidence(item, verdict);
        var question = $"Reconcile the stopped review of {item.ItemIdentifier} on integrated commit {commit}. " +
            $"Direction: {ClipReview(prior?.Rationale, 1400)}\n{evidence}\n" +
            "Compare the actual commands, targets, results and claims. Explain the cause, identify any missing proof, " +
            "and recommend the smallest correction and independent retest. Distinguish what ran from what can be verified next. " +
            "Use only the supplied evidence. No tools or external searches are available. Respond directly in plain text " +
            "in at most 150 words. This investigation grants no retry or gate change.";
        var reports = new List<string>();
        foreach (var specialist in new[] { quality, technical })
        {
            var id = Guid.Parse(specialist.EmployeeId);
            bool terminalFailure = false;
            async Task<WorkContributionEvidence?> ReadAdviceAsync(int correction)
            {
                var key = AgentOperatingStateKey.Create("review-advice", new { basis, id, specialist.AgentInstallationId, correction });
                var session = await DurableWorkHandoff.GetOrCreateAsync(key, "work.review-advice.v1", async () =>
                {
                    var prompt = correction == 0 ? question : "Your previous reply contained unexecuted tool calls. " +
                        "Return only the assessment, proposed correction and proof needed, using the evidence below.\n" + question;
                    var request = new WorkContributionRequest(project, board.Id, basis, prompt,
                        [new(handoff.ArtifactId, handoff.AcceptedRevisionId, handoff.RevisionDigest)]);
                    var artifact = CollaborationActions.WithDocuments(new(WorkContributions.RequestType, "1.0", key, 1, true,
                        JsonSerializer.SerializeToElement(request)), [new(handoff.ArtifactId, handoff.AcceptedRevisionId, handoff.RevisionDigest)]);
                    var purpose = $"Investigate {item.ItemIdentifier} on {commit}. Compare the supplied review and validation evidence.";
                    var opened = await context.Platform.Communication.StartBoardCoordinationAsync(new(id, board.Id,
                        $"Reconcile review evidence for {item.ItemIdentifier}", purpose,
                        ["Explain the mismatch and recommend a verified next step."], purpose, key, artifact), ct);
                    return new ReviewSession(opened.Id);
                }, context, ct);
                var current = await context.Platform.Communication.ReadCoordinationAsync(session.Id, ct);
                if (current.Initiator.OrganizationUserId != self || current.Target.OrganizationUserId != id ||
                    current.BoardSource?.BoardId != board.Id || current.WorkContext?.WorkstreamId != project ||
                    current.Status is "Failed" or "Cancelled" or "Blocked")
                {
                    terminalFailure = true;
                    return null;
                }
                var advice = await WorkContributions.ReadAnswerAsync(current.Turns, self, id, project, board.Id, context.Platform, ct);
                if (advice?.Key == key && advice.Request.ScopeKey == basis) return advice;
                terminalFailure = current.Status == "Completed";
                return null;
            }
            var advice = await ReadAdviceAsync(0);
            if (terminalFailure) return false;
            if (advice is null) continue;
            if (ContainsToolRequest(advice.Answer.Assessment))
            {
                advice = await ReadAdviceAsync(1);
                if (terminalFailure) return false;
                if (advice is null) continue;
                if (ContainsToolRequest(advice.Answer.Assessment)) return false;
            }
            reports.Add($"{specialist.DisplayName}: {ClipReview(advice.Answer.Assessment, 1300)} " +
                $"{ClipReview(advice.Answer.ProposedChange, 250)} {ClipReview(advice.Answer.EvidenceNeeded, 250)}");
        }
        if (reports.Count != 2) return true;

        var report = $"Review reconciliation for {item.ItemIdentifier}, commit {commit}.\n" + string.Join("\n", reports);
        await context.Platform.Work.CommentAsync(new(board.Id, item.WorkItemId, report, basis + ":report"), ct);
        await context.Platform.RequestDecisionAsync(new(project, "video-game.management-direction.v1",
            $"Both reviewers investigated {item.ItemIdentifier}. Should the original assignment resume for correction or resubmission and independent QA?",
            "work-planning",
            [new("resume-rework", "Resume with the findings", "Return the retained work to its author once. Require fresh independent verification without changing scope."),
             new("hold", "Keep work paused", "Keep the review blocked and explain the missing evidence or authority.")],
            "resume-rework", [new("artifact", handoff.ArtifactId, handoff.AcceptedRevisionId, handoff.RevisionDigest,
                "video-game.production-plan.v1", "Accepted"), new("board", board.Id, null, null, "work-board", "Active")],
            null, $"Independent review is blocked for {item.ItemIdentifier}.", null, basis + ":direction",
            JsonSerializer.SerializeToElement(new { contract = ReviewDecision, target, facts = new {
                authorityQuestion = report + "\nRetained evidence before correction:\n" + evidence +
                    "\nResumption only authorizes the original worker to address the findings or resubmit for fresh independent testing. " +
                    "Only that workflow can produce a new QA verdict. It does not accept the ticket or modify any gate."
            } }, JsonSerializerOptions.Web)), ct);
        return true;
    }

    private static bool ContainsToolRequest(string text) =>
        System.Text.RegularExpressions.Regex.IsMatch(text, @"<(?:[\w-]+:)?(?:function_calls?|tool_calls?|invoke)\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant |
            System.Text.RegularExpressions.RegexOptions.NonBacktracking);

    private static async Task ResumeReviewedWorkAsync(WorkSprintExecutionResponse execution, ReviewTarget target,
        DecisionRecord answer, AgentRuntimeContext context, CancellationToken ct)
    {
        var current = await DecisionContinuations.ReadCurrentAsync(context.Platform, answer.Id, answer.WorkstreamId, ct);
        if (current?.Id != answer.Id || current.Revision != answer.Revision || current.Status != DecisionStatuses.Decided ||
            current.SelectedOptionId != "resume-rework" || ReviewDecisionTarget(current) != target) return;
        var live = await context.Platform.Work.ReadOrchestrationAsync(new(target.BoardId, SprintExecutionId: execution.Id), ct);
        var item = live?.Items.SingleOrDefault(i => i.WorkItemId == target.ItemId);
        var stage = item?.Stages.SingleOrDefault(s => s.Id == target.StageId && s.Traversal == item.Traversal && s.StageKey == item.CurrentStageKey);
        if (live?.Status != "Active" || item?.Status != "Blocked" || stage?.Status != "Blocked" ||
            stage.AssignmentRevision != target.AssignmentRevision || stage.LatestOutcome?.AttemptId != target.AttemptId) return;
        var key = AgentOperatingStateKey.Create("review-directed-retry", target);
        await context.Platform.Work.RetryBlockedStageAsync(new(target.BoardId, execution.Id, target.StageId, key,
            $"Review the reconciliation on the ticket. Retain the candidate and all independent checks. {ClipReview(current.Rationale, 950)}")
            { ExpectedAssignmentRevision = target.AssignmentRevision }, ct);
    }
}
