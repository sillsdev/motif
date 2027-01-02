using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>The command line of <c>check</c>.</summary>
public sealed class CheckArgvTests
{
    [Theory]
    [InlineData("--words", "a", "--never")]
    [InlineData("--words")]
    [InlineData("--words", "a", "--never", "")]
    [InlineData("--words", "some/words")]
    [InlineData("--words", "words.txt")]
    [InlineData("--words", "a", "--words-file", "b")]
    [InlineData("--words-file", "no-such-file")]
    public void ACheckThatNamesNoUsableWordsIsRefused(params string[] flags)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var code = global::SIL.Motif.Cli.Program.Run(
            ["check", "draft", "--project", "absent.fwdata", "--json", .. flags], output, error,
            new Dictionary<string, string?>(StringComparer.Ordinal), static (_, _) => { });

        Assert.Equal(1, code);
        Assert.Contains("words", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheTextShowsAHundredRowsAndSaysWhereTheRestAre()
    {
        var silent = Enumerable.Range(0, 150).Select(i => "w" + i.ToString("000")).ToArray();
        var check = new CheckResponse("d", "r", "baseline", 150, 0,
            new CheckRows<CheckGained>(0, []), new CheckRows<CheckReadings>(0, []), 0,
            new CheckRows<CheckDoubled>(0, []), new CheckNever(0, 0, [], []), new CheckRows<CheckUnknown>(0, []),
            new CheckRows<string>(150, silent), Enumerable.Range(0, 120).Select(i => "warning " + i.ToString("000")).ToArray(),
            new CheckParserWork(0, 0, 0, new(0, 0, 0, 0, 0, 0), false), 0, null);

        var text = global::SIL.Motif.Cli.Rendering.CheckText.Render(check);

        Assert.Contains("w099", text, StringComparison.Ordinal);
        Assert.DoesNotContain("  w100" + Environment.NewLine, text, StringComparison.Ordinal);
        Assert.Contains("and 50 more; --json lists every one", text, StringComparison.Ordinal);
        Assert.Contains("warning 099", text, StringComparison.Ordinal);
        Assert.DoesNotContain("warning 100" + Environment.NewLine, text, StringComparison.Ordinal);
        Assert.Contains("and 20 more parser warnings; --json lists every one", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheTextShowsWhenBeforeCouldNotBeRead()
    {
        var gained = new CheckGained("new-word", ["a:one"], 0, 1) { Note = "before: could not be read" };
        var check = new CheckResponse("d", "r", "baseline", 1, 0,
            new CheckRows<CheckGained>(1, [gained]), new CheckRows<CheckReadings>(0, []), 0,
            new CheckRows<CheckDoubled>(0, []), new CheckNever(0, 0, [], []), new CheckRows<CheckUnknown>(0, []),
            new CheckRows<string>(0, []), [],
            new CheckParserWork(0, 0, 0, new(0, 0, 0, 0, 0, 0), false), 0, null);

        var text = global::SIL.Motif.Cli.Rendering.CheckText.Render(check);

        Assert.Contains("new-word (0 -> 1; before: could not be read): a:one", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheTextNamesNewStemsWithoutAValueAndHowManyMore()
    {
        var check = new CheckResponse("d", "r", "baseline", 1, 0,
            new CheckRows<CheckGained>(0, []), new CheckRows<CheckReadings>(0, []), 0,
            new CheckRows<CheckDoubled>(0, []), new CheckNever(0, 0, [], []), new CheckRows<CheckUnknown>(0, []),
            new CheckRows<string>(0, []), [],
            new CheckParserWork(0, 0, 0, new(0, 0, 0, 0, 0, 0), false), 0, null)
        {
            MissingValues = new(1, [new CheckMissingValue("noun", "first", "gender", 20, 19, 12, ["zorbel", "quaff"])]),
        };

        var text = global::SIL.Motif.Cli.Rendering.CheckText.Render(check);

        Assert.Contains("noun, class first: no gender on 12 new (zorbel, quaff and 10 more); 19 of 20 other live stems have one.",
            text, StringComparison.Ordinal);
    }

    [Fact]
    public void MeaningLossesAreAdvisoryLeaveExitCodeZeroAndRenderBoundedRows()
    {
        var words = Enumerable.Range(0, 120)
            .Select(i => new SIL.Motif.Contract.Review.MeaningLossWord(
                "w" + i.ToString("000"),
                120 - i,
                NowhereElse: i < 110,
                AfterMeasured: true,
                AfterReadingCount: 1,
                [new SIL.Motif.Contract.Review.MeaningLossText("Story 1", 100 - i % 10),
                 new SIL.Motif.Contract.Review.MeaningLossText(SIL.Motif.Contract.Review.MeaningLossSummary.DictionaryExamplesLabel, 2)],
                TextsTotal: 2,
                [new SIL.Motif.Contract.Review.MeaningLossGlossPart("en", "about")]))
            .ToArray();
        var summary = new SIL.Motif.Contract.Review.MeaningLossSummary(
            [new SIL.Motif.Contract.Review.MeaningLossChange(
                SIL.Motif.Contract.Review.MeaningLossKind.GlossEdited, "s1", "e1", "hak",
                [new SIL.Motif.Contract.Review.MeaningLossGlossPart("en", "about")],
                120, 7260, 110, 7205, words)],
            1, 0, 120, 7260, 110, 7205, ReadingsAvailable: true);
        var check = new CheckResponse("d", "r", "baseline", 1, 0,
            new CheckRows<CheckGained>(0, []), new CheckRows<CheckReadings>(0, []), 0,
            new CheckRows<CheckDoubled>(0, []), new CheckNever(0, 0, [], []), new CheckRows<CheckUnknown>(0, []),
            new CheckRows<string>(0, []), [],
            new CheckParserWork(0, 0, 0, new(0, 0, 0, 0, 0, 0), false), 0, null)
        {
            MeaningLosses = summary,
        };

        Assert.Equal(SIL.Motif.Contract.Review.TrialGateState.Green, check.Verdict);
        Assert.Equal(0, global::SIL.Motif.Cli.Program.CheckExitCode(check));
        Assert.Null(check.Hold);

        var text = global::SIL.Motif.Cli.Rendering.CheckText.Render(check);
        Assert.Contains("Meaning changes (advisory): 1 change(s), 120 word(s) (7260 uses), 110 nowhere else (7205 uses)", text, StringComparison.Ordinal);
        Assert.Contains("dictionary examples (2)", text, StringComparison.Ordinal);
        Assert.Contains("w099", text, StringComparison.Ordinal);
        Assert.DoesNotContain("    w100 ", text, StringComparison.Ordinal);
        Assert.Contains("and 20 more (meaningLosses is capped at 25 changes, 100 words per change, and 3 Texts per word)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("--json lists every one", text, StringComparison.Ordinal);

        var clean = check with { MeaningLosses = null };
        var json = System.Text.Json.JsonSerializer.Serialize(clean, SIL.Motif.Contract.MotifJson.CreateOptions());
        Assert.DoesNotContain("meaningLosses", json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("nothing", 0)]
    [InlineData("other lost", 0)]
    [InlineData("open", 0)]
    [InlineData("stopped", 6)]
    [InlineData("approved lost", 6)]
    [InlineData("never parses", 6)]
    [InlineData("held", 2)]
    [InlineData("unknown", 2)]
    [InlineData("never unjudged", 2)]
    [InlineData("stopped and unknown", 6)]
    public void TheExitCodeSaysCleanFoundOrNotGreen(string which, int code)
    {
        var readings = new CheckReadings("w", ["r"]);
        CheckRows<CheckReadings> Rows(bool present) => new(present ? 1 : 0, present ? [readings] : []);
        var check = new CheckResponse("d", "r", "baseline", 1, 0, new CheckRows<CheckGained>(0, []), Rows(which == "other lost"), 0,
            new CheckRows<CheckDoubled>(0, []),
            new CheckNever(1, which == "never unjudged" ? 0 : 1, which == "never parses" ? [readings] : [], []),
            new CheckRows<CheckUnknown>(which.Contains("unknown", StringComparison.Ordinal) ? 1 : 0, []),
            new CheckRows<string>(0, []), [], new CheckParserWork(0, 0, 0, new(0, 0, 0, 0, 0, 0), false), 0, null)
        {
            StoppedParsing = Rows(which.StartsWith("stopped", StringComparison.Ordinal)),
            LostApproved = Rows(which == "approved lost"),
            Hold = which == "held" ? "held" : null,
            OpenWords = new(which == "open" ? 1 : 0, which == "open" ? ["w"] : []),
        };

        Assert.Equal(code, global::SIL.Motif.Cli.Program.CheckExitCode(check));
    }

    [Fact]
    public void GainedWordInDeclaredNegativeSetRendersSetIdAndExitsWithCode6()
    {
        var check = new CheckResponse("d", "r", "baseline", 1, 0,
            new CheckRows<CheckGained>(1, [new CheckGained("bad", ["a:one"], 0, 1)]),
            new CheckRows<CheckReadings>(0, []), 0,
            new CheckRows<CheckDoubled>(0, []), new CheckNever(0, 0, [], []), new CheckRows<CheckUnknown>(0, []),
            new CheckRows<string>(0, []), [],
            new CheckParserWork(0, 0, 0, new(0, 0, 0, 0, 0, 0), false), 0, null)
        {
            NegativeSetConflicts = new CheckRows<CheckNegativeConflict>(1,
                [new CheckNegativeConflict("bad", ["bad-forms"], ["a:one"])]),
        };

        var text = global::SIL.Motif.Cli.Rendering.CheckText.Render(check);

        Assert.Contains("Gained words in declared negative review word sets: 1", text, StringComparison.Ordinal);
        Assert.Contains("bad (set: bad-forms): a:one", text, StringComparison.Ordinal);
        Assert.Contains("change the Draft, or correct the list", text, StringComparison.Ordinal);
        Assert.Contains("change the Draft, or correct the list", check.Summary, StringComparison.Ordinal);
        Assert.Equal(6, global::SIL.Motif.Cli.Program.CheckExitCode(check));

        var jsonOptions = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        using var conflictDoc = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(check, jsonOptions));
        var conflicts = conflictDoc.RootElement.GetProperty("negativeSetConflicts");
        Assert.Equal(1, conflicts.GetProperty("total").GetInt32());
        var row = Assert.Single(conflicts.GetProperty("rows").EnumerateArray());
        Assert.Equal("bad", row.GetProperty("word").GetString());
        Assert.Equal(["bad-forms"], row.GetProperty("setIds").EnumerateArray().Select(e => e.GetString()!).ToArray());
        Assert.Equal(["a:one"], row.GetProperty("readings").EnumerateArray().Select(e => e.GetString()!).ToArray());

        using var cleanDoc = System.Text.Json.JsonDocument.Parse(
            System.Text.Json.JsonSerializer.Serialize(check with { NegativeSetConflicts = null }, jsonOptions));
        Assert.False(cleanDoc.RootElement.TryGetProperty("negativeSetConflicts", out _));
    }

    [Theory]
    [InlineData(0, "No words were checked.")]
    [InlineData(1, "All 1 word has a reading and nothing is lost.")]
    [InlineData(850, "All 850 words have a reading and nothing is lost.")]
    public void AllGoodSummaryAppearsInTextAndJson(int count, string expected)
    {
        var check = new CheckResponse("d", "r", "baseline", count, 0,
            new CheckRows<CheckGained>(0, []), new CheckRows<CheckReadings>(0, []), 0,
            new CheckRows<CheckDoubled>(0, []), new CheckNever(0, 0, [], []), new CheckRows<CheckUnknown>(0, []),
            new CheckRows<string>(0, []), [],
            new CheckParserWork(0, 0, 0, new(0, 0, 0, 0, 0, 0), false), 0, null);

        Assert.Equal(expected, check.Summary);
        Assert.Equal(0, global::SIL.Motif.Cli.Program.CheckExitCode(check));
        var text = global::SIL.Motif.Cli.Rendering.CheckText.Render(check);
        Assert.Contains("Summary: " + expected, text, StringComparison.Ordinal);
        var json = System.Text.Json.JsonSerializer.Serialize(check, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal(expected, doc.RootElement.GetProperty("summary").GetString());
    }

    [Fact]
    public void NoReadingSummaryNamesCountsAndKeepsExitCodeZero()
    {
        var check = new CheckResponse("d", "r", "baseline", 5, 0,
            new CheckRows<CheckGained>(0, []), new CheckRows<CheckReadings>(0, []), 0,
            new CheckRows<CheckDoubled>(0, []), new CheckNever(0, 0, [], []), new CheckRows<CheckUnknown>(0, []),
            new CheckRows<string>(2, ["w1", "w2"]), [],
            new CheckParserWork(0, 0, 0, new(0, 0, 0, 0, 0, 0), false), 0, null);

        Assert.Equal("2 of 5 words you gave have no reading before or after.", check.Summary);
        Assert.Equal(0, global::SIL.Motif.Cli.Program.CheckExitCode(check));
        var text = global::SIL.Motif.Cli.Rendering.CheckText.Render(check);
        Assert.Contains("Summary: 2 of 5 words you gave have no reading before or after.", text, StringComparison.Ordinal);
        var json = System.Text.Json.JsonSerializer.Serialize(check, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal(check.Summary, doc.RootElement.GetProperty("summary").GetString());
    }

    [Fact]
    public void SummaryNamesAllNonZeroConcerningCounts()
    {
        var reading = new CheckReadings("w", ["a:one"]);
        var check = new CheckResponse("d", "r", "baseline", 1, 0,
            new CheckRows<CheckGained>(0, []), new CheckRows<CheckReadings>(1, [reading]), 0,
            new CheckRows<CheckDoubled>(0, []), new CheckNever(1, 0, [], []),
            new CheckRows<CheckUnknown>(1, [new CheckUnknown("u", "after", "timed-out")]),
            new CheckRows<string>(1, ["silent"]), [],
            new CheckParserWork(0, 0, 0, new(0, 0, 0, 0, 0, 0), false), 0, null)
        {
            StoppedParsing = new(1, [reading]),
            LostApproved = new(1, [reading]),
            Hold = "doubled",
            OpenWords = new(1, ["open"]),
            NegativeSetConflicts = new(1, [new CheckNegativeConflict("bad", ["neg"], ["a:one"])]),
        };

        var summary = check.Summary;
        Assert.Contains("1 stopped parsing", summary, StringComparison.Ordinal);
        Assert.Contains("1 lost an approved reading", summary, StringComparison.Ordinal);
        Assert.Contains("1 lost other reading", summary, StringComparison.Ordinal);
        Assert.Contains("1 never-form not judged", summary, StringComparison.Ordinal);
        Assert.Contains("held", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("doubled", summary, StringComparison.Ordinal);
        Assert.Contains("1 negative-set conflict", summary, StringComparison.Ordinal);
        Assert.Contains("1 unknown", summary, StringComparison.Ordinal);
        Assert.Contains("1 open", summary, StringComparison.Ordinal);
        Assert.Contains("1 of 1 word you gave has no reading before or after", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void CheckTextRendersAllomorphChangesAndSenseReducedAndOmitsThemWhenNull()
    {
        var bare = new CheckResponse("d", "r", "baseline", 1, 0,
            new CheckRows<CheckGained>(0, []), new CheckRows<CheckReadings>(0, []), 0,
            new CheckRows<CheckDoubled>(0, []), new CheckNever(0, 0, [], []), new CheckRows<CheckUnknown>(0, []),
            new CheckRows<string>(0, []), [],
            new CheckParserWork(0, 0, 0, new(0, 0, 0, 0, 0, 0), false), 0, null);
        var bareText = global::SIL.Motif.Cli.Rendering.CheckText.Render(bare);
        Assert.DoesNotContain("Allomorph changed", bareText, StringComparison.Ordinal);
        Assert.DoesNotContain("Senses narrowed", bareText, StringComparison.Ordinal);

        var populated = bare with
        {
            AllomorphChanges = new(1, [new SIL.Motif.Contract.Review.AllomorphChangeGroup("e1", "m1", "a1", "a2", 2, "word")]),
            SenseReduced = new(1, [new SIL.Motif.Contract.Review.SenseReducedGroup("e2", "m2", ["s1", "s2"], 1, "stem")]),
        };
        var text = global::SIL.Motif.Cli.Rendering.CheckText.Render(populated);
        Assert.Contains("Allomorph changed (not a lost reading): 1", text, StringComparison.Ordinal);
        Assert.Contains("e1: a1 -> a2, 2 words (e.g. word)", text, StringComparison.Ordinal);
        Assert.Contains("Senses narrowed (not a lost reading): 1", text, StringComparison.Ordinal);
        Assert.Contains("e2: 2 senses removed from reading, 1 word (e.g. stem)", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheTextShowsReuseCountsReasonAndPhaseBreakdown()
    {
        var check = new CheckResponse("d", "r", "baseline", 5, 3,
            new CheckRows<CheckGained>(0, []), new CheckRows<CheckReadings>(0, []), 0,
            new CheckRows<CheckDoubled>(0, []), new CheckNever(0, 0, [], []), new CheckRows<CheckUnknown>(0, []),
            new CheckRows<string>(0, []), [],
            new CheckParserWork(10, 12, 5, new(0, 0, 0, 0, 0, 0), false), 1.5, 0.25)
        {
            WordsParsedBefore = 2,
            WordsReusedBefore = 3,
            WordsParsedAfter = 5,
            BeforeReuseReason = "partial (3 of 5 forms in store)",
            Phases =
            [
                new TrialPhase(CheckPhaseNames.Load, 0.4),
                new TrialPhase(CheckPhaseNames.ApplyDraft, 0.1),
                new TrialPhase(CheckPhaseNames.ParseBefore, 0.5),
                new TrialPhase(CheckPhaseNames.ParseAfter, 0.3),
                new TrialPhase(CheckPhaseNames.GrammarChecks, 0.2),
                new TrialPhase(CheckPhaseNames.Waiting, 0.0),
            ],
        };

        var text = global::SIL.Motif.Cli.Rendering.CheckText.Render(check);

        Assert.Contains("before forms: 3 reused, 2 parsed", text, StringComparison.Ordinal);
        Assert.Contains("after forms parsed: 5", text, StringComparison.Ordinal);
        Assert.Contains("before reuse: partial (3 of 5 forms in store)", text, StringComparison.Ordinal);
        Assert.Contains("Cost: 1.5 s, 0.25 MB written [load 0.4s, apply 0.1s, before 0.5s, after 0.3s, checks 0.2s, wait 0s].",
            text, StringComparison.Ordinal);
    }

    [Fact]
    public void CheckTextRendersUnlistedGoldWarningsAndCausesAndOmitsWhenNull()
    {
        var bare = new CheckResponse("d", "r", "baseline", 1, 0,
            new CheckRows<CheckGained>(0, []), new CheckRows<CheckReadings>(0, []), 0,
            new CheckRows<CheckDoubled>(0, []), new CheckNever(0, 0, [], []), new CheckRows<CheckUnknown>(0, []),
            new CheckRows<string>(0, []), [],
            new CheckParserWork(0, 0, 0, new(0, 0, 0, 0, 0, 0), false), 0, null);
        Assert.DoesNotContain("Unlisted gold/approved words",
            global::SIL.Motif.Cli.Rendering.CheckText.Render(bare), StringComparison.Ordinal);

        var populated = bare with
        {
            UnlistedGold = new CheckUnlistedGold(
                TotalUnlisted: 5,
                Checked: 2,
                Skipped: 1,
                Selection: "affected-set",
                Losses:
                [
                    new CheckUnlistedGoldLoss("goldword", "lost-reading", ["a:gloss"], ["b:gloss"]),
                ],
                Causes:
                [
                    new SIL.Motif.Contract.Review.TrialLostCause("@entry:e1", 1, ["goldword"], 0, null),
                ])
            {
                Note = "fallback note",
            },
        };
        var text = global::SIL.Motif.Cli.Rendering.CheckText.Render(populated);
        Assert.Contains("Unlisted gold/approved words: 2 of 5 checked (affected-set); 1 lost a reading.", text, StringComparison.Ordinal);
        Assert.Contains("1 unlisted gold/approved word(s) were not checked.", text, StringComparison.Ordinal);
        Assert.Contains("fallback note", text, StringComparison.Ordinal);
        Assert.Contains("goldword (lost a reading): a:gloss", text, StringComparison.Ordinal);
        Assert.Contains("cause @entry:e1: 1 word(s) -- @entry:e1\t<reason>", text, StringComparison.Ordinal);
        Assert.Contains("1 unlisted gold/approved word lost a reading", populated.Summary, StringComparison.Ordinal);
        // Unlisted gold words omit "Most used" even when listed words have counts.
        var pageWithUses = SIL.Motif.Commands.Queries.CheckPage.Build(
            populated, new Dictionary<string, long> { ["listed"] = 42 });
        Assert.Contains(pageWithUses.Decisions, d => d.Ask.Contains("e.g. \"goldword\"", StringComparison.Ordinal));
        Assert.DoesNotContain(pageWithUses.Decisions, d => d.Ask.Contains("Most used", StringComparison.Ordinal));

        // JSON omits unlistedGold when null and includes it when populated.
        var webJson = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var bareJson = System.Text.Json.JsonSerializer.Serialize(bare, webJson);
        Assert.DoesNotContain("unlistedGold", bareJson, StringComparison.Ordinal);
        var popJson = System.Text.Json.JsonSerializer.Serialize(populated, webJson);
        Assert.Contains("unlistedGold", popJson, StringComparison.Ordinal);

        // Renders stopped-parsing, lost-approved, >100 losses truncation, and >10 causes truncation.
        var manyLosses = Enumerable.Range(0, CheckResponse.RowsShown + 3)
            .Select(i => i switch
            {
                0 => new CheckUnlistedGoldLoss($"w{i:D3}", "stopped-parsing", ["a:g"], []),
                1 => new CheckUnlistedGoldLoss($"w{i:D3}", "lost-approved", ["a:g"], ["b:g"]),
                _ => new CheckUnlistedGoldLoss($"w{i:D3}", "lost-reading", ["a:g"], ["b:g"]),
            })
            .ToArray();
        var manyCauses = Enumerable.Range(0, SIL.Motif.Contract.Review.TrialGateEvaluation.MaxNamedLostCauses + 2)
            .Select(i => new SIL.Motif.Contract.Review.TrialLostCause($"@entry:e{i}", 1, [$"w{i:D3}"], i == 0 ? 1 : 0, null))
            .ToArray();
        var large = bare with
        {
            UnlistedGold = new CheckUnlistedGold(manyLosses.Length, manyLosses.Length, 0, "all-bounded", manyLosses, manyCauses),
        };
        var largeText = global::SIL.Motif.Cli.Rendering.CheckText.Render(large);
        Assert.Contains("w000 (stopped parsing): a:g", largeText, StringComparison.Ordinal);
        Assert.Contains("w001 (lost an approved reading): a:g", largeText, StringComparison.Ordinal);
        Assert.Contains("and 3 more; --json lists every one", largeText, StringComparison.Ordinal);
        Assert.Contains("and 2 more cause(s); --json lists every one", largeText, StringComparison.Ordinal);
    }
}
