using SIL.Motif.Host;
using System.Text.Json;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Collection(LcmCacheParallelCollections.Group3)]
public sealed class ProjectInitializationArgvTests : IDisposable
{
    private const string Confirmation = "Initialize this project to work with Motif Proposals, setting its parser to HermitCrab if it names none?";
    private readonly string _root = MachineScope.UniqueScratch("motif-project-initialization-cli-");
    private string Project => NewLangProjFixture.FwDataPath(_root);
    private string WorkerRoot => Path.Combine(_root, "worker");

    public ProjectInitializationArgvTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(WorkerRoot);
        using var cache = NewLangProjFixture.CreateCache(_root);
        new FwDataProjectLoader().SavePrivate(cache);
    }

    [Fact]
    public async Task InitializationStillRequiresConfirmationWhenAssistantToolsAreOff()
    {
        var before = File.ReadAllBytes(Project);
        var result = await Run("project", "initialize", "--project", Project,
            "--json");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("initialization.confirmation-required", result.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(Project));
    }

    [Fact]
    public async Task InitializationRequiresTheExactConfirmationAndReturnsItsTypedResult()
    {
        var before = File.ReadAllBytes(Project);
        var missingConfirmation = await Run("project", "initialize", "--project", Project, "--json");

        Assert.NotEqual(0, missingConfirmation.ExitCode);
        using (var refusal = JsonDocument.Parse(missingConfirmation.Error))
        {
            Assert.Equal("initialization.confirmation-required",
                refusal.RootElement.GetProperty("code").GetString());
        }
        Assert.Equal(before, File.ReadAllBytes(Project));

        var initialized = await Run("project", "initialize", "--project", Project,
            "--confirm", Confirmation, "--json");

        Assert.Equal(0, initialized.ExitCode);
        using var response = JsonDocument.Parse(initialized.Output);
        Assert.Equal("initialized", response.RootElement.GetProperty("status").GetString());
        Assert.Equal("MotifJudgmentData, MotifJudgmentId, MotifIssueNumber, MotifIssueStatus, MotifIssueParent, MotifIssuePos, MotifIssueData", response.RootElement.GetProperty("fieldName").GetString());
        Assert.NotEqual(before, File.ReadAllBytes(Project));
    }

    [Fact]
    public async Task InitializationHelpNamesTheConfirmation()
    {
        var result = await Run("help", "project initialize", "--full");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(Confirmation, result.Output, StringComparison.Ordinal);
        Assert.Contains("available in the CLI", result.Output, StringComparison.Ordinal);
    }

    private async Task<(int ExitCode, string Output, string Error)> Run(params string[] arguments) =>
        await CliInProcess.RunAsync(CliProcess.CreateStartInfo(
            WorkerRoot, null, developerCommands: false, arguments));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
