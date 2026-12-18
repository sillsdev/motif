using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>The read-budget step of a whole-answer read: it fits, goes to a file, or is refused with its size and the flags that read it.</summary>
public sealed class ReadWholeTests : IDisposable
{
    private sealed record Answer(IReadOnlyList<string> Rows, OutReceipt? Out = null);

    private readonly string _root = MachineScope.UniqueScratch("motif-read-whole-");

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static CommandOutcome<Answer> Read(int rows) =>
        CommandOutcome<Answer>.Success(new(Enumerable.Range(0, rows).Select(i => new string('x', 100) + i).ToList()));

    private static CommandOutcome<Answer> Within(CommandOutcome<Answer> read, string? path = null, bool force = false) =>
        ReadWhole.Within(read, path, force, null, TestActors.Person, answer => answer.Rows.Count, (answer, receipt) => answer with { Rows = [], Out = receipt },
            "x.over-budget", "answer", "Write it with --out.");

    [Fact]
    public void AnAnswerThatFitsIsReturnedAsItIs()
    {
        Assert.Equal(5, Within(Read(5)).Value!.Rows.Count);
    }

    [Fact]
    public void AnAnswerOverTheBudgetIsRefusedWithItsSizeAndTheHintAndFitsInAFile()
    {
        var refused = Within(Read(200));
        Assert.Equal("x.over-budget", refused.Refusal!.Code);
        Assert.Equal("200", refused.Refusal.Facts!["rows"]);
        Assert.True(int.Parse(refused.Refusal.Facts["bytes"]) > int.Parse(refused.Refusal.Facts["budgetBytes"]));
        Assert.Contains("--out", refused.Refusal.Message, StringComparison.Ordinal);

        var file = Path.Combine(_root, "answer.json");
        var written = Within(Read(200), file).Value!;
        Assert.Equal((0, 200), (written.Rows.Count, written.Out!.Rows));
        Assert.True(File.Exists(file));
        Assert.False(Within(Read(200), file).Succeeded);
        Assert.True(Within(Read(200), file, force: true).Succeeded);
    }

    [Fact]
    public void ARefusalOfTheReadPassesThrough()
    {
        var refusal = new Refusal("x.other", FailureReason.NotFound, "no");
        Assert.Equal("x.other", Within(CommandOutcome<Answer>.Refused(refusal)).Refusal!.Code);
    }
}
