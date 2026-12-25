using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

// The default row of difference produce is short, so a page fills the 8 KB budget and pages to every word.
public sealed partial class ProposalDifferenceCommandsTests
{
    private const int BudgetWords = ProposalDifferenceListing.MostWordsPerGroup + 10;

    [Fact]
    public void ProduceWithNoLimitFitsTheBudgetAndPagesToEveryListedWordOnce()
    {
        using var fixture = new Fixture(_shared, extraWords: BudgetWords, variedExtraWords: true);
        ProposalDifferenceCommands.Produce(fixture.ProduceRequest());
        var everyWord = ProposalDifferenceCommands.Show(new ProposalDifferenceShowRequest(fixture.ProjectPath,
            ProposalId: fixture.ProposalId, Limit: 200)).Value!.Words.Select(word => word.Word).Order(StringComparer.Ordinal).ToArray();

        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = ProposalDifferenceCommands.ProduceRead(fixture.ProduceRequest() with { Cursor = cursor },
                ProposalDifferenceReferences.Human);
            Assert.True(page.Succeeded, page.Refusal?.Message);
            Assert.True(ReadBudget.EmittedBytes(page.Value!) + ReadBudget.EnvelopeReserve <= ReadBudget.Bytes,
                "page " + pages + " is " + ReadBudget.EmittedBytes(page.Value!) + " bytes");
            Assert.Equal(everyWord.Length, page.Value!.MatchingWords);
            seen.AddRange(page.Value.Words.Select(word => word.Word));
            cursor = page.Value.NextCursor;
            pages++;
        }
        while (cursor is not null);

