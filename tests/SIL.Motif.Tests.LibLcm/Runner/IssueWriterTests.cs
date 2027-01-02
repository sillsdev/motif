using System;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract;
using System.Text.Json;
using System.Collections.Generic;
using SIL.LCModel;
using SIL.LCModel.Core.WritingSystems;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host;
using SIL.Motif.Scripture;
using SIL.Motif.Worker.Store;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.LiveHost.Issues;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Runner;

[Collection(LcmCacheTestCollection.Name)]
public sealed class IssueWriterTests : IDisposable
{
    private const string V = "1.0";
    private static readonly Actor Agent = TestActors.McpAs("tam/agent/s1");
    private Actor As = TestActors.Person;
    private readonly string _root = MachineScope.UniqueScratch("motif-issue-writer-");

    public IssueWriterTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string NewProject()
    {
        using (var cache = NewLangProjFixture.CreateCache(_root))
        {
            MotifIssueSchema.Create(cache);
            new FwDataProjectLoader().Save(cache);
        }
        return NewLangProjFixture.FwDataPath(_root);
    }

    private static IssueView Ok(CommandOutcome<IssueResponse> outcome)
    {
        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        return outcome.Value!.Item;
    }

    private static string? Code<T>(CommandOutcome<T> outcome) where T : class
    {
        Assert.False(outcome.Succeeded);
        return outcome.Refusal?.Code;
    }

    // The test names and ids hold no backslash of their own.
    private static string Unescaped(string markdown) => markdown.Replace("\\", "", StringComparison.Ordinal);

    private IssueView Add(string project, string title, string? parent = null) =>
        Ok(IssueCommands.Add(new AddIssueRequest(project, V, title, Parent: parent), As));

    private static IssueView Show(string project, string id) => Ok(IssueCommands.Show(new ShowIssueRequest(project, V, id)));

