using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame;

public enum ProducerManagementPhase
{
    HandoffAndCharterValidation = 1,
    ProductionPlanAndTeamReadiness = 2,
    BoardPipelineAndSprintReadiness = 3,
    PrototypeAndVerticalSliceDelivery = 4,
    ProductionCadenceAndMilestoneControl = 5,
    AlphaBetaAndReleaseReadiness = 6,
    LaunchAndStabilization = 7,
    LiveOperationsRetrospectiveAndClosure = 8
}

public sealed record ProducerMetricSnapshot(
    Guid WorkstreamId,
    Guid BoardId,
    string SourceRevision,
    DateTimeOffset CapturedAt,
    WorkFlowTeamMetrics Team,
    IReadOnlyList<WorkFlowPrincipalMetrics> Principals,
    IReadOnlyList<string> ConditionCodes);

public sealed record ProducerOperatingState
{
    public ProducerManagementPhase Phase { get; init; } = ProducerManagementPhase.HandoffAndCharterValidation;
    public IReadOnlyDictionary<Guid, ProducerManagementPhase> WorkstreamPhases { get; init; } =
        new Dictionary<Guid, ProducerManagementPhase>();
    public IReadOnlyDictionary<Guid, string> AcceptedVisionDigests { get; init; } =
        new Dictionary<Guid, string>();
    public IReadOnlyDictionary<Guid, ProducerAcceptedHandoff> AcceptedHandoffs { get; init; } =
        new Dictionary<Guid, ProducerAcceptedHandoff>();
    public IReadOnlyDictionary<Guid, ProducerPlanningCycleState> PlanningCycles { get; init; } =
        new Dictionary<Guid, ProducerPlanningCycleState>();
    public IReadOnlyList<ProducerMetricSnapshot> MetricSnapshots { get; init; } = [];
    public IReadOnlyList<string> OpenRisks { get; init; } = [];
    public IReadOnlyList<string> PhaseCommitments { get; init; } = [];
    public IReadOnlyList<string> DecisionFingerprints { get; init; } = [];
    public ProducerCommitmentSnapshot PersonalCommitments { get; init; } = new();
    public DateTimeOffset? LastWeeklyDigestAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}

public sealed record ProducerCommitmentSnapshot(
    int Open = 0,
    int Ready = 0,
    int Running = 0,
    int Blocked = 0,
    int Waiting = 0,
    int Aging = 0);

public sealed record ProducerAcceptedHandoff(
    Guid WorkstreamId,
    Guid ArtifactId,
    Guid AcceptedRevisionId,
    string RevisionDigest,
    string HandoffDigest,
    Guid CoordinationSessionId,
    Guid PlanningPackageId,
    int PlanningPackageVersion,
    DateTimeOffset AcceptedAt) { public DateTimeOffset? BriefReadyAt { get; init; } }

public sealed record ProducerPlanningCycleState(
    Guid WorkstreamId,
    Guid BoardId,
    Guid TeamId,
    string PlanningFingerprint,
    Guid? ArtifactPackageId,
    Guid? DesignerSessionId,
    Guid? TechnicalDirectorSessionId,
    string? DesignerProposalDigest,
    string? TechnicalProposalDigest,
    string? ReconciledDigest,
    DateTimeOffset UpdatedAt)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlySet<Guid> ConfirmedHoldItems { get; init; } = new HashSet<Guid>();
    public bool AdaptivePlanning { get; init; }
    public DateTimeOffset? BriefReadyAt { get; init; }
    public DateTimeOffset? PackageAcceptedAt { get; init; }
    public DateTimeOffset? FirstExecutableTicketAt { get; init; }
    public string? PlanningDirectionsDigest { get; init; }
    public string? OwnershipCorrectionBasis { get; init; }
    public string? OwnershipCorrection { get; init; }
    public IReadOnlyList<PlanningReconciliationReference> PlanningReconciliations { get; init; } = [];
    public IReadOnlyList<string> OwnershipHeldProposalKeys { get; init; } = [];
    // How many times the Technical Director's planning generation failed for this cycle. Each failure
    // requests a fresh generation on the next retry instead of rereading the same failed session.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int GenerationRetries { get; init; }
    public IReadOnlyList<string> OutstandingAuthorityQuestions { get; init; } = [];
    public IReadOnlyList<string> EngineeringPrerequisiteKeys { get; init; } = [];
    public string? AuthorityDecisionFingerprint { get; init; }
    // Derived from current board and decision reads at each admission boundary; never durable authority.
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlySet<string>? DecisionIndependentProposalKeys { get; init; }
    public ProgressivePlanningProgress? Progressive { get; init; }
}

