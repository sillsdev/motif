using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Word type dispositions staged into a Draft's Decisions Text, applied to the project, and read back.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class WordTypeDispositionCommandsTests
{
    private readonly string _project;
    private readonly string _root;
    private int _drafts;

    public WordTypeDispositionCommandsTests(PristineProjectFixture pristine)
    {
        using var cache = pristine.NewScratch();
        _project = cache.ProjectId.Path;
        _root = Path.GetDirectoryName(_project)!;
    }

    private string NewDraft()
    {
        var name = $"disp-{_drafts++}";
        var created = ProposalCommands.New(new NewDraftRequest(_project, "1.0", name, "Dispositions"), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        return name;
    }

    private void Apply(string draft)
    {
        Assert.True(DraftRationale.Write(_project, "1.0", draft, "Disposition test.").Succeeded);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(_project, "1.0", draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dried = InCommandJobs.DryRun(new EnqueueDryRunRequest(_project, "1.0", finalized.Value!.ProposalId),
            new InCommandRun(Path.Combine(_root, "managed"), null), CancellationToken.None);
        Assert.True(dried.Succeeded, dried.Refusal?.Message);
        var applied = ProposalCommands.Apply(new ApplyRequest(_project, "1.0", finalized.Value!.ProposalId, TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
    }

    private CommandOutcome<DisposeFormsResponse> TryDispose(string category, string evidence,
        string? intended = null, bool replace = false, string by = "ana", string? draft = null, params string[] forms)
    {
        var target = draft ?? NewDraft();
        var actor = by == "Motif assistant" ? TestActors.Mcp : TestActors.Person;
        return WordTypeDispositionCommands.Record(new DisposeWordFormsRequest(_project, "1.0", forms, category, evidence,
            intended, replace, by, DraftName: target), actor);
    }

    private DisposeFormsResponse Recorded(string category, string evidence, string? intended = null,
        bool replace = false, string by = "ana", params string[] forms)
    {
        var draft = NewDraft();
        var outcome = TryDispose(category, evidence, intended, replace, by, draft, forms);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        if (outcome.Value!.Operations > 0) Apply(draft);
        return outcome.Value!;
    }

    private ShowDispositionResponse Show(string form)
    {
        var outcome = WordTypeDispositionCommands.Show(new ShowDispositionRequest(_project, "1.0", form));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    [Fact]
    public void ADispositionIsStagedAppliedAndReadBackWithEvidenceWhoAndWhen()
    {
        var draft = NewDraft();
        var response = TryDispose("other-language", "quoted English", draft: draft, forms: ["okay", "etc"]);
        Assert.True(response.Succeeded, response.Refusal?.Message);
        Assert.Equal((2, 0, 0), (response.Value!.Recorded, response.Value.Replaced, response.Value.AlreadyRecorded));
        Assert.Equal(draft, response.Value.Draft);
        Assert.True(response.Value.Operations > 0);
        // Before Apply, the saved project does not yet hold them.
        Assert.Null(Show("okay").Current);

        Apply(draft);
        var shown = Show("okay");
        Assert.Equal("word-wide", shown.Scope);
        var current = Assert.IsType<WordTypeDisposition>(shown.Current);
        Assert.Equal(("other-language", "quoted English", "person", null),
            (current.Category, current.Evidence, current.RecordedBy, current.Intended));
        Assert.True(DateTimeOffset.TryParse(current.RecordedUtc, out var at) && at > DateTimeOffset.UtcNow.AddMinutes(-5));
        Assert.Equal(WordTypeKey.Of("okay"), current.Key);
        Assert.Empty(shown.History);
    }

    [Fact]
    public void AnIdenticalWriteIsANoOpAndNewEvidenceIsAppended()
    {
        Recorded("other-language", "first evidence", forms: ["kompyuta"]);

        var again = Recorded("other-language", "second evidence", by: "ben", forms: ["kompyuta"]);
        var repeated = Recorded("other-language", "second evidence", by: "ben", forms: ["kompyuta"]);

        Assert.Equal((0, 0, 1), (again.Recorded, again.Replaced, again.AlreadyRecorded));
        Assert.Equal("evidence-added", Assert.Single(again.Results).Result);
        Assert.Equal("already-recorded", Assert.Single(repeated.Results).Result);
        Assert.Equal(0, repeated.Operations);
        Assert.Null(repeated.Draft);
        var current = Show("kompyuta").Current!;
        Assert.Equal(("first evidence | second evidence", "person"), (current.Evidence, current.RecordedBy));
    }

    [Fact]
    public void AnAgentCannotReplaceExtendOrWithdrawAPersonsStandingDisposition()
    {
        Recorded("other-language", "quoted", by: "ana", forms: ["okay"]);

        var replaceDraft = NewDraft();
        var replaced = TryDispose("abbreviation", "short form", replace: true, by: "Motif assistant", draft: replaceDraft, forms: ["okay"]);
        Assert.False(replaced.Succeeded);
        Assert.Equal(RefusalCodes.DispositionContradiction, replaced.Refusal!.Code);
        Assert.Contains("person", replaced.Refusal.Message, StringComparison.Ordinal);
        Assert.Empty(ProposalCommands.Show(new ShowProposalRequest(_project, "1.0", replaceDraft), TestActors.Person).Value!.Operations);

        var extendDraft = NewDraft();
        var extended = TryDispose("other-language", "new agent note", by: "Motif assistant", draft: extendDraft, forms: ["okay"]);
        Assert.False(extended.Succeeded);
        Assert.Equal(RefusalCodes.DispositionContradiction, extended.Refusal!.Code);
        Assert.Empty(ProposalCommands.Show(new ShowProposalRequest(_project, "1.0", extendDraft), TestActors.Person).Value!.Operations);

        var clearDraft = NewDraft();
        var cleared = WordTypeDispositionCommands.Clear(new UndisposeWordFormsRequest(_project, "1.0", ["okay"],
            "agent withdrawal", DraftName: clearDraft), TestActors.Mcp);
        Assert.False(cleared.Succeeded);
        Assert.Equal(RefusalCodes.DispositionContradiction, cleared.Refusal!.Code);
        Assert.Empty(ProposalCommands.Show(new ShowProposalRequest(_project, "1.0", clearDraft), TestActors.Person).Value!.Operations);

        // An identical no-op by an agent is allowed and stages nothing.
        var same = Recorded("other-language", "quoted", by: "Motif assistant", forms: ["okay"]);
        Assert.Equal((1, 0), (same.AlreadyRecorded, same.Operations));
    }

    [Fact]
    public void DispositionsAndHistoryReadBackFromTheProjectAloneAfterDeletingTheSqliteStore()
    {
        Recorded("other-language", "quoted", forms: ["okay"]);
        Recorded("abbreviation", "short form", replace: true, forms: ["okay"]);
        Recorded("misspelling", "typo", intended: "receive", forms: ["recieve"]);
        Recorded("numeral", "digits", forms: ["1998"]);

        foreach (var db in Directory.GetFiles(_root, "*.db*", SearchOption.AllDirectories))
        {
            SIL.Motif.Host.Store.StoreFiles.Quiesce(db);
            File.Delete(db);
        }

        var shown = Show("okay");
        Assert.Equal(("abbreviation", "short form", "person"),
            (shown.Current!.Category, shown.Current.Evidence, shown.Current.RecordedBy));
        Assert.Equal("other-language", Assert.Single(shown.History).Disposition.Category);
        Assert.Equal("receive", Show("recieve").Current!.Intended);
        var listed = WordTypeDispositionCommands.List(new ListDispositionsRequest(_project, "1.0")).Value!;
        Assert.Equal(3, listed.Total);
        Assert.Equal(["1998", "okay", "recieve"], listed.Items.Select(item => item.Form));
    }

    [Fact]
    public void AnIntendedFormIsStoredDecomposedSoAComposedSpellingIsTheSameDisposition()
    {
        Recorded("misspelling", "typo", intended: "caf\u00e9", forms: ["cafe"]);

        Assert.Equal(WordTypeKey.Of("caf\u00e9"), Show("cafe").Current!.Intended);
        Assert.Equal(1, Recorded("misspelling", "typo", intended: "cafe\u0301", forms: ["cafe"]).AlreadyRecorded);
    }

    [Fact]
    public void AnIntendedFormWithASemicolonIsRefusedWithAHintToPickOne()
    {
        var refused = TryDispose("misspelling", "x", intended: "of; the", forms: ["ofthe"]);

        Assert.Equal(RefusalCodes.DispositionInvalid, refused.Refusal!.Code);
        Assert.Contains("pick one", refused.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ADifferentCategoryIsRefusedAndTheWholeCallStagesNothing()
    {
        Recorded("other-language", "quoted", forms: ["okay"]);

        var draft = NewDraft();
        var refused = TryDispose("abbreviation", "short", draft: draft, forms: ["Fresh", "okay"]);

        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.DispositionContradiction, refused.Refusal!.Code);
        Assert.Equal(FailureReason.Refused, refused.Refusal.Reason);
        Assert.Contains("okay is already other-language", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("--replace", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Empty(ProposalCommands.Show(new ShowProposalRequest(_project, "1.0", draft), TestActors.Person).Value!.Operations);
    }

    [Fact]
    public void AMisspellingWithAnotherIntendedFormContradictsTheStandingOne()
    {
        Recorded("misspelling", "typo", intended: "receive", forms: ["recieve"]);

        Assert.Equal(RefusalCodes.DispositionContradiction,
            TryDispose("misspelling", "typo", intended: "believe", forms: ["recieve"]).Refusal!.Code);
        Assert.Equal(1, Recorded("misspelling", "typo", intended: "receive", forms: ["recieve"]).AlreadyRecorded);
    }

    [Fact]
    public void ReplaceEndsTheStandingDispositionKeepsItAsHistoryAndRecordsTheNewOne()
    {
        Recorded("other-language", "quoted", forms: ["okay"]);

        var replaced = Recorded("abbreviation", "short form", replace: true, by: "ben", forms: ["okay", "etc"]);

        Assert.Equal((1, 1, 0), (replaced.Recorded, replaced.Replaced, replaced.AlreadyRecorded));
        var shown = Show("okay");
        Assert.Equal(("abbreviation", "person"), (shown.Current!.Category, shown.Current.RecordedBy));
        var ended = Assert.Single(shown.History);
        Assert.Equal(("other-language", "replaced", "person"), (ended.Disposition.Category, ended.EndedKind, ended.EndedBy));
    }

    [Fact]
    public void ClearingStagesAWithdrawalKeepsHistoryAndReportsNotRecorded()
    {
        Recorded("numeral", "digits", forms: ["1998"]);
        var draft = NewDraft();

        var cleared = WordTypeDispositionCommands.Clear(new UndisposeWordFormsRequest(_project, "1.0", ["1998", "none"],
            "now a year name", "ben", DraftName: draft), TestActors.Person);

        Assert.True(cleared.Succeeded, cleared.Refusal?.Message);
        Assert.Equal((1, 1), (cleared.Value!.Cleared, cleared.Value.NotRecorded));
        Assert.Equal(["cleared", "not-recorded"], cleared.Value.Results.Select(r => r.Result));
        Apply(draft);

        var shown = Show("1998");
        Assert.Null(shown.Current);
        var ended = Assert.Single(shown.History);
        Assert.Equal(("numeral", "cleared", "person", "now a year name"),
            (ended.Disposition.Category, ended.EndedKind, ended.EndedBy, ended.EndedNote));

        var againDraft = NewDraft();
        Assert.Equal(1, WordTypeDispositionCommands.Clear(new UndisposeWordFormsRequest(_project, "1.0", ["1998"],
            DraftName: againDraft), TestActors.Person).Value!.NotRecorded);
    }

    [Fact]
    public void ComposedAndDecomposedSpellingsAreOneWordType()
    {
        Recorded("other-language", "a word", forms: ["\u00c9a"]);

        Assert.Equal(1, Recorded("other-language", "a word", forms: ["E\u0301a"]).AlreadyRecorded);
        Assert.Equal(WordTypeKey.Of("\u00c9a"), Show("E\u0301a").Current!.Form);
        Assert.Equal(WordTypeKey.Of("\u00c9a"), Show("E\u0301a").Key);
    }

    [Fact]
    public void ArtifactIsAnotherNameForNonWord()
    {
        Recorded("artifact", "page number", forms: ["xxii"]);

        Assert.Equal("non-word", Show("xxii").Current!.Category);
    }

    public static TheoryData<string, string, string?, string[]> Invalid => new()
    {
        { "person", "evidence", null, ["a"] },
        { "name", "a name", null, ["a"] },
        { "loan", "a loan", null, ["a"] },
        { "", "evidence", null, ["a"] },
        { "numeral", "", null, ["a"] },
        { "numeral", "   ", null, ["a"] },
        { "misspelling", "typo", null, ["a"] },
        { "misspelling", "typo", "has\ttab", ["a"] },
        { "misspelling", "typo", "a", ["a"] },
        { "numeral", "evidence", "b", ["a"] },
        { "numeral", "evidence", null, [] },
        { "numeral", "evidence", null, [""] },
        { "numeral", "evidence", null, ["two words"] },
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public void AnInvalidRequestIsRefusedWithATypedReason(
        string category, string evidence, string? intended, string[] forms)
    {
        var refused = TryDispose(category, evidence, intended, draft: "missing", forms: forms);

        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.DispositionInvalid, refused.Refusal!.Code);
        Assert.Equal(FailureReason.InvalidArgument, refused.Refusal.Reason);
    }

    [Fact]
    public void AnUnknownCategoryNamesTheFiveCategories()
    {
        var refused = TryDispose("person", "x", draft: "missing", forms: ["a"]);

        foreach (var name in new[] { "other-language", "abbreviation", "numeral", "non-word", "misspelling" })
            Assert.Contains(name, refused.Refusal!.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("name", refused.Refusal!.Message.Split(':').Last(), StringComparison.Ordinal);
        Assert.DoesNotContain("loan", refused.Refusal!.Message.Split(':').Last(), StringComparison.Ordinal);
    }

    [Fact]
    public void MissingDraftNameIsRefused()
    {
        var refused = WordTypeDispositionCommands.Record(
            new DisposeWordFormsRequest(_project, "1.0", ["okay"], "other-language", "quoted", DraftName: ""),
            TestActors.Person);

        Assert.Equal(RefusalCodes.DispositionInvalid, refused.Refusal!.Code);
    }

    [Fact]
    public void TheListPagesInKeyOrderFiltersByCategoryAndCountsTheFiveCategories()
    {
        Recorded("other-language", "quoted", forms: ["Cc", "Aa", "Bb"]);
        Recorded("numeral", "digits", forms: ["1", "2"]);
        Recorded("misspelling", "typo", intended: "Aa", forms: ["Aaa"]);

        var first = WordTypeDispositionCommands.List(new ListDispositionsRequest(_project, "1.0", Limit: 3)).Value!;
        Assert.Equal((6, 3), (first.Total, first.Items.Count));
        Assert.NotNull(first.NextCursor);
        Assert.Equal(["1", "2", "Aa"], first.Items.Select(i => i.Form));
        var second = WordTypeDispositionCommands.List(new ListDispositionsRequest(_project, "1.0", Limit: 3, Cursor: first.NextCursor)).Value!;
        Assert.Equal(["Aaa", "Bb", "Cc"], second.Items.Select(i => i.Form));
        Assert.Null(second.NextCursor);

        var filtered = WordTypeDispositionCommands.List(new ListDispositionsRequest(_project, "1.0", "other-language")).Value!;
        Assert.Equal((3, "other-language"), (filtered.Total, filtered.Category));
        Assert.Equal(["Aa", "Bb", "Cc"], filtered.Items.Select(i => i.Form));
        Assert.Equal(new[] { 3, 0, 2, 0, 1 }, filtered.ByCategory.Select(c => c.Types));
        Assert.Equal(["other-language", "abbreviation", "numeral", "non-word", "misspelling"], filtered.ByCategory.Select(c => c.Category));
    }

    [Theory]
    [InlineData("person", 50)]
    [InlineData("name", 50)]
    [InlineData("loan", 50)]
    [InlineData(null, 0)]
    [InlineData(null, 201)]
    public void AnInvalidListRequestIsRefused(string? category, int limit)
    {
        var refused = WordTypeDispositionCommands.List(new ListDispositionsRequest(_project, "1.0", category, limit));

        Assert.Equal(RefusalCodes.DispositionInvalid, refused.Refusal!.Code);
    }

    [Fact]
    public void ACursorThisApiDidNotIssueIsRefusedAsPagingInvalid()
    {
        var refused = WordTypeDispositionCommands.List(new ListDispositionsRequest(_project, "1.0", Cursor: "0"));

        Assert.Equal(RefusalCodes.PagingInvalid, refused.Refusal!.Code);
    }

    [Fact]
    public void ReadingAProjectWithNoStoreAnswersEmptyAndCreatesNone()
    {
        var shown = Show("anything");
        var listed = WordTypeDispositionCommands.List(new ListDispositionsRequest(_project, "1.0")).Value!;

        Assert.Null(shown.Current);
        Assert.Equal(0, listed.Total);
        Assert.Null(listed.NextCursor);
        Assert.Empty(Directory.GetFiles(_root, "*.db"));
    }
}
