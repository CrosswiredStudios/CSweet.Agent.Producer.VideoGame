using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.Agent.Testing;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed class ProjectLifecycleTests
{
    [Theory, Trait("Category", "AgentHarness")]
    [InlineData("retained", "prototype")]
    [InlineData("approved-through-slice", "vertical-slice")]
    [InlineData("missed-ack", "prototype")]
    [InlineData("reviewing", "concept")]
    [InlineData("changes", "concept")]
    [InlineData("rejected", "concept")]
    [InlineData("missing", "concept")]
    [InlineData("not-manager", "concept")]
    [InlineData("cancelled", "concept")]
    [InlineData("other-profile", "concept")]
    [InlineData("reserved", "release-candidate")]
    public async Task Milestone_wake_reads_current_project_and_replays_after_restart(string scenario, string expected)
    {
        var id = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var work = new WorkstreamDetail(id, "Retained game", "Play", [],
            scenario == "reserved" ? "release-candidate" : "concept", scenario == "cancelled" ? "Cancelled" : "Active",
            scenario == "not-manager" ? Guid.NewGuid() : owner, null, null, null,
            scenario == "other-profile" ? "video-game-manager-brief.v1" : "video-game-production.v2", 8, null, "digest", 7);
        WorkstreamGateSummary Gate(string phase, string key, string status) =>
            new(Guid.NewGuid(), id, key, key, phase, status, 1, null);
        var gates = new List<WorkstreamGateSummary>
        {
            Gate("concept", "vision-approved", "Submitted") with { HasInitialSubmission = scenario != "reviewing" },
            Gate("pre-production", "pre-production-ready", scenario switch
                { "changes" => "ChangesRequired", "rejected" => "Rejected", _ => "Pending" }),
            Gate("prototype", "prototype-validated", "Approved"),
            Gate("vertical-slice", "vertical-slice-approved", scenario == "approved-through-slice" ? "Approved" : "Pending"),
            Gate("release-candidate", "release-candidate-approved", "Approved"),
            Gate("launch", "launch-approved", "Approved")
        };
        if (scenario == "missing") gates.RemoveAt(1);
        var accepted = new List<AdvanceWorkstreamLifecycleRequest>();
        var runtime = new AgentTestRuntime()
            .RegisterCapability<ReadPortfolioRequest, PortfolioResponse>(PlatformCapabilities.PortfolioRead, (query, _) =>
            {
                Assert.Equal(id, Assert.Single(query.WorkstreamIds!));
                return Task.FromResult(new PortfolioResponse([new(work, null, gates, [])]));
            })
            .RegisterCapability<AdvanceWorkstreamLifecycleRequest, MutationResponse>(WorkstreamCapabilityNames.AdvanceLifecycleV1, (request, _) =>
            {
                Assert.Equal(work.Id, request.WorkstreamId);
                Assert.Equal(work.LifecycleStage, request.FromStage);
                Assert.Equal(work.Revision, request.ExpectedRevision);
                Assert.Equal(work.ProfileDefinitionDigest, request.ProfileDefinitionDigest);
                Assert.Equal(gates.Single(g => g.Key == (request.ToStage switch
                {
                    "pre-production" => "vision-approved", "prototype" => "prototype-validated",
                    "vertical-slice" => "vertical-slice-approved", _ => throw new InvalidOperationException()
                })).Id, request.GateId);
                Assert.DoesNotContain(accepted, r => r.IdempotencyKey == request.IdempotencyKey);
                accepted.Add(request);
                work = work with { LifecycleStage = request.ToStage, Revision = work.Revision + 1 };
                if (scenario == "missed-ack" && accepted.Count == 1)
                    throw new PlatformCapabilityException(WorkstreamCapabilityNames.AdvanceLifecycleV1, PlatformCapabilityErrorCode.Conflict, "Refresh");
                return Task.FromResult(new MutationResponse(true, work.Revision, null, null));
            });
        var identity = new AgentIdentity(owner.ToString(), "Manager", null, "game-producer", null, [], null, null, null);
        var hint = new GenericResourceEvent(Guid.NewGuid(), now,
            new(Guid.NewGuid(), id, null, null, null, null, null, Guid.NewGuid(), null, null),
            "WorkstreamGate", Guid.NewGuid(), 99, "launch-approved", "Approved", JsonSerializer.SerializeToElement(new { }));
        for (var pass = 0; pass < 3; pass++)
        {
            var host = new AgentTestHost(new SpecialistAgent(), runtime, identity);
            var result = await host.DeliverEventAsync(WorkstreamEventNames.GateDecidedV1, hint, hint.EventId);
            Assert.True(result.Succeeded, result.Error);
            Assert.Equal(scenario == "missed-ack" && pass == 0 ? "pre-production" : expected, work.LifecycleStage);
        }
        Assert.Equal(expected switch { "prototype" => 2, "vertical-slice" => 3, _ => 0 }, accepted.Count);
        Assert.Equal(7 + accepted.Count, work.Revision);
    }
}