    private static void SetField(LcmCache cache, Guid record, string name, string value)
    {
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        var flid = metadata.GetFieldIds().Single(id => metadata.GetFieldName(id) == name);
        var hvo = cache.ServiceLocator.GetInstance<IRnGenericRecRepository>().GetObject(record).Hvo;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.DomainDataByFlid.SetString(hvo, flid, TsStringUtils.MakeString(value, cache.DefaultAnalWs)));
    }

    private IssueView Sized(string project, string title, int? size) =>
        Ok(IssueCommands.Add(new AddIssueRequest(project, V, title, Size: size), As));

    private static IssueListResponse Listed(string project, ListIssuesRequest request)
    {
        var listed = IssueCommands.List(request);
        Assert.True(listed.Succeeded, listed.Refusal?.Message);
        return listed.Value!;
    }

    [Fact]
    public void OpenIssuesAreListedLargestFirstWithThoseWithoutASizeLastAcrossPages()
    {
        var project = NewProject();
        Sized(project, "none", null);
        Sized(project, "small", 2);
        Sized(project, "large", 900);
        Sized(project, "also none", null);
        Sized(project, "middle", 30);

        var titles = new List<string>();
        var sizes = new List<long?>();
        string? cursor = null;
        do
        {
            var page = Listed(project, new ListIssuesRequest(project, V, Open: true, Limit: 2, Cursor: cursor));
            titles.AddRange(page.Items.Select(item => item.Title));
            sizes.AddRange(page.Items.Select(item => item.Size));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        Assert.Equal(["large", "middle", "small", "none", "also none"], titles);
        Assert.Equal([900L, 30L, 2L, null, null], sizes);
        Assert.Equal(["none", "small", "large", "also none", "middle"],
            Listed(project, new ListIssuesRequest(project, V)).Items.Select(item => item.Title));
    }

    [Fact]
    public void ASizeGivenByHandIsShownAsSuchAndEditedInPlace()
    {
        var project = NewProject();
        var added = Sized(project, "One", 12);
        Assert.Equal((12L, "hand", null), (added.Size!.Value, added.SizeFrom, added.SizeCorpus));

        var edited = Ok(IssueCommands.Edit(new EditIssueRequest(project, V, added.Id, Size: 40), As));
        Assert.Equal((40L, "hand"), (edited.Size!.Value, edited.SizeFrom));
        Assert.Equal(40, Show(project, added.Id).Size);

        var none = Sized(project, "Two", null);
        Assert.Equal((null, null, null), (none.Size, none.SizeFrom, none.SizeCorpus));
        using var json = JsonDocument.Parse(ProjectionJson.Serialize(none));
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("size").ValueKind);
    }

    [Fact]
    public void ASizeIsAWholeNumberFromOneAndIsNotBothGivenAndCounted()
    {
        var project = NewProject();
        var added = Sized(project, "One", null);

        Assert.Equal(RefusalCodes.IssueInvalid,
            Code(IssueCommands.Add(new AddIssueRequest(project, V, "Zero", Size: 0), As)));
        Assert.Equal(RefusalCodes.IssueInvalid,
            Code(IssueCommands.Edit(new EditIssueRequest(project, V, added.Id, Size: 0), As)));
        Assert.Equal(RefusalCodes.IssueInvalid,
            Code(IssueCommands.Edit(new EditIssueRequest(project, V, added.Id, Size: 3, CountSize: true), As)));
        Assert.Equal(RefusalCodes.IssueInvalid,
            Code(IssueCommands.Edit(new EditIssueRequest(project, V, added.Id, Size: 3, ClearSize: true), As)));
        Assert.Equal(RefusalCodes.IssueInvalid,
            Code(IssueCommands.Edit(new EditIssueRequest(project, V, added.Id, CountSize: true, ClearSize: true), As)));
    }

    [Fact]
    public void ClearSizeRemovesStoredSizeAndSizeLabelsServeAsFallback()
    {
        var project = NewProject();
        var labelled = Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Labelled", Labels: ["size:250"]), As));
        Assert.Equal((250L, "label", null), (labelled.Size!.Value, labelled.SizeFrom, labelled.SizeCorpus));

        var overridden = Ok(IssueCommands.Edit(new EditIssueRequest(project, V, labelled.Id, Size: 42), As));
        Assert.Equal((42L, "hand", null), (overridden.Size!.Value, overridden.SizeFrom, overridden.SizeCorpus));

        var fallbackAgain = Ok(IssueCommands.Edit(new EditIssueRequest(project, V, labelled.Id, ClearSize: true), As));
        Assert.Equal((250L, "label", null), (fallbackAgain.Size!.Value, fallbackAgain.SizeFrom, fallbackAgain.SizeCorpus));

        var plain = Sized(project, "Plain", 80);
        var cleared = Ok(IssueCommands.Edit(new EditIssueRequest(project, V, plain.Id, ClearSize: true), As));
        Assert.Equal((null, null, null), (cleared.Size, cleared.SizeFrom, cleared.SizeCorpus));
        Assert.Equal((null, null, null), (Show(project, plain.Id).Size, Show(project, plain.Id).SizeFrom, Show(project, plain.Id).SizeCorpus));

        var invalidLabel = Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Invalid", Labels: ["size:0", "size:abc"]), As));
        Assert.Equal((null, null), (invalidLabel.Size, invalidLabel.SizeFrom));

        var multipleLabels = Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Multiple", Labels: ["size:15", "size:500"]), As));
        Assert.Equal((500L, "label"), (multipleLabels.Size!.Value, multipleLabels.SizeFrom));

        var open = Listed(project, new ListIssuesRequest(project, V, Open: true)).Items;
        Assert.Equal(["Multiple", "Labelled", "Plain", "Invalid"], open.Select(item => item.Title));
    }

    [Fact]
    public void AnIssueWithWordsIsSizedFromTheCorpusAndSaysWhyWhenItCannotBe()
    {
        var project = NewProject();
        var without = IssueCommands.Add(new AddIssueRequest(project, V, "No store", Words: ["ba"]), As);
        Assert.Null(Ok(without).Size);
        Assert.Contains("It has no size:", without.Value!.Note, StringComparison.Ordinal);
        var refused = IssueCommands.Edit(new EditIssueRequest(project, V, "BI-1", CountSize: true), As);
        Assert.Equal(RefusalCodes.IssueInvalid, refused.Refusal!.Code);
        Assert.Contains("--size <n>", refused.Refusal.Message, StringComparison.Ordinal);

        var corpora = Path.Combine(Path.GetDirectoryName(project)!, "corpora");
        Directory.CreateDirectory(corpora);
        var counts = new[] { (Form: "ba", Count: 150), (Form: "be", Count: 25) };
        File.WriteAllLines(Path.Combine(corpora, "types.tsv"), counts.Select(row => $"{row.Form}\t{row.Count}").Prepend("form\tcount"));
        var created = ProjectStoreCommand.Run(project, V, (_, _) => CommandOutcome<string>.Success(""));
        Assert.True(created.Succeeded, created.Refusal?.Message);
        using var sources = IssueSizes.SourcesForTests.Set(_ => CommandOutcome<IReadOnlyList<SourceListEntry>>.Success(
            [new SourceListEntry("T1", "Types", SourceKind.WordList, "", "", null, null, Path: "types.tsv")]));

        var counted = Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Counted", Words: ["ba", "be"]), As));
        Assert.Equal((175L, "counted", "Sources T1"), (counted.Size!.Value, counted.SizeFrom, counted.SizeCorpus));
        Assert.Equal(175, Show(project, counted.Id).Size);

        var recounted = Ok(IssueCommands.Edit(new EditIssueRequest(project, V, "BI-1", CountSize: true), As));
        Assert.Equal((150L, "counted"), (recounted.Size!.Value, recounted.SizeFrom));
        var byHand = Ok(IssueCommands.Edit(new EditIssueRequest(project, V, "BI-1", Size: 5), As));
        Assert.Equal((5L, "hand", null), (byHand.Size!.Value, byHand.SizeFrom, byHand.SizeCorpus));
        Assert.Equal(9, Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Given", Words: ["ba"], Size: 9), As)).Size);
    }

    [Fact]
    public void ANumberTheProjectDoesNotHoldSaysHowToAddItUnderThatNumber()
    {
        var project = NewProject();
        Add(project, "One");
        const string hint = "If it is from the old backlog, add it again with motif issue add --number 12.";

        Assert.All(
            [
                IssueCommands.Show(new ShowIssueRequest(project, V, "BI-12")),
                IssueCommands.Link(new LinkIssueRequest(project, V, "BI-1", BlockedBy: "BI-12"), As),
                IssueCommands.Comment(new CommentIssueRequest(project, V, "BI-12", "text"), As),
            ],
            outcome =>
            {
                Assert.Equal(RefusalCodes.IssueNotFound, outcome.Refusal!.Code);
                Assert.EndsWith(hint, outcome.Refusal.Message, StringComparison.Ordinal);
            });
        Assert.DoesNotContain("old backlog", IssueCommands.Show(new ShowIssueRequest(project, V, "twelve")).Refusal!.Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("BI-12", null, null, null)]
    [InlineData(null, "BI-12", null, null)]
    [InlineData(null, null, "BI-12", null)]
    [InlineData(null, null, null, "BI-12")]
    public void AProposalLinkToANumberTheProjectDoesNotHoldSaysHowToAddIt(
        string? resolves, string? blockedBy, string? foundDuring, string? followUpOf)
    {
        var project = NewProject();
        using (var database = ProjectMotifDatabase.Open(project))
        {
            var id = CanonicalId.Mint();
            new ProposalRepository(database).CreateDraft("plural", id,
                $$"""{"proposalId":"{{id.Value}}","contractVersions":{},"requires":[],"operations":[]}""", "cli:test");
        }

        var outcome = ProposalMetaCommands.LinkProposal(
            new LinkProposalRequest(project, V, "plural", resolves, blockedBy, foundDuring, followUpOf), TestActors.Person);

        Assert.Equal(RefusalCodes.IssueNotFound, Code(outcome));
        Assert.EndsWith("If it is from the old backlog, add it again with motif issue add --number 12.", outcome.Refusal!.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ATitleIsReadWithoutTheBlankLinesAroundIt()
    {
        var project = NewProject();
        Add(project, "One");
        var loader = new FwDataProjectLoader();
        using (var cache = FwDataProjectLoader.AdoptPrivateProject(loader.LoadCache(project)))
        {
            var issue = Assert.Single(MotifIssueReader.Read(cache).All);
            var record = cache.ServiceLocator.GetInstance<IRnGenericRecRepository>().GetObject(issue.Guid);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                record.Title = TsStringUtils.MakeString("\n\nOne\n", cache.DefaultAnalWs));
            loader.Save(cache, project);
        }

        Assert.Equal("One", Show(project, "BI-1").Title);
    }

    private void Renumber(string project, string id, string number)
    {
        var loader = new FwDataProjectLoader();
        using var cache = FwDataProjectLoader.AdoptPrivateProject(loader.LoadCache(project));
        var node = MotifIssueReader.Read(cache).All.Single(n => n.DisplayId == id);
        SetField(cache, node.Guid, MotifIssueSchema.NumberField, number);
        loader.Save(cache, project);
    }

    [Fact]
    public void NumbersCountUpFromOneAndEveryFieldRoundTripsThroughTheProject()
    {
        var project = NewProject();
        var parent = Add(project, "Epic");
        Assert.Equal("BI-1", parent.Id);
        var blocker = Add(project, "Blocker");

        var added = Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Plural -ti", Intent: "After vowel stems", Parent: "BI-1", At: 1,
            Scope: "nouns", WordSet: "ws1", Words: ["wato", "mti"], Effect: "gain", Rung: 2, Guide: "gdr-4", Labels: ["area:noun", "tier:small"],
            BlockedBy: ["BI-2", "pangloss#891"], Cites: ["Black 3.1", "Swahili grammar"], Question: true), As));

        Assert.Equal("BI-3", added.Id);
        var shown = Show(project, "BI-3");
        Assert.Equal(("Plural -ti", "After vowel stems", "nouns", "ws1", "gain", 2, "GDR-4"),
            (shown.Title, shown.Intent, shown.Scope, shown.WordSet, shown.Effect, shown.Rung, shown.ClosedGuide ?? shown.Links.Single(l => l.Kind == "guide").Ref));
        Assert.Equal(["wato", "mti"], shown.Words.Select(w => w.Form).Order(StringComparer.Ordinal).Reverse().ToArray());
        Assert.Equal(["area:noun", "tier:small"], shown.Labels);
        Assert.Equal(["Black 3.1", "Swahili grammar"], shown.Cites);
        Assert.True(shown.Question);
        Assert.Equal("BI-1", shown.Parent);
        Assert.Equal(1, shown.Position);
        Assert.True(shown.Blocked);
        Assert.Contains(shown.Links, l => l.Kind == "blocked-by" && l.Ref == "BI-2");
        Assert.Contains(shown.Links, l => l.Kind == "blocked-by" && l.External);
        Assert.Equal("BI-2", blocker.Id);
    }

    [Fact]
    public void TheNextNumberIsOnePastTheHighestWithAGapAndOnePastADuplicate()
    {
        var project = NewProject();
        Add(project, "One");
        Add(project, "Two");
        Add(project, "Three");
        Renumber(project, "BI-2", "7");
        Assert.Equal("BI-8", Add(project, "After a gap").Id);

        Renumber(project, "BI-3", "1");
        Assert.Equal("BI-9", Add(project, "After a duplicate").Id);
    }

    [Fact]
    public void AWriteThatWouldTouchADuplicateNumberIsRefusedAmbiguous()
    {
        var project = NewProject();
        Add(project, "One");
        Add(project, "Two");
        Renumber(project, "BI-2", "1");

        Assert.Equal("issue.ambiguous", Code(IssueCommands.Edit(new EditIssueRequest(project, V, "BI-1", Title: "Changed"), As)));
        Assert.Equal("issue.ambiguous", Code(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-1", Done: true), As)));
    }

    [Fact]
    public void ALineBreakInAValueIsRefusedByName()
    {
        var project = NewProject();

        Assert.Equal("issue.value-has-line-break", Code(IssueCommands.Add(new AddIssueRequest(project, V, "Title", Scope: "a\nb"), As)));
        Assert.Equal("issue.value-has-line-break", Code(IssueCommands.Add(new AddIssueRequest(project, V, "Title", Cites: ["a\u2028b"]), As)));
        Assert.Equal("issue.value-has-line-break", Code(IssueCommands.Add(new AddIssueRequest(project, V, "Two\nlines"), As)));
        Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Fine"), As));
        Assert.Equal(1, IssueCommands.List(new ListIssuesRequest(project, V)).Value!.Total);
    }

    [Fact]
    public void AProjectFileAnotherProgramHoldsOpenRefusesAWriteWithProjectInUse()
    {
        var project = NewProject();
        using var held = new FileStream(project, FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.Equal("project.in-use", Code(IssueCommands.Add(new AddIssueRequest(project, V, "Blocked"), As)));
    }

    [Fact]
    public void OneCommandIsOneUndoAndABatchIsOneUndo()
    {
        var project = NewProject();
        var loader = new FwDataProjectLoader();
        using var cache = FwDataProjectLoader.AdoptPrivateProject(loader.LoadCache(project));

        MotifIssueWriter.Run(cache, "Add one", editor => editor.Add(New("One")));
        Assert.Single(MotifIssueReader.Read(cache).All);
        cache.ActionHandlerAccessor.Undo();
        Assert.Empty(MotifIssueReader.Read(cache).All);

        MotifIssueWriter.Run(cache, "Add two", editor =>
        {
            var first = editor.Add(New("A"));
            editor.Add(New("B"));
            editor.Edit(first.Guid, "A2", null, new Dictionary<string, string?>(), "test");
            return 0;
        });
        Assert.Equal(2, MotifIssueReader.Read(cache).All.Count);
        cache.ActionHandlerAccessor.Undo();
        Assert.Empty(MotifIssueReader.Read(cache).All);
        cache.ActionHandlerAccessor.Redo();
        Assert.Equal(2, MotifIssueReader.Read(cache).All.Count);
    }

    [Fact]
    public void ARefusalInsideABatchRollsTheWholeBatchBack()
    {
        var project = NewProject();
        using var cache = new FwDataProjectLoader().LoadCache(project);

        Assert.Throws<MotifIssueWriteException>(() => MotifIssueWriter.Run(cache, "Add", editor =>
        {
            editor.Add(New("Kept?"));
            editor.Add(New("Bad", new Dictionary<string, string> { ["scope"] = "a\nb" }));
            return 0;
        }));

        Assert.Empty(MotifIssueReader.Read(cache).All);
    }

    [Fact]
    public void AnAgentWriteNeedsAnInterpretationAndStoresItInTheRecordsOwnText()
    {
        var project = NewProject();
        As = Agent;

        Assert.Equal("issue.interpretation-required", Code(IssueCommands.Add(new AddIssueRequest(project, V, "No reading"), As)));
        Assert.Empty(IssueCommands.List(new ListIssuesRequest(project, V)).Value!.Items);

        var added = Ok(IssueCommands.Add(new AddIssueRequest(project, V, "With reading", Interpretation: "I read this as a plural gap."), As));

        var note = Assert.Single(Show(project, added.Id).Comments);
        Assert.Contains("I read this as a plural gap.", note);
        Assert.Contains(DateTime.UtcNow.ToString("yyyy-MM-dd"), note);
        Assert.Equal("issue.interpretation-required", Code(IssueCommands.AddLabels(new AddIssueLabelRequest(project, V, added.Id, ["a"]), As)));
    }

    [Fact]
    public void APersonsWriteNeedsNoInterpretation()
    {
        var project = NewProject();

        var added = Add(project, "By hand");

        Assert.Empty(Show(project, added.Id).Comments);
    }

    [Fact]
    public void AnAgentChangesOnlyIssuesItCreatedButMayAddANoteToAnother()
    {
        var project = NewProject();
        var person = Add(project, "A person's issue");
        As = Agent;

        Assert.Equal("issue.not-yours", Code(IssueCommands.Edit(new EditIssueRequest(project, V, person.Id, Title: "x", Interpretation: "why"), As)));
        Assert.Equal("issue.not-yours", Code(IssueCommands.Close(new CloseIssueRequest(project, V, person.Id, Done: true, Interpretation: "why"), As)));
        Assert.True(IssueCommands.Comment(new CommentIssueRequest(project, V, person.Id, "Seen again in Swahili."), As).Succeeded);
        Assert.Contains("Seen again in Swahili.", Assert.Single(Show(project, person.Id).Comments));

        var mine = Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Mine", Interpretation: "filed"), As));
        Ok(IssueCommands.Edit(new EditIssueRequest(project, V, mine.Id, Title: "Mine, renamed", Interpretation: "renamed"), As));
        Assert.Equal("Mine, renamed", Show(project, mine.Id).Title);
    }

    [Fact]
    public void MovingReparentsAndReordersAndRefusesACycle()
    {
        var project = NewProject();
        Add(project, "Epic");
        Add(project, "A", "BI-1");
        Add(project, "B", "BI-1");

        Ok(IssueCommands.Edit(new EditIssueRequest(project, V, "BI-3", At: 1), As));
        Assert.Equal(["BI-3", "BI-2"], Show(project, "BI-1").Children);
        Assert.Equal("issue.cycle", Code(IssueCommands.Edit(new EditIssueRequest(project, V, "BI-1", Parent: "BI-2"), As)));
        Ok(IssueCommands.Edit(new EditIssueRequest(project, V, "BI-2", NoParent: true), As));
        Assert.Null(Show(project, "BI-2").Parent);
    }

    [Fact]
    public void ClosingWritesTheOutcomeAndAnOpenChildBlocksAParentClose()
    {
        var project = NewProject();
        Add(project, "Epic");
        Add(project, "Part", "BI-1");

        Assert.Equal("issue.parent-open-child", Code(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-1", Done: true), As)));
        var closed = Ok(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-2", Answer: "No, only after vowels.", Guide: "GDR-1"), As));
        Assert.Equal(("closed", "answered", "No, only after vowels."), (closed.Status, closed.Outcome, closed.Answer));
        Assert.Equal("issue.already-closed", Code(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-2", Done: true), As)));
        Ok(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-1", Done: true), As));
    }

    [Fact]
    public void LabelsLinksAndANeedsDecisionQuestionRoundTrip()
    {
        var project = NewProject();
        Add(project, "One");
        Add(project, "Two");

        Ok(IssueCommands.AddLabels(new AddIssueLabelRequest(project, V, "BI-1", ["area:noun", "tier:small"]), As));
        Assert.Equal(["area:noun"], Ok(IssueCommands.RemoveLabels(new RemoveIssueLabelRequest(project, V, "BI-1", ["tier:small"]), As)).Labels);
        Assert.True(Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-1", BlockedBy: "BI-2"), As)).Blocked);
        Assert.Equal("issue.cycle", Code(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-2", BlockedBy: "BI-1"), As)));
        Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-2", NeedsDecision: "owner", Question: "Keep it?"), As));
        var decided = Ok(IssueCommands.Unlink(new UnlinkIssueRequest(project, V, "BI-2", NeedsDecision: "owner", Answer: "Yes."), As));
        var link = decided.Links.Single(l => l.Kind == "needs-decision");
        Assert.True(link.Cleared);
        Assert.Equal("Yes.", link.Answer);
        Assert.False(Ok(IssueCommands.Unlink(new UnlinkIssueRequest(project, V, "BI-1", BlockedBy: "BI-2"), As)).Blocked);
    }

    [Fact]
    public void ARoleAskedAgainShowsEachQuestionWithItsOwnAnswer()
    {
        var project = NewProject();
        Add(project, "One");
        IssueView Ask(string question) => Ok(IssueCommands.Link(
            new LinkIssueRequest(project, V, "BI-1", NeedsDecision: "owner", Question: question), As));
        void Decide(string answer) =>
            Ok(IssueCommands.Unlink(new UnlinkIssueRequest(project, V, "BI-1", NeedsDecision: "owner", Answer: answer), As));

        Ask("First?");
        Decide("Yes.");
        Ask("Second?");
        Decide("No.");
        var links = Ask("Third?").Links.Where(link => link.Kind == "needs-decision").ToList();

        Assert.Equal([("First?", "Yes."), ("Second?", "No."), ("Third?", (string?)null)],
            links.Select(link => (link.Text, link.Answer)));
    }

    [Fact]
    public void ARichMultiParagraphDescriptionKeepsItsRunsWritingSystemsAndLinks()
    {
        var project = NewProject();
        var target = Guid.NewGuid();
        var link = $"silfw://localhost/link?database={NewLangProjFixture.ProjectName}&tool=phonemeEdit&guid={target}&tag=";
        var intent = $"First paragraph with **bold** text, [una palabra]{{ws=es}} and [a phoneme]({link}).\n\nSecond paragraph.";

        var added = Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Rich", Intent: intent), As));

        Assert.Contains($"[a phoneme](/objects/{target}){{url=\"silfw://", added.Intent, StringComparison.Ordinal);
        Assert.StartsWith("First paragraph with **bold** text, [una palabra]{ws=es} and ", added.Intent, StringComparison.Ordinal);
        Assert.EndsWith("\n\nSecond paragraph.", added.Intent, StringComparison.Ordinal);
        var loader = new FwDataProjectLoader();
        using var cache = FwDataProjectLoader.AdoptPrivateProject(loader.LoadCache(project));
        var record = cache.LangProject.ResearchNotebookOA.RecordsOC.Single(r => r.Title.Text == "Rich");
        var paragraphs = record.DescriptionOA.ParagraphsOS.OfType<IStTxtPara>().ToList();
        Assert.Equal(2, paragraphs.Count);
        var runs = Enumerable.Range(0, paragraphs[0].Contents.RunCount).Select(i => paragraphs[0].Contents.get_Properties(i)).ToList();
        Assert.Contains(runs, props => props.GetIntPropValues((int)FwTextPropType.ktptBold, out _) == (int)FwTextToggleVal.kttvForceOn);
        var spanishWs = cache.WritingSystemFactory.GetWsFromStr(NewLangProjFixture.SecondVernacularTag);
        Assert.Contains(runs, props => props.GetIntPropValues((int)FwTextPropType.ktptWs, out _) == spanishWs);
        Assert.Contains(runs, props => props.GetStrPropValue((int)FwTextPropType.ktptObjData) is { Length: > 0 });
    }

    [Fact]
    public void AnIssueLinkShowsInFieldWorksAsASeeAlsoReferenceTheReaderResolves()
    {
        var project = NewProject();
        Add(project, "One");
        Add(project, "Two");
        Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-1", FollowUpOf: "BI-2"), As));

        using (var cache = new FwDataProjectLoader().LoadCache(project))
        {
            var one = cache.LangProject.ResearchNotebookOA.RecordsOC.Single(r => r.Title.Text == "One");
            Assert.Equal(["Two"], one.SeeAlsoRC.Select(r => r.Title.Text).ToArray());
        }
        Assert.Contains(Show(project, "BI-1").Links, l => l.Kind == "follow-up-of" && l.Ref == "BI-2");

        Ok(IssueCommands.Unlink(new UnlinkIssueRequest(project, V, "BI-1", FollowUpOf: "BI-2"), As));
        using var after = new FwDataProjectLoader().LoadCache(project);
        Assert.Empty(after.LangProject.ResearchNotebookOA.RecordsOC.Single(r => r.Title.Text == "One").SeeAlsoRC);
    }

    [Fact]
    public void AnIssueToProposalLinkIsAReadableNoteInTheRecordsDiscussion()
    {
        var project = NewProject();
        Add(project, "One");
        var id = CanonicalId.Mint();
        using (var database = ProjectMotifDatabase.Open(project))
            new ProposalRepository(database).CreateDraft("plural", id,
                $$"""{"proposalId":"{{id.Value}}","contractVersions":{},"requires":[],"operations":[]}""", "cli:test");

        var shown = Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-1", ResolvedBy: "plural"), As));

        Assert.Contains(shown.Comments.Select(Unescaped), c => c.Contains("resolved-by Proposal plural", StringComparison.Ordinal) && c.Contains(id.Value, StringComparison.Ordinal));
        Assert.Contains(shown.Links, l => l.Kind == "resolves" && l.Ref == id.Value);
    }

    // Each id or name holds characters that Markdown reads as marks or that its writer escapes.
    [Theory]
    [InlineData("AZ-_bcdefgh_-ijklmnopA", "plural")]
    [InlineData("-_bcdefghijkl_-mnopqrA", "plural")]
    [InlineData("AZx-_bcdefghijklmnopqA", "plural")]
    [InlineData("AZbcdefghijklmnopqrstA", "*x*")]
    [InlineData("AZbcdefghijklmnopqrstA", "_new_draft_")]
    public void ALinkNoteHoldsTheProposalsNameAndIdAsWritten(string proposalId, string name)
    {
        var project = NewProject();
        Add(project, "One");
        var id = CanonicalId.Parse(proposalId);
        using (var database = ProjectMotifDatabase.Open(project))
            new ProposalRepository(database).CreateDraft(name, id,
                $$"""{"proposalId":"{{id.Value}}","contractVersions":{},"requires":[],"operations":[]}""", "cli:test");

        var shown = Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-1", ResolvedBy: name), As));

        var sentence = $"resolved-by Proposal {name} ({proposalId})";
        using var cache = new FwDataProjectLoader().LoadCache(project);
        var stored = cache.LangProject.ResearchNotebookOA.RecordsOC.Single().DiscussionOA.ParagraphsOS.OfType<IStTxtPara>().Single().Contents;
        Assert.EndsWith(sentence, stored.Text, StringComparison.Ordinal);
        Assert.Equal(1, stored.RunCount);
        // The comment is read back as Markdown, so a mark in a name or id comes with a backslash before it.
        Assert.EndsWith(sentence, Unescaped(shown.Comments.Single()), StringComparison.Ordinal);
        Assert.Contains(shown.Links, l => l.Kind == "resolves" && l.Ref == proposalId);
    }

    // Closing notes written by Motif carry Proposal ids and Draft names as plain text, not Markdown.
    [Theory]
    [InlineData("AaLVVIBOi5i_-Fd4RpT4SA", "auto-tracker")]
    [InlineData("AZ-_bcdefgh_-ijklmnopA", "discard-me")]
    [InlineData("-_bcdefghijkl_-mnopqrA", "*x*")]
    [InlineData("AZbcdefghijklmnopqrstA", "_new_draft_")]
    public void AClosingPlainNoteHoldsTheProposalsNameAndIdAsWritten(string proposalId, string name)
    {
        var project = NewProject();
        var added = Add(project, "Tracked");
        var plainNote = $"Draft '{name}' for Proposal {proposalId} was discarded.";
        var loader = new FwDataProjectLoader { KeepWritingSystemsInProject = true };
        using (var cache = loader.LoadCache(project))
        {
            MotifIssueWriter.Run(cache, "Close tracked", editor =>
                editor.Close(Guid.Parse(added.RecordId), MotifIssueStatuses.Dropped, null, null, null, null, "cli", plainNote));
            loader.SavePrivate(cache);
        }

        var shown = Show(project, "BI-1");
        using (var cache = loader.LoadCache(project))
        {
            var stored = cache.LangProject.ResearchNotebookOA.RecordsOC.Single().DescriptionOA.ParagraphsOS.OfType<IStTxtPara>().Last().Contents;
            Assert.Equal(plainNote, stored.Text);
            Assert.Equal(1, stored.RunCount);
        }
        // ClosingNote is read back as Markdown, so a mark in a name or id comes with a backslash before it.
        Assert.Contains(plainNote, Unescaped(shown.ClosingNote ?? ""), StringComparison.Ordinal);
        Assert.Contains(proposalId, Unescaped(shown.ClosingNote ?? ""), StringComparison.Ordinal);
    }

    [Fact]
    public void AnAutonomousCliAgentIsNotThePersonWhoseCliIdentityItWouldShare()
    {
        var project = NewProject();
        var person = Add(project, "A person's issue");
        As = TestActors.Agent;

        Assert.Equal("issue.not-yours", Code(IssueCommands.Close(new CloseIssueRequest(project, V, person.Id, Drop: "x", Interpretation: "y"), As)));
        Assert.Equal("issue.not-yours", Code(IssueCommands.Edit(new EditIssueRequest(project, V, person.Id, Title: "x", Interpretation: "y"), As)));
        var mine = Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Mine", Interpretation: "filed"), As));
        Assert.StartsWith("cli-agent", mine.CreatedBy, StringComparison.Ordinal);
        Ok(IssueCommands.Edit(new EditIssueRequest(project, V, mine.Id, Title: "Mine, renamed", Interpretation: "renamed"), As));
    }

    [Fact]
    public void AParagraphFwmdCannotWriteIsReadAsPlainTextWithAFindingInsteadOfCrashing()
    {
        var project = NewProject();
        Add(project, "One", null);
        var loader = new FwDataProjectLoader();
        using var cache = FwDataProjectLoader.AdoptPrivateProject(loader.LoadCache(project));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var record = cache.LangProject.ResearchNotebookOA.RecordsOC.Single();
            var description = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            record.DescriptionOA = description;
            var created = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            description.ParagraphsOS.Add(created);
            created.Contents = TsStringUtils.MakeString("odd *text*", cache.DefaultAnalWs);
        });

        var tree = MotifIssueReader.Read(cache, _ => throw new SIL.TextEditing.Markdown.MarkdownWriteException("cannot read back"));

        var finding = Assert.Single(tree.Findings, f => f.Kind == MotifIssueFindingKinds.TextUnwritable);
        Assert.Contains("cannot read back", finding.Message, StringComparison.Ordinal);
        Assert.Equal("odd *text*", tree.All.Single().Description.Single().Markdown);
    }

    [Fact]
    public void AnAgentsIntentEditIsRefusedWhenTheDescriptionHoldsParagraphsAPersonMayHaveAdded()
    {
        var project = NewProject();
        As = Agent;
        var empty = Ok(IssueCommands.Add(new AddIssueRequest(project, V, "No intent yet", Interpretation: "filed"), As));
        Ok(IssueCommands.Edit(new EditIssueRequest(project, V, empty.Id, Intent: "First reading.", Interpretation: "set intent"), As));
        var loader = new FwDataProjectLoader();
        using (var cache = FwDataProjectLoader.AdoptPrivateProject(loader.LoadCache(project)))
        {
            var description = cache.LangProject.ResearchNotebookOA.RecordsOC.Single(r => r.Title.Text == "No intent yet").DescriptionOA;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
                description.ParagraphsOS.Add(paragraph);
                paragraph.Contents = TsStringUtils.MakeString("Added by a person in FieldWorks.", cache.DefaultAnalWs);
                paragraph.StyleRules = ((IStTxtPara)description.ParagraphsOS[0]).StyleRules;
            });
            loader.Save(cache, project);
        }

        Assert.Equal("issue.not-yours", Code(IssueCommands.Edit(new EditIssueRequest(project, V, empty.Id, Intent: "Replacement.", Interpretation: "rewrite"), As)));

        Assert.Equal("First reading.\n\nAdded by a person in FieldWorks.", Show(project, empty.Id).Intent);
    }

    [Fact]
    public void ALinkToAnIssueDeletedInFieldWorksCanStillBeRemovedAndANewOneToNothingIsRefused()
    {
        var project = NewProject();
        Add(project, "One");
        var other = Add(project, "Two");
        Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-1", BlockedBy: "BI-2"), As));
        var loader = new FwDataProjectLoader();
        using (var cache = FwDataProjectLoader.AdoptPrivateProject(loader.LoadCache(project)))
        {
            var two = cache.LangProject.ResearchNotebookOA.RecordsOC.Single(r => r.Title.Text == "Two");
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => cache.DomainDataByFlid.DeleteObj(two.Hvo));
            loader.Save(cache, project);
        }

        var unlinked = Ok(IssueCommands.Unlink(new UnlinkIssueRequest(project, V, "BI-1", BlockedBy: other.RecordId), As));

        Assert.DoesNotContain(unlinked.Links, l => l.Kind == "blocked-by");
        Assert.Equal("issue.not-found", Code(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-1", BlockedBy: Guid.NewGuid().ToString()), As)));
    }

    [Fact]
    public void ACascadeDropByAnAgentIsRefusedWholeWhenAnyOpenDescendantIsAPersons()
    {
        var project = NewProject();
        As = Agent;
        {
            Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Epic", Interpretation: "filed"), As));
            Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Mine", Parent: "BI-1", Interpretation: "filed"), As));
        }
        As = TestActors.Person;
        Add(project, "A person's child", "BI-1");

        As = Agent;
        Assert.Equal("issue.not-yours", Code(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-1", Drop: "no", Cascade: true, Interpretation: "drop"), As)));

        Assert.All(new[] { "BI-1", "BI-2", "BI-3" }, id => Assert.Equal("open", Show(project, id).Status));
    }

    [Fact]
    public void AnIssueWriteLeavesTheSharedWritingSystemRepositoryAlone()
    {
        var project = NewProject();
        const string tag = "qaa-x-issue-write";
        var loader = new FwDataProjectLoader { KeepWritingSystemsInProject = true };
        using (var lease = ProjectApplyLease.TryAcquire(project)!)
        using (var cache = loader.LoadCacheForWrite(project, lease))
        {
            var add = new SIL.Motif.Contract.Model.Proposal(new Dictionary<string, string> { ["writingSystems"] = "1.0" },
                CanonicalId.Mint(), null, SIL.Motif.Runner.Composers.AddVernacularWritingSystemComposer.Build(cache, new(tag, null)));
            SIL.Motif.Runner.Apply.ProposalApplier.Apply(cache, add, SIL.Motif.Tests.TestFixtures.ScratchDryRun.Of(cache, add).Anchor,
                "motif-tests", "", ApplyModes.Person);
            loader.Save(cache);
        }
        var shared = Assert.IsType<SerializedGlobalWritingSystemRepository>(
            ProcessWritingSystemRepository.CurrentOutsideScratchLoads());
        Assert.False(shared.Contains(tag));

        Add(project, "A plan");

        Assert.False(shared.Contains(tag));
    }

    [Fact]
    public void AnIssueWriteWaitsForAnApplyThatFailedWhileSaving()
    {
        var project = NewProject();
        ProjectReconciliationMarker.Mark(project, ReconciliationBoundary.Save, "p_unsaved");
        var before = File.ReadAllBytes(project);

        var refused = IssueCommands.Add(new AddIssueRequest(project, V, "Later"), As);

        Assert.Equal("apply.reconciliation-needed", refused.Refusal?.Code);
        Assert.Equal(before, File.ReadAllBytes(project));
    }

    // Saved but not recorded: the project file is sound, so an issue write may go ahead.
    [Fact]
    public void AnIssueWriteGoesAheadWhenAnApplyIsOnlyUnrecorded()
    {
        var project = NewProject();
        ProjectReconciliationMarker.Mark(project, ReconciliationBoundary.ReceiptRecording, "p_unrecorded");

        Assert.Equal("BI-1", Add(project, "Later").Id);
    }

    [Theory]
    [InlineData("tam/agent", "tam/agent", true)]
    [InlineData("tam/agent", "tam/other", false)]
    [InlineData("unknown/agent", "unknown/agent", true)]
    [InlineData("tam/unknown", "tam/unknown", false)]
    [InlineData("unknown/unknown", "unknown/unknown", false)]
    public void AnAgentsNextSessionChangesItsOwnIssueWhenItIsNamed(string first, string second, bool allowed)
    {
        var project = NewProject();
        var issue = Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Mine", Interpretation: "why"),
            TestActors.McpAs(first + "/s1")));

        var edited = IssueCommands.Edit(new EditIssueRequest(project, V, issue.Id, Title: "Renamed", Interpretation: "why"),
            TestActors.McpAs(second + "/s2"));

        Assert.Equal(allowed ? null : "issue.not-yours", edited.Refusal?.Code);
    }

    [Fact]
    public void AGivenNumberIsKeptAndTheNextOnesCountOnFromTheHighestHeldClosedOrNot()
    {
        var project = NewProject();
        Assert.Equal("BI-160", Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Kept", Number: 160), As)).Id);
        Ok(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-160", Done: true), As));

        Assert.Equal("BI-161", Add(project, "Next").Id);
        Assert.Equal("BI-3", Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Earlier", Number: 3), As)).Id);
        foreach (var held in new[] { 160, 161 })
            Assert.Equal("issue.number-taken", Code(IssueCommands.Add(new AddIssueRequest(project, V, "Again", Number: held), As)));
        foreach (var bad in new[] { 0, -1, int.MaxValue })
            Assert.Equal("issue.invalid", Code(IssueCommands.Add(new AddIssueRequest(project, V, "Bad", Number: bad), As)));
    }

    [Fact]
    public void AnAgentMayNotRenumberAPersonsIssuesByAskingForAPlace()
    {
        var project = NewProject();
        Add(project, "A person's first");
        Add(project, "A person's second");

        As = Agent;
        Assert.Equal("issue.not-yours", Code(IssueCommands.Add(
            new AddIssueRequest(project, V, "First place", At: 1, Interpretation: "filed"), As)));
        Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Appended", Interpretation: "filed"), As));
        Assert.Equal("issue.not-yours", Code(IssueCommands.Edit(
            new EditIssueRequest(project, V, "BI-3", At: 1, Interpretation: "moved"), As)));

        Assert.Equal([1, 2, 3], new[] { "BI-1", "BI-2", "BI-3" }.Select(id => Show(project, id).Position));
    }

    [Fact]
    public void AWriteRefusedBecauseAnotherProgramHoldsTheProjectFileLeavesTheNumbersAloneAndWritesOnceItIsFree()
    {
        var project = NewProject();
        Add(project, "One");
        using (new FileStream(project, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal("project.in-use", Code(IssueCommands.Add(new AddIssueRequest(project, V, "Blocked"), As)));
            Assert.Equal("project.in-use", Code(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-1", Done: true), As)));
        }

        Assert.Equal("BI-2", Add(project, "Two").Id);
        Assert.Equal("open", Show(project, "BI-1").Status);
    }

    [Fact]
    public void EveryWriterPathLeavesTheBaselineDigestAlone()
    {
        var project = NewProject();
        string Digest()
        {
            using var cache = new FwDataProjectLoader().LoadCache(project);
            return BaselineSemanticDigest.Compute(cache);
        }
        var before = Digest();

        Add(project, "One");
        Add(project, "Two", "BI-1");
        Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-2", FollowUpOf: "BI-1"), As));
        Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-2", NeedsDecision: "owner", Question: "Keep it?"), As));
        Ok(IssueCommands.Comment(new CommentIssueRequest(project, V, "BI-1", "A note."), As));
        Ok(IssueCommands.Edit(new EditIssueRequest(project, V, "BI-2", Intent: "Intent.", At: 1), As));
        Ok(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-2", Done: true), As));

        Assert.Equal(before, Digest());
    }

    [Fact]
    public void ValuesMotifInsertsAreStoredAsTypedAndTheCallersTextIsReadAsMarkdown()
    {
        var project = NewProject();
        Add(project, "One");

        var asked = Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-1", NeedsDecision: "a*b_c", Question: "Is *-ti* right?"), As));

        Assert.Equal("Is [-ti]{italic=on} right?", asked.Links.Single(l => l.Kind == "needs-decision").Text);
        using var cache = new FwDataProjectLoader().LoadCache(project);
        var stored = cache.LangProject.ResearchNotebookOA.RecordsOC.Single().FurtherQuestionsOA.ParagraphsOS.OfType<IStTxtPara>().Single().Contents;
        Assert.StartsWith("Needs a*b_c: Is -ti right?", stored.Text, StringComparison.Ordinal);
        Assert.Equal(1, Enumerable.Range(0, stored.RunCount).Count(i => stored.get_Properties(i).GetIntPropValues((int)FwTextPropType.ktptItalic, out _) == (int)FwTextToggleVal.kttvForceOn));
    }

    [Fact]
    public void AProposalNameMotifInsertsIntoANoteIsNeverReadAsMarkdown()
    {
        var project = NewProject();
        Add(project, "One");
        var id = CanonicalId.Mint();
        using (var database = ProjectMotifDatabase.Open(project))
            new ProposalRepository(database).CreateDraft("plural*x", id,
                $$"""{"proposalId":"{{id.Value}}","contractVersions":{},"requires":[],"operations":[]}""", "cli:test");

        Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-1", ResolvedBy: "plural*x"), As));

        using var cache = new FwDataProjectLoader().LoadCache(project);
        var stored = cache.LangProject.ResearchNotebookOA.RecordsOC.Single().DiscussionOA.ParagraphsOS.OfType<IStTxtPara>().Single().Contents;
        Assert.Contains("Proposal plural*x (", stored.Text, StringComparison.Ordinal);
        Assert.Equal(1, stored.RunCount);
        Assert.Contains("Proposal plural\\*x (", Show(project, "BI-1").Comments.Single(), StringComparison.Ordinal);
    }

    private string RichText(out Guid target)
    {
        target = Guid.NewGuid();
        var link = $"silfw://localhost/link?database={NewLangProjFixture.ProjectName}&tool=phonemeEdit&guid={target}&tag=";
        return $"First **bold** paragraph with [una palabra]{{ws=es}} and [a phoneme]({link}).\n\nSecond paragraph.";
    }

    private static void AssertRich(string? shown, Guid target)
    {
        Assert.NotNull(shown);
        Assert.Contains("**bold**", shown, StringComparison.Ordinal);
        Assert.Contains("[una palabra]{ws=es}", shown, StringComparison.Ordinal);
        Assert.Contains($"[a phoneme](/objects/{target}){{url=\"silfw://", shown, StringComparison.Ordinal);
        Assert.Contains("\n\nSecond paragraph.", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void ACommentKeepsFormattingLinksAndSeveralParagraphs()
    {
        var project = NewProject();
        Add(project, "One");
        var text = RichText(out var target);

        var shown = Ok(IssueCommands.Comment(new CommentIssueRequest(project, V, "BI-1", text), As));

        AssertRich(shown.Comments.Single(), target);
    }

    [Fact]
    public void AQuestionKeepsFormattingLinksAndSeveralParagraphs()
    {
        var project = NewProject();
        Add(project, "One");
        var text = RichText(out var target);

        var shown = Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-1", NeedsDecision: "owner", Question: text), As));

        AssertRich(shown.Links.Single(l => l.Kind == "needs-decision").Text, target);
        AssertRich(Show(project, "BI-1").Links.Single(l => l.Kind == "needs-decision").Text, target);
    }

    [Fact]
    public void AnAnswerToAQuestionKeepsFormattingLinksAndSeveralParagraphs()
    {
        var project = NewProject();
        Add(project, "One");
        Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-1", NeedsDecision: "owner", Question: "Keep it?"), As));
        var text = RichText(out var target);

        var shown = Ok(IssueCommands.Unlink(new UnlinkIssueRequest(project, V, "BI-1", NeedsDecision: "owner", Answer: text), As));

        AssertRich(shown.Links.Single(l => l.Kind == "needs-decision").Answer, target);
        Assert.Equal("Keep it?", Show(project, "BI-1").Links.Single(l => l.Kind == "needs-decision").Text);
    }

    [Fact]
    public void AnAnswerThatClosesAnIssueKeepsFormattingLinksAndSeveralParagraphs()
    {
        var project = NewProject();
        Add(project, "One");
        var text = RichText(out var target);

        Ok(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-1", Answer: text), As));

        AssertRich(Show(project, "BI-1").Answer, target);
    }

    [Fact]
    public void ADropReasonKeepsFormattingLinksAndSeveralParagraphs()
    {
        var project = NewProject();
        Add(project, "One");
        var text = RichText(out var target);

        Ok(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-1", Drop: text), As));

        AssertRich(Show(project, "BI-1").DropReason, target);
    }

    [Fact]
    public void AnInterpretationKeepsFormattingLinksAndSeveralParagraphs()
    {
        var project = NewProject();
        var text = RichText(out var target);

        var added = Ok(IssueCommands.Add(new AddIssueRequest(project, V, "One", Interpretation: text), As));

        AssertRich(added.Comments.Single(), target);
    }

    [Fact]
    public void ARawAngleBracketInACommentIsKeptAsTheLiteralTextTheWriterTyped()
    {
        var project = NewProject();
        Add(project, "One");

        var shown = Ok(IssueCommands.Comment(new CommentIssueRequest(project, V, "BI-1", "Is <ti> right?"), As));

        Assert.EndsWith("Is \\<ti> right?", shown.Comments.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public void TextThatIsNotValidMarkdownIsRefusedWithHowToWriteACharacterLiterallyAndNothingIsWritten()
    {
        var project = NewProject();
        Add(project, "One");
        Add(project, "Two");
        var bad = "Fine so far, then [broken]{ws=no-such-ws}.";

        var comment = IssueCommands.Comment(new CommentIssueRequest(project, V, "BI-1", bad), As);
        Assert.Equal("issue.invalid", Code(comment));
        Assert.Contains("backslash", comment.Refusal!.Message, StringComparison.Ordinal);
        Assert.Equal("issue.invalid", Code(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-1", NeedsDecision: "owner", Question: bad), As)));
        Assert.Equal("issue.invalid", Code(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-1", Answer: bad), As)));
        Assert.Equal("issue.invalid", Code(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-1", Drop: bad), As)));
        Assert.Equal("issue.invalid", Code(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-2", Done: true, Interpretation: bad), As)));

        var after = Show(project, "BI-1");
        Assert.Empty(after.Comments);
        Assert.Equal("open", after.Status);
        Assert.Empty(after.Links);
        Assert.Equal("open", Show(project, "BI-2").Status);
    }

    [Fact]
    public void AMultiLineClosingNoteIsKeptWholeReadBackAsTheClosureAndSurvivesALaterIntentEdit()
    {
        var project = NewProject();
        Ok(IssueCommands.Add(new AddIssueRequest(project, V, "One", Intent: "The intent."), As));
        Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Two", Intent: "Other intent."), As));

        Ok(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-1", Answer: "Answer line one.\n\nAnswer line two."), As));
        Ok(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-2", Drop: "Drop line one.\n\nDrop line two."), As));

        var one = Show(project, "BI-1");
        Assert.Equal("Answer line one.\n\nAnswer line two.", one.Answer);
        Assert.Equal("The intent.", one.Intent);
        Assert.Equal("Drop line one.\n\nDrop line two.", Show(project, "BI-2").DropReason);

        Ok(IssueCommands.Edit(new EditIssueRequest(project, V, "BI-1", Intent: "Replaced intent."), As));
        Ok(IssueCommands.Edit(new EditIssueRequest(project, V, "BI-2", Intent: "Replaced too."), As));

        var edited = Show(project, "BI-1");
        Assert.Equal("Replaced intent.", edited.Intent);
        Assert.Equal("Answer line one.\n\nAnswer line two.", edited.Answer);
        Assert.Equal("Drop line one.\n\nDrop line two.", Show(project, "BI-2").DropReason);
    }

    [Fact]
    public void AMultiParagraphQuestionAndAnswerAreEachKeptWhole()
    {
        var project = NewProject();
        Add(project, "One");
        Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-1", NeedsDecision: "owner", Question: "Question one.\n\nQuestion two."), As));
        Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-1", NeedsDecision: "lead", Question: "For the lead."), As));

        Ok(IssueCommands.Unlink(new UnlinkIssueRequest(project, V, "BI-1", NeedsDecision: "owner", Answer: "Answer one.\n\nAnswer two."), As));

        var links = Show(project, "BI-1").Links.Where(l => l.Kind == "needs-decision").ToList();
        var owner = links.Single(l => l.Ref == "owner");
        Assert.Equal("Question one.\n\nQuestion two.", owner.Text);
        Assert.Equal("Answer one.\n\nAnswer two.", owner.Answer);
        Assert.Equal("For the lead.", links.Single(l => l.Ref == "lead").Text);
    }

    [Fact]
    public void ConcurrentWritersToOneProjectEachGetADistinctNumberAndEveryIssueIsStored()
    {
        var project = NewProject();
        const int threads = 4, each = 3;
        var numbers = new System.Collections.Concurrent.ConcurrentBag<string>();
        var failures = new System.Collections.Concurrent.ConcurrentBag<string>();

        var workers = Enumerable.Range(0, threads).Select(thread => new Thread(() =>
        {
            for (var n = 0; n < each; n++)
            {
                for (var attempt = 0; attempt < 40; attempt++)
                {
                    try
                    {
                        var outcome = IssueCommands.Add(new AddIssueRequest(project, V, $"T{thread}-{n}"), As);
                        if (outcome.Succeeded) { numbers.Add(outcome.Value!.Item.Id); break; }
                        if (outcome.Refusal?.Code != "project.in-use") { failures.Add(outcome.Refusal?.Code + ": " + outcome.Refusal?.Message); break; }
                    }
                    catch (Exception exception) { failures.Add(exception.GetType().Name + ": " + exception.Message); break; }
                }
            }
        })).ToList();
        workers.ForEach(w => w.Start());
        workers.ForEach(w => w.Join());

        Assert.Empty(failures);
        Assert.Equal(threads * each, numbers.Count);
        Assert.Equal(numbers.Count, numbers.Distinct().Count());
        Assert.True(File.Exists(project));
        using var cache = new FwDataProjectLoader().LoadCache(project);
        Assert.Equal(threads * each, MotifIssueReader.Read(cache).All.Count);
    }

    [Fact]
    public void AWriteWhileAnotherWriterHoldsTheProjectLeaseIsRefusedInUse()
    {
        var project = NewProject();
        using var lease = ProjectApplyLease.TryAcquire(project);
        Assert.NotNull(lease);

        var outcome = IssueCommands.Add(new AddIssueRequest(project, V, "Blocked"), As);

        Assert.Equal("project.in-use", Code(outcome));
        lease!.Dispose();
        Assert.Equal("BI-1", Add(project, "Free now").Id);
    }

    [Fact]
    public void AnAutonomousAgentMayLinkAProposalToItsOwnIssueAndIsRefusedOnAPersonsIssue()
    {
        var project = NewProject();
        var person = Add(project, "A person's issue");
        As = TestActors.Agent;
        var mine = Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Mine", Interpretation: "filed"), As));
        var id = CanonicalId.Mint();
        using (var database = ProjectMotifDatabase.Open(project))
            new ProposalRepository(database).CreateDraft("plural", id,
                $$"""{"proposalId":"{{id.Value}}","contractVersions":{},"requires":[],"operations":[]}""", "cli:test");

        var refused = ProposalMetaCommands.LinkProposal(new LinkProposalRequest(project, V, "plural", person.Id, null, null, null, null, null, null), As);
        var linked = ProposalMetaCommands.LinkProposal(new LinkProposalRequest(project, V, "plural", mine.Id, null, null, null, null, null, null), As);

        Assert.Equal("issue.not-yours", Code(refused));
        Assert.True(linked.Succeeded, linked.Refusal?.Code + ": " + linked.Refusal?.Message);
        Assert.Contains(Show(project, mine.Id).Links, l => l.Kind == "resolves" && l.Ref == id.Value);
    }

    private static IDisposable Unnamed(string? agent = null) => AmbientEnvironment.Push(new Dictionary<string, string?>
        { [MotifSettings.Agent.Name] = agent, [MotifSettings.Lane.Name] = null });

    [Fact]
    public void AWriteWithNoNameGivenNeverPutsTheAccountNameInTheProjectFile()
    {
        var project = NewProject();
        var before = File.ReadAllLines(project).ToHashSet(StringComparer.Ordinal);
        using var _ = Unnamed();

        var added = Add(project, "One");
        Ok(IssueCommands.Comment(new CommentIssueRequest(project, V, "BI-1", "A note."), As));
        Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-1", NeedsDecision: "owner", Question: "Keep it?"), As));
        Ok(IssueCommands.Unlink(new UnlinkIssueRequest(project, V, "BI-1", NeedsDecision: "owner", Answer: "Yes."), As));
        Ok(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-1", Done: true), As));

        Assert.Equal("cli", added.CreatedBy);
        var written = string.Join('\n', File.ReadAllLines(project).Where(line => !before.Contains(line)));
        Assert.Contains("A note.", written, StringComparison.Ordinal);
        Assert.DoesNotContain(Environment.UserName, written, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AGivenPersonNameIsStoredAndOtherwiseTheAgentName()
    {
        var project = NewProject();
        using var _ = Unnamed("bot");

        var named = Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Named", Person: "Ana"), As));
        var byAgentName = Add(project, "Unnamed");

        Assert.Equal("cli:Ana", named.CreatedBy);
        Assert.Equal("cli:bot", byAgentName.CreatedBy);
    }

    [Fact]
    public void AnAgentMayNotNameAPerson()
    {
        var project = NewProject();

        var outcome = IssueCommands.Add(new AddIssueRequest(project, V, "One", Interpretation: "filed", Person: "Ana"), TestActors.Agent);

        Assert.Equal("issue.invalid", Code(outcome));
    }

    [Fact]
    public void TheRungsTriedRoundTripAndARungCountsFromOne()
    {
        var project = NewProject();
        Add(project, "One");

        var edited = Ok(IssueCommands.Edit(new EditIssueRequest(project, V, "BI-1", Rung: 3, RungTried: [1, 2]), As));

        Assert.Equal([1, 2], edited.RungTried);
        Assert.Equal("issue.invalid", Code(IssueCommands.Edit(new EditIssueRequest(project, V, "BI-1", RungTried: [0]), As)));
    }

    [Fact]
    public void AProposalsBlockedByLinkClearsWhenItsIssueCloses()
    {
        var project = NewProject();
        Add(project, "Blocker");
        var id = CanonicalId.Mint();
        using (var database = ProjectMotifDatabase.Open(project))
            new ProposalRepository(database).CreateDraft("waits", id,
                $$"""{"proposalId":"{{id.Value}}","contractVersions":{},"requires":[],"operations":[]}""", "cli:test");
        var blocked = ProposalMetaCommands.LinkProposal(new LinkProposalRequest(project, V, "waits", BlockedBy: "BI-1"), TestActors.Person);
        Assert.True(blocked.Value!.Proposal.Blocked, blocked.Refusal?.Message);

        Ok(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-1", Done: true), As));
        var after = ProposalMetaCommands.LinkProposal(new LinkProposalRequest(project, V, "waits", Guide: "GDR-1"), TestActors.Person);

        Assert.False(after.Value!.Proposal.Blocked);
        Assert.True(after.Value.Proposal.Links.Single(l => l.Kind == "blocked-by").Cleared);
    }

    [Fact]
    public void ListGroupsByLabelPrefixInOrderWithMultipleNoneAndOpenBlockedTotals()
    {
        var project = NewProject();
        Ok(IssueCommands.Add(new AddIssueRequest(project, V, "phon open", Labels: ["layer:phonology"]), As));
        Ok(IssueCommands.Add(new AddIssueRequest(project, V, "phon blocked", Labels: ["layer:phonology"], BlockedBy: ["BI-1"]), As));
        var closedLex = Ok(IssueCommands.Add(new AddIssueRequest(project, V, "lex done", Labels: ["layer:lexicon"]), As));
        Ok(IssueCommands.Close(new CloseIssueRequest(project, V, closedLex.Id, Done: true), As));
        Ok(IssueCommands.Add(new AddIssueRequest(project, V, "other layer", Labels: ["layer:other"]), As));
        Ok(IssueCommands.Add(new AddIssueRequest(project, V, "two layers", Labels: ["layer:rules", "layer:fiddly"]), As));
        Ok(IssueCommands.Add(new AddIssueRequest(project, V, "no layer", Labels: ["area:noun"]), As));

        var response = Listed(project, new ListIssuesRequest(project, V, Limit: 2, GroupBy: "layer:"));

        Assert.Equal(2, response.Items.Count);
        Assert.Equal(6, response.Total);
        Assert.Equal(5, response.OpenTotal);
        Assert.Equal(1, response.BlockedTotal);
        Assert.Equal("layer:", response.GroupBy);
        Assert.NotNull(response.NextCursor);
        Assert.Equal(
            [
                new IssueGroupCount("layer:phonology", 2, 2, 1, 0),
                new IssueGroupCount("layer:lexicon", 1, 0, 0, 1),
                new IssueGroupCount("layer:rules", 0, 0, 0, 0),
                new IssueGroupCount("layer:fiddly", 0, 0, 0, 0),
                new IssueGroupCount("layer:other", 1, 1, 0, 0),
                new IssueGroupCount("multiple", 1, 1, 0, 0),
                new IssueGroupCount("none", 1, 1, 0, 0),
            ],
            response.Groups);
    }

    [Fact]
    public void ListRejectsBlankGroupByPrefix()
    {
        var project = NewProject();
        Assert.False(IssueCommands.List(new ListIssuesRequest(project, V, GroupBy: "   ")).Succeeded);
    }

    [Fact]
    public void ListEmitsZeroOpenAndBlockedTotalsInJsonAndFoldsMixedCaseLayers()
    {
        var project = NewProject();
        var item = Ok(IssueCommands.Add(new AddIssueRequest(project, V, "closed phon", Labels: ["Layer:phonology"]), As));
        Ok(IssueCommands.Close(new CloseIssueRequest(project, V, item.Id, Done: true), As));

        var closed = Listed(project, new ListIssuesRequest(project, V, Closed: true, GroupBy: "layer:"));
        var json = JsonSerializer.Serialize(closed, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var document = JsonDocument.Parse(json);
        Assert.Equal(0, document.RootElement.GetProperty("openTotal").GetInt32());
        Assert.Equal(0, document.RootElement.GetProperty("blockedTotal").GetInt32());
        Assert.Equal(1, closed.Groups!.Count(group => string.Equals(group.Group, "layer:phonology", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(1, closed.Groups!.Single(group => group.Group == "layer:phonology").Closed);
    }

    [Fact]
    public void ListBoundsGroupsWithinReadBudget()
    {
        var project = NewProject();
        for (var i = 0; i < 120; i++)
            Ok(IssueCommands.Add(new AddIssueRequest(project, V, $"item-{i:D3}", Labels: [$"area:group-{i:D3}-with-a-descriptive-suffix"]), As));

        var bounded = Listed(project, new ListIssuesRequest(project, V, Limit: 1, GroupBy: "area:"));
        Assert.True(ReadBudget.EmittedBytes(bounded) <= ReadBudget.Bytes);
        Assert.True(bounded.GroupsOmitted > 0);
        Assert.Equal(122, bounded.Groups!.Count + bounded.GroupsOmitted);
    }

    private static MotifIssueNew New(string title, IReadOnlyDictionary<string, string>? data = null) =>
        new(title, null, null, null, "test", null, data ?? new Dictionary<string, string>());
}
