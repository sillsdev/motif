using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>The Guide sections a Proposal affects (#1282): the join, the summary in <c>proposal show</c>, and <c>query guide --affected</c>.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class ProposalGuideSectionsTests(PristineProjectFixture pristine)
{
    private static OperationEnvelope Operation(Guid? target = null, Guid? created = null, Guid? owner = null) => new(CanonicalId.Mint(), "lexicon/set-form",
        created is { } entity ? CanonicalId.FromGuid(entity) : null, target is { } id ? CanonicalId.FromGuid(id) : null,
        owner is { } parent ? JsonDocument.Parse($"{{\"owner\":\"{CanonicalId.FromGuid(parent).Value}\"}}").RootElement : null);

    private (string Project, LcmCache Cache) Seeded(bool withBaseline = false)
    {
        var cache = pristine.NewScratch();
        SeededGdrs.Seed(cache);
        SeededGdrs.SeedLinks(cache);
        new FwDataProjectLoader().Save(cache);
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
        Assert.Equal(section.Id, edit.Section.Id);
        Assert.False(edit.Edited);
        Assert.Equal([CanonicalId.FromGuid(allomorph).Value], edit.Via);

        var createdId = Guid.NewGuid();
        var created = Assert.Single(ProposalGuideSections.Compute(index, cache, [Operation(created: createdId, owner: entry.Guid)]));
        Assert.Equal(section.Id, created.Section.Id);
        Assert.Equal([CanonicalId.FromGuid(createdId).Value], created.Via);

        var chained = Guid.NewGuid();
        var viaCreatedOwner = Assert.Single(ProposalGuideSections.Compute(index, cache,
            [Operation(created: createdId, owner: entry.Guid), Operation(created: chained, owner: createdId)]));
        Assert.Equal(section.Id, viaCreatedOwner.Section.Id);
        Assert.Equal(2, viaCreatedOwner.Via.Count);
    }

    [Fact]
    public void ASectionTheProposalEditsIsMarkedEditedAndAProposalTouchingNothingCitedIsAnEmptyListNotAnError()
    {
        var (_, cache) = Seeded();
        using var owned = cache;
        var index = GuideLinkIndex.Build(cache);
        var section = Assert.Single(index.Sections, candidate => candidate.Number == "GDR-1");

        var edited = Assert.Single(ProposalGuideSections.Compute(index, cache, [Operation(target: section.Id)]));
        Assert.True(edited.Edited);

        var none = ProposalGuideSections.Compute(index, cache, [Operation(target: cache.LangProject.LexDbOA.Guid), Operation(target: Guid.NewGuid())]);
        Assert.Empty(none);
        var summary = ProposalGuideSections.Summarize(none, "p");
        Assert.Equal(0, summary.Total);
        Assert.Empty(summary.Sections);
        Assert.Null(summary.Unavailable);
        Assert.Equal("Guide sections affected: none", summary.ToText());
    }

    [Fact]
    public void TheEmbeddedListIsCappedWithTheTotalAndTheCommandThatListsThemAll()
    {
        var sections = Enumerable.Range(0, GuideSectionsAffected.Shown + 3)
            .Select(number => new GuideSectionHit(new GuideSection(Guid.NewGuid(), "GDR-" + number, "t", null, [], []), false, ["x"])).ToArray();

        var summary = ProposalGuideSections.Summarize(sections, "P1");

        Assert.Equal(sections.Length, summary.Total);
        Assert.Equal(GuideSectionsAffected.Shown, summary.Sections.Count);
        Assert.Contains("--at P1 --affected", summary.Next, StringComparison.Ordinal);
    }

    [Fact]
    public void ProposalShowAndTheQueryListTheSameSectionsForAStagedGuideEdit()
    {
        var (project, cache) = Seeded(withBaseline: true);
        cache.Dispose();
        var staged = GdrEditCommands.Edit(new GdrEditRequest(project, SeededGdrs.LinksRecord, "replaced body"));
        Assert.True(staged.Succeeded, staged.Refusal?.Message);

        var shown = ProposalCommands.Show(new ShowProposalRequest(project, "test", staged.Value!.DraftName));
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        var embedded = Assert.Single(shown.Value!.GuideSections!.Sections);
        Assert.True(embedded.Edited);
        Assert.Equal(SeededGdrs.LinksRecord, embedded.Number);

        var query = SubjectQueryCommand.Run(new SubjectQueryRequest(project, "guide", At: shown.Value.ProposalId, Affected: true, Vs: "baseline"));
        Assert.True(query.Succeeded, query.Refusal?.Code + ": " + query.Refusal?.Message);
        var row = Assert.Single(query.Value!["rows"]!.AsArray())!;
        Assert.Equal(embedded.Id, row["id"]!.GetValue<string>());
        Assert.True(row["edited"]!.GetValue<bool>());
        Assert.NotEmpty(row["via"]!.AsArray());
    }

    [Fact]
    public void AffectedNeedsTheGuideSubjectAProposalAndTheBaselineSide()
    {
        var (project, cache) = Seeded(withBaseline: true);
        cache.Dispose();

        Assert.False(SubjectQueryCommand.Run(new SubjectQueryRequest(project, "entries", At: "p", Affected: true)).Succeeded);
        Assert.False(SubjectQueryCommand.Run(new SubjectQueryRequest(project, "guide", Affected: true)).Succeeded);
        Assert.False(SubjectQueryCommand.Run(new SubjectQueryRequest(project, "guide", At: "baseline", Affected: true)).Succeeded);
        Assert.False(SubjectQueryCommand.Run(new SubjectQueryRequest(project, "guide", At: "p", Vs: "approved:x.jsonl", Affected: true)).Succeeded);
        Assert.False(SubjectQueryCommand.Run(new SubjectQueryRequest(project, "guide", Vs: "baseline")).Succeeded);
    }
}
