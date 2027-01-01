using SIL.Motif.Commands.Queries;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Commands;

/// <summary>The memory budget: its ledger, the refusal text and the corpus-sized readings staying inside it.</summary>
[Collection(SIL.Motif.Tests.Commands.Review.BudgetedWorkCollection.Name)]
public sealed class MemoryBudgetTests(ITestOutputHelper output)
{
    [Fact]
    public void TheFirstOpenOfAProjectRaisesTheBudgetAndASecondOpenDoesNot()
    {
        var ledger = new MemoryBudgetLedger(MemoryBudgetLedger.DefaultBudgetBytes);
        Assert.True(ledger.IsFirstOpen("tam"));
        Assert.Equal(MemoryBudgetLedger.DefaultBudgetBytes + 300, ledger.RecordOpen("tam", 300));
        Assert.False(ledger.IsFirstOpen("tam"));
        Assert.Equal(MemoryBudgetLedger.DefaultBudgetBytes + 300, ledger.RecordOpen("tam", 900));
        Assert.Equal(MemoryBudgetLedger.DefaultBudgetBytes + 350, ledger.RecordOpen("swh", 50));
    }

    [Theory]
    [InlineData("2G", 2L << 30)]
    [InlineData("512MiB", 512L << 20)]
    [InlineData("33554432", 32L << 20)]
    [InlineData(" 4g ", 4L << 30)]
    public void TheBudgetSettingReadsSizes(string text, long bytes) => Assert.Equal(bytes, MemoryBudgetLedger.ParseBudget(text));

    [Theory]
    [InlineData("lots")]
    [InlineData("-1G")]
    [InlineData("0")]
    [InlineData("16M")]
    public void ABadBudgetSettingNamesTheVariable(string text) =>
        Assert.Contains("MOTIF_MEMORY_BUDGET", Assert.Throws<ArgumentException>(() => MemoryBudgetLedger.ParseBudget(text)).Message);

    [Fact]
    public void GoingOverRefusesNamingTheCommandTheOperationAndUseAgainstBudget()
    {
        var ledger = new MemoryBudgetLedger(1L << 30);
        var text = ledger.Refusal("motif query affected", "reading the parse of 50000 word types", 1200L << 20);
        Assert.Contains("'motif query affected'", text);
        Assert.Contains("reading the parse of 50000 word types", text);
        Assert.Contains("1200 MB of managed memory in use against a budget of 1024 MB", text);
        Assert.Contains("such as 2G", text);
    }

    [Theory]
    [InlineData(2L << 30, "4G")]
    [InlineData(3L << 30, "6G")]
    [InlineData(4L << 30, "8G")]
    public void GoingOverAtOrAboveTwoGigabytesSuggestsALargerBudget(long limitBytes, string expectedSuggestion)
    {
        var ledger = new MemoryBudgetLedger(limitBytes);
        var text = ledger.Refusal("motif proposals", "listing Proposals", limitBytes);
        Assert.DoesNotContain("such as 2G", text, StringComparison.Ordinal);
        Assert.Contains(expectedSuggestion, text, StringComparison.Ordinal);
    }

    [Fact]
    public void ARefusalNamesTheFlowThatIsRunning()
    {
        using var command = MemoryBudget.Command("tool corpus_forms");
        using var operation = MemoryBudget.Doing("reading the Trial review");
        var text = MemoryBudget.Refusal(new OutOfMemoryException());
        Assert.Contains("'tool corpus_forms'", text);
        Assert.Contains("reading the Trial review", text);
    }

    private static (MemoryBudgetLedger Ledger, List<long> Applied, List<string> Warnings, IDisposable Scope) Configure(Func<long, bool>? applier = null,
        Func<long>? measure = null)
    {
        var ledger = new MemoryBudgetLedger(1L << 30);
        var applied = new List<long>();
        var warnings = new List<string>();
        var scope = MemoryBudget.ConfigureForTest(ledger, bytes => { lock (applied) applied.Add(bytes); return applier?.Invoke(bytes) ?? true; }, warnings.Add, measure);
        return (ledger, applied, warnings, scope);
    }

