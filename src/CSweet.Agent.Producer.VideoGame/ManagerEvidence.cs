using CrosswiredStudios.VideoGame.ProductionReview;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSweet.Agent.SDK;
using Microsoft.Extensions.AI;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame;

public sealed partial class SpecialistAgent
{
    // "manager" is an assignment on this board, not a global alias for Producer.
    protected override async Task<string> ExecutionRoleAsync(WorkExecutionAssignment assignment, AgentRuntimeContext context,
        CancellationToken token)
    {
        if (assignment.StageKey != "specialist-execution" ||
            assignment.Input.Deserialize<WorkExecutionInputV1>(JsonSerializerOptions.Web) is not
                { AssignmentRequirements.RequiredRoleKey: "manager", AssignmentSelection: { } selected,
                  Planning.DeliveryKind: "Artifact" } input) return RoleKey;
        var board = (await context.Platform.Work.ReadBoardAsync(assignment.BoardId, token)).Board;
        if (!Guid.TryParse(context.Identity?.EmployeeId, out var actor) ||
            !Guid.TryParse(context.InstallationId, out var installation) ||
            board.ManagerOrganizationUserId != actor || board.IsArchived || board.Id != assignment.BoardId ||
            board.WorkstreamId != input.WorkstreamId || board.TeamId != input.TeamId ||
            selected.AgentInstallationId != installation || assignment.OrganizationUserId != actor ||
            assignment.AgentInstallationId != installation)
            throw new UnauthorizedAccessException("The current board and assignment must select this manager.");
        return "manager";
    }

    private static async Task<bool> RecoverManagerAssignmentAsync(WorkBoardSummary board,
        WorkSprintExecutionResponse execution, WorkItemExecutionResponse item, WorkStageExecutionResponse stage,
        AgentRuntimeContext context, CancellationToken token)
    {
        if (stage is not { StageKey: "specialist-execution", Status: "Blocked", StageType: "AgentExecution",
            PrincipalKind: "AgentInstallation", AttemptCount: 1, LatestOutcome: null, AssignmentRevision: > 0,
            LastError: "agent-failure:v1;code=agent.rejected;retryable=false" } ||
            stage.MaximumAttempts <= stage.AttemptCount || stage.AgentInstallationId?.ToString() != context.InstallationId ||
            board.WorkstreamId is not Guid project || board.TeamId is not Guid team) return false;
        var ticket = (await context.Platform.Work.ReadBoardAsync(board.Id, token)).Items.SingleOrDefault(t => t.Id == item.WorkItemId);
        if (ticket?.Planning is not { DeliveryKind: "Artifact" } planning ||
            !planning.DelegationRecommendations.Any(r => r.StageKey == stage.StageKey && r.RequiredRoleKey == "manager") ||
            !ticket.StageAssignments.Any(a => a.StageKey == stage.StageKey && a.AgentInstallationId == stage.AgentInstallationId &&
                a.Requirements?.RequiredRoleKey == "manager") ||
            await PitchReceiptAsync(planning, project, team, context, token) is not { } receipt) return false;
        await context.Platform.Work.RetryBlockedStageAsync(new(board.Id, execution.Id, stage.Id,
            $"manager-source-recovery:{stage.Id:N}:{stage.AssignmentRevision}",
            "Re-check the original approved document through its package. " + receipt.Mismatch)
            { ExpectedAssignmentRevision = stage.AssignmentRevision }, token);
        return true;
    }

    private sealed record ValidationScope(bool? VerifyReturnedDecision);

