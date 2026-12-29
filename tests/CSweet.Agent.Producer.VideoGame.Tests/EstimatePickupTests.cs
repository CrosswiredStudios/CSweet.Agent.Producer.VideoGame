using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.Agent.Testing;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame.Tests;

[Trait("Category", "AgentHarness")]
public sealed class EstimatePickupTests
{
    [Fact]
    public async Task Assignment_revision_keeps_one_estimate_owner_and_replay_retires_the_legacy_duplicate()
    {
        var board = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var sprint = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var source = new PersonalTodoWorkContext(Guid.NewGuid(),Guid.NewGuid(),board,SourceFingerprint:"scope");
        var basis = SpecialistAgent.SprintEstimationCorrelation(board,"scope",3);
        var earlier = new PersonalTodoItem(Guid.NewGuid(),Guid.NewGuid(),owner,owner,"Manager","Estimate","",
            "Completed","High",0,1,null,null,null,[],null,null,now,now) { CorrelationId=basis,WorkContext=source };
        var task = new WorkItem(Guid.NewGuid(),Guid.NewGuid(),null,null,"Task","Repair","Fix","Ready","High",null,1,1,null)
            { PlanningRevision=1 };
        var cards = new List<PersonalTodoItem> { earlier };
        var runtime = new AgentTestRuntime();
        _ = new OperatingStateFixture(runtime);
        runtime.RegisterCapability<object,PersonalTodoDirectory>(PersonalTodoCapabilities.Read,(_,_)=>Task.FromResult(
                new PersonalTodoDirectory([new(earlier.BoardId,owner,"Manager",null,null,1,cards)],owner)))
            .RegisterCapability<AddPersonalTodoItemRequest,PersonalTodoItem>(PersonalTodoCapabilities.Add,(r,_)=>{
                cards.Add(earlier with { Id=Guid.NewGuid(),CorrelationId=r.CorrelationId,Status="Running",
                    Wait=new(now.AddMinutes(15),"Estimate pending") });
                return Task.FromResult(cards.Last());
            });
        Task<PersonalTodoItem> Add(WorkItem t) => SpecialistAgent.EnsureCommitmentAsync(basis,"Estimate","","High",
            source,runtime.CreateContext(),default,estimateScope:[t]);
        var active = await Add(task);
        Assert.Equal(active.Id,(await Add(task with { PlanningRevision=2 })).Id);
        Assert.Equal(2,cards.Count);
        var committed = task with { PlanningRevision=2,EstimatePoints=5,SprintId=sprint,
            EstimateProvenance = new(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),3,"digest",0.7m) { PlanningRevision=2 } };
        var duplicate = earlier with { Id=Guid.NewGuid(),Status="Ready",
            CorrelationId=SpecialistAgent.LegacyEstimate(basis,[committed]) };
        cards[1] = duplicate;
        int completed=0;
        runtime.RegisterCapability<ClaimPersonalTodoItemRequest,PersonalTodoClaim>(PersonalTodoCapabilities.Claim,(_,_) =>
                Task.FromResult(new PersonalTodoClaim(cards[1].Status == "Ready" ? cards[1] with { Status="Running" } : null)))
            .RegisterCapability<WorkBoardReference,IReadOnlyList<WorkSprint>>(WorkSprintCapabilities.Read,(_,_) =>
                Task.FromResult<IReadOnlyList<WorkSprint>>([JsonSerializer.Deserialize<WorkSprint>("{}")! with {
                    BoardId=board,Id=sprint,Status="Active",Sequence=3 }]))
            .RegisterCapability<WorkBoardReference,WorkBoardDetail>(WorkItemCapabilities.Read,(_,_) =>
                Task.FromResult(new WorkBoardDetail(new(board,"Board","",false,false,1,[]),[],[committed])))
            .RegisterCapability<CompletePersonalTodoItemRequest,PersonalTodoItem>(PersonalTodoCapabilities.Complete,(r,_)=>{
                Assert.Equal(duplicate.Id,r.ItemId);
                completed++;
                return Task.FromResult(cards[1]=duplicate with { Status="Completed" });
            });
        var delivery = Guid.NewGuid();
        for(int replay=0;replay<2;replay++)
        {
            var result = await new AgentTestHost(new SpecialistAgent(),runtime).DeliverEventAsync(PersonalTodoEvents.Available,
                new PersonalTodoAvailableEvent(owner,earlier.BoardId,duplicate.Id),delivery);
            Assert.True(result.Succeeded,result.Error);
        }
        Assert.Equal(1,completed);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EstimateClaimsBeforeEarlierSpeculativePlanningAndReplayPreservesWait(bool upgrade, bool decision)
    {
        var owner = Guid.NewGuid();
        var board = Guid.NewGuid();
        var delivery = Guid.NewGuid();
        var source = new PersonalTodoWorkContext(WorkstreamId: Guid.NewGuid(), BoardId: Guid.NewGuid(),
            TeamId: Guid.NewGuid(), SourceFingerprint: "current");
        var estimate = new PersonalTodoItem(Guid.NewGuid(), board, owner, owner, "Gabriel", "Estimate", "",
            PersonalTodoStatuses.Ready, "Critical", 200, 5, null, null, null, [], null, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)
            { CorrelationId = "producer-estimation:scope", WorkContext = source };
        var planning = estimate with { Id = Guid.NewGuid(), Rank = 1, CorrelationId = "producer-planning:scope" };
        var claims = new List<Guid>();
        var waits = new List<DeferPersonalTodoItemRequest>();
        var requeues = new List<RequeuePersonalTodoItemRequest>();
        var states = new Dictionary<string, AgentOperatingStateResponse>();
        var runtime = new AgentTestRuntime()
            .RegisterCapability<AgentOperatingStateReadRequest, AgentOperatingStateReadResponse>(PlatformCapabilities.AgentOperatingStateRead,
                (r, _) => Task.FromResult(new AgentOperatingStateReadResponse(states.GetValueOrDefault(r.StateKey))))
            .RegisterCapability<AgentOperatingStateWriteRequest, AgentOperatingStateResponse>(PlatformCapabilities.AgentOperatingStateWrite,
                (r, _) => Task.FromResult(states[r.StateKey] = new(Guid.NewGuid(), r.StateKey, r.SchemaId, r.SchemaVersion, "Active", r.SourceRevisions,
                    [], "", [], Guid.NewGuid(), r.Payload, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)))
            .RegisterCapability<RequeuePersonalTodoItemRequest, PersonalTodoItem>(PersonalTodoCapabilities.Requeue, (r, _) => {
                Assert.Equal((estimate.Id, estimate.Revision), (r.ItemId, r.ExpectedRevision));
                requeues.Add(r);
                return Task.FromResult(estimate = estimate with { Status = PersonalTodoStatuses.Ready, Revision = 5, Wait = null });
            })
            .RegisterCapability<object, PersonalTodoDirectory>(PersonalTodoCapabilities.Read, (_, _) =>
                Task.FromResult(new PersonalTodoDirectory([new(board, owner, "Gabriel", null, null, 1,
                    [planning, estimate])], owner)))
            .RegisterCapability<ClaimPersonalTodoItemRequest, PersonalTodoClaim>(PersonalTodoCapabilities.Claim, (request, _) => {
                Assert.Equal(estimate.Id, request.ItemId);
                Assert.Equal(estimate.Revision, request.ExpectedRevision);
                claims.Add(estimate.Id);
                // A different worker has already picked up the speculative work.
                planning = planning with { Status = PersonalTodoStatuses.Running };
                estimate = estimate with { Status = PersonalTodoStatuses.Running, Revision = 6 };
                return Task.FromResult(new PersonalTodoClaim(estimate));
            })
            .RegisterCapability<WorkBoardReference, IReadOnlyList<WorkSprint>>(WorkSprintCapabilities.Read,
                (_, _) => Task.FromResult<IReadOnlyList<WorkSprint>>([JsonSerializer.Deserialize<WorkSprint>("{}")! with { Status = "Active" }]))
            .RegisterCapability<DeferPersonalTodoItemRequest, PersonalTodoItem>(PersonalTodoCapabilities.Defer, (request, _) => {
                waits.Add(request);
                estimate = estimate with { Revision = 7, Wait = new(request.NextReviewAt, request.Reason) };
                return Task.FromResult(estimate);
            });
        if (upgrade)
        {
            var waitReason = "Retrying automatically (attempt 4 of 5) after: PlatformCapabilityException: The LLM provider could not fit the request and its response budget in the model's context window.";
            estimate = estimate with { Status = PersonalTodoStatuses.Running, Revision = 4,
                WorkContext = source with { DecisionId = Guid.NewGuid() },
                Wait = new(DateTimeOffset.UtcNow.AddMinutes(15), waitReason, Guid.NewGuid()) };
            Task Review() => SpecialistAgent.EnsureCommitmentAsync(estimate.CorrelationId!, "Estimate", "", "Critical",
                source, runtime.CreateContext(), default);
            await Review();
            Assert.Empty(requeues);
            estimate = estimate with { Wait = decision
                ? new(DateTimeOffset.UtcNow.AddMinutes(15), "Sprint scheduling awaits the manager's direction for a held ticket", Guid.NewGuid())
                : new(DateTimeOffset.UtcNow.AddMinutes(15), waitReason) };
            var retained = estimate;
            await Review();
            var ready = estimate;
            estimate = retained with { Revision = 6 };
            await Review();
            Assert.Equal(decision, Assert.Single(requeues).ReconcileOnly);
            estimate = ready;
        }
        for (var replay = 0; replay < 2; replay++)
        {
            var result = await new AgentTestHost(new SpecialistAgent(), runtime).DeliverEventAsync(
                PersonalTodoEvents.Available, new PersonalTodoAvailableEvent(owner, board, planning.Id), delivery);
            Assert.True(result.Succeeded, result.Error);
        }
        Assert.Equal(estimate.Id, Assert.Single(claims));
        var wait = Assert.Single(waits);
        Assert.Equal((estimate.Id, delivery, 6L), (wait.ItemId, wait.EventId, wait.ExpectedRevision));
        Assert.Contains("active sprint", wait.Reason);
    }
}