    [Fact]
    public void TwoFirstOpensRunOneAtATimeSoNeitherLowersTheLimitUnderTheOther()
    {
        var (ledger, applied, _, scope) = Configure();
        using var _scope = scope;
        using var insideA = new ManualResetEventSlim();
        using var releaseA = new ManualResetEventSlim();
        var bRan = false;
        var a = new Thread(() => MemoryBudget.Open("/projects/a/tam.fwdata", () => { insideA.Set(); releaseA.Wait(); return 1; }));
        a.Start();
        insideA.Wait();
        var b = new Thread(() => MemoryBudget.Open("/projects/b/swh.fwdata", () => { bRan = true; return 2; }));
        b.Start();
        Wait.Until(() => b.ThreadState.HasFlag(ThreadState.WaitSleepJoin), "the second first open waits for the first");
        Assert.False(bRan);
        Assert.Single(applied);
        releaseA.Set();
        a.Join();
        b.Join();
        Assert.True(bRan);
        Assert.Equal(4, applied.Count);
        Assert.True(applied[0] > applied[1] && applied[2] > applied[3], "each open is raised then lowered before the next begins");
        Assert.True(applied[2] > applied[1], "the second open starts from the limit the first left, not from one raised mid-load");
    }

    [Fact]
    public void AFirstOpenThatThrowsLeavesTheProjectUncountedAndTheLimitLowered()
    {
        var (ledger, applied, _, scope) = Configure();
        using var _scope = scope;
        Assert.Throws<InvalidOperationException>(() => MemoryBudget.Open<int>("/projects/refused.fwdata", () => throw new InvalidOperationException("no")));
        Assert.Equal(ledger.BaseBytes, applied[^1]);
        Assert.True(ledger.IsFirstOpen(MemoryBudget.Key("/projects/refused.fwdata")));
    }

    [Fact]
    public void ALimitThatCannotBeLoweredIsReportedOnceAndTriedAgainAtTheNextCommand()
    {
        var refuse = true;
        var calls = 0;
        var (ledger, applied, warnings, scope) = Configure(_ => !(refuse && ++calls > 1));
        using var _scope = scope;
        MemoryBudget.Open("/projects/big.fwdata", () => 1);

        Assert.True(MemoryBudget.LowerPending);
        var warning = Assert.Single(warnings);
        Assert.Contains("could not be lowered", warning, StringComparison.Ordinal);
        Assert.Contains("next command", warning, StringComparison.Ordinal);

        refuse = false;
        using (MemoryBudget.Command("job two")) { }
        Assert.False(MemoryBudget.LowerPending);
        Assert.Equal(ledger.LimitBytes, applied[^1]);
        Assert.Single(warnings);
    }

    private static string ProjectFile(DirectoryInfo folder, string name, long bytes)
    {
        var path = Path.Combine(folder.FullName, name + ".fwdata");
        using var file = File.Create(path);
        file.SetLength(bytes);
        return path;
    }

    [Fact]
    public void SmallProjectsAreNotMeasuredAndEachAddsAnAllowanceForItsFileSize()
    {
        var measured = 0;
        var (ledger, _, _, scope) = Configure(measure: () => ++measured);
        using var _scope = scope;
        var folder = Directory.CreateTempSubdirectory("budget-small");

        MemoryBudget.Open(ProjectFile(folder, "first", 1 << 20), () => 1);
        var first = ledger.LimitBytes - ledger.BaseBytes;
        for (var i = 0; i < 5; i++) MemoryBudget.Open(ProjectFile(folder, "later" + i, 1 << 20), () => 1);

        Assert.Equal(0, measured);
        Assert.Equal((4L << 20) + 4 * (1L << 20) + (32L << 20), first);
        Assert.Equal(first + 5 * (8L << 20), ledger.LimitBytes - ledger.BaseBytes);
    }

    [Fact]
    public void ALargeProjectOpenedAfterSmallOnesAddsExactlyTheHeapItAdded()
    {
        var heap = new Queue<long>([1000, 1700]);
        var (ledger, _, _, scope) = Configure(measure: heap.Dequeue);
        using var _scope = scope;
        var folder = Directory.CreateTempSubdirectory("budget-large");
        MemoryBudget.Open(ProjectFile(folder, "small", 100), () => 1);
        var afterSmall = ledger.LimitBytes;

        MemoryBudget.Open(ProjectFile(folder, "large", MemoryBudgetLedger.SmallProjectBytes), () => 1);

        Assert.Empty(heap);
        Assert.Equal(afterSmall + 700, ledger.LimitBytes);
    }

    [Fact]
    public void AProjectFileThatCannotBeReadIsMeasured()
    {
        var heap = new Queue<long>([1000, 1300]);
        var (ledger, _, _, scope) = Configure(measure: heap.Dequeue);
        using var _scope = scope;

        var folder = Directory.CreateTempSubdirectory("budget-gone");
        MemoryBudget.Open(Path.Combine(folder.FullName, "gone.fwdata"), () => 1);

        Assert.Empty(heap);
        Assert.Equal(ledger.BaseBytes + 300, ledger.LimitBytes);
    }

