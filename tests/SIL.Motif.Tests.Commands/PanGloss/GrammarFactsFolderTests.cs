using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.PanGloss;

/// <summary>Grammar facts read straight from a project file: no export, and a facts file in memory while it fits.</summary>
public sealed class GrammarFactsFolderTests : IDisposable
{
    private const string Context =
        "{\"schema\":\"pangloss.facts-context\",\"schemaVersion\":1,\"baselineToken\":{\"token\":\"test\"}," +
        "\"inputKind\":\"baseline\",\"dryRunDigest\":null}";

    private readonly string _root = MachineScope.UniqueScratch("motif-facts-");
    private readonly string _project;

    public GrammarFactsFolderTests()
    {
        Directory.CreateDirectory(_root);
        _project = Path.Combine(_root, "candidate.fwdata");
        File.WriteAllText(_project, "the fake parser never reads this.");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task FactsNeedNoExportAndStayInMemory()
    {
        var memory = Path.Combine(_root, "memory");
        using var ram = RamScratch.Use(memory);
        var parser = FakeParser.CopyRecordingInvocations(_root);

        var completed = await RunAsync(parser);

        var facts = completed.Facts!;
        Assert.StartsWith(memory, facts.Path, StringComparison.Ordinal);
        Assert.True(File.Exists(facts.Path));
        completed.FactsArtifactLease!.Dispose();
        Assert.False(File.Exists(facts.Path));
        Assert.False(Directory.Exists(memory));
    }

    [Fact]
    public async Task FactsGoToDiskWhenMemoryHasNoRoom()
    {
        var memory = Path.Combine(_root, "memory");
        using var ram = RamScratch.Use(memory, capBytes: 1);

        var completed = await RunAsync(FakeParser.CopyRecordingInvocations(_root));

        using var lease = completed.FactsArtifactLease;
        Assert.False(completed.Facts!.Path.StartsWith(memory, StringComparison.Ordinal));
        Assert.True(File.Exists(completed.Facts.Path));
        Assert.False(Directory.Exists(memory));
    }

    [Fact]
    public async Task FactsThatFillMemoryAreWrittenAgainOnDisk()
    {
        var memory = Path.Combine(_root, "memory");
        using var ram = RamScratch.Use(memory);
        var parser = FakeParser.CopyRecordingInvocations(_root);
        FakeParser.BehaveBesideExecutable(parser, new { subcommands = new { facts = new { mode = "fullOnce" } } });

        var completed = await RunAsync(parser);

        using var lease = completed.FactsArtifactLease;
        Assert.StartsWith(memory, File.ReadAllText(Path.Combine(_root, "_fake-pangloss-filled")), StringComparison.Ordinal);
        Assert.False(completed.Facts!.Path.StartsWith(memory, StringComparison.Ordinal));
        Assert.True(File.Exists(completed.Facts.Path));
        Assert.False(Directory.Exists(memory));
    }

    private async Task<PanGlossOutcome.Completed> RunAsync(string parser)
    {
        using var invoker = new PanGlossInvoker(parser);
        var outcome = await invoker.RunAsync(new PanGlossRequest.GrammarHealth(_project, "candidate",
            StoredAnalysisComparison.Off) { FactsContextJson = Context, FactsLight = true },
            "test:facts-folder", CancellationToken.None);
        Assert.True(outcome is PanGlossOutcome.Completed, outcome.Message);
        return (PanGlossOutcome.Completed)outcome;
    }
}
