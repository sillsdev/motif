using SIL.Motif.App;
using SIL.Motif.App.ViewModels;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.App;

public sealed class ProposalDifferenceViewModelTests
{
    private const string Project = @"C:\projects\one.fwdata";

    private static (ProposalDifferenceViewModel Model, ProposalDifferenceFixture Fixture, List<string> Opened) Make(
        ProposalDifferenceFixture? fixture = null)
    {
        fixture ??= new ProposalDifferenceFixture();
        var opened = new List<string>();
        return (new ProposalDifferenceViewModel(fixture.Read, opened.Add), fixture, opened);
    }

    private static DifferenceChipViewModel Chip(IEnumerable<DifferenceChipViewModel> chips, string label) =>
        Assert.Single(chips, chip => chip.Label == label);

    [UiThreadFact]
    public async Task ADifferenceThatWasNeverSavedLeavesTheSectionOpenToOfferMakingOne()
    {
        var model = new ProposalDifferenceViewModel(
            (_, _) => Task.FromResult(CommandOutcome<ProposalDifferenceResponse>.Refused(
                new Refusal(RefusalCodes.DifferenceNone, FailureReason.NotFound, "No saved Difference."))),
            _ => { });

        await model.LoadAsync(Project, "proposal/one");

        Assert.Equal(ProposalDifferenceState.Absent, model.State);
        Assert.True(model.IsVisible);
        Assert.Null(model.ShownRefusal);
    }

    [UiThreadFact]
    public async Task AnotherRefusalIsShownInTheWindowsWords()
    {
        var model = new ProposalDifferenceViewModel(
            (_, _) => Task.FromResult(CommandOutcome<ProposalDifferenceResponse>.Refused(
                new Refusal("store.busy", FailureReason.Busy, "The store is busy."))),
            _ => { });

        await model.LoadAsync(Project, "proposal/one");

        Assert.Equal(ProposalDifferenceState.Refused, model.State);
        Assert.NotNull(model.ShownRefusal);
        Assert.True(model.IsVisible);
    }

    [UiThreadFact]
    public async Task TheSummaryIsReadFirstWithNoFilterAndShownAsCountsAndChips()
    {
        var (model, fixture, _) = Make();

        await model.LoadAsync(Project, "proposal/one");

        var request = Assert.Single(fixture.Requests);
        Assert.Equal(Project, request.ProjectPath);
        Assert.Equal("proposal/one", request.ProposalId);
        Assert.Null(request.DifferenceId);
        Assert.False(request.CouldBeBad);
        Assert.Null(request.Bucket);
        Assert.Equal(ProposalDifferenceState.Shown, model.State);
        Assert.Equal("15 words to check, 4 words improved", model.HeadlineText);
        Assert.Equal("Compared 30 words (60 occurrences) in Genesis 1.", model.ComparedText);
        Assert.Equal("2 occurrences could not be matched to one measured word.", model.UnboundText);
        Assert.Equal("Not in this Text: 3 words the Trial measured.", model.OutsideText);
        Assert.Equal([MotifAppStrings.ProposalDifferenceNoteParser], model.Notes);
        Assert.Equal(
            ["Words to Check", "Lost an Approved Analysis", "Analyses Changed"], model.CheckChips.Select(chip => chip.Label));
        Assert.Equal([15, 10, 5], model.CheckChips.Select(chip => chip.Count));
        Assert.Equal(["Now One Approved Match"], model.ImprovedChips.Select(chip => chip.Label));
        Assert.Equal(["One Approved Match → No Approved Match", "No Parse → One Approved Match"],
            model.MovedChips.Select(chip => chip.Label));
        Assert.Equal(["Stopped at the Step Limit"], model.LimitationChips.Select(chip => chip.Label));
        Assert.Equal(ProposalDifferenceViewModel.PageSize, model.Words.Count);
        Assert.Equal("Showing 25 of 30.", model.WordsStatusText);
        Assert.True(model.CanShowMoreWords);
        Assert.All(model.CheckChips.Concat(model.MovedChips), chip => Assert.True(chip.CanChoose));
    }

