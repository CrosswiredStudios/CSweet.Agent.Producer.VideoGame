using System.Text.Json;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed class SoftwareApprovalRecoveryTests
{
    [Fact]
    public void Permission_record_requires_one_matching_checkout_on_the_reviewed_commit()
    {
        var commit = new string('a', 40);
        var digest = new string('b', 64);
        var checkout = new WorkExecutionEvidence("qa-development-launch", "vite-clean-checkout-v2",
            JsonSerializer.Serialize(new { SourceCommitSha = commit, LockSha256 = digest, Passed = true }));
        Assert.True(SpecialistAgent.MatchesObservedLock([checkout], commit, digest));
        Assert.False(SpecialistAgent.MatchesObservedLock([checkout], new string('c', 40), digest));
        Assert.False(SpecialistAgent.MatchesObservedLock([checkout], commit, new string('d', 64)));
        Assert.False(SpecialistAgent.MatchesObservedLock([checkout, checkout], commit, digest));
        Assert.False(SpecialistAgent.MatchesObservedLock([checkout with { Value = "{" }], commit, digest));
        Assert.False(SpecialistAgent.MatchesObservedLock([], commit, digest));
    }
}