public sealed record PlanningReconciliationReference(string Key, Guid SessionId, Guid SpecialistId, string OutlineDigest,
    IReadOnlyList<string> ScopeKeys) { public bool Active { get; init; } = true; }

public sealed record ProgressivePlanningProgress(string ScopeKey, string OutlineDigest, string DirectionsDigest,
    IReadOnlyList<string> DetailedStoryKeys, Guid? RefinementSessionId = null, string? PendingStoryKey = null,
    string? ScheduledArtifactDigest = null)
{
    public string? ReviewedDirectionsDigest { get; init; }
    public IReadOnlyDictionary<string,string> AcceptedBases { get; init; } = new Dictionary<string,string>();
    public Guid? LastPublishedSessionId { get; init; }
    public string? ReviewPolicy { get; init; }
    public string? AdmissionReviewBasis { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PlanningReviewSummary? PreviousReview { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, TechnicalPlanningAdvice>? TechnicalAdvice { get; init; }
    // Compact summaries for open Stories only. The original sessions retain the complete feedback.
    public IReadOnlyList<StoryReturn> StoryReturns { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public KickoffSelection? ReviewedKickoffSelection { get; init; }
    public Guid? DraftSessionId { get; init; }
    public string? DraftStoryKey { get; init; }
    public string? DraftBasis { get; init; }
    public string? DraftDirection { get; init; }
    public IReadOnlyDictionary<string, ProvisionalStory> AdditionalDrafts { get; init; } = new Dictionary<string, ProvisionalStory>();
    public int? ScheduledSprintSequence { get; init; }
    // Failed or unusable refinements of the Story being requested. A retry asks again under a new request key
    // and tells the Technical Director what was wrong with the previous attempt.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int StoryRetries { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? StoryRetryReason { get; init; }
    public Guid? FailedStorySessionId { get; init; }
}

public sealed record StoryReturn(string Story, string Direction, Guid SessionId, string Objection, string Tickets, string FindingDigest);
public sealed record ProvisionalStory(Guid SessionId, string Basis, string Direction, string ParentRevision);
public sealed record PlanningReviewSummary(string? Story, bool DraftAhead, int AdditionalDrafts, string Rationale, string RevisitWhen);
public sealed record TechnicalPlanningAdvice(string DraftBasis, string Rationale, string RevisitWhen);
public sealed record KickoffSelection(string FirstEligible, string Selected, string Direction);

public static class ProducerPhaseResolver
{
    public static ProducerManagementPhase Derive(
        WorkstreamDetail workstream,
        IReadOnlyCollection<WorkstreamGateSummary> gates)
    {
        static bool Approved(IReadOnlyCollection<WorkstreamGateSummary> values, string key) =>
            values.Any(x => x.Key == key && x.Status == WorkstreamGateStatuses.Approved);

        return workstream.LifecycleStage switch
        {
            "intake" => ProducerManagementPhase.HandoffAndCharterValidation,
            "concept" when !Approved(gates, "vision-approved") => ProducerManagementPhase.HandoffAndCharterValidation,
            "concept" => ProducerManagementPhase.ProductionPlanAndTeamReadiness,
            "pre-production" when !Approved(gates, "pre-production-ready") =>
                ProducerManagementPhase.ProductionPlanAndTeamReadiness,
            "pre-production" => ProducerManagementPhase.BoardPipelineAndSprintReadiness,
            "prototype" or "vertical-slice" => ProducerManagementPhase.PrototypeAndVerticalSliceDelivery,
            "production" => ProducerManagementPhase.ProductionCadenceAndMilestoneControl,
            "alpha" or "beta" or "release-candidate" => ProducerManagementPhase.AlphaBetaAndReleaseReadiness,
            "launch" or "post-launch-stabilization" => ProducerManagementPhase.LaunchAndStabilization,
            "live-operations" or "closure" => ProducerManagementPhase.LiveOperationsRetrospectiveAndClosure,
            _ => ProducerManagementPhase.HandoffAndCharterValidation
        };
    }
}

public static class ProducerCapacityPolicy
{
    public static ProducerCapacityAssessment Evaluate(
        string roleKey,
        bool requiredRoleVacant,
        WorkFlowTeamMetrics team,
        WorkFlowPrincipalMetrics? role,
        ProducerMetricSnapshot? previous,
        bool dependencyDelay = false,
        bool toolingFailure = false)
    {
        if (requiredRoleVacant)
            return Proposal(roleKey, "Profile-required role is vacant.", "vacancy", team, role);
        if (role is null || team.CompletedSprintCount < 2 || role.CompletedStageCount < 10)
            return new("InsufficientData", roleKey, null,
                "Capacity growth requires two completed sprints and ten attributed completed stages.",
                Fingerprint(roleKey, team, role, "insufficient"));
        if (dependencyDelay || toolingFailure || role.ReworkRatePercent >= 20m)
            return new("ImprovementCommitment", roleKey, null,
                dependencyDelay ? "Resolve dependency delay before changing capacity."
                    : toolingFailure ? "Resolve tooling failure before changing capacity."
                    : "Reduce rework and stabilize requirements before changing capacity.",
                Fingerprint(roleKey, team, role, "improvement"));

        var previousRole = previous?.Principals.Where(x => x.RoleKey == roleKey)
            .OrderByDescending(x => x.CompletedStageCount).FirstOrDefault();
        var sustained = previous?.Team.IsOverCapacity == true && team.IsOverCapacity;
        var milestoneImpact = team.ProjectedSprintCount > 1m && team.RemainingPoints > 0m;
        var backlogPressure = role.PendingDemand > Math.Max(1m, role.ThroughputPerWeek);
        var worseningP85 = previousRole is not null && role.P85CycleTimeHours > previousRole.P85CycleTimeHours * 1.1m;
        var capacityBlocking = role.BlockedCount > 0 && role.BlockedDurationHours >= 8m;
        if (sustained && milestoneImpact && (backlogPressure || worseningP85 || capacityBlocking))
            return Proposal(roleKey,
                "Sustained capacity pressure is forecast to affect a milestone and is corroborated by trusted flow data.",
                "growth", team, role);
        return new("NoChange", roleKey, null,
            "Trusted evidence does not yet justify a capacity change.",
            Fingerprint(roleKey, team, role, "no-change"));
    }

    private static ProducerCapacityAssessment Proposal(
        string roleKey, string rationale, string kind, WorkFlowTeamMetrics team, WorkFlowPrincipalMetrics? role) =>
        new("ProposeCapacity", roleKey, 1, rationale, Fingerprint(roleKey, team, role, kind));

    private static string Fingerprint(
        string roleKey, WorkFlowTeamMetrics team, WorkFlowPrincipalMetrics? role, string kind) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            roleKey, kind, team.CompletedSprintCount, team.ProjectedSprintCount, team.RemainingPoints,
            role?.CompletedStageCount, role?.PendingDemand, role?.P85CycleTimeHours,
            role?.BlockedDurationHours, role?.ReworkRatePercent
        })))).ToLowerInvariant();
}

public sealed record ProducerCapacityAssessment(
    string Disposition,
    string RoleKey,
    int? CapacityDelta,
    string Rationale,
    string EvidenceFingerprint);

public static class ProducerPolicyFingerprint
{
    public static string ForPlanning(Guid workstreamId, long teamRevision, string profileDigest, string handoffDigest) =>
        Digest($"{workstreamId:D}|{profileDigest}|{handoffDigest}");

    public static string Digest(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
