using System.Text.Json;
using CSweet.Agent.SDK;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed class ContributionReviewTests
{
    [Fact]
    public void A_plausible_mapping_does_not_supply_the_facts_added_by_the_assignment()
    {
        var sample=JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory,"Fixtures","qwen-unsourced-requirement.json")));
        var assignment=sample.GetProperty("assignment");
        var description=assignment.GetProperty("item").GetProperty("Description").GetString()!;
        const string source="A standalone text guide in docs/controls.md for the arrow keys and space to launch.";
        var terms=DocumentEvidence.NewTerms(description,[source]);
        Assert.True(sample.GetProperty("reply").GetProperty("withinApprovedScope").GetBoolean());
        Assert.Contains("paddle",terms);
        Assert.Contains("movement",terms);
        Assert.Contains("ball",terms);
        Assert.DoesNotContain("launch",terms);
    }

    [Fact]
    public void Reviewer_reconciles_its_own_wait_before_requesting_a_revision()
    {
        var reply = JsonSerializer.Deserialize<SpecialistAgent.ReviewAnswer>(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory,"Fixtures","qwen-reviewer-wait.json")),JsonSerializerOptions.Web)!;
        Assert.Throws<AgentModelJsonException>(() => reply.Check(1));
        Assert.False((reply with { Waiting=[],Results=[] }).Check(1).WithinApprovedScope);
        Assert.True((reply with { MaterialGaps=[] }).Check(1).WithinApprovedScope);
    }

    [Fact]
    public void Withdrawn_assignments_can_return_for_repair_while_the_decision_stays_open()
    {
        var history=JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,"Fixtures","qwen-unresolved-and-incomplete.json")))!;
        var replies=history.Select(text=>JsonSerializer.Deserialize<SpecialistAgent.ReviewAnswer>(text,JsonSerializerOptions.Web)!).ToArray();
        Assert.Throws<AgentModelJsonException>(()=>replies[0].Check(1));
        var repair=replies[1].Check(1);
        Assert.False(repair.WithinApprovedScope);
        Assert.Empty(repair.Selections());
        Assert.Contains(Assert.Single(replies[1].MaterialGaps!).Correction,repair.Reason);
        Assert.DoesNotContain(Assert.Single(replies[1].Waiting!).Statement,repair.Reason);
    }

    [Fact]
    public void Mapping_a_missing_question_does_not_add_it_to_the_assignment()
    {
        var reply = JsonSerializer.Deserialize<SpecialistAgent.ReviewAnswer>(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory,"Fixtures","qwen-unmapped-omission.json")),JsonSerializerOptions.Web)!;
        Assert.True(reply.WithinApprovedScope);
        Assert.Throws<AgentModelJsonException>(() => reply.Check());
        var decision = (reply with { MaterialGaps=[new(1,reply.Reason)] }).Check(3);
        Assert.False(decision.WithinApprovedScope);
        Assert.Empty(decision.Selections());
        Assert.Contains(reply.Reason,decision.Reason);
        Assert.Throws<AgentModelJsonException>(()=>(reply with {MaterialGaps=[new(3,reply.Reason)]}).Check(3));
    }

    [Fact]
    public void Unstructured_commentary_cannot_commission_a_correction()
    {
        var rows=JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,"Fixtures","qwen-no-material-gap.json")));
        Assert.Equal(2,rows.GetArrayLength());
        foreach(var row in rows.EnumerateArray())
            Assert.Throws<JsonException>(()=>row.Deserialize<SpecialistAgent.ReviewAnswer>(JsonSerializerOptions.Web));
    }

    [Fact]
    public void Pending_authority_and_an_independent_assignment_need_distinct_review_entries()
    {
        var replies = JsonSerializer.Deserialize<SpecialistAgent.ReviewAnswer[]>(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory,"Fixtures","glimmer-combined-wait.json")),JsonSerializerOptions.Web)!;
        Assert.Equal(2,replies.Length);
        foreach (var reply in replies)
        {
            Assert.Throws<AgentModelJsonException>(() => reply.Check());
            var original = Assert.Single(reply.Results!);
            var corrected = reply with { MaterialGaps=[],
                Results=[original with { DecisionIndex=null, Statement="Compare the available offers." }],
                Waiting=[new("Obtain direction on a third offer.",original.SourceIndexes,original.DecisionIndex)] };
            var selected = corrected.Check().Selections();
            Assert.Equal(original.AssignmentIndexes,selected[0].AssignmentIndexes);
            Assert.Null(selected[0].DecisionIndex);
            Assert.Empty(selected[1].AssignmentIndexes);
            Assert.Equal(original.DecisionIndex,selected[1].DecisionIndex);
        }
    }

    [Fact]
    public void Returned_work_keeps_the_original_reason_and_one_review_requirement()
    {
        var history = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory,"Fixtures","qwen-returned-work.json")));
        Assert.NotEmpty(history.EnumerateArray());
        foreach (var entry in history.EnumerateArray())
        {
            var decision = entry.GetProperty("response").Deserialize<WorkRefinementJudgment>(JsonSerializerOptions.Web)!;
            Assert.False(decision.WithinApprovedScope);
            Assert.False(string.IsNullOrWhiteSpace(decision.Reason));
            var original = new WorkRefinementRequest(Guid.NewGuid(),Guid.NewGuid(),decision.Reason,
                new(Guid.NewGuid(),Guid.NewGuid(),new string('e',64)),[],[],["Preserve the submitted record."]);
            var request = SpecialistAgent.WithReviewProcess(original);
            Assert.Same(request,SpecialistAgent.WithReviewProcess(request));
            Assert.Equal(original.Reason,request.Reason);
            Assert.Equal(original.Constraints[0],request.Constraints[0]);
            Assert.Equal(2,request.Constraints.Count);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Review_preserves_distinct_parent_and_sibling_constraints(bool registered)
    {
        var draft = new WorkRefinementDraft("Two branches", [
            new("Epic", "Parent", "", ["A", "B", "Only on parent"], null, [], null),
            new("Story", "First", "", ["A", "a", "B", "A plus evidence"], 0, [], null),
            new("Task", "First result", "", ["A"], 1, [], "one"),
            new("Story", "Second", "", ["B"], 0, [], null),
            new("Task", "Second result", "", ["B"], 3, [], "two")
        ]) { Register = registered ? new([], [], [], []) : null };
        var before = JsonSerializer.Serialize(draft);
        var view = JsonSerializer.SerializeToElement(SpecialistAgent.ReviewDraft(draft));
        var parents = view.GetProperty("containers").EnumerateArray().ToDictionary(
            p => p.GetProperty("index").GetInt32(),
            p => p.GetProperty("item").GetProperty("AcceptanceCriteria").Deserialize<string[]>()!);
        Assert.Equal(["Only on parent"], parents[0]);
        Assert.Equal(["a", "B", "A plus evidence"], parents[1]);
        Assert.Empty(parents[3]);
        Assert.Equal([2, 4], view.GetProperty("assignments").EnumerateArray().Select(i => i.GetProperty("index").GetInt32()));
        Assert.Equal(before, JsonSerializer.Serialize(draft));
    }

    [Theory]
    [InlineData(0,1)]
    [InlineData(1,2)]
    public void Review_shows_which_assignments_serve_both_findings(int attempt,int count)
    {
        var history = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory,"Fixtures","qwen-shared-review.json")));
        var rejected = history[attempt];
        Assert.False(rejected.GetProperty("rejection").GetProperty("withinApprovedScope").GetBoolean());
        var draft = rejected.GetProperty("draft").Deserialize<WorkRefinementDraft>()!;
        var view = JsonSerializer.SerializeToElement(SpecialistAgent.ReviewDraft(draft));
        var assignments = view.GetProperty("assignments").EnumerateArray().ToArray();
        Assert.Equal(count,assignments.Length);
        Assert.Equal(draft.Items.Count-count,view.GetProperty("containers").GetArrayLength());
        Assert.Empty(view.GetProperty("deferredForReview").EnumerateArray());
        Assert.Equal(draft.Register!.Retained.Count,view.GetProperty("priorDraftHistory").GetArrayLength());
        foreach (var item in assignments)
        {
            Assert.NotNull(draft.Items[item.GetProperty("index").GetInt32()].RoleKey);
            var review = item.GetProperty("requiredReview");
            Assert.True(review.GetProperty("independentOfAuthor").GetBoolean());
            Assert.Equal("independentApproval",review.GetProperty("decisionKind").GetString());
            Assert.False(review.GetProperty("grantsExternalAuthority").GetBoolean());
            Assert.Equal("quality",review.GetProperty("stage").GetString());
            Assert.False(item.GetProperty("item").TryGetProperty("Verifications",out _));
            Assert.False(item.GetProperty("item").TryGetProperty("AcceptanceCriteria",out _));
            Assert.NotEmpty(review.GetProperty("method").GetString()!);
            Assert.NotEmpty(review.GetProperty("decision").GetString()!);
            Assert.Equal(draft.Items[item.GetProperty("index").GetInt32()].AcceptanceCriteria,
                review.GetProperty("criteria").Deserialize<string[]>());
            Assert.Equal(draft.Register!.Findings.Select(f => f.FindingId),
                item.GetProperty("findingIds").EnumerateArray().Select(id => id.GetGuid()));
        }
        Assert.Equal(draft.Items.Sum(i => i.Verifications.Count),view.GetProperty("automatedChecks").GetArrayLength());
    }
}
