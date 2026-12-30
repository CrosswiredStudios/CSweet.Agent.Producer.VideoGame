using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;
using CrosswiredStudios.VideoGame.AgentKit;
using System.Text.Json;

namespace CSweet.Agent.Producer.VideoGame.Tests;

public sealed class ManifestTests
{
    [Fact]
    public async Task OutputManifestAndReleaseNotes_MatchCompiledVersion()
    {
        var agent = new SpecialistAgent();
        var outputManifest = await AgentManifestLoader.LoadAsync(
            Path.Combine(AppContext.BaseDirectory, "csweet-plugin.json"), CancellationToken.None);
        Assert.Equal(agent.AgentId, outputManifest.Id);
        Assert.Equal(agent.Version, outputManifest.Version);
        Assert.Contains(outputManifest.Requires, x => x.Name == WorkItemCapabilities.ReadTypes);
        Assert.Contains(outputManifest.Requires, x => x.Name == "work.flow-metrics.read.v1" && x.Scope == "team");
        var project = System.Xml.Linq.XDocument.Load(Path.Combine(RepositoryRoot(),
            "src/CSweet.Agent.Producer.VideoGame/CSweet.Agent.Producer.VideoGame.csproj"));
        Assert.Equal(agent.Version, project.Descendants("Version").Single().Value);
        var notes = await File.ReadAllLinesAsync(Path.Combine(RepositoryRoot(), "releases", $"{agent.Version}.md"));
        Assert.Equal($"# {agent.Version}", notes[0]);
    }