    [UiThreadFact]
    public async Task NoLabelShowsAWireCodeOrARetiredWord()
    {
        var (model, _, _) = Make();
        await model.LoadAsync(Project, "proposal/one");

        var labels = Enum.GetValues<ProposalDifferenceBucket>().Select(ProposalDifferenceWords.Bucket)
            .Concat(Enum.GetValues<HumanAgreementLimitation>().Select(ProposalDifferenceWords.Limitation))
            .Concat(Enum.GetValues<HumanAgreementApprovalState>()
                .Select(state => ProposalDifferenceWords.State(ProposalDifferenceWords.Code(state))))
            .Concat(model.MovedChips.Select(chip => chip.Label))
            .Append(model.HeadlineText).Append(model.ComparedText).Append(model.UnboundText).Append(model.OutsideText)
            .Concat(model.Notes).ToArray();

        Assert.All(labels, label => Assert.DoesNotContain("delta.", label, StringComparison.Ordinal));
        Assert.All(labels, label => Assert.DoesNotContain(" ms", label, StringComparison.Ordinal));
        WindowWordsTests.AssertWindowWords(labels);
        Assert.Equal(Enum.GetValues<ProposalDifferenceBucket>().Length,
            Enum.GetValues<ProposalDifferenceBucket>().Select(ProposalDifferenceWords.Bucket).Distinct().Count());
    }

    [UiThreadFact]
    public async Task ChoosingACategoryFiltersTheWordsAndChoosingItAgainLiftsTheFilter()
    {
        var (model, fixture, _) = Make();
        await model.LoadAsync(Project, "proposal/one");
        var regression = Chip(model.CheckChips, "Lost an Approved Analysis");

        regression.ChooseCommand.Execute(null);
        await Task.Yield();

        var request = fixture.Requests[^1];
        Assert.Equal("delta.regression", request.Bucket);
        Assert.Equal("difference/one", request.DifferenceId);
        Assert.Equal(0, request.CursorOffset());
        Assert.True(regression.IsActive);
        Assert.True(model.HasFilter);
        Assert.Equal(10, model.MatchingWords);
        Assert.Equal(10, model.Words.Count);
        Assert.False(model.CanShowMoreWords);

        regression.ChooseCommand.Execute(null);
        await Task.Yield();

        Assert.Null(fixture.Requests[^1].Bucket);
        Assert.False(regression.IsActive);
        Assert.False(model.HasFilter);
        Assert.Equal(30, model.MatchingWords);
    }

    [UiThreadFact]
    public async Task AWordsToCheckChipAMovedChipAndALimitChipEachReachTheQuery()
    {
        var (model, fixture, _) = Make();
        await model.LoadAsync(Project, "proposal/one");

        Chip(model.CheckChips, "Words to Check").ChooseCommand.Execute(null);
        await Task.Yield();
        Assert.True(fixture.Requests[^1].CouldBeBad);
        Assert.Equal(15, model.MatchingWords);

        Chip(model.MovedChips, "No Parse → One Approved Match").ChooseCommand.Execute(null);
        await Task.Yield();
        Assert.Equal("no-parse", fixture.Requests[^1].BeforeState);
        Assert.Equal("approved-unique", fixture.Requests[^1].AfterState);
        Assert.True(fixture.Requests[^1].CouldBeBad);
        Assert.Equal(0, model.MatchingWords);

        model.ClearFiltersCommand.Execute(null);
        await Task.Yield();
        Assert.False(fixture.Requests[^1].CouldBeBad);
        Assert.Null(fixture.Requests[^1].BeforeState);
        Assert.False(model.HasFilter);

        Chip(model.LimitationChips, "Stopped at the Step Limit").ChooseCommand.Execute(null);
        await Task.Yield();
        Assert.Equal("capped", fixture.Requests[^1].Limitation);
        Assert.Equal(2, model.MatchingWords);
        Assert.All(model.LimitationChips, chip => Assert.True(chip.IsActive));
    }

    [UiThreadFact]
    public async Task ShowMoreWordsReadsTheNextPageAndAppendsIt()
    {
        var (model, fixture, _) = Make();
        await model.LoadAsync(Project, "proposal/one");

        model.ShowMoreWordsCommand.Execute(null);
        await Task.Yield();

        Assert.Equal(25, fixture.Requests[^1].CursorOffset());
        Assert.Equal(30, model.Words.Count);
        Assert.Equal("word29", model.Words[^1].Label);
        Assert.False(model.CanShowMoreWords);
        Assert.Equal("Showing 30 of 30.", model.WordsStatusText);
    }

