using System;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host;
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
    private const string Agent = CallerIdentity.McpPrefix + "tam/agent/s1";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-issue-writer-" + Guid.NewGuid().ToString("N"));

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

    private static IssueView Add(string project, string title, string? parent = null) =>
        Ok(IssueCommands.Add(new AddIssueRequest(project, V, title, Parent: parent)));

    private static IssueView Show(string project, string id) => Ok(IssueCommands.Show(new ShowIssueRequest(project, V, id)));

    private static void SetField(LcmCache cache, Guid record, string name, string value)
    {
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        var flid = metadata.GetFieldIds().Single(id => metadata.GetFieldName(id) == name);
        var hvo = cache.ServiceLocator.GetInstance<IRnGenericRecRepository>().GetObject(record).Hvo;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.DomainDataByFlid.SetString(hvo, flid, TsStringUtils.MakeString(value, cache.DefaultAnalWs)));
    }

    private void Renumber(string project, string id, string number)
    {
        var loader = new FwDataProjectLoader();
        using var cache = loader.LoadCache(project);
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
            BlockedBy: ["BI-2", "pangloss#891"], Cites: ["Black 3.1", "Swahili grammar"], Question: true)));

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

        Assert.Equal("issue.ambiguous", Code(IssueCommands.Edit(new EditIssueRequest(project, V, "BI-1", Title: "Changed"))));
        Assert.Equal("issue.ambiguous", Code(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-1", Done: true))));
    }

    [Fact]
    public void ALineBreakInAValueIsRefusedByName()
    {
        var project = NewProject();

        Assert.Equal("issue.value-has-line-break", Code(IssueCommands.Add(new AddIssueRequest(project, V, "Title", Scope: "a\nb"))));
        Assert.Equal("issue.value-has-line-break", Code(IssueCommands.Add(new AddIssueRequest(project, V, "Title", Cites: ["a\u2028b"]))));
        Assert.Equal("issue.value-has-line-break", Code(IssueCommands.Add(new AddIssueRequest(project, V, "Two\nlines"))));
        Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Fine")));
        Assert.Equal(1, IssueCommands.List(new ListIssuesRequest(project, V)).Value!.Total);
    }

    [Fact]
    public void OpenInFieldWorksRefusesAWriteWithProjectInUse()
    {
        var project = NewProject();
        using var held = new FileStream(project, FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.Equal("project.in-use", Code(IssueCommands.Add(new AddIssueRequest(project, V, "Blocked"))));
    }

    [Fact]
    public void OneCommandIsOneUndoAndABatchIsOneUndo()
    {
        var project = NewProject();
        var loader = new FwDataProjectLoader();
        using var cache = loader.LoadCache(project);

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
        using var _ = CallerIdentity.Enter(Agent);

        Assert.Equal("issue.interpretation-required", Code(IssueCommands.Add(new AddIssueRequest(project, V, "No reading"))));
        Assert.Empty(IssueCommands.List(new ListIssuesRequest(project, V)).Value!.Items);

        var added = Ok(IssueCommands.Add(new AddIssueRequest(project, V, "With reading", Interpretation: "I read this as a plural gap.")));

        var note = Assert.Single(Show(project, added.Id).Comments);
        Assert.Contains("I read this as a plural gap.", note);
        Assert.Contains(DateTime.UtcNow.ToString("yyyy-MM-dd"), note);
        Assert.Equal("issue.interpretation-required", Code(IssueCommands.AddLabels(new AddIssueLabelRequest(project, V, added.Id, ["a"]))));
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
        using var _ = CallerIdentity.Enter(Agent);

        Assert.Equal("issue.not-yours", Code(IssueCommands.Edit(new EditIssueRequest(project, V, person.Id, Title: "x", Interpretation: "why"))));
        Assert.Equal("issue.not-yours", Code(IssueCommands.Close(new CloseIssueRequest(project, V, person.Id, Done: true, Interpretation: "why"))));
        Assert.True(IssueCommands.Comment(new CommentIssueRequest(project, V, person.Id, "Seen again in Swahili.")).Succeeded);
        Assert.Contains("Seen again in Swahili.", Assert.Single(Show(project, person.Id).Comments));

        var mine = Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Mine", Interpretation: "filed")));
        Ok(IssueCommands.Edit(new EditIssueRequest(project, V, mine.Id, Title: "Mine, renamed", Interpretation: "renamed")));
        Assert.Equal("Mine, renamed", Show(project, mine.Id).Title);
    }

    [Fact]
    public void MovingReparentsAndReordersAndRefusesACycle()
    {
        var project = NewProject();
        Add(project, "Epic");
        Add(project, "A", "BI-1");
        Add(project, "B", "BI-1");

        Ok(IssueCommands.Edit(new EditIssueRequest(project, V, "BI-3", At: 1)));
        Assert.Equal(["BI-3", "BI-2"], Show(project, "BI-1").Children);
        Assert.Equal("issue.cycle", Code(IssueCommands.Edit(new EditIssueRequest(project, V, "BI-1", Parent: "BI-2"))));
        Ok(IssueCommands.Edit(new EditIssueRequest(project, V, "BI-2", NoParent: true)));
        Assert.Null(Show(project, "BI-2").Parent);
    }

    [Fact]
    public void ClosingWritesTheOutcomeAndAnOpenChildBlocksAParentClose()
    {
        var project = NewProject();
        Add(project, "Epic");
        Add(project, "Part", "BI-1");

        Assert.Equal("issue.parent-open-child", Code(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-1", Done: true))));
        var closed = Ok(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-2", Answer: "No, only after vowels.", Guide: "GDR-1")));
        Assert.Equal(("closed", "answered", "No, only after vowels."), (closed.Status, closed.Outcome, closed.Answer));
        Assert.Equal("issue.already-closed", Code(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-2", Done: true))));
        Ok(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-1", Done: true)));
    }

    [Fact]
    public void LabelsLinksAndANeedsDecisionQuestionRoundTrip()
    {
        var project = NewProject();
        Add(project, "One");
        Add(project, "Two");

        Ok(IssueCommands.AddLabels(new AddIssueLabelRequest(project, V, "BI-1", ["area:noun", "tier:small"])));
        Assert.Equal(["area:noun"], Ok(IssueCommands.RemoveLabels(new RemoveIssueLabelRequest(project, V, "BI-1", ["tier:small"]))).Labels);
        Assert.True(Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-1", BlockedBy: "BI-2"))).Blocked);
        Assert.Equal("issue.cycle", Code(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-2", BlockedBy: "BI-1"))));
        Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-2", NeedsDecision: "owner", Question: "Keep it?")));
        var decided = Ok(IssueCommands.Unlink(new UnlinkIssueRequest(project, V, "BI-2", NeedsDecision: "owner", Answer: "Yes.")));
        var link = decided.Links.Single(l => l.Kind == "needs-decision");
        Assert.True(link.Cleared);
        Assert.Equal("Yes.", link.Answer);
        Assert.False(Ok(IssueCommands.Unlink(new UnlinkIssueRequest(project, V, "BI-1", BlockedBy: "BI-2"))).Blocked);
    }

    [Fact]
    public void ARichMultiParagraphDescriptionKeepsItsRunsWritingSystemsAndLinks()
    {
        var project = NewProject();
        var target = Guid.NewGuid();
        var link = $"silfw://localhost/link?database={NewLangProjFixture.ProjectName}&tool=phonemeEdit&guid={target}&tag=";
        var intent = $"First paragraph with **bold** text, [una palabra]{{ws=es}} and [a phoneme]({link}).\n\nSecond paragraph.";

        var added = Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Rich", Intent: intent)));

        Assert.Contains($"[a phoneme](/objects/{target}){{url=\"silfw://", added.Intent, StringComparison.Ordinal);
        Assert.StartsWith("First paragraph with **bold** text, [una palabra]{ws=es} and ", added.Intent, StringComparison.Ordinal);
        Assert.EndsWith("\n\nSecond paragraph.", added.Intent, StringComparison.Ordinal);
        var loader = new FwDataProjectLoader();
        using var cache = loader.LoadCache(project);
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
        Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-1", FollowUpOf: "BI-2")));

        using (var cache = new FwDataProjectLoader().LoadCache(project))
        {
            var one = cache.LangProject.ResearchNotebookOA.RecordsOC.Single(r => r.Title.Text == "One");
            Assert.Equal(["Two"], one.SeeAlsoRC.Select(r => r.Title.Text).ToArray());
        }
        Assert.Contains(Show(project, "BI-1").Links, l => l.Kind == "follow-up-of" && l.Ref == "BI-2");

        Ok(IssueCommands.Unlink(new UnlinkIssueRequest(project, V, "BI-1", FollowUpOf: "BI-2")));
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
                $$"""{"proposalId":"{{id.Value}}","contractVersions":{},"requires":[],"operations":[]}""");

        var shown = Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-1", ResolvedBy: "plural")));

        Assert.Contains(shown.Comments, c => c.Contains("resolved-by Proposal plural", StringComparison.Ordinal) && c.Contains(id.Value, StringComparison.Ordinal));
        Assert.Contains(shown.Links, l => l.Kind == "resolves" && l.Ref == id.Value);
    }

    [Fact]
    public void AnAutonomousCliAgentIsNotThePersonWhoseCliIdentityItWouldShare()
    {
        var project = NewProject();
        var person = Add(project, "A person's issue");
        using var _ = CallerIdentity.EnterAutonomousCli();

        Assert.Equal("issue.not-yours", Code(IssueCommands.Close(new CloseIssueRequest(project, V, person.Id, Drop: "x", Interpretation: "y"))));
        Assert.Equal("issue.not-yours", Code(IssueCommands.Edit(new EditIssueRequest(project, V, person.Id, Title: "x", Interpretation: "y"))));
        var mine = Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Mine", Interpretation: "filed")));
        Assert.StartsWith(CallerIdentity.CliAgentPrefix, mine.CreatedBy, StringComparison.Ordinal);
        Ok(IssueCommands.Edit(new EditIssueRequest(project, V, mine.Id, Title: "Mine, renamed", Interpretation: "renamed")));
    }

    [Fact]
    public void AParagraphFwmdCannotWriteIsShownAsPlainTextWithAFindingAndNothingCrashes()
    {
        var project = NewProject();
        Add(project, "One");
        var loader = new FwDataProjectLoader();
        using (var cache = loader.LoadCache(project))
        {
            var record = cache.LangProject.ResearchNotebookOA.RecordsOC.Single(r => r.Title.Text == "One");
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var text = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
                record.DescriptionOA = text;
                var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
                text.ParagraphsOS.Add(paragraph);
                var builder = TsStringUtils.MakeString("odd text", cache.DefaultAnalWs).GetBldr();
                builder.SetStrPropValue(0, builder.Length, (int)FwTextPropType.ktptObjData, "\u0001not-a-guid");
                paragraph.Contents = builder.GetString();
            });
            loader.Save(cache, project);
        }

        var shown = Show(project, "BI-1");

        Assert.Equal("odd text", shown.Intent);
        using var after = loader.LoadCache(project);
        Assert.Contains(MotifIssueReader.Read(after).Findings, f => f.Kind == MotifIssueFindingKinds.TextUnwritable);
        Ok(IssueCommands.AddLabels(new AddIssueLabelRequest(project, V, "BI-1", ["a"])));
    }

    [Fact]
    public void AnAgentsIntentEditIsRefusedWhenTheDescriptionHoldsParagraphsAPersonMayHaveAdded()
    {
        var project = NewProject();
        using var agent = CallerIdentity.Enter(Agent);
        var empty = Ok(IssueCommands.Add(new AddIssueRequest(project, V, "No intent yet", Interpretation: "filed")));
        Ok(IssueCommands.Edit(new EditIssueRequest(project, V, empty.Id, Intent: "First reading.", Interpretation: "set intent")));
        var loader = new FwDataProjectLoader();
        using (var cache = loader.LoadCache(project))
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

        Assert.Equal("issue.not-yours", Code(IssueCommands.Edit(new EditIssueRequest(project, V, empty.Id, Intent: "Replacement.", Interpretation: "rewrite"))));

        Assert.Equal("First reading.\n\nAdded by a person in FieldWorks.", Show(project, empty.Id).Intent);
    }

    [Fact]
    public void ALinkToAnIssueDeletedInFieldWorksCanStillBeRemovedAndANewOneToNothingIsRefused()
    {
        var project = NewProject();
        Add(project, "One");
        var other = Add(project, "Two");
        Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-1", BlockedBy: "BI-2")));
        var loader = new FwDataProjectLoader();
        using (var cache = loader.LoadCache(project))
        {
            var two = cache.LangProject.ResearchNotebookOA.RecordsOC.Single(r => r.Title.Text == "Two");
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => cache.DomainDataByFlid.DeleteObj(two.Hvo));
            loader.Save(cache, project);
        }

        var unlinked = Ok(IssueCommands.Unlink(new UnlinkIssueRequest(project, V, "BI-1", BlockedBy: other.RecordId)));

        Assert.DoesNotContain(unlinked.Links, l => l.Kind == "blocked-by");
        Assert.Equal("issue.not-found", Code(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-1", BlockedBy: Guid.NewGuid().ToString()))));
    }

    [Fact]
    public void ACascadeDropByAnAgentIsRefusedWholeWhenAnyOpenDescendantIsAPersons()
    {
        var project = NewProject();
        using (var agent = CallerIdentity.Enter(Agent))
        {
            Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Epic", Interpretation: "filed")));
            Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Mine", Parent: "BI-1", Interpretation: "filed")));
        }
        Add(project, "A person's child", "BI-1");

        using var _ = CallerIdentity.Enter(Agent);
        Assert.Equal("issue.not-yours", Code(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-1", Drop: "no", Cascade: true, Interpretation: "drop"))));

        Assert.All(new[] { "BI-1", "BI-2", "BI-3" }, id => Assert.Equal("open", Show(project, id).Status));
    }

    [Fact]
    public void AWriterRefusedWhileAnotherHoldsTheProjectLeavesTheNumbersAloneAndWritesOnceItIsFree()
    {
        var project = NewProject();
        Add(project, "One");
        using (new FileStream(project, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal("project.in-use", Code(IssueCommands.Add(new AddIssueRequest(project, V, "Blocked"))));
            Assert.Equal("project.in-use", Code(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-1", Done: true))));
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
        Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-2", FollowUpOf: "BI-1")));
        Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-2", NeedsDecision: "owner", Question: "Keep it?")));
        Ok(IssueCommands.Comment(new CommentIssueRequest(project, V, "BI-1", "A note.")));
        Ok(IssueCommands.Edit(new EditIssueRequest(project, V, "BI-2", Intent: "Intent.", At: 1)));
        Ok(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-2", Done: true)));

        Assert.Equal(before, Digest());
    }

    [Fact]
    public void ValuesMotifInsertsAreKeptAsTypedAndNeverReadAsMarkdown()
    {
        var project = NewProject();
        Add(project, "One");
        Add(project, "Two");

        Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-1", NeedsDecision: "owner", Question: "Is <ti> right?")));
        var decided = Ok(IssueCommands.Unlink(new UnlinkIssueRequest(project, V, "BI-1", NeedsDecision: "owner", Answer: "Yes, *-ti* and <ti>.")));
        var closed = Ok(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-2", Drop: "Not *-ti* <b>")));

        Assert.Equal("Yes, *-ti* and <ti>.", decided.Links.Single(l => l.Kind == "needs-decision").Answer);
        Assert.Equal("Not *-ti* <b>", closed.DropReason);
    }

    [Fact]
    public void TmpExplore()
    {
        var project = NewProject();
        Add(project, "One");
        var loader = new FwDataProjectLoader();
        var lines = new List<string>();
        using var cache = loader.LoadCache(project);
        var record = cache.LangProject.ResearchNotebookOA.RecordsOC.Single(r => r.Title.Text == "One");
        var variants = new List<(string, string, string)>();
        for (var c = 0; c < 32; c++) variants.Add(("ctl" + c, "a" + (char)c + "b", ""));
        foreach (var style in new[] { "Heading 1", "Bulleted List", "Numbered List", "Block Quote", "Table Header", "Nonexistent" })
            foreach (var body in new[] { "", "x", "x\u2028y", "\u2028" })
                variants.Add(("style " + style + " [" + body.Replace("\u2028", "LS") + "]", body, style));
        variants.Add(("fffc", "a\uFFFCb", ""));
        variants.Add(("surrogate", "a\uD800b", ""));
        variants.Add(("zwj", "a\u200Db\u202E", ""));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var text = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            record.DescriptionOA = text;
            foreach (var (name, body, style) in variants)
            {
                var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
                text.ParagraphsOS.Add(paragraph);
                paragraph.Contents = TsStringUtils.MakeString(body, cache.DefaultAnalWs);
                var props = TsStringUtils.MakePropsBldr();
                props.SetStrPropValue((int)FwTextStyleProp.kspNamedStyle, style.Length == 0 ? "Normal" : style);
                paragraph.StyleRules = props.GetTextProps();
                lines.Add("variant " + name);
            }
        });
        var tree = MotifIssueReader.Read(cache);
        lines.AddRange(tree.Findings.Select(f => f.Message));
        File.WriteAllLines("/home/johnm/work/motif.worktrees/cli-issue-1699-s3-writer/.test-logs/explore.txt", lines);
    }

    private static MotifIssueNew New(string title, IReadOnlyDictionary<string, string>? data = null) =>
        new(title, null, null, null, "test", null, data ?? new Dictionary<string, string>());
}
