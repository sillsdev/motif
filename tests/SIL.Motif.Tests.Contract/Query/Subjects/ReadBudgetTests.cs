using System.Text;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Contract.Query.Subjects;

/// <summary>The typed <see cref="ReadBudget.Fit{T}"/> cuts a page so the bytes the CLI writes, not the bare page, fit the budget.</summary>
public sealed class ReadBudgetTests
{
    private sealed record Page(IReadOnlyList<string> Rows, string? NextStep = null);

    private static Page Cut(int rows, int rowLength) =>
        new([.. Enumerable.Range(0, rows).Select(i => new string((char)('a' + i % 26), rowLength))]);

    private static int Emitted(Page page) =>
        Encoding.UTF8.GetByteCount(ProjectionJson.Serialize(page)) + Encoding.UTF8.GetByteCount(Environment.NewLine);

    [Theory]
    [InlineData(90, 0)]
    [InlineData(90, 150)]
    [InlineData(90, 700)]
    [InlineData(97, 1500)]
    [InlineData(101, 3000)]
    public void AnAddedNextStepOfAnyLengthNeverPushesThePageOverTheBudget(int rowLength, int stepLength)
    {
        Page Step(Page page) => stepLength == 0 ? page : page with { NextStep = new string('s', stepLength) };

        var fitted = Step(ReadBudget.Fit(500, rows => Cut(rows, rowLength), Step));

        Assert.True(Emitted(fitted) <= ReadBudget.Bytes, $"{Emitted(fitted)} bytes over {ReadBudget.Bytes}");
        Assert.True(fitted.Rows.Count > 1);
        Assert.True(Emitted(Step(Cut(fitted.Rows.Count + 1, rowLength))) > ReadBudget.Bytes, "one more row would still have fit");
    }

    [Fact]
    public void EverySizeOfRowFitsAfterTheStepIsAddedAndMultibyteRowsAreCountedInBytes()
    {
        for (var rowLength = 1; rowLength < 400; rowLength += 7)
        {
            Page Step(Page page) => page with { NextStep = "motif proposals --project /long/path/" + new string('p', rowLength) + " --cursor c" };
            Page Make(int rows) => new([.. Enumerable.Range(0, rows).Select(_ => new string('é', rowLength))]);

            var fitted = Step(ReadBudget.Fit(500, Make, Step));

            Assert.True(Emitted(fitted) <= ReadBudget.Bytes || fitted.Rows.Count == 1, $"row length {rowLength}: {Emitted(fitted)} bytes");
        }
    }

    [Fact]
    public void ARowTooBigForTheBudgetStillMovesThePageAsTheWholeFirstRow()
    {
        var fitted = ReadBudget.Fit(10, rows => Cut(rows, ReadBudget.Bytes * 2));

        Assert.Single(fitted.Rows);
    }
}
