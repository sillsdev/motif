using System.Diagnostics;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Platform;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>The refusals of <c>check</c>, a failed parser among them.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class CheckCommandTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Version = "0.1.0";
    private readonly string _root = MachineScope.Scratch("SIL.Motif.CheckTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void AParserThatFailsLeavesNothingBehind()
    {
        var path = pristine.CopyProjectFile();
        Assert.True(ProposalCommands.New(new(path, Version, "check-failing", "Nothing"), TestActors.Person).Succeeded);
        var project = Snapshot(Path.GetDirectoryName(path)!);
        var memory = Path.Combine(_root, "memory");
        using var ram = RamScratch.Use(memory);
        var invoker = new FakeInvoker { Respond = _ => new PanGlossOutcome.Refused(1, "broken", "", "it broke") };

        var outcome = CheckCommand.Run(new CheckRequest(path, "check-failing", ["sag"]), "pangloss",
            CancellationToken.None, invoker);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.CheckParserRefused, outcome.Refusal!.Code);
        Assert.NotEmpty(invoker.Requests);
        Assert.Equal(project, Snapshot(Path.GetDirectoryName(path)!));
        Assert.Empty(Left(memory));
    }

    [Fact]
    public void AProjectSavedAfterItsBaselineIsRefusedAsADryRunRefusesIt()
    {
        var path = pristine.CopyProjectFile();
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root).Succeeded);
        Assert.True(ProposalCommands.New(new(path, Version, "stale", "Nothing"), TestActors.Person).Succeeded);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        var invoker = new FakeInvoker();

        var outcome = CheckCommand.Run(new CheckRequest(path, "stale", ["sag"]), "pangloss", CancellationToken.None,
            invoker);

        Assert.Equal(RefusalCodes.ChangeRefreshRequired, outcome.Refusal!.Code);
        Assert.Empty(invoker.Requests);
    }

    [Fact]
    public void AHalfSavedProjectIsRefusedRatherThanParsed()
    {
        var path = pristine.CopyProjectFile();
        Assert.True(ProposalCommands.New(new(path, Version, "half", "Nothing"), TestActors.Person).Succeeded);
        var whole = File.ReadAllBytes(path);
        File.WriteAllBytes(path, whole[..(whole.Length / 2)]);
        var invoker = new FakeInvoker();

        var outcome = CheckCommand.Run(new CheckRequest(path, "half", ["sag"]), "pangloss", CancellationToken.None,
            invoker);

        Assert.Equal(RefusalCodes.ProjectSaving, outcome.Refusal!.Code);
        Assert.Empty(invoker.Requests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(CheckCommand.MaxWords + 1)]
    public void CheckRefusesNoWordsAndTooMany(int count)
    {
        var words = Enumerable.Range(0, count).Select(i => "w" + i).ToArray();

        var outcome = CheckCommand.Run(new CheckRequest("unused.fwdata", "draft", words));

        Assert.Equal(RefusalCodes.CheckWordsInvalid, outcome.Refusal!.Code);
    }

    [Fact]
    public void EveryRowIsAnsweredPastTheCountTheTextShows()
    {
        var words = Enumerable.Range(0, 150).Select(i => "w" + i).ToArray();
        var before = words.ToDictionary(word => word, _ => new CheckCommand.Answer([], null, null));
        var after = words.ToDictionary(word => word,
            _ => new CheckCommand.Answer([new("k1", "a:one"), new("k2", "a:two")], null, null));
        var response = CheckCommand.Compare(words, [], LowercasePass.None, before, after);

        Assert.Equal(150, response.Gained.Rows.Count);
        Assert.Equal(150, response.Doubled.Rows.Count);
    }

    // Every file of the project folder and its length and time; SQLite's own index files come and go with any read.
    internal static IReadOnlyList<string> Snapshot(string folder) => Directory
        .EnumerateFiles(folder, "*", SearchOption.AllDirectories)
        .Where(file => !file.EndsWith("-shm", StringComparison.Ordinal) && !file.EndsWith("-wal", StringComparison.Ordinal))
        .Select(file => new FileInfo(file))
        .Select(file => $"{Path.GetRelativePath(folder, file.FullName)} {file.Length} {file.LastWriteTimeUtc.Ticks}")
        .Order(StringComparer.Ordinal).ToArray();

    internal static IReadOnlyList<string> Left(string folder) => Directory.Exists(folder)
        ? Directory.GetFileSystemEntries(folder) : [];
}
