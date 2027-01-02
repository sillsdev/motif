using SIL.LCModel.Infrastructure;
using SIL.LCModel;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class TrialGateHoldTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly IDisposable? _parser = FakeParser.WhenNonePinned();

    public void Dispose() => _parser?.Dispose();

    private static readonly string CanaryRemedyAfterTheProposal =
        TrialGateEvaluation.CanaryRemedy[TrialGateEvaluation.CanaryRemedy.IndexOf(" --scope", StringComparison.Ordinal)..];

    // A Trial answer writes the project and Proposal into its commands; this puts the placeholders back.
    private static string? Unwritten(string? reason) => reason is null ? null
        : Regex.Replace(reason, @"--project \S+\.fwdata \S+", "--project <fwdata> <proposalId>");

    private static ProposalCompareExports.FormSpec Word(string form, int[] before, int[] after) =>
        TrialReadingDeltaTests.Form(form, before, after);

    [Fact]
    public void AChangedCanaryWordIsNotGreenAndTheReasonSaysHowToGoOn()
    {
        var gate = GateOf([Word("kept", [1], [1]), Word("moved", [2], [2, 3])], canary: ["moved"]);

        Assert.Equal(TrialGateState.Unmeasured, gate.State);
        Assert.Contains("1 canary word(s) changed their analyses: moved.", gate.Reason, StringComparison.Ordinal);
        Assert.EndsWith(CanaryRemedyAfterTheProposal, gate.Reason!, StringComparison.Ordinal);
        Assert.DoesNotContain("<proposalId>", gate.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("fresh Trial", gate.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ManyChangedCanaryWordsAreCountedAndOnlyTheFirstFewNamed()
    {
        var words = Enumerable.Range(10, 8).Select(number => "w" + number).ToArray();

        var gate = GateOf([.. words.Select(word => Word(word, [1], [1, 2]))], canary: words);

        Assert.Contains("8 canary word(s) changed their analyses: w10, w11, w12, w13, w14 and 3 more",
            gate.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ACanaryWordThatCannotBeComparedIsNotGreen()
    {
        var gate = GateOf([Word("kept", [1], [1]), Unsigned("moved")], canary: ["moved"]);

        Assert.Equal(TrialGateState.Unmeasured, gate.State);
        Assert.Contains("1 canary word(s) could not be compared with their Baseline analyses: moved.", gate.Reason,
            StringComparison.Ordinal);
        Assert.EndsWith(CanaryRemedyAfterTheProposal, gate.Reason!, StringComparison.Ordinal);
        Assert.DoesNotContain("<proposalId>", gate.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ALossIsNamedFirstAndTheChangedCanaryWordStillFollows()
    {
        var gate = GateOf([Word("lost", [1], []), Word("moved", [2], [3])], canary: ["moved"]);

        Assert.Equal(TrialGateState.Loss, gate.State);
        Assert.Contains("1 canary word(s) changed their analyses: moved.", gate.Reason, StringComparison.Ordinal);
    }

    private static ProposalCompareExports.FormSpec Unsigned(string form) =>
        Word(form, [2], [2]) with { AfterReadingWithoutSignature = true };

    [Theory]
    [InlineData("outside the canary")]
    [InlineData("unparsed before")]
    public void AChangeTheCanaryCannotHoldLeavesTheGateGreen(string which)
    {
        var gate = which == "unparsed before"
            ? GateOf([Word("kept", [1], [1]), Word("new", [], [2])], canary: ["new"])
            : GateOf([Word("kept", [1], [1]), Word("moved", [2], [3])], canary: ["kept"]);

        Assert.Equal(TrialGateState.Green, gate.State);
    }

    [Fact]
    public void ATrialWhoseTextsAndCorpusHoldNoWordsIsNotGreen()
    {
        var none = ReviewAcceptanceFixture.SampleAffected with { UniverseWords = 0, NoBaselineRow = 0 };

        var gate = GateOf([Word("gold", [1], [1])], affected: none);

        Assert.Equal(TrialGateState.Unmeasured, gate.State);
        Assert.Contains("No text was measured", gate.Reason, StringComparison.Ordinal);
        Assert.Contains("motif source list", gate.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ASummaryNamesTheFirstFewDeclaredSetsAndCountsTheRestInsideItsBudget()
    {
        using var fixture = new SqliteProjectFixture();
        DeclareSets(fixture.Project, 30);
        var proposal = Publish(fixture.Project, [Word("same", [1], [1])], freeze: true);

        var answer = ProposalTrialReads.Run(new ProposalTrialRequest(fixture.Project, proposal), TestActors.Person);

        Assert.True(answer.Succeeded, answer.Refusal?.Message);
        Assert.True(Encoding.UTF8.GetByteCount(answer.Value!.Json) <= ProposalTrialRequest.BudgetBytes);
        var summary = JsonNode.Parse(answer.Value.Json)!;
        Assert.Equal(5, summary["declaredGate"]!["declaredSets"]!["sets"]!.AsArray().Count);
        Assert.Equal(25, summary["declaredGate"]!["declaredSets"]!["setsOmitted"]!.GetValue<int>());
        Assert.Equal(30, summary["declaredGate"]!["declaredSets"]!["setCount"]!.GetValue<int>());
        Assert.Equal(30, summary["declaredGate"]!["wordSetCount"]!.GetValue<int>());
    }

    [Fact]
    public void ASummaryBoundsLossDeclarationsAndCompactsDeclaredGateInsideItsBudget()
    {
        using var fixture = new SqliteProjectFixture();
        DeclareSets(fixture.Project, 5);
        var words = Enumerable.Range(0, 125).Select(index => $"openword-{index:D3}").ToArray();
        var proposal = Publish(fixture.Project, [Word("same", [1], [1])], freeze: true);
        var lossFile = Path.Combine(Path.GetDirectoryName(fixture.Project)!, "expected-loss.tsv");
        File.WriteAllLines(lossFile, words.Select(word => $"{word}\t\tintended loss reason for {word}"));
        var refreshed = ProposalTrialReads.Run(new ProposalTrialRequest(
            fixture.Project, proposal, RefreshReport: true, ExpectLoss: lossFile), TestActors.Person);

        Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);
        var bytes = Encoding.UTF8.GetByteCount(refreshed.Value!.Json);
        Assert.True(bytes <= ProposalTrialRequest.BudgetBytes, $"Summary was {bytes} bytes (budget {ProposalTrialRequest.BudgetBytes}).");
        var summary = JsonNode.Parse(refreshed.Value.Json)!;
        var lossDecl = summary["lossDeclarations"]!.AsObject();
        Assert.Equal(0, lossDecl["startTime"]!.GetValue<int>());
        Assert.Equal(125, lossDecl["afterTrial"]!.GetValue<int>());
        Assert.Equal(125, lossDecl["afterTrialRefused"]!.GetValue<int>());
        Assert.Equal(0, lossDecl["afterTrialExcused"]!.GetValue<int>());
        Assert.False(string.IsNullOrEmpty(lossDecl["declaredUtc"]!.GetValue<string>()));
        var declared = summary["declaredGate"]!.AsObject();
        Assert.Equal(5, declared["wordSetCount"]!.GetValue<int>());
        Assert.All(declared["wordSets"]!.AsArray(), item => Assert.Single(item!.AsObject()));
        Assert.Equal(5, declared["declaredSets"]!["setCount"]!.GetValue<int>());
        Assert.Equal(5, declared["declaredSets"]!["sets"]!.AsArray().Count);
        Assert.StartsWith("sha256:", declared["declaredSets"]!["digest"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(71, declared["declaredSets"]!["digest"]!.GetValue<string>().Length);
    }

    [Fact]
    public void AWaitedAnswerAndTheMcpSummaryCarryTheAlerts()
    {
        string project;
        using (var cache = pristine.NewScratch())
        {
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);
            project = cache.ProjectId.Path;
        }
        var proposal = Publish(project, [Word("same", [1], [1])]);
        var read = TrialReviewReads.ReadJobAfterWait(project, MotifProductVersion.CurrentText, proposal, "job/held",
            TimeSpan.FromMinutes(1));
        Assert.True(read.Succeeded, read.Refusal?.Message);

        var waited = ProposalTrialReads.WithAlerts(project, read);
        var summarized = ProposalTrialReads.Summarize(project, read.Value!, TestActors.Person);

        var alerts = Assert.IsType<AvailableTrialResult>(waited.Value).Alerts!;
        Assert.True(alerts["status"]!.GetValue<string>() == "available", alerts.ToJsonString());
        Assert.Empty(alerts["rows"]!.AsArray());
        AssertMatchesSchema(JsonSerializer.Serialize(waited.Value, ReviewJson.Options), "AvailableTrialResult", "alerts");
        Assert.Equal("available", JsonNode.Parse(summarized.Value!.Json)!["alerts"]!["status"]!.GetValue<string>());
    }

    [Fact]
    public void ATrialWithNoRegisteredCorpusIsRefusedAndNamesTheStep()
    {
        var project = TextsOnlyProject(out var root);
        try
        {
            var version = MotifProductVersion.CurrentText;
            Assert.True(ProposalCommands.New(new NewDraftRequest(project, version, "drop", "drop"), TestActors.Person).Succeeded);
            Assert.True(ProposalCommands.AddDeleteLexemeForm(new AddDeleteLexemeFormRequest(project, version, "drop",
                CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value), TestActors.Person).Succeeded);
            DraftRationale.Author(project, "drop", "drop", "Why drop is right.");
            var finalized = DraftRationale.Finalize(new FinalizeRequest(project, version, "drop"));
            Assert.True(finalized.Succeeded, finalized.Refusal?.Message);

            var refused = TrialAffectedFreeze.Freeze(new EnqueueTrialRequest(project, version, finalized.Value!.ProposalId),
                null, null, CancellationToken.None);

            Assert.Equal(RefusalCodes.CorpusNoSource, refused.Refusal?.Code);
            Assert.Contains("motif source add", refused.Refusal!.Message, StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ATrialWithNoBaselineAndNoRegisteredCorpusIsRefusedAndNamesTheStep()
    {
        var project = TextsOnlyProjectWithoutBaseline();
        var version = MotifProductVersion.CurrentText;
        Assert.True(ProposalCommands.New(new NewDraftRequest(project, version, "drop", "drop"), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.AddDeleteLexemeForm(new AddDeleteLexemeFormRequest(project, version, "drop",
            CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value), TestActors.Person).Succeeded);
        DraftRationale.Author(project, "drop", "drop", "Why drop is right.");
        var finalized = DraftRationale.Finalize(new FinalizeRequest(project, version, "drop"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);

        var refused = TrialAffectedFreeze.Freeze(new EnqueueTrialRequest(project, version, finalized.Value!.ProposalId),
            null, null, CancellationToken.None);

        Assert.Equal(RefusalCodes.CorpusNoSource, refused.Refusal?.Code);
        Assert.Contains("motif source add", refused.Refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AProposalThatOnlyRegistersASourceNeedsNoBaselineOrCorpus()
    {
        var project = TextsOnlyProjectWithoutBaseline();
        var version = MotifProductVersion.CurrentText;
        var staged = ProposalCommands.StageSourceAdd(
            new SourceAddRequest(project, "STORIES", "Stories", Kind: "corpus", Path: "doc.txt"), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var draft = PendingChanges.Load(new PendingChangesRequest(project, version)).Value!.DraftId!;

        var frozen = TrialAffectedFreeze.Freeze(new EnqueueTrialRequest(project, version, draft), null, null,
            CancellationToken.None);

        Assert.True(frozen.Succeeded, frozen.Refusal?.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitWordsOrAllWordsStayUnblockedWithNoBaselineAndNoCorpus(bool allWords)
    {
        var project = TextsOnlyProjectWithoutBaseline();
        var version = MotifProductVersion.CurrentText;
        Assert.True(ProposalCommands.New(new NewDraftRequest(project, version, "drop", "drop"), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.AddDeleteLexemeForm(new AddDeleteLexemeFormRequest(project, version, "drop",
            CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value), TestActors.Person).Succeeded);
        DraftRationale.Author(project, "drop", "drop", "Why drop is right.");
        var finalized = DraftRationale.Finalize(new FinalizeRequest(project, version, "drop"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var request = allWords
            ? new EnqueueTrialRequest(project, version, finalized.Value!.ProposalId) { AllWords = true }
            : new EnqueueTrialRequest(project, version, finalized.Value!.ProposalId) { Words = [SeededProject.FirstForm] };

        var frozen = TrialAffectedFreeze.Freeze(request, null, null, CancellationToken.None);

        Assert.True(frozen.Succeeded, frozen.Refusal?.Message);
    }

    [Fact]
    public void AProposalThatOnlyRegistersASourceNeedsNoCorpus()
    {
        var project = TextsOnlyProject(out var root);
        try
        {
            var version = MotifProductVersion.CurrentText;
            var staged = ProposalCommands.StageSourceAdd(
                new SourceAddRequest(project, "STORIES", "Stories", Kind: "corpus", Path: "doc.txt"), TestActors.Person);
            Assert.True(staged.Succeeded, staged.Refusal?.Message);
            var draft = PendingChanges.Load(new PendingChangesRequest(project, version)).Value!.DraftId!;

            var frozen = TrialAffectedFreeze.Freeze(new EnqueueTrialRequest(project, version, draft), null, null,
                CancellationToken.None);

            Assert.True(frozen.Succeeded, frozen.Refusal?.Message);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("gold")]
    [InlineData("approved")]
    public void AWordMeantToParseWithNoReadingOnEitherSideHoldsAndIsNamed(string meant)
    {
        var report = ReportOf([Word("silent", [], []), Word("kept", [1], [1])],
            meant == "gold" ? Gold("silent") : Approved("silent"));

        Assert.Equal(TrialGateState.Unmeasured, report.Report.Gate!.State);
        Assert.Contains("1 approved or gold word(s) have no reading after this change: silent.", report.Report.Gate.Reason,
            StringComparison.Ordinal);
        Assert.Contains("--select open", report.Report.Gate.Reason, StringComparison.Ordinal);
        Assert.Equal(["silent"], report.Report.OpenWords);
    }

    [Fact]
    public void AnUnparsedWordThatIsNeitherApprovedNorGoldHoldsNothing()
    {
        var report = ReportOf([Word("silent", [], []), Word("kept", [1], [1])], Gold("kept"));

        Assert.Equal(TrialGateState.Green, report.Report.Gate!.State);
        Assert.Empty(report.Report.OpenWords!);
    }

    [Fact]
    public void ADeclaredOpenWordIsListedAndHoldsNothing()
    {
        var report = ReportOf([Word("silent", [], []), Word("fixed", [], [2])], Gold("silent", "fixed"),
            open: ["silent\tnot yet analysed", "fixed\tnot yet analysed"]);

        Assert.Equal(TrialGateState.Green, report.Report.Gate!.State);
        Assert.Equal(["silent\tnot yet analysed"], report.Report.OpenWaivedWords);
        Assert.Equal(["fixed"], report.Report.DeclaredOpenButRead);
        Assert.Empty(report.Report.OpenWords!);
    }

    [Theory]
    [InlineData("lost", TrialGateState.Loss)]
    [InlineData("stopped", TrialGateState.Unmeasured)]
    public void ADeclarationThatAWordStaysOpenExcusesNoLossAndNoStop(string which, TrialGateState expected)
    {
        var word = which == "lost" ? Word("word", [1], []) : Word("word", [1], []) with { Complete = false };

        var report = ReportOf([word], Gold("word"), open: ["word\topen"]);

        Assert.Equal(expected, report.Report.Gate!.State);
        Assert.Null(report.Report.OpenWaivedWords);
    }

    [Fact]
    public void TheWordsWrittenByAFinishedTrialDeclaredBackClearThatHoldWithoutAParse()
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = Publish(fixture.Project, [Word("silent", [], []), Word("mute", [], []), Word("kept", [1], [1])],
            memberships: Gold("silent", "mute", "kept"));
        var file = Path.Combine(fixture.Root, "open.txt");

        var written = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, Out: file, Select: "open"), TestActors.Person);
        Assert.True(written.Succeeded, written.Refusal?.Message);
        Assert.Equal(["mute\tno reading before or after", "silent\tno reading before or after"], File.ReadAllLines(file));
        // The written file is accepted wherever a declaration file is judged before a parse.
        var written2 = File.ReadAllLines(file);
        Assert.All(SIL.Motif.Commands.Assess.WordListFile.ReadLossLines(file).Value!, item => Assert.Null(item.Bad));
        Assert.Null(TrialDeclarationCheck.Check(new SIL.Motif.Commands.Requests.EnqueueTrialRequest(fixture.Project,
            MotifProductVersion.CurrentText, proposal) { ExpectedOpen = written2, ExpectedLosses = written2 },
            null, CancellationToken.None));
        var refreshed = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, RefreshReport: true, ExpectOpen: file), TestActors.Person);
        Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);
        var summary = JsonNode.Parse(refreshed.Value!.Json)!;

        Assert.Equal("green", summary["gate"]!["state"]!.GetValue<string>());
        Assert.Equal(2, summary["counts"]!["openWaived"]!.GetValue<int>());
        Assert.Equal(0, summary["counts"]!["open"]!.GetValue<int>());
        ProposalTrialReads.Run(new ProposalTrialRequest(fixture.Project, proposal, Out: file, Select: "open", Force: true),
            TestActors.Person);
        Assert.Equal(2, File.ReadAllLines(file).Length);
    }

    [Fact]
    public void SelectDoubledWritesEmptyReasonsThatKeepHoldingUntilFilledIn()
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = Publish(fixture.Project,
        [
            Word("gold-dbl", [1], [1, 2]),
            Word("other-dbl", [3], [3, 4]),
            Word("waived-dbl", [5], [5, 6]),
            Word("kept", [7], [7]),
        ], memberships: Gold("gold-dbl", "waived-dbl", "kept"), doubled: ["waived-dbl\talready approved"]);
        var file = Path.Combine(fixture.Root, "doubled.tsv");

        var written = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, Out: file, Select: "doubled"), TestActors.Person);
        Assert.True(written.Succeeded, written.Refusal?.Message);
        var receipt = JsonNode.Parse(written.Value!.Json)!;
        Assert.Equal("doubled", receipt["written"]!.GetValue<string>());
        Assert.Equal(3, receipt["words"]!.GetValue<int>());
        Assert.Equal(["gold-dbl\t", "other-dbl\t", "waived-dbl\talready approved"], File.ReadAllLines(file));

        // Passing the unedited file (with empty reasons) is refused and keeps the gate holding.
        var refused = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, RefreshReport: true, ExpectGoldDoubled: file), TestActors.Person);
        Assert.False(refused.Succeeded);
        Assert.Contains("--expect-gold-doubled", refused.Refusal!.Message, StringComparison.Ordinal);
        Assert.Equal(TrialGateState.Unmeasured, ReadHeld(fixture.Project, proposal).Report.Gate!.State);

        // Filling in the reasons clears the hold without a new parse.
        File.WriteAllLines(file, ["gold-dbl\tsecond reading intended", "other-dbl\talso intended", "waived-dbl\talready approved"]);
        var refreshed = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, RefreshReport: true, ExpectGoldDoubled: file), TestActors.Person);
        Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);
        var summary = JsonNode.Parse(refreshed.Value!.Json)!;
        Assert.Equal("green", summary["gate"]!["state"]!.GetValue<string>());
    }

    [Fact]
    public void SelectLostReadingsWritesEmptyReasonsThatKeepHoldingUntilFilledIn()
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = Publish(fixture.Project,
        [
            Word("w1", [1, 2], [1]),
            Word("w2", [3, 4], [3]),
        ], memberships: Gold("w1", "w2"));
        var holdingCauses = Holding(ReadHeld(fixture.Project, proposal));
        Assert.Equal(2, holdingCauses.Length);
        var firstCause = holdingCauses[0].Cause;
        var secondCause = holdingCauses[1].Cause;

        // First declare only one cause so the template must preserve it and leave the other empty.
        var partialFile = Path.Combine(fixture.Root, "partial.tsv");
        File.WriteAllLines(partialFile, [firstCause + "\talready accepted"]);
        var partialRefresh = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, RefreshReport: true, ExpectLostReading: partialFile), TestActors.Person);
        Assert.True(partialRefresh.Succeeded, partialRefresh.Refusal?.Message);

        var file = Path.Combine(fixture.Root, "lost-readings.tsv");
        var written = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, Out: file, Select: "lost-readings"), TestActors.Person);
        Assert.True(written.Succeeded, written.Refusal?.Message);
        var receipt = JsonNode.Parse(written.Value!.Json)!;
        Assert.Equal("lost-readings", receipt["written"]!.GetValue<string>());
        Assert.Equal(2, receipt["causes"]!.GetValue<int>());
        var expectedLines = new[] { firstCause + "\talready accepted", secondCause + "\t" }.Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(expectedLines, File.ReadAllLines(file));

        // Passing the unedited file (with empty reason) is refused and keeps the gate holding.
        var refused = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, RefreshReport: true, ExpectLostReading: file), TestActors.Person);
        Assert.False(refused.Succeeded);
        Assert.Contains("--expect-lost-reading", refused.Refusal!.Message, StringComparison.Ordinal);
        Assert.Equal(TrialGateState.Unmeasured, ReadHeld(fixture.Project, proposal).Report.Gate!.State);

        // Filling in the reason clears the hold without a new parse.
        File.WriteAllLines(file, [firstCause + "\talready accepted", secondCause + "\tbad old reading"]);
        var refreshed = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, RefreshReport: true, ExpectLostReading: file), TestActors.Person);
        Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);
        var summary = JsonNode.Parse(refreshed.Value!.Json)!;
        Assert.Equal("green", summary["gate"]!["state"]!.GetValue<string>());
    }

    [Fact]
    public void SelectDoubledAndLostReadingsWriteEmptyFilesWhenNoneExist()
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = Publish(fixture.Project, [Word("kept", [1], [1])], memberships: Gold("kept"));
        var doubledFile = Path.Combine(fixture.Root, "doubled-empty.tsv");
        var lostFile = Path.Combine(fixture.Root, "lost-empty.tsv");

        var doubled = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, Out: doubledFile, Select: "doubled"), TestActors.Person);
        var lost = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, Out: lostFile, Select: "lost-readings"), TestActors.Person);

        Assert.True(doubled.Succeeded, doubled.Refusal?.Message);
        Assert.True(lost.Succeeded, lost.Refusal?.Message);
        Assert.Equal(0, JsonNode.Parse(doubled.Value!.Json)!["words"]!.GetValue<int>());
        Assert.Equal(0, JsonNode.Parse(lost.Value!.Json)!["causes"]!.GetValue<int>());
        Assert.Empty(File.ReadAllLines(doubledFile));
        Assert.Empty(File.ReadAllLines(lostFile));
    }

    [Fact]
    public void AListedWordThatNowHasAReadingIsReportedAsNoLongerOpenAndHoldsNothing()
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = Publish(fixture.Project, [Word("silent", [], []), Word("fixed", [1], [1])],
            memberships: Gold("silent", "fixed"), open: ["silent\topen", "fixed\topen"]);

        var answer = ProposalTrialReads.Run(new ProposalTrialRequest(fixture.Project, proposal), TestActors.Person);

        Assert.True(answer.Succeeded, answer.Refusal?.Message);
        var summary = JsonNode.Parse(answer.Value!.Json)!;
        Assert.Equal("green", summary["gate"]!["state"]!.GetValue<string>());
        Assert.Equal(1, summary["counts"]!["noLongerOpen"]!.GetValue<int>());
        Assert.Equal("fixed", summary["top"]!["noLongerOpen"]!["words"]![0]!.GetValue<string>());
    }

    [Theory]
    [InlineData("no reading before")]
    [InlineData("stopped on both sides")]
    public void AWordMeantToParseWhoseParseDidNotFinishHoldsAndCannotBeDeclaredOpen(string which)
    {
        var word = which == "no reading before"
            ? Word("slow", [], []) with { AfterCapped = true }
            : Word("slow", [], []) with { Complete = false };

        var report = ReportOf([word, Word("kept", [1], [1])], Gold("slow", "kept"), open: ["slow\topen"]);

        Assert.Equal(TrialGateState.Unmeasured, report.Report.Gate!.State);
        Assert.Contains("did not finish, so they are not judged and cannot be declared open: slow.",
            report.Report.Gate.Reason, StringComparison.Ordinal);
        Assert.Null(report.Report.OpenWaivedWords);
    }

    [Fact]
    public void ADeclaredBudgetStopExcusesAnUnreadWord()
    {
        var report = ReportOf([Word("slow", [], []) with { AfterCapped = true }, Word("kept", [1], [1])],
            Gold("slow", "kept"), capped: ["slow"]);

        Assert.Equal(TrialGateState.Green, report.Report.Gate!.State);
    }

    [Fact]
    public void ASpellingStillOpenInOneWritingSystemIsNotReportedAsNoLongerOpen()
    {
        var report = ReportOf(
            [Word("twice", [], []) with { WritingSystemId = "one" }, Word("twice", [1], [1]) with { WritingSystemId = "two" }],
            Gold("twice"), open: ["twice\topen"]);

        Assert.Equal(["twice\topen"], report.Report.OpenWaivedWords);
        Assert.Null(report.Report.DeclaredOpenButRead);
    }

    [Fact]
    public void AReportWithOpenAndDeclaredWordsNamesOnlyPublishedProperties()
    {
        var report = ReportOf([Word("silent", [], []), Word("mute", [], []), Word("fixed", [], [2])],
            Gold("silent", "mute", "fixed"), open: ["silent\topen", "fixed\topen"]);
        var json = JsonSerializer.Serialize(report.Report, ReviewJson.Options);

        foreach (var property in new[] { "openWords", "openWaivedWords", "declaredOpenButRead", "heldWaivedWords",
                     "expectedCappedWords" })
            AssertMatchesSchema(json, "ReportView", property);
    }

    [Fact]
    public void AnUnapprovedWordThatKeepsItsReadingAndGainsAnotherHoldsTheGate()
    {
        var report = ReportOf([Word("outside", [1], [1, 2]), Word("kept", [3], [3])], inputs => inputs).Report;

        Assert.Equal(TrialGateState.Unmeasured, report.Gate!.State);
        Assert.Equal(["outside"], report.DoubledWords);
        Assert.Contains("1 word(s) outside the approved words with a new double reading (report.doubledWords)",
            report.Gate.Reason, StringComparison.Ordinal);
        Assert.Contains("outside the approved words have a new double reading: outside (read all in row.report.doubledWords",
            report.Gate.Reason, StringComparison.Ordinal);
        Assert.Contains("--out <file.jsonl> --select report", report.Gate.Reason, StringComparison.Ordinal);
        Assert.Contains("--project <fwdata> <proposalId> --refresh-report --expect-gold-doubled", Unwritten(report.Gate.Reason),
            StringComparison.Ordinal);
        // A Trial answer writes the project and Proposal in, so the command runs as printed.
        Assert.Contains("--project \"/a b/p.fwdata\" p-1 --refresh-report",
            SIL.Motif.Commands.Review.TrialReviewReads.InProject(
                report.Gate with { Reason = Unwritten(report.Gate.Reason) }, "/a b/p.fwdata", "p-1").Reason,
            StringComparison.Ordinal);
        AssertMatchesSchema(JsonSerializer.Serialize(report, ReviewJson.Options), "ReportView", "doubledWords");
    }

    [Fact]
    public void UnlistedWordSetsAppearOnTrialGateAndCompactSummaryWithoutHoldingTheGate()
    {
        var result = ReportOf([Word("kept", [1], [1])], inputs => inputs with
        {
            UnlistedWordSets = ["alpha-set", "zeta-set"],
        });

        Assert.Equal(TrialGateState.Green, result.Report.Gate!.State);
        Assert.Null(result.Report.Gate.Reason);
        Assert.Equal(["alpha-set", "zeta-set"], result.Report.Gate.UnlistedWordSets);
        AssertMatchesSchema(JsonSerializer.Serialize(result.Report, ReviewJson.Options), "ReportView", "gate");

        var compact = SIL.Motif.Commands.Review.ProposalTrialReads.SummaryJson(result, ProposalTrialRequest.DefaultLimit);
        Assert.Null(compact.Refusal);
        using var document = JsonDocument.Parse(compact.Json!);
        var gate = document.RootElement.GetProperty("gate");
        Assert.Equal(2, gate.GetProperty("unlistedWordSetsCount").GetInt32());
        Assert.False(gate.TryGetProperty("unlistedWordSetsOmitted", out _));
        var unlisted = gate.GetProperty("unlistedWordSets")
            .EnumerateArray().Select(node => node.GetString()!).ToArray();
        Assert.Equal(["alpha-set", "zeta-set"], unlisted);

        var many = Enumerable.Range(1, 22).Select(i => $"unlisted-review-word-set-{i:00}").ToArray();
        var manyResult = ReportOf([Word("kept", [1], [1])], inputs => inputs with { UnlistedWordSets = many });
        Assert.Equal(TrialGateState.Green, manyResult.Report.Gate!.State);
        Assert.Equal(many, manyResult.Report.Gate.UnlistedWordSets);
        var manyCompact = SIL.Motif.Commands.Review.ProposalTrialReads.SummaryJson(manyResult, ProposalTrialRequest.DefaultLimit);
        Assert.Null(manyCompact.Refusal);
        Assert.True(Encoding.UTF8.GetByteCount(manyCompact.Json!) <= 8192);
        using var manyDoc = JsonDocument.Parse(manyCompact.Json!);
        var manyGate = manyDoc.RootElement.GetProperty("gate");
        Assert.Equal(22, manyGate.GetProperty("unlistedWordSetsCount").GetInt32());
        Assert.Equal(17, manyGate.GetProperty("unlistedWordSetsOmitted").GetInt32());
        Assert.Equal(many.Take(5).ToArray(),
            manyGate.GetProperty("unlistedWordSets").EnumerateArray().Select(node => node.GetString()!).ToArray());
    }

    [Theory]
    [InlineData(new[] { 1, 2 }, new[] { 1, 2 })]
    [InlineData(new[] { 1 }, new[] { 2 })]
    [InlineData(new int[0], new[] { 1, 2 })]
    public void AnUnapprovedWordWithoutANewDoubleReadingHoldsNothing(int[] before, int[] after)
    {
        var report = ReportOf([Word("outside", before, after), Word("kept", [3], [3])], inputs => inputs).Report;

        Assert.Equal(TrialGateState.Green, report.Gate!.State);
        Assert.Null(report.DoubledWords);
    }

    [Fact]
    public void ManyDoubledWordsAreCountedAndOnlyTheFirstTwentyNamed()
    {
        var words = Enumerable.Range(10, 23).Select(number => "w" + number).ToArray();

        var report = ReportOf([.. words.Select(word => Word(word, [1], [1, 2]))], inputs => inputs).Report;

        Assert.Equal(words, report.DoubledWords);
        Assert.Contains("23 word(s) outside the approved words have a new double reading: " +
            string.Join(", ", words.Take(20)) + " and 3 more", report.Gate!.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ADeclaredDoubleReadingOutsideTheApprovedWordsIsReportedAndHoldsNothing()
    {
        var report = ReportOf([Word("outside", [1], [1, 2])], inputs => inputs, doubled: ["outside\tboth readings are right"]).Report;

        Assert.Equal(TrialGateState.Green, report.Gate!.State);
        Assert.Null(report.DoubledWords);
        Assert.Equal(["outside\tboth readings are right"], report.HeldWaivedWords);
    }

    [Fact]
    public void RefreshingAFinishedTrialWithExpectGoldDoubledClearsOutsideDoubledWordsWithoutAParse()
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = Publish(fixture.Project, [Word("outside", [1], [1, 2]), Word("kept", [3], [3])],
            memberships: inputs => inputs);
        var file = Path.Combine(fixture.Root, "doubled.txt");
        File.WriteAllLines(file, ["outside\tboth readings are right"]);

        var refreshed = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, RefreshReport: true, ExpectGoldDoubled: file), TestActors.Person);
        Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);
        var summary = JsonNode.Parse(refreshed.Value!.Json)!;

        Assert.Equal("green", summary["gate"]!["state"]!.GetValue<string>());
        Assert.Equal(1, summary["counts"]!["heldWaived"]!.GetValue<int>());
        Assert.Equal(0, summary["counts"]!["doubled"]!.GetValue<int>());
    }

    [Fact]
    public void RefreshingAFinishedTrialWithManyLossDeclarationsStaysInsideBudgetAndWritesFullArraysToOut()
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = Publish(fixture.Project, [Word("kept", [1], [1])], memberships: inputs => inputs);
        var lossFile = Path.Combine(fixture.Root, "losses.txt");
        File.WriteAllLines(lossFile, Enumerable.Range(1, 200).Select(index => $"unmatched-word-{index:000}-{new string('x', 30)}"));
        var outFile = Path.Combine(fixture.Root, "report.jsonl");

        var withoutOut = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, RefreshReport: true, ExpectLoss: lossFile), TestActors.Person);
        Assert.True(withoutOut.Succeeded, withoutOut.Refusal?.Message);
        Assert.True(Encoding.UTF8.GetByteCount(withoutOut.Value!.Json) <= ProposalTrialRequest.BudgetBytes);
        var summary = JsonNode.Parse(withoutOut.Value.Json)!;
        Assert.Equal(200, summary["lossDeclarations"]!["afterTrial"]!.GetValue<int>());

        var withOut = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, RefreshReport: true, ExpectLoss: lossFile,
                Out: outFile, Select: "report", Force: true), TestActors.Person);
        Assert.True(withOut.Succeeded, withOut.Refusal?.Message);
        Assert.True(File.Exists(outFile));
        Assert.True(Encoding.UTF8.GetByteCount(withOut.Value!.Json) <= ProposalTrialRequest.BudgetBytes);
        var line1 = JsonNode.Parse(File.ReadLines(outFile).First())!;
        Assert.Equal(200, line1["row"]!["report"]!["lossDeclarations"]!["afterTrial"]!.AsArray().Count);
    }

    [Theory]
    [InlineData(new[] { 3 }, new[] { 3, 3 })]
    [InlineData(new[] { 3, 3 }, new[] { 3 })]
    public void AGoldWordWithCopiesOfItsReadingOnOneSideIsNotHeld(int[] before, int[] after)
    {
        var report = ReportOf([Word("gold", before, after), Word("outside", before, after)], Gold("gold")).Report;

        Assert.Equal(TrialGateState.Green, report.Gate!.State);
        Assert.Null(report.DoubledWords);
    }

    [Fact]
    public void AnOlderReportWithoutDoubledWordsStaysGreenAfterUpgrade()
    {
        var green = ReportOf([Word("kept", [1], [1])], inputs => inputs);
        var saved = green.Report with { DoubledWords = null };

        var gate = TrialGateEvaluation.GateOf(new AvailableTrialResult(saved), [], new TrialGateEvaluation.GateWords([], []));

        Assert.Equal(TrialGateState.Green, gate.State);
        Assert.Null(gate.Reason);
    }

    // The same reading on both sides, so only the parser work differs.
    private static ProposalCompareExports.FormSpec Worked(string form, long before, long after) =>
        Word(form, [1], [1]) with
        {
            Rows = (ProposalCompareExports.SyntheticWord(form, parsed: true, before),
                ProposalCompareExports.SyntheticWord(form, parsed: true, after)),
        };

    private static ProposalCompareExports.FormSpec FirstParsed(string form, long after) =>
        Word(form, [], [1]) with
        {
            Rows = (ProposalCompareExports.SyntheticWord(form, parsed: false, 0, screened: true),
                ProposalCompareExports.SyntheticWord(form, parsed: true, after)),
        };

    [Theory]
    [InlineData(100, false)]
    [InlineData(200, true)]
    public void WordsParsedForTheFirstTimeAddNoRiseAndCostlierParsedWordsStillHold(long kept, bool holds)
    {
        var report = WorkReport([Worked("kept", 100, kept), FirstParsed("new-one", 900), FirstParsed("new-two", 900)]);

        var work = report.Summary!.ParserWork!;
        Assert.Equal((1, 2, (bool?)holds), (work.WordsCompared, work.LeftOut.Screened, work.OverLimit));
    }

    [Fact]
    public void WithOnlyScreenedWordsParserWorkIsNotMeasured()
    {
        var report = WorkReport([FirstParsed("new-one", 900)]);

        Assert.Null(report.Summary!.ParserWork!.OverLimit);
        Assert.Contains(report.Limitations, item => item.Code == "work-unavailable");
    }

    [Fact]
    public void ATrialHeldOnlyForParserWorkIsNotGreen()
    {
        var gate = WorkReport([Worked("slow", 100, 400)]).Gate!;

        Assert.NotEqual(TrialGateState.Green, gate.State);
        Assert.Contains("Parser work rose to 4.00x", gate.Reason, StringComparison.Ordinal);
        Assert.Contains("--expect-work", gate.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void AReasonForAWorkRiseHasALengthLimit()
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = Publish(fixture.Project, [Worked("slow", 100, 400)]);
        Refusal? Declare(int length) => ProposalTrialReads.Run(new ProposalTrialRequest(fixture.Project, proposal,
            RefreshReport: true, ExpectWork: new string('r', length)), TestActors.Person).Refusal;

        Assert.Contains("2000 characters", Declare(2001)?.Message ?? "accepted", StringComparison.Ordinal);
        Assert.Null(Declare(2000));
    }

    private static ReportView WorkReport(ProposalCompareExports.FormSpec[] forms, string? declared = null)
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = Publish(fixture.Project, forms, work: declared);
        return Read(fixture.Project, proposal);
    }

    private static ReportView Read(string project, string proposal)
    {
        var read = TrialReviewReads.ReadJobAfterWait(project, MotifProductVersion.CurrentText, proposal, "job/held",
            TimeSpan.FromMinutes(1));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        return Assert.IsType<AvailableTrialResult>(read.Value).Report;
    }

    [Fact]
    public void ParserWorkAboveTheLimitHoldsAndNamesTheRatioTheWordsAndBothWaysOn()
    {
        var report = WorkReport([Worked("slow", 100, 300), Worked("slower", 100, 400), Worked("kept", 200, 200)]);

        Assert.Equal(TrialGateState.Unmeasured, report.Gate!.State);
        Assert.Equal("Holds: 1 rise in parser work above the limit (report.summary.parserWork). " +
            "Parser work rose to 2.25x (400 -> 900 over 3 word(s)), above the limit of 1.5x. " +
            "Largest increases: slower 100 -> 400, slow 100 -> 300. " +
            "If another form of the rule describes the language just as well with less work, use it; if not, keep the rule and declare the rise with --expect-work \"<reason>\": on this finished " +
            "Trial with `motif proposal trial --project <fwdata> <proposalId> --refresh-report --expect-work \"<reason>\"`, " +
            "which parses nothing again.", Unwritten(report.Gate.Reason));
        Assert.Null(report.ExpectedWorkReason);
        Assert.Null(report.UnusedWorkReason);
    }

    [Theory]
    [InlineData(150)]
    [InlineData(140)]
    public void ParserWorkAtOrUnderTheLimitHoldsNothing(long after)
    {
        var report = WorkReport([Worked("word", 100, after)]);

        Assert.Equal(TrialGateState.Green, report.Gate!.State);
        Assert.False(report.Summary.ParserWork.OverLimit);
    }

    [Fact]
    public void ARiseDeclaredWhenTheTrialStartedIsReportedAndHoldsNothing()
    {
        var report = WorkReport([Worked("slow", 100, 400)], declared: "the new rule is meant to search more");

        Assert.Equal(TrialGateState.Green, report.Gate!.State);
        Assert.Equal("the new rule is meant to search more", report.ExpectedWorkReason);
        Assert.Null(report.UnusedWorkReason);
        AssertMatchesSchema(JsonSerializer.Serialize(report, ReviewJson.Options), "ReportView", "expectedWorkReason");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ADeclarationWithNoRiseAboveTheLimitIsReportedAsUnused(bool measured)
    {
        var report = WorkReport([measured ? Worked("word", 100, 120) : Word("word", [1], [1])], declared: "expected to search more");

        Assert.Equal(TrialGateState.Green, report.Gate!.State);
        Assert.Null(report.ExpectedWorkReason);
        Assert.Equal("expected to search more", report.UnusedWorkReason);
        AssertMatchesSchema(JsonSerializer.Serialize(report, ReviewJson.Options), "ReportView", "unusedWorkReason");
    }

    [Fact]
    public void ParserWorkThatWasNotMeasuredHoldsNothingAndTheReportSaysSo()
    {
        var report = WorkReport([Word("word", [1], [1])]);

        Assert.Equal(TrialGateState.Green, report.Gate!.State);
        Assert.Equal(0, report.Summary.ParserWork.WordsCompared);
        Assert.Contains("parser work was not measured",
            Assert.Single(report.Limitations, item => item.Code == "work-unavailable").Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ARiseDeclaredOnTheFinishedTrialClearsTheHoldWithoutAParse()
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = Publish(fixture.Project, [Worked("slow", 100, 400)]);

        var refreshed = ProposalTrialReads.Run(new ProposalTrialRequest(fixture.Project, proposal, RefreshReport: true,
            ExpectWork: "the new rule is meant to search more"), TestActors.Person);

        Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);
        var summary = JsonNode.Parse(refreshed.Value!.Json)!;
        Assert.Equal("green", summary["gate"]!["state"]!.GetValue<string>());
        Assert.True(summary["workRiseDeclared"]!.GetValue<bool>());
        Assert.Equal("expected-work", summary["laterDeclarations"]![0]!["kind"]!.GetValue<string>());
        var report = Read(fixture.Project, proposal);
        Assert.Equal("the new rule is meant to search more", report.ExpectedWorkReason);
        var later = Assert.Single(report.LaterDeclarations!);
        Assert.Equal(["the new rule is meant to search more"], later.Lines);
        Assert.Empty(later.NotMeasured);
        AssertMatchesSchema(JsonSerializer.Serialize(report, ReviewJson.Options), "ReportView", "laterDeclarations");
    }

    [Fact]
    public void ABlankReasonForAWorkRiseIsRefused()
    {
        var refused = ProposalTrialReads.Validate(
            new ProposalTrialRequest("project.fwdata", "proposal/x", RefreshReport: true, ExpectWork: "  "), TestActors.Person);

        Assert.Equal("--expect-work needs a reason.", refused?.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AGoldWordThatLosesASenseHolds(bool narrowing)
    {
        var before = narrowing ? Sensed(900001, 900002) : Sensed(900001);
        var after = Sensed(narrowing ? 900002 : 900003);

        var report = ReportOf([Signed("w", [before], [after])], Gold("w"));

        var hold = Assert.Single(report.Report.Gate!.Holds!, item => item.Kind == TrialHoldKind.LostGoldReadings);
        Assert.Equal(["w"], hold.Words);
    }

    [Fact]
    public void AGoldWordWhoseSenseBecomesOneOfSeveralCandidatesHoldsNothing()
    {
        var report = ReportOf([Signed("w", [Sensed(900001)], [Sensed(900001, 900002)])], Gold("w"));

        Assert.Equal(TrialGateState.Green, report.Report.Gate!.State);
    }

    [Fact]
    public void AParsingNegativeWordThatGainsAReadingHoldsAsADouble()
    {
        var report = ReportOf([Word("never", [3], [3, 4])], inputs => inputs with
        {
            Cases = [.. inputs.Cases.Select(planned => planned with
            {
                Memberships = [new ReviewMembership("never", planned.Word, "negative", 1, null, null, [])],
            })],
        });

        Assert.Equal("never", Assert.Single(report.Report.DoubledWords!));
        Assert.NotEqual(TrialGateState.Green, report.Report.Gate!.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AGoldSpellingThatLosesAReadingInOnlyOneWritingSystemHolds(bool losingFirst)
    {
        var kept = Word("w", [1, 2], [1, 2]);
        var lost = Word("w", [1, 2], [1]) with { WritingSystemId = "ws2" };

        var report = ReportOf(losingFirst ? [lost, kept] : [kept, lost], Gold("w"));

        var hold = Assert.Single(report.Report.Gate!.Holds!, item => item.Kind == TrialHoldKind.LostGoldReadings);
        Assert.Equal(["w"], hold.Words);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AGoldSpellingThatDoublesInOnlyOneWritingSystemHolds(bool doublingFirst)
    {
        var kept = Word("w", [1], [1]);
        var doubled = Word("w", [1], [1, 2]) with { WritingSystemId = "ws2" };

        var report = ReportOf(doublingFirst ? [doubled, kept] : [kept, doubled], Gold("w"));

        Assert.Equal("w", Assert.Single(report.Report.DoubledWords!));
        Assert.NotEqual(TrialGateState.Green, report.Report.Gate!.State);
    }

    private static ProposalCompareExports.FormSpec Signed(string form, ReadingSignature[] before, ReadingSignature[] after) =>
        new(form, [], []) { BeforeSignatures = before, AfterSignatures = after };

    // One morpheme of a fixed entry and analysis, whose sense is one id or one of several candidates.
    private static ReadingSignature Sensed(params int[] senses)
    {
        static string Id(int value) => CanonicalId.FromGuid(new Guid(value, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8])).Value;
        var one = senses.Length == 1;
        return new([new ReadingMorpheme(Id(1), one ? Id(senses[0]) : null, one ? [] : [.. senses.Select(Id)],
            one ? ReadingSenseStatus.Resolved : ReadingSenseStatus.Ambiguous, Id(101), Id(201), null, true, null, [])]);
    }

    private static Func<FrozenReviewInputs, FrozenReviewInputs> Gold(params string[] words) => inputs => inputs with
    {
        Cases = [.. inputs.Cases.Select(planned => words.Contains(planned.Word)
            ? planned with { Memberships = [new ReviewMembership("gold", planned.Word, "regression", 1, null, null, [])] }
            : planned)],
    };

    private static TrialLostCause[] Holding(AvailableTrialResult result) =>
        [.. result.Report.Losses!.LostGoldReadings!.Where(group => group.Reason is null)];

    [Theory]
    [InlineData(new[] { 1 })]
    [InlineData(new[] { 1, 3 })]
    public void AGoldWordThatLosesAReadingAndKeepsAnotherHoldsEvenAtAnEqualCount(int[] after)
    {
        using var fixture = new SqliteProjectFixture();
        var report = ReadHeld(fixture.Project, PublishGold(fixture.Project, Word("w", [1, 2], after)));

        var hold = Assert.Single(report.Report.Gate!.Holds!, item => item.Kind == TrialHoldKind.LostGoldReadings);
        Assert.Equal("--expect-lost-reading", hold.Waiver);
        var cause = Assert.Single(hold.Causes!);
        Assert.Equal((1L, 0L), (cause.WordCount, cause.ApprovedWordCount));
        Assert.Equal(["w"], cause.Words);
        Assert.Contains(cause.Cause + "\t<reason>", report.Report.Gate.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ALostReadingHoldsForAWordOfAFrozenGoldSetTheGateDoesNotName()
    {
        var report = ReportOf([Word("w", [1, 2], [1])], Gold("w"));

        var hold = Assert.Single(report.Report.Gate!.Holds!, item => item.Kind == TrialHoldKind.LostGoldReadings);
        Assert.Equal(["w"], hold.Words);
    }

    [Fact]
    public void ACapitalisedGoldWordLosesTheReadingItsLowercaseFormLoses()
    {
        var report = ReportOf([Word("Alpha", [], []) with { Lowercase = ([1, 2], [1]) }], Gold("Alpha"));

        var hold = Assert.Single(report.Report.Gate!.Holds!, item => item.Kind == TrialHoldKind.LostGoldReadings);
        Assert.Equal(["Alpha"], hold.Words);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AReadingCarriedIntoAMergedEntryIsNotLost(bool merged)
    {
        using var fixture = new SqliteProjectFixture();
        var (from, into) = (TrialReadingDeltaTests.Sig(1).Morphemes[0], TrialReadingDeltaTests.Sig(2).Morphemes[0]);
        var step = JsonSerializer.SerializeToElement(new
        {
            entry = from.EntryId, into = into.EntryId,
            msas = new Dictionary<string, string> { [from.MsaId!] = into.MsaId! },
            allomorphs = new Dictionary<string, string> { [from.AllomorphId!] = into.AllomorphId! },
            senses = new { },
        });
        var proposal = "";
        var result = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, located) =>
        {
            proposal = ProposalCompareExports.AddTrial(database, located, [Word("w", [1, 3], [2, 3])], jobId: "job/held",
                freeze: Gold("w"), entryMerges: merged ? [step] : null);
            ProposalCompareExports.RecordCurrentBaseline(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(result.Succeeded, result.Refusal?.Message);

        var losses = ReadHeld(fixture.Project, proposal).Report.Losses!.LostGoldReadings!;

        Assert.Equal(merged ? 0 : 1, losses.Count);
    }

    [Theory]
    [InlineData(true, true, new[] { 1 }, true)]
    [InlineData(true, true, new[] { 1, 2 }, false)]
    [InlineData(true, false, new[] { 1 }, true)]
    [InlineData(false, true, new[] { 1 }, true)]
    public void AGoldWordRejectedAsWrittenIsJudgedThroughItsLowercaseForm(bool before, bool after, int[] kept, bool held)
    {
        var report = ReportOf([Word("Alpha", [], []) with
        {
            BeforeRejected = before, AfterRejected = after, Lowercase = ([1, 2], kept),
        }], Gold("Alpha"));

        Assert.Equal(held ? new[] { "Alpha" } : [], Holding(report).SelectMany(cause => cause.Words).Distinct());
    }

    [Fact]
    public void AGoldWordRejectedAsWrittenWhoseLowercaseFormFinishesIsNotStoppedAsInvalidEvidence()
    {
        var report = ReportOf([Word("wanaGeita", [], []) with
        {
            BeforeRejected = true, AfterRejected = true, Lowercase = ([], [1]),
        }], Gold("wanaGeita"));

        Assert.DoesNotContain(report.Report.StoppedWords ?? [], word => word.Word == "wanaGeita");
        Assert.Equal(TrialGateState.Green, report.Report.Gate!.State);
    }

    [Fact]
    public void AParseThatHitItsLimitStaysUnknownWhateverTheLowercaseFormGives()
    {
        var report = ReportOf([Word("Alpha", [], []) with
        {
            BeforeRejected = true, AfterCapped = true, Lowercase = ([1, 2], [1]),
        }], Gold("Alpha"));

        Assert.Empty(Holding(report));
        Assert.NotEqual(TrialGateState.Green, report.Report.Gate!.State);
    }

    [Fact]
    public void ACapitalisedGoldWordWhoseLowercaseFormLosesEveryReadingIsALostWord()
    {
        var report = ReportOf([Word("Alpha", [], []) with { Lowercase = ([1, 2], []) }], Gold("Alpha"));

        Assert.Equal(["Alpha"], report.Report.Losses!.NewNoParseWords);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnApprovedReadingCarriedIntoAMergedEntryIsNotAnApprovedLoss(bool merged)
    {
        using var fixture = new SqliteProjectFixture();
        var (from, into) = (TrialReadingDeltaTests.Sig(1).Morphemes[0], TrialReadingDeltaTests.Sig(2).Morphemes[0]);
        static string Stored(string id) => CanonicalId.TryParse(id, out var parsed, out _) ? parsed.ToGuid().ToString("D") : id;
        var approved = new ReviewAssertion("approved", "reading",
            new ApprovedMorphology([new ApprovedMorph(Stored(from.AllomorphId!), Stored(from.MsaId!), null, [])]),
            ReferenceAuthority.Human, "actor", "1", true, false, true, []);
        var step = JsonSerializer.SerializeToElement(new
        {
            entry = from.EntryId, into = into.EntryId,
            msas = new Dictionary<string, string> { [from.MsaId!] = into.MsaId! },
            allomorphs = new Dictionary<string, string> { [from.AllomorphId!] = into.AllomorphId! },
            senses = new { },
        });
        var proposal = "";
        var result = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, located) =>
        {
            proposal = ProposalCompareExports.AddTrial(database, located, [Word("w", [1], [2])], jobId: "job/held",
                freeze: inputs => inputs with { Cases = [.. inputs.Cases.Select(item => item with { Assertions = [approved] })] },
                entryMerges: merged ? [step] : null);
            ProposalCompareExports.RecordCurrentBaseline(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(result.Succeeded, result.Refusal?.Message);

        var losses = ReadHeld(fixture.Project, proposal).Report.Losses!;

        Assert.Equal(merged ? [] : new[] { "w" }, losses.NewApprovedLossWords);
    }

    [Fact]
    public void ALaterReasonForACauseReplacesTheOneGivenWhenTheTrialStarted()
    {
        using var first = new SqliteProjectFixture();
        var cause = Assert.Single(Holding(ReadHeld(first.Project, PublishGold(first.Project, Word("w", [1, 2], [1]))))).Cause;
        using var fixture = new SqliteProjectFixture();
        DeclareSets(fixture.Project, 1);
        var proposal = Publish(fixture.Project, [Word("w", [1, 2], [1]), Word("same", [9], [9])], freeze: true,
            lost: [cause + "\tfirst"]);
        var file = Path.Combine(fixture.Root, "lost.txt");
        File.WriteAllLines(file, [cause + "\tsecond"]);

        var refreshed = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, RefreshReport: true, ExpectLostReading: file), TestActors.Person);

        Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);
        var declared = Assert.Single(ReadHeld(fixture.Project, proposal).Report.Losses!.LostGoldReadings!);
        Assert.Equal("second", declared.Reason);
    }

    [Fact]
    public void LinesThatMatchedNothingAreCountedAndNamedInTheSummary()
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = PublishGold(fixture.Project, Word("w", [1, 2], [1]));
        var file = Path.Combine(fixture.Root, "lost.txt");
        File.WriteAllLines(file, Enumerable.Range(10, 7).Select(number => "nothing" + number + "\ta reason"));

        var refreshed = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, RefreshReport: true, ExpectLostReading: file), TestActors.Person);

        Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);
        var unmatched = JsonNode.Parse(refreshed.Value!.Json)!["unmatchedLostReadingLines"];
        Assert.NotNull(unmatched);
        Assert.Equal(7, unmatched["count"]!.GetValue<int>());
        Assert.Equal(["nothing10", "nothing11", "nothing12", "nothing13", "nothing14"],
            unmatched["first"]!.AsArray().Select(item => item!.GetValue<string>()));
    }

    private static Func<ParseWordEvidence, ParseWordEvidence> Stop(string kind) => evidence => kind switch
    {
        "work" => evidence with { Capped = true, Analyses = [] },
        "time" => evidence with { TimedOut = true, Analyses = [] },
        _ => evidence with { Unavailable = ["rule"], Analyses = [] },
    };

    private static ProposalCompareExports.FormSpec Rejected(string form, string stop) => Word(form, [], []) with
    {
        BeforeRejected = true, AfterRejected = true, Lowercase = ([1], []), LowercaseAfterAs = Stop(stop),
    };

    // After side only: the capital is also listed before, for being unreadable as written.
    private static (TrialGateState State, string Stopped) Outcome(AvailableTrialResult result) =>
        (result.Report.Gate!.State, string.Join(';', (result.Report.StoppedWords ?? []).Where(word => word.Side == Side.After)
            .Select(word => word.Side + " " + string.Join(',', word.Reasons))));

    [Theory]
    [InlineData("work", false)]
    [InlineData("time", false)]
    [InlineData("unavailable", false)]
    [InlineData("work", true)]
    public void AWordJudgedThroughItsLowercaseFormTakesOverThatFormsStop(string stop, bool approved)
    {
        Func<string, Func<FrozenReviewInputs, FrozenReviewInputs>> named = word => approved ? Approved(word) : Gold(word);
        var plain = Outcome(ReportOf([Word("alpha", [1], []) with { AfterAs = Stop(stop) }], named("alpha")));

        var capital = Outcome(ReportOf([Rejected("Alpha", stop)], named("Alpha")));

        Assert.NotEqual(TrialGateState.Green, plain.State);
        Assert.Equal(plain, capital);
    }

    [Fact]
    public void ADeclaredCapExcusesAWordJudgedThroughItsLowercaseForm()
    {
        var plain = Outcome(ReportOf([Word("alpha", [1], []) with { AfterAs = Stop("work") }], Gold("alpha"),
            capped: ["alpha"]));

        var capital = Outcome(ReportOf([Rejected("Alpha", "work")], Gold("Alpha"), capped: ["Alpha"]));

        Assert.Equal(plain, capital);
    }

    [Theory]
    [InlineData("work", TrialGateState.Green)]
    [InlineData("time", TrialGateState.Unmeasured)]
    public void ADeclaredGateSetWordJudgedThroughItsLowercaseFormIsExcusedAsThatFormWouldBe(string stop, TrialGateState expected)
    {
        var plain = Outcome(HeldByDeclaredSet(Word("alpha", [1], []) with { AfterAs = Stop(stop) }));

        var capital = Outcome(HeldByDeclaredSet(Rejected("Alpha", stop)));

        Assert.Equal(expected, plain.State);
        Assert.Equal(plain, capital);
    }

    // The word is the set's only one, so it alone must be measured and prove the set.
    private static AvailableTrialResult HeldByDeclaredSet(ProposalCompareExports.FormSpec form)
    {
        using var fixture = new SqliteProjectFixture();
        DeclareSets(fixture.Project, 1);
        var proposal = Publish(fixture.Project, [form], freeze: true, capped: [form.Form]);
        return ReadHeld(fixture.Project, proposal);
    }

    [Fact]
    public void AStoppedWordOfAnInterruptedRunNamesTheLimitItCanBeDeclaredBy()
    {
        var report = ReportOf([Rejected("Alpha", "work") with { LowercaseAfterInterrupted = true }], Gold("Alpha"));

        Assert.Equal((TrialGateState.Unmeasured, "After work-limit"), Outcome(report));
        Assert.Contains("--expect-capped", report.Report.Gate!.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, new[] { 1 }, true)]
    [InlineData(false, new[] { 1, 2 }, false)]
    [InlineData(true, new[] { 1 }, true)]
    [InlineData(true, new[] { 1, 2 }, false)]
    public void AReadingIsJudgedWhenOneSideParsesAsWrittenAndTheOtherOnlyLowercased(bool lowercasedBefore,
        int[] kept, bool held)
    {
        // Both spellings must take their signatures from one source, or equal readings look different.
        var word = lowercasedBefore
            ? new ProposalCompareExports.FormSpec("Alpha", [], kept) with { BeforeRejected = true, Lowercase = ([1, 2], []) }
            : new ProposalCompareExports.FormSpec("Alpha", [1, 2], []) with { AfterRejected = true, Lowercase = ([], kept) };

        var report = ReportOf([word], Gold("Alpha"));

        Assert.Equal(held ? new[] { "Alpha" } : [], Holding(report).SelectMany(cause => cause.Words).Distinct());
    }

    [Fact]
    public void ALostReadingOfAWordOutsideTheGoldWordsHoldsNothing()
    {
        var report = ReportOf([Word("w", [1, 2], [1])], inputs => inputs);

        Assert.Equal(TrialGateState.Green, report.Report.Gate!.State);
        Assert.Empty(report.Report.Losses!.LostGoldReadings!);
    }

    [Fact]
    public void OneDeclaredCauseClearsEveryWordThatLostItAndNoOtherCauseAndNoLostWord()
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = PublishGold(fixture.Project,
            Word("one", [1, 2], [1]), Word("two", [3, 2], [3]), Word("other", [1, 4], [1]), Word("gone", [2], []));
        var first = ReadHeld(fixture.Project, proposal);
        var shared = Assert.Single(Holding(first), group => group.WordCount == 2);
        Assert.Equal(["one", "two"], shared.Words);
        var file = Path.Combine(fixture.Root, "lost.txt");
        File.WriteAllLines(file, [shared.DeclarationLine("the affix is retired")]);

        var refreshed = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, RefreshReport: true, ExpectLostReading: file), TestActors.Person);

        Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);
        var report = ReadHeld(fixture.Project, proposal);
        Assert.Equal(["other"], Assert.Single(Holding(report)).Words);
        var declared = Assert.Single(report.Report.Losses!.LostGoldReadings!, group => group.Reason is not null);
        Assert.Equal(("the affix is retired", 2L), (declared.Reason, declared.WordCount));
        Assert.Equal(TrialGateState.Loss, report.Report.Gate!.State);
        Assert.Equal(["gone"], report.Report.Gate.UnexpectedLosses);
    }

    [Fact]
    public void RefreshWithExpectLostReadingClearsUndeclaredPartialLossesCount()
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = PublishGold(fixture.Project, Word("one", [1, 2], [1]), Word("two", [3, 2], [3]));
        var first = ReadHeld(fixture.Project, proposal);
        Assert.NotEqual(TrialGateState.Green, first.Report.Gate!.State);
        Assert.Equal(2, first.Report.Losses!.PartialLosses!.WordCount);
        Assert.Equal(2, first.Report.Losses!.PartialLosses!.UndeclaredWordCount);

        var cause = Assert.Single(Holding(first));
        var file = Path.Combine(fixture.Root, "lost.txt");
        File.WriteAllLines(file, [cause.DeclarationLine("retired affix")]);

        var refreshed = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, RefreshReport: true, ExpectLostReading: file), TestActors.Person);

        Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);
        using var doc = System.Text.Json.JsonDocument.Parse(refreshed.Value!.Json);
        var gate = doc.RootElement.GetProperty("gate");
        var counts = doc.RootElement.GetProperty("counts");
        Assert.Equal("green", gate.GetProperty("state").GetString());
        Assert.Equal(2, counts.GetProperty("partialLosses").GetInt64());
        Assert.Equal(0, counts.GetProperty("undeclaredPartialLosses").GetInt64());
        var report = ReadHeld(fixture.Project, proposal);
        Assert.Equal(2, report.Report.Losses!.PartialLosses!.WordCount);
        Assert.Equal(0, report.Report.Losses!.PartialLosses!.UndeclaredWordCount);
    }

    [Fact]
    public void RefreshWithPartialExpectLostReadingKeepsPartiallyWaivedWordUndeclared()
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = PublishGold(fixture.Project, Word("one", [1, 2, 3], [1]));
        var first = ReadHeld(fixture.Project, proposal);
        Assert.Equal(2, Holding(first).Length);
        Assert.Equal(1, first.Report.Losses!.PartialLosses!.WordCount);
        Assert.Equal(1, first.Report.Losses!.PartialLosses!.UndeclaredWordCount);

        var file = Path.Combine(fixture.Root, "lost.txt");
        File.WriteAllLines(file, [Holding(first)[0].DeclarationLine("only one cause waived")]);

        var refreshed = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, RefreshReport: true, ExpectLostReading: file), TestActors.Person);

        Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);
        using var doc = System.Text.Json.JsonDocument.Parse(refreshed.Value!.Json);
        var gate = doc.RootElement.GetProperty("gate");
        var counts = doc.RootElement.GetProperty("counts");
        Assert.NotEqual("green", gate.GetProperty("state").GetString());
        Assert.Equal(1, counts.GetProperty("partialLosses").GetInt64());
        Assert.Equal(1, counts.GetProperty("undeclaredPartialLosses").GetInt64());
    }

    [Fact]
    public void ALineThatNamesNoCauseIsRefused()
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = PublishGold(fixture.Project, Word("w", [1, 2], [1]));
        var file = Path.Combine(fixture.Root, "lost.txt");
        File.WriteAllLines(file, ["w\t<reason>"]);

        var refused = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, RefreshReport: true, ExpectLostReading: file), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Contains("--expect-lost-reading line 1", refused.Refusal!.Message, StringComparison.Ordinal);
        Assert.Contains("Example line: walked\t", refused.Refusal.Message, StringComparison.Ordinal);
    }

    // The declared set's own word is measured too, so only the change under test can hold.
    [Fact]
    public void AReadingThatChangedOnlyItsFeatureValuesIsCountedApartFromALostReading()
    {
        using var fixture = new SqliteProjectFixture();
        var singular = FeatureId(2);
        var plural = FeatureId(3);
        var proposal = PublishGold(fixture.Project,
            Changed("restated", [Featured(1, singular)], [Featured(1, plural)]),
            Changed("both", [Featured(4, singular), Featured(5, singular)], [Featured(4, plural)]));

        var report = ReadHeld(fixture.Project, proposal);

        var partial = report.Report.Losses!.PartialLosses!;
        Assert.Equal(1, partial.WordCount);
        Assert.Equal(1, partial.FeatureOnly!.WordCount);
        Assert.Equal([(singular, "removed", 1L), (plural, "added", 1L)],
            partial.FeatureOnly.Changes.Select(change => (change.Value, change.Change, change.Count))
                .OrderByDescending(change => change.Change));
        Assert.All(partial.FeatureOnly.Changes, change => Assert.Equal((FeatureId(1), "restated"), (change.Feature, change.ExampleWord)));
        AssertPublishedSchema(JsonSerializer.Serialize<TrialReviewResult>(report, ReviewJson.Options));
        var summary = JsonNode.Parse(ProposalTrialReads.Run(new ProposalTrialRequest(fixture.Project, proposal), TestActors.Person)
            .Value!.Json)!["counts"]!;
        Assert.Equal(1, summary["partialLosses"]!.GetValue<long>());
        Assert.Equal(1, summary["featureOnlyChanges"]!["words"]!.GetValue<long>());
        var text = SIL.Motif.Cli.Rendering.TrialReviewTextRenderer.Render(report);
        Assert.Contains("Reading changed: ", text, StringComparison.Ordinal);
        Assert.Contains($"{FeatureId(1)}={singular} removed, 1 word", text, StringComparison.Ordinal);
    }

    [Fact]
    public void NarrowedUnresolvedStemSensesAndAffixAllomorphSwapsAreReportedApartFromPartialLosses()
    {
        using var fixture = new SqliteProjectFixture();
        static string Cid(int n, short k) => CanonicalId.FromGuid(new Guid(n, k, 0, new byte[8])).Value;
        string s1 = Cid(1, 4), s2 = Cid(2, 4), s3 = Cid(3, 4);
        ParseAnalysis WithMorphemes(int stemEntry, int stemMsa, int stemAllo, string? stemSense, string[] stemCands,
            int? affixEntry = null, int? affixMsa = null, int? affixAllo = null)
        {
            var stem = new ReadingMorpheme(Cid(stemEntry, 1), stemSense, [.. stemCands],
                stemSense is not null ? ReadingSenseStatus.Resolved
                    : stemCands.Length > 1 ? ReadingSenseStatus.Ambiguous : ReadingSenseStatus.Unresolved,
                Cid(stemMsa, 2), Cid(stemAllo, 3), null, IsStem: true, Derivation: null, []);
            var morphs = new List<ReadingMorpheme> { stem };
            var parseMorphs = new List<ParseMorph> { new(Morph(stemEntry, 1), Morph(stemMsa, 2), null, null) };
            var acceptance = new List<ReadingAcceptance> { ReadingAcceptance.LexiconBacked };
            if (affixEntry is { } ae && affixMsa is { } am && affixAllo is { } aa)
            {
                morphs.Add(new ReadingMorpheme(Cid(ae, 1), null, [], ReadingSenseStatus.Unresolved,
                    Cid(am, 2), Cid(aa, 3), null, IsStem: false, Derivation: null, []));
                parseMorphs.Add(new ParseMorph(Morph(aa, 3), Morph(am, 2), null, null));
                acceptance.Add(ReadingAcceptance.LexiconBacked);
            }
            return new ParseAnalysis(parseMorphs)
            {
                Signature = new ReadingSignature([.. morphs]),
                MorphemeAcceptance = acceptance,
            };
        }

        var proposal = PublishGold(fixture.Project,
            Changed("narrowed",
                [WithMorphemes(1, 1, 1, null, [s1, s2, s3])],
                [WithMorphemes(1, 1, 1, null, [s1, s2])]),
            Changed("affixswap",
                [WithMorphemes(2, 2, 2, s1, [], affixEntry: 10, affixMsa: 10, affixAllo: 100)],
                [WithMorphemes(2, 2, 2, s1, [], affixEntry: 10, affixMsa: 10, affixAllo: 101)]),
            Changed("both",
                [WithMorphemes(4, 4, 4, s1, []), WithMorphemes(5, 5, 5, s2, [])],
                [WithMorphemes(4, 4, 4, s1, [])]));

        var report = ReadHeld(fixture.Project, proposal);
        var partial = report.Report.Losses!.PartialLosses!;
        Assert.Equal(1, partial.WordCount);
        Assert.Equal(1, partial.AllomorphOnly!.WordCount);
        var allo = Assert.Single(partial.AllomorphOnly.Changes);
        Assert.Equal((Cid(10, 1), Cid(10, 2), Cid(100, 3), Cid(101, 3), 1L, "affixswap"),
            (allo.EntryId, allo.MsaId, allo.OldAllomorphId, allo.NewAllomorphId, allo.Count, allo.ExampleWord));

        Assert.Equal(1, partial.SenseReduced!.WordCount);
        var sense = Assert.Single(partial.SenseReduced.Changes);
        Assert.Equal((Cid(1, 1), Cid(1, 2), 1L, "narrowed"),
            (sense.EntryId, sense.MsaId, sense.Count, sense.ExampleWord));
        Assert.Equal([s3], sense.RemovedSenseIds);

        AssertPublishedSchema(JsonSerializer.Serialize<TrialReviewResult>(report, ReviewJson.Options));
        var summary = JsonNode.Parse(ProposalTrialReads.Run(new ProposalTrialRequest(fixture.Project, proposal), TestActors.Person)
            .Value!.Json)!["counts"]!;
        Assert.Equal(1, summary["partialLosses"]!.GetValue<long>());
        Assert.Equal(1, summary["allomorphOnlyChanges"]!["words"]!.GetValue<long>());
        Assert.Equal(1, summary["senseReducedChanges"]!["words"]!.GetValue<long>());

        var text = SIL.Motif.Cli.Rendering.TrialReviewTextRenderer.Render(report);
        Assert.Contains("Allomorph changed: ", text, StringComparison.Ordinal);
        Assert.Contains("Senses narrowed: ", text, StringComparison.Ordinal);
        Assert.Contains("1 sense removed from reading, 1 word (not a lost reading; e.g. narrowed)", text, StringComparison.Ordinal);
        Assert.Equal(TrialGateState.Unmeasured, report.Report.Gate!.State);
        var lostGold = Assert.Single(report.Report.Gate.Holds!, hold => hold.Kind == TrialHoldKind.LostGoldReadings);
        Assert.Contains("narrowed", lostGold.Words);
        Assert.DoesNotContain("affixswap", lostGold.Words);
    }

    [Fact]
    public void ResolvePartialNamesResolvesRealEntryAllomorphAndSenseNames()
    {
        using var cache = pristine.NewScratch();
        ILexEntry affixEntry = null!, stemEntry = null!;
        IMoAffixAllomorph alloA = null!, alloB = null!;
        ILexSense sense1 = null!, sense2 = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            affixEntry = services.GetInstance<ILexEntryFactory>().Create();
            alloA = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            affixEntry.LexemeFormOA = alloA;
            alloA.Form.set_String(cache.DefaultVernWs, "-a");
            alloB = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            affixEntry.AlternateFormsOS.Add(alloB);
            alloB.Form.set_String(cache.DefaultVernWs, "-b");
            var affixSense = services.GetInstance<ILexSenseFactory>().Create();
            affixEntry.SensesOS.Add(affixSense);
            affixSense.Gloss.set_String(cache.DefaultAnalWs, "PL");

            stemEntry = services.GetInstance<ILexEntryFactory>().Create();
            var stemForm = services.GetInstance<IMoStemAllomorphFactory>().Create();
            stemEntry.LexemeFormOA = stemForm;
            stemForm.Form.set_String(cache.DefaultVernWs, "kat");
            sense1 = services.GetInstance<ILexSenseFactory>().Create();
            stemEntry.SensesOS.Add(sense1);
            sense1.Gloss.set_String(cache.DefaultAnalWs, "cat");
            sense2 = services.GetInstance<ILexSenseFactory>().Create();
            stemEntry.SensesOS.Add(sense2);
            sense2.Gloss.set_String(cache.DefaultAnalWs, "kitty");
        });

        var partial = new TrialPartialLosses(0, 0)
        {
            AllomorphOnly = new TrialAllomorphOnlyChanges(2, [new AllomorphChangeGroup(
                CanonicalId.FromGuid(affixEntry.Guid).Value, "msa",
                CanonicalId.FromGuid(alloA.Guid).Value, CanonicalId.FromGuid(alloB.Guid).Value, 2, "w")]),
            SenseReduced = new TrialSenseReducedChanges(1, [new SenseReducedGroup(
                CanonicalId.FromGuid(stemEntry.Guid).Value, "msa",
                [CanonicalId.FromGuid(sense1.Guid).Value, CanonicalId.FromGuid(sense2.Guid).Value], 1, "kat")]),
        };

        var named = TrialAlertReader.ResolvePartialNames(cache, partial);
        var allo = Assert.Single(named.AllomorphOnly!.Changes);
        Assert.Equal(("-a (PL)", "-a", "-b"), (allo.EntryId, allo.OldAllomorphId, allo.NewAllomorphId));
        var sense = Assert.Single(named.SenseReduced!.Changes);
        Assert.Equal("kat (cat)", sense.EntryId);
        Assert.Equal(["cat", "kitty"], sense.RemovedSenseIds);
    }

    [Fact]
    public void AWordStoppedOnBothSidesWithAReadingIsNotSaidToHaveFinishedInTheBaseline()
    {
        using var fixture = new SqliteProjectFixture();
        var stopped = Changed("slow", [Featured(1, FeatureId(2))], [Featured(1, FeatureId(2))]);
        AssessedWord Capped(AssessedWord row) => row with
        {
            Outcome = "capped", IsIncomplete = true, Morphology = row.Morphology! with { Capped = true },
            Correctness = MorphologyCorrectness.Compare(row.Morphology! with { Capped = true }, []),
        };
        var rows = stopped.Rows!.Value;

        var gate = ReadHeld(fixture.Project,
            PublishGold(fixture.Project, stopped with { Rows = (Capped(rows.Before!), Capped(rows.After!)) })).Report.Gate!;

        Assert.Equal(TrialGateState.Unmeasured, gate.State);
        Assert.Contains("had a Reading or finished in the Baseline", gate.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void AFeatureOnlyChangeIsNamedWithTheProjectsFeatureAndValue()
    {
        using var cache = pristine.NewScratch();
        IFsClosedFeature number = null!;
        IFsSymFeatVal singular = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var system = cache.LangProject.MsFeatureSystemOA ??= services.GetInstance<IFsFeatureSystemFactory>().Create();
            number = services.GetInstance<IFsClosedFeatureFactory>().Create();
            system.FeaturesOC.Add(number);
            number.Name.set_String(cache.DefaultAnalWs, "number");
            singular = services.GetInstance<IFsSymFeatValFactory>().Create();
            number.ValuesOC.Add(singular);
            singular.Name.set_String(cache.DefaultAnalWs, "sg");
        });

        var named = Assert.Single(TrialAlertReader.ResolveNames(cache, [new FeatureChangeGroup("morpheme",
            CanonicalId.FromGuid(number.Guid).Value, CanonicalId.FromGuid(singular.Guid).Value, "removed", 2, "cats")]));

        Assert.Equal(("number", "sg", "removed", 2L), (named.Feature, named.Value, named.Change, named.Count));
    }

    private static readonly Lazy<Json.Schema.JsonSchema> PublishedReportSchema = new(() =>
    {
        using var stream = typeof(ReportView).Assembly.GetManifestResourceStream(
            "SIL.Motif.Contract.Schemas.proposal-review-report.schema.json")!;
        return Json.Schema.JsonSchema.FromText(new StreamReader(stream).ReadToEnd());
    });

    private static void AssertPublishedSchema(string json)
    {
        using var document = JsonDocument.Parse(json);
        var result = PublishedReportSchema.Value
            .Evaluate(document.RootElement, new Json.Schema.EvaluationOptions { OutputFormat = Json.Schema.OutputFormat.List });
        Assert.True(result.IsValid, string.Join("; ", (result.Details ?? []).Where(detail => !detail.IsValid && detail.Errors is not null)
            .Select(detail => detail.InstanceLocation + " " + detail.EvaluationPath + " " + string.Join(",", detail.Errors!.Values))));
    }

    private static string FeatureId(int number) => CanonicalId.FromGuid(new Guid(number, 7, 0, new byte[8])).Value;

    private static ParseAnalysis Featured(int number, string value)
    {
        var bare = TrialReadingDeltaTests.Sig(number).Morphemes[0];
        var signature = new ReadingSignature([bare with
        {
            FeatureValues = [new ReadingFeatureValue(ReadingFeatureRole.Inflection, [FeatureId(1)], [value])],
        }]);
        return new([new ParseMorph(Morph(number, 1), Morph(number, 2), null, null)])
        {
            Signature = signature, MorphemeAcceptance = [ReadingAcceptance.LexiconBacked],
        };
    }

    private static string Morph(int number, int part) => new Guid(number, (short)part, 0, new byte[8]).ToString("D");

    private static ProposalCompareExports.FormSpec Changed(string form, ParseAnalysis[] before, ParseAnalysis[] after)
    {
        AssessedWord Row(ParseAnalysis[] readings)
        {
            var evidence = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, form, 1, false, false, false, readings, []);
            return new AssessedWord(form, "analysed", [])
            {
                Morphology = evidence, Correctness = MorphologyCorrectness.Compare(evidence, []),
            };
        }
        return new ProposalCompareExports.FormSpec(form, [], []) { Rows = (Row(before), Row(after)) };
    }

    private static string PublishGold(string project, params ProposalCompareExports.FormSpec[] forms)
    {
        DeclareSets(project, 1);
        return Publish(project, [.. forms, Word("same", [9], [9])], freeze: true);
    }

    private static AvailableTrialResult ReadHeld(string project, string proposal)
    {
        var read = TrialReviewReads.ReadJobAfterWait(project, MotifProductVersion.CurrentText, proposal, "job/held",
            TimeSpan.FromMinutes(1));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        return Assert.IsType<AvailableTrialResult>(read.Value);
    }

    private static Func<FrozenReviewInputs, FrozenReviewInputs> Approved(string word) => inputs => inputs with
    {
        Cases = [.. inputs.Cases.Select(planned => planned.Word == word
            ? planned with
            {
                Assertions = [new ReviewAssertion("approved", "reading", null, ReferenceAuthority.Human, "actor", "1",
                    true, false, true, [])],
            }
            : planned)],
    };

    private static AvailableTrialResult ReportOf(ProposalCompareExports.FormSpec[] forms,
        Func<FrozenReviewInputs, FrozenReviewInputs> memberships, string[]? open = null, string[]? capped = null,
        string[]? doubled = null)
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = Publish(fixture.Project, forms, memberships: memberships, open: open, capped: capped, doubled: doubled);
        var read = TrialReviewReads.ReadJobAfterWait(fixture.Project, MotifProductVersion.CurrentText, proposal, "job/held",
            TimeSpan.FromMinutes(1));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        return Assert.IsType<AvailableTrialResult>(read.Value);
    }

    // The published schema closes the object, so every property of the answer is declared.
    private static void AssertMatchesSchema(string json, string definition, string property)
    {
        using var stream = typeof(ReportView).Assembly.GetManifestResourceStream(
            "SIL.Motif.Contract.Schemas.proposal-review-report.schema.json")!;
        var declared = JsonNode.Parse(stream)!["$defs"]![definition]!["properties"]!.AsObject();
        Assert.True(declared.ContainsKey(property), property);
        Assert.All(JsonNode.Parse(json)!.AsObject(), item => Assert.True(declared.ContainsKey(item.Key), item.Key));
    }

    // A project with analysed Texts, no Baseline and no Source.
    private string TextsOnlyProjectWithoutBaseline()
    {
        using var cache = pristine.NewScratch();
        SeededProject.SeedText(cache, pristine.Seed);
        new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);
        return cache.ProjectId.Path;
    }

    // A project with analysed Texts, a current Baseline and no Source.
    private string TextsOnlyProject(out string root)
    {
        string project;
        using (var cache = pristine.NewScratch())
        {
            SeededProject.SeedText(cache, pristine.Seed);
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);
            project = cache.ProjectId.Path;
        }
        root = Directory.CreateTempSubdirectory("motif-gate-hold-").FullName;
        Assert.True(SIL.Motif.Commands.Baselines.BaselineCaptureCommand.Capture(
            new SIL.Motif.Commands.Baselines.BaselineCaptureRequest(project), root).Succeeded);
        return project;
    }

    private static TrialGate GateOf(ProposalCompareExports.FormSpec[] forms, string[]? canary = null,
        TrialAffected? affected = null)
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = Publish(fixture.Project, forms, canary, affected);
        var read = TrialReviewReads.ReadJobAfterWait(fixture.Project, MotifProductVersion.CurrentText, proposal, "job/held",
            TimeSpan.FromMinutes(1));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        return Assert.IsType<AvailableTrialResult>(read.Value).Gate!;
    }

    private static string Publish(string project, ProposalCompareExports.FormSpec[] forms, string[]? canary = null,
        TrialAffected? affected = null, bool freeze = false,
        Func<FrozenReviewInputs, FrozenReviewInputs>? memberships = null, string[]? open = null, string[]? capped = null,
        string[]? doubled = null, string? work = null, string[]? lost = null)
    {
        var proposal = "";
        var result = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, located) =>
        {
            proposal = ProposalCompareExports.AddTrial(database, located, forms, jobId: "job/held", canaryWords: canary,
                affected: affected, expectedOpen: open, expectedCapped: capped, expectedGoldDoubled: doubled, expectedWork: work, expectedLostReadings: lost, freeze: freeze
                    ? inputs => WithDeclaredSets(located, inputs)
                    : memberships);
            ProposalCompareExports.RecordCurrentBaseline(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(result.Succeeded, result.Refusal?.Message);
        return proposal;
    }

    private static FrozenReviewInputs WithDeclaredSets(ProjectLocator project, FrozenReviewInputs inputs)
    {
        var configuration = new ProjectConfigurationReader().Read(project);
        var folder = Path.GetDirectoryName(project.FullFwDataPath)!;
        inputs = inputs with
        {
            Sets = [.. configuration.GateWordSets!.Select(id => new ReviewSetBinding(id, id, "regression", "members", "expectations",
                ReviewWordSetManifestReader.Read(Path.Combine(folder, id + ".jsonl"), "regression").SourceDigest, []))],
            Cases = [.. inputs.Cases.Select(planned => planned with
            {
                Memberships = [.. configuration.GateWordSets!.Select(id => new ReviewMembership(id, id, "regression", 1, null, null, []))],
            })],
        };
        return inputs with { DeclaredGate = DeclaredTrialGatePolicy.Capture(configuration, inputs) };
    }

    private static void DeclareSets(string project, int count)
    {
        var located = new ProjectLocator(project, Path.GetFileNameWithoutExtension(project));
        var ids = Enumerable.Range(0, count).Select(index => "set" + index).ToArray();
        var toml = new StringBuilder("[gate]\nword-sets = [" + string.Join(", ", ids.Select(id => $"\"{id}\"")) + "]\n");
        foreach (var id in ids)
        {
            toml.Append($"[[review-word-set]]\nid = \"{id}\"\nname = \"{id}\"\nrole = \"regression\"\nmanifest = \"{id}.jsonl\"\n");
            File.WriteAllLines(Path.Combine(Path.GetDirectoryName(project)!, id + ".jsonl"),
            [
                "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}",
                "{\"caseId\":\"" + id + "\",\"word\":\"same\",\"writingSystemId\":\"qaa\",\"source\":{\"citation\":\"s\"},\"expectationRefs\":[]}",
            ]);
        }
        File.WriteAllText(ProjectConfigurationReader.PathFor(located), toml.ToString());
    }
}
