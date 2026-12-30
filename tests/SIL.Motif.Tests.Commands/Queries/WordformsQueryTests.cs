using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Query;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Texts;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Issue 675: the wordforms source reads each wordform's current SpellingStatus from the Baseline, with Motif's evidence beside it.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class WordformsQueryTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = MachineScope.Scratch("SIL.Motif.WordformsQueryTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static string Item(QueryItem item, string column) => string.Join(",", item.Values[column]);

    private string InstallBaseline(TrialsTests.ProjectFixture fixture)
    {
        var record = new BaselineRepository(fixture.Database).GetCurrent(ProjectWorkspaceKey.Compute(fixture.Project))!;
        var source = GroupCorpusFixture.Create(pristine);
        Directory.CreateDirectory(Path.GetDirectoryName(record.FwDataPath)!);
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(source)!, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(Path.GetDirectoryName(record.FwDataPath)!, Path.GetRelativePath(Path.GetDirectoryName(source)!, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
        var copied = Path.Combine(Path.GetDirectoryName(record.FwDataPath)!, Path.GetFileName(source));
        if (copied != record.FwDataPath) File.Move(copied, record.FwDataPath, true);
        return record.FwDataPath;
    }

    // Marks baha and lisan incorrect and Lisan correct in the project itself, as FLEx would; returns baha's id.
    private static Guid MarkSpellings(string path)
    {
        var loader = new FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(path)!;
        using var cache = loader.LoadCacheForWrite(path, cacheLease);
        Guid baha = default;
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var word in cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances())
            {
                var form = word.Form.get_String(cache.DefaultVernWs).Text;
                if (form == "baha") { word.SpellingStatus = 2; baha = word.Guid; }
                if (form == "lisan") word.SpellingStatus = 2;
                if (form == "Lisan") word.SpellingStatus = 1;
            }
        });
        loader.Save(cache);
        return baha;
    }

    private static void StageAppliedMark(TrialsTests.ProjectFixture fixture, Guid wordform, string detail, string? savedUtc = null,
        string kind = WfiWordformSpellingStatusOperationKinds.SetSpellingStatus)
    {
        var proposalId = CanonicalId.Mint();
        var json = $$$"""
            {"contractVersions":{"analysis":"1.0"},"proposalId":"{{{proposalId.Value}}}","requires":[],
             "operations":[{"operationId":"{{{CanonicalId.Mint().Value}}}","kind":"{{{kind}}}",
             "target":"{{{CanonicalId.FromGuid(wordform).Value}}}","after":{{{(kind == WfiWordformSpellingStatusOperationKinds.SetSpellingStatus ? "{\"value\":2}" : "{}")}}},
             "provenance":[{"type":"decisionEvidence","tier":"misspelled","sources":[],"detail":{{{detail}}}}]}]}
            """;
        var proposal = ProposalJsonParser.Parse(json);
        var repository = new ProposalRepository(fixture.Database);
        repository.SaveRevision(new ProposalRevisionRecord(proposalId, IntentDigest.Compute(proposal), json, "proposed", null, null, savedUtc), TestActors.Person.Identity);
        repository.SetStatus(proposalId, "applied", null);
    }

    private FormsQueryResponse Run(TrialsTests.ProjectFixture fixture, params QueryCondition[] where)
    {
        var outcome = FormsQueryCommand.Run(new FormsQueryRequest(fixture.Project.FullFwDataPath, "test",
            new QueryRecord(QuerySources.Wordforms, where, [], Examples: 50)), TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    [Fact]
    public void WordformsCarryCurrentSpellingStatusFromTheProjectWithEvidenceAndOccurrenceCounts()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var path = InstallBaseline(fixture);
        var baha = MarkSpellings(path);
        StageAppliedMark(fixture, baha, "{\"intendedForm\":\"bahaan\",\"intendedFormWritingSystem\":\"en\",\"note\":\"typo of bahaan\"}");

        var incorrect = Run(fixture, new QueryCondition("spelling-status", "is", "incorrect")).Result.Items!;

        Assert.Equal(["baha", "lisan"], incorrect.Select(item => Item(item, "form")).Order(StringComparer.Ordinal));
        var marked = incorrect.Single(item => Item(item, "form") == "baha");
        Assert.Equal("bahaan", Item(marked, "intended-form"));
        Assert.Equal("typo of bahaan", Item(marked, "note"));
        Assert.Equal("1", Item(marked, "tokens"));
        var unnoted = incorrect.Single(item => Item(item, "form") == "lisan");
        Assert.Equal(("", ""), (Item(unnoted, "intended-form"), Item(unnoted, "note")));

        var all = Run(fixture).Result.Items!.ToDictionary(item => Item(item, "form"));
        Assert.Equal("correct", Item(all["Lisan"], "spelling-status"));
        Assert.Equal("undecided", Item(all["kaonan"], "spelling-status"));
        Assert.Equal("3", Item(all["kaonan"], "tokens"));
    }

    [Fact]
    public void APlaceInAMotifTextIsNotAToken()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var path = InstallBaseline(fixture);
        var loader = new FwDataProjectLoader();
        using (var cacheLease = ProjectApplyLease.TryAcquire(path)!)
        using (var cache = loader.LoadCacheForWrite(path, cacheLease))
        {
            var added = MotifTextsNotEvidenceTests.AddText(cache, "kaonan");
            MotifTextsNotEvidenceTests.Do(cache, () => added.GenresRC.Add(
                MotifTextsNotEvidenceTests.Genre(cache, CountedTexts.MotifGenreId, "Motif")));
            loader.Save(cache);
        }

        var word = Run(fixture, new QueryCondition("form", "is", "kaonan")).Result.Items!.Single();

        Assert.Equal("3", Item(word, "tokens"));
    }

    [Fact]
    public void AClearedMarkDropsItsStandardFormAndNoteWhenFlexMarksTheWordIncorrectAgain()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var path = InstallBaseline(fixture);
        var baha = MarkSpellings(path);
        // The saved time orders the marks, not the Proposal id.
        StageAppliedMark(fixture, baha, "{\"intendedForm\":\"bahaan\",\"intendedFormWritingSystem\":\"en\",\"note\":\"typo\"}", "2026-01-01T00:00:01.0000000+00:00");
        StageAppliedMark(fixture, baha, "{\"intendedForm\":\"bahaan\",\"intendedFormWritingSystem\":\"en\"}", "2026-01-01T00:00:02.0000000+00:00", WfiWordformSpellingStatusOperationKinds.ClearSpellingStatus);

        var cleared = Run(fixture, new QueryCondition("form", "is", "baha")).Result.Items!.Single();
        Assert.Equal(("incorrect", "", ""), (Item(cleared, "spelling-status"), Item(cleared, "intended-form"), Item(cleared, "note")));

        StageAppliedMark(fixture, baha, "{\"intendedForm\":\"baha-b\",\"intendedFormWritingSystem\":\"en\",\"note\":\"second\"}", "2026-01-01T00:00:03.0000000+00:00");
        var again = Run(fixture, new QueryCondition("form", "is", "baha")).Result.Items!.Single();
        Assert.Equal(("baha-b", "second"), (Item(again, "intended-form"), Item(again, "note")));
    }

    [Fact]
    public void AnUngroupedRunListsEveryMatchWhateverExamplesIsAndLimitCapsTheList()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        InstallBaseline(fixture);
        var request = (QueryRecord query) => FormsQueryCommand.Run(new FormsQueryRequest(fixture.Project.FullFwDataPath, "test", query), TestActors.Person);

        var byDefault = request(new QueryRecord(QuerySources.Wordforms, [], [])).Value!.Result.Items!;
        var one = request(new QueryRecord(QuerySources.Wordforms, [], [], Examples: 1)).Value!.Result.Items!;
        var limited = request(new QueryRecord(QuerySources.Wordforms, [], [], Limit: 2)).Value!.Result.Items!;

        Assert.True(byDefault.Count > 2, "Examples: 1 and Limit: 2 must both have something to cut");
        Assert.Equal(byDefault.Count, one.Count);
        Assert.Equal(2, limited.Count);
    }

    [Fact]
    public void ARunLineOverWordformsParsesAndAnUnknownSpellingStatusColumnIsRefused()
    {
        Assert.True(QueryRunLine.TryParse("motif query wordforms --at baseline --where spelling-status=incorrect", out var record, out var refusal),
            refusal?.Message);
        Assert.Equal(QuerySources.Wordforms, record!.From);
        using var fixture = new TrialsTests.ProjectFixture(_root);
        InstallBaseline(fixture);
        var bad = FormsQueryCommand.Run(new FormsQueryRequest(fixture.Project.FullFwDataPath, "test",
            new QueryRecord(QuerySources.Wordforms, [new("shape", "is", "x")], [])), TestActors.Person);
        Assert.False(bad.Succeeded);
    }
}
