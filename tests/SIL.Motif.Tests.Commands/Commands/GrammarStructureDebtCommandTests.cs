using System.Text.Json;
using SIL.Motif.Commands.Grammar;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class GrammarStructureDebtCommandTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("SIL.Motif.GrammarStructureDebtCommandTests");

    public GrammarStructureDebtCommandTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static GrammarStructureDebtResponse SampleReport(int sharedCount = 2, int classCount = 2, int classlessCount = 2,
        int entriesPerShared = 2)
    {
        var shared = Enumerable.Range(0, sharedCount)
            .Select(i => new SharedGlossItem($"gloss-{i:D2}", entriesPerShared,
                Enumerable.Range(0, entriesPerShared)
                    .Select(j => new StructureDebtEntryRef($"ent-{i:D2}-{j:D3}", $"word_{i:D2}_{j:D3}"))
                    .ToArray()))
            .ToArray();
        var classes = Enumerable.Range(0, classCount)
            .Select(i => new OneMemberInflectionClassItem($"cls-{i:D2}", $"Class{i:D2}", "Noun", $"cent-{i:D2}", $"stem_{i:D2}"))
            .ToArray();
        var classless = Enumerable.Range(0, classlessCount)
            .Select(i => new ClasslessEntryItem($"lent-{i:D2}", $"bare_{i:D2}", "Verb", 3 - Math.Min(2, i)))
            .ToArray();
        var counts = new GrammarStructureDebtCounts(10, 5, 2.0, shared.Length, classes.Length, classless.Length);
        return new GrammarStructureDebtResponse(GrammarStructureDebtSchema.Id, "Synthetic", counts, shared, classes, classless);
    }

    [Fact]
    public void PagesAcrossAllThreeListsKeepingCountsWholeAndMatchingUnpagedReport()
    {
        var full = SampleReport(2, 2, 2);
        var collectedGlosses = new List<SharedGlossItem>();
        var collectedClasses = new List<OneMemberInflectionClassItem>();
        var collectedClassless = new List<ClasslessEntryItem>();
        string? cursor = null;

        do
        {
            var outcome = GrammarStructureDebtCommand.RunWithReport(full,
                new GrammarStructureDebtRequest(Path.Combine(_root, "p.fwdata"), Limit: 2, Cursor: cursor,
                    NextStep: next => "motif grammar structure-debt --cursor " + next),
                Actor.Person("cli:test"));
            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            var page = outcome.Value!;
            Assert.Equal(full.Counts, page.Counts);
            Assert.Equal(6, page.ItemsTotal);
            collectedGlosses.AddRange(page.SharedGlosses);
            collectedClasses.AddRange(page.OneMemberClasses);
            collectedClassless.AddRange(page.ClasslessEntries);
            cursor = page.NextCursor;
            if (cursor is not null)
                Assert.Contains(cursor, page.NextStep, StringComparison.Ordinal);
        }
        while (cursor is not null);

        Assert.Equal(full.SharedGlosses, collectedGlosses);
        Assert.Equal(full.OneMemberClasses, collectedClasses);
        Assert.Equal(full.ClasslessEntries, collectedClassless);
    }

    [Fact]
    public void CutsAnOversizedSharedGlossRowToFitTheReadBudgetAndCountsOmittedEntries()
    {
        var full = SampleReport(sharedCount: 1, classCount: 0, classlessCount: 0, entriesPerShared: 250);

        var outcome = GrammarStructureDebtCommand.RunWithReport(full,
            new GrammarStructureDebtRequest(Path.Combine(_root, "p.fwdata")), Actor.Person("cli:test"));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var page = outcome.Value!;
        var row = Assert.Single(page.SharedGlosses);
        Assert.Equal(250, row.EntryCount);
        Assert.True(row.Entries.Count < 250);
        Assert.Equal(250 - row.Entries.Count, row.EntriesNotShown);
        Assert.True(ReadBudget.EmittedBytes(page) + ReadBudget.EnvelopeReserve <= ReadBudget.Bytes);
    }

    [Fact]
    public void WritesFullReportToOutFileAndRefusesOverwriteWithoutForce()
    {
        var projectPath = Path.Combine(_root, "p.fwdata");
        File.WriteAllText(projectPath, "");
        var outPath = Path.Combine(_root, "debt.json");
        var full = SampleReport(2, 2, 2);

        var first = GrammarStructureDebtCommand.RunWithReport(full,
            new GrammarStructureDebtRequest(projectPath, Out: outPath), Actor.Person("cli:test"));
        Assert.True(first.Succeeded, first.Refusal?.Message);
        Assert.NotNull(first.Value!.Out);
        var written = JsonSerializer.Deserialize<GrammarStructureDebtResponse>(File.ReadAllText(outPath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(written);
        Assert.Equal(2, written!.SharedGlosses.Count);
        Assert.Equal(2, written.OneMemberClasses.Count);
        Assert.Equal(2, written.ClasslessEntries.Count);

        var second = GrammarStructureDebtCommand.RunWithReport(full,
            new GrammarStructureDebtRequest(projectPath, Out: outPath, Force: false), Actor.Person("cli:test"));
        Assert.False(second.Succeeded);

        var forced = GrammarStructureDebtCommand.RunWithReport(full,
            new GrammarStructureDebtRequest(projectPath, Out: outPath, Force: true), Actor.Person("cli:test"));
        Assert.True(forced.Succeeded, forced.Refusal?.Message);
    }

    [Fact]
    public void RefusesInvalidCursorLimitAndMissingProject()
    {
        var full = SampleReport();
        var badCursor = GrammarStructureDebtCommand.RunWithReport(full,
            new GrammarStructureDebtRequest(Path.Combine(_root, "p.fwdata"), Cursor: "not-a-cursor"), Actor.Person("cli:test"));
        Assert.False(badCursor.Succeeded);
        Assert.Equal(RefusalCodes.PagingInvalid, badCursor.Refusal!.Code);

        var badLimit = GrammarStructureDebtCommand.RunWithReport(full,
            new GrammarStructureDebtRequest(Path.Combine(_root, "p.fwdata"), Limit: ResultPaging.MaxLimit + 1), Actor.Person("cli:test"));
        Assert.False(badLimit.Succeeded);
        Assert.Equal(RefusalCodes.PagingInvalid, badLimit.Refusal!.Code);

        var missing = GrammarStructureDebtCommand.Run(
            new GrammarStructureDebtRequest(Path.Combine(_root, "missing.fwdata")), Actor.Person("cli:test"));
        Assert.False(missing.Succeeded);
        Assert.Equal("project.not-found", missing.Refusal!.Code);
    }

    [Fact]
    public void ResponseRoundTripsThroughProjectionJsonWithClosedSchema()
    {
        var full = SampleReport(1, 1, 1);
        var json = ProjectionJson.Serialize(full);
        var roundTrip = JsonSerializer.Deserialize<GrammarStructureDebtResponse>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        Assert.NotNull(roundTrip);
        Assert.Equal(GrammarStructureDebtSchema.Id, roundTrip!.Schema);
        Assert.Equal(full.Counts, roundTrip.Counts);
        var expectedGloss = Assert.Single(full.SharedGlosses);
        var actualGloss = Assert.Single(roundTrip.SharedGlosses);
        Assert.Equal(expectedGloss.Gloss, actualGloss.Gloss);
        Assert.Equal(expectedGloss.EntryCount, actualGloss.EntryCount);
        Assert.Equal(expectedGloss.Entries, actualGloss.Entries);
        Assert.Equal(full.OneMemberClasses, roundTrip.OneMemberClasses);
        Assert.Equal(full.ClasslessEntries, roundTrip.ClasslessEntries);
    }
}
