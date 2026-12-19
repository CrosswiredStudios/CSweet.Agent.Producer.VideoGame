using CSweet.Agent.SDK.VideoGame.Contracts;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed class TicketVerificationTests
{
    [Fact, Trait("Category", "AgentHarness")]
    public void Only_new_site_consumers_wait_for_the_first_runnable_build()
    {
        var harness = Proposal(GameBrowserVerification.None, []) with { ProposalKey = "harness" };
        var site = Proposal(GameBrowserVerification.Page, []) with { ParentProposalKey = "story", ProposalKey = "site", DependencyProposalKeys = ["harness"] };
        var play = Proposal(GameBrowserVerification.Canvas, []) with { ParentProposalKey = "story", ProposalKey = "play" };
        var tools = harness with { ProposalKey = "tools" };
        var items = new List<GameProposedWorkItemV1> { harness, site, play, tools,
            play with { ProposalKey = "retained" }, play with { ParentProposalKey = "other", ProposalKey = "other-play" } };
        for (var pass = 0; pass < 2; pass++)
            TicketVerification.OrderBuildConsumers(items, "site", key => key == "retained");
        Assert.Equal(["site"], items[2].DependencyProposalKeys);
        Assert.Equal(["harness"], items[1].DependencyProposalKeys);
        Assert.Empty(items[0].DependencyProposalKeys);
        Assert.Empty(items[3].DependencyProposalKeys);
        Assert.Empty(items[4].DependencyProposalKeys);
        Assert.Empty(items[5].DependencyProposalKeys);
    }

    [Fact]
    public void Canvas_requires_a_browser_smoke_with_a_visible_canvas()
    {
        var requirement = Assert.Single(TicketVerification.FromProposal(GameBrowserVerification.Canvas)!);
        Assert.Equal(WorkItemVerificationKinds.BrowserSmoke, requirement.Kind);
        Assert.True(requirement.RequireCanvas);
        Assert.Empty(WorkItemVerifications.Validate([requirement]));
    }

    [Fact]
    public void Page_requires_a_browser_smoke_without_a_canvas()
    {
        var requirement = Assert.Single(TicketVerification.FromProposal(GameBrowserVerification.Page)!);
        Assert.False(requirement.RequireCanvas);
    }

    [Fact]
    public void None_is_a_declared_empty_list_and_older_proposals_stay_undeclared()
    {
        var none = TicketVerification.FromProposal(GameBrowserVerification.None);
        Assert.NotNull(none);
        Assert.Empty(none);
        Assert.Null(TicketVerification.FromProposal((string?)null));
        Assert.Null(TicketVerification.FromProposal("unexpected"));
    }

    [Fact]
    public void Reordered_bound_criteria_keep_the_same_behavior_and_reject_weakened_wording()
    {
        var task = Proposal(GameBrowserVerification.Canvas, [1]) with {
            AcceptanceCriteria = ["Ball breaks a brick", "Scene renders"],
            CriterionBindings = [new("scene", "loop", "Scene renders", false), new("collision", "loop", "Ball breaks a brick", true)] };
        Assert.Equal([0], TicketVerification.FromProposal(task)!.Single(v => v.Kind == WorkItemVerificationKinds.BrowserInteraction).CriterionIndexes);
        Assert.Throws<InvalidOperationException>(() => TicketVerification.FromProposal(task with { AcceptanceCriteria = ["Paddle renders", "Scene renders"] }));
    }

    private static GameProposedWorkItemV1 Proposal(string verification, IReadOnlyList<int>? interaction) =>
        new("task", VideoGameWorkItemTypeKeys.Task, "Task", "Do it.", ["Scene renders", "Ball breaks a brick"], VideoGameRoleKeys.Engineer,
            [], [], ["work.execution.run"], []) { BrowserVerification = verification, InteractionCriteria = interaction };

    [Fact]
    public void Rebinding_browser_checks_keeps_explicit_service_obligations()
    {
        var task = Proposal(GameBrowserVerification.Canvas, [1]);
        var prior = new WorkItemPlanningSpecification([], task.AcceptanceCriteria)
        {
            Verifications = [new(WorkItemVerificationKinds.BrowserSmoke) { RequiredSurfaces = ["preview-server"] }]
        };
        var rebound = prior with { Verifications = TicketVerification.ForPublication(task, prior) };
        Assert.NotNull(WorkItemVerifications.VerificationGap(rebound));
        Assert.True(WorkItemVerifications.BrowserSmoke(rebound)!.RequireCanvas);
        Assert.Equal([1], WorkItemVerifications.BrowserInteraction(rebound)!.CriterionIndexes);
        Assert.Throws<SpecialistAgent.VerificationBlock>(() =>
            TicketVerification.ForPublication(Proposal(GameBrowserVerification.None, []), prior));
    }

    [Fact]
    public void Declared_interaction_criteria_become_a_browser_interaction_requirement()
    {
        var verifications = TicketVerification.FromProposal(Proposal(GameBrowserVerification.Canvas, [1, 5, 1]))!;
        Assert.Equal(2, verifications.Count);
        var interaction = verifications.Single(v => v.Kind == WorkItemVerificationKinds.BrowserInteraction);
        Assert.Equal(new[] { 1 }, interaction.CriterionIndexes); // out-of-range and duplicate indexes are dropped
        var planning = new WorkItemPlanningSpecification(["Task"], ["Scene renders", "Ball breaks a brick"]) { Verifications = verifications };
        Assert.Empty(WorkItemVerifications.ValidatePlanning(planning));

        Assert.Single(TicketVerification.FromProposal(Proposal(GameBrowserVerification.Canvas, null))!);
        Assert.Single(TicketVerification.FromProposal(Proposal(GameBrowserVerification.Canvas, []))!);
        Assert.Empty(TicketVerification.FromProposal(Proposal(GameBrowserVerification.None, [0]))!); // no build to observe
    }
}