    [UiThreadFact]
    public async Task ChoosingAWordListsItsPlacesAPageAtATimeAndCanOpenIt()
    {
        var (model, fixture, opened) = Make(new ProposalDifferenceFixture { PlacesPerWord = 30 });
        await model.LoadAsync(Project, "proposal/one");

        model.Words[3].ChooseCommand.Execute(null);
        await Task.Yield();

        var request = fixture.Requests[^1];
        Assert.Equal("word03", request.Word);
        Assert.Equal("difference/one", request.DifferenceId);
        Assert.Equal(0, request.CursorOffset());
        Assert.Equal("Places of word03", model.SelectedWordTitle);
        Assert.Equal("One Approved Match → No Approved Match", model.SelectedWordMovedText);
        Assert.Equal("Lost an Approved Analysis", model.SelectedWordBucketsText);
        Assert.Equal(25, model.Places.Count);
        Assert.Equal("Line 1, word 1", model.Places[0]);
        Assert.True(model.CanShowMorePlaces);
        Assert.True(model.Words[3].IsActive);

        model.ShowMorePlacesCommand.Execute(null);
        await Task.Yield();

        Assert.Equal(25, fixture.Requests[^1].CursorOffset());
        Assert.Equal(30, model.Places.Count);
        Assert.False(model.CanShowMorePlaces);

        model.OpenWordCommand.Execute(null);
        Assert.Equal(["word03"], opened);

        model.Words[3].ChooseCommand.Execute(null);
        await Task.Yield();
        Assert.False(model.HasSelectedWord);
        Assert.Empty(model.Places);
    }

    [UiThreadFact]
    public async Task TheListsStopAtTheMostShownAndAskForANarrowerFilter()
    {
        var (model, fixture, _) = Make(new ProposalDifferenceFixture(wordCount: 150) { PlacesPerWord = 150 });
        await model.LoadAsync(Project, "proposal/one");
        Assert.False(model.ShowsNarrowHint);

        for (var page = 0; page < 5 && model.CanShowMoreWords; page++) model.ShowMoreWordsCommand.Execute(null);

        Assert.Equal(ProposalDifferenceViewModel.MostShown, model.Words.Count);
        Assert.False(model.CanShowMoreWords);
        Assert.True(model.ShowsNarrowHint);
        Assert.Equal("Showing 100 of 150.", model.WordsStatusText);

        model.Words[0].ChooseCommand.Execute(null);
        Assert.Equal(ProposalDifferenceViewModel.PageSize, model.Places.Count);
        for (var page = 0; page < 8 && model.CanShowMorePlaces; page++) model.ShowMorePlacesCommand.Execute(null);

        Assert.Equal(ProposalDifferenceViewModel.MostShown, model.Places.Count);
        Assert.False(model.CanShowMorePlaces);
        Assert.True(model.ShowsPlacesStatus);
        Assert.Equal("Showing 100 of 150.", model.PlacesStatusText);
        Assert.Equal(75, fixture.Requests[^1].CursorOffset());
    }

    [UiThreadFact]
    public async Task ADecidedProposalShowsOnlyItsSummaryAndTheChipsOnlyCount()
    {
        var (model, fixture, _) = Make(new ProposalDifferenceFixture(wordDetailKept: false));

        await model.LoadAsync(Project, "proposal/one");

        Assert.Single(fixture.Requests);
        Assert.Equal(ProposalDifferenceState.Shown, model.State);
        Assert.True(model.IsSummaryOnly);
        Assert.False(model.ShowsWordList);
        Assert.Empty(model.Words);
        Assert.Equal("15 words to check, 4 words improved", model.HeadlineText);
        Assert.NotEmpty(model.CheckChips);
        Assert.NotEmpty(model.MovedChips);
        Assert.All(model.CheckChips.Concat(model.MovedChips).Concat(model.LimitationChips),
            chip => Assert.False(chip.CanChoose));
        Assert.False(model.CanShowMoreWords);
    }

    [UiThreadFact]
    public async Task ASlowEarlierReadNeverOverwritesALaterOne()
    {
        var fixture = new ProposalDifferenceFixture();
        var gate = new TaskCompletionSource();
        var calls = 0;
        var model = new ProposalDifferenceViewModel(async (request, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1) await gate.Task;
            return await fixture.Read(request, token);
        }, _ => { });

        var first = model.LoadAsync(Project, "proposal/slow");
        await model.LoadAsync(Project, "proposal/fast");
        gate.SetResult();
        await first;