    [Fact]
    public async Task Manifest_IsValidAndMatchesAgent()
    {
        var root = RepositoryRoot();
        var path = Path.Combine(root, "csweet-plugin.json");

        var manifest = await AgentManifestLoader.LoadAsync(path, CancellationToken.None);
        Assert.Equal("OnDemand", manifest.Runtime.DefaultActivationMode);
        var agent = new SpecialistAgent();
        Assert.IsAssignableFrom<CSweetManagerAgentBase>(agent);
        Assert.Equal(AgentBaseTypes.Manager, manifest.RolePolicy!.BaseType);

        foreach (var name in new[] { "work.item.read", "work.item.comment", "work.orchestration.cancel", "work.orchestration.replan.v1", "work.sprint.carryover" })
            Assert.Contains(manifest.Requires, x => x.Name == name && x.Scope == "team");
        Assert.Empty(manifest.WorkstreamProfiles.Provides);
        Assert.Equal(agent.AgentId, manifest.Id);
        Assert.Equal(agent.Version, manifest.Version);
        Assert.Equal(agent.Version, typeof(SpecialistAgent).Assembly.GetName().Version?.ToString(3));
        var contextWindow = Assert.Single(manifest.Configuration,
            field => field.Key == "maxContextWindowTokens");
        var outputTokens = Assert.Single(manifest.Configuration,
            field => field.Key == "maxOutputTokens");
        Assert.Equal(256_000, contextWindow.DefaultValue!.Value.GetInt32());
        Assert.Equal(128_000, outputTokens.DefaultValue!.Value.GetInt32());
        Assert.Equal("maxContextWindowTokens", outputTokens.LessThanFieldKey);
        Assert.Contains(agent.PrimaryCapability, manifest.Capabilities);
        Assert.Empty(VideoGameSpecialistConformance.ValidateManifest(
            path, agent.AgentId, agent.DeclaredRoleKey, agent.PrimaryCapability));
        Assert.True(VideoGameSpecialistConformance.StateKeysAreIsolated(
            agent.DeclaredRoleKey, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()));
        Assert.True(File.Exists(Path.Combine(
            root,
            manifest.Runtime.ProjectPath!.Replace('/', Path.DirectorySeparatorChar))));

        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        var required = json.RootElement.GetProperty("requires").EnumerateArray()
            .Select(x => x.GetProperty("name").GetString()).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("agent.onboarding.complete.v1", required);
        Assert.Contains("platform.workstream.plan.propose.v2", required);
        Assert.Contains(WorkstreamCapabilityNames.AdvanceLifecycleV1, required);
        Assert.Contains(WorkstreamCapabilityNames.GateReadV1, required);
        Assert.Contains(WorkstreamCapabilityNames.GateSubmitV1, required);
        Assert.Contains(WorkstreamCapabilityNames.GateDecideV1, required);
        Assert.Contains(WorkstreamEventNames.GateDecidedV1,
            json.RootElement.GetProperty("events").GetProperty("subscribes").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains(manifest.Requires, x => x.Name == PlatformCapabilities.ResourceChangePropose
            && x.Scope == "organization");
        Assert.Contains(CommunicationEvents.MessageReceived,
            json.RootElement.GetProperty("events").GetProperty("subscribes").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains(AgentLifecycleEvents.Onboarded,
            json.RootElement.GetProperty("events").GetProperty("subscribes").EnumerateArray().Select(x => x.GetString()));
        foreach (var capability in new[] {
            ProjectDeliveryCapabilities.Prepare, WorkstreamCapabilityNames.PortfolioReadV1,
            WorkstreamCapabilityNames.ReadV1, WorkstreamCapabilityNames.TeamRosterReadV2, WorkstreamCapabilityNames.ChangeProposeV1,
            PlatformCapabilities.ResourceChangeRead, PlatformCapabilities.AgentOperatingStateRead, PlatformCapabilities.AgentOperatingStateWrite,
            CommunicationCapabilities.CoordinationStartBoard, CommunicationCapabilities.CoordinationRead,
            WorkItemCapabilities.Read, WorkItemCapabilities.Create, WorkItemCapabilities.Estimate, WorkItemCapabilities.FinalizeDelivery, WorkItemCapabilities.Move,
            WorkSprintCapabilities.Create, WorkSprintCapabilities.Read, WorkSprintCapabilities.ManageScope,
            WorkOrchestrationCapabilities.ConfigureProfile, WorkOrchestrationCapabilities.Read, WorkOrchestrationCapabilities.Preflight, WorkOrchestrationCapabilities.Start,
            SourceControlCapabilities.ProvisionRepository, SourceControlCapabilities.TeamRepositoryOptions,
            GitMergeCapabilities.Review, GitMergeCapabilities.Authorize })
            Assert.Contains(capability, required);        Assert.Contains("work.item.create", required);
        Assert.Contains("communication.coordination.start-board.v1", required);
        Assert.Contains("work.personal-todo.add.v1", required);
        Assert.Contains("work.personal-todo.defer.v1", required);
        Assert.Contains("platform.artifact-package.submit.v1", required);
        Assert.Contains("com.csweet.work.personal-todo.available.v1",
            json.RootElement.GetProperty("events").GetProperty("subscribes").EnumerateArray()
                .Select(x => x.GetString()));
    }

    [Fact]
    public void Output_budget_uses_configuration_and_stays_below_context_window()
    {
        Assert.Equal(128_000, SpecialistAgent.ResolveOutputTokens(new AgentSettings(
            new Dictionary<string, JsonElement>())));
        Assert.Equal(128_000, SpecialistAgent.ResolveOutputTokens(new AgentSettings(
            new Dictionary<string, JsonElement>
            {
                ["maxOutputTokens"] = JsonSerializer.SerializeToElement(128_000)
            })));
        Assert.Equal(24_999, SpecialistAgent.ResolveOutputTokens(new AgentSettings(
            new Dictionary<string, JsonElement>
            {
                ["maxContextWindowTokens"] = JsonSerializer.SerializeToElement(25_000),
                ["maxOutputTokens"] = JsonSerializer.SerializeToElement(32_000)
            })));
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null &&
               (!File.Exists(Path.Combine(directory.FullName, "csweet-plugin.json")) ||
                !Directory.Exists(Path.Combine(directory.FullName, "src"))))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root was not found.");
    }
}
