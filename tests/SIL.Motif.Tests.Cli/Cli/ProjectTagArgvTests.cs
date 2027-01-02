using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using System.Text.Json;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class ProjectTagArgvTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-project-tag-cli-");
    private readonly string _workerRoot;

    public static TheoryData<string[]> ForwardedSetterCannotSupplyMissingValueCases => new()
    {
        new[] { "--json", "--set", "--", "--set", "cebu" },
        new[] { "--set", "--json", "--", "--set", "cebu" },
    };

    public static TheoryData<string[]> RepeatedSetterCases => new()
    {
        new[] { "--set", "fji", "--set", "tuv", "--" },
        new[] { "--set", "fji", "--set", "--json", "--" },
    };

    public ProjectTagArgvTests()
    {
        _workerRoot = Path.Combine(_root, "worker");
        Directory.CreateDirectory(_workerRoot);
    }

    [Fact]
    public async Task ANewProjectUsesItsVernacularCodeAndARepeatedCodeUsesItsFolder()
    {
        var first = Project("cebuano", "ceb");
        var second = Project("wolff", "ceb");

        Assert.Equal("ceb", await Read(first));
        Assert.Equal("wolff", await Read(second));

        var text = await Run("project", "tag", "--project", first);
        Assert.True(text.ExitCode == 0, ProcessFailure(text));
        Assert.Equal("Project tag: ceb" + Environment.NewLine, text.Output);
    }

    [Fact]
    public async Task ATwoLetterVernacularUsesItsThreeLetterLanguageCode()
    {
        var project = Project("french", "fr-Latn");

        Assert.Equal("fra", await Read(project));
    }

    [Fact]
    public async Task AnInvalidFolderFallbackIsRefusedAndATakenValidFolderGetsANumberedLanguageTag()
    {
        var first = Project("first", "wol");
        Assert.Equal("wol", await Read(first));

        var invalidFolder = Project("###", "wol");
        Assert.Equal(SIL.Motif.Host.Store.ProjectTagProblem.Invalid,
            Assert.Throws<SIL.Motif.Host.Store.ProjectTagException>(() => Register(invalidFolder)).Problem);

        var folderOwner = Project("folder-owner", "eng");
        Assert.Equal("eng", await Read(folderOwner));
        var setFolderTag = await Run("project", "tag", "--project", folderOwner, "--set", "wolff", "--json");
        Assert.True(setFolderTag.ExitCode == 0, ProcessFailure(setFolderTag));
        var takenFolder = Project("nested/wolff", "wol");
        Assert.Equal("wol-2", await Read(takenFolder));
    }

    [Fact]
    public async Task TwoCopiesUnderOneWorkerRootAndLaneGetDistinctTagsAndExplicitTakeNamesTheHolder()
    {
        var scratch = Project("scratch/swh", "swh");
        var live = Project("live/swh", "swh");
        Register(scratch);
        Register(live);

        Assert.Equal("swh", await ReadWithLane("swh", scratch));
        Assert.Equal("swh-2", await ReadWithLane("swh", live));

        var taken = await RunWithLane("swh", "project", "tag", "--project", live, "--set", "swh", "--json");
        Assert.True(taken.ExitCode != 0, ProcessFailure(taken));
        using var document = JsonDocument.Parse(taken.Error);
        var root = document.RootElement;
        Assert.Equal("project.tag-taken", root.GetProperty("code").GetString());
        var detail = root.GetProperty("detail");
        Assert.Equal("swh", detail.GetProperty("tag").GetString());
        Assert.Equal(Path.GetFullPath(scratch), detail.GetProperty("collidingProject").GetString());
        var message = root.GetProperty("message").GetString()!;
        Assert.Contains(Path.GetFullPath(scratch), message, StringComparison.Ordinal);
        Assert.Contains($"motif project tag --set <new-tag> --project \"{Path.GetFullPath(live)}\"", message, StringComparison.Ordinal);
        Assert.Contains($"motif project tag --set <new-tag> --project \"{Path.GetFullPath(scratch)}\"", message, StringComparison.Ordinal);
        Assert.Contains("MOTIF_WORKER_ROOT", message, StringComparison.Ordinal);
        Assert.Equal("swh", await ReadWithLane("swh", scratch));
        Assert.Equal("swh-2", await ReadWithLane("swh", live));
    }

    [Fact]
    public async Task ReadingTheTagOfAnUnregisteredProjectRefusesAndRegistersNothing()
    {
        var project = Project("cebuano", "ceb");

        var read = await Run("project", "tag", "--project", project, "--json");

        Assert.True(read.ExitCode != 0, ProcessFailure(read));
        Assert.Contains("project.tag-unavailable", read.Error, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_workerRoot, "motif.db")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASetFlagWithoutAValueRefusesAndLeavesTheExistingTag(bool jsonFollowsSet)
    {
        var project = Project("cebuano", "ceb");
        Assert.Equal("ceb", await Read(project));

        var explicitTag = await Run("project", "tag", "--project", project, "--set", "cebu", "--json");
        Assert.True(explicitTag.ExitCode == 0, ProcessFailure(explicitTag));
        Assert.Equal("cebu", await Read(project));

        var arguments = new List<string> { "project", "tag", "--project", project, "--set" };
        if (jsonFollowsSet) arguments.Add("--json");
        var missingValue = await Run(arguments.ToArray());
        Assert.True(missingValue.ExitCode != 0, ProcessFailure(missingValue));
        Assert.Contains("project tag --set", missingValue.Error, StringComparison.Ordinal);
        Assert.Equal("cebu", await Read(project));
    }

    [Theory]
    [MemberData(nameof(ForwardedSetterCannotSupplyMissingValueCases))]
    public async Task AForwardedSetterCannotSupplyAMissingMotifSetterValue(string[] argumentsAfterProject)
    {
        var project = Project("cebuano", "ceb");
        Assert.Equal("ceb", await Read(project));

        var arguments = new List<string> { "project", "tag", "--project", project };
        arguments.AddRange(argumentsAfterProject);
        var missingValue = await Run(arguments.ToArray());

        Assert.True(missingValue.ExitCode != 0, ProcessFailure(missingValue));
        Assert.Contains("project tag --set", missingValue.Error, StringComparison.Ordinal);
        Assert.Equal("ceb", await Read(project));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASetterBeforeForwardingCannotBeInvalidatedOrOverriddenByTheForwardedSetter(
        bool forwardedSetterHasValue)
    {
        var project = Project("cebuano", "ceb");
        var arguments = new List<string>
        {
            "project", "tag", "--project", project, "--set", "fji", "--", "--set",
        };
        if (forwardedSetterHasValue) arguments.Add("tuv");

        var set = await Run(arguments.ToArray());

        Assert.True(set.ExitCode == 0, ProcessFailure(set));
        Assert.Equal("fji", await Read(project));
    }

    [Theory]
    [MemberData(nameof(RepeatedSetterCases))]
    public async Task ASecondSetterBeforeForwardingIsRefusedAndLeavesTheTag(string[] setterArguments)
    {
        var project = Project("cebuano", "ceb");
        var arguments = new List<string> { "project", "tag", "--project", project };
        arguments.AddRange(setterArguments);
        var set = await Run(arguments.ToArray());

        Assert.True(set.ExitCode != 0, ProcessFailure(set));
        Assert.Contains("--set was given more than once", set.Error, StringComparison.Ordinal);
        Assert.Equal("ceb", await Read(project));
    }

    [Fact]
    public async Task TheLiteralTrueIsAValidExplicitTag()
    {
        var project = Project("cebuano", "ceb");
        Assert.Equal("ceb", await Read(project));

        var set = await Run("project", "tag", "--project", project, "--set", "true", "--json");
        Assert.True(set.ExitCode == 0, ProcessFailure(set));

        Assert.Equal("true", await Read(project));
    }

    [Fact]
    public async Task APersonCanSetAndReadAValidTagAndInvalidOrTakenTagsAreRefused()
    {
        var first = Project("cebuano", "ceb");
        var second = Project("wolff", "wol");
        Assert.Equal("ceb", await Read(first));
        Assert.Equal("wol", await Read(second));

        var set = await Run("project", "tag", "--project", first, "--set", "cebu", "--json");
        Assert.True(set.ExitCode == 0, ProcessFailure(set));
        Assert.Equal("cebu", await Read(first));

        var invalid = await Run("project", "tag", "--project", first, "--set", "Bad_Tag", "--json");
        Assert.True(invalid.ExitCode != 0, ProcessFailure(invalid));
        Assert.Contains("project.tag-invalid", invalid.Error, StringComparison.Ordinal);
        Assert.Equal("cebu", await Read(first));

        var taken = await Run("project", "tag", "--project", second, "--set", "cebu", "--json");
        Assert.True(taken.ExitCode != 0, ProcessFailure(taken));
        Assert.Contains("project.tag-taken", taken.Error, StringComparison.Ordinal);
        Assert.Equal("wol", await Read(second));

        var otherCommand = await Run("new", "--project", first, "--draft", "local-draft", "--json");
        Assert.True(otherCommand.ExitCode == 0, ProcessFailure(otherCommand));
        Assert.Equal("cebu", await Read(first));
    }

    private string Project(string folder, string vernacular)
    {
        var path = Path.Combine(_root, "projects", folder, "project.fwdata");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $"""
            <?xml version="1.0" encoding="utf-8"?>
            <languageproject version="7000072">
              <rt class="LangProject" guid="{Guid.NewGuid():D}" ownerguid="">
                <CurVernWss><Uni>{vernacular}</Uni></CurVernWss>
              </rt>
            </languageproject>
            """);
        return path;
    }

    // A Read verb registers nothing, so the project is registered the way a writing verb registers it.
    private SIL.Motif.Contract.Projects.ProjectLocator Register(string project)
    {
        var locator = new SIL.Motif.Contract.Projects.ProjectLocator(
            Path.GetFullPath(project), Path.GetFileNameWithoutExtension(project));
        SIL.Motif.Worker.Store.KnownProjectRecorder.EnsureKnown(_workerRoot, locator);
        return locator;
    }

    private async Task<string> Read(string project) => await ReadWithLane(null, project);

    private async Task<string> ReadWithLane(string? lane, string project)
    {
        Register(project);
        var result = await RunWithLane(lane, "project", "tag", "--project", project, "--json");
        Assert.True(result.ExitCode == 0, ProcessFailure(result));
        return JsonDocument.Parse(result.Output).RootElement.GetProperty("tag").GetString()!;
    }

    private async Task<(int ExitCode, string Output, string Error)> Run(params string[] arguments) =>
        await RunWithLane(null, arguments);

    private async Task<(int ExitCode, string Output, string Error)> RunWithLane(string? lane, params string[] arguments)
    {
        var start = CliProcess.CreateStartInfo(_workerRoot, null, developerCommands: true, arguments: arguments);
        if (lane is not null) start.Environment[MotifSettings.Lane] = lane;
        return await CliInProcess.RunAsync(start);
    }

    private static string ProcessFailure((int ExitCode, string Output, string Error) result) =>
        $"Exit {result.ExitCode}.{Environment.NewLine}Standard error:{Environment.NewLine}{result.Error}" +
        $"{Environment.NewLine}Standard output:{Environment.NewLine}{result.Output}";

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }
}
