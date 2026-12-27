using CSweet.WorkManagement.Contracts;
using CSweet.Agent.SDK;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed class AdaptiveDeliveryTests
{
    [Fact]
    public void Published_story_supersedes_its_earlier_provisional_pointer_only_after_publication()
    {
        var published = Guid.NewGuid();
        var progress = new ProgressivePlanningProgress("scope", "outline", "direction", ["design"], published,
            ScheduledArtifactDigest: "published-digest")
        {
            DraftStoryKey = "design", DraftSessionId = Guid.NewGuid(), DraftBasis = "older", DraftDirection = "original",
            AcceptedBases = new Dictionary<string, string> { ["design"] = "corrected" },
            AdditionalDrafts = new Dictionary<string, ProvisionalStory> {
                ["design"] = new(Guid.NewGuid(), "old", "original", "parent"),
                ["controls"] = new(Guid.NewGuid(), "next", "direction", "parent")
            }
        };
        Assert.Same(progress, SpecialistAgent.RetirePublishedDrafts(progress));
        var pending = progress with { LastPublishedSessionId = published, PendingStoryKey = "design" };
        Assert.Same(pending, SpecialistAgent.RetirePublishedDrafts(pending));
        var result = SpecialistAgent.RetirePublishedDrafts(pending with { PendingStoryKey = null });
        Assert.Null(result.DraftSessionId);
        Assert.Null(result.DraftStoryKey);
        Assert.Equal("controls", Assert.Single(result.AdditionalDrafts).Key);
        Assert.Equal("corrected", result.AcceptedBases["design"]);
        Assert.Equal(published, result.LastPublishedSessionId);
        Assert.Same(result, SpecialistAgent.RetirePublishedDrafts(result));
    }

    [Fact]
    public void Reporting_authority_stays_with_the_current_officeholder_without_suppressing_unrelated_specialties()
    {
        var manager = Guid.NewGuid();
        var director = new AgentTeammate(manager.ToString(), "Director", "Agent", null, null, "Manager", "Online")
        {
            DeclaredRoleKeys = ["manager", "game-director", "game-designer"], EffectiveCapabilities = []
        };
        var roster = new AgentTeamContext(Guid.NewGuid().ToString(), "team", "Studio", 1,
            manager.ToString(), director.DisplayName, [director], [], 1, false);
        Assert.True(SpecialistAgent.IsReportingAuthority(roster, manager.ToString("N"), "game-director"));
        Assert.False(SpecialistAgent.IsReportingAuthority(roster, Guid.NewGuid().ToString(), "game-director"));
        Assert.False(SpecialistAgent.IsReportingAuthority(roster, manager.ToString(), "game-designer"));
        Assert.False(SpecialistAgent.IsReportingAuthority(roster, manager.ToString(), "game-ui-ux-accessibility-designer"));
        Assert.False(SpecialistAgent.IsReportingAuthority(roster with { Members = [] }, manager.ToString(), "game-director"));
    }

    [Fact]
    public async Task FailedContributionReadDoesNotSuppressRetainedPlanningRecoveryAndBothFailuresRemainVisible()
    {
        var owner=Guid.NewGuid(); var board=System.Text.Json.JsonSerializer.Deserialize<WorkBoardSummary>("{}")! with {
            Id=Guid.NewGuid(),ManagerOrganizationUserId=owner,WorkstreamId=Guid.NewGuid() };
        var continued=false;
        var runtime=new AgentTestRuntime()
            .RegisterCapability<AgentOperatingStateReadRequest,AgentOperatingStateReadResponse>(PlatformCapabilities.AgentOperatingStateRead,(r,_)=> {
                if(r.StateKey=="producer-scope-amendment-recovery:v1") { continued=true; throw new IOException("Retained planning recovery reached its own unavailable dependency"); }
                return Task.FromResult(new AgentOperatingStateReadResponse(null));
            })
            .RegisterCapability<ReadPortfolioRequest,PortfolioResponse>(WorkstreamCapabilityNames.PortfolioReadV1,(_,_)=>Task.FromResult(
                new PortfolioResponse([new(System.Text.Json.JsonSerializer.Deserialize<WorkstreamDetail>("{}")!,null,[],[])])))
            .RegisterCapability<WorkBoardListRequest,IReadOnlyList<WorkBoardSummary>>(WorkBoardCapabilities.Read,(_,_)=>Task.FromResult<IReadOnlyList<WorkBoardSummary>>([board]))
            .RegisterCapability<ReadWorkIssuesRequest,WorkIssueDirectory>(WorkIssueCapabilities.Read,(_,_)=>throw new UnauthorizedAccessException("Contribution source is currently unreadable"));
        var context=runtime.CreateContext(identity:new(owner.ToString(),"Owner",null,null,null,[],null,null,null));
        var entry=typeof(SpecialistAgent).GetMethod("HandleManagerAttentionReviewAsync",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!;
        var error=await Assert.ThrowsAsync<AggregateException>(()=>(Task)entry.Invoke(new SpecialistAgent(),
            [new AgentAttentionReviewContext(Guid.NewGuid(),DateTimeOffset.UtcNow,DateTimeOffset.UtcNow.AddMinutes(5),"work.issues"),context,CancellationToken.None])!);
        Assert.True(continued);
        Assert.Contains(error.InnerExceptions,e=>e.Message.Contains("Contribution source"));
        Assert.Contains(error.InnerExceptions,e=>e.Message.Contains("Retained planning recovery"));
    }
    [Fact]
    public void Initial_delivery_proposal_covers_technical_direction_implementation_and_qa()
    {
        var requirements = SpecialistAgent.InitialDeliveryRequirements();
        Assert.Equal(
            ["game-technical-director", "game-engineer", "game-quality-assurance"],
            requirements.Select(x => x.RequiredRoleKey));
        Assert.Equal(requirements.Count, requirements.Select(x => x.StageKey).Distinct().Count());
        Assert.All(requirements, requirement =>
        {
            Assert.True(requirement.SpecialistRequired);
            Assert.Contains("work.execution.run", requirement.RequiredCapabilityKeys);
            Assert.False(string.IsNullOrWhiteSpace(requirement.Rationale));
        });
    }

    [Fact]
    public async Task AttentionReviewUsesDurableHandoffWithoutSupervisionAssignment()
    {
        var stream = Guid.NewGuid();
        var state = new ProducerOperatingState { AcceptedHandoffs = new Dictionary<Guid, ProducerAcceptedHandoff>
        {
            [stream] = new(stream, Guid.NewGuid(), Guid.NewGuid(), "accepted", "handoff", Guid.NewGuid(), Guid.NewGuid(), 1, DateTimeOffset.UtcNow)
        }};
        var reads = 0;
        var runtime = new AgentTestRuntime()
            .RegisterCapability<AgentOperatingStateReadRequest, AgentOperatingStateReadResponse>(PlatformCapabilities.AgentOperatingStateRead,
                (request, _) => Task.FromResult(new AgentOperatingStateReadResponse(new AgentOperatingStateResponse(
                    Guid.NewGuid(), request.StateKey, "test", 1, "Active", new Dictionary<string, string>(), [], request.StateKey, [], Guid.NewGuid(),
                    System.Text.Json.JsonSerializer.SerializeToElement(state), 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow))))
            .RegisterCapability<ReadPortfolioRequest, PortfolioResponse>(WorkstreamCapabilityNames.PortfolioReadV1,
                (request, _) => { reads++; Assert.Null(request.WorkstreamIds); return Task.FromResult(new PortfolioResponse([])); });
        await new SpecialistAgent().HandleAttentionReviewAsync(new AgentAttentionReviewContext(Guid.NewGuid(), DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddMinutes(5), "test"), runtime.CreateContext(), CancellationToken.None);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task Producer_can_create_one_provisional_sprint_without_any_staffing_or_execution_tools()
    {
        var boardId = Guid.NewGuid();
        var sprints = new List<WorkSprint>();
        var runtime = new AgentTestRuntime()
            .RegisterCapability<WorkBoardReference, IReadOnlyList<WorkSprint>>(WorkSprintCapabilities.Read,
                (_, _) => Task.FromResult<IReadOnlyList<WorkSprint>>(sprints.ToList()))
            .RegisterCapability<CreateWorkSprintRequest, WorkSprint>(WorkSprintCapabilities.Create,
                (request, _) =>
                {
                    var sprint = new WorkSprint(Guid.NewGuid(), boardId, request.Name, request.Goal!, "Planned",
                        request.StartsAt, request.EndsAt, null, null, null, 0, 0, 0, 0, 1) { Sequence = request.Sequence };
                    sprints.Add(sprint);
                    return Task.FromResult(sprint);
                });
        var context = runtime.CreateContext();
        await SpecialistAgent.EnsureDraftSprintAsync(boardId, "Orbit", context, CancellationToken.None);
        await SpecialistAgent.EnsureDraftSprintAsync(boardId, "Orbit", context, CancellationToken.None);
        var draft = Assert.Single(sprints);
        Assert.Equal("Planned", draft.Status);
        Assert.Null(draft.CapacityPoints);
        Assert.Equal("Deliver the next increment for Orbit.", draft.Goal);
        Assert.Null(draft.StartsAt);
        Assert.Null(draft.EndsAt);
    }

    [Fact]
    public void Missing_artist_does_not_block_independent_engineering_but_blocks_its_dependents()
    {
        var art = Item(false);
        var gameplay = Item(true);
        var integration = Item(true, art.Id);
        var dependent = Item(true, integration.Id);
        var all = new[] { art, gameplay, integration, dependent };
        Assert.Equal(gameplay.Id, Assert.Single(SpecialistAgent.EligibleCandidateScope(all, all)).Id);
    }

    [Fact]
    public void Completed_dependencies_allow_later_work_without_reentering_scope()
    {
        var prior = Item(false) with { Status = "Done" };
        var next = Item(true, prior.Id);
        Assert.Equal(next.Id, Assert.Single(SpecialistAgent.EligibleCandidateScope([next], [prior, next])).Id);
    }

    [Fact]
    public void A_hired_owner_enables_existing_ticket_and_dependencies_without_duplicates()
    {
        var first = Item(false);
        var next = Item(true, first.Id);
        Assert.Empty(SpecialistAgent.EligibleCandidateScope([first, next], [first, next]));
        var hired = first with { StageAssignments = Item(true).StageAssignments };
        Assert.Equal(new[] { first.Id, next.Id }, SpecialistAgent.EligibleCandidateScope([hired, next], [hired, next]).Select(x => x.Id));
    }

    [Fact]
    public void Unknown_dependency_is_never_treated_as_completed()
    {
        var item = Item(true, Guid.NewGuid());
        Assert.Empty(SpecialistAgent.EligibleCandidateScope([item], [item]));
    }

    [Fact]
    public void ReviewAndQaAssignmentsDoNotHideTheImplementationOwner()
    {
        var item = Item(true);
        var implementation = item.StageAssignments[0];
        var review = implementation with { StageKey = "technical-review", Requirements = implementation.Requirements! with { RequiredRoleKey = "game-technical-director" } };
        var qa = implementation with { StageKey = "quality", Requirements = implementation.Requirements! with { RequiredRoleKey = "game-quality-assurance" } };
        item = item with { StageAssignments = [review, qa, implementation] };
        Assert.Same(implementation, SpecialistAgent.PrimaryExecutionAssignment(item));
        Assert.Equal(item.Id, Assert.Single(SpecialistAgent.EligibleCandidateScope([item], [item])).Id);
    }

    [Fact]
    public void MissingQaDelegationPreventsSprintSelectionUntilItIsStaffed()
    {
        var item = Item(true);
        var qaPlan = new WorkTechnicalDelegationRecommendation("quality", "game-quality-assurance",
            ["work.execution.run"], null, true, "Validate the candidate independently");
        item = item with { Planning = item.Planning! with { DelegationRecommendations = [qaPlan] } };
        Assert.Equal("quality", Assert.Single(SpecialistAgent.MissingDelegations(item)).StageKey);
        Assert.Empty(SpecialistAgent.EligibleCandidateScope([item], [item]));
        var qa = item.StageAssignments[0] with { StageKey = "quality", Requirements = item.StageAssignments[0].Requirements! with { RequiredRoleKey = "game-quality-assurance" } };
        var staffed = item with { StageAssignments = [..item.StageAssignments, qa] };
        Assert.Empty(SpecialistAgent.MissingDelegations(staffed));
        Assert.Equal(staffed.Id, Assert.Single(SpecialistAgent.EligibleCandidateScope([staffed], [staffed])).Id);
        Assert.Same(item.StageAssignments[0], SpecialistAgent.PrimaryExecutionAssignment(staffed));
    }

    [Fact]
    public void ReviewOnlyAndDuplicateImplementationAssignmentsAreNotExecutableCandidates()
    {
        var item = Item(true);
        var reviewOnly = item with { StageAssignments = [item.StageAssignments[0] with { StageKey = "technical-review" }] };
        var duplicate = item with { StageAssignments = [item.StageAssignments[0], item.StageAssignments[0]] };
        Assert.Empty(SpecialistAgent.EligibleCandidateScope([reviewOnly, duplicate], [reviewOnly, duplicate]));
    }

    [Fact]
    public async Task RoutineBindingNeverRevisesFinalizedHierarchyStaffing()
    {
        var item = Item(true) with { Delivery = new WorkItemDeliverySpecification(Guid.Empty, ["Movement"], ["Input changes position"])
            { DeliveryPlanId = Guid.NewGuid() }, ProposalProvenance = new(Guid.NewGuid(), "digest", "task"),
            ExecutionMode = WorkItemExecutionModes.Executable };
        var board = Guid.NewGuid();
        var runtime = new AgentTestRuntime()
            .RegisterCapability<WorkBoardReference, WorkBoardDetail>(WorkItemCapabilities.Read,
                (_, _) => Task.FromResult(new WorkBoardDetail(new(board, "TEST", "Test", false, false, 1, []), [], [item])))
            .RegisterCapability<WorkBoardReference, IReadOnlyList<WorkSprint>>(WorkSprintCapabilities.Read,
                (_, _) => Task.FromResult<IReadOnlyList<WorkSprint>>([]));
        var roster = new AgentTeamContext(Guid.NewGuid().ToString(), "team", "Team", 1, Guid.NewGuid().ToString(), "Producer", [], [], 0, false);
        // No planning mutation capability is available: a regression would fail here.
        await SpecialistAgent.BindAvailableWorkAsync(board, roster, "profile", runtime.CreateContext(), default);
    }

    [Fact]
    public void Estimation_can_precede_staffing_but_uncovered_review_and_dependencies_stay_outside_ready_scope()
    {
        var draft = Item(true);
        var review = new WorkTechnicalDelegationRecommendation("quality", "game-quality-assurance", ["work.execution.run"], null, true, "Check the build.");
        draft = draft with { Planning = draft.Planning! with { DelegationRecommendations = [review] } };
        var dependent = Item(true, draft.Id);
        var independent = Item(true);
        WorkItem[] scope = [draft, dependent, independent];
        Assert.Equal(3, SpecialistAgent.EligibleCandidateScope(scope, scope, estimationOnly: true).Count);
        Assert.Equal(independent.Id, Assert.Single(SpecialistAgent.EligibleCandidateScope(scope, scope)).Id);
    }

    private static WorkItem Item(bool assigned, params Guid[] dependencies)
    {
        var installation = Guid.NewGuid();
        return new(Guid.NewGuid(), Guid.NewGuid(), null, null, "Task", "Implement movement", "Deliver movement",
            "Backlog", "High", null, 0, 1, null)
        {
            Planning = new WorkItemPlanningSpecification(["Movement"], ["Input changes position"], []) { DependencyItemIds = dependencies },
            StageAssignments = assigned ? [new WorkStageAssignment("specialist-execution", "AgentInstallation", Guid.NewGuid(), installation)
            {
                Requirements = new("game-engineer", ["gameplay-programming"], [], ["work.execution.run"]),
                SelectionEvidence = new(installation, 1, "profile", ["gameplay-programming"], "selection", DateTimeOffset.UtcNow)
            }] : []
        };
    }
}
