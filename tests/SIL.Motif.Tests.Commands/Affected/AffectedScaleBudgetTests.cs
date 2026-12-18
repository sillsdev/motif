using System.Globalization;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Host;
using SIL.Motif.Tests.Commands.Review;
using Xunit;
using Xunit.Abstractions;
using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests.Commands.Affected;

/// <summary>A large Affected Set is written to a file inside a small hard limit that holding all its text at once would exceed.</summary>
[Collection(BudgetedWorkCollection.Name)]
public sealed class AffectedScaleBudgetTests(ITestOutputHelper output)
{
    private const int Words = 20_000;
    private const int Marks = 100;
    private const long Headroom = 80L << 20;

    [Fact]
    public void AnAffectedSetOfTensOfThousandsOfWordsIsWrittenRowByRowWithinTheBudget()
    {
        var names = Enumerable.Range(0, Marks).Select(index => "op-" + index.ToString("D3", CultureInfo.InvariantCulture) + "/00000000-0000-0000-0000-000000000000").ToArray();
        var rows = Enumerable.Range(0, Words)
            .Select(index => AffectedSubject.Row(new AffectedRow("w" + index.ToString("D6", CultureInfo.InvariantCulture), ["texts"], names, null))).ToList();
        var plan = SubjectEngine.Plan(ReadSubjects.Affected, new SubjectQuery("affected", Select: "form,objects", Limit: 10));
        Assert.True(plan.Succeeded);
        var result = SubjectEngine.Run(plan.Value!, rows);
        Assert.True(result.Succeeded);
        var path = MachineScope.UniqueScratch("affected-scale-", ".tsv");
        var start = GC.GetTotalMemory(true);
        try
        {
            using var peak = new HeapPeak();
            using var budget = new BudgetedWork(Headroom);
            var outcome = SubjectRunner.WriteOut(plan.Value!, result.Value!, new SubjectOut(path, "tsv", true), TestActors.Person, new JsonObject());
            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            Assert.Equal(Words + 1, File.ReadLines(path).Count());
            output.WriteLine($"peak above start: {(peak.Peak - start) >> 20} MB; file {new FileInfo(path).Length >> 20} MB");
        }
        finally { File.Delete(path); }
    }
}
