using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>The Guide sections a Proposal affects (#1282): the join, the summary in <c>proposal show</c>, and <c>query guide --affected</c>.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class ProposalGuideSectionsTests(PristineProjectFixture pristine)
{
    private static OperationEnvelope Operation(Guid? target = null, Guid? created = null, Guid? owner = null, string kind = "lexicon/set-form", string? after = null) => new(CanonicalId.Mint(), kind,
        created is { } entity ? CanonicalId.FromGuid(entity) : null, target is { } id ? CanonicalId.FromGuid(id) : null,
        after is not null ? JsonDocument.Parse(after).RootElement
            : owner is { } parent ? JsonDocument.Parse($"{{\"owner\":\"{CanonicalId.FromGuid(parent).Value}\"}}").RootElement : null);

    private static string Id(Guid id) => CanonicalId.FromGuid(id).Value;

    private (string Project, LcmCache Cache) Seeded(bool withBaseline = false)
    {
        var cache = pristine.NewScratch();
        SeededGdrs.Seed(cache);
        SeededGdrs.SeedLinks(cache);
        new FwDataProjectLoader().SavePrivate(cache);
        if (withBaseline)
        {
            var root = Path.Combine(Path.GetDirectoryName(cache.ProjectId.Path)!, "guide-affected-root");
            Directory.CreateDirectory(root);
            Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(cache.ProjectId.Path), root).Succeeded);
        }
        return (cache.ProjectId.Path, cache);
    }

    private static (ILexEntry Entry, GuideSection Section) Linked(LcmCache cache, GuideLinkIndex index)
    {
        var section = Assert.Single(index.Sections, candidate => candidate.Number == SeededGdrs.LinksRecord);
        var entry = section.Links.Select(link => cache.ServiceLocator.ObjectRepository.TryGetObject(link, out var found) ? found : null).OfType<ILexEntry>().First();
        return (entry, section);
    }

    [Fact]
    public void ARuleEditListsTheSectionsLinkingTheObjectOrAnOwnerOfItAndACreatedObjectCountsAsItsOwner()
    {
        var (_, cache) = Seeded();
        using var owned = cache;
        var index = GuideLinkIndex.Build(cache);
        var (entry, section) = Linked(cache, index);
        var allomorph = entry.LexemeFormOA.Guid;

        var edit = Assert.Single(ProposalGuideSections.Compute(index, cache, [Operation(target: allomorph)]));
        Assert.Equal(section.CanonicalIdText, edit.Id);
        Assert.Equal("links-changed-object", edit.Reason);
        Assert.Equal([CanonicalId.FromGuid(allomorph).Value], edit.Via);

        var createdId = Guid.NewGuid();
        var created = Assert.Single(ProposalGuideSections.Compute(index, cache, [Operation(created: createdId, owner: entry.Guid)]));
        Assert.Equal(section.CanonicalIdText, created.Id);
        Assert.Equal([CanonicalId.FromGuid(createdId).Value], created.Via);

        var chained = Guid.NewGuid();
        var viaCreatedOwner = Assert.Single(ProposalGuideSections.Compute(index, cache,
            [Operation(created: createdId, owner: entry.Guid), Operation(created: chained, owner: createdId)]));
        Assert.Equal(section.CanonicalIdText, viaCreatedOwner.Id);
        Assert.Equal(2, viaCreatedOwner.Via.Count);
    }

    [Fact]
    public void ASectionTheProposalEditsIsMarkedChangedAndAProposalTouchingNothingCitedIsAnEmptyListNotAnError()
    {
        var (_, cache) = Seeded();
        using var owned = cache;
        var index = GuideLinkIndex.Build(cache);
        var section = Assert.Single(index.Sections, candidate => candidate.Number == "GDR-1");

        var edited = Assert.Single(ProposalGuideSections.Compute(index, cache, [Operation(target: section.Id)]));
        Assert.Equal("changed", edited.Reason);

        var none = ProposalGuideSections.Compute(index, cache, [Operation(target: cache.LangProject.LexDbOA.Guid), Operation(target: Guid.NewGuid())]);
        Assert.Empty(none);
        var summary = ProposalGuideSections.Summarize(none, "p");
        Assert.Equal(0, summary.Total);
        Assert.Empty(summary.Sections);
        Assert.Null(summary.Unavailable);
        Assert.Equal("Guide sections affected: none\nguideState: " + GuideSectionsAffected.BaselineState, summary.ToText());
    }

    [Fact]
    public void TheEmbeddedListIsCappedWithTheTotalAndTheCommandThatListsThemAll()
    {
        var sections = Enumerable.Range(0, GuideSectionsAffected.Shown + 3)
            .Select(number => new GuideSectionHit(Id(Guid.NewGuid()), "GDR-" + number, "t", "changed", ["x"])).ToArray();

        var summary = ProposalGuideSections.Summarize(sections, "P1");

        Assert.Equal(sections.Length, summary.Total);
        Assert.Equal(GuideSectionsAffected.Shown, summary.Sections.Count);
        Assert.Contains("--at P1 --affected", summary.Next, StringComparison.Ordinal);

        var full = ProposalGuideSections.Summarize(sections, "P1", includeAll: true);
        Assert.Equal(sections.Length, full.Total);
        Assert.Equal(sections.Length, full.Sections.Count);
        Assert.Null(full.Next);
    }

    [Fact]
    public void ShowOutWritesEveryAffectedGuideSectionWhileKeepingTheInlineReplyBounded()
    {
        var (project, cache) = Seeded(withBaseline: false);
        var count = GuideSectionsAffected.Shown + 5;
        var ids = new List<string>();
        using (cache)
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var list = SeededGdrs.Records(cache);
                for (var i = 0; i < count; i++)
                {
                    var item = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create();
                    list.PossibilitiesOS.Add(item);
                    var number = "GDR-OUT-" + i;
                    item.Abbreviation.set_String(cache.DefaultAnalWs, number);
                    item.Name.set_String(cache.DefaultAnalWs, "Section " + i);
                    ids.Add(number);
                }
            });
            cache.ActionHandlerAccessor.Commit();
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(project, NoBackground: true),
            SIL.Motif.Worker.RunnerOptions.ResolveRoot()).Succeeded);

        string? draft = null;
        foreach (var number in ids)
        {
            var edited = GdrEditCommands.Edit(new GdrEditRequest(project, number, "edited section " + number.Replace("GDR-", "", StringComparison.Ordinal), draft), TestActors.Person);
            Assert.True(edited.Succeeded, edited.Refusal?.Message);
            draft = edited.Value!.DraftName;
        }

        var outFile = Path.Combine(Path.GetDirectoryName(project)!, "proposal.json");
        var shown = ProposalCommands.Show(new ShowProposalRequest(project, "test", draft!, OutPath: outFile), TestActors.Person);
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Equal(count, shown.Value!.GuideSections!.Total);
        Assert.Equal(GuideSectionsAffected.Shown, shown.Value.GuideSections.Sections.Count);
        Assert.Contains($"--at {shown.Value.ProposalId} --affected", shown.Value.GuideSections.Next, StringComparison.Ordinal);

        var file = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(outFile))!["guideSections"]!;
        Assert.Equal(count, file["total"]!.GetValue<int>());
        Assert.Equal(count, file["sections"]!.AsArray().Count);
        Assert.Null(file["next"]);
    }

    [Fact]
    public void ProposalShowAndTheQueryListTheSameSectionsForAStagedGuideEdit()
    {
        var (project, cache) = Seeded(withBaseline: true);
        cache.Dispose();
        var staged = GdrEditCommands.Edit(new GdrEditRequest(project, SeededGdrs.LinksRecord, "replaced body"), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);

        var shown = ProposalCommands.Show(new ShowProposalRequest(project, "test", staged.Value!.DraftName), TestActors.Person);
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        var embedded = Assert.Single(shown.Value!.GuideSections!.Sections);
        Assert.Equal("changed", embedded.Reason);
        Assert.Equal(GuideSectionsAffected.BaselineState, shown.Value.GuideSections!.GuideState);
        Assert.Equal(SeededGdrs.LinksRecord, embedded.Number);

        var query = SubjectQueryCommand.Run(new SubjectQueryRequest(project, "guide", At: shown.Value.ProposalId, Affected: true, Vs: "baseline"), TestActors.Person);
        Assert.True(query.Succeeded, query.Refusal?.Code + ": " + query.Refusal?.Message);
        var row = Assert.Single(query.Value!["rows"]!.AsArray())!;
        Assert.Equal(embedded.Id, row["id"]!.GetValue<string>());
        Assert.Equal("changed", row["reason"]!.GetValue<string>());
        Assert.Equal(GuideSectionsAffected.BaselineState, query.Value!["guideState"]!.GetValue<string>());
        Assert.NotEmpty(row["via"]!.AsArray());
    }

    [Fact]
    public void AnEvidenceItemLeftOverFromTheRetiredPerWordRowsReadsAsAnOrdinaryGuideSection()
    {
        var (_, cache) = Seeded();
        using var owned = cache;
        var stray = SeededStrayItem.Add(cache, "GDR-1", "Evidence: expected, 1 word(s)", SeededStrayItem.OldEvidenceLines);

        var index = GuideLinkIndex.Build(cache);

        Assert.False(SIL.Motif.Runner.Operations.GdrSectionSupport.IsGuideData(stray));
        var section = Assert.Single(index.Sections, candidate => candidate.Id == stray.Guid);
        Assert.Equal("Evidence: expected, 1 word(s)", section.Title);
        Assert.Equal(index.Sections.Single(candidate => candidate.Number == "GDR-1").Id, section.Parent);
        Assert.Empty(section.Patterns);
    }

    [Fact]
    public void ASectionTheProposalCreatesIsListedInItsOwnRightAndAPatternUnderItOrUnderABaselineSectionCounts()
    {
        var (_, cache) = Seeded();
        using var owned = cache;
        var index = GuideLinkIndex.Build(cache);
        var existing = Assert.Single(index.Sections, candidate => candidate.Number == "GDR-1");
        var fresh = Guid.NewGuid();
        var patternUnderFresh = Guid.NewGuid();
        var patternUnderExisting = Guid.NewGuid();

        var hits = ProposalGuideSections.Compute(index, cache,
        [
            Operation(target: cache.LangProject.Guid, created: fresh, kind: "guide/section/create",
                after: $"{{\"id\":\"GDR-99\",\"title\":\"New part\",\"parent\":\"{existing.CanonicalIdText}\"}}"),
            Operation(created: patternUnderFresh, kind: "guide/pattern/create", after: $"{{\"parent\":\"{Id(fresh)}\"}}"),
            Operation(created: patternUnderExisting, kind: "guide/pattern/create", after: $"{{\"parent\":\"{existing.CanonicalIdText}\"}}"),
        ]);

        var baseline = Assert.Single(hits, hit => hit.Id == existing.CanonicalIdText);
        Assert.Equal("changed", baseline.Reason);
        Assert.Equal([Id(patternUnderExisting)], baseline.Via);
        var made = Assert.Single(hits, hit => hit.Created);
        Assert.Equal(Id(fresh), made.Id);
        Assert.Equal(("GDR-99", "New part", "created"), (made.Number, made.Title, made.Reason));
        Assert.Contains(Id(patternUnderFresh), made.Via);
        Assert.Equal(2, hits.Count);
        Assert.Equal(made, hits[^1]);
    }

    [Fact]
    public void AddingALinkInsideASectionListsTheSectionAsChangedAndEveryAnswerSaysTheGuideIsReadAtTheBaseline()
    {
        var (_, cache) = Seeded();
        using var owned = cache;
        var index = GuideLinkIndex.Build(cache);
        var section = Assert.Single(index.Sections, candidate => candidate.Number == "GDR-1");
        var entry = cache.LangProject.LexDbOA.Entries.First();

        var hits = ProposalGuideSections.Compute(index, cache,
            [Operation(target: section.Id, kind: "text/setParagraphs", after: $"{{\"paragraphs\":[{{\"text\":\"see silfw://{entry.Guid}\"}}]}}")]);

        var hit = Assert.Single(hits);
        Assert.Equal("changed", hit.Reason);
        var summary = ProposalGuideSections.Summarize(hits, "P1");
        Assert.Equal(GuideSectionsAffected.BaselineState, summary.GuideState);
        Assert.Contains("(changed)", summary.ToText(), StringComparison.Ordinal);
        Assert.EndsWith("guideState: " + GuideSectionsAffected.BaselineState, summary.ToText(), StringComparison.Ordinal);
        Assert.Equal(GuideSectionsAffected.BaselineState, ProposalGuideSections.Summarize([], "P1").GuideState);
        Assert.Equal(GuideSectionsAffected.BaselineState, new GuideSectionsAffected(0, [], Unavailable: "x").GuideState);
    }

    [Fact]
    public void AMessageOfAnUnreadableGuideIsBoundedAndAnOversizedRowIsRefused()
    {
        var long_ = new string('x', 5000);
        var bounded = ProposalGuideSections.Bound(long_);
        Assert.True(bounded.Length < 250, bounded.Length.ToString());
        Assert.Equal("short", ProposalGuideSections.Bound("short"));

        var via = new JsonArray([.. Enumerable.Range(0, 600).Select(n => (JsonNode)("id" + n.ToString("D20")))]);
        var page = new JsonObject { ["rows"] = new JsonArray(new JsonObject { ["id"] = "S1", ["via"] = via }) };
        var refusal = Assert.IsType<Refusal>(GuideSubject.OverBudget(ReadSubjects.Guide, page, "motif query guide --at P --affected --select id,number,reason"));
        Assert.Equal(RefusalCodes.GuideRowOverBudget, refusal.Code);
        Assert.Contains("--affected", refusal.Facts["next"], StringComparison.Ordinal);
    }

    [Fact]
    public void TheAffectedQueryPagesAndAnUnknownSectionIdIsRefused()
    {
        var (project, cache) = Seeded(withBaseline: true);
        cache.Dispose();
        Assert.True(GdrEditCommands.Edit(new GdrEditRequest(project, "GDR-1", "first body"), TestActors.Person).Succeeded);
        var staged = GdrEditCommands.Edit(new GdrEditRequest(project, SeededGdrs.LinksRecord, "second body"), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var proposal = ProposalCommands.Show(new ShowProposalRequest(project, "test", staged.Value!.DraftName), TestActors.Person).Value!.ProposalId;

        var first = SubjectQueryCommand.Run(new SubjectQueryRequest(project, "guide", At: proposal, Affected: true, Limit: 1), TestActors.Person);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        Assert.Single(first.Value!["rows"]!.AsArray());
        var cursor = first.Value["nextCursor"]?.GetValue<string>();
        Assert.False(string.IsNullOrEmpty(cursor));
        var second = SubjectQueryCommand.Run(new SubjectQueryRequest(project, "guide", At: proposal, Affected: true, Limit: 1, Cursor: cursor), TestActors.Person);
        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.NotEqual(first.Value["rows"]![0]!["id"]!.GetValue<string>(), second.Value!["rows"]![0]!["id"]!.GetValue<string>());

        var unknown = SubjectQueryCommand.Run(new SubjectQueryRequest(project, "guide", At: proposal, Affected: true, Where: "id is GDR-nope"), TestActors.Person);
        Assert.False(unknown.Succeeded);
        Assert.Equal(RefusalCodes.GdrNotFound, unknown.Refusal!.Code);
    }

    [Fact]
    public async Task DryRunListsTheSameSectionsAsProposalShow()
    {
        var (project, cache) = Seeded(withBaseline: true);
        cache.Dispose();
        var root = Path.Combine(Path.GetDirectoryName(project)!, "guide-affected-root");
        Assert.True(GdrEditCommands.Edit(new GdrEditRequest(project, SeededGdrs.LinksRecord, "dry run body"), TestActors.Person).Succeeded);
        var version = MotifProductVersion.CurrentText;
        var finalized = DraftRationale.Finalize(new FinalizeRequest(project, version, PendingChanges.DraftName));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var proposal = finalized.Value!.ProposalId;
        var queued = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(project, version, proposal));
        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(root));
        try
        {
            runner.Start(project);
            await runner.WhenIdleAsync();
            var dryRun = JobCommands.WaitForDryRun(new WaitForDryRunRequest(project, version, proposal, queued.Value!.JobId, TimeSpan.FromMinutes(2)));
            Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
            var shown = ProposalCommands.Show(new ShowProposalRequest(project, version, proposal), TestActors.Person);
            Assert.True(shown.Succeeded, shown.Refusal?.Message);
            var listed = Assert.Single(dryRun.Value!.GuideSections!.Sections);
            Assert.Equal(SeededGdrs.LinksRecord, listed.Number);
            Assert.Equal("changed", listed.Reason);
            Assert.Equal(shown.Value!.GuideSections!.Sections, dryRun.Value.GuideSections.Sections);
            Assert.Equal(GuideSectionsAffected.BaselineState, dryRun.Value.GuideSections.GuideState);
        }
        finally { await runner.DisposeAsync(); }
    }

    [Fact]
    public void ALockedOrBusyProjectIsAReadFailureForBothTheEmbeddedListAndTheAffectedQuery()
    {
        Assert.True(ProposalGuideSections.IsReadFailure(new LcmFileLockedException("held")));
        Assert.True(ProposalGuideSections.IsReadFailure(new ProjectBaselineBusyException()));
        Assert.True(ProposalGuideSections.IsReadFailure(new IOException("x")));
        Assert.False(ProposalGuideSections.IsReadFailure(new ArgumentException("x")));
    }

    [Fact]
    public void AffectedNeedsTheGuideSubjectAProposalAndTheBaselineSide()
    {
        var (project, cache) = Seeded(withBaseline: true);
        cache.Dispose();

        Assert.False(SubjectQueryCommand.Run(new SubjectQueryRequest(project, "entries", At: "p", Affected: true), TestActors.Person).Succeeded);
        Assert.False(SubjectQueryCommand.Run(new SubjectQueryRequest(project, "guide", Affected: true), TestActors.Person).Succeeded);
        Assert.False(SubjectQueryCommand.Run(new SubjectQueryRequest(project, "guide", At: "baseline", Affected: true), TestActors.Person).Succeeded);
        Assert.False(SubjectQueryCommand.Run(new SubjectQueryRequest(project, "guide", At: "p", Vs: "approved:x.jsonl", Affected: true), TestActors.Person).Succeeded);
        Assert.False(SubjectQueryCommand.Run(new SubjectQueryRequest(project, "guide", Vs: "baseline"), TestActors.Person).Succeeded);
    }

    [Fact]
    public void CreatingASiblingRuleHitsASectionLinkingAnExistingRuleWithoutDoubleCounting()
    {
        var (_, cache) = Seeded();
        using var owned = cache;
        IPhRegularRule? rule = null;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var phonData = cache.LangProject.PhonologicalDataOA;
            rule = cache.ServiceLocator.GetInstance<IPhRegularRuleFactory>().Create();
            phonData.PhonRulesOS.Add(rule);
            rule.Name.set_String(cache.DefaultAnalWs, "existing rule");
            var section = SeededGdrs.Records(cache).PossibilitiesOS
                .First(item => item.Abbreviation.get_String(cache.DefaultAnalWs).Text == "GDR-1");
            var para = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            section.DiscussionOA.ParagraphsOS.Add(para);
            var bldr = para.Contents.GetBldr();
            bldr.Replace(0, 0, "see rule", null);
            var link = new SIL.TextEditing.Markdown.MarkdownObject
            {
                Kind = SIL.TextEditing.Markdown.MarkdownObjectKind.InternalLink,
                Guid = rule.Guid,
                Url = SIL.Motif.Host.PanGloss.FieldWorksLinks.ForTarget("proj",
                    new SIL.Motif.Host.PanGloss.FieldWorksLinkTarget("PhonologicalRuleEdit", rule.Guid)),
            };
            Assert.True(SIL.TextEditing.Markdown.DefaultObjectMapper.Instance.TryCreateObjData(link, out var objData, out _));
            bldr.SetStrPropValue(0, 8, (int)SIL.LCModel.Core.KernelInterfaces.FwTextPropType.ktptObjData, objData);
            para.Contents = bldr.GetString();
        });
        var index = GuideLinkIndex.Build(cache);
        var phonDataId = cache.LangProject.PhonologicalDataOA.Guid;
        var ops = new[]
        {
            Operation(target: phonDataId, created: Guid.NewGuid(), kind: SIL.Motif.Runner.Operations.PhPhonDataPhonRulesOperationKinds.Create),
            Operation(target: phonDataId, created: Guid.NewGuid(), kind: SIL.Motif.Runner.Operations.PhPhonDataPhonRulesOperationKinds.Create),
        };

        var hit = Assert.Single(ProposalGuideSections.Compute(index, cache, ops));
        Assert.Equal("GDR-1", hit.Number);
        Assert.Equal("links-changed-object", hit.Reason);
        Assert.Equal(2, hit.AddedCount);
        Assert.Equal(0, hit.ChangedCount);
        var summary = ProposalGuideSections.Summarize([hit], "P1");
        Assert.Contains("GDR-1 (left as it is: 2 added)", summary.ToText(), StringComparison.Ordinal);
    }

    [Fact]
    public void AffectedGuideSectionFormatsLeftAsItIsAndReaffirmedStates()
    {
        var id = Id(Guid.NewGuid());
        var addedAndChanged = new GuideSectionsAffected(1, [new AffectedGuideSection(id, "GDR-2", "Rules", "links-changed-object", 3, 1)]);
        Assert.Contains("GDR-2 (left as it is: 3 added, 1 changed)", addedAndChanged.ToText(), StringComparison.Ordinal);

        var bare = new GuideSectionsAffected(1, [new AffectedGuideSection(id, "GDR-3", "Slots", "links-changed-object")]);
        Assert.Contains("GDR-3 (left as it is)", bare.ToText(), StringComparison.Ordinal);

        var reaffirmed = new GuideSectionsAffected(1, [new AffectedGuideSection(id, "GDR-4", "Classes", "reaffirmed")]);
        Assert.Contains("GDR-4 (reaffirmed)", reaffirmed.ToText(), StringComparison.Ordinal);

        var reasonColumn = ReadSubjects.Guide.Columns.Single(column => column.Name == "reason");
        Assert.Contains("reaffirmed", reasonColumn.Values!);
    }

    [Fact]
    public void AffectedQueryAcceptsReaffirmedInReasonWhereFilter()
    {
        var (project, cache) = Seeded(withBaseline: true);
        cache.Dispose();
        Assert.True(GdrEditCommands.Edit(new GdrEditRequest(project, "GDR-1", "body"), TestActors.Person).Succeeded);
        var proposal = ProposalCommands.Show(new ShowProposalRequest(project, "test", PendingChanges.DraftName), TestActors.Person).Value!.ProposalId;

        var filtered = SubjectQueryCommand.Run(new SubjectQueryRequest(project, "guide", At: proposal, Affected: true, Where: "reason is reaffirmed"), TestActors.Person);
        Assert.True(filtered.Succeeded, filtered.Refusal?.Message);
        Assert.Empty(filtered.Value!["rows"]!.AsArray());
    }
}
