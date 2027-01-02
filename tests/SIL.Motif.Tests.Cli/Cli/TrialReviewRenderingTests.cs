using System.Reflection;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Responses;
using WordRow = SIL.Motif.Contract.Review.WordRow;
using SIL.Motif.Contract.Review;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class TrialReviewRenderingTests
{
    [Fact]
    public void EmptyFlagsSaysNotBadNeverGoodAndIncompleteIsNotFailed()
    {
        var report = (ReportView)Create(typeof(ReportView));
        report = report with { Summary = report.Summary with
        {
            Notice = "No red flags means only 'not bad', never 'good'.",
            Flags = [], Incomplete = report.Summary.Incomplete with { RequiredCases = 7, AffectedWords = 7 }
        } };
        var text = TrialReviewTextRenderer.Render(new AvailableTrialResult(report));
        Assert.StartsWith("No red flags observed.", text, StringComparison.Ordinal);
        Assert.Contains("not bad", text, StringComparison.Ordinal);
        Assert.Contains("Incomplete: 7", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Failed", text, StringComparison.OrdinalIgnoreCase);
        Assert.True(text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length <= 24);
    }

    [Fact]
    public void ParserUnavailableFreshnessStaysOnOneLineWithinTwentyFourLinesAndNamesTheProbedPaths()
    {
        var report = (ReportView)Create(typeof(ReportView));
        var detail = "The parser is unavailable. Probed: /a/pangloss (missing); /b/pangloss (missing). Install it.";
        var text = TrialReviewTextRenderer.Render(new AvailableTrialResult(report with
        {
            Summary = report.Summary with { Flags = [] },
            Freshness = new Freshness(FreshnessRelation.Unknown, ["parser-unavailable"]) { Detail = detail }
        }));
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.True(lines.Length <= 24, text);
        Assert.Contains("Freshness: parser-unavailable \u2014 " + detail, lines);
        Assert.Contains("/a/pangloss", text, StringComparison.Ordinal);
    }

    [Fact]
    public void GainsShowAttestedAndGeneratedSeparatelyWithTheSizeDeltaAndGate()
    {
        var report = (ReportView)Create(typeof(ReportView));
        var size = GrammarSizeDelta.None with { Entries = 40, Variants = 6 };
        var gains = GainSummary.Create(95, 924, size, new GainGatePolicy(GainGateMode.Hold, 1.5), incomplete: false);
        var text = TrialReviewTextRenderer.Render(new AvailableTrialResult(report with
            { Summary = report.Summary with { Flags = [], Gains = gains } }));
        Assert.Contains("Attested gained: 95; generated gained: 924", text, StringComparison.Ordinal);
        Assert.Contains("Grammar size delta: 46 objects (entries 40", text, StringComparison.Ordinal);
        Assert.Contains("gain gate hold: WithinThreshold", text, StringComparison.Ordinal);
        var held = GainSummary.Create(1, 0, size, new GainGatePolicy(GainGateMode.Hold, 1.5), incomplete: false);
        var heldText = TrialReviewTextRenderer.Render(new AvailableTrialResult(report with
            { Summary = report.Summary with { Flags = [], Gains = held } }));
        Assert.Contains("HOLD (Autonomous Apply reads this through a declared gate)", heldText, StringComparison.Ordinal);

        var detailedSize = GrammarSizeDelta.None with { AdhocProhibitions = 5, Slots = 2, Templates = 1 };
        var detailedGains = GainSummary.Create(1, 0, detailedSize, new GainGatePolicy(GainGateMode.Advisory, 1.5), incomplete: false);
        var detailedText = TrialReviewTextRenderer.Render(new AvailableTrialResult(report with
            { Summary = report.Summary with { Flags = [], Gains = detailedGains } }));
        Assert.Contains("Grammar size delta: 8 objects (", detailedText, StringComparison.Ordinal);
        Assert.Contains("ad hoc prohibitions 5, slots 2, templates 1", detailedText, StringComparison.Ordinal);
    }

    private static ShadowedAlternate Row(string tier, string form, string by, params string[] reasons) =>
        new(tier, "entry", "eA", form, [by], reasons, ["g-" + form], tier == "definite" ? ["g-" + form] : []);

    [Fact]
    public void ShadowedAlternatesShowDefiniteAsAWarningAndMaybeAsASofterNote()
    {
        var report = (ReportView)Create(typeof(ReportView));
        var shadowed = new ShadowedAlternatesReport(true,
            [Row("definite", "ba", "bal", "unconstrained_earlier"), Row("maybe", "bo", "bu", "lhs_subsumption_undecided")],
            [new DeadContinuationAlternate("definite", "eB", "tal", ["environment_needs_neighbour"], ["required_mpr VC-B"], ["g-tal"])]);

        var text = TrialReviewTextRenderer.Render(new AvailableTrialResult(report with
            { Summary = report.Summary with { Flags = [], ShadowedAlternates = shadowed } }));

        Assert.Contains("Warning: 1 shadowed alternate can never be selected: entry eA 'ba' is shadowed by 'bal' (unconstrained_earlier)", text, StringComparison.Ordinal);
        Assert.Contains("Note: 1 alternate may be shadowed (PanGloss could not prove it): entry eA 'bo' behind 'bu' (lhs_subsumption_undecided)", text, StringComparison.Ordinal);
        Assert.Contains("Warning: 1 alternate is selected but rejected by every following affix: entry eB 'tal' (required_mpr VC-B)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("not checked", text, StringComparison.Ordinal);
    }

    [Fact]
    public void GateWarnsAboutUnregisteredAndUnreadableReviewWordSets()
    {
        var report = (ReportView)Create(typeof(ReportView));
        var gate = new TrialGate(TrialGateState.Green, null, 0, [], [], [])
        {
            UnlistedWordSets = ["parked"],
            UnregisteredWordSets = ["SharedSettings/extra.jsonl"],
            UnreadableWordSets = [new UnreadableWordSet("bad", "SharedSettings/bad.jsonl", "missing schema")],
        };

        var text = TrialReviewTextRenderer.Render(new AvailableTrialResult(report with
        {
            Summary = report.Summary with { Flags = [] },
            Gate = gate,
        }));

        Assert.Contains("Warning: review word set(s) omitted from [gate] word-sets (skipped by this Trial): parked", text, StringComparison.Ordinal);
        Assert.Contains("Warning: unregistered review word set file(s) in SharedSettings (not in motif.toml): SharedSettings/extra.jsonl", text, StringComparison.Ordinal);
        Assert.Contains("Warning: unreadable review word set(s): bad (SharedSettings/bad.jsonl): missing schema", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ANoShadowedAlternatesReportPrintsNothing()
    {
        var report = (ReportView)Create(typeof(ReportView));
        var empty = new ShadowedAlternatesReport(true, [], []);
        var clean = TrialReviewTextRenderer.Render(new AvailableTrialResult(report with
            { Summary = report.Summary with { Flags = [], ShadowedAlternates = empty } }));
        Assert.DoesNotContain("hadowed", clean, StringComparison.Ordinal);

    }

    [Fact]
    public void GdrSyncFindingsAreAdvisoryLinesAndAnInSyncCheckPrintsNothing()
    {
        var report = (ReportView)Create(typeof(ReportView));
        var finding = new SIL.Motif.Contract.Responses.GdrSyncFinding("guide.object-uncovered", "2 of 2 Phonological rules have no Guide section.",
            null, null, "Phonological rule", 2, []);
        var counts = new SIL.Motif.Contract.Responses.GdrSyncCounts(0, 0, 0, 0, 0, []);
        var dirty = new SIL.Motif.Contract.Responses.GdrCheckResponse(true, false, [], [finding], counts);
        var text = TrialReviewTextRenderer.Render(new AvailableTrialResult(report with
            { Summary = report.Summary with { Flags = [], GdrSync = dirty } }));
        Assert.Contains("Guide check (advisory, incomplete until fixed): 2 of 2 Phonological rules have no Guide section.", text, StringComparison.Ordinal);
        var clean = TrialReviewTextRenderer.Render(new AvailableTrialResult(report with
            { Summary = report.Summary with { Flags = [], GdrSync = dirty with { InSync = true, Findings = [] } } }));
        Assert.DoesNotContain("Guide check", clean, StringComparison.Ordinal);
    }

    [Fact]
    public void AGuideFindingNamesItsFirstTenWordsAfterItsCount()
    {
        var report = (ReportView)Create(typeof(ReportView));
        string[] words = [.. Enumerable.Range(1, 12).Select(number => $"zzword{number:00}")];
        var finding = new SIL.Motif.Contract.Responses.GdrSyncFinding("guide.example-stops-parsing",
            "12 example word(s) stop parsing with this change.", "GDR-1", "Examples", null, 12, words);
        var counts = new SIL.Motif.Contract.Responses.GdrSyncCounts(1, 1, 0, 12, 12, []);
        var dirty = new SIL.Motif.Contract.Responses.GdrCheckResponse(true, false, [], [finding], counts);

        var text = TrialReviewTextRenderer.Render(new AvailableTrialResult(report with
            { Summary = report.Summary with { Flags = [], GdrSync = dirty } }));

        Assert.Contains("zzword01, zzword02", text, StringComparison.Ordinal);
        Assert.Contains("zzword10", text, StringComparison.Ordinal);
        Assert.DoesNotContain("zzword11", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ATrialPrintsOneAdvisoryLinePerTouchedClaimEvenWhenTheGuideIsInSync()
    {
        var report = (ReportView)Create(typeof(ReportView));
        var counts = new SIL.Motif.Contract.Responses.GdrSyncCounts(0, 0, 0, 0, 0, []);
        var touch = new SIL.Motif.Contract.Responses.GdrClaimTouch("pl-s", "GDR-7", "Plural", 2, ["cats", "dogs"],
            "Guide GDR-7, Plural claim pl-s: 2 changed word(s) match its words (cats, dogs); counts: motif guide check --claims --at PROP-1");
        var check = new SIL.Motif.Contract.Responses.GdrCheckResponse(true, true, [], [], counts) { ClaimsTouched = [touch], ClaimsTouchedMore = 2 };
        var text = TrialReviewTextRenderer.Render(new AvailableTrialResult(report with { Summary = report.Summary with { Flags = [], GdrSync = check } }));
        Assert.Contains("Guide claim (advisory): Guide GDR-7, Plural claim pl-s: 2 changed word(s) match its words (cats, dogs)", text, StringComparison.Ordinal);
        Assert.Contains("Guide claim (advisory): 2 more claim(s) touched", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Guide check", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ExplicitTraceShowsNodesAndContinuationWithoutRawCost()
    {
        var report = (ReportView)Create(typeof(ReportView));
        var trace = new TracePage("trace", "report", "case", Side.After, TraceOrigin.DiagnosticRerun,
            "parser", "grammar", "scope", "schema", "complete", false, "capture-limit", ReadingAgreement.Different,
            [new TraceNode("1", null, "rule", "A rule", "reason", [], null)], "next", []);
        var text = TrialReviewTextRenderer.Render(new AvailableTrialResult(report with { Trace = trace }));
        Assert.Contains("A rule", text, StringComparison.Ordinal);
        Assert.Contains("Next cursor: next", text, StringComparison.Ordinal);
        Assert.Contains("truncated", text, StringComparison.Ordinal);
        Assert.Contains("differ", text, StringComparison.Ordinal);
        Assert.DoesNotContain("elapsed", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FailurePositionExcerptIsLabeledInText()
    {
        var report = (ReportView)Create(typeof(ReportView));
        var word = (WordRow)Create(typeof(WordRow));
        var token = new TokenRow("case", "word", "position", 1, "source [excerpt]", word.Before, word.After, []);
        word = word with { SamplePositions = [token], SamplePositionsTotal = 7 };
        var section = (SectionView)Create(typeof(SectionView));
        var group = new CauseGroup("coverage", 1, "forms", [word], 0,
            new ReadTarget(TargetKind.Resource, "memberships", "motif://memberships", null, null));
        var text = TrialReviewTextRenderer.Render(new AvailableTrialResult(report with
        {
            Sections = [section with { Groups = [group] }]
        }));
        Assert.Contains("7 positions: position source [excerpt]", text, StringComparison.Ordinal);
    }

    [Fact]
    public void WordDetailRendersReadingsExpectationsAndContinuation()
    {
        var report = (ReportView)Create(typeof(ReportView));
        var row = (WordRow)Create(typeof(WordRow));
        row = row with { Before = row.Before with { ApprovedUnknown = 1 }, After = row.After with { ApprovedUnknown = 1 } };
        var reading = new ReadingRow("reading-id", Side.Before, IdentityState.Exact,
            [new Morph("form-id", "msa-id", [], "cat", "gloss")], true, ["approved"], ["source"]);
        var expectation = new ExpectationRow("approved", ExpectationAssertion.CorrectReading, ReferenceAuthority.Human,
            "actor", "revision", "reading-id", ["source"], ExpectationOutcome.Matched, ExpectationOutcome.Missing);
        ReviewPage Page(string section, IReadOnlyList<ReviewRow> items, string? cursor = null) =>
            new(section, "filter", "rows", items.Count, items.Count, items.Count, 10, cursor, ListAvailability.Complete, items);
        var word = new WordView(row, Page("memberships", []), Page("expectations", [expectation]),
            Page("readings", [reading], "next"), Page("sources", [new SourceRow("source", "citation", "line", null, false, "actor")]), null);
        var result = new AvailableTrialResult(report with { Word = word });
        var text = TrialReviewTextRenderer.Render(result);
        Assert.Contains("reading-id", text, StringComparison.Ordinal);
        Assert.Contains("form-id", text, StringComparison.Ordinal);
        Assert.Contains("Matched before; Missing after", text, StringComparison.Ordinal);
        Assert.Contains("unknown 1", text, StringComparison.Ordinal);
        Assert.Contains("actor", text, StringComparison.Ordinal);
        Assert.Contains("citation", text, StringComparison.Ordinal);
        Assert.Contains("readings next cursor: next", text, StringComparison.Ordinal);
        Assert.Contains("reading-id", System.Text.Json.JsonSerializer.Serialize<ReviewRow>(reading, ReviewJson.Options), StringComparison.Ordinal);
    }

    [Fact]
    public void NegativeCountsRenderRejectedAndStillAcceptedWordsOnlyWhenPositive()
    {
        var report = (ReportView)Create(typeof(ReportView));
        var populated = report with
        {
            Summary = report.Summary with
            {
                Flags = [],
                Negatives = new NegativeSummary(1, 0, 1, 0)
                {
                    NewlyRejectedWords = 2,
                    NewlyRejected = ["bad1", "bad2"],
                    AlreadyAccepted = ["still1"],
                },
            },
        };
        var text = TrialReviewTextRenderer.Render(new AvailableTrialResult(populated));
        Assert.Contains("Newly rejected negatives (stopped parsing): 2 (bad1, bad2)", text, StringComparison.Ordinal);
        Assert.Contains("Still-accepted negatives (parsed before and after): 1 (still1)", text, StringComparison.Ordinal);

        var quiet = report with
        {
            Summary = report.Summary with
            {
                Flags = [],
                Negatives = new NegativeSummary(1, 0, 0, 0) { NewlyRejectedWords = 0 },
            },
        };
        var quietText = TrialReviewTextRenderer.Render(new AvailableTrialResult(quiet));
        Assert.DoesNotContain("Newly rejected negatives", quietText, StringComparison.Ordinal);
        Assert.DoesNotContain("Still-accepted negatives", quietText, StringComparison.Ordinal);
    }

    [Fact]
    public void RendersFeatureChangesAndUntrackedDeclaredWordsOnlyWhenPresent()
    {
        var report = (ReportView)Create(typeof(ReportView));
        var plain = TrialReviewTextRenderer.Render(new AvailableTrialResult(report));
        Assert.DoesNotContain("Feature changes:", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("in no kept word set", plain, StringComparison.Ordinal);

        var alerts = new System.Text.Json.Nodes.JsonObject
        {
            ["status"] = "available",
            ["featureChanges"] = new System.Text.Json.Nodes.JsonArray(
                new System.Text.Json.Nodes.JsonObject
                {
                    ["morpheme"] = "-di (past)",
                    ["feature"] = "copular past",
                    ["value"] = "none",
                    ["change"] = "removed",
                    ["count"] = 2,
                    ["exampleWord"] = "gittin",
                },
                new System.Text.Json.Nodes.JsonObject
                {
                    ["morpheme"] = "-l (passive)",
                    ["feature"] = "open to passive",
                    ["value"] = "yes",
                    ["change"] = "added",
                    ["count"] = 1,
                    ["exampleWord"] = "yapildi",
                }),
        };
        var withChanges = TrialReviewTextRenderer.Render(new AvailableTrialResult(report with
        {
            Summary = report.Summary with
            {
                Flags = [],
                Wordforms = report.Summary.Wordforms with
                {
                    DeclaredOnly = new DeclaredOnlySummary(2, 2, 2),
                    UntrackedDeclaredWords = ["alpha", "beta"],
                },
            },
        })
        { Alerts = alerts });

        Assert.Contains("Feature changes:", withChanges, StringComparison.Ordinal);
        Assert.Contains("  -di (past): copular past = none removed (2 readings, e.g. gittin)", withChanges, StringComparison.Ordinal);
        Assert.Contains("  -l (passive): open to passive = yes added (1 reading, e.g. yapildi)", withChanges, StringComparison.Ordinal);
        Assert.Contains("Warning: 2 declared words are in no kept word set and will drop out of later Trials: alpha, beta",
            withChanges, StringComparison.Ordinal);
    }

    [Fact]
    public void RendersUnlistedWordSetsWarningOnlyWhenPresent()
    {
        var report = (ReportView)Create(typeof(ReportView));
        var plainGate = new TrialGate(TrialGateState.Green, null, 0, [], [], []);
        var plain = TrialReviewTextRenderer.Render(new AvailableTrialResult(report with { Gate = plainGate }));
        Assert.DoesNotContain("omitted from [gate] word-sets", plain, StringComparison.Ordinal);

        var withUnlisted = TrialReviewTextRenderer.Render(new AvailableTrialResult(report with
        {
            Gate = plainGate with { UnlistedWordSets = ["alpha-set", "zeta-set"] },
        }));
        Assert.Contains("Gate: green", withUnlisted, StringComparison.Ordinal);
        Assert.Contains("Warning: review word set(s) omitted from [gate] word-sets (skipped by this Trial): alpha-set, zeta-set",
            withUnlisted, StringComparison.Ordinal);
    }

    [Fact]
    public void RendersParseReuseCountsAndRefusalReasonForBothSides()
    {
        var report = (ReportView)Create(typeof(ReportView));
        var withReuse = report with
        {
            Summary = report.Summary with
            {
                ParseReuse = new ParseReuseSummary(
                    Before: new SideReuseCounts(120, 30) { ReuseRefusedReason = "parser version changed" },
                    After: new SideReuseCounts(90, 60)),
            },
        };
        var rendered = TrialReviewTextRenderer.Render(new AvailableTrialResult(withReuse));
        Assert.Contains("Parse reuse: before 120 reused, 30 parsed (parser version changed); after 90 reused, 60 parsed.",
            rendered, StringComparison.Ordinal);
    }

    private static object Create(Type type)
    {
        if (type == typeof(BaselineToken)) return new BaselineToken("project", "sha256:" + new string('a', 64), "v1",
            "2026-01-01T00:00:00Z", "sha256:" + new string('b', 64));
        if (type == typeof(string)) return "test";
        if (type == typeof(long)) return 1L;
        if (type == typeof(int)) return 1;
        if (type == typeof(double)) return 1d;
        if (type == typeof(bool)) return false;
        if (type.IsEnum) return Enum.GetValues(type).GetValue(0)!;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
            return Array.CreateInstance(type.GetGenericArguments()[0], 0);
        if (type == typeof(ReadTarget)) return new ReadTarget(TargetKind.Resource, "test", "motif://test", null, null);
        if (type == typeof(EvidencePin)) return Create(typeof(SetEvidencePin));
        if (type == typeof(FlagFacts) || type == typeof(ParserWorkChange)) return new ParserWorkChange();
        var constructor = type.GetConstructors().Single();
        return constructor.Invoke(constructor.GetParameters().Select(parameter =>
            Nullable.GetUnderlyingType(parameter.ParameterType) is not null ||
            new NullabilityInfoContext().Create(parameter).ReadState == NullabilityState.Nullable
                ? null : Create(parameter.ParameterType)).ToArray());
    }
}
