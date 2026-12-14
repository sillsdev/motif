using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Mcp;
using SIL.Motif.Mcp.Exposure;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

[Trait("MotifTestLevel", "Unit")]
public sealed class ExposurePolicyTests
{
    [Fact]
    public void GdrShowIsAReleasedReadGdrEditAndAddStageInTheReleasedSetAndTheOtherGdrCommandsAreAutonomousOnly()
    {
        var commands = CommandCatalog.All.Where(command => command.Name.StartsWith("guide ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(["guide add", "guide check", "guide decide", "guide edit", "guide list", "guide move", "guide pattern add", "guide pattern approve", "guide pattern retire", "guide reaffirm", "guide refresh-tables", "guide show", "guide source add", "guide source link", "guide source list"], commands.Select(command => command.Name).Order(StringComparer.Ordinal));
        string[] agentTools = ["guide show", "guide list", "guide check", "guide decide", "guide edit", "guide add", "guide move", "guide pattern add", "guide pattern retire", "guide reaffirm", "guide refresh-tables", "guide source add", "guide source link", "guide source list"];
        foreach (var command in commands)
        {
            Assert.Equal(agentTools.Contains(command.Name) || command.Agent == AgentClass.HumanOnly ? CommandSurface.Released : CommandSurface.Autonomous, command.Surface);
            Assert.Equal(command.Name == "guide pattern approve", command.Agent == AgentClass.HumanOnly);
            Assert.Equal(agentTools.Contains(command.Name), command.IsAgentTool);
        }
        var routes = AgentTools.All.SelectMany(tool => tool.Routes).Where(route => route.Command.StartsWith("guide ", StringComparison.Ordinal));
        Assert.Equal(agentTools.Order(StringComparer.Ordinal), routes.Select(route => route.Command).Order(StringComparer.Ordinal));
        var full = PolicyFor(ToolProfile.Load("full"));
        Assert.All(["guide show", "guide list", "guide check", "guide decide"], verb => Assert.True(full.Exposes(verb)));
        var phonology = PolicyFor(ToolProfile.Load("phonology"));
        Assert.True(phonology.Exposes("guide show"));
        Assert.True(phonology.Exposes("guide list"));
        Assert.False(phonology.Exposes("guide check"));
        Assert.False(phonology.Exposes("guide decide"));
    }

    [Fact]
    public void NoAutonomousCommandIsExposedOrListedUnderAnyProfile()
    {
        var autonomous = CommandCatalog.All.Where(command => command.Surface == CommandSurface.Autonomous)
            .Select(command => command.Name).ToArray();
        Assert.NotEmpty(autonomous);
        var routed = AgentTools.All.SelectMany(tool => tool.Routes).Select(route => route.Command).ToHashSet();
        foreach (var profile in new[] { ToolProfile.Builtin, ToolProfile.Load("phonology") })
        {
            var policy = ExposurePolicy.Create(
                new ExposureSettings(new CommandSurfacePolicy(true, autonomousEnabled: true), profile), AgentTools.All);
            foreach (var name in autonomous)
            {
                Assert.False(policy.Exposes(name), name);
                Assert.DoesNotContain(name, routed);
            }
        }
    }

    private static ExposurePolicy PolicyFor(ToolProfile profile) =>
        ExposurePolicy.Create(new ExposureSettings(new CommandSurfacePolicy(false), profile), AgentTools.All);

    public static TheoryData<string> ShippedProfiles()
    {
        var data = new TheoryData<string> { "builtin" };
        foreach (var path in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "profiles"), "*.json").Order())
            data.Add(Path.GetFileNameWithoutExtension(path));
        return data;
    }

    private static ToolProfile Profile(string name) => name == "builtin" ? ToolProfile.Builtin : ToolProfile.Load(name);

