using SIL.Motif.Host;
using System.Text.Json;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class ProjectCopyArgvTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-project-copy-cli-");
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
    public async Task PublishOfAProjectWithoutIssuesSaysSoAndItsCopyChecksClean()
    {
        var to = Path.Combine(_root, "public", "copy.fwdata");

        var published = await Run("project", "publish", "--project", Project, "--to", to);

        Assert.True(published.ExitCode == 0, published.Error);
        Assert.Contains("0 issues left out, 0 kept.", published.Output, StringComparison.Ordinal);
        Assert.Contains("Names in notes and texts were not looked for", published.Output, StringComparison.Ordinal);
        var checkedCopy = await Run("project", "publish-check", "--project", to);
        Assert.True(checkedCopy.ExitCode == 0, checkedCopy.Error);
        Assert.Contains("holds 0 issues", checkedCopy.Output, StringComparison.Ordinal);
        Assert.Contains("Names in notes and texts were not looked for", checkedCopy.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublishAndCheckAcceptRepeatablePrivateWordOption()
    {
        var to = Path.Combine(_root, "public-clean", "copy.fwdata");
        var published = await Run("project", "publish", "--project", Project, "--to", to,
            "--private-word", "zznonexistentone", "--private-word", "zznonexistenttwo", "--json");
        Assert.True(published.ExitCode == 0, published.Error);
        using (var doc = JsonDocument.Parse(published.Output))
        {
            Assert.True(!doc.RootElement.TryGetProperty("privateWordsNote", out var note) || note.ValueKind == JsonValueKind.Null);
        }

        var checkedClean = await Run("project", "publish-check", "--project", to,
            "--private-word", "zznonexistentone", "--private-word", "zznonexistenttwo", "--json");
        Assert.True(checkedClean.ExitCode == 0, checkedClean.Error);
        using (var doc = JsonDocument.Parse(checkedClean.Output))
        {
            Assert.True(!doc.RootElement.TryGetProperty("privateWordsNote", out var note) || note.ValueKind == JsonValueKind.Null);
        }

        var blocked = Path.Combine(_root, "public-blocked", "zzblockedname.fwdata");
        var refusedPublish = await Run("project", "publish", "--project", Project, "--to", blocked,
            "--private-word", "zzblockedname", "--private-word", "zzother", "--json");
        Assert.NotEqual(0, refusedPublish.ExitCode);
        Assert.Contains("project.publish-unsafe", refusedPublish.Error, StringComparison.Ordinal);
        Assert.Contains("holds a private word in 1 place", refusedPublish.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("zzblockedname", refusedPublish.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.GetDirectoryName(blocked)));

        var namedCopy = Path.Combine(_root, "public-named", "zzblockedname.fwdata");
        var publishedNamed = await Run("project", "publish", "--project", Project, "--to", namedCopy);
        Assert.True(publishedNamed.ExitCode == 0, publishedNamed.Error);
        var refusedCheck = await Run("project", "publish-check", "--project", namedCopy,
            "--private-word", "zzblockedname", "--private-word", "zzother", "--json");
        Assert.NotEqual(0, refusedCheck.ExitCode);
        Assert.DoesNotContain("zzblockedname", refusedCheck.Error, StringComparison.OrdinalIgnoreCase);
        using (var doc = JsonDocument.Parse(refusedCheck.Error))
        {
            Assert.Equal("project.publish-unsafe", doc.RootElement.GetProperty("code").GetString());
            var message = doc.RootElement.GetProperty("message").GetString()!;
            Assert.Contains("holds a private word in 1 place", message, StringComparison.Ordinal);
        }

        var blankPrivateWord = await Run("project", "publish-check", "--project", to, "--private-word", "   ", "--json");
        Assert.NotEqual(0, blankPrivateWord.ExitCode);
        Assert.Contains("project.invalid", blankPrivateWord.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CopyWithoutADestinationShowsItsUsage()
    {
        var result = await Run("project", "copy", "--project", Project);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("project copy --project <fwdata> --to <new-fwdata>", result.Error + result.Output, StringComparison.Ordinal);
    }

    private async Task<(int ExitCode, string Output, string Error)> Run(params string[] arguments) =>
        await CliInProcess.RunAsync(CliProcess.CreateStartInfo(WorkerRoot, null, developerCommands: false, arguments));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
