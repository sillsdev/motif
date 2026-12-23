using SIL.Motif.Host;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Collection(LcmCacheParallelCollections.Group3)]
public sealed class ProgressArgvTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = MachineScope.Scratch("motif-progress-argv", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingAndOlderStoresRemainUnchanged(bool older)
    {
        Directory.CreateDirectory(_root);
        var path = pristine.CopyProjectFile();
        var store = Path.ChangeExtension(path, ".motif.db");
        if (older)
        {
            using var database = ProjectMotifDatabase.Open(path);
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA user_version = {MotifSchema.CurrentSchema - 1};";
            command.ExecuteNonQuery();
        }
        string[] StoreFiles() => Directory.GetFiles(Path.GetDirectoryName(store)!, Path.GetFileName(store) + "*")
            .Where(file => !file.EndsWith("-wal", StringComparison.Ordinal) && !file.EndsWith("-shm", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToArray();
        var files = StoreFiles().ToDictionary(file => file, File.ReadAllBytes);
        var project = File.ReadAllBytes(path);
        var start = CliProcess.CreateStartInfo(_root, null, false, "progress", "--project", path, "--json");
        var result = await CliInProcess.RunAsync(start);
        Assert.Equal(older ? RefusalCodes.StoreOtherVersion : RefusalCodes.ProgressIndexNotReady,
            ProjectionJson.Deserialize<FailureEnvelope>(result.Error)!.Code);
        Assert.Equal(files.Keys.Order(StringComparer.Ordinal), StoreFiles());
        foreach (var (file, bytes) in files) Assert.Equal(bytes, File.ReadAllBytes(file));
        Assert.Equal(project, File.ReadAllBytes(path));
        Assert.Equal(older, File.Exists(store));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReadOfAnOlderStoreSaysToOpenItAndLeavesItOlder(bool hasLockFile)
    {
        Directory.CreateDirectory(_root);
        var path = pristine.CopyProjectFile();
        var store = Path.ChangeExtension(path, ".motif.db");
        using (var database = ProjectMotifDatabase.Open(path))
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"PRAGMA user_version = {MotifSchema.CurrentSchema - 1};";
            command.ExecuteNonQuery();
        }
        if (!hasLockFile) File.Delete(store + ".use.lock");

        var result = await CliInProcess.RunAsync(
            CliProcess.CreateStartInfo(_root, null, false, "progress", "--project", path));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("needs an upgrade", result.Error);
        Assert.Contains("motif open", result.Error);
        Assert.Equal(MotifSchema.CurrentSchema - 1, MotifDatabase.ReadStoreFileFacts(store).SchemaVersion);
    }

    [Fact]
    public async Task SourceScopeReportsMissingIndexWithoutCreatingStore()
    {
        Directory.CreateDirectory(_root);
        var path = pristine.CopyProjectFile();
        var start = CliProcess.CreateStartInfo(_root, null, false, "progress", "--project", path, "--source", "WEB", "--json");
        var result = await CliInProcess.RunAsync(start);
        Assert.Equal(RefusalCodes.SourceIndexMissing, ProjectionJson.Deserialize<FailureEnvelope>(result.Error)!.Code);
        Assert.False(File.Exists(Path.ChangeExtension(path, ".motif.db")));
    }

    [Fact]
    public async Task SummaryAndPageMatchTheSharedHandlerAndUnknownOptionsFail()
    {
        Directory.CreateDirectory(_root);
        var path = pristine.CopyProjectFile();
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(path))
        {
            SeededProject.SeedText(cache, pristine.Seed);
            new FwDataProjectLoader().SavePrivate(cache);
        }
        var capture = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root);
        Assert.True(capture.Succeeded, capture.Refusal?.Message);
        foreach (var detail in new[] { "summary", "passages" })
        {
            var start = CliProcess.CreateStartInfo(_root, null, false,
                "progress", "--project", path, "--detail", detail, "--json");
            var cli = await CliInProcess.RunAsync(start);
            Assert.True(cli.ExitCode == 0, cli.Error + cli.Output);
            var expected = ProgressQuery.Query(new ProgressRequest(path, new ProgressScope("texts"), detail));
            Assert.True(expected.Succeeded, expected.Refusal?.Message);
            Assert.Equal(ProjectionJson.Serialize(expected.Value), ProjectionJson.Serialize(
                ProjectionJson.Deserialize<ProgressResponse>(cli.Output)));
        }
        var invalid = CliProcess.CreateStartInfo(_root, null, false,
            "progress", "--project", path, "--trial", "example", "--json");
        var rejected = await CliInProcess.RunAsync(invalid);
        Assert.NotEqual(0, rejected.ExitCode);

        var page = CliProcess.CreateStartInfo(_root, null, false,
            "progress", "--project", path, "--detail", "passages");
        var rendered = await CliInProcess.RunAsync(page);
        Assert.True(rendered.ExitCode == 0, rendered.Error + rendered.Output);
        Assert.Contains("tokens ", rendered.Output);
        Assert.Contains("; types ", rendered.Output);

        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));
        var stale = CliProcess.CreateStartInfo(_root, null, false, "progress", "--project", path);
        var text = await CliInProcess.RunAsync(stale);
        Assert.True(text.ExitCode == 0, text.Error + text.Output);
        Assert.Contains("Judgements may be stale", text.Output);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