        Assert.Equal(ProposalDifferenceState.Shown, model.State);
        Assert.Equal("proposal/fast", fixture.Requests[0].ProposalId);
        Assert.Equal(25, model.Words.Count);
    }

    [UiThreadFact]
    public async Task ClearForgetsTheDifference()
    {
        var (model, _, _) = Make();
        await model.LoadAsync(Project, "proposal/one");

        model.Clear();

        Assert.False(model.IsVisible);
        Assert.Null(model.Summary);
        Assert.Empty(model.Words);
        Assert.Empty(model.CheckChips);
    }
    [UiThreadFact]
    public async Task NotesAreTheWindowsOwnWordsWithoutSidesHashesOrTokeniserNames()
    {
        var (model, _, _) = Make();
        await model.LoadAsync(Project, "proposal/one");

        var note = Assert.Single(model.Notes);

        Assert.Equal(MotifAppStrings.ProposalDifferenceNoteParser, note);
        Assert.DoesNotContain("side", note, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch("[0-9a-f]{12}", note);
    }

    [Fact]
    public void EachNoteTheProductWritesHasItsOwnWordsAndAnythingElseIsOneGeneralNote()
    {
        string[] warnings =
        [
            ProposalDifferenceWarnings.ParserDiffers + "1.0 (0123456789ab) and the after side by 1.1 (ba9876543210). A word that differs...",
            ProposalDifferenceWarnings.TokeniserDiffers + "regex 1 and the after side with regex 2, so the two may differ.",
            ProposalDifferenceWarnings.RetryDiffers + " under a longer limit, so the two runs used different effective per-word limits.",
            ProposalDifferenceWarnings.SourceValidated + ": a named non-human agent staged them from cited sources.",
            "A note an older version wrote.",
            "Another old note.",
        ];

        var notes = ProposalDifferenceWords.Notes(warnings);

        Assert.Equal(
        [
            MotifAppStrings.ProposalDifferenceNoteParser, MotifAppStrings.ProposalDifferenceNoteTokeniser,
            MotifAppStrings.ProposalDifferenceNoteRetry, MotifAppStrings.ProposalDifferenceNoteOther,
        ], notes);
        WindowWordsTests.AssertWindowWords(notes);
        Assert.All(notes, text => Assert.DoesNotContain("side", text, StringComparison.OrdinalIgnoreCase));
        Assert.Empty(ProposalDifferenceWords.Notes([]));
    }

    [UiThreadFact]
    public async Task APersonsDecisionsGetTheOrdinaryAdviceAndNoReferenceNote()
    {
        var (model, _, _) = Make();
        await model.LoadAsync(Project, "proposal/one");

        Assert.Equal(MotifAppStrings.ProposalDifferenceAdvice, model.AdviceText);
        Assert.False(model.HasReferenceNote);
        Assert.Empty(model.ReferenceNoteText);
        Assert.False(model.HasUnreadableEvidence);
    }

    [UiThreadFact]
    public async Task ASourceValidatedDifferenceSaysSoAtTheTopAndItsAdviceDoesNotClaimAPersonApprovedAnything()
    {
        var warnings = new[] { ProposalDifferenceWarnings.SourceValidated + ": a named non-human agent staged them." };
        var (model, _, _) = Make(new ProposalDifferenceFixture
        {
            Reference = ProposalDifferenceReferences.SourceValidated, Warnings = warnings,
        });

        await model.LoadAsync(Project, "proposal/one");

        Assert.Equal(MotifAppStrings.ProposalDifferenceAdviceSourceValidated, model.AdviceText);
        Assert.NotEqual(MotifAppStrings.ProposalDifferenceAdvice, model.AdviceText);
        Assert.True(model.HasReferenceNote);
        Assert.Equal(MotifAppStrings.ProposalDifferenceNoteSourceValidated, model.ReferenceNoteText);
        Assert.Empty(model.Notes);
        WindowWordsTests.AssertWindowWords([model.AdviceText, model.ReferenceNoteText]);
        Assert.DoesNotContain("person", model.AdviceText, StringComparison.OrdinalIgnoreCase);
    }

    [UiThreadFact]
    public async Task AnUnreadableAppliedProposalIsNamedAboveTheWordsAndTheWordsStillShow()
    {
        var (model, _, _) = Make(new ProposalDifferenceFixture
        {
            Reference = ProposalDifferenceReferences.SourceValidated,
            Warnings = [ProposalDifferenceWarnings.EvidenceUnreadable + ": 'Stage sita' (proposal/9)."],
            Unreadable = [new("proposal/9", "Stage sita", "The stored revision could not be read.")],
        });

        await model.LoadAsync(Project, "proposal/one");

        Assert.True(model.HasUnreadableEvidence);
        Assert.Contains("Stage sita", model.UnreadableEvidenceText);
        Assert.DoesNotContain("proposal/9", model.UnreadableEvidenceText);
        Assert.NotEmpty(model.Words);
        Assert.Empty(model.Notes);
        WindowWordsTests.AssertWindowWords([model.UnreadableEvidenceText]);
    }

    private static ProposalDifferenceFixture SavedUnreadable(bool wordDetailKept = true) =>
        new(wordDetailKept: wordDetailKept)
        {
            Reference = ProposalDifferenceReferences.SourceValidated,
            Warnings = [ProposalDifferenceWarnings.EvidenceUnreadable + ": 'Stage sita' (proposal/9)."],
            Unreadable = [new("proposal/9", "Stage sita", "The stored revision could not be read.")],
        };

    [UiThreadFact]
    public async Task ADecidedProposalWithNoWordsStillSaysDecisionsWereLeftOut()
    {
        var (model, _, _) = Make(SavedUnreadable(wordDetailKept: false));

        await model.LoadAsync(Project, "proposal/one");

        Assert.Empty(model.Words);
        Assert.True(model.HasUnreadableEvidence);
        Assert.Equal(MotifAppStrings.ProposalDifferenceEvidenceUnreadableSaved, model.UnreadableEvidenceText);
        Assert.DoesNotContain("proposal/9", model.UnreadableEvidenceText);
        WindowWordsTests.AssertWindowWords([model.UnreadableEvidenceText]);
    }

    [UiThreadFact]
    public async Task AFilterThatMatchesNothingStillSaysDecisionsWereLeftOut()
    {
        var (model, fixture, _) = Make(SavedUnreadable());
        await model.LoadAsync(Project, "proposal/one");
        Assert.Contains("Stage sita", model.UnreadableEvidenceText);

        fixture.NoWordsMatch = true;
        Chip(model.CheckChips, "Lost an Approved Analysis").ChooseCommand.Execute(null);
        await Task.Yield();

        Assert.Empty(model.Words);
        Assert.True(model.HasUnreadableEvidence);
        Assert.Equal(MotifAppStrings.ProposalDifferenceEvidenceUnreadableSaved, model.UnreadableEvidenceText);
    }

    [UiThreadFact]
    public async Task ADifferenceThatLeftNothingOutSaysNothingWhenItHasNoWords()
    {
        var (model, _, _) = Make(new ProposalDifferenceFixture(wordDetailKept: false)
            { Reference = ProposalDifferenceReferences.SourceValidated });

        await model.LoadAsync(Project, "proposal/one");

        Assert.False(model.HasUnreadableEvidence);
    }

    [UiThreadFact]
    public async Task AChosenWordSaysWhyItsDecisionsWereStagedInTheWindowsWords()
    {
        var evidence = new ProposalDifferenceWordEvidence[]
        {
            new("wordform/1", "wordform", "misspelled-typo"),
            new("analysis/1", "analysis", "source-approved", "Source validation", "approves"),
        };
        var (model, _, _) = Make(new ProposalDifferenceFixture
        {
            Reference = ProposalDifferenceReferences.SourceValidated, FirstWordEvidence = evidence,
        });
        await model.LoadAsync(Project, "proposal/one");
        Assert.False(model.HasSelectedWordEvidence);

        model.Words[0].ChooseCommand.Execute(null);
        await Task.Yield();

        Assert.True(model.HasSelectedWordEvidence);
        Assert.Contains(MotifAppStrings.DifferenceEvidenceTierTypo, model.SelectedWordEvidenceText);
        Assert.Contains(MotifAppStrings.DifferenceEvidenceTierSourceApproved, model.SelectedWordEvidenceText);
        Assert.Contains("Source validation", model.SelectedWordEvidenceText);
        Assert.DoesNotContain("misspelled-typo", model.SelectedWordEvidenceText);
        Assert.DoesNotContain("wordform/1", model.SelectedWordEvidenceText);
        WindowWordsTests.AssertWindowWords([model.SelectedWordEvidenceText]);

        model.Words[1].ChooseCommand.Execute(null);
        await Task.Yield();
        Assert.False(model.HasSelectedWordEvidence);
    }

    [Fact]
    public void AWordWithManyEvidenceRecordsShowsTheFirstFiveAndSaysThereAreMore()
    {
        var many = Enumerable.Range(0, 8).Select(index =>
            new ProposalDifferenceWordEvidence($"analysis/{index}", "analysis", "source-approved", $"Agent {index}", "approves"))
            .ToArray();

        var text = ProposalDifferenceWords.Evidence(many);

        Assert.Contains("Agent 4", text);
        Assert.DoesNotContain("Agent 5", text);
        Assert.EndsWith("…", text);
        Assert.DoesNotContain("…", ProposalDifferenceWords.Evidence(many.Take(5).ToArray()));
    }

    [Fact]
    public void EveryEvidenceTierTheProductWritesHasItsOwnLabel()
    {
        string[] tiers =
        [
            "source-approved", "valid-attested", "valid-productive", "misspelled-typo", "ill-formed",
            "nonstandard-variant", "join-split", "name-foreign-number", "undecided",
        ];

        var labels = tiers.Select(ProposalDifferenceWords.EvidenceTier).ToList();

        Assert.Equal(tiers.Length, labels.Distinct().Count());
        WindowWordsTests.AssertWindowWords(labels);
    }

    [UiThreadTheory]
    [InlineData("filter")]
    [InlineData("more")]
    [InlineData("word")]
    public async Task AProposalDecidedFromOutsideWhileOpenBecomesSummaryOnlyOnTheNextRead(string action)
    {
        var (model, fixture, _) = Make();
        await model.LoadAsync(Project, "proposal/one");
        Assert.False(model.IsSummaryOnly);
        fixture.WordDetailKept = false;

        switch (action)
        {
            case "filter": Chip(model.CheckChips, "Lost an Approved Analysis").ChooseCommand.Execute(null); break;
            case "more": model.ShowMoreWordsCommand.Execute(null); break;
            default: model.Words[0].ChooseCommand.Execute(null); break;
        }
        await Task.Yield();

        Assert.True(model.IsSummaryOnly);
        Assert.False(model.ShowsWordList);
        Assert.Empty(model.Words);
        Assert.False(model.CanShowMoreWords);
        Assert.False(model.HasFilter);
        Assert.False(model.HasSelectedWord);
        Assert.Null(model.ShownRefusal);
        Assert.NotEmpty(model.CheckChips);
        Assert.All(model.CheckChips.Concat(model.MovedChips).Concat(model.LimitationChips),
            chip => Assert.False(chip.CanChoose));
    }

    [UiThreadFact]
    public async Task AFilterThenShowMoreNeverAppendsAPageOfAnotherFilter()
    {
        var gate = new TaskCompletionSource();
        var fixture = new ProposalDifferenceFixture();
        var (model, _, _) = Make(fixture);
        await model.LoadAsync(Project, "proposal/one");
        Assert.True(model.CanShowMoreWords);
        fixture.BeforeRead = (_, _) => gate.Task;
        var loaded = fixture.Requests.Count;

        Chip(model.CheckChips, "Lost an Approved Analysis").ChooseCommand.Execute(null);

        Assert.False(model.CanShowMoreWords);
        model.ShowMoreWordsCommand.Execute(null);
        gate.SetResult();
        await Task.Yield();
        await Task.Delay(50);

        Assert.All(fixture.Requests.Skip(loaded), request => Assert.Equal(0, request.CursorOffset()));
        Assert.Equal(10, model.Words.Count);
        Assert.All(model.Words, word => Assert.True(int.Parse(word.Label[4..]) < 10));
    }

    [UiThreadFact]
    public async Task ShowMoreThatIsStillReadingWhenAFilterIsChosenNeverAppendsItsPage()
    {
        var gate = new TaskCompletionSource();
        var fixture = new ProposalDifferenceFixture();
        var (model, _, _) = Make(fixture);
        await model.LoadAsync(Project, "proposal/one");
        fixture.BeforeRead = (request, _) => request.CursorOffset() == 25 ? gate.Task : Task.CompletedTask;

        model.ShowMoreWordsCommand.Execute(null);
        Chip(model.CheckChips, "Lost an Approved Analysis").ChooseCommand.Execute(null);
        await Task.Yield();
        gate.SetResult();
        await Task.Delay(50);

        Assert.Equal(10, model.Words.Count);
        Assert.Equal(10, model.MatchingWords);
    }

    [UiThreadFact]
    public async Task ASupersededReadIsCancelledQuietlyAndIsNotShownAsAFailure()
    {
        var fixture = new ProposalDifferenceFixture();
        var (model, _, _) = Make(fixture);
        await model.LoadAsync(Project, "proposal/one");
        var tokens = new List<CancellationToken>();
        fixture.BeforeRead = async (request, token) =>
        {
            tokens.Add(token);
            if (request.Bucket == "delta.regression") await Task.Delay(Timeout.Infinite, token);
        };

        Chip(model.CheckChips, "Lost an Approved Analysis").ChooseCommand.Execute(null);
        Assert.True(model.IsReadingMore);
        Chip(model.CheckChips, "Analyses Changed").ChooseCommand.Execute(null);
        await Task.Delay(50);

        Assert.True(tokens[0].IsCancellationRequested);
        Assert.False(tokens[1].IsCancellationRequested);
        Assert.Null(model.ShownRefusal);
        Assert.False(model.IsReadingMore);
        Assert.Equal(5, model.Words.Count);
    }

    [UiThreadFact]
    public async Task ClearingTheDifferenceCancelsReadsStillRunning()
    {
        var fixture = new ProposalDifferenceFixture();
        var (model, _, _) = Make(fixture);
        await model.LoadAsync(Project, "proposal/one");
        CancellationToken seen = default;
        fixture.BeforeRead = async (_, token) =>
        {
            seen = token;
            await Task.Delay(Timeout.Infinite, token);
        };
        Chip(model.CheckChips, "Lost an Approved Analysis").ChooseCommand.Execute(null);

        model.Clear();
        await Task.Delay(50);

        Assert.True(seen.IsCancellationRequested);
        Assert.Null(model.ShownRefusal);
    }

    [UiThreadTheory]
    [InlineData("filter")]
    [InlineData("more")]
    [InlineData("word")]
    [InlineData("places")]
    public async Task AReadThatThrowsIsShownAsARefusalInsteadOfGoingUnobserved(string action)
    {
        var fixture = new ProposalDifferenceFixture { PlacesPerWord = 60 };
        var (model, _, _) = Make(fixture);
        await model.LoadAsync(Project, "proposal/one");
        if (action == "places")
        {
            model.Words[0].ChooseCommand.Execute(null);
            await Task.Yield();
        }
        fixture.BeforeRead = (_, _) => Task.FromException(new InvalidOperationException("The store broke."));

        switch (action)
        {
            case "filter": Chip(model.CheckChips, "Lost an Approved Analysis").ChooseCommand.Execute(null); break;
            case "more": model.ShowMoreWordsCommand.Execute(null); break;
            case "word": model.Words[1].ChooseCommand.Execute(null); break;
            default: model.ShowMorePlacesCommand.Execute(null); break;
        }
        await Task.Delay(50);

        Assert.NotNull(model.ShownRefusal);
        Assert.Equal(RefusalCodes.WindowDifferenceReadFailed, model.ShownRefusal!.Code);
        Assert.Equal(MotifAppStrings.ProposalDifferenceUnreadable, model.ShownRefusal.Sentence);
        Assert.False(model.IsReadingMore);
    }

    [UiThreadFact]
    public async Task AFirstReadThatThrowsLeavesTheSectionRefusedNotLoading()
    {
        var model = new ProposalDifferenceViewModel(
            (_, _) => Task.FromException<CommandOutcome<ProposalDifferenceResponse>>(new IOException("gone")), _ => { });

        await model.LoadAsync(Project, "proposal/one");

        Assert.Equal(ProposalDifferenceState.Refused, model.State);
        Assert.NotNull(model.ShownRefusal);
    }

    [UiThreadFact]
    public async Task TheSectionSaysItIsReadingWhileAFilterReadRuns()
    {
        var gate = new TaskCompletionSource();
        var fixture = new ProposalDifferenceFixture();
        var (model, _, _) = Make(fixture);
        await model.LoadAsync(Project, "proposal/one");
        Assert.False(model.IsReadingMore);
        fixture.BeforeRead = (_, _) => gate.Task;

        Chip(model.CheckChips, "Lost an Approved Analysis").ChooseCommand.Execute(null);
        Assert.True(model.IsReadingMore);
        gate.SetResult();
        await Task.Delay(50);

        Assert.False(model.IsReadingMore);
    }
}