    // The expectation is frozen: the tool-list golden where one exists, otherwise the profile's own explicit list.
    private static List<(string Name, string? Description)> FrozenExpectation(string name, ToolProfile profile)
    {
        if (profile.AllTools) return [.. AgentTools.All.Select(tool => (tool.Name, (string?)null))];
        if (ToolsListGolden.Exists(name))
            return [.. ToolsListGolden.Read(name)
                .Select(node => (node["name"]!.GetValue<string>(), (string?)node["description"]!.GetValue<string>()))];
        return [.. profile.Tools.Select(selection => (selection.As ?? selection.Tool, selection.Description))];
    }

    [Theory]
    [MemberData(nameof(ShippedProfiles))]
    public void ThePolicyExposesExactlyTheToolsTheProfileListsInOrder(string name)
    {
        var profile = Profile(name);
        var expected = FrozenExpectation(name, profile);
        var actual = PolicyFor(profile).Tools;

        Assert.Equal(expected.Select(tool => tool.Name), actual.Select(tool => tool.Name));
        for (var index = 0; index < expected.Count; index++)
            if (expected[index].Description is { } description) Assert.Equal(description, actual[index].Description);
        Assert.Equal(actual.Select(tool => tool.Name), MotifMcpServer.Expose(profile).Select(tool => tool.Name));
    }