    [Fact]
    public void ALimitRefusedOnceIsCollectedForAndLoweredWithoutAWarning()
    {
        var calls = 0;
        var (ledger, applied, warnings, scope) = Configure(_ => ++calls != 2);
        using var _scope = scope;

        MemoryBudget.Open("/projects/garbage.fwdata", () => 1);

        Assert.False(MemoryBudget.LowerPending);
        Assert.Empty(warnings);
        Assert.Equal(ledger.LimitBytes, applied[^1]);
        Assert.Equal(3, applied.Count);
    }

    [Fact]
    public void TwoProjectsThatShareAFileNameAreTwoFirstOpens()
    {
        Assert.NotEqual(MemoryBudget.Key("/one/tam.fwdata"), MemoryBudget.Key("/two/tam.fwdata"));
        Assert.Equal(MemoryBudget.Key("/one/x/../tam.fwdata"), MemoryBudget.Key("/one/tam.fwdata"));
    }

    [Fact]
    public void ARefusalNamesWhatItsOwnFailureWasDoingAndANewerFailureDoesNotRewriteIt()
    {
        MemoryBudget.ObserveOutOfMemory();
        using var command = MemoryBudget.Command("tool corpus_forms");
        OutOfMemoryException first = null!, second = null!;
        using (MemoryBudget.Doing("reading the parse"))
        {
            try { throw first = new OutOfMemoryException(); } catch (OutOfMemoryException) { }
        }
        using (MemoryBudget.Doing("building the review"))
        {
            try { throw second = new OutOfMemoryException(); } catch (OutOfMemoryException) { }
        }
        Assert.Contains("while building the review", MemoryBudget.Refusal(second), StringComparison.Ordinal);
        Assert.DoesNotContain("while reading the parse", MemoryBudget.Refusal(first), StringComparison.Ordinal);
    }

    [Fact]
    public void ARefusalForgetsTheRecordItUsedAndAnotherCommandNeverSeesIt()
    {
        MemoryBudget.ObserveOutOfMemory();
        OutOfMemoryException thrown = null!;
        using (MemoryBudget.Command("job one"))
        using (MemoryBudget.Doing("reading the parse"))
        {
            try { throw thrown = new OutOfMemoryException(); } catch (OutOfMemoryException) { }
            Assert.Contains("while reading the parse", MemoryBudget.Refusal(thrown), StringComparison.Ordinal);
        }
        Assert.DoesNotContain("while reading the parse", MemoryBudget.Refusal(thrown), StringComparison.Ordinal);
        using var other = MemoryBudget.Command("job two");
        Assert.DoesNotContain("while reading the parse", MemoryBudget.Refusal(thrown), StringComparison.Ordinal);
        Assert.Contains("'job two'", MemoryBudget.Refusal(thrown), StringComparison.Ordinal);
    }

    [Fact]
    public void ATensOfThousandsWordCorpusReadsWithinTheBudgetAndKeepsAFixedMaximumOfWordsCached()
    {
        const int words = 100_000;
        var template = RecordedParse.BatchAnalyses.Split('\n').First(line => line.Contains("\"word\""));
        var recorded = System.Text.Json.Nodes.JsonNode.Parse(template)!.AsObject()["word"]!.GetValue<string>();
        var path = Path.Combine(Directory.CreateTempSubdirectory("budget-corpus").FullName, "analyses.jsonl");
        var names = Enumerable.Range(0, words).Select(number => "w" + number).ToList();
        File.WriteAllLines(path, names.Select(name => template.Replace($"\"word\":\"{recorded}\"", $"\"word\":\"{name}\"")));
        var before = GC.GetTotalMemory(true);
        using var peak = new SIL.Motif.Tests.Commands.Review.HeapPeak();
        using var budget = new SIL.Motif.Tests.Commands.Review.BudgetedWork(200L << 20);

        var index = RealizesParseIndex.FromBatch(path, names);
        var readings = new ParsedReadings(index, null);
        foreach (var name in names) readings.Get(name);

        var held = GC.GetTotalMemory(true) - before;
        Assert.Equal(words, index.Words.Count);
        Assert.True(readings.CachedWords <= 20_000, $"{readings.CachedWords} words cached");
        output.WriteLine($"peak above start: {(peak.Peak - before) >> 20} MB, held {held >> 20} MB for {words} words");
        GC.KeepAlive(readings);
    }
}
