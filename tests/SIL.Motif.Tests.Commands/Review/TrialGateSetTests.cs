using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

public sealed partial class TrialReadingDeltaTests
{
    private static readonly TrialExpectations CapsOnly = new(MaxDoubled: 10);

    private static string PublishWithLosses(string project, string[] losses, params ProposalCompareExports.FormSpec[] forms)
    {
        var id = "";
        Change(project, (database, located) =>
        {
            id = ProposalCompareExports.AddTrial(database, located, forms, expectedLosses: losses);
            ProposalCompareExports.RecordCurrentBaseline(database, located);
        });
        return id;
    }

    private static string PublishWithGoldDoubled(string project, string[] queued, params ProposalCompareExports.FormSpec[] forms)
    {
        var id = "";
        Change(project, (database, located) =>
        {
            id = ProposalCompareExports.AddTrial(database, located, forms, expectedGoldDoubled: queued);
            ProposalCompareExports.RecordCurrentBaseline(database, located);
        });
        return id;
    }

    private static string PublishWithSiblings(string project, string[] siblings, string[] losses, params ProposalCompareExports.FormSpec[] forms)
    {
        var id = "";
        Change(project, (database, located) =>
        {
            id = ProposalCompareExports.AddTrial(database, located, forms, siblings: siblings, expectedLosses: losses);
            ProposalCompareExports.RecordCurrentBaseline(database, located);
        });
        return id;
    }

    // A hand-built delta: Readings are the numbered signatures; the class matches the builder's choice.
    private static ReadingDeltaForm Delta(string word, int[] before, int[] after)
    {
        var retired = before.Except(after).Select(number => (ProposalCompareExports.Signature(number), 1L)).ToArray();
        var added = after.Except(before).Select(number => (ProposalCompareExports.Signature(number), 1L)).ToArray();
        var classes = new HashSet<string>(StringComparer.Ordinal);
        if (before.Length > 0 && after.Length == 0) classes.Add(ReadingDeltaClasses.Lost);
        else if (before.Length > 0 && !before.Intersect(after).Any()) classes.Add(ReadingDeltaClasses.Changed);
        return new ReadingDeltaForm(word, word, before.Length, after.Length, retired, added, classes);
    }

    private static ReadingExpectationResult CheckCaps(string project, string proposal, ManifestOptions? options = null,
        string? receipt = null, string? drafts = null) =>
        TrialReadingDelta.Check(new ReadTrialDeltaRequest(project, ProposalId: proposal), CapsOnly, options, receipt, drafts).Value!.Expectations!;

    [Theory]
    [InlineData("regression", "lost", "lost")]
    [InlineData("negative", "newly-parsing", "newly-parsing")]
    [InlineData("regression", "changed", "changed")]
    [InlineData("regression", "partial", "partial-loss")]
    [InlineData("negative", "reading-added", "reading-added")]
    [InlineData("control", "reading-added", "reading-added")]
    [InlineData("control", "reading-retired", "reading-retired")]
    public void EachRoleFailingAloneMakesTheStateGateFailedNamesTheWordAndWritesNoReceipt(string role, string setup, string kind)
    {
        using var fixture = new ReviewAcceptanceFixture();
        var bad = setup switch
        {
            "lost" => Form("bad", [1], []),
            "newly-parsing" => Form("bad", [], [2]),
            "changed" => Form("bad", [3], [4]),
            "partial" => Form("bad", [3, 4], [3]),
            "reading-added" => Form("bad", [3], [3, 4]),
            _ => Form("bad", [3, 4], [3]),
        };
        DeclareGate(fixture.Project, ("clean", "regression", ["fine"]), ("probe", role, ["bad", "fine"]));
        var proposal = Publish(fixture.Project, Form("fine", [8], [8]), bad);
        var receipt = Path.Combine(fixture.Root, "receipt.json");

        var held = CheckCaps(fixture.Project, proposal, receipt: receipt);

        Assert.Equal(ReadingExpectationStates.GateFailed, held.State);
        Assert.Equal("green", held.Sets.Single(set => set.Id == "clean").State);
        var probe = held.Sets.Single(set => set.Id == "probe");
        Assert.Equal("failed", probe.State);
        var finding = Assert.Single(probe.Findings, item => item.Blocks && item.Kind == kind);
        Assert.Equal(["bad"], finding.Words);
        Assert.Contains("probe", held.Reason);
        Assert.Contains("bad", held.Reason);
        Assert.False(File.Exists(receipt));
    }

