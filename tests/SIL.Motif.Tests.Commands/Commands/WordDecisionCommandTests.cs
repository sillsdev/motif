using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Decisions;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Tests.Scripture;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary><c>word-decision import</c> and <c>export</c> on a real project.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class WordDecisionCommandTests
{
    private const string Version = "0.1.0";
    private readonly string _project;
    private readonly string _root;
    private readonly string _form;
    private readonly string _msa;
    private int _files;

    public WordDecisionCommandTests(PristineProjectFixture pristine)
    {
        using var cache = pristine.NewScratch();
        _project = cache.ProjectId.Path;
        // Beside the project, where an agent may read.
        _root = Path.GetDirectoryName(_project)!;
        var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
        _form = CanonicalId.FromGuid(entry.LexemeFormOA.Guid).Value;
        _msa = CanonicalId.FromGuid(entry.MorphoSyntaxAnalysesOC.First().Guid).Value;
        SeededSourceList.AddList(cache, new("LST", "List", "", "word-list", null),
            new("OLD", "Old", "", "word-list", null, "Removed", null));
        new FwDataProjectLoader().SavePrivate(cache);
    }

    private string Right(string word, string by = "agent", string day = "01", string? extra = null) =>
        Row("right-reading", word, by, day, $"\"reading\":[{{\"form\":\"{_form}\",\"msa\":\"{_msa}\"}}]", extra);

    private static string Row(string kind, string word, string by = "agent", string day = "01", params string?[] extra) =>
        "{" + string.Join(",", new[]
        {
            $"\"kind\":\"{kind}\"", $"\"word\":\"{word}\"", $"\"by\":\"{by}\"", $"\"when\":\"2026-12-{day}T10:00:00Z\"",
        }.Concat(extra.Where(item => item is not null))) + "}";

    private string FileOf(params string[] rows)
    {
        var path = Path.Combine(_root, $"rows{_files++}.jsonl");
        File.WriteAllText(path, string.Join("\n", rows) + "\n");
        return path;
    }

    private ImportWordDecisionsResponse Import(string path, string? draft = null, Contract.Requests.Actor? actor = null)
    {
        var outcome = WordDecisionCommands.Import(new(_project, path, "LST", draft), actor ?? TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private void Apply(string path, string draft)
    {
        Assert.True(ProposalCommands.New(new NewDraftRequest(_project, Version, draft, "Decisions"), TestActors.Person)
            .Succeeded);
        var staged = Import(path, draft);
        Assert.Equal(draft, staged.Draft);
        var rationale = DraftRationale.Write(_project, Version, draft, "The decisions of the file.");
        Assert.True(rationale.Succeeded, rationale.Refusal?.Message);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(_project, Version, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dried = InCommandJobs.DryRun(
            new EnqueueDryRunRequest(_project, Version, finalized.Value!.ProposalId),
            new InCommandRun(Path.Combine(_root, "managed"), null), CancellationToken.None);
        Assert.True(dried.Succeeded, dried.Refusal?.Message);
        var applied = ProposalCommands.Apply(new ApplyRequest(_project, Version, finalized.Value!.ProposalId,
            TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
    }

    [Fact]
    public void TheSameFileASecondTimeWritesNothing()
    {
        var file = FileOf(
            Right("sita", "person", "03"),
            Right("sita", "agent", "02"),
            Right("mutu", "agent", "01"),
            Row("withdrawn", "mutu", "person", "04", $"\"reading\":[{{\"form\":\"{_form}\",\"msa\":\"{_msa}\"}}]"),
            Row("misspelled", "kitu", "person", "01", "\"intended\":\"kiti\""),
            Row("numeral", "tatu"),
            Row("name", "Juma"));
        Apply(file, "decisions");

        var again = Import(file);

        Assert.Equal(0, again.Operations);
        Assert.Equal(0, again.Counts.Written);
        Assert.Equal(0, again.Counts.Held);
        Assert.Equal(1, again.Counts.NotADecision);
    }

    [Fact]
    public void ASentenceAddedLaterIsNotASecondDecisionAndAMovedParagraphStaysWhereItIs()
    {
        Apply(FileOf(Right("sita"), Row("numeral", "tatu")), "first");

        var again = Import(FileOf(Right("sita", extra: "\"sentence\":\"mutu sita.\""), Row("numeral", "tatu")));

        Assert.Equal(0, again.Operations);
        Assert.Equal(2, again.Counts.AlreadyThere);
        Assert.Equal("its sentence, place or reason differs from what was written", Assert.Single(again.Rows).Why);
    }

    [Fact]
    public void AParagraphAPersonRemovedIsNotWrittenAgain()
    {
        var file = FileOf(Row("numeral", "tatu"), Row("non-word", "zzz"));
        Apply(file, "first");
        var loader = new FwDataProjectLoader();
        using (var lease = ProjectApplyLease.TryAcquire(_project)!)
        using (var cache = loader.LoadCacheForWrite(_project, lease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var text = (IText)cache.ServiceLocator.GetInstance<ICmObjectRepository>()
                    .GetObject(MotifTextComposer.TextIdentity("LST", 1).ToGuid());
                text.ContentsOA.ParagraphsOS.RemoveAt(0);
            });
            loader.Save(cache);
        }

        var again = Import(file);

        Assert.Equal(1, again.Counts.Gone);
        Assert.Equal(1, again.Counts.AlreadyThere);
        Assert.Equal(0, again.Operations);
    }

    [Fact]
    public void RowsThatCannotBeTakenAreListedAndTheOthersGoOn()
    {
        var file = FileOf(
            Row("numeral", "tatu"),
            Row("numeral", "nne", extra: "\"source\":\"TEST\""),
            Row("numeral", "tano", extra: "\"source\":\"OLD\""),
            Row("guess", "sita"),
            Row("right-reading", "saba"),
            Row("numeral", "nane", "person"),
            "{not json");

        var response = Import(file, actor: TestActors.Agent);

        Assert.Equal(1, response.Counts.Written);
        Assert.Equal(1, response.Counts.Held);
        Assert.Equal(5, response.Counts.Refused);
        Assert.Contains("must not be registered as a Source", response.Rows.Single(row => row.Line == 2).Why,
            StringComparison.Ordinal);
        Assert.Contains("must not be registered as a Source", response.Rows.Single(row => row.Line == 3).Why,
            StringComparison.Ordinal);
        Assert.Null(response.Draft);
    }

    [Fact]
    public void AStrictImportWithARefusedRowStagesNothing()
    {
        Assert.True(ProposalCommands.New(new NewDraftRequest(_project, Version, "strict", "Decisions"), TestActors.Person)
            .Succeeded);

        var outcome = WordDecisionCommands.Import(
            new(_project, FileOf(Row("numeral", "tatu"), Row("guess", "sita")), "LST", "strict", Strict: true),
            TestActors.Person);

        Assert.Equal(RefusalCodes.WordDecisionRowsRefused, outcome.Refusal?.Code);
    }

    [Fact]
    public void AnExportNamesNoRecorderAndOnlyThePersonMarkerIsAPersons()
    {
        using (var database = ProjectMotifDatabase.Open(_project))
        {
            var dispositions = new WordTypeDispositionRepository(database);
            dispositions.Record(["tatu"], DispositionCategory.Numeral, "a number", null, "person", false);
            dispositions.Record(["nne"], DispositionCategory.Numeral, "a number", null, "zebedee", false);
            dispositions.Record(["kitu"], DispositionCategory.Misspelling, "typo", "kiti", "swh-lane", false);
            dispositions.Record(["Juma"], DispositionCategory.Name, "a man", null, "Motif assistant", false);
            dispositions.Record(["tano"], DispositionCategory.Numeral, "a number", null, "zebedee", false);
            dispositions.Clear(["tano"], "zebedee", null);
        }
        var path = Path.Combine(_root, "export.jsonl");

        var outcome = WordDecisionCommands.Export(new(_project, path, "store"), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var response = outcome.Value!;
        Assert.Equal((1, 3, 1), (response.Person, response.Agent, response.NotDecisions));
        Assert.Contains(response.Notices, notice => notice.StartsWith("2 rows were recorded under a name", StringComparison.Ordinal));
        Assert.Contains(response.Notices, notice => notice.StartsWith("1 ended rows", StringComparison.Ordinal));
        var text = File.ReadAllText(path);
        Assert.DoesNotContain("zebedee", text + string.Join(' ', response.Notices), StringComparison.Ordinal);
        Assert.DoesNotContain("swh-lane", text + string.Join(' ', response.Notices), StringComparison.Ordinal);

        Apply(path, "exported");
        var again = Import(path);
        Assert.Equal(0, again.Operations);
        Assert.Equal(3, again.Counts.AlreadyThere);
    }
}
