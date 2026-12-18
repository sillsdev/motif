using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Host;
using Xunit;
using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests.Commands.Affected;

/// <summary>Pins that <c>query affected --out</c> writes rows as it goes, so a big set never needs one string of the whole file.</summary>
public sealed class AffectedOutStreamTests
{
    private const int Words = 400;
    private const int Marks = 300;

    private static (SubjectPlan Plan, SubjectResult Result) Evaluate(string select)
    {
        var names = Enumerable.Range(0, Marks).Select(index => "op-" + index.ToString("D3", CultureInfo.InvariantCulture) + "/00000000-0000-0000-0000-000000000000").ToArray();
        var rows = Enumerable.Range(0, Words)
            .Select(index => AffectedSubject.Row(new AffectedRow("w" + index.ToString("D6", CultureInfo.InvariantCulture), ["texts"], names, null))).ToList();
        var plan = SubjectEngine.Plan(ReadSubjects.Affected, new SubjectQuery("affected", Select: select, Limit: 10));
        Assert.True(plan.Succeeded);
        var result = SubjectEngine.Run(plan.Value!, rows);
        Assert.True(result.Succeeded);
        return (plan.Value!, result.Value!);
    }

    /// <summary>A writer that keeps no text but notes the longest single piece written and the total.</summary>
    private sealed class MeasuringWriter : TextWriter
    {
        public int Longest { get; private set; }
        public long Total { get; private set; }
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
        public override void Write(char value) => Note(1);
        public override void Write(string? value) => Note(value?.Length ?? 0);
        public override void Write(char[] buffer, int index, int count) => Note(count);
        private void Note(int length) { Longest = Math.Max(Longest, length); Total += length; }
    }

    [Fact]
    public void ARowAtATimeIsWrittenNeverTheWholeFileAsOneString()
    {
        var (plan, result) = Evaluate("form,objects");
        var measure = new MeasuringWriter();
        SubjectRunner.WriteRows(measure, plan, result.Rows, "tsv");
        Assert.True(measure.Total > 1_000_000, $"{measure.Total} characters written");
        Assert.True(measure.Longest < 50_000, $"one piece of {measure.Longest} characters was written");
    }

    [Fact]
    public void TheFileCarriesEveryRowAndItsDigest()
    {
        var (plan, result) = Evaluate("form,objects");
        var path = MachineScope.UniqueScratch("affected-out-", ".tsv");
        try
        {
            var outcome = SubjectRunner.WriteOut(plan, result, new SubjectOut(path, "tsv", true), TestActors.Person, new JsonObject());
            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            var receipt = outcome.Value!["out"]!;
            Assert.Equal(Words, (int)receipt["rows"]!);
            Assert.Equal(Words + 1, File.ReadLines(path).Count());
            using var read = File.OpenRead(path);
            Assert.Equal("sha256:" + Convert.ToHexString(SHA256.HashData(read)).ToLowerInvariant(), (string)receipt["sha256"]!);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void RowsKeepTheirShapeInJsonl()
    {
        var (plan, result) = Evaluate("form,source,objects,fallback");
        var path = MachineScope.UniqueScratch("affected-out-", ".jsonl");
        try
        {
            Assert.True(SubjectRunner.WriteOut(plan, result, new SubjectOut(path, "jsonl", true, 2), TestActors.Person, new JsonObject()).Succeeded);
            var lines = File.ReadAllLines(path);
            Assert.Equal(2, lines.Length);
            var first = JsonNode.Parse(lines[0])!;
            Assert.Equal("w000000", (string)first["form"]!);
            Assert.Equal(Marks, first["objects"]!.AsArray().Count);
            Assert.Null(first["fallback"]);
        }
        finally { File.Delete(path); }
    }
}
