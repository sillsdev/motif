using System.Diagnostics;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Platform;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary><c>check</c> against the parser: its copy in memory answers as a saved copy does, and nothing outlives it.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class CheckRealParserTests : IDisposable
{
    private const string Version = "0.1.0";
    private readonly string _root = MachineScope.Scratch("SIL.Motif.CheckTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [RealParserFact]
    public void ADeletingDraftReadsTheSameFromMemoryAsFromASavedCopy() => AssertSameAsSaved(Sample("synthetic-bantu"),
        cache => DeleteLexicalEntryComposer.Build(cache, new DeleteLexicalEntryIntent(EntryInUse(cache))),
        changes: true);

    [RealParserFact]
    public void ARuleAddingDraftReadsTheSameFromMemoryAsFromASavedCopy() => AssertSameAsSaved(Sample("synthetic-turkic"),
        cache =>
        {
            var phonemes = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC.ToArray();
            return AuthorPhonologicalRuleComposer.Build(cache, new AuthorPhonologicalRuleIntent("Added rule",
                PhonologicalRuleDirection.Simultaneous,
                [new(Phoneme: CanonicalId.FromGuid(phonemes[0].Guid))],
                [new(Phoneme: CanonicalId.FromGuid(phonemes[1].Guid))], [], []));
        },
        changes: true);

    [RealParserFact]
    public void AMergingDraftReadsTheSameFromMemoryAsFromASavedCopy()
    {
        using var conformance = new ConformanceProject();
        AssertSameAsSaved((conformance.FwDataPath,
                [conformance.OneAnalysisShort, conformance.OneAnalysisLong, conformance.NineHundredTwentyFour]),
            cache =>
            {
                var entries = cache.LangProject.LexDbOA.Entries
                    .Where(entry => entry.LexemeFormOA?.MorphTypeRA?.IsAffixType == true)
                    .OrderBy(entry => entry.Guid).Take(2).ToArray();
                return MergeLexicalEntriesComposer.Build(cache, new MergeLexicalEntriesIntent(
                    CanonicalId.FromGuid(entries[0].Guid), CanonicalId.FromGuid(entries[1].Guid)));
            },
            changes: false);
    }

    [RealParserFact]
    public void CheckSaysWhichReadingsADraftLosesAndLeavesNothingBehind()
    {
        var (path, words) = Sample("synthetic-bantu");
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root).Succeeded);
        DraftDeletingAnEntry(path, "check-delete");
        var project = CheckCommandTests.Snapshot(Path.GetDirectoryName(path)!);
        var memory = Path.Combine(_root, "memory");
        using var ram = RamScratch.Use(memory);

        var outcome = CheckCommand.Run(new CheckRequest(path, "check-delete", words, [words[0]]));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var check = outcome.Value!;
        Assert.Equal("baseline", check.ComparedWith);
        Assert.NotEmpty(check.StoppedParsing.Rows);
        Assert.All(check.StoppedParsing.Rows, row => Assert.NotEmpty(row.Readings));
        Assert.Equal(1, check.Never.Judged);
        Assert.Equal(project, CheckCommandTests.Snapshot(Path.GetDirectoryName(path)!));
        Assert.Empty(CheckCommandTests.Left(memory));
    }

    [RealParserFact]
    public void WithoutABaselineTheSavedProjectIsReadAndWhatCannotBeSegmentedIsUnknown()
    {
        var (path, words) = Sample("synthetic-bantu");
        Assert.True(ProposalCommands.New(new(path, Version, "nothing", "Nothing"), TestActors.Person).Succeeded);
        var silent = words[0] + words[0];

        var outcome = CheckCommand.Run(new CheckRequest(path, "nothing", [words[0], silent, "999"], ["999"]));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var check = outcome.Value!;
        Assert.Equal("saved-project", check.ComparedWith);
        Assert.Equal("not-segmentable", Assert.Single(check.Unknown.Rows, row => row.Word == "999").Why);
        Assert.Equal(silent, Assert.Single(check.NoReading.Rows));
        Assert.Equal(0, check.Never.Judged);
        Assert.Single(check.Never.Unknown);
        Assert.Equal(0, check.Lost.Total);
    }

    [RealParserFact]
    public void ARuleTheParserCannotLoadLeavesEveryWordAndNeverFormUnknown()
    {
        var (path, words) = Sample("synthetic-bantu");
        CanonicalId form;
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(path))
            form = CanonicalId.FromGuid(cache.LangProject.LexDbOA.Entries
                .Select(entry => entry.LexemeFormOA)
                .Where(lexeme => lexeme?.MorphTypeRA?.Guid == MoMorphTypeTags.kguidMorphPrefix)
                .OrderBy(lexeme => lexeme.Guid).First().Guid);
        Assert.True(ProposalCommands.New(new(path, Version, "simulfix", "Changes an affix"), TestActors.Person).Succeeded);
        var composed = ProposalCommands.ComposeIntent(new(path, Version, "simulfix", "compose-edit-morph-type",
            JsonSerializer.Serialize(new
            {
                target = form.Value,
                morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphSimulfix).Value,
            })), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);

        var outcome = CheckCommand.Run(new CheckRequest(path, "simulfix", words, [words[0] + words[0]]));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var check = outcome.Value!;
        Assert.Contains(check.ParserWarnings,
            warning => warning.Contains("cannot be loaded as an affix rule", StringComparison.Ordinal));
        Assert.Equal(words.Count, check.Unknown.Total);
        Assert.All(check.Unknown.Rows, row => Assert.Equal("rule-not-loaded", row.Why));
        Assert.Equal(0, check.Lost.Total);
        // A form that found nothing is not rejected: the skipped rule might have parsed it.
        Assert.Equal(0, check.Never.Judged);
        Assert.Equal("rule-not-loaded", Assert.Single(check.Never.Unknown).Why);
        // The searches still finished, so their work is compared.
        Assert.True(check.ParserWork.Words > 0);
        Assert.True(check.ParserWork.Before > 0 && check.ParserWork.After > 0);
    }

    [RealParserFact]
    public void BeforeReadingsComeFromAnAssessmentOfTheSameBaseline()
    {
        using var project = new ConformanceProject();
        string[] words = [project.OneAnalysisShort, project.OneAnalysisLong];
        var assessed = AssessCommand.Assess(new AssessRequest(project.FwDataPath,
            new SelectionRequest(false, [], words, false, null)), project.ManagedRoot);
        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
        Assert.True(ProposalCommands.New(new(project.FwDataPath, Version, "nothing", "Nothing"), TestActors.Person)
            .Succeeded);

        var outcome = CheckCommand.Run(new CheckRequest(project.FwDataPath, "nothing", words));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal("baseline", outcome.Value!.ComparedWith);
        Assert.Equal(words.Length, outcome.Value.BeforeFromStore);
        Assert.Equal(0, outcome.Value.Lost.Total);
        Assert.Equal(0, outcome.Value.Gained.Total);
    }

    // Up to 60 synthetic words, morphs only: this would notice a parser that reads the setting, not prove none does.
    [RealParserFact]
    public void TheActiveParserSettingChangesNoReading()
    {
        var (path, words) = Sample("synthetic-bantu");
        var readings = new[] { "XAmple", "HC", null }.Select(named =>
        {
            using (var lease = ProjectApplyLease.TryAcquire(path)!)
            {
                var loader = new FwDataProjectLoader();
                using var cache = loader.LoadCacheForWrite(path, lease);
                var morphology = cache.LangProject.MorphologicalDataOA;
                var xml = System.Xml.Linq.XElement.Parse("<ParserParameters />");
                if (named is not null) xml.Add(new System.Xml.Linq.XElement("ActiveParser", named));
                SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor,
                    () => morphology.ParserParameters = xml.ToString());
                loader.Save(cache);
            }
            return Readings(path, words);
        }).ToArray();

        Assert.Contains(readings[0].Values, value => value.Length > 0);
        Assert.Equal(readings[0], readings[1]);
        Assert.Equal(readings[0], readings[2]);
    }

    private void AssertSameAsSaved((string Path, IReadOnlyList<string> Words) sample,
        Func<LcmCache, IReadOnlyList<OperationEnvelope>> compose, bool changes)
    {
        var (path, words) = sample;
        Proposal proposal;
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(path))
            proposal = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null,
                compose(cache));
        var saved = SavedCopy(path, proposal);
        var before = Readings(path, words);
        var fromDisk = Readings(saved, words);
        var memory = Path.Combine(_root, "memory");
        using var ram = RamScratch.Use(memory);

        Dictionary<string, string> fromMemory;
        using (var proposed = ProposedProject.Open(path, CancellationToken.None))
        {
            proposed.Apply(proposal, [], CancellationToken.None);
            if (HostPlatform.IsLinux) Assert.StartsWith(memory, proposed.FwDataPath, StringComparison.Ordinal);
            fromMemory = Readings(proposed.FwDataPath, words);
        }

        Assert.Equal(fromDisk, fromMemory);
        Assert.Contains(fromDisk.Values, readings => readings.Length > 0);
        if (changes) Assert.NotEqual(before, fromMemory);
        Assert.Empty(CheckCommandTests.Left(memory));
    }

    // The control: a copy on disk, saved, closed and only then parsed.
    private string SavedCopy(string path, Proposal proposal)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "saved", Path.GetFileNameWithoutExtension(path)));
        var factory = new ScratchCacheFactory();
        var cache = factory.CreateFromFileCopy(path, folder.Parent!.FullName);
        var saved = cache.ProjectId.Path;
        using var scratch = DryRunScratch.Adopt(cache, "the saved control");
        ProposalDryRunner.Run(scratch, proposal);
        new FwDataProjectLoader().SavePrivate(scratch.PeekCache());
        return saved;
    }

    // Each word's readings as their object ids, so two grammars compare exactly.
    private Dictionary<string, string> Readings(string fwdata, IReadOnlyList<string> words)
    {
        var folder = Path.Combine(_root, "parse-" + Guid.NewGuid().ToString("N"));
        using var invoker = new PanGlossInvoker(PanGlossExecutable.TryLocate()!);
        var outcome = invoker.RunAsync(new PanGlossRequest.Batch(fwdata, words, TimeSpan.FromMinutes(1))
        {
            CollectAnalyses = true,
            WorkDirectory = folder,
        }, "check-test", CancellationToken.None).GetAwaiter().GetResult();
        Assert.IsType<PanGlossOutcome.Completed>(outcome);
        return ParseMorphEvidence.ReadFile(Path.Combine(folder, "analyses.jsonl"), words)
            .ToDictionary(row => row.Word, row => string.Join(";", row.Analyses
                .Select(analysis => JsonSerializer.Serialize(analysis.Morphs)).Order(StringComparer.Ordinal)));
    }

    private static (string Path, IReadOnlyList<string> Words) Sample(string id)
    {
        var repository = Path.GetFullPath(Path.Combine(BuildOutput.ProductDirectory, "..", ".."));
        var output = Path.Combine(TestTempDirectory.RunRoot, "CheckSamples", Guid.NewGuid().ToString("N"));
        var start = new ProcessStartInfo(Path.Combine(BuildOutput.ProductDirectory,
            HostPlatform.IsWindows ? "SIL.Motif.SampleProjects.exe" : "SIL.Motif.SampleProjects"));
        start.ArgumentList.Add("build");
        start.ArgumentList.Add(Path.Combine(SyntheticSampleInputs.SampleDirectory(repository, id), "sample.json"));
        start.ArgumentList.Add(output);
        var result = ToolProcess.Run(start);
        Assert.True(result.ExitCode == 0, result.Error);
        using var build = JsonDocument.Parse(result.Output);
        var path = build.RootElement.GetProperty("projectPath").GetString()!;
        using var cache = new FwDataProjectLoader().LoadScratchCopy(path);
        var words = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
            .Select(wordform => wordform.Form.VernacularDefaultWritingSystem.Text)
            .Where(word => !string.IsNullOrWhiteSpace(word) && !word.Contains(' '))
            .Order(StringComparer.Ordinal).Take(60).ToArray();
        Assert.NotEmpty(words);
        return (path, words);
    }

    // The stem written inside the most wordforms, so deleting it loses readings.
    private static CanonicalId EntryInUse(LcmCache cache)
    {
        var words = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
            .Select(wordform => wordform.Form.VernacularDefaultWritingSystem.Text ?? "").ToArray();
        return CanonicalId.FromGuid(cache.LangProject.LexDbOA.Entries
            .Where(entry => entry.LexemeFormOA?.MorphTypeRA?.IsStemType == true)
            .OrderByDescending(entry => words.Count(word => word.Contains(
                entry.LexemeFormOA.Form.VernacularDefaultWritingSystem.Text ?? "?", StringComparison.Ordinal)))
            .ThenBy(entry => entry.Guid).First().Guid);
    }

    private static void DraftDeletingAnEntry(string path, string draft)
    {
        CanonicalId entry;
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(path)) entry = EntryInUse(cache);
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Deletes a stem"), TestActors.Person).Succeeded);
        var composed = ProposalCommands.ComposeIntent(new(path, Version, draft, "compose-delete-lexical-entry",
            JsonSerializer.Serialize(new { entry = entry.Value })), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
    }

}