        Assert.True(pages > 1, "the listed words must not fit one 8 KB page");
        Assert.True(everyWord.Length > 40);
        Assert.Equal(everyWord, seen.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TheCliJsonPagesToEveryWordWithinTheBudget()
    {
        using var fixture = new Fixture(_shared, extraWords: BudgetWords, variedExtraWords: true);
        ProposalDifferenceCommands.Produce(fixture.ProduceRequest());
        var everyWord = ProposalDifferenceCommands.Show(new ProposalDifferenceShowRequest(fixture.ProjectPath,
            ProposalId: fixture.ProposalId, Limit: 200)).Value!.Words.Select(word => word.Word).Order(StringComparer.Ordinal).ToArray();
        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            string[] arguments = ["difference", "produce", "--project", fixture.ProjectPath, "--proposal", fixture.ProposalId,
                "--text", fixture.TextId.ToString("D"), "--json"];
            var result = CliInProcess.Run(_root, null, false, cursor is null ? arguments : [.. arguments, "--cursor", cursor]);
            Assert.True(result.ExitCode == 0, result.Error + result.Output);
            Assert.True(Encoding.UTF8.GetByteCount(result.Output) <= ReadBudget.Bytes, "page " + pages + " is over 8 KB");
            var answer = JsonNode.Parse(result.Output)!;
            Assert.Null(answer["words"]!.AsArray()[0]!["facts"]);
            seen.AddRange(answer["words"]!.AsArray().Select(row => row!["word"]!.GetValue<string>()));
            cursor = answer["nextCursor"]?.GetValue<string>();
            pages++;
        }
        while (cursor is not null);

        Assert.True(pages > 1);
        Assert.Equal(everyWord, seen.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AskingForOneWordReturnsItsFactsAndNoSummary()
    {
        using var fixture = new Fixture(_shared);

        var page = ProposalDifferenceCommands.ProduceRead(fixture.ProduceRequest() with { Word = "sita" },
            ProposalDifferenceReferences.Human);

        Assert.True(page.Succeeded, page.Refusal?.Message);
        Assert.Null(page.Value!.Summary);
        Assert.Equal("sita", page.Value.Detail!.Word);
        Assert.NotNull(page.Value.Detail.Facts);
        Assert.Equal(2, page.Value.Occurrences!.Total);
        Assert.True(ReadBudget.EmittedBytes(page.Value) + ReadBudget.EnvelopeReserve <= ReadBudget.Bytes);
    }

    [Fact]
    public void ALimitGivenIsExact()
    {
        using var fixture = new Fixture(_shared, extraWords: BudgetWords, variedExtraWords: true);

        var page = ProposalDifferenceCommands.ProduceRead(fixture.ProduceRequest() with { Limit = 7 },
            ProposalDifferenceReferences.Human);

        Assert.Equal(7, page.Value!.Words.Count);
        Assert.NotNull(page.Value.NextCursor);
    }

    [Fact]
    public void ACursorFromAnotherDifferenceIsRefusedNotReadAsAnOffset()
    {
        using var fixture = new Fixture(_shared, extraWords: BudgetWords, variedExtraWords: true);
        var first = ProposalDifferenceCommands.ProduceRead(fixture.ProduceRequest() with { Limit = 7 }, ProposalDifferenceReferences.Human);
        Assert.True(first.Succeeded, first.Refusal?.Message);

        var stale = ProposalDifferenceCommands.ProduceRead(
            fixture.ProduceRequest() with { Cursor = ResultPaging.StampedCursor(7, "another-difference") }, ProposalDifferenceReferences.Human);
        var unstamped = ProposalDifferenceCommands.ProduceRead(
            fixture.ProduceRequest() with { Cursor = ResultPaging.Cursor(7) }, ProposalDifferenceReferences.Human);
        var next = ProposalDifferenceCommands.ProduceRead(fixture.ProduceRequest() with { Cursor = first.Value!.NextCursor, Limit = 7 },
            ProposalDifferenceReferences.Human);

        Assert.Equal(RefusalCodes.DifferenceSuperseded, stale.Refusal!.Code);
        Assert.Equal("another-difference", stale.Refusal.Facts["supersededDifference"]);
        Assert.Equal(RefusalCodes.PagingInvalid, unstamped.Refusal!.Code);
        Assert.True(next.Succeeded);
        Assert.Equal(7, next.Value!.Words.Count);
        Assert.NotEqual(first.Value.Words[0].Word, next.Value.Words[0].Word);
        Assert.Equal("difference produce", RefusalCatalog.Specs[RefusalCodes.DifferenceSuperseded].Next!.Command);
    }

    [Fact]
    public void AWordTheDifferenceDoesNotHoldIsRefusedWithAWayOn()
    {
        using var fixture = new Fixture(_shared);

        var outcome = ProposalDifferenceCommands.ProduceRead(fixture.ProduceRequest() with { Word = "nosuchword" },
            ProposalDifferenceReferences.Human);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.DifferenceWordNotFound, outcome.Refusal!.Code);
        Assert.Equal("nosuchword", outcome.Refusal.Facts["word"]);
        Assert.Equal("difference produce", RefusalCatalog.Specs[RefusalCodes.DifferenceWordNotFound].Next!.Command);
    }

    [Fact]
    public void OneWordWithHugeFactsAndEvidenceStillFitsTheBudgetAndCountsWhatItLeftOut()
    {
        using var fixture = new Fixture(_shared);
        ProposalDifferenceCommands.Produce(fixture.ProduceRequest());
        var read = ProposalDifferenceCommands.Show(new ProposalDifferenceShowRequest(fixture.ProjectPath,
            ProposalId: fixture.ProposalId, Word: "sita")).Value!;
        var identity = new HumanAgreementProducedIdentity([new HumanAgreementProducedMorph(new string('f', 80), new string('m', 80), null, null)]);
        var evidence = Enumerable.Range(0, 300).Select(n => new ProposalDifferenceWordEvidence("subject-" + n, "level", "tier", "agent", "approves")).ToArray();
        var huge = read.Words[0] with
        {
            Facts = read.Words[0].Facts with
            {
                ObservedBefore = Enumerable.Repeat(identity, 300).ToArray(),
                ObservedAfter = Enumerable.Repeat(identity, 300).ToArray(),
            },
            Evidence = evidence,
        };

        var page = ProposalDifferenceCommands.Page(read with { Words = [huge] },
            fixture.ProduceRequest() with { Word = "sita" });

        Assert.True(ReadBudget.EmittedBytes(page) + ReadBudget.EnvelopeReserve <= ReadBudget.Bytes, ReadBudget.EmittedBytes(page) + " bytes");
        Assert.True(page.DetailNotShown!["observedBefore"] > 0);
        Assert.True(page.DetailNotShown["evidence"] > 0);
        Assert.Equal(300, page.DetailNotShown["observedBefore"] + page.Detail!.Facts.ObservedBefore.Count);
        Assert.Empty(page.Words);
    }

    [Fact]
    public void ARowWithManyEvidenceItemsNamesThreeAndCountsTheRestWhileThePageFits()
    {
        using var fixture = new Fixture(_shared);
        ProposalDifferenceCommands.Produce(fixture.ProduceRequest());
        var read = ProposalDifferenceCommands.Show(new ProposalDifferenceShowRequest(fixture.ProjectPath,
            ProposalId: fixture.ProposalId, Limit: 200)).Value!;
        var evidence = Enumerable.Range(0, 400).Select(n => new ProposalDifferenceWordEvidence("subject-" + n, "level", "tier", "agent", "approves")).ToArray();
        var damaged = Enumerable.Range(0, 80).Select(n => new ProposalDifferenceDamaged("d" + n, "t" + n, "human", "2026-01-01")).ToArray();
        var unreadable = Enumerable.Range(0, 80).Select(n => new ProposalDifferenceUnreadableEvidence("p" + n, new string('l', 60), new string('r', 60))).ToArray();
        var loaded = read with { Words = [.. read.Words.Select(word => word with { Evidence = evidence })], SavedDamaged = damaged,
            UnreadableEvidence = unreadable, SavedUnreadable = 80 };

        var page = ProposalDifferenceCommands.Page(loaded, fixture.ProduceRequest());

        Assert.True(ReadBudget.EmittedBytes(page) + ReadBudget.EnvelopeReserve <= ReadBudget.Bytes, ReadBudget.EmittedBytes(page) + " bytes");
        Assert.All(page.Words, row => Assert.Equal(3, row.Evidence!.Count));
        Assert.All(page.Words, row => Assert.Equal(397, row.EvidenceNotShown));
        Assert.Equal(5, page.SavedDamaged!.Count);
        Assert.Equal(75, page.UnreadableEvidenceNotShown);
    }

    [Fact]
    public void SavedListsEverySavedDifferenceAPageAtATimeAndTheSummaryPointsAtIt()
    {
        using var fixture = new Fixture(_shared);
        ProposalDifferenceCommands.Produce(fixture.ProduceRequest());
        var read = ProposalDifferenceCommands.Show(new ProposalDifferenceShowRequest(fixture.ProjectPath, ProposalId: fixture.ProposalId)).Value!;
        var many = Enumerable.Range(0, 12).Select(n => new ProposalDifferenceSaved("d" + n, "t" + n, "Text " + n, "human", "2026-01-01", true)).ToArray();
        var loaded = read with { Saved = many, SavedTotal = 12 };

        var summary = ProposalDifferenceCommands.Page(loaded, fixture.ProduceRequest());
        var first = ProposalDifferenceCommands.Page(loaded, fixture.ProduceRequest() with { Saved = true, Limit = 5 });
        var second = ProposalDifferenceCommands.Page(loaded, fixture.ProduceRequest() with { Saved = true, Limit = 5, Cursor = first.NextCursor });
        var third = ProposalDifferenceCommands.Page(loaded, fixture.ProduceRequest() with { Saved = true, Limit = 5, Cursor = second.NextCursor });

        Assert.Equal(5, summary.Saved!.Count);
        Assert.Contains("7 more", summary.SavedNext, StringComparison.Ordinal);
        Assert.Equal(many.Select(item => item.DifferenceId),
            first.Saved!.Concat(second.Saved!).Concat(third.Saved!).Select(item => item.DifferenceId));
        Assert.Null(third.NextCursor);
        Assert.Null(first.Summary);
    }

    [Fact]
    public void TheCliRefusesAnAbsentWordAndAStaleCursorWithTheirCodes()
    {
        using var fixture = new Fixture(_shared);
        ProposalDifferenceCommands.Produce(fixture.ProduceRequest());
        string[] baseArguments = ["difference", "produce", "--project", fixture.ProjectPath, "--proposal", fixture.ProposalId,
            "--text", fixture.TextId.ToString("D"), "--json"];

        var absent = CliInProcess.Run(_root, null, false, [.. baseArguments, "--word", "nosuchword"]);
        var stale = CliInProcess.Run(_root, null, false, [.. baseArguments, "--cursor", ResultPaging.StampedCursor(1, "another")]);
        var saved = CliInProcess.Run(_root, null, false, [.. baseArguments, "--saved"]);

        Assert.NotEqual(0, absent.ExitCode);
        Assert.Contains("difference.word-not-found", absent.Output + absent.Error, StringComparison.Ordinal);
        Assert.NotEqual(0, stale.ExitCode);
        Assert.Contains("difference.superseded", stale.Output + stale.Error, StringComparison.Ordinal);
        Assert.Equal(0, saved.ExitCode);
        Assert.Single(JsonNode.Parse(saved.Output)!["saved"]!.AsArray());
    }
}
