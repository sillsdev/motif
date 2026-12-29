using System.Diagnostics;
using System.Globalization;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.PanGloss;

/// <summary>
/// <see cref="PanGlossTracer"/> over a real process boundary — the fake executable, not a stub — proving the
/// argv PanGlossRequest.Trace builds, and that a hang or a cancellation during a real trace still comes back
/// as a typed outcome through the same single invocation path every other request uses.
/// </summary>
public sealed class PanGlossTraceInvocationTests : IDisposable
{
    private readonly string _root =
        MachineScope.UniqueScratch("motif-trace-invoker-");

    public PanGlossTraceInvocationTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
    }

    private const string GoldenTraceJson =
        "{\"type\":\"WordAnalysis\",\"inputShape\":\"sagd\",\"children\":[" +
        "{\"type\":\"LexicalLookup\",\"source\":\"S\",\"inputShape\":\"sagd\",\"children\":[]}]}";

    [Fact]
    public async Task Trace_ArgvAsksForTheDetailedJson_AndCompletedCarriesTheTreeSummaryAndDetails()
    {
        var grammar = Project("trace");
        FakeParser.Behave(_root, new { traceSignature = "32+PAST|sag+?d", traceJson = GoldenTraceJson });
        using var invoker = Invoker();
        var tracer = new PanGlossTracer(invoker);

        var outcome = await tracer.TraceAsync(grammar, "sagd", CancellationToken.None);

        var completed = Assert.IsType<PanGlossTraceOutcome.Completed>(outcome);
        Assert.Equal("32+PAST|sag+?d", completed.Summary.Signature);
        Assert.Equal(2, completed.Summary.StepCount);
        Assert.NotNull(completed.Tree);
        Assert.NotNull(completed.Details);
        Assert.Equal(
            ["parse", grammar, "sagd", "--trace", "--json", "--trace-details", "--morph-occurrences"], Argv(grammar));
    }

    [Fact]
    public async Task ANonLatinWordSurvivesTheRoundTrip_BecauseTheParsersUtf8StdoutIsDecodedAsUtf8()
    {
        const string ethiopic = "ሌባው";
        var grammar = Project("trace-ethiopic");
        FakeParser.Behave(_root, new { traceJson = GoldenTraceJson });
        using var invoker = Invoker();
        var tracer = new PanGlossTracer(invoker);

        var outcome = await tracer.TraceAsync(grammar, ethiopic, CancellationToken.None);

        var completed = Assert.IsType<PanGlossTraceOutcome.Completed>(outcome);
        Assert.Equal(ethiopic, completed.Document!.Word);
        Assert.Equal(ethiopic + "-sig", completed.Summary.Signature);
    }

    [Fact]
    public async Task ATraceTheParserCappedIsIncomplete_KeepingTheTreeAndSayingWhy()
    {
        var grammar = Project("trace-capped");
        FakeParser.Behave(_root, new { traceSignature = "-", traceJson = GoldenTraceJson, traceCapped = true });
        using var invoker = Invoker();
        var tracer = new PanGlossTracer(invoker);

        var outcome = await tracer.TraceAsync(grammar, "sagd", CancellationToken.None);

        var incomplete = Assert.IsType<PanGlossTraceOutcome.Incomplete>(outcome);
        Assert.NotNull(incomplete.Tree);
        Assert.False(incomplete.Summary!.Completed);
        Assert.True(incomplete.Details!.Capped);
        Assert.Contains("stopped at a work or memory limit", incomplete.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADeclinedWordMapsToDeclined_WithTheParsersOwnStandardError()
    {
        var grammar = Project("trace-decline");
        FakeParser.Behave(_root, new { mode = "fail", exitCode = 1, standardError = "read golden.xml: not found" });
        using var invoker = Invoker();
        var tracer = new PanGlossTracer(invoker);

        var outcome = await tracer.TraceAsync(grammar, "sagd", CancellationToken.None);

        var declined = Assert.IsType<PanGlossTraceOutcome.Declined>(outcome);
        Assert.Contains("read golden.xml: not found", declined.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheWallClockCapStopsAHungTrace_AndReportsIncomplete()
    {
        var grammar = Project("trace-hang");
        var heartbeat = Path.Combine(_root, "heartbeat.txt");
        var processIdPath = Path.Combine(_root, "parser.pid");
        FakeParser.Behave(_root, new { heartbeatPath = heartbeat, processIdPath });
        using var invoker = Invoker();
        var tracer = new PanGlossTracer(invoker);

        var outcome = await tracer.TraceAsync(
            grammar, "sagd", CancellationToken.None, timeout: TimeSpan.FromSeconds(3));

        var incomplete = Assert.IsType<PanGlossTraceOutcome.Incomplete>(outcome);
        Assert.Null(incomplete.Tree);
        Assert.Contains("did not finish", incomplete.Reason, StringComparison.Ordinal);
        await AssertStoppedTicking(heartbeat, processIdPath);
    }

    [Fact]
    public async Task CancellationStopsTheTrace_AndReportsCancelled()
    {
        var grammar = Project("trace-cancel");
        var heartbeat = Path.Combine(_root, "heartbeat.txt");
        var processIdPath = Path.Combine(_root, "parser.pid");
        FakeParser.Behave(_root, new { heartbeatPath = heartbeat, processIdPath });
        using var invoker = Invoker();
        var tracer = new PanGlossTracer(invoker);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var run = tracer.TraceAsync(grammar, "sagd", cts.Token);
        await Wait.ForAsync(() => (File.Exists(heartbeat) && File.Exists(processIdPath)) || run.IsCompleted,
            TimeSpan.FromSeconds(10));
        await cts.CancelAsync();
        var outcome = await run;

        Assert.IsType<PanGlossTraceOutcome.Cancelled>(outcome);
        await AssertStoppedTicking(heartbeat, processIdPath);
    }

    private PanGlossInvoker Invoker() => new(FakeParser.ExecutablePath, NewQueue());

    private static MachinePanGlossQueue NewQueue() => new(new[]
    {
        "Local\\MotifTraceInvokerTests-" + Guid.NewGuid().ToString("N") + "-0",
        "Local\\MotifTraceInvokerTests-" + Guid.NewGuid().ToString("N") + "-1",
    });

    private string Project(string name)
    {
        var path = Path.Combine(_root, name + ".fwdata");
        File.WriteAllText(path, "the fake parser never reads this.");
        return path;
    }

    private static string[] Argv(string besidePath) =>
        System.Text.Json.JsonSerializer.Deserialize<string[]>(
            File.ReadAllText(Path.Combine(Path.GetDirectoryName(besidePath)!, "_pangloss-argv.json")))!;

    private static async Task AssertStoppedTicking(string heartbeat, string processIdPath)
    {
        Assert.True(File.Exists(heartbeat) && File.Exists(processIdPath), "The fake parser never started ticking.");
        var processId = int.Parse(File.ReadAllText(processIdPath), CultureInfo.InvariantCulture);
        try
        {
            using var parser = Process.GetProcessById(processId);
            await Wait.Bound(parser.WaitForExitAsync(), "the fake parser process exited");
            Assert.True(parser.HasExited);
        }
        catch (ArgumentException) { }
    }
}
