using System.Text.Json;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Collection(LcmCacheParallelCollections.Group0)]
public sealed class ProjectCopyArgvTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-project-copy-cli-" + Guid.NewGuid().ToString("N"));
    private string Project => NewLangProjFixture.FwDataPath(_root);
    private string WorkerRoot => Path.Combine(_root, "worker");

    public ProjectCopyArgvTests()
    {
        Directory.CreateDirectory(WorkerRoot);
        using var cache = NewLangProjFixture.CreateCache(_root);
        new FwDataProjectLoader().SavePrivate(cache);
    }

    [Fact]
    public async Task CopyWritesAWorkingCopyAndNamesItsBaseline()
    {
        var to = Path.Combine(_root, "scratch", "copy.fwdata");

        var copied = await Run("project", "copy", "--project", Project, "--to", to, "--json");

        Assert.True(copied.ExitCode == 0, copied.Error);
        using var response = JsonDocument.Parse(copied.Output);
        Assert.Equal(Path.GetFullPath(to), response.RootElement.GetProperty("fwDataPath").GetString());
        Assert.True(File.Exists(Path.Combine(_root, "scratch", "copy.motif.db")));
        var jsonTag = response.RootElement.GetProperty("tag").GetString();
        Assert.False(string.IsNullOrEmpty(jsonTag));
        var text = await Run("project", "copy", "--project", Project, "--to", Path.Combine(_root, "scratch2", "copy.fwdata"));
        Assert.True(text.ExitCode == 0, text.Error);
        Assert.Contains("Tag: ", text.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Tag: " + jsonTag + Environment.NewLine, text.Output, StringComparison.Ordinal);
        var again = await Run("project", "copy", "--project", Project, "--to", to, "--json");
        Assert.NotEqual(0, again.ExitCode);
        Assert.Contains("project.copy-destination-exists", again.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CopyWithoutADestinationShowsItsUsage()
    {
        var result = await Run("project", "copy", "--project", Project);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("project copy --project <fwdata> --to <new-fwdata>", result.Error + result.Output, StringComparison.Ordinal);
    }

    private async Task<(int ExitCode, string Output, string Error)> Run(params string[] arguments) =>
        await CliProcess.RunAsync(CliProcess.CreateStartInfo(WorkerRoot, null, developerCommands: false, arguments));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
