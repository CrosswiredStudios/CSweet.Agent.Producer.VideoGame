using System.Text.Json;
using Microsoft.Extensions.AI;
using CSweet.Agent.SDK;
using CSweet.Agent.Testing;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed partial class BrickstormDeliveryTests
{
    [Theory, Trait("Category", "AgentHarness")]
    [InlineData("successor")]
    [InlineData("missing")]
    [InlineData("unrelated-overlap")]
    [InlineData("publish")]
    [InlineData("repeated-input")]
    [InlineData("demonstration")]
    [InlineData("returned-review")]
    [InlineData("independent")]
    [InlineData("changed-during-review")]
    [InlineData("stale")]
    [InlineData("changed-owner")]
    public Task Unbound_rejection_after_restart_continues_once_with_the_current_owner(string route) => RunCorrectionAsync(route);

    [Theory,Trait("Category","AgentHarness")]
    [InlineData("scope-drift")]
    [InlineData("coverage-drift")]
    [InlineData("interrupted-publication")]
    public Task X2_stale_review_is_reconciled_once_before_the_first_publication(string change) => RunCorrectionAsync(change);

    private sealed class CorrectionModelFactAttribute : FactAttribute
    {
        public CorrectionModelFactAttribute()
        {
            if (TestModelEndpoint.FromEnvironment("CSWEET_CORRECTION") == null)
                Skip = "Set CSWEET_CORRECTION_URL and CSWEET_CORRECTION_MODEL to review the proposed amendment.";
        }
    }

    [CorrectionModelFact, Trait("Category", "LiveModel"), Trait("Category", "AgentHarness")]
    public Task Live_corrective_scope_judgment_publishes_only_the_missing_implementation() =>
        RunCorrectionAsync("publish", live: true);

    private static async Task RunCorrectionAsync(string route, bool live = false)
    {
        var f = new BrickstormFixture(stoppedStatus: "Active", acceptedCycle: true);
        var manager = f.Card.OwnerOrganizationUserId;
        var project = f.Handoff.WorkstreamId;
        var board = f.Card.BoardId;
        // The finding is part of the model-facing report. Freeze just this input
        // across independent live runs while keeping accepted effect IDs fresh.
        var failed = live ? Guid.Parse("c836c66c-4450-49e9-9224-1c654b337afa") : Guid.NewGuid();
        var digest = new string('a', 64);
        var correction = new WorkDeliveryCorrection(Guid.NewGuid(), Guid.NewGuid(), digest, board, manager,
            "NeedsPlanning", 2, [failed], WaitingReason: "No research input owns the implementation.");
        var seed = f.Card with { CorrelationId = $"producer-corrective-planning:{correction.Id:N}",
            WorkContext = f.Card.WorkContext! with { SourceFingerprint = correction.Id.ToString() } };
        const string check = "The Technical Director records the engine, language and library selection, and the desktop Chromium build uses that selected stack in a browser-playable fixed 2D arcade view.";
        var planning = new WorkItemPlanningSpecification(["Research"], ["Record the decision", check]);
        var story = new WorkItem(Guid.NewGuid(), Guid.NewGuid(), null, null, "Story", "Research", "", "Ready", "High", 1, 1, 1, null)
        {
            ParentItemId = Guid.NewGuid(), Planning = planning,
            ProposalProvenance = new(Guid.NewGuid(), new string('b',64), "one")
        };
        var successor = story with { Id = Guid.NewGuid(), Title = "Demonstrate the result",
            ProposalProvenance = story.ProposalProvenance with { ProposalItemKey = "two" },
            Planning = planning with { DependencyItemIds = [story.Id], AcceptanceCriteria = [route == "unrelated-overlap" ? "Record the decision" : check] } };
        var summary = new WorkBoardSummary(board, "Board", "", false, false, 1, []) { WorkstreamId = project,
            TeamId = seed.WorkContext.TeamId, ManagerOrganizationUserId = route == "changed-owner" ? Guid.NewGuid() : manager };
        var interrupted = route == "interrupted-publication";
        var drift = interrupted || route is "scope-drift" or "coverage-drift";
        var repeatedInput = route=="repeated-input";
        var returned = route == "returned-review";
        var demonstration = returned || route == "demonstration";
        var review = drift || repeatedInput || demonstration || route is "publish" or "independent" or "changed-during-review";
        var detail = new WorkBoardDetail(summary, [], route == "missing" || review ? [story] : [story, successor]);
        var release = new WorkDeliveryScopeSnapshot("Release", null, board, 1, [], planning, []) {
            TicketWorkflow = new(Guid.NewGuid(), []) { CompleteContainerItemIds = [story.Id] } };
        var candidate = new WorkDeliveryCandidate(route == "stale" ? "different" : digest, 1, [],
            [new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), digest)]);
        var stageId = Guid.NewGuid();
        var verdict = new WorkDeliveryReviewResult(digest, false, "Missing build",
            [new("Record the decision",true,"Recorded"), new(check,false,"No build")], ["Supply the executable build"]);
        var stage = new WorkStageExecutionResponse(stageId, "technical-review", "Review", 1, "Completed",
            "AgentInstallation", Guid.NewGuid(), Guid.NewGuid(), null, 1, "changes_requested", verdict.Summary, null, null, DateTimeOffset.UtcNow)
        {
            LatestOutcome = new(stageId, Guid.NewGuid(), "Completed", "changes_requested", verdict.Summary,
                JsonSerializer.SerializeToElement(verdict, JsonSerializerOptions.Web), [], verdict.Findings)
        };
        var plan = new WorkDeliveryPlanResponse(Guid.NewGuid(), project, "Research", manager, "Active", 7, 1, [], [], [release],
            [new(correction.ExecutionId, "Release", null, board, "Blocked", "technical-review", 1, candidate, "Missing build", [stage], [])],
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow) {
                Corrections = [correction], Findings = [new(failed, correction.ExecutionId, digest, "Supply the executable build", "Open", [], null)] };
        if (route == "independent")
            plan = plan with { Corrections = [correction, correction with {
                Id=Guid.NewGuid(), ExecutionId=Guid.NewGuid(), CandidateDigest=new string('b',64), FindingIds=[Guid.NewGuid()] }] };
        var calls = 0;
        f.Runtime.RegisterCapability<ReadWorkItemTypesRequest, WorkItemTypeCatalog>(WorkItemCapabilities.ReadTypes,
            (input, _) => Task.FromResult(new WorkItemTypeCatalog(1, [], [
                new("video-game.milestone.v1","Milestone","Epic",[],[],"game",[]),
                new("video-game.feature.v1","Feature","Story",[],["video-game.milestone.v1"],"game",[]) { ExecutionMode = WorkItemExecutionModes.Container },
                new("video-game.task.v1","Task","Task",[],["video-game.feature.v1"],"game",[]),
                new("video-game.bug.v1","Bug","Bug",[],["video-game.feature.v1"],"game",[])], [])));
        f.Runtime.RegisterCapability<ReadWorkDeliveryPlansRequest, IReadOnlyList<WorkDeliveryPlanResponse>>(WorkDeliveryCapabilities.Read,
            (_, _) => Task.FromResult<IReadOnlyList<WorkDeliveryPlanResponse>>([plan]))
            .RegisterCapability<WorkBoardReference, WorkBoardDetail>(WorkItemCapabilities.Read, (_, _) => Task.FromResult(detail))
            .RegisterCapability<ControlWorkDeliveryPlanRequest, WorkDeliveryPlanResponse>(WorkDeliveryCapabilities.Control, (r, _) => {
                Assert.Equal("defer-evidence", r.Action);
                Assert.Equal(plan.Id, r.PlanId);
                Assert.Equal(7, r.ExpectedRevision);
                calls++;
                plan = plan with { ScopeRevision = 2, Revision = 8, Corrections = [correction with { Status = "Completed" }] };
                return Task.FromResult(plan);
            })
            .RegisterCapability<CompletePersonalTodoItemRequest, PersonalTodoItem>(PersonalTodoCapabilities.Complete,
                (_, _) => Task.FromResult(seed with { Status = "Completed" }))
            .RegisterCapability<AddPersonalTodoItemRequest, PersonalTodoItem>(PersonalTodoCapabilities.Add,
                (_, _) => Task.FromResult(seed with { Id = Guid.NewGuid() }));
        var created = new List<WorkItem>();
        if (live || repeatedInput || demonstration)
        {
            var research = story with { Status = "Completed", Planning = new(["Document only the stack decision. This work excludes implementation."],
                ["Record the decision"]) { DeliveryKind = "Artifact" } };
            detail = detail with { Items = [research] };
        }
        var estimates = new HashSet<string>();
        var reviews = 0;
        var admissions = 0;
        var admitted = new HashSet<string>();
        var reviewDocs = new Dictionary<string, ArtifactDocument>();
        Guid? firstMember = null;
        if (review)
        {
            var required = live || repeatedInput || demonstration ? "The selected stack runs a browser-playable fixed 2D arcade view in desktop Chromium." : check;
            var draft = new WorkRefinementDraft("The research has recorded the selection. Supply only the missing playable result.", [
                new("Epic","Playable loop","Use the recorded stack to produce the approved arcade view.", [required], null, [], null),
                new("Story","Run the loop","Prove the selected stack in desktop Chromium.", [required], 0, [], null),
                new("Task","Implement the loop","Use the recorded engine, language and libraries unchanged. Implement the fixed 2D arcade view and its input loop, build from a clean checkout and launch in desktop Chromium. Capture the build log and a dated observation of input changing the rendered scene for independent verification.", [required], 1, [], "game-engineer")]);
            var inventory = new WorkOutcomePage(project,new(1,0,digest),null,
                [new("approved",check,"outcome",manager,1,null,[],null,0,"Unverified",[],[])],null,[],false,1);
            f.Runtime.RegisterCapability<ReadWorkOutcomesRequest, WorkOutcomePage>(PlatformCapabilities.WorkstreamOutcomesRead,
                (r,_) => { Assert.Equal(project,r.WorkstreamId); return Task.FromResult(inventory); })
            .RegisterCapability<ReconcileWorkOutcomesRequest, WorkOutcomeReceipt>(PlatformCapabilities.WorkstreamOutcomesReconcile,
                (r,_) => {
                    Assert.Equal(interrupted ? admissions : 0,created.Count);
                    Assert.Equal(interrupted ? admissions+1 : drift || repeatedInput ? 2 : 1,reviews);
                    Assert.True(admitted.Add(r.IdempotencyKey));
                    admissions++;
                    Assert.Equal(inventory.Basis,r.Expected);
                    var proposal = Assert.IsType<WorkProposalReview>(r.Proposal);
                    WorkProposalAdmission.Validate(proposal,inventory,r.Expected);
                    if (repeatedInput || demonstration)
                    {
                        var retained=Assert.Single(proposal.Results,r=>r.ProposalItemKeys.Length==0);
                        Assert.Equal(story.Id,Assert.Single(retained.ExistingWorkItemIds!));
                        var current=Assert.Single(proposal.Results,r=>r.ProposalItemKeys.Length>0);
                        Assert.True(current.SeparateReview);
                        Assert.Empty(current.ExistingWorkItemIds!);
                    }
                    Assert.Equal(Assert.Single(proposal.Items,i => i.Executable).Key,
                        Assert.Single(proposal.Results.SelectMany(result => result.ProposalItemKeys).Distinct()));
                    return Task.FromResult(new WorkOutcomeReceipt(project,r.Expected,true,[])
                        { ReviewedProposalDigest=WorkProposalAdmission.Digest(proposal) });
                })
            .RegisterCapability<ReadAgentCoordinationRequest, AgentCoordinationSession>(CommunicationCapabilities.CoordinationRead, (r, _) => {
                var session = f.AcceptedSessions.Values.Single(x => x.Id == r.SessionId);
                if (session.Id != f.AcceptedSessions[f.Requests[0].IdempotencyKey].Id)
                    return Task.FromResult(session);
                return Task.FromResult(session with { Status = "Completed", Turns = [
                    new(Guid.NewGuid(), 1, session.Target.OrganizationUserId, "Completed", "Plan", DateTimeOffset.UtcNow,
                        new(ScopedWorkRefinement.AnswerType, "1.0", f.Requests[0].Artifact!.Key, 1, true,
                            JsonSerializer.SerializeToElement(draft), "retained-answer"))] });
            })
            .RegisterCapability<CreateArtifactDocument, ArtifactDocument>(PlatformCapabilities.ArtifactCreate, (r, _) => {
                if (reviewDocs.TryGetValue(r.IdempotencyKey, out var saved)) return Task.FromResult(saved);
                var revision = new ArtifactRevision(Guid.NewGuid(), 1, null, r.Content,
                    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(r.Content))),
                    "Draft", DateTimeOffset.UtcNow, null, null);
                return Task.FromResult(reviewDocs[r.IdempotencyKey] = new ArtifactDocument(Guid.NewGuid(), r.Title,
                    r.DocumentType, "Draft", revision.Id, null, null, null, null, [revision])
                    { WorkstreamId = r.WorkstreamId, TeamId = r.TeamId });
            })
            .RegisterCapability<object, ArtifactDocument>(PlatformCapabilities.ArtifactRead, (_, _) =>
                Task.FromResult(new ArtifactDocument(f.Handoff.ArtifactId,"Game","scope","Accepted",f.Handoff.AcceptedRevisionId,
                    null,f.Handoff.AcceptedRevisionId,null,null,[new(f.Handoff.AcceptedRevisionId,1,null,check,f.Handoff.RevisionDigest,
                    "Accepted",DateTimeOffset.UtcNow,null,null)]) { WorkstreamId = project }))
            .RegisterCapability<JsonElement, object>(PlatformCapabilities.LlmChatStream, async (request, ct) => {
                reviews++;
                if (demonstration)
                {
                    var input=JsonSerializer.Deserialize<JsonElement>(request.GetProperty("messages")[1].GetProperty("text").GetString()!);
                    Assert.Contains("rendered scene",input.GetProperty("draft").GetRawText());
                    Assert.DoesNotContain("rendered",input.GetProperty("newTerms").GetRawText());
                    var view = input.GetProperty("draft");
                    Assert.DoesNotContain(required, view.GetProperty("containers").GetRawText());
                    var assignment = Assert.Single(view.GetProperty("assignments").EnumerateArray());
                    Assert.Equal(2, assignment.GetProperty("index").GetInt32());
                    var criteria = assignment.GetProperty("requiredReview").GetProperty("criteria");
                    Assert.Equal(required, Assert.Single(criteria.EnumerateArray()).GetString());
                    if (returned) return new { text = File.ReadAllText(Path.Combine(
                        AppContext.BaseDirectory, "Fixtures", "qwen-container-review.json")) };
                    // Preserve the original proposed work and the reviewed assignment links.
                    var replyDocument=System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(
                        AppContext.BaseDirectory,"Fixtures","qwen-proposed-demonstration.json")))!;
                    Assert.False(replyDocument["withinApprovedScope"]!.GetValue<bool>());
                    replyDocument["withinApprovedScope"]=true;
                    replyDocument["materialGaps"]=new System.Text.Json.Nodes.JsonArray();
                    replyDocument["reason"]="The observation demonstrates playability. Only the build needs new work.";
                    return new {text=replyDocument.ToJsonString()};
                }
                if (repeatedInput)
                {
                    var attempts=JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(
                        AppContext.BaseDirectory,"Fixtures","qwen-prior-work-reference.json")))!;
                    if (reviews==1) return new {text=attempts[0]};
                    Assert.Equal(2,reviews);
                    Assert.Empty(created);
                    Assert.Empty(admitted);
                    // Keep independent review. The completed input has its own disposition.
                    var answer=System.Text.Json.Nodes.JsonNode.Parse(attempts[0])!;
                    answer["results"]![1]!.AsObject().Remove("existingIndexes");
                    return new {text=answer.ToJsonString()};
                }
                if (live)
                {
                    using var client = TestModelEndpoint.FromEnvironment("CSWEET_CORRECTION")!.CreateChatClient();
                    var messages = request.GetProperty("messages").EnumerateArray().Select(m =>
                        new ChatMessage(new ChatRole(m.GetProperty("role").GetString()!), m.GetProperty("text").GetString())).ToArray();
                    var response = await client.GetResponseAsync(messages, new ChatOptions {
                        ResponseFormat = ChatResponseFormat.Json, MaxOutputTokens = 8192,
                        Instructions = request.TryGetProperty("instructions",out var instructions) ? instructions.GetString() : null }, ct);
                    await LiveJudgmentTrace.RecordAsync("correction",reviews,request,response.Text);
                    return new { text = response.Text };
                }
                if (route == "changed-during-review") plan = plan with { ScopeRevision = 3 };
                if (drift)
                {
                    var prompt = request.GetProperty("messages")[1].GetProperty("text").GetString()!;
                    Assert.Equal(reviews == 2 && route=="scope-drift",prompt.Contains("dated capture"));
                    if (!interrupted && reviews == 1) inventory = inventory with {
                        Basis = route=="scope-drift" ? new(2,0,"revised") : new(1,1,digest),
                        Outcomes = route=="scope-drift" ? [inventory.Outcomes[0] with { Statement=check+" Supply a dated capture showing input changing the scene." }] : inventory.Outcomes };
                }
                var reply = """{"materialGaps":[],"withinApprovedScope":true,"reason":"The brief calls for this missing executable.","results":[{"statement":"Demonstrate the playable view.","sourceIndexes":[0],"assignmentIndexes":[2],"separateReview":true}]}""";
                return new { text = interrupted && reviews==2 ? reply.Replace("playable view","playable browser view") : reply };
            })
            .RegisterCapability<CreateWorkItemRequest, WorkItem>(WorkItemCapabilities.Create, (r, _) => {
                var saved = story with { Id = Guid.NewGuid(), ParentItemId = r.ParentItemId, Title = r.Title, Kind = r.Kind,
                    ExecutionMode = r.Kind == "Task" ? WorkItemExecutionModes.Executable : "Container",
                    Description = r.Description, TypeKey = r.TypeKey, Planning = r.Planning, ProposalProvenance = r.ProposalProvenance };
                created.Add(saved);
                detail = detail with { Items = [.. detail.Items, saved] };
                if (interrupted && created.Count==1)
                {
                    firstMember = saved.Id;
                    inventory = inventory with { Basis=new(1,1,digest) };
                    throw new IOException("Response lost after the parent was accepted and coverage changed.");
                }
                return Task.FromResult(saved);
            })
            .RegisterCapability<AddPersonalTodoItemRequest, PersonalTodoItem>(PersonalTodoCapabilities.Add, (r, _) => {
                if (r.CorrelationId?.StartsWith("producer-estimation:") == true)
                {
                    Assert.Null(r.WorkContext!.WorkItemId);
                    estimates.Add(r.CorrelationId);
                }
                return Task.FromResult(seed with { Id = Guid.NewGuid() });
            });
        }
        var wake = new PersonalTodoAvailableEvent(manager, board, seed.Id);
        var eventId = Guid.NewGuid();
        Guid[]? accepted = null;
        for (var replay = 0; replay < (drift ? 3 : 2); replay++)
        {
            // Simulate a lost response to the original personal claim. Keep the accepted
            // delivery and coordination effects across fresh agent instances.
            var queue = new PlanningCard(seed, f.Runtime);
            var host = new AgentTestHost(new SpecialistAgent(), f.Runtime, f.Identity, f.BusinessId);
            if (review)
            {
                var configured = await host.ExecuteCapabilityAsync(AgentConfigurationCapabilities.Update,
                    new UpdateAgentConfigurationRequest(new Dictionary<string, JsonElement> {
                        ["llmProviderId"] = JsonSerializer.SerializeToElement(Guid.NewGuid()),
                        ["llmModel"] = JsonSerializer.SerializeToElement("test-model") }));
                Assert.True(configured.Succeeded, configured.Error);
            }
            var result = await host.DeliverEventAsync(PersonalTodoEvents.Available, wake, eventId);
            Assert.True(result.Succeeded, result.Error);
            if (returned)
            {
                Assert.NotNull(queue.Card.Wait);
                Assert.Equal(2, f.AcceptedSessions.Count);
                Assert.Equal(2, f.Requests.Count);
                Assert.Equal(2, reviewDocs.Count);
                var revision = f.Requests[1].Artifact!.Payload.Deserialize<WorkRefinementRequest>()!;
                Assert.Equal(manager, revision.ReviewOwnerId);
                Assert.Equal(failed, Assert.Single(revision.FindingIds!));
                var document = Assert.Single(reviewDocs.Values, d => d.DocumentType == DocumentCollection.IndexType);
                Assert.Equal(document.Id, revision.ReviewDocument!.DocumentId);
                Assert.Equal(Assert.Single(document.Revisions).Id, revision.ReviewDocument.RevisionId);
                var page = Assert.Single(reviewDocs.Values, d => d.DocumentType == DocumentCollection.PageType);
                var effects = f.AcceptedSessions.Values.Select(s => s.Id).Append(document.Id).Append(page.Id).ToArray();
                accepted ??= effects;
                Assert.Equal(accepted, effects);
            }
            if (drift)
            {
                var saved = f.States.Where(s => s.Key.StartsWith("remaining-work-review:v2:",StringComparison.Ordinal)).ToArray();
                Assert.Equal(replay == 0 ? 1 : 2,saved.Length);
                Assert.All(saved,s => Assert.Equal(1,s.Value.Revision));
                if (replay == 0)
                {
                    Assert.Equal(interrupted ? 1 : 0,created.Count);
                    Assert.Empty(estimates);
                    Assert.Equal(interrupted ? 1 : 0,admissions);
                    Assert.NotNull(queue.Card.Wait);
                }
                else
                {
                    accepted ??= created.Select(w => w.Id).ToArray();
                    Assert.Equal(3,accepted.Length);
                    if (interrupted) Assert.Equal(firstMember,accepted[0]);
                    Assert.Equal(accepted,created.Select(w => w.Id));
                }
            }
            if (route is "changed-owner" or "stale" or "changed-during-review") Assert.Equal("Blocked", queue.Card.Status);
            else Assert.Null(queue.Card.BlockReason);
        }
        Assert.Equal(route == "successor" ? 1 : 0, calls);
        Assert.Equal(drift || repeatedInput ? 2 : review ? 1 : 0, reviews);
        if (returned)
        {
            Assert.Empty(created);
            Assert.Empty(estimates);
            Assert.Equal(0, admissions);
            return;
        }
        Assert.Equal(interrupted ? 2 : drift || repeatedInput || demonstration || route is "publish" or "independent" ? 1 : 0, admissions);
        if (drift || repeatedInput || demonstration || route is "publish" or "independent")
        {
            Assert.Contains(story.Id, detail.Items.Select(w => w.Id));
            Assert.Equal(["Epic", "Story", "Task"], created.Select(i => i.Kind));
            Assert.Equal(created[1].Id, created[2].ParentItemId);
            Assert.Equal("Code", created[2].Planning!.DeliveryKind);
            Assert.Equal(f.Handoff.PlanningPackageId, created[2].Planning!.ArtifactPackageDigest!.PackageId);
            Assert.Single(estimates);
        }
        else Assert.Empty(created);
        if (route is "missing" or "unrelated-overlap" || review)
        {
            var request = Assert.Single(f.Requests);
            Assert.Equal(ScopedWorkRefinement.RequestType, request.Artifact!.Type);
            Assert.Contains("Supply the executable build", request.InitialMessage);
            Assert.Equal(board, request.BoardId);
            Assert.Single(f.AcceptedSessions);
        }
        else Assert.Empty(f.Requests);
    }
}
