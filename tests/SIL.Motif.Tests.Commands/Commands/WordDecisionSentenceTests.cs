using System.Collections.Immutable;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.LCModel.Core.Text;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Decisions;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.Scripture;
using SIL.Motif.Tests.Scripture.Fixtures;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>The sentence <c>word-decision export</c> picks from the project's Sources.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class WordDecisionSentenceTests
{
    private readonly string _project;
    private readonly string _root;
    private readonly string _form;
    private readonly string _msa;

    public WordDecisionSentenceTests(PristineProjectFixture pristine)
    {
        using var cache = pristine.NewScratch();
        _project = cache.ProjectId.Path;
        _root = Path.GetDirectoryName(_project)!;
        var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
        _form = CanonicalId.FromGuid(entry.LexemeFormOA.Guid).Value;
        _msa = CanonicalId.FromGuid(entry.MorphoSyntaxAnalysesOC.First().Guid).Value;
        SeededSourceList.AddList(cache,
            new("GONE", "Gone", "", "corpus", null, "Removed", "gone", "Field notes", "CC0", null),
            new("BOOK", "Book", "MAT", "Paratext", "English"),
            new("NOTES", "Notes", "", "corpus", null, null, "notes", "Field notes", "CC0", null));
        new FwDataProjectLoader().SavePrivate(cache);
        Corpus("gone", "tatu tatu tatu.");
        Corpus("notes", "tatu.\ntatu kitu mutu sita.\nnne.\nsaba2 kitu mutu.");
    }

    private void Corpus(string folder, string text)
    {
        var path = Path.Combine(_root, "corpora", folder);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "a.txt"), text + "\n");
    }

    private void Dispose(params string[] words)
    {
        using var database = ProjectMotifDatabase.Open(_project);
        new WordTypeDispositionRepository(database)
            .Record(words, DispositionCategory.Numeral, "a number", null, "person", false);
    }

    private (Dictionary<string, JsonElement> Rows, ExportWordDecisionsResponse Response) Export()
    {
        var path = Path.Combine(_root, "export.jsonl");
        var outcome = WordDecisionCommands.Export(new(_project, path, "store", Force: true), TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return (File.ReadAllLines(path).Select(line => JsonSerializer.Deserialize<JsonElement>(line))
            .ToDictionary(row => row.GetProperty("word").GetString()!), outcome.Value!);
    }

    private static string? Of(JsonElement row, string field) =>
        row.TryGetProperty(field, out var value) ? value.ToString() : null;

    private static (string?, string?, string?, string?) Picked(JsonElement row) =>
        (Of(row, "source"), Of(row, "sentence"), Of(row, "place"), Of(row, "picked"));

    [Fact]
    public void ARowTakesTheFirstSentenceOfOrdinaryLengthAndOneWithoutASentenceIsCounted()
    {
        Dispose("tatu", "nne", "tano");

        var (rows, response) = Export();

        Assert.Equal(("NOTES", "tatu kitu mutu sita.", "a.txt:2", "True"), Picked(rows["tatu"]));
        Assert.Equal(("NOTES", "nne.", "a.txt:3", "True"), Picked(rows["nne"]));
        Assert.Equal((null, null, null, null), Picked(rows["tano"]));
        Assert.Contains("no sentence: 1", response.Notices);
    }

    [Fact]
    public void OnlyTheChaptersOfAScriptureSourcesContextAreRead()
    {
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_project)).Succeeded);
        using var tiny = TinyProject.Create();
        Assert.True(SourceLocalCommand.SetFolder(new SourceSetFolderRequest(_project, "BOOK", tiny.Folder)).Succeeded);
        Dispose("lamp");

        var (rows, _) = Export();

        Assert.Equal(("BOOK", "The lamp MAT 1 keeps watch over verse 1.", "MAT 1:1", "True"), Picked(rows["lamp"]));
    }

    [Fact]
    public void AReadingRowTakesASentenceOnlyWhenTheStoredParseHasThatReadingAndNoOther()
    {
        var reading = new ParseAnalysis([new ParseMorph(Guid(_form), Guid(_msa), null, null)]);
        var another = new ParseAnalysis([new ParseMorph(Guid(_form), Guid(_msa), null, "x")]);
        Parsed(("sita", [reading]), ("mutu", [reading, another]));
        var signature = JsonSerializer.Serialize(new ReadingSignature(
            [new ReadingMorpheme(null, null, [], ReadingSenseStatus.Unresolved, _msa, _form, null, true, null, [])]));
        using (var database = ProjectMotifDatabase.Open(_project))
            new CorpusWordOpinionRepository(database).Record(new[] { "sita", "mutu", "kitu" }.Select(word =>
                new CorpusWordOpinion(WordTypeKey.Of(word), word, signature, CorpusWordOpinionAgents.Person, "approve",
                    null, "a-proposal", null)).ToArray(), DateTime.UtcNow);

        var (rows, response) = Export();

        Assert.Equal("tatu kitu mutu sita.", Of(rows["sita"], "sentence"));
        Assert.Null(Of(rows["mutu"], "sentence"));
        Assert.Null(Of(rows["kitu"], "sentence"));
        Assert.Contains("no sentence: 2", response.Notices);
    }

    [Fact]
    public void APickedSentenceFieldWorksSplitsDifferentlyIsWrittenWithoutIt()
    {
        Dispose("saba");
        var (rows, _) = Export();
        Assert.Equal("saba2 kitu mutu.", Of(rows["saba"], "sentence"));

        var outcome = WordDecisionCommands.Import(
            new(_project, Path.Combine(_root, "export.jsonl"), "NOTES", null), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(1, outcome.Value!.Counts.Written);
        Assert.Equal(0, outcome.Value.Counts.Refused);
        Assert.Contains(outcome.Value.Notices, notice => notice.StartsWith("Written without", StringComparison.Ordinal));
    }

    [Fact]
    public void AReadingAPersonApprovedInFieldWorksCountsAgainstPickingASentence()
    {
        var reading = new ParseAnalysis([new ParseMorph(Guid(_form), Guid(_msa), null, null)]);
        Parsed(("sita", [reading]), ("mutu", [reading]));
        var signature = JsonSerializer.Serialize(new ReadingSignature(
            [new ReadingMorpheme(null, null, [], ReadingSenseStatus.Unresolved, _msa, _form, null, true, null, [])]));
        using (var database = ProjectMotifDatabase.Open(_project))
            new CorpusWordOpinionRepository(database).Record(new[] { "sita", "mutu" }.Select(word =>
                new CorpusWordOpinion(WordTypeKey.Of(word), word, signature, CorpusWordOpinionAgents.Person, "approve",
                    null, "a-proposal", null)).ToArray(), DateTime.UtcNow);
        // "mutu" has the decided reading approved; "sita" has another one.
        Approved(("mutu", true), ("sita", false));

        var (rows, _) = Export();

        Assert.Equal("tatu kitu mutu sita.", Of(rows["mutu"], "sentence"));
        Assert.Null(Of(rows["sita"], "sentence"));
    }

    [Fact]
    public void AnExportLoadsTheSavedProjectOnceForItsApprovalsAndSentences()
    {
        var reading = new ParseAnalysis([new ParseMorph(Guid(_form), Guid(_msa), null, null)]);
        Parsed(("sita", [reading]));
        var signature = JsonSerializer.Serialize(new ReadingSignature(
            [new ReadingMorpheme(null, null, [], ReadingSenseStatus.Unresolved, _msa, _form, null, true, null, [])]));
        using (var database = ProjectMotifDatabase.Open(_project))
            new CorpusWordOpinionRepository(database).Record([new CorpusWordOpinion(WordTypeKey.Of("sita"), "sita",
                signature, CorpusWordOpinionAgents.Person, "approve", null, "a-proposal", null)], DateTime.UtcNow);
        var loads = 0;
        BaselineReadCache.LoadedForTests.Value = () => loads++;
        try
        {
            var (rows, _) = Export();
            Assert.Equal("tatu kitu mutu sita.", Of(rows["sita"], "sentence"));
        }
        finally { BaselineReadCache.LoadedForTests.Value = null; }

        Assert.Equal(1, loads);
    }

    private void Approved(params (string Word, bool Same)[] analyses)
    {
        var loader = new FwDataProjectLoader();
        using var lease = ProjectApplyLease.TryAcquire(_project)!;
        using var cache = loader.LoadCacheForWrite(_project, lease);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var repository = services.GetInstance<ICmObjectRepository>();
            foreach (var (word, same) in analyses)
            {
                var wordform = services.GetInstance<IWfiWordformFactory>().Create(
                    TsStringUtils.MakeString(word, cache.DefaultVernWs));
                var analysis = services.GetInstance<IWfiAnalysisFactory>().Create();
                wordform.AnalysesOC.Add(analysis);
                var bundle = services.GetInstance<IWfiMorphBundleFactory>().Create();
                analysis.MorphBundlesOS.Add(bundle);
                bundle.MsaRA = (IMoMorphSynAnalysis)repository.GetObject(CanonicalId.Parse(_msa).ToGuid());
                if (same) bundle.MorphRA = (IMoForm)repository.GetObject(CanonicalId.Parse(_form).ToGuid());
                cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, Opinions.approves);
            }
        });
        loader.Save(cache);
    }

    private static string Guid(string id) => CanonicalId.Parse(id).ToGuid().ToString("D");

    private void Parsed(params (string Word, ParseAnalysis[] Readings)[] words)
    {
        var selection = Selection.Create("Default", words.Select(word => word.Word).ToArray());
        SeededAssessment.Record(_project, new StoredAssessment(new SIL.Motif.Host.Parser.AssessReport(
            words.Select(word => new SIL.Motif.Host.Parser.AssessedWord(word.Word, "analysed", [])
            {
                Morphology = new ParseWordEvidence("v1", 0, word.Word, 1, false, false, false, word.Readings, []),
            }).ToArray(),
            "sha256:o", "sha256:s", "sha256:g", "model", "pipeline", 0), selection), "stored");
        using var database = ProjectMotifDatabase.Open(_project);
        new NamedSelectionRepository(database).SetDefault("Default", [], selection.Words.ToArray(),
            SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), null);
    }
}