    [Fact]
    public void AGoldWordThatGainsAnUnapprovedReadingFailsTheGateUnlessWaivedAndShowsTheClassInTheDelta()
    {
        using var fixture = new ReviewAcceptanceFixture();
        DeclareGate(fixture.Project, ("gold", "regression", ["twice", "same"]));
        var proposal = Publish(fixture.Project, Form("twice", [3], [3, 4]), Form("same", [8], [8]), Form("loose", [5], [5, 6]));

        var failed = TrialReadingDelta.Check(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal), CapsOnly).Value!;

        Assert.Equal(ReadingExpectationStates.GateFailed, failed.Expectations!.State);
        var finding = Assert.Single(failed.Expectations.Sets.Single().Findings, item => item.Blocks && item.Kind == "new-competing-parse");
        Assert.Equal(["twice"], finding.Words);
        Assert.Contains("--expect-gold-doubled", failed.Expectations.Reason);
        Assert.Equal(1, failed.Counts.NewCompetingParse);
        var delta = Assert.Single(failed.Classes, item => item.Class == "new-competing-parse");
        Assert.Equal(["twice"], delta.Rows.Select(row => row.Word));

        var waived = TrialReadingDelta.Check(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal),
            CapsOnly with { GoldDoubledRows = ["twice\tthe new suffix doubles it on purpose"] }).Value!;

        Assert.Equal(ReadingExpectationStates.Green, waived.Expectations!.State);
        Assert.Contains(waived.Expectations.Sets.Single().Findings, item => !item.Blocks && item.Kind == "new-competing-parse-waived");
    }

    [Fact]
    public void AnUnusedWaiverIsReportedAndDoesNotBlockAndAReceiptListsTheWaivedWordsWithReasons()
    {
        using var fixture = new ReviewAcceptanceFixture();
        DeclareGate(fixture.Project, ("gold", "regression", ["twice", "same"]));
        var proposal = Publish(fixture.Project, Form("twice", [3], [3, 4]), Form("same", [8], [8]));
        var receipt = Path.Combine(fixture.Root, "receipt.json");
        var waivers = CapsOnly with { GoldDoubledRows = ["twice\tdoubles on purpose", "same\tnever doubles"] };

        var green = TrialReadingDelta.Check(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal), waivers,
            receiptPath: receipt).Value!;

        Assert.Equal(ReadingExpectationStates.Green, green.Expectations!.State);
        Assert.Equal(["twice"], green.Expectations.GoldDoubled!.Waived);
        Assert.Equal(["same"], green.Expectations.GoldDoubled.Unused);
        var written = System.Text.Json.JsonSerializer.Deserialize<TrialReceipt>(File.ReadAllText(receipt), SIL.Motif.Contract.MotifJson.CreateOptions())!;
        Assert.Equal(["twice\tdoubles on purpose"], written.WaivedGoldDoubled);
    }

    [Fact]
    public void AGoldWordThatGainsItsFirstParseDoesNotBlock()
    {
        using var fixture = new ReviewAcceptanceFixture();
        DeclareGate(fixture.Project, ("gold", "regression", ["fresh", "same"]));
        var proposal = Publish(fixture.Project, Form("fresh", [], [3, 4]), Form("same", [8], [8]));

        var delta = TrialReadingDelta.Check(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal), CapsOnly).Value!;

        Assert.Equal(0, delta.Counts.NewCompetingParse);
        Assert.Equal(ReadingExpectationStates.Green, delta.Expectations!.State);
    }

    [Fact]
    public void QueuedAndDeltaTimeWaiversMergeAndTheDeltaTimeReasonWins()
    {
        using var fixture = new ReviewAcceptanceFixture();
        DeclareGate(fixture.Project, ("gold", "regression", ["twice", "thrice"]));
        var proposal = PublishWithGoldDoubled(fixture.Project, ["twice\tqueued reason", "thrice\tqueued thrice"],
            Form("twice", [3], [3, 4]), Form("thrice", [5], [5, 6]));
        var receipt = Path.Combine(fixture.Root, "merged.json");

        var delta = TrialReadingDelta.Check(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal),
            CapsOnly with { GoldDoubledRows = ["twice\tdelta reason"] }, receiptPath: receipt).Value!;

        Assert.Equal(ReadingExpectationStates.Green, delta.Expectations!.State);
        Assert.Equal(["thrice", "twice"], delta.Expectations.GoldDoubled!.Waived);
        var written = System.Text.Json.JsonSerializer.Deserialize<TrialReceipt>(File.ReadAllText(receipt), SIL.Motif.Contract.MotifJson.CreateOptions())!;
        Assert.Equal(["thrice\tqueued thrice", "twice\tdelta reason"], written.WaivedGoldDoubled.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AnUnreadableQueuedWaiverMakesTheDeltaUnmeasuredAndSaysWhy()
    {
        using var fixture = new ReviewAcceptanceFixture();
        DeclareGate(fixture.Project, ("gold", "regression", ["twice"]));
        var proposal = PublishWithGoldDoubled(fixture.Project, ["twice"], Form("twice", [3], [3, 4]));

        var delta = TrialReadingDelta.Check(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal), CapsOnly).Value!;

        Assert.Equal(ReadingExpectationStates.Unmeasured, delta.Expectations!.State);
        Assert.Contains("queued gold-doubled waivers are unreadable", delta.Expectations.Reason);
    }

    [Fact]
    public void AWaiverMatchesTheWordExactlyAndACaseVariantDoesNotWaiveIt()
    {
        using var fixture = new ReviewAcceptanceFixture();
        DeclareGate(fixture.Project, ("gold", "regression", ["twice"]));
        var proposal = Publish(fixture.Project, Form("twice", [3], [3, 4]));

        var delta = TrialReadingDelta.Check(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal),
            CapsOnly with { GoldDoubledRows = ["Twice\tcase variant"] }).Value!;

        Assert.Equal(ReadingExpectationStates.GateFailed, delta.Expectations!.State);
        Assert.Empty(delta.Expectations.GoldDoubled!.Waived);
        Assert.Equal(["Twice"], delta.Expectations.GoldDoubled.Unused);
    }

    [Fact]
    public void AGoldWordThatRetiresAReadingAndAddsTwoIsAPartialLossNotAGoldDouble()
    {
        using var fixture = new ReviewAcceptanceFixture();
        DeclareGate(fixture.Project, ("gold", "regression", ["more"]));
        var proposal = Publish(fixture.Project, Form("more", [3, 4], [3, 5, 6]));

        var delta = TrialReadingDelta.Check(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal), CapsOnly).Value!;

        Assert.Equal(0, delta.Counts.NewCompetingParse);
        Assert.DoesNotContain(delta.Expectations!.Sets.SelectMany(set => set.Findings), item => item.Kind == "new-competing-parse");
    }

    [Fact]
    public void ASampledSiblingThatGainsAReadingDoesNotBlockTheGate()
    {
        using var fixture = new ReviewAcceptanceFixture();
        DeclareGate(fixture.Project, ("gold", "regression", ["same"]));
        var proposal = PublishWithSiblings(fixture.Project, ["sib"], [], Form("same", [8], [8]), Form("sib", [3], [3, 4]));

        var delta = TrialReadingDelta.Check(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal), CapsOnly).Value!;

        Assert.Equal(0, delta.Counts.NewCompetingParse);
        Assert.Equal(ReadingExpectationStates.Green, delta.Expectations!.State);
    }

    [Fact]
    public void AGoldWordNotInAnyGoldSetIsNotFlaggedAndAWaiverWithoutAReasonIsRefused()
    {
        using var fixture = new ReviewAcceptanceFixture();
        DeclareGate(fixture.Project, ("gold", "regression", ["same"]));
        var proposal = Publish(fixture.Project, Form("same", [8], [8]), Form("loose", [5], [5, 6]));

        var delta = TrialReadingDelta.Check(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal), CapsOnly).Value!;
        Assert.Equal(0, delta.Counts.NewCompetingParse);

        var refused = TrialReadingDelta.Check(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal),
            CapsOnly with { GoldDoubledRows = ["loose"] });
        Assert.Null(refused.Value);
    }

    [Fact]
    public void ANegativeThatStoppedParsingIsAnImprovementAndDoesNotFailItsSet()
    {
        using var fixture = new ReviewAcceptanceFixture();
        DeclareGate(fixture.Project, ("neg", "negative", ["bad"]));
        var proposal = Publish(fixture.Project, Form("bad", [2], []), Form("fine", [8], [8]));

        var held = CheckCaps(fixture.Project, proposal);

        Assert.Equal("green", held.Sets.Single().State);
    }

    [Fact]
    public void ADeclaredIntendedLossWaivesExactlyItsWordAndTheRestStillFailTheSet()
    {
        using var fixture = new ReviewAcceptanceFixture();
        DeclareGate(fixture.Project, ("gold", "regression", ["g", "h", "same"]));
        var one = PublishWithLosses(fixture.Project, ["g", "never-lost"], Form("g", [1], []), Form("h", [2], []), Form("same", [8], [8]));

        var held = CheckCaps(fixture.Project, one);

        Assert.Equal(ReadingExpectationStates.GateFailed, held.State);
        var set = held.Sets.Single();
        Assert.Equal(["h"], set.Findings.Single(item => item.Kind == "lost").Words);
        Assert.Equal(["g"], set.Findings.Single(item => item.Kind == "lost-waived").Words);
        Assert.Equal(["g"], held.IntendedLosses!.Waived);
        Assert.Equal(["never-lost"], held.IntendedLosses.Unused);

        using var both = new ReviewAcceptanceFixture();
        DeclareGate(both.Project, ("gold", "regression", ["g", "h", "same"]));
        var two = PublishWithLosses(both.Project, ["g", "h"], Form("g", [1], []), Form("h", [2], []), Form("same", [8], [8]));
        var receipt = Path.Combine(both.Root, "receipt.json");

        var green = TrialReadingDelta.Check(new ReadTrialDeltaRequest(both.Project, ProposalId: two), CapsOnly, receiptPath: receipt).Value!;

        Assert.Equal(ReadingExpectationStates.Green, green.Expectations!.State);
        Assert.Equal(["g", "h"], green.Expectations.IntendedLosses!.Waived);
        var written = System.Text.Json.JsonSerializer.Deserialize<TrialReceipt>(File.ReadAllText(receipt), SIL.Motif.Contract.MotifJson.CreateOptions())!;
        Assert.Equal(["g", "h"], written.WaivedLosses);
        Assert.Equal("green", Assert.Single(written.Sets).State);
    }

    [Fact]
    public void DraftManifestsForASwapAreOfferedAndPassedBackMakeTheStateGreenWithAReceipt()
    {
        using var fixture = new ReviewAcceptanceFixture();
        DeclareGate(fixture.Project, ("gold", "regression", ["swap", "same"]));
        var proposal = Publish(fixture.Project, Form("swap", [3], [4]), Form("same", [8], [8]));
        var directory = Path.Combine(fixture.Root, "drafts");

        var held = CheckCaps(fixture.Project, proposal, drafts: directory);

        Assert.Equal(ReadingExpectationStates.GateFailed, held.State);
        Assert.Equal(["swap"], held.Sets.Single().Findings.Single(item => item.Kind == "changed").Words);
        var drafts = held.Drafts!;
        Assert.Equal(1, drafts.Retired.Rows);
        Assert.Equal(1, drafts.Added.Rows);
        var retired = Rows(directory, "draft-expect-retired.jsonl");
        var added = Rows(directory, "draft-expect-added.jsonl");
        var path = Path.Combine(fixture.Root, "receipt.json");

        var again = TrialReadingDelta.Check(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal),
            new TrialExpectations(retired, added), receiptPath: path, draftDirectory: directory).Value!;

        Assert.Equal(ReadingExpectationStates.Green, again.Expectations!.State);
        Assert.Null(again.Expectations.Drafts);
        Assert.NotNull(again.Receipt);
        Assert.True(File.Exists(Path.Combine(directory, "draft-expect-retired.jsonl")));
    }

    [Fact]
    public void NoDraftsAreOfferedWhenAnUnwaivedLossANegativeOrACapFailureIsPresent()
    {
        using var fixture = new ReviewAcceptanceFixture();
        DeclareGate(fixture.Project, ("gold", "regression", ["swap", "same"]), ("neg", "negative", ["bad"]));
        var proposal = Publish(fixture.Project, Form("swap", [3], [4]), Form("same", [8], [8]), Form("bad", [], [2]));
        var directory = Path.Combine(fixture.Root, "drafts");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "draft-expect-retired.jsonl"), "stale");

        var held = CheckCaps(fixture.Project, proposal, drafts: directory);

        Assert.Equal(ReadingExpectationStates.GateFailed, held.State);
        Assert.Null(held.Drafts);
        Assert.False(File.Exists(Path.Combine(directory, "draft-expect-retired.jsonl")));

        using var lostWord = new ReviewAcceptanceFixture();
        DeclareGate(lostWord.Project, ("gold", "regression", ["swap", "gone"]));
        var lostProposal = Publish(lostWord.Project, Form("swap", [3], [4]), Form("gone", [1], []));
        Assert.Null(CheckCaps(lostWord.Project, lostProposal, drafts: Path.Combine(lostWord.Root, "d")).Drafts);

        using var capped = new ReviewAcceptanceFixture();
        var doubled = Publish(capped.Project, Form("swap", [3], [4]), Form("dbl", [5], [5, 6]));
        var over = TrialReadingDelta.Check(new ReadTrialDeltaRequest(capped.Project, ProposalId: doubled),
            new TrialExpectations(MaxDoubled: 0), draftDirectory: Path.Combine(capped.Root, "d")).Value!.Expectations!;
        Assert.Null(over.Drafts);
    }

    [Fact]
    public void AReceiptIsStaleWhenTheDeclaredGateChangesAfterItWasWritten()
    {
        using var fixture = new ReviewAcceptanceFixture();
        DeclareGate(fixture.Project, ("gold", "regression", ["same"]));
        var proposal = Publish(fixture.Project, Form("same", [8], [8]), Form("other", [9], [9]));
        var path = Path.Combine(fixture.Root, "receipt.json");
        Assert.NotNull(TrialReadingDelta.Check(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal), CapsOnly, receiptPath: path).Value!.Receipt);
        Assert.Null(Verify(fixture.Project, proposal, path));

        DeclareGate(fixture.Project, ("gold", "regression", ["same", "other"]));

        var refusal = Verify(fixture.Project, proposal, path);
        Assert.Equal(RefusalCodes.ApplyReceiptStale, refusal?.Code);
        Assert.Contains("gate", refusal!.Message);

        DeclareGate(fixture.Project, ("gold", "regression", ["same"]));
        Assert.Null(Verify(fixture.Project, proposal, path));
        File.Delete(SIL.Motif.Host.Config.ProjectConfigurationReader.PathFor(
            new ProjectLocator(fixture.Project, Path.GetFileNameWithoutExtension(fixture.Project))));
        Assert.Equal(RefusalCodes.ApplyReceiptStale, Verify(fixture.Project, proposal, path)?.Code);
    }

    [Fact]
    public void ASelectionGateSetThatCannotBeReadMakesTheStateUnmeasuredWithTheReason()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var located = new ProjectLocator(fixture.Project, Path.GetFileNameWithoutExtension(fixture.Project));
        File.WriteAllText(SIL.Motif.Host.Config.ProjectConfigurationReader.PathFor(located),
            "[gate]\nword-sets = [\"picked\"]\n[[review-word-set]]\nid = \"picked\"\nname = \"p\"\nrole = \"regression\"\nselection = \"Picked\"\n");
        var proposal = Publish(fixture.Project, Form("same", [8], [8]));

        var missing = CheckCaps(fixture.Project, proposal);
        Assert.Equal(ReadingExpectationStates.Unmeasured, missing.State);
        Assert.Contains("Selection that no longer exists", missing.Reason);

        void Save(params string[] words) => Change(fixture.Project, (database, _) =>
        {
            var selections = new SIL.Motif.Worker.Store.NamedSelectionRepository(database);
            selections.SetDefault("Picked", [], words,
                new SelectionParsingLimits(SIL.Motif.Contract.Assess.ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null),
                selections.Get("Picked")?.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture));
        });
        Save("same");
        Assert.Equal(ReadingExpectationStates.Green, CheckCaps(fixture.Project, proposal).State);

        Save("same", "unmeasured-word");
        var short_ = CheckCaps(fixture.Project, proposal);
        Assert.Equal(ReadingExpectationStates.Unmeasured, short_.State);
        Assert.Equal(["unmeasured-word"], short_.Uncovered.Single(item => item.Set == "picked").Words);

        using var bare = new ReviewAcceptanceFixture();
        File.WriteAllText(SIL.Motif.Host.Config.ProjectConfigurationReader.PathFor(
            new ProjectLocator(bare.Project, Path.GetFileNameWithoutExtension(bare.Project))),
            "[gate]\nword-sets = [\"picked\"]\n[[review-word-set]]\nid = \"picked\"\nname = \"p\"\nrole = \"regression\"\nselection = \"Picked\"\n");
        string? problem = null;
        Change(bare.Project, (database, located) =>
        {
            new SIL.Motif.Worker.Store.NamedSelectionRepository(database).SetDefault("Picked", [], ["same"],
                new SelectionParsingLimits(SIL.Motif.Contract.Assess.ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null), null);
            problem = TrialCoverage.Resolve(database, located).Problem;
        });
        Assert.Contains("no current Baseline", problem);
    }

    [Fact]
    public void AnUnfinishedWordOfAGateSetStaysUnmeasuredNotGreen()
    {
        using var fixture = new ReviewAcceptanceFixture();
        DeclareGate(fixture.Project, ("gold", "regression", ["same", "unfinished"]));
        var proposal = Publish(fixture.Project, Form("same", [8], [8]),
            new ProposalCompareExports.FormSpec("unfinished", [1], [1], Dispatched: false));

        var held = CheckCaps(fixture.Project, proposal);

        Assert.Equal(ReadingExpectationStates.Unmeasured, held.State);
    }

    [Fact]
    public void ACaseOrNormalisationDifferenceIsOneWordUnlessTheProjectKeepsCase()
    {
        using var fixture = new ReviewAcceptanceFixture();
        DeclareGate(fixture.Project, ("gold", "regression", ["Ba", "café"]));
        var proposal = Publish(fixture.Project, Form("ba", [8], [8]), Form("café", [9], [9]));

        var folded = CheckCaps(fixture.Project, proposal);
        Assert.Equal(ReadingExpectationStates.Green, folded.State);

        var strict = CheckCaps(fixture.Project, proposal, new ManifestOptions(KeepCase: true));
        Assert.Equal(ReadingExpectationStates.Unmeasured, strict.State);
        Assert.Equal(["Ba"], strict.Uncovered.Single(item => item.Set == "gold").Words);
    }

    [Fact]
    public void CoverageComparesGreekFinalSigmaStrictlyWhenCaseIsKept()
    {
        IReadOnlySet<string> measured = new HashSet<string>(["σ"], TrialCoverage.Comparer(true));
        Assert.NotNull(TrialCoverage.Gap("s", ["ς"], measured, true));
        Assert.Null(TrialCoverage.Gap("s", ["σ"], measured, true));
    }

    [Fact]
    public void AJobInputThatCannotBeReadRefusesTheTrialInsteadOfReadingGreen()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = Publish(fixture.Project, Form("same", [8], [8]));
        Change(fixture.Project, (database, _) =>
        {
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE JobPayloads SET InputJson='{' WHERE JobId IN (SELECT JobId FROM Jobs WHERE Kind='trial');";
            command.ExecuteNonQuery();
        });

        var result = TrialReadingDelta.Check(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal), CapsOnly);

        Assert.False(result.Succeeded);
        // The unreadable input stops the Trial before any state exists, so it can never read green.
        Assert.Equal(RefusalCodes.TrialExportUnavailable, result.Refusal!.Code);
        Assert.Null(result.Value);
    }

    [Fact]
    public void ALostSiblingFailsTheGateIsNeverDraftedAndOnlyADeclaredLossWaivesIt()
    {
        using var fixture = new ReviewAcceptanceFixture();
        DeclareGate(fixture.Project, ("gold", "regression", ["same"]));
        var directory = Path.Combine(fixture.Root, "drafts");
        var proposal = PublishWithSiblings(fixture.Project, ["sib", "swap"], [], Form("same", [8], [8]), Form("sib", [1], []),
            Form("swap", [3], [4]));

        var held = CheckCaps(fixture.Project, proposal, drafts: directory);

        Assert.Equal(ReadingExpectationStates.GateFailed, held.State);
        var siblings = held.Sets.Single(set => set.Id == "siblings");
        Assert.Equal(["sib"], siblings.Findings.Single(item => item is { Kind: "lost", Blocks: true }).Words);
        Assert.Null(held.Drafts);
        Assert.False(File.Exists(Path.Combine(directory, "draft-expect-retired.jsonl")));

        using var waived = new ReviewAcceptanceFixture();
        DeclareGate(waived.Project, ("gold", "regression", ["same"]));
        var receipt = Path.Combine(waived.Root, "receipt.json");
        var accepted = PublishWithSiblings(waived.Project, ["sib"], ["sib"], Form("same", [8], [8]), Form("sib", [1], []));

        var green = CheckCaps(waived.Project, accepted, receipt: receipt);

        Assert.Equal(ReadingExpectationStates.Green, green.State);
        Assert.Equal(["sib"], green.IntendedLosses!.Waived);
        Assert.True(File.Exists(receipt));
    }

    [Fact]
    public void ASiblingOnlyLossFailsACapsOnlyTrialWithNoDeclaredGate()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = PublishWithSiblings(fixture.Project, ["sib", "ok"], [], Form("sib", [1], []), Form("ok", [2], [2]));

        var held = CheckCaps(fixture.Project, proposal);

        Assert.Equal(ReadingExpectationStates.GateFailed, held.State);
        Assert.Contains("sib", held.Reason);
    }

    [Fact]
    public void APartialLossOnAWordOutsideEverySetFailsUntilExpectRetiredNamesIt()
    {
        using var fixture = new ReviewAcceptanceFixture();
        DeclareGate(fixture.Project, ("gold", "regression", ["same"]));
        var proposal = Publish(fixture.Project, Form("same", [8], [8]), Form("other", [3, 4], [3]));

        var held = CheckCaps(fixture.Project, proposal);

        Assert.Equal(ReadingExpectationStates.GateFailed, held.State);
        var measured = held.Sets.Single(set => set.Id == "measured-words");
        Assert.Equal(["other"], measured.Findings.Single().Words);
    }

    [Fact]
    public void ADeclaredWordWithNoMeasuredFormIsNotSkippedAndAControlIsJudgedAsCoverageFoldsIt()
    {
        var gold = new ResolvedGateSet("gold", "regression", ["gone"]);
        var control = new ResolvedGateSet("ctl", "control", ["Ba"]);
        var forms = new[] { Delta("ba", [3, 4], [3]), Delta("BA", [3], [3, 5]) };

        var verdict = TrialGateVerdict.Judge(forms, [gold, control], [], false, false);

        var missing = verdict.Sets.Single(set => set.Id == "gold").Findings.Single(item => item.Kind == "unmeasured");
        Assert.True(missing.Blocks);
        Assert.Equal(["gone"], missing.Words);
        var kinds = verdict.Sets.Single(set => set.Id == "ctl").Findings.Select(item => item.Kind).Order().ToArray();
        Assert.Equal(["reading-added", "reading-retired"], kinds);
    }

    [Fact]
    public void AGoldWordOrSiblingThatIsAlsoANegativeAndStopsParsingIsALossNotARejection()
    {
        var rejected = new HashSet<string>(StringComparer.Ordinal) { ReadingDeltaClasses.Rejected };
        var forms = new[] { Delta("gold", [1], []) with { Classes = rejected }, Delta("sib", [2], []) with { Classes = rejected } };
        var sets = new[] { new ResolvedGateSet("gold", "regression", ["gold"]), new ResolvedGateSet("siblings", "reference", ["sib"]) };

        var failed = TrialGateVerdict.Judge(forms, sets, [], false, false);

        Assert.False(failed.Draftable);
        Assert.All(failed.Sets, set => Assert.Equal("failed", Assert.Single(set.Findings).Blocks ? set.State : "?"));
        Assert.All(failed.Sets, set => Assert.Equal("lost", Assert.Single(set.Findings).Kind));

        var waived = TrialGateVerdict.Judge(forms, sets, ["gold", "sib"], false, false);

        Assert.All(waived.Sets, set => Assert.Equal("green", set.State));
        Assert.Equal(["gold", "sib"], waived.Losses!.Waived);
    }

    [Fact]
    public void ThePartialLossReasonNamesTheFlagsThatAccountForIt()
    {
        var verdict = TrialGateVerdict.Judge([Delta("x", [3, 4], [3])], [new ResolvedGateSet("gold", "regression", ["x"])], [], false, false);

        var reason = TrialGateVerdict.Reason(verdict.Sets);

        Assert.Contains("--expect-retired", reason);
        Assert.Contains("--write-manifests", reason);
    }

    [Fact]
    public void AWaiverNamingANegativeAControlOrAChangedGoldWordWaivesNothing()
    {
        var sets = new[]
        {
            new ResolvedGateSet("gold", "regression", ["swap"]), new ResolvedGateSet("neg", "negative", ["bad"]),
            new ResolvedGateSet("ctl", "control", ["ctl"]),
        };
        var forms = new[] { Delta("swap", [3], [4]), Delta("bad", [], [2]), Delta("ctl", [3], [3, 4]) };

        var verdict = TrialGateVerdict.Judge(forms, sets, ["swap", "bad", "ctl"], false, false);

        Assert.Empty(verdict.Losses!.Waived);
        Assert.All(verdict.Sets, set => Assert.Equal("failed", set.State));
    }

    [Fact]
    public void ARunWhereNoGoldWordParsedBeforeWritesNoReceipt()
    {
        using var fixture = new ReviewAcceptanceFixture();
        DeclareGate(fixture.Project, ("gold", "regression", ["new"]));
        var proposal = Publish(fixture.Project, Form("new", [], [2]));
        var receipt = Path.Combine(fixture.Root, "receipt.json");

        var result = TrialReadingDelta.Check(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal), CapsOnly, receiptPath: receipt);

        Assert.False(File.Exists(receipt));
        Assert.Contains("No gold word parsed", result.Refusal!.Message);
    }
}