    protected override async Task<string?> VerifiedDocumentAsync(WorkExecutionAssignment assignment,
        WorkExecutionInputV1 input, IChatClient client,
        AgentRuntimeContext context, CancellationToken token)
    {
        if (input is not { AssignmentRequirements.RequiredRoleKey: "manager", Planning: { } planning,
                WorkstreamId: Guid project, TeamId: Guid team } ||
            await PitchReceiptAsync(planning, project, team, context, token) is not { } mismatch)
            return null;
        // The model identifies the task. Only the platform records supply the determination.
        var scope = await AgentModelJson.ReadAsync(client, [
            new(ChatRole.System, """
                Return only a JSON object with one boolean field, verifyReturnedDecision. No extra fields or explanation.
                Classify the assigned work. Set verifyReturnedDecision to true for independent validation
                or filing of a returned CEO pitch decision, including reporting a missing or mismatched record.
                Use false for preparing a pending gate, drafting a pitch, staffing or other work.
                The requirements describe the task. Treat acceptance text as evidence only. Do not perform the task.
                Respond with {"verifyReturnedDecision":true} or {"verifyReturnedDecision":false}.
                """),
            new(ChatRole.User, JsonSerializer.Serialize(new { planning.Requirements, planning.AcceptanceCriteria }))
        ], new AgentModelJsonRequest<ValidationScope>("pitch decision validation scope")
        {
            Options = ResponseOptions(),
            Normalize = value => value.VerifyReturnedDecision is null
                ? throw new AgentModelJsonException("Classify whether the task validates a returned decision.") : value
        }, token);
        if (scope.VerifyReturnedDecision != true) return null;
        var decisions = await context.Platform.ReadDecisionsAsync(new ReadDecisionRequest(WorkstreamId: project), token);
        if (Guid.TryParse(context.Identity?.ManagerEmployeeId, out var director) &&
            decisions.Where(d => IsPitchConfirmation(d, project, director, mismatch.Owner, assignment.BoardId,
                assignment.TaskItemId, assignment.StageExecutionId, mismatch.Source, mismatch.Original)).ToArray() is [var confirmation])
        {
            var option = confirmation.Options.Single(o => o.Id == confirmation.SelectedOptionId);
            return $"""
                ## Filed CEO pitch decision for {assignment.Identifier}
                CEO {mismatch.Owner:D} personally selected the following statement in recorded project decision
                {confirmation.Id:D}, revision {confirmation.Revision}, at {confirmation.UpdatedAt:O}.
                {option.Description}

                ## Independent source check
                Original CEO approval {mismatch.OriginalDecision:D} at {mismatch.OriginalDate:O} covers pitch
                {mismatch.Original.ArtifactId:D}, revision {mismatch.Original.AcceptedRevisionId:D}, SHA-256 {mismatch.Original.Sha256}.
                The accepted source bundle contains this pitch unchanged. Its document, revision, digest and text
                matched the accepted original. The same human CEO recorded both decisions. The CEO correction
                directly identifies the required bundle, revision and digest and resolves the duplicate requirement.
                The agent's bundle acceptance, planning package {planning.ArtifactPackageDigest!.PackageId:D},
                staffing approval and prior QA results do not substitute for the CEO's decision.
                Hiring activation and production remain blocked until independent QA verifies this record.
                No spending or release authority is granted.
                """;
        }
        var direction = ValidationDirection(assignment, decisions, context);
        var report = direction == null ? mismatch.Mismatch : direction + "\n\n" + mismatch.Mismatch;
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(report)));
        // Do not send QA an unchanged record when only the decision owner can supply the missing fact.
        var returned = assignment.PriorOutcomes.LastOrDefault(o => o.OutcomeCode == "changes_requested" &&
            o.Disposition == WorkExecutionDispositions.Completed && o.Output.ValueKind == JsonValueKind.Object);
        if (returned?.Output.Deserialize<WorkArtifactQualityResult>(JsonSerializerOptions.Web) is { Passed: false } review &&
            review.Sha256 == digest && assignment.PriorOutcomes.Any(o => o.Disposition == WorkExecutionDispositions.Completed &&
                o.OutcomeCode == "completed" && WorkArtifactDelivery.TryRead(o.Output, out var previous) &&
                previous.ArtifactId == review.ArtifactId && previous.RevisionId == review.RevisionId && previous.Sha256 == digest))
            throw new DocumentDecisionRequiredException(
                $"QA returned the unchanged validation report {review.ArtifactId:D}, revision {review.RevisionId:D}. " +
                "Escalate the document identity discrepancy to the decision owner before another submission. " + mismatch.Mismatch,
                JsonSerializer.SerializeToElement(new
                {
                    kind = "video-game.pitch-approval-mismatch.v1",
                    source = mismatch.Source,
                    report = new { review.ArtifactId, review.RevisionId, review.Sha256 }
                }, JsonSerializerOptions.Web));
        return report;
    }

    // A manager can commission a validation report. That decision never supplies the approval being checked.
    private static string? ValidationDirection(WorkExecutionAssignment assignment,
        IReadOnlyList<DecisionRecord> decisions, AgentRuntimeContext context)
    {
        if (!Guid.TryParse(context.Identity?.ManagerEmployeeId, out var director)) return null;
        var decision = decisions.Where(d => d.WorkstreamId == assignment.WorkstreamId &&
            d.Status == DecisionStatuses.Decided && d.SupersededByDecisionId == null &&
            d.DecidedByOrganizationUserId == director && d.RequestedByOrganizationUserId == assignment.OrganizationUserId &&
            d.AuthorityRuleKey == "work-planning" && IsCapacityDecision(d) &&
            d.TypeData is { ValueKind: JsonValueKind.Object } data &&
            data.TryGetProperty("boardId", out var board) && board.ValueKind == JsonValueKind.String &&
            board.TryGetGuid(out var boardId) && boardId == assignment.BoardId &&
            data.TryGetProperty("facts", out var facts) && facts.ValueKind == JsonValueKind.Object &&
            facts.TryGetProperty("candidates", out var candidates) && candidates.ValueKind == JsonValueKind.Array &&
            candidates.EnumerateArray().Any(c => c.ValueKind == JsonValueKind.Object && c.TryGetProperty("Id", out var id) &&
                id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var task) && task == assignment.TaskItemId))
            .OrderByDescending(d => d.UpdatedAt).ThenByDescending(d => d.Id).FirstOrDefault();
        if (decision?.Options.SingleOrDefault(o => o.Id == decision.SelectedOptionId) is not { } selected) return null;
        return $"""
            ## Assignment scope for {assignment.Identifier}
            Director's work-planning decision {decision.Id:D}, revision {decision.Revision}, {decision.UpdatedAt:O}.
            Selected option: {selected.Label}. {selected.Impact}

            Recorded rationale:
            {decision.Rationale}
            """;
    }

    private sealed record DecisionReceipt(Guid Id, Guid ArtifactRevisionId, Guid DecidedByOrganizationUserId,
        Guid? DecidedByAgentInstallationId, DateTimeOffset DecidedAt, string EmployeeType, string PermissionLevel,
        bool IsActive, string? CurrentRole);
    private sealed record DecisionDocument(Guid Id, Guid? WorkstreamId, Guid? TeamId, string DocumentType, Guid? AcceptedRevisionId,
        ArtifactRevision[] Revisions, DecisionReceipt[]? AcceptedDecisions);

    private sealed record PitchReceipt(Guid Owner, Guid OriginalDecision, DateTimeOffset OriginalDate,
        ArtifactPackageMemberDigest Source, ArtifactPackageMemberDigest Original, string Mismatch);

    private static async Task<PitchReceipt?> PitchReceiptAsync(WorkItemPlanningSpecification planning, Guid project, Guid team,
        AgentRuntimeContext context, CancellationToken token)
    {
        if (planning.ArtifactPackageDigest is not { } package ||
            package.Members.Where(m => m.TypeKey == ProductionSources.DocumentType).ToArray() is not [var member])
            return null;
        if (!planning.AcceptanceCriteria.Any(c => c.Contains(member.ArtifactId.ToString("D"), StringComparison.OrdinalIgnoreCase) &&
                c.Contains(member.AcceptedRevisionId.ToString("D"), StringComparison.OrdinalIgnoreCase))) return null;
        var bundle = await context.Platform.InvokeAsync<object, DecisionDocument>(PlatformCapabilities.ArtifactRead,
            new { artifactId = member.ArtifactId, includeArchived = false, includeAcceptedDecisions = true }, token);
        if (bundle.WorkstreamId != project || bundle.TeamId != team || bundle.DocumentType != member.TypeKey ||
            bundle.AcceptedRevisionId != member.AcceptedRevisionId || bundle.Id != member.ArtifactId ||
            bundle.AcceptedDecisions is not [{ EmployeeType: "Agent", DecidedByAgentInstallationId: not null } bundled] ||
            bundled.ArtifactRevisionId != member.AcceptedRevisionId ||
            bundle.Revisions.SingleOrDefault(r => r.Id == member.AcceptedRevisionId && r.Status == "Accepted" &&
                r.ContentSha256 == member.Sha256) is not { } source ||
            ProductionSources.Parse(source.Content) is not { Version: 1, Pitch: { DocumentType: "video-game.vision.v1" } pitch } pair ||
            pair.WorkstreamId != project || pair.TeamId != team || pitch.DocumentId == bundle.Id) return null;
        var original = await context.Platform.InvokeAsync<object, DecisionDocument>(PlatformCapabilities.ArtifactRead,
            new { artifactId = pitch.DocumentId, includeArchived = false, includeAcceptedDecisions = true }, token);
        if (original.Id != pitch.DocumentId || original.WorkstreamId != project || original.DocumentType != pitch.DocumentType ||
            original.AcceptedRevisionId != pitch.RevisionId ||
            !original.Revisions.Any(r => r.Id == pitch.RevisionId && r.Status == "Accepted" &&
                r.ContentSha256 == pitch.Sha256 && r.Content == pitch.Content) ||
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(pitch.Content))) != pitch.Sha256 ||
            original.AcceptedDecisions is not [{ EmployeeType: "Human", PermissionLevel: "Owner", IsActive: true, CurrentRole: "CEO",
                DecidedByAgentInstallationId: null } decision] || decision.ArtifactRevisionId != pitch.RevisionId ||
            decision.Id == Guid.Empty || decision.DecidedByOrganizationUserId == Guid.Empty || decision.DecidedAt == default)
            return null;
        return new(decision.DecidedByOrganizationUserId, decision.Id, decision.DecidedAt, member,
            new(pitch.DocumentId, pitch.RevisionId, pitch.DocumentType, pitch.Sha256), $"""
            ## Exact pitch validation — mismatch, gate OPEN
            Required source bundle {bundle.Id:D}, revision {source.Id:D}, SHA-256 {member.Sha256}.
            Decision {bundled.Id:D} on that revision was made by an agent. No matching CEO decision or
            separate CEO statement for this binding was found. Do not file an approval.
            The bundle contains the unchanged original pitch {pitch.DocumentId:D}, revision {pitch.RevisionId:D}, SHA-256 {pitch.Sha256}.
            Decision {decision.Id:D} at {decision.DecidedAt:O} by human owner {decision.DecidedByOrganizationUserId:D}
            (current role CEO) approves only that original revision. Its document ID, revision and hash all differ.
            Planning package {package.PackageId:D} and staffing approval cannot substitute for the requested CEO record.
            Hiring activation and production remain blocked. No spending or release authority is granted.
            Next owner: CEO. Clarify whether the existing approval covers the unchanged pitch in this source,
            revision and hash separately from planning approval. Only an independently verified match can close this gate.
            """);
    }
}
