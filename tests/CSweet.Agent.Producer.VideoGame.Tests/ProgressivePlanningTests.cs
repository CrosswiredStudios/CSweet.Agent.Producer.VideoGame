using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSweet.Agent.SDK.VideoGame.Contracts;
using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed partial class ProgressivePlanningTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retained_62417_review_requires_the_original_Story_before_resending(bool wrongStory)
    {
        var f = new Fixture(adaptive: true);
        var kickoff = await f.Review(null);
        var failed = f.Refinement!;
        var turn = failed.Turns.Single();
        var payload = JsonNode.Parse(turn.Artifact!.Payload.GetRawText())!.AsObject();
        var original = Assert.Single(f.ReviewDocuments.Values);
        var structured = original.Revisions[0].Content.Split("\n\n```json\n").Last().Split("\n```")[0];
        var body = JsonNode.Parse(structured)!.AsObject();
        if (wrongStory) body["storyKey"] = "different.story";
        var content = "# Story planning review\n\n```json\n" + body.ToJsonString() + "\n```";
        var revision = original.Revisions[0] with { Id = Guid.NewGuid(), Content = content,
            ContentSha256 = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content))) };
        var legacy = original with { Id = Guid.NewGuid(), DocumentType = "video-game.story-review.v1", Revisions = [revision] };
        f.Runtime.RegisterCapability<JsonElement, ArtifactDocument>(PlatformCapabilities.ArtifactRead, (r, _) =>
        {
            Assert.Equal(legacy.Id, r.GetProperty("artifactId").GetGuid());
            return Task.FromResult(legacy);
        });
        payload.Remove("storyReview");
        payload["documentReferences"] = JsonSerializer.SerializeToNode(new[] {
            new CollaborationDocumentReference(legacy.Id, revision.Id, revision.ContentSha256) }, JsonSerializerOptions.Web);
        const string reason = "The Producer needs to resend the Story review for this draft. The pinned planning review does not match its project, revision and digest.";
        f.Refinement = failed with { Status = "Blocked", FinalSummary = reason,
            Turns = [turn with { Artifact = turn.Artifact with { Payload = JsonSerializer.SerializeToElement(payload) } }] };
        f.Runtime.RegisterCapability<ListAgentCoordinationRequest, AgentCoordinationSessions>(
            CommunicationCapabilities.CoordinationList, (_, _) => Task.FromResult(new AgentCoordinationSessions([]) { Contributions = new([failed.Id], null) }));
        var saved = kickoff.Progress with { PendingStoryKey = null, RefinementSessionId = null, StoryRetries = 6,
            FailedStorySessionId = failed.Id, StoryRetryReason = reason };
        var result = await f.Review(saved);
        if (wrongStory)
        {
            Assert.Contains("different planning request", result.Blocker);
            Assert.Single(f.Starts);
            return;
        }
        Assert.Null(result.Blocker);
        Assert.Equal(0, result.Progress.StoryRetries);
        var replacement = f.Starts[1].Artifact!.Payload;
        var pin = replacement.GetProperty("storyReview").Deserialize<CollaborationDocumentReference>(JsonSerializerOptions.Web)!;
        Assert.Equal(original.Id, pin.DocumentId);
        Assert.Equal(original.Revisions[0].ContentSha256, pin.ContentSha256);
        Assert.Equal(payload["progressivePlanning"]!.ToJsonString(), replacement.GetProperty("progressivePlanning").GetRawText());
        f.CompleteRefinement();
        Assert.NotNull((await f.Review(result.Progress)).Session);
    }

    [Fact]
    public async Task Actual_cycles_are_rejected_before_review_even_when_both_keys_exist()
    {
        var f = new Fixture(adaptive: true);
        var kickoff = await f.Review(null);
        f.CompleteRefinement();
        var proposal = f.Detail! with { DeliveryItems = f.Detail!.DeliveryItems.Select(t =>
            t.ProposalKey == "implementation" ? t with { DependencyProposalKeys = ["qa"] } : t).ToArray() };
        var evidence = SpecialistAgent.ReadProgressiveEvidence(f.DetailArtifact!)!;
        Assert.Contains("cycle", Assert.Throws<InvalidOperationException>(() => SpecialistAgent.ValidateProgressiveProposal(
            f.Outline, f.Evidence, proposal, evidence, [], kickoff.Progress.PendingStoryKey)).Message);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Exhausted_refinement_recovers_once_per_contract(bool legacy, bool targeted)
    {
        var f = new Fixture(adaptive: true);
        var first = await f.Review(null);
        var failed = f.Refinement!;
        var turn = failed.Turns.Single();
        var payload = JsonNode.Parse(turn.Artifact!.Payload.GetRawText())!;
        var scope = payload["progressivePlanning"]!.AsObject();
        if (legacy) payload.AsObject().Remove("refinementContract");
        const string oldBasis = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        scope["draftBasis"] = oldBasis;
        string story = scope["storyKey"]!.ToString();
        var draft = Guid.NewGuid();
        if (targeted)
        {
            scope["previousDraft"] = draft;
            scope["ticketCorrections"] = new JsonObject { ["task-2"] = "Preserve the interactive check." };
            scope["previousDigest"] = "retained-digest";
        }
        const string diagnostic = "Leaf 2 cannot verify interactive evidence with browserVerification none; reassign the check.";
        failed = failed with { Status = "Blocked", FinalSummary = diagnostic,
            Turns = [turn with { Artifact = turn.Artifact with { Payload = JsonSerializer.SerializeToElement(payload) } }] };
        f.Refinement = failed;
        f.Runtime.RegisterCapability<ListAgentCoordinationRequest, AgentCoordinationSessions>(
            CommunicationCapabilities.CoordinationList, (_, _) => Task.FromResult(new AgentCoordinationSessions([]) { Contributions = new([failed.Id], null) }));
        var saved = first.Progress with { RefinementSessionId = null, PendingStoryKey = null, FailedStorySessionId = failed.Id,
            StoryRetries = 6, StoryRetryReason = diagnostic, AcceptedBases = new Dictionary<string, string> { [story] = oldBasis } };
        var result = await f.Review(saved);
        if (!legacy)
        {
            Assert.Contains(diagnostic, result.Blocker);
            Assert.Single(f.Starts);
            return;
        }
        Assert.Null(result.Blocker);
        Assert.Equal(0, result.Progress.StoryRetries);
        Assert.Equal(2, f.Starts.Count);
        var next = f.Starts.Last().Artifact!.Payload.GetProperty("progressivePlanning");
        Assert.Equal(SpecialistAgent.OwnershipContractRevision, f.Starts.Last().Artifact!.Payload.GetProperty("refinementContract").GetString());
        Assert.NotEqual(oldBasis, next.GetProperty("draftBasis").GetString());
        if (targeted)
        {
            Assert.Equal(draft, next.GetProperty("previousDraft").GetGuid());
            Assert.Equal("retained-digest", next.GetProperty("previousDigest").GetString());
            Assert.Equal("Preserve the interactive check.", next.GetProperty("ticketCorrections").GetProperty("task-2").GetString());
        }
        f.CompleteRefinement();
        var admitted = await f.Review(result.Progress);
        Assert.NotNull(admitted.Session);
        Assert.Contains(story, admitted.Progress.DetailedStoryKeys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Brickfall_unusable_dependency_pin_returns_to_its_technical_owner_before_admission(bool legacyRetryBlocked)
    {
        var f = new Fixture(adaptive: true);
        var kickoff = await f.Review(null);
        var source = f.Refinement!.Turns.Single();
        f.CompleteRefinement();
        string[] criteria = ["An exact Phaser version and reproducible lockfile are committed and integrated.",
            "A focused executed check proves the installed Phaser version matches the committed pin."];
        var pin = f.Detail!.DeliveryItems.Last() with {
            ProposalKey = "dependency-pin-phaser", AcceptanceCriteria = criteria, BrowserVerification = GameBrowserVerification.None,
            InteractionCriteria = [0, 1], CriterionBindings = criteria.Select((text, index) =>
                new GameCriterionBinding("key-" + index, "dependency-pin-phaser", text, true)).ToArray()
        };
        var artifact = f.DetailArtifact!;
        var payload = JsonNode.Parse(artifact.Payload.GetRawText())!.AsObject();
        payload["DeliveryItems"]!.AsArray().Add(JsonSerializer.SerializeToNode(pin));
        var completed = f.Refinement!;
        f.Refinement = completed with { Turns = [source, completed.Turns.Single() with {
            Artifact = artifact with { Payload = JsonSerializer.SerializeToElement(payload) } }] };

        var returned = await f.Review(kickoff.Progress);

        Assert.Contains("dependency-pin-phaser", returned.Retry);
        Assert.Equal(completed.Id, returned.Progress.FailedStorySessionId);
        Assert.Null(returned.Session);
        Assert.Empty(returned.Progress.DetailedStoryKeys);

        var rejected = f.Refinement;
        var progress = returned.Progress;
        if (legacyRetryBlocked)
        {
            var blocked = rejected with { Id = Guid.NewGuid(), Status = "Blocked", Turns = [source],
                FinalSummary = "Progressive planning cannot replace validated scope or a saved increment." };
            f.Runtime.RegisterCapability<ReadAgentCoordinationRequest, AgentCoordinationSession>(
                CommunicationCapabilities.CoordinationRead, (q, _) => Task.FromResult(
                    q.SessionId == blocked.Id ? blocked : q.SessionId == rejected.Id ? rejected : f.Refinement!));
            f.Runtime.RegisterCapability<ListAgentCoordinationRequest, AgentCoordinationSessions>(
                CommunicationCapabilities.CoordinationList, (_, _) => Task.FromResult(
                    new AgentCoordinationSessions([]) { Contributions = new([blocked.Id, rejected.Id], null) }));
            progress = progress with { FailedStorySessionId = blocked.Id, StoryRetries = 6, StoryRetryReason = blocked.FinalSummary };
        }
        var corrected = await f.Review(progress);
        var replacement = f.Starts.Last();
        Assert.Equal(artifact.Digest, replacement.Artifact!.Payload.GetProperty("rejectedDraftDigest").GetString());
        var originalScope = source.Artifact!.Payload.GetProperty("progressivePlanning");
        var replacementScope = replacement.Artifact!.Payload.GetProperty("progressivePlanning");
        var story = originalScope.GetProperty("storyKey").GetString()!;
        Assert.Equal(story, corrected.Progress.PendingStoryKey);
        Assert.Equal(rejected.Id, replacementScope.GetProperty("previousDraft").GetGuid());
        Assert.NotEqual(originalScope.GetProperty("draftBasis").GetString(), corrected.Progress.AcceptedBases[story]);
        Assert.Equal(corrected.Progress.AcceptedBases[story], replacementScope.GetProperty("draftBasis").GetString());
        Assert.Equal(originalScope.GetProperty("outlineDigest").GetString(), replacementScope.GetProperty("outlineDigest").GetString());
        Assert.Contains("dependency-pin-phaser", replacement.InitialMessage);
        f.CompleteRefinement();
        var admitted = await f.Review(corrected.Progress);
        Assert.NotNull(admitted.Session);
        Assert.Contains(story, admitted.Progress.DetailedStoryKeys);
    }

    [Theory]
    [InlineData(1, false, true, true)]
    [InlineData(0, true, true, true)]
    [InlineData(0, false, true, false)]
    [InlineData(0, true, false, false)]
    public async Task PrismBreakDetachedCompletedStoryReachesAdmissionBeforeCachedWait(
        int retries, bool reopened, bool sameBasis, bool shouldReview)
    {
        var f = new Fixture(adaptive: true);
        var first = await f.Review(null);
        var request = Assert.Single(f.Starts).Artifact!;
        f.CompleteRefinement();
        var answer = f.Refinement!.Turns.Last();
        var completed = f.Refinement! with {
            SourceKind = "Board",
            Turns = [new(Guid.NewGuid(), 0, f.Session.Initiator.OrganizationUserId, "Continue", "Refine the chosen Story",
                DateTimeOffset.UtcNow, new(request.Type, request.SchemaVersion, request.Key, request.PageOrdinal,
                    request.IsFinalPage, request.Payload, "original-request")),
                .. (reopened ? new[] { answer with { Ordinal = 1, Disposition = "Blocked", Artifact = null } } : []),
                answer with { Ordinal = 2 }]
        };
        f.Refinement = completed;
        f.Runtime.RegisterCapability<ListAgentCoordinationRequest, AgentCoordinationSessions>(
            CommunicationCapabilities.CoordinationList, (query, _) => {
                Assert.Equal(f.Cycle.BoardId, query.BoardContributions!.BoardId);
                return Task.FromResult(new AgentCoordinationSessions([]) { Contributions = new([completed.Id], null) });
            });
        var detached = first.Progress with { RefinementSessionId = null, PendingStoryKey = null, StoryRetries = retries,
            AcceptedBases = sameBasis ? first.Progress.AcceptedBases : new Dictionary<string,string> { [first.Progress.PendingStoryKey!] = "superseding basis" },
            AdmissionReviewBasis = null, StoryRetryReason = retries > 0 ? "Invalid task index" : null };
        var result = await SpecialistAgent.AdvanceProgressivePlanningAsync(f.Cycle.BoardId, f.Roster, f.Cycle,
            [], f.Member, f.Session, f.Artifact, f.Outline, detached, f.Runtime.CreateContext(), default,
            (_, _, _, _, _, draft) => Task.FromResult(draft is null
                ? new SpecialistAgent.ReviewEffects(null, false, false, "Cached pause from before the specialist reply", "old") { Disposition = "wait" }
                : new SpecialistAgent.ReviewEffects(draft.Story.ProposalKey, false, true, "Reviewed returned evidence", "new")));
        Assert.Null(result.Blocker);
        if (shouldReview) Assert.Equal(completed.Id, result.Session?.Id);
        else Assert.Equal("Cached pause from before the specialist reply", result.Waiting);
        Assert.Single(f.Starts);
    }

    [Fact]
    public async Task Rereading_the_published_story_preserves_the_failed_successor_for_recovery()
    {
        var f = new Fixture(adaptive: true);
        var kickoff = await f.Review(null);
        f.CompleteRefinement();
        var first = await f.Review(kickoff.Progress);
        var published = first.Progress with { LastPublishedSessionId = first.Session!.Id, ScheduledArtifactDigest = f.DetailArtifact!.Digest };
        var ahead = await f.Review(published);
        var story = ahead.Progress.DraftStoryKey!;
        var failed = f.Refinement! with { Status = "Blocked" };
        f.Refinement = failed;
        var interrupted = published with { FailedStorySessionId = failed.Id, StoryRetries = 1, StoryRetryReason = "Invalid draft",
            AcceptedBases = new Dictionary<string,string>(published.AcceptedBases) { [story] = ahead.Progress.DraftBasis! } };
        var result = await SpecialistAgent.AdvanceProgressivePlanningAsync(f.Cycle.BoardId, f.Roster, f.Cycle,
            [], f.Member, f.Session, f.Artifact, f.Outline, interrupted, f.Runtime.CreateContext(), default,
            (_, _, _, _, _, _) => Task.FromResult(new SpecialistAgent.ReviewEffects(null, true, false, "Waiting for direction", "prior") { Disposition = "wait" }),
            new SpecialistAgent.OwnershipReview([], []));
        Assert.Null(result.Blocker);
        Assert.Equal("Waiting for direction", result.Waiting);
        Assert.Equal(failed.Id, result.Progress.FailedStorySessionId);
        Assert.Equal(1, result.Progress.StoryRetries);
        Assert.Equal("Invalid draft", result.Progress.StoryRetryReason);
        Assert.Equal(2, f.Starts.Count);
    }

    [Fact]
    public async Task Recorded_direction_reuses_frozen_scope_and_detailed_work_without_reopening_implementation()
    {
        var f = new Fixture(); var first = await f.Advance(null); f.CompleteRefinement();
        var refined = await f.Advance(first.Progress);
        var progress = refined.Progress with { ScheduledArtifactDigest = f.DetailArtifact!.Digest };
        var reviewed = f.Outline with { DeliveryItems = f.Outline.DeliveryItems.Select(x => x with { Title = "Reviewed " + x.Title }).ToArray() };
        var directions = new string('e', 64);
        var canonical = new { Plan = new { reviewed.DeliveryItems, reviewed.FeasibilityFindings, reviewed.TechnicalConstraints, reviewed.OpenFeasibilityDecisions, DependencyPins = Array.Empty<object>() }, Coverage = f.Evidence.ScopeCoverage };
        var evidence = f.Evidence with { ScopeKey = SpecialistAgent.ProgressiveScopeKey(f.Cycle, directions), DirectionsDigest = directions,
            OutlineDigest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(canonical))) };
        var payload = JsonSerializer.SerializeToNode(reviewed)!.AsObject();
        payload["progressivePlanning"] = JsonSerializer.SerializeToNode(evidence, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var artifact = f.Artifact with { Payload = JsonSerializer.SerializeToElement(payload), Digest = "reviewed-directions" };
        var next = await SpecialistAgent.AdvanceProgressivePlanningAsync(f.Cycle.BoardId, f.Roster, f.Cycle, [], f.Member,
            f.Session, artifact, reviewed, progress, f.Runtime.CreateContext(), default);
        Assert.Null(next.Blocker); Assert.NotNull(next.Session); Assert.Empty(next.ReviewedAuthorityQuestions!);
        Assert.Equal(progress.ScopeKey, next.Progress.ScopeKey); Assert.Equal(progress.OutlineDigest, next.Progress.OutlineDigest);
        Assert.Equal(progress.DetailedStoryKeys, next.Progress.DetailedStoryKeys); Assert.Single(f.Starts);
        Assert.Equal(f.DetailArtifact.Digest, next.Session.Turns.Last().Artifact!.Digest);
        var repeat = await SpecialistAgent.AdvanceProgressivePlanningAsync(f.Cycle.BoardId, f.Roster, f.Cycle, [], f.Member,
            f.Session, artifact, reviewed, progress with { ReviewedDirectionsDigest = directions }, f.Runtime.CreateContext(), default);
        Assert.Null(repeat.Blocker); Assert.Null(repeat.Session); Assert.NotNull(repeat.Waiting); Assert.Single(f.Starts);
    }

    [Theory]
    [InlineData("accepted-package")][InlineData("hierarchy")][InlineData("sources")][InlineData("wrong-progress")]
    public void Direction_reconciliation_rejects_changed_accepted_scope_or_foreign_evidence(string scenario)
    {
        var f = new Fixture(); f.CompleteRefinement(); var detail = f.Detail!;
        var retainedEvidence = SpecialistAgent.ReadProgressiveEvidence(f.DetailArtifact!)!;
        var progress = new ProgressivePlanningProgress(f.Evidence.ScopeKey, f.Evidence.OutlineDigest, f.Evidence.DirectionsDigest, ["playable"]);
        var reviewed = f.Outline;
        var evidence = f.Evidence with { DirectionsDigest = new string('e', 64) };
        if (scenario == "accepted-package") reviewed = reviewed with { Cycle = f.Cycle with { ApprovedPackageDigest = "changed" } };
        if (scenario == "hierarchy") reviewed = reviewed with { DeliveryItems = reviewed.DeliveryItems.Select(x => x.ProposalKey == "playable" ? x with { ParentProposalKey = "final" } : x).ToArray() };
        if (scenario == "sources") evidence = evidence with { ScopeCoverage = [] };
        if (scenario == "wrong-progress") progress = progress with { ScopeKey = "foreign" };
        Assert.Throws<InvalidOperationException>(() => SpecialistAgent.RetainScopeAfterPlanningDirection(reviewed, evidence, detail, retainedEvidence, progress));
    }

    [Fact]
    public void Real_Technical_Director_outline_digest_is_accepted_and_still_rejects_scope_changes()
    {
        // Generated by Technical Director 4.2.1 GenerateProgressivePlanningAsync from
        // its retained contract example, with no model call; not a Producer-built hash.
        var payload = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"Fixtures","technical-director-4.2.1-outline.json"))).RootElement.Clone();
        var artifact = new AgentCoordinationArtifact("video-game.production.technical-delivery-proposal.v1","1.0","plan",1,true,payload,"transport-digest");
        var outline = payload.Deserialize<GameTechnicalDeliveryProposalV1>()!;
        var evidence = SpecialistAgent.ReadProgressiveEvidence(artifact)!;
        SpecialistAgent.ValidateProgressiveProposal(outline,evidence,outline,evidence,[],null);
        var changed = outline with { DeliveryItems = outline.DeliveryItems.Select(x => x with { Title=x.Title+" changed" }).ToArray() };
        Assert.Throws<InvalidOperationException>(()=>SpecialistAgent.ValidateProgressiveProposal(changed,evidence,changed,evidence,[],null));
        Assert.Throws<InvalidOperationException>(()=>SpecialistAgent.ValidateProgressiveProposal(outline,evidence,outline,
            evidence with { OutlineDigest=new string('0',64) },[],null));
        var capture = Environment.GetEnvironmentVariable("CSWEET_COMPLETED_OUTLINE_CAPTURE");
        if (!string.IsNullOrWhiteSpace(capture))
        {
            var live = JsonDocument.Parse(File.ReadAllText(capture)).RootElement.Clone();
            var delivered = live.Deserialize<GameTechnicalDeliveryProposalV1>()!;
            var liveArtifact = artifact with { Payload=live };
            var liveEvidence = SpecialistAgent.ReadProgressiveEvidence(liveArtifact)!;
            SpecialistAgent.ValidateProgressiveProposal(delivered,liveEvidence,delivered,liveEvidence,[],null);
        }
    }

    [Fact]
    public async Task Invalid_progressive_state_becomes_a_settled_technical_block_instead_of_an_attention_retry_loop()
    {
        var f = new Fixture();
        var invalidProgress = new ProgressivePlanningProgress(f.Evidence.ScopeKey,new string('0',64),f.Evidence.DirectionsDigest,[]);
        var failed = await f.Advance(invalidProgress);
        Assert.NotNull(failed.Blocker); Assert.Contains("[csweet.planning.generator]",failed.Blocker); Assert.Empty(f.Items); Assert.Empty(f.Starts);
        var task = JsonSerializer.Deserialize<PersonalTodoItem>("{}")! with { Status="Blocked",BlockReason="Repeated issue: "+failed.Blocker };
        Assert.True(SpecialistAgent.IsSettledPlanningBlock(task,"producer-planning:workstream"));
        task=task with { Id=Guid.NewGuid(),CorrelationId="producer-planning:workstream" };
        var requeues=0;
        f.Runtime.RegisterCapability<object,PersonalTodoDirectory>(PersonalTodoCapabilities.Read,(_,_)=>
            Task.FromResult(new PersonalTodoDirectory([new(Guid.NewGuid(),Guid.NewGuid(),"Producer",null,null,1,[task])])));
        f.Runtime.RegisterCapability<RequeuePersonalTodoItemRequest,PersonalTodoItem>(PersonalTodoCapabilities.Requeue,(_,_)=> {
            requeues++; return Task.FromResult(task);
        });
        for(var pass=0;pass<8;pass++)
            Assert.Equal(task.Id,(await SpecialistAgent.EnsureCommitmentAsync("producer-planning:workstream","Plan","Retain scope","High",
                new PersonalTodoWorkContext { WorkstreamId=f.Cycle.WorkstreamId,TeamId=f.Cycle.TeamId,BoardId=f.Cycle.BoardId,SourceFingerprint=f.Cycle.PlanningFingerprint },
                f.Runtime.CreateContext(),default)).Id);
        Assert.Equal(0,requeues);
    }

    [Fact]
    public async Task Publish_outline_then_refine_one_increment_and_wait_for_real_aggregate_acceptance()
    {
        var f = new Fixture();
        var first = await f.Advance(null);
        Assert.Null(first.Blocker); Assert.NotNull(first.Waiting);
        Assert.Equal(4, f.Items.Count);
        Assert.All(f.Items, item => Assert.Equal(WorkItemExecutionModes.Container, item.ExecutionMode));
        Assert.Equal("playable", Assert.Single(f.Starts).Artifact!.Payload.GetProperty("progressivePlanning").GetProperty("storyKey").GetString());
        var waiting = await f.Advance(first.Progress);
        Assert.NotNull(waiting.Waiting); Assert.Single(f.Starts); Assert.Equal(4, f.Items.Count);

        f.CompleteRefinement();
        var refined = await f.Advance(first.Progress);
        Assert.NotNull(refined.Session); Assert.Null(refined.Blocker);
        Assert.Equal(new[] { "playable" }, refined.Progress.DetailedStoryKeys);
        await SpecialistAgent.PublishCanonicalBacklogAsync(f.Cycle.BoardId, f.Roster, f.Cycle, [], f.Refinement!, f.DetailArtifact!,
            new(f.Cycle, [], [], [], "accepted"), f.Refinement!, f.DetailArtifact!, f.Detail!, f.Runtime.CreateContext(), default);
        Assert.Equal(6, f.Items.Count);
        Assert.Single(SpecialistAgent.DetailedIncrementEpicIds(f.Items));
        var progress = refined.Progress with { ScheduledArtifactDigest = f.DetailArtifact!.Digest };
        // Live incident: unrelated human release-QA Epic/Story/Task all had this
        // same title prefix and no proposal provenance. Preserve all three.
        for (var extra = 0; extra < 3; extra++) f.Items.Add(f.Items[0] with {
            Id = Guid.NewGuid(), Title = "[release-qa-follow-up] Deferred device checks", ProposalProvenance = null });
        Assert.NotNull((await f.Advance(progress)).Waiting); Assert.Single(f.Starts);
        for (var i = 0; i < f.Items.Count; i++)
            if (f.Items[i].ExecutionMode == WorkItemExecutionModes.Executable) f.Items[i] = f.Items[i] with { Status = "Done" };
        Assert.NotNull((await f.Advance(progress)).Waiting); Assert.Single(f.Starts); // tasks alone cannot bypass aggregate QA
        var epic = f.Items.Single(x => x.ProposalProvenance?.ProposalItemKey == "prototype");
        var now = DateTimeOffset.UtcNow;
        f.Plans.Add(new(Guid.NewGuid(), f.Cycle.WorkstreamId, "Prototype", f.Person.OrganizationUserId, "Active", 1, 1,
            [epic.Id], [], [], [], now, now));
        Assert.NotNull((await f.Advance(progress)).Waiting); Assert.Single(f.Starts);
        f.Plans[0] = f.Plans[0] with { Status = "Completed" };
        var next = await f.Advance(progress);
        Assert.Null(next.Blocker); Assert.Equal("remaining", next.Progress.PendingStoryKey); Assert.Equal(2, f.Starts.Count);
        Assert.Equal(9, f.Items.Count); // future Story has no executable work yet; follow-ups survive
    }

    [Fact]
    public void Duplicate_authoritative_proposal_keys_fail_with_an_actionable_diagnostic()
    {
        var original = JsonSerializer.Deserialize<WorkItem>("{}")! with { Id = Guid.NewGuid(), Status = "Ready",
            ProposalProvenance = new(Guid.NewGuid(), "accepted", "implementation") };
        var error = Assert.Throws<InvalidOperationException>(() => SpecialistAgent.ProgressivePublishedItems(
            [original, original with { Id = Guid.NewGuid() }], new HashSet<string> { "implementation" }));
        Assert.Contains("duplicate published proposal identities", error.Message);
    }

    [Fact]
    public void Scope_is_frozen_and_future_work_or_weakened_criteria_cannot_be_published()
    {
        var f = new Fixture(); f.CompleteRefinement();
        var current = SpecialistAgent.ReadProgressiveEvidence(f.DetailArtifact!)!;
        SpecialistAgent.ValidateProgressiveProposal(f.Outline, f.Evidence, f.Detail!, current, [], "playable");
        foreach (var invalid in new[] {
            f.Detail! with { DeliveryItems = f.Detail!.DeliveryItems.Select(x => x.ProposalKey == "remaining" ? x with { Title = "Reduced scope" } : x).ToArray() },
            f.Detail! with { DeliveryItems = f.Detail!.DeliveryItems.Select(x => x.ProposalKey == "implementation" ? x with { ParentProposalKey = "remaining" } : x).ToArray() },
            f.Detail! with { DeliveryItems = f.Detail!.DeliveryItems.Select(x => !SpecialistAgent.IsScopeContainer(x) ? x with { AcceptanceCriteria = new[] { "Weaker" } } : x).ToArray() },
            f.Detail! with { Cycle = f.Cycle with { ApprovedPackageDigest = "changed" } }
        }) Assert.Throws<InvalidOperationException>(() => SpecialistAgent.ValidateProgressiveProposal(f.Outline, f.Evidence, invalid, current, [], "playable"));
        Assert.Null(SpecialistAgent.NextProgressiveStory(f.Outline.DeliveryItems, new HashSet<string> { "playable" }, new HashSet<string>()));
        Assert.Equal("remaining", SpecialistAgent.NextProgressiveStory(f.Outline.DeliveryItems, new HashSet<string> { "playable" }, new HashSet<string> { "playable" }));
    }

    [Fact]
    public async Task Breakout_draft_survives_collision_and_restart_without_publishing_scoring()
    {
        var f = new Fixture(adaptive: true);
        var kickoff = await f.Review(null);
        Assert.Null(kickoff.Blocker);
        Assert.All(f.Items, item => Assert.Equal("Epic", item.Kind));
        Assert.Equal("prototype.story-1", kickoff.Progress.PendingStoryKey);
        f.CompleteRefinement();
        var first = await f.Review(kickoff.Progress);
        Assert.NotNull(first.Session);
        await SpecialistAgent.PublishCanonicalBacklogAsync(f.Cycle.BoardId, f.Roster, f.Cycle, [], f.Refinement!, f.DetailArtifact!,
            new(f.Cycle, [], [], [], "accepted"), f.Refinement!, f.DetailArtifact!, f.Detail!, f.Runtime.CreateContext(), default);
        var progress = first.Progress with { ScheduledArtifactDigest = f.DetailArtifact!.Digest, LastPublishedSessionId = first.Session!.Id };
        var draft = await f.Review(progress);
        Assert.Equal("final.story-1", draft.Progress.DraftStoryKey);
        var interrupted = await f.Review(draft.Progress, draft: false);
        Assert.Equal(draft.Progress.DraftSessionId, interrupted.Progress.DraftSessionId);
        Assert.DoesNotContain(f.Items, i => i.ProposalProvenance?.ProposalItemKey == "final.story-1");
        Assert.Equal(2, f.Starts.Count);
        for (var i = 0; i < f.Items.Count; i++)
            if (f.Items[i].Kind == "Task") f.Items[i] = f.Items[i] with { Status = "Done" };
        var story = Assert.Single(f.Items, i => i.Kind == "Story");
        var plan = JsonSerializer.Deserialize<WorkDeliveryPlanResponse>("{}")! with {
            Id = Guid.NewGuid(), Status = "Completed", UpdatedAt = DateTimeOffset.UtcNow, Scopes = [
                new(WorkExecutionScopes.Story, story.Id, f.Cycle.BoardId, 1, [], null!, [])] };
        f.Plans.Add(plan);
        var restarted = JsonSerializer.Deserialize<ProgressivePlanningProgress>(JsonSerializer.Serialize(interrupted.Progress));
        var admitted = await f.Review(restarted);
        Assert.Equal("final.story-1", admitted.Progress.PendingStoryKey);
        Assert.Equal(draft.Progress.DraftSessionId, admitted.Progress.RefinementSessionId);
        Assert.Equal(2, f.Starts.Count);
        Assert.False(SpecialistAgent.OutcomeCoverage(f.Evidence.ScopeCoverage,f.Items,f.Plans,null)[0].Verified);
        var coverage = SpecialistAgent.OutcomeCoverage(f.Evidence.ScopeCoverage, f.Items, f.Plans, null,new HashSet<string>{"brief/rebound"});
        Assert.Equal(plan.Id, Assert.Single(coverage.Single(o => o.Source == "brief/rebound").AcceptancePlans));
        Assert.True(coverage[0].Verified);
        Assert.False(coverage[1].Verified);
        Assert.False(SpecialistAgent.OutcomeCoverage(f.Evidence.ScopeCoverage, f.Items, f.Plans, plan.UpdatedAt.AddSeconds(-1))[0].Verified);

        // Acceptance won the race. The in-flight speculative request can still return a deferral.
        var prior = f.Refinement!;
        var note = new WorkPlanningDeferral("final.story-1", draft.Progress.DraftBasis!, "Wait for the collision response.", "After verification.");
        f.Refinement = prior with { Status = "Completed", Turns = [.. prior.Turns,
            new(Guid.NewGuid(), 1, prior.Target.OrganizationUserId, "Completed", note.Rationale, DateTimeOffset.UtcNow,
                new(WorkPlanningDeferral.ArtifactType, "1.0", f.Cycle.PlanningFingerprint, 1, true,
                    JsonSerializer.SerializeToElement(note, JsonSerializerOptions.Web), "advice"))] };
        var deferred = await f.Review(admitted.Progress);
        Assert.Null(deferred.Progress.PendingStoryKey);
        Assert.Equal(first.Session.Id, deferred.Progress.RefinementSessionId);
        Assert.Equal(note.Rationale, deferred.Progress.TechnicalAdvice![note.Key].Rationale);
        var ready = await f.Review(deferred.Progress);
        Assert.Equal(note.Key, ready.Progress.PendingStoryKey);
        Assert.NotEqual(note.Revision, ready.Progress.AcceptedBases[note.Key]);
        Assert.False(f.Starts.Last().Artifact!.Payload.GetProperty("boardIncrement").GetProperty("provisional").GetBoolean());
        Assert.Equal(3, f.Starts.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Management_change_before_admission_reopens_stale_detail_for_the_same_story(bool retainedBeforeUpgrade)
    {
        var f = new Fixture(adaptive: true);
        var kickoff = await f.Review(null);
        f.CompleteRefinement();
        var original = kickoff.Progress;
        var story = original.PendingStoryKey!;
        var progress = original with { StoryRetries = 7, FailedStorySessionId = Guid.NewGuid(),
            StoryRetryReason = "Progressive planning cannot replace validated scope or a saved increment." };
        if (retainedBeforeUpgrade)
        {
            progress = progress with { DraftSessionId = original.RefinementSessionId, DraftStoryKey = story,
                DraftBasis = original.AcceptedBases[story], DraftDirection = original.DirectionsDigest,
                RefinementSessionId = null, PendingStoryKey = null, AdmissionReviewBasis = null };
            var cycle = new ProducerPlanningCycleState(f.Cycle.WorkstreamId, f.Cycle.BoardId, f.Cycle.TeamId, f.Cycle.PlanningFingerprint,
                null, null, null, null, null, null, DateTimeOffset.UtcNow) { Progressive = progress };
            f.Runtime.RegisterCapability<AgentOperatingStateReadRequest, AgentOperatingStateReadResponse>(PlatformCapabilities.AgentOperatingStateRead,
                (q, _) => Task.FromResult(new AgentOperatingStateReadResponse(new(Guid.NewGuid(), q.StateKey, "portfolio", 1, "Active",
                    new Dictionary<string,string>(), [], "", [], Guid.NewGuid(), JsonSerializer.SerializeToElement(new ProducerOperatingState {
                        PlanningCycles = new Dictionary<Guid,ProducerPlanningCycleState> { [f.Cycle.WorkstreamId] = cycle } }), 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow))));
            var continuation = await SpecialistAgent.ReadProgressiveContinuationAsync(f.Cycle.WorkstreamId, f.Cycle.BoardId,
                f.Cycle.PlanningFingerprint, f.Runtime.CreateContext(), default);
            Assert.Equal(original.RefinementSessionId, continuation?.RetainedReviewSessionId);
        }
        var replacement = await SpecialistAgent.AdvanceProgressivePlanningAsync(f.Cycle.BoardId, f.Roster, f.Cycle,
            [], f.Member, f.Session, f.Artifact, f.Outline, progress, f.Runtime.CreateContext(), default,
            (_, _, _, _, _, draft) => Task.FromResult(draft is null
                ? new SpecialistAgent.ReviewEffects(story, false, true, "Continue this Story", "selection")
                : new SpecialistAgent.ReviewEffects(story, false, false, "Give the Phaser pin to one engineer", "review")));
        Assert.Null(replacement.Blocker);
        Assert.Null(replacement.Session);
        Assert.All(f.Items, item => Assert.Equal("Epic", item.Kind));
        Assert.Equal(2, f.Starts.Count);
        // The review travels as one pinned handoff document rather than in the message text.
        Assert.Contains("using the attached planning review", f.Starts.Last().InitialMessage);
        var payload = f.Starts.Last().Artifact!.Payload;
        var pin = payload.GetProperty("storyReview");
        // The review is also listed with any approved sources so the platform shares it with Victor.
        Assert.Contains(payload.GetProperty("documentReferences").EnumerateArray(), r => r.GetProperty("documentId").GetGuid() == pin.GetProperty("documentId").GetGuid());
        var review = Assert.Single(f.ReviewDocuments.Values, d => d.Id == pin.GetProperty("documentId").GetGuid());
        Assert.Equal("video-game.story-review.handoff.v1", review.DocumentType);
        Assert.Equal(review.Revisions[0].Id, pin.GetProperty("revisionId").GetGuid());
        Assert.Contains("Give the Phaser pin to one engineer", review.Revisions[0].Content);
        Assert.NotEqual(original.AcceptedBases[story], replacement.Progress.AcceptedBases[story]);
        Assert.Equal(kickoff.Progress.PendingStoryKey, replacement.Progress.PendingStoryKey);
        Assert.NotEqual(kickoff.Progress.RefinementSessionId, replacement.Progress.RefinementSessionId);
        Assert.Equal(kickoff.Progress.RefinementSessionId, f.Starts.Last().Artifact!.Payload
            .GetProperty("progressivePlanning").GetProperty("previousDraft").GetGuid());
    }

    [Fact]
    public void Ownership_review_binds_meaning_to_an_exact_criterion_and_keeps_uncovered_constraints_visible()
    {
        var f = new Fixture(adaptive: true);
        GameOutcomeSource[] sources = new[] { "# History", "Paddle rebounds; score once per brick.", "Chromium desktop only." }
            .Select((text, index) => new GameOutcomeSource("source-" + index, Guid.NewGuid(), Guid.NewGuid(), "sha", "author", text)).ToArray();
        var draft = new SpecialistAgent.OwnershipDraft([
            new("Paddle rebounds", [1], [1]), new("Score once per brick", [1], [3])],
            [new("Chromium desktop only", 2, "Neither Epic specifies a target browser.")]);
        var review = SpecialistAgent.BindOwnership(draft, sources, f.Outline.DeliveryItems);
        Assert.Equal(3, review.Coverage.Count);
        Assert.Empty(review.Coverage.Single(x => x.SourceKey == "Chromium desktop only").ProposalKeys);
        Assert.All(review.Commitments, item => Assert.Equal("source-1", Assert.Single(item.Citations)));
        Assert.Equal(f.Outline.DeliveryItems[1].AcceptanceCriteria[0], Assert.Single(review.Commitments[1].Owners).Criterion);
        Assert.Single(review.Gaps);
        var indexed = draft with { Commitments = [draft.Commitments[0] with { ProposedIndexes = [0, 1] }, draft.Commitments[1]] };
        Assert.Throws<AgentModelJsonException>(() => SpecialistAgent.BindOwnership(indexed, sources, f.Outline.DeliveryItems, 3));
        Assert.Throws<AgentModelJsonException>(() => SpecialistAgent.BindOwnership(indexed with { Gaps = [draft.Gaps[0] with { ProposedIndexes = [1] }] }, sources, f.Outline.DeliveryItems, 2));
        SpecialistAgent.BindOwnership(indexed with { Gaps = [draft.Gaps[0] with { ProposedIndexes = [2] }] }, sources, f.Outline.DeliveryItems, 3);
        var wrong = draft with { Commitments = [draft.Commitments[0] with { EvidenceIndexes = [99] }] };
        Assert.Throws<AgentModelJsonException>(() => SpecialistAgent.BindOwnership(wrong, sources, f.Outline.DeliveryItems));
    }

    private sealed class Fixture
    {
        public readonly GameProductionPlanningCycleV1 Cycle;
        public readonly GameTechnicalDeliveryProposalV1 Outline;
        public readonly SpecialistAgent.ProgressiveEvidence Evidence;
        public readonly AgentCoordinationArtifact Artifact;
        public readonly AgentCoordinationParticipant Person = new(Guid.NewGuid(), Guid.NewGuid(), "Victor", "Technical Director");
        public readonly AgentTeammate Member;
        public readonly AgentTeamContext Roster;
        public readonly AgentCoordinationSession Session;
        public AgentCoordinationSession? Refinement;
        public GameTechnicalDeliveryProposalV1? Detail;
        public AgentCoordinationArtifact? DetailArtifact;
        public readonly List<WorkItem> Items = [];
        // Story reviews Gabriel shares with Victor, keyed by idempotency key as the platform deduplicates them.
        public readonly Dictionary<string, ArtifactDocument> ReviewDocuments = new(StringComparer.Ordinal);
        public readonly List<WorkDeliveryPlanResponse> Plans = [];
        public readonly List<StartBoardCoordinationRequest> Starts = [];
        private readonly Dictionary<Guid, AgentCoordinationSession> sessions = [];
        public readonly AgentTestRuntime Runtime;
        public Fixture(bool adaptive = false, bool independent = false)
        {
            Cycle = new(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(), new string('a',64), Guid.NewGuid(), 1, new string('b',64), "concept", "vision", new string('c',64));
            Member = new(Person.OrganizationUserId.ToString(), "Victor", "Agent", null, null, "Peer", "Online") { AgentInstallationId = Person.AgentInstallationId };
            Roster = new(Cycle.TeamId.ToString(), "game", "Game", 1, "", "", [], [], 0, false);
            GameProposedWorkItemV1 Item(string key, string type, string? parent, string[] dependencies) =>
                new(key, type, key, "Preserved agreed " + key, [key + " independently verified"], "game-technical-director", [], [], [], dependencies) { ParentProposalKey = parent };
            Outline = new(Cycle, [Item("prototype", VideoGameWorkItemTypeKeys.Milestone, null, []), Item("playable", VideoGameWorkItemTypeKeys.Feature, "prototype", []),
                Item("final", VideoGameWorkItemTypeKeys.Milestone, null, independent ? [] : ["prototype"]), Item("remaining", VideoGameWorkItemTypeKeys.Content, "final", [])], [], [], [], "outline");
            SpecialistAgent.ProgressiveCoverage[] coverage = [new("document-0:paragraph-0", ["playable"]), new("document-0:paragraph-1", ["remaining"])];
            if (adaptive)
            {
                Outline = Outline with { DeliveryItems = Outline.DeliveryItems.Where(i => i.WorkItemTypeKey == VideoGameWorkItemTypeKeys.Milestone).ToArray() };
                coverage = [new("brief/rebound", ["prototype"]), new("brief/scoring", ["final"])];
            }
            var canonical = new { Plan = new { Outline.DeliveryItems, Outline.FeasibilityFindings, Outline.TechnicalConstraints, Outline.OpenFeasibilityDecisions, DependencyPins = Array.Empty<object>() }, Coverage = coverage };
            var directions = new string('d',64);
            Evidence = new("Outline", (adaptive ? "adaptive:" : "") + SpecialistAgent.ProgressiveScopeKey(Cycle, directions), Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(canonical))), directions, [], coverage) { Adaptive = adaptive };
            Artifact = Wrap(Outline, Evidence, "outline-artifact");
            var now = DateTimeOffset.UtcNow;
            Session = new(Guid.NewGuid(), Guid.NewGuid(), Guid.Empty, Guid.Empty, Guid.Empty, Person, Person, "Plan", "Plan", [], "Completed", 2, 2, null, true, "Complete", now, now, []) { BoardSource = new(Cycle.BoardId) };
            Runtime = new AgentTestRuntime()
                .RegisterCapability<CreateArtifactDocument, ArtifactDocument>(PlatformCapabilities.ArtifactCreate, (r, _) => {
                    if (ReviewDocuments.TryGetValue(r.IdempotencyKey, out var existing)) return Task.FromResult(existing);
                    var revision = new ArtifactRevision(Guid.NewGuid(), 1, null, r.Content,
                        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(r.Content))), "Draft", DateTimeOffset.UtcNow, null, null);
                    return Task.FromResult(ReviewDocuments[r.IdempotencyKey] = new ArtifactDocument(Guid.NewGuid(), r.Title, r.DocumentType, "Draft",
                        revision.Id, null, null, null, null, [revision]) { WorkstreamId = r.WorkstreamId, TeamId = r.TeamId });
                })
                .RegisterCapability<WorkBoardReference, WorkBoardDetail>(WorkItemCapabilities.Read, (_, _) =>
                    Task.FromResult(new WorkBoardDetail(new(Cycle.BoardId, "GAME", "Game", false, false, 1, []), [], Items)))
                .RegisterCapability<CreateWorkItemRequest, WorkItem>(WorkItemCapabilities.Create, (r, _) => {
                    var item = new WorkItem(Guid.NewGuid(), Cycle.BoardId, r.ParentItemId, null, r.Kind, r.Title, r.Description ?? "", "Backlog", "High", null, 0, 1, null)
                    { ExecutionMode = r.Kind == "Task" ? WorkItemExecutionModes.Executable : WorkItemExecutionModes.Container,
                        Planning = r.Planning, PlanningRevision = 1, TypeKey = r.TypeKey,
                        AccountableOrganizationUserId = r.AccountableOrganizationUserId,
                        ProposalProvenance = r.ProposalProvenance, StageAssignments = r.StageAssignments ?? [] };
                    Items.Add(item); return Task.FromResult(item);
                })
                .RegisterCapability<ReviseWorkItemPlanningRequest, WorkItem>(WorkItemCapabilities.RevisePlanning, (r, _) => {
                    var i = Items.FindIndex(x => x.Id == r.ItemId); var item = Items[i] with { Planning = r.Planning, Description = r.Description ?? "",
                        ProposalProvenance = r.ProposalProvenance, StageAssignments = r.StageAssignments ?? [] }; Items[i] = item; return Task.FromResult(item);
                })
                .RegisterCapability<StartBoardCoordinationRequest, AgentCoordinationSession>(CommunicationCapabilities.CoordinationStartBoard, (r, _) => {
                    var a = r.Artifact!;
                    Starts.Add(r); Refinement = Session with { Id = Guid.NewGuid(), SourceKind = "Board", Status = "Active",
                        Turns = [new(Guid.NewGuid(), 0, Session.Initiator.OrganizationUserId, "Continue", r.InitialMessage, DateTimeOffset.UtcNow,
                            new(a.Type, a.SchemaVersion, a.Key, a.PageOrdinal, a.IsFinalPage, a.Payload, "request"))] };
                    sessions[Refinement.Id] = Refinement; return Task.FromResult(Refinement);
                })
                .RegisterCapability<ReadAgentCoordinationRequest, AgentCoordinationSession>(CommunicationCapabilities.CoordinationRead, (r, _) => Task.FromResult(Refinement?.Id == r.SessionId ? Refinement : sessions.GetValueOrDefault(r.SessionId) ?? Refinement!))
                .RegisterCapability<WorkBoardReference, IReadOnlyList<WorkSprint>>(WorkSprintCapabilities.Read, (_, _) => Task.FromResult<IReadOnlyList<WorkSprint>>([]))
                .RegisterCapability<ReadWorkDeliveryPlansRequest, IReadOnlyList<WorkDeliveryPlanResponse>>(WorkDeliveryCapabilities.Read, (_, _) => Task.FromResult<IReadOnlyList<WorkDeliveryPlanResponse>>(Plans));
        }
        public Task<SpecialistAgent.ProgressiveAdvance> Advance(ProgressivePlanningProgress? progress, SpecialistAgent.OwnershipReview? ownership = null) => SpecialistAgent.AdvanceProgressivePlanningAsync(
            Cycle.BoardId, Roster, Cycle, [], Member, Session, Artifact, Outline, progress, Runtime.CreateContext(), default, ownership: ownership);
        public async Task<SpecialistAgent.ProgressiveAdvance> Review(ProgressivePlanningProgress? progress, bool draft = true, bool keep = true)
        {
            return await SpecialistAgent.AdvanceProgressivePlanningAsync(Cycle.BoardId, Roster, Cycle, [], Member, Session, Artifact, Outline,
                progress, Runtime.CreateContext(), default, (_, choices, _, _, _, _) => Task.FromResult(new SpecialistAgent.ReviewEffects(
                    choices.FirstOrDefault()?.ProposalKey, draft, keep, "Test the highest uncertainty first.", draft ? "clean" : "open-collision")));
        }
        public void CompleteRefinement(params string[] additionalTasks)
        {
            var story = Evidence.Adaptive ? Outline.DeliveryItems[0] with { WorkItemTypeKey = VideoGameWorkItemTypeKeys.Feature,
                ParentProposalKey = "prototype", ProposalKey = "prototype.story-1" } : Outline.DeliveryItems[1];
            var leaf = story with { ProposalKey = "implementation", WorkItemTypeKey = VideoGameWorkItemTypeKeys.Task, ParentProposalKey = story.ProposalKey, AccountableRoleKey = "game-engineer" };
            Detail = Outline with { DeliveryItems = [.. Outline.DeliveryItems, .. (Evidence.Adaptive ? new[] { story } : Array.Empty<GameProposedWorkItemV1>()), leaf, leaf with { ProposalKey = "qa", AccountableRoleKey = "game-quality-assurance", DependencyProposalKeys = ["implementation"] },
                .. additionalTasks.Select(key => leaf with { ProposalKey = key, Description = "Brief for " + key })] };
            DetailArtifact = Wrap(Detail, Evidence with { Phase = "Story", DetailedStoryKeys = [story.ProposalKey] }, "detail-artifact");
            Refinement = (Refinement ?? Session) with { Status = "Completed", Turns = [new(Guid.NewGuid(), 1, Person.OrganizationUserId, "complete", "Complete", DateTimeOffset.UtcNow, DetailArtifact)] };
            sessions[Refinement.Id] = Refinement;
        }
        public static AgentCoordinationArtifact Wrap(GameTechnicalDeliveryProposalV1 plan, SpecialistAgent.ProgressiveEvidence evidence, string digest)
        {
            var payload = JsonSerializer.SerializeToNode(plan)!.AsObject();
            payload["progressivePlanning"] = JsonSerializer.SerializeToNode(evidence, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return new("video-game.production.technical-delivery-proposal.v1", "1.0", "plan", 1, true, JsonSerializer.SerializeToElement(payload), digest);
        }
    }
}