    [Fact]
    public void TheDefaultProfileNamesOnlyToolsThatExistAndEachOnceInTheServersOrder()
    {
        var known = AgentTools.All.Select(tool => tool.Name).ToList();
        var listed = ToolProfile.Builtin.Tools.Select(selection => selection.Tool).ToList();

        Assert.NotEmpty(listed);
        Assert.Empty(listed.Except(known));
        Assert.Equal(listed.Count, listed.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(known.Where(listed.Contains), listed);
        Assert.False(ToolProfile.Builtin.AllTools);
        Assert.All(ToolProfile.Builtin.Tools, selection => Assert.Null(selection.AlwaysLoad));
    }

    [Fact]
    public void AProfileMayExposeEveryToolAndAProfileWithNoToolListIsRefused()
    {
        var all = new ToolProfile("all", null, null, "concise", [], AllTools: true);

        Assert.Equal(AgentTools.All.Select(tool => tool.Name), PolicyFor(all).Tools.Select(tool => tool.Name));

        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "bare.json");
            File.WriteAllText(path, "{ \"name\": \"bare\" }");
            Assert.Throws<ProfileException>(() => ToolProfile.Load(path));
            File.WriteAllText(path, "{ \"name\": \"full\", \"allTools\": true }");
            Assert.True(ToolProfile.Load(path).AllTools);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void NoSourceFileMentionsAnOnByDefaultSwitch()
    {
        var root = Path.Combine(SourceTree.Root, "src");
        var sep = Path.DirectorySeparatorChar;
        var hits = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{sep}obj{sep}") && !path.Contains($"{sep}bin{sep}"))
            .Where(path => File.ReadAllText(path).Contains("OnByDefault", StringComparison.Ordinal))
            .ToList();

        Assert.Empty(hits);
    }

    [Theory]
    [MemberData(nameof(ShippedProfiles))]
    public void TheProposalLabelAndLinkVerbsAreDraftClassAndOnlyTheFullProfileExposesThem(string name)
    {
        var policy = PolicyFor(Profile(name));
        foreach (var verb in new[] { "proposal label add", "proposal label remove", "proposal link", "proposal unlink" })
        {
            var descriptor = CommandCatalog.All.Single(command => command.Name == verb);
            Assert.Equal((CommandSurface.Released, AgentClass.Draft), (descriptor.Surface, descriptor.Agent));
            Assert.Equal(name == "full", policy.Exposes(verb));
        }
    }

    [Fact]
    public void EveryRouteNamesACataloguedCommand()
    {
        var names = CommandCatalog.All.Select(command => command.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var tool in AgentTools.All)
            foreach (var route in tool.Routes)
            {
                Assert.Contains(route.Command, names);
                Assert.Equal(CommandCatalog.All.Single(command => command.Name == route.Command).Agent, route.Class);
            }
        Assert.Contains(AgentTools.All, tool => tool.Routes.Any(route => route.Selector is not null));
    }

    [Theory]
    [MemberData(nameof(ShippedProfiles))]
    public void NoProfileReachesAHumanOnlyOrDeveloperCommand(string name)
    {
        var policy = PolicyFor(Profile(name));
        foreach (var command in policy.RouteTable.Keys)
        {
            var descriptor = CommandCatalog.All.Single(candidate => candidate.Name == command);
            Assert.True(ExposurePolicy.IsAgentEligible(descriptor.Surface, descriptor.Agent), command);
            Assert.NotEqual(CommandSurface.Developer, descriptor.Surface);
            Assert.NotEqual(AgentClass.HumanOnly, descriptor.Agent);
        }
    }

    [Fact]
    public void ADedicatedToolBeatsASelectorRouteForTheSameVerb()
    {
        var policy = PolicyFor(ToolProfile.Load("full"));

        var phoneme = Assert.IsType<CommandExposure.Tool>(policy.Resolve("compose-author-phoneme"));
        Assert.Equal("motif_add_phoneme", phoneme.ToolName);
        Assert.Null(phoneme.Selector);
        Assert.Contains("draft", phoneme.ArgNames);
    }

    [Fact]
    public void TheComposeToolBeatsTheBatchForAVerbBothServeWhateverTheToolOrder()
    {
        var compose = new ToolSelection("motif_compose", null, null, null);
        var batch = new ToolSelection("motif_compose_batch", null, null, null);
        foreach (var tools in new[] { new[] { compose, batch }, new[] { batch, compose } })
        {
            var policy = PolicyFor(new ToolProfile("both", null, null, "concise", tools));
            var step = Assert.IsType<CommandExposure.Tool>(policy.Resolve("compose-author-phoneme"));
            Assert.Equal("motif_compose", step.ToolName);
            Assert.Equal(new ToolSelector("steps[].verb", "compose-author-phoneme"), step.Selector);
        }
    }

    [Fact]
    public void EachSelectorPathNamesTheVerbDiscriminatorOfItsToolsRealSchema()
    {
        foreach (var tool in AgentTools.All.Where(tool => tool.VerbSelector is not null))
        {
            var path = tool.VerbSelector!.Split("[].");
            var items = tool.InputSchema["properties"]![path[0]]!["items"]!["oneOf"]!.AsArray();
            var verbs = items.Select(branch => branch!["properties"]![path[1]]!["enum"]![0]!.GetValue<string>()).ToHashSet();
            var routed = tool.Routes.Select(route => route.Command).ToHashSet();

            Assert.NotEmpty(routed);
            Assert.All(routed, verb => Assert.Contains(verb, verbs));
            Assert.All(tool.Routes, route => Assert.Equal(tool.VerbSelector, route.Selector!.Argument));
        }
    }

    [Fact]
    public void AVerbWithNoDedicatedToolIsReachedByTheBatchSelector()
    {
        var profile = new ToolProfile("batch-only", null, null, "concise", [new ToolSelection("motif_compose_batch", null, null, null)]);
        var policy = PolicyFor(profile);

        var step = Assert.IsType<CommandExposure.Tool>(policy.Resolve("compose-author-phoneme"));
        Assert.Equal("motif_compose_batch", step.ToolName);
        Assert.Equal(new ToolSelector("intents[].verb", "compose-author-phoneme"), step.Selector);
    }

    [Fact]
    public void ACommandNoToolReachesIsAStepForThePerson()
    {
        var policy = PolicyFor(ToolProfile.Load("full"));

        Assert.False(policy.Exposes("apply --proposal"));
        Assert.Equal(new CommandExposure.PersonStep("apply --proposal"), policy.Resolve("apply --proposal"));
    }

    [Fact]
    public void ANextStepNamingATypedComposerRendersAsTheToolThatServesIt()
    {
        var refusal = new Refusal("test.next", FailureReason.Refused, "Not yet.");
        var step = new NextStep("compose-author-feature-value", new Dictionary<string, NextArg>());
        var policy = PolicyFor(ToolProfile.Load("full"));

        var text = RefusalMapper.RenderStep(step, refusal, policy, null);

        Assert.Equal(" Call `motif_add_feature_value`.", text);
    }
}
