using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.Agent.Testing;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed class FinalReportingTests
{
    [Theory, Trait("Category", "AgentHarness")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CheckInUsesOnlyTheRequestedBoardsCurrentForecast(bool enoughHistory)
    {
        var project = Guid.NewGuid();
        var board = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);
        var snapshot = new ProducerMetricSnapshot(project, board, "revision", now,
            JsonSerializer.Deserialize<WorkFlowTeamMetrics>("{}")!, [], []);
        var state = new ProducerOperatingState { MetricSnapshots =
            [snapshot, snapshot with { WorkstreamId = Guid.NewGuid(), BoardId = Guid.NewGuid() }] };
        var forecast = new WorkSprintForecast(Guid.NewGuid(), "Production Sprint 2", 4, 0, null, false)
        {
            EarliestCompletionAt = enoughHistory ? now.AddMinutes(15) : null,
            LatestCompletionAt = enoughHistory ? now.AddMinutes(50) : null,
            Basis = enoughHistory ? "2 pts (n=2, 15–25 min)" : "Insufficient history."
        };
        var reads = 0;
        var runtime = new AgentTestRuntime()
            .RegisterCapability<AgentOperatingStateReadRequest, AgentOperatingStateReadResponse>(
                PlatformCapabilities.AgentOperatingStateRead, (request, _) => Task.FromResult(
                    new AgentOperatingStateReadResponse(new AgentOperatingStateResponse(Guid.NewGuid(), request.StateKey,
                        "com.csweet.video-game.producer-operating-state.v1", 1, "Active", new Dictionary<string,string>(),
                        [], "test", [], Guid.NewGuid(), JsonSerializer.SerializeToElement(state), 1, now, now))))
            .RegisterCapability<WorkBoardReference, WorkSprintReport>(WorkSprintCapabilities.ReadReports, (request, _) =>
            {
                Assert.Equal(board, request.BoardId);
                reads++;
                return Task.FromResult(new WorkSprintReport(board, 1, 0, 0, null, [], [], forecast));
            });
        var checkIn = new ManagementCheckInRequest(Guid.NewGuid(), "Status", now.AddHours(-1), now,
            [project], [], now.AddHours(1));
        for (var i = 0; i < 2; i++)
        {
            var result = await new AgentTestHost(new SpecialistAgent(), runtime)
                .ExecuteCapabilityAsync(ManagementCapabilities.CheckIn, checkIn);
            Assert.True(result.Succeeded, result.Error);
            var report = result.Value!.Value.Deserialize<ManagementStatusReport>(JsonSerializerOptions.Web)!;
            var line = Assert.Single(report.InProgress);
            Assert.Contains(forecast.Basis, line);
            Assert.Contains(enoughHistory ? "10:50 UTC" : "No finish estimate", line);
            Assert.Contains(line, report.Markdown);
        }
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task FinalReportRetriesIndependentlyAcrossRestartAndNeverRestartsDelivery()
    {
        var project=Guid.NewGuid();var plan=Guid.NewGuid();
        var key=AgentOperatingStateKey.Create("final-product-report:v1",new {WorkstreamId=project,Id=plan,ScopeRevision=2});
        var now=DateTimeOffset.UtcNow;
        var states=new Dictionary<string,AgentOperatingStateResponse> {[key]=new(Guid.NewGuid(),key,"work.final-product.report-intent.v1",1,"Active",
            new Dictionary<string,string>(),[],"intent",[],Guid.NewGuid(),JsonSerializer.SerializeToElement(new {ProjectId=project,PlanId=plan,ScopeRevision=2}),1,now,now)};
        var calls=0;var starts=0;
        var runtime=new AgentTestRuntime()
            .RegisterCapability<StartWorkSprintExecutionRequest,WorkSprintExecutionResponse>(WorkOrchestrationCapabilities.Start,(_,_)=> {starts++;throw new InvalidOperationException("Reporting must not restart execution");})
            .RegisterCapability<AgentOperatingStateReadRequest,AgentOperatingStateReadResponse>(PlatformCapabilities.AgentOperatingStateRead,(r,_)=>Task.FromResult(new AgentOperatingStateReadResponse(states.GetValueOrDefault(r.StateKey))))
            .RegisterCapability<AgentOperatingStateWriteRequest,AgentOperatingStateResponse>(PlatformCapabilities.AgentOperatingStateWrite,(r,_)=> {
                var value=new AgentOperatingStateResponse(Guid.NewGuid(),r.StateKey,r.SchemaId,r.SchemaVersion,r.Status,r.SourceRevisions,r.ConditionCodes,r.DecisionFingerprint,r.OpenCommitmentCorrelations,r.AttentionReviewId,r.Payload,1,now,now);
                states[r.StateKey]=value;return Task.FromResult(value);
            })
            .RegisterCapability<ReadWorkDeliveryPlansRequest,IReadOnlyList<WorkDeliveryPlanResponse>>(WorkDeliveryCapabilities.Read,(_,_)=>Task.FromResult<IReadOnlyList<WorkDeliveryPlanResponse>>(
                [JsonSerializer.Deserialize<WorkDeliveryPlanResponse>("{}")! with {Id=plan,WorkstreamId=project,Status="Completed",ScopeRevision=2,Findings=[]}]))
            .RegisterCapability<ManagementStatusReport,JsonElement>("platform.management.status-report.v1",(report,_)=> {
                Assert.Equal(project,report.WorkstreamId);calls++;
                if(calls==1)throw new HttpRequestException("The report transport is temporarily unavailable");
                return Task.FromResult(JsonSerializer.SerializeToElement(new {recorded=true}));
            });
        var item=JsonSerializer.Deserialize<PersonalTodoItem>("{}")! with {CorrelationId=key,WorkContext=new(WorkstreamId:project)};
        await Assert.ThrowsAsync<HttpRequestException>(()=>new SpecialistAgent().HandlePersonalTodoAsync(item,runtime.CreateContext(),default));
        await new SpecialistAgent().HandlePersonalTodoAsync(item,runtime.CreateContext(),default);
        await new SpecialistAgent().HandlePersonalTodoAsync(item,runtime.CreateContext(),default);
        Assert.Equal(2,calls);Assert.True(states.ContainsKey(key+":sent"));
        Assert.Equal(0,starts);
    }
}
