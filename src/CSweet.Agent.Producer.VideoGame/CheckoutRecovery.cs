using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    private const string CheckoutDecision = "video-game.qa-checkout-retest.v1";
    private const string RetestOption = "retest-current-scope";
    private static string DescribeRoute(RuntimeObservation? observation) => observation is { Available: true }
        ? $"Current assigned worker observation #{observation.Revision}: its checkout runner opened a fresh loopback " +
          "HTTP server in Chromium and verified a unique page response. Browser routing to a local server is available. " +
          "This preflight used no project files. QA must still run the exact candidate and verify all criteria together."
        : "There is no current worker observation. Advertised tooling and historical receipts are not current measurements.";

    private const string CheckoutCapability = "The assigned QA installation now offers vite-clean-checkout-v2. " +
        "One request binds the source commit, separate vanilla-ts scratch scaffold, clean npm install --ignore-scripts, " +
        "tracked lockfile hashes, npm run build to dist/index.html, npm run preview HTTP response and npm run dev " +
        "in Chromium on the actual Vite URL, including Vite client, render, errors, screenshot, visible canvases, " +
        "media requests/elements, runtime dependencies, setup document, Node/npm/browser versions. It links combined " +
        "and clean launch criteria to that same run and challenges contradictory environment reports before submission. " +
        "This is available measurement tooling only. The previous receipt cannot pass any new review.";
    private sealed record CheckoutTarget(Guid BoardId, Guid WorkItemId, Guid StageId, Guid AttemptId, RetestTarget Candidate,
        Guid PriorDecisionId, long PriorRevision, Guid SessionId, string AdviceDigest, string Skill);
    private sealed record LegacyLaunch(Guid RequestId, string SourceCommitSha, string SourceSha256, string BrowserVersion,
        string Node, string[] Steps, string Url, int Status, bool Rendered, bool ViteClient, string[] Errors, bool Passed);

    // v1 stored its JSON after a human-readable preamble. Never authorize a repeated
    // measurement on a failed, incomplete, ambiguous or unrelated invocation.
    private static bool VerifiedLegacyLaunch(string value, string commit, EnvironmentReport report)
    {
        if (string.IsNullOrEmpty(value)) return false;
        var start = value.IndexOf('{');
        if (start < 0) return false;
        try
        {
            var run = JsonSerializer.Deserialize<LegacyLaunch>(value[start..], AcceptanceJson);
            var scaffold = report.Criteria.Any(c => c.Criterion.Contains("npm create vite", StringComparison.OrdinalIgnoreCase));
            return run is { Passed: true, Status: 200, Rendered: true, ViteClient: true, Errors.Length: 0,
                    SourceSha256.Length: 64, Steps: { } steps } && run.RequestId != Guid.Empty &&
                run.SourceCommitSha == commit && run.SourceSha256.All(Uri.IsHexDigit) &&
                !string.IsNullOrWhiteSpace(run.Node) && !string.IsNullOrWhiteSpace(run.BrowserVersion) &&
                steps.Length == (scaffold ? 5 : 4) && steps.All(x => !string.IsNullOrWhiteSpace(x)) &&
                (!scaffold || steps[0].StartsWith("npm create vite@latest ", StringComparison.Ordinal) &&
                    steps[0].EndsWith(" -- --template vanilla-ts (separate empty directory)", StringComparison.Ordinal)) &&
                steps[^4] == "npm install --ignore-scripts (clean source, unchanged package-lock.json)" &&
                steps[^3] == "npm run build -> dist/index.html" &&
                steps[^2].StartsWith("npm run preview ", StringComparison.Ordinal) && steps[^2].EndsWith(" HTTP 200", StringComparison.Ordinal) &&
                Loopback(steps[^2]["npm run preview ".Length..^" HTTP 200".Length]) &&
                Loopback(run.Url) && steps[^1] == $"npm run dev -> Chromium {run.Url} HTTP 200";
        }
        catch (JsonException) { return false; }
        static bool Loopback(string address) => Uri.TryCreate(address, UriKind.Absolute, out var url) &&
            url is { Scheme: "http", Host: "127.0.0.1", IsDefaultPort: false, Port: > 0, UserInfo: "", PathAndQuery: "/", Fragment: "" };
    }

    private static CheckoutTarget? CheckoutBinding(DecisionRecord decision)
    {
        if (decision.TypeData is not { ValueKind: JsonValueKind.Object } data ||
            !data.TryGetProperty("contract", out var kind) || kind.ValueKind != JsonValueKind.String ||
            kind.GetString() != CheckoutDecision || !data.TryGetProperty("target", out var target)) return null;
        try { return target.Deserialize<CheckoutTarget>(JsonSerializerOptions.Web); }
        catch (JsonException) { return null; }
    }

    private static async Task<DecisionRecord?> ConfirmCheckoutScopeAsync(CheckoutTarget target, Guid project, Guid self,
        Guid supervisor, EvidenceReference brief, WorkContributionEvidence advice, RuntimeObservation? routeCheck,
        AgentRuntimeContext context, CancellationToken ct)
    {
        var decisions = await context.Platform.ReadDecisionsAsync(new(WorkstreamId: project), ct);
        var existing = decisions.Where(d => CheckoutBinding(d) is { } b &&
            b.BoardId == target.BoardId && b.StageId == target.StageId && b.AttemptId == target.AttemptId).ToArray();
        if (existing.Length == 0)
        {
            var key = AgentOperatingStateKey.Create("qa-confirm-checkout", new { target.BoardId, target.StageId, target.AttemptId });
            await context.Platform.RequestDecisionAsync(new(project, "video-game.management-direction.v1",
                "Confirm the stopped ticket's own acceptance scope after tooling investigation. Can QA retest the unchanged checkout once?",
                "work-planning", [
                    new(RetestOption, "Retest only the current ticket", "Clarify the earlier direction. Keep every ticket criterion and one-run requirement. No work from other slices, acceptance or waiver."),
                    new("hold", "Hold the attempt", "Keep the ticket stopped while scope, tooling or evidence remains unresolved.")],
                "hold", [brief, new("board", target.BoardId, null, null, "work-board", "Active")],
                null, "The remaining QA budget is limited. No retry without a confirmed scope and an independent tooling assessment.",
                null, key, JsonSerializer.SerializeToElement(new { contract = CheckoutDecision, target, capability = CheckoutCapability, runtimeCheck = DescribeRoute(routeCheck),
                    assessment = ClipReview(advice.Answer.Assessment, 2000), advice.Answer.EvidenceNeeded, advice.Answer.ProposedChange
                }, JsonSerializerOptions.Web)), ct);
            return null;
        }
        return existing is [var current] && CheckoutBinding(current) == target && current.WorkstreamId == project &&
            current.TypeKey == "video-game.management-direction.v1" && current.AuthorityRuleKey == "work-planning" &&
            current.Status == DecisionStatuses.Decided && current.SupersededByDecisionId is null &&
            current.RequestedByOrganizationUserId == self && current.DecidedByOrganizationUserId == supervisor &&
            current.SelectedOptionId == RetestOption && current.Evidence.Contains(brief) ? current : null;
    }

    private const string UnsupportedCommitment = "This Producer personal commitment has no supported authoritative correlation.";
    private static bool LegacyTracker(PersonalTodoItem card, Guid self) =>
        card.OwnerOrganizationUserId == self && card.CreatedByOrganizationUserId == self && card.CorrelationId is null &&
        card.ArchivedAt is null && card.IsExecutable && card.SourceMessageId is null && card.SourceConversationId is null &&
        card.WorkContext is { WorkstreamId: not null, BoardId: not null, WorkItemId: not null, DecisionId: not null };

    private static async Task ResumeLegacyTrackingAsync(WorkBoardSummary board, WorkItemExecutionResponse item,
        DecisionRecord decision, Guid self, AgentRuntimeContext context, CancellationToken ct)
    {
        var directory = await context.Platform.PersonalTodo.ListAsync(ct);
        foreach (var card in directory.Boards.SelectMany(b => b.Items).Where(c => LegacyTracker(c, self) &&
            c.Status == PersonalTodoStatuses.Blocked && c.BlockReason == UnsupportedCommitment &&
            c.WorkContext!.DecisionId == decision.Id && c.WorkContext.BoardId == board.Id && c.WorkContext.TeamId == board.TeamId &&
            c.WorkContext.WorkstreamId == board.WorkstreamId && c.WorkContext.WorkItemId == item.WorkItemId))
            await context.Platform.PersonalTodo.RequeueAsync(new(card.Id, card.Revision, $"qa-tracking:{card.Id:N}:{card.Revision}")
                { ReconcileOnly = true }, ct);
    }

    private async Task<PersonalTodoResult?> TrackRetestAsync(PersonalTodoItem card, AgentRuntimeContext context, CancellationToken ct)
    {
        if (!Guid.TryParse(context.Identity?.EmployeeId, out var self) || !LegacyTracker(card, self)) return null;
        var work = card.WorkContext!;
        var project = work.WorkstreamId!.Value;
        var decision = await DecisionContinuations.ReadCurrentAsync(context.Platform, work.DecisionId!.Value, project, ct);
        if (decision is null || decision.Id != work.DecisionId || decision.RequestedByOrganizationUserId != self ||
            !RequirementDecisions.IsGrounded(decision) || decision.TypeData is not { ValueKind: JsonValueKind.Object } data ||
            !data.TryGetProperty("facts", out var facts) || facts.ValueKind != JsonValueKind.Object ||
            facts.Deserialize<StoppedWorkTarget>(AcceptanceJson) is not { LatestOutcome: { } old } target ||
            target.BoardId != work.BoardId || target.WorkItemId != work.WorkItemId) return null;
        var board = (await context.Platform.Work.ListBoardsAsync(cancellationToken: ct)).SingleOrDefault(b =>
            b.Id == target.BoardId && !b.IsArchived && b.TeamId == work.TeamId && b.WorkstreamId == project && b.ManagerOrganizationUserId == self);
        if (board is null) return null;
        var ticket = await context.Platform.Work.ReadItemAsync(new(board.Id, target.WorkItemId), ct);
        if (ticket.SprintId is not Guid sprint) return null;
        var execution = await context.Platform.Work.ReadOrchestrationAsync(new(board.Id, SprintId: sprint), ct);
        var item = execution?.Items.SingleOrDefault(i => i.WorkItemId == ticket.Id);
        var stage = item?.Stages.SingleOrDefault(s => s.Id == target.StageId);
        if (stage is null || work.SprintId is Guid expected && sprint != expected) return null;
        if (stage.StageKey == "specialist-execution" && old.Diagnostics?.Contains(WorkExecutionDiagnostics.DecisionRequired) == true)
        {
            if (stage.Status != "Blocked" || stage.LatestOutcome?.AttemptId != old.AttemptId)
                return PersonalTodoResult.Completed("The original specialist stop has advanced. Review remains with the board.");
            if (await RecoverRetainedCorrectionAsync(board, execution!, item!, stage, context, ct, decision))
                return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
                    "Tracking the build reviewer's records and the independent check on the retained candidate.");
            return null;
        }
        var measurement = stage.StageKey == ReviewVerification.Stage &&
            LaunchGap(stage with { LatestOutcome = old, Status = "Blocked" }) != null;
        if (!measurement && (stage.StageKey != "quality" || old.Evidence?.Any(e => e.Kind == "qa-development-launch" &&
            e.Name is LaunchSkill or CheckoutSkill) != true)) return null;
        var software = SoftwareGap(stage with { LatestOutcome = old, Status = "Blocked" }) != null;
        if (!measurement && !software && old.Evidence?.Any(e => e.Kind == "qa-development-launch" && e.Name == LaunchSkill) != true)
            return null;
        if (stage.Status != "Blocked" || stage.LatestOutcome?.AttemptId != old.AttemptId)
            return PersonalTodoResult.Completed("The original QA stop has advanced. The board retains the independent verification outcome.");
        if (execution!.Status != "Active" || item!.CurrentStageKey != stage.StageKey || item.Traversal != stage.Traversal)
            return null;
        if (!await RecoverQaDirectionAsync(board, execution, item, stage, context, ct, decision) && !software) return null;
        return PersonalTodoResult.WaitingUntil(DateTimeOffset.UtcNow.Add(CoordinationReviewDelay),
            "The original ticket is awaiting tooling advice, management confirmation or independent QA.");
    }
}
