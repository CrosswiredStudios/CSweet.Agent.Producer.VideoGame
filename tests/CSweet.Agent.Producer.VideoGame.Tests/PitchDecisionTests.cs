using System.Text.Json;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public class PitchDecisionTests
{
    // Contract-only examples with random identities. No company or execution state is involved.
    [Theory]
    [InlineData("matching", true)]
    [InlineData("pending", false)]
    [InlineData("hold", false)]
    [InlineData("free text", false)]
    [InlineData("other owner", false)]
    [InlineData("other manager", false)]
    [InlineData("other task", false)]
    [InlineData("other stage", false)]
    [InlineData("other source", false)]
    [InlineData("superseded", false)]
    [InlineData("no separation", false)]
    [InlineData("missing evidence", false)]
    [InlineData("changed pitch", false)]
    [InlineData("other revision", false)]
    [InlineData("missing pitch", false)]
    public void Only_an_explicit_bound_choice_is_returned_for_verification(string scenario, bool expected)
    {
        var owner = Guid.NewGuid();
        var director = Guid.NewGuid();
        var project = Guid.NewGuid();
        var board = Guid.NewGuid();
        var task = Guid.NewGuid();
        var stage = Guid.NewGuid();
        var source = new ArtifactPackageMemberDigest(Guid.NewGuid(), Guid.NewGuid(), "video-game.production-sources.v1", new string('b', 64));
        var original = new ArtifactPackageMemberDigest(Guid.NewGuid(), Guid.NewGuid(), "video-game.vision.v1", new string('c', 64));
        var statement = $"I confirm my existing CEO approval of the unchanged pitch applies to source {source.ArtifactId:D}, revision {source.AcceptedRevisionId:D}, SHA-256 {source.Sha256}.";
        if (scenario != "no separation") statement += " This is separate from planning approval.";
        var choice = scenario switch { "hold" => "hold", "free text" => "provide-direction", _ => "use-original-pitch" };
        var evidence = new List<EvidenceReference>();
        if (scenario != "missing evidence") evidence.Add(new("artifact", source.ArtifactId, source.AcceptedRevisionId, source.Sha256, source.TypeKey, "Accepted"));
        if (scenario != "missing pitch") evidence.Add(new("artifact", original.ArtifactId, original.AcceptedRevisionId, original.Sha256, original.TypeKey, "Accepted"));
        var answer = new DecisionRecord(Guid.NewGuid(), project, "video-game.management-direction.v1", "Which revision?",
            "material-strategy-change", [new("use-original-pitch", "Approve", statement), new("hold", "Hold", null),
                new("provide-direction", "Clarify", null)], "hold", choice, scenario == "pending" ? "Pending" : "Decided", statement,
            evidence,
            Guid.NewGuid(), scenario == "superseded" ? Guid.NewGuid() : null, null, 2, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            JsonSerializer.SerializeToElement(new { kind = "video-game.pitch-binding-review.v1", boardId = board,
                workItemId = task, stageId = stage, attemptId = Guid.NewGuid(), source, original }, JsonSerializerOptions.Web))
        {
            RequestedByOrganizationUserId = scenario == "other manager" ? Guid.NewGuid() : director,
            DecidedByOrganizationUserId = scenario == "other owner" ? Guid.NewGuid() : owner
        };
        Assert.Equal(expected, SpecialistAgent.IsPitchConfirmation(answer, project, director, owner, board,
            scenario == "other task" ? Guid.NewGuid() : task, scenario == "other stage" ? Guid.NewGuid() : stage,
            scenario == "other source" ? source with { AcceptedRevisionId = Guid.NewGuid() } : source,
            scenario == "changed pitch" ? original with { Sha256 = new string('d', 64) } :
                scenario == "other revision" ? original with { AcceptedRevisionId = Guid.NewGuid() } : original));
    }
}
