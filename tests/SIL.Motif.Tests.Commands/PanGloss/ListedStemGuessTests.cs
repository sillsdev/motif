using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Worker.Jobs;
using Xunit;

namespace SIL.Motif.Tests.Commands.PanGloss;

/// <summary>The project setting <c>[parser] refuse-listed-stem-guesses</c>.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class ListedStemGuessTests : IDisposable
{
    private readonly string _folder = MachineScope.UniqueScratch("motif-listed-stem-");
    private readonly string _project;
    private readonly string _parser;

    public ListedStemGuessTests()
    {
        Directory.CreateDirectory(_folder);
        _project = Path.Combine(_folder, "Koro.fwdata");
        _parser = Path.Combine(_folder, "parser");
        File.WriteAllText(_project, "<languageproject />");
        File.WriteAllText(_parser, "fake parser");
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static void TurnOn(string project) => File.WriteAllText(
        Path.ChangeExtension(project, ".motif.toml"), "[parser]\nrefuse-listed-stem-guesses = true\n");

    [Fact]
    public void OffIsTheDefaultAndRendersNothingNew()
    {
        Assert.False(ListedStemGuesses.RefusedFor(_project));
        Assert.False(ProjectConfiguration.Defaults().RefuseListedStemGuesses);
        Assert.DoesNotContain("listed", ProjectConfigurationFile.Render(ProjectConfiguration.Defaults()));
        TurnOn(_project);
        Assert.True(ListedStemGuesses.RefusedFor(_project));
        var read = new ProjectConfigurationReader().Read(new ProjectLocator(_project, "motif"));
        Assert.Contains("refuse-listed-stem-guesses = true", ProjectConfigurationFile.Render(read));
    }

    [Fact]
    public void AProjectWithoutRootGuessingTakesNoOption()
    {
        File.WriteAllText(_project, "<languageproject><ParserParameters><Uni>&lt;ParserParameters&gt;&lt;HC&gt;" +
            "&lt;GuessRoots&gt;false&lt;/GuessRoots&gt;&lt;/HC&gt;&lt;/ParserParameters&gt;</Uni></ParserParameters></languageproject>");
        TurnOn(_project);
        Assert.False(ListedStemGuesses.GuessesRoots(_project));
        Assert.False(ListedStemGuesses.RefusedFor(_project));
    }

    [Fact]
    public void AHeldSettingIsReadOnce()
    {
        using (ListedStemGuesses.Hold(_project))
        {
            TurnOn(_project);
            Assert.False(ListedStemGuesses.RefusedFor(_project));
        }
        Assert.True(ListedStemGuesses.RefusedFor(_project));
    }

    // The literals were computed from the commit before the setting existed, for a parser file holding "fake parser".
    [Fact]
    public void OffLeavesEveryKeyAsItWas()
    {
        using var invoker = new PanGlossInvoker(_parser).ForProject(_project);
        Assert.Equal(ParserFileDigest, invoker.ExecutableSha256);
        Assert.Equal(ParserFileDigest, ListedStemGuesses.ParserKeyFor(_project, _parser));
        Assert.Equal(ResumeKeyBefore, ParseResumeStore.Key("sha256:source", invoker.ExecutableSha256!, Request()));
        Assert.Equal(IndexIdentityBefore, Index(refused: false).Identity);
    }

    [Fact]
    public void OnAndOffNeverShareASavedAnswer()
    {
        TurnOn(_project);
        using var invoker = new PanGlossInvoker(_parser).ForProject(_project);
        var on = invoker.ExecutableSha256!;
        var off = BatchInvocationEvidence.DigestFile(_parser);

        Assert.NotEqual(off, on);
        Assert.True(ListedStemGuesses.OnlySettingDiffers(off, on));
        Assert.True(ListedStemGuesses.NamesFile(on, _parser));
        Assert.NotEqual(ParseResumeStore.Key("sha256:source", off, Request()), ParseResumeStore.Key("sha256:source", on, Request()));
        Assert.NotEqual(Index(refused: false).Identity, Index(refused: true).Identity);
    }

    [Fact]
    public void AStoredParseMadeWithTheOtherSettingNamesTheSetting()
    {
        var off = BatchInvocationEvidence.DigestFile(_parser);
        var on = ListedStemGuesses.ParserKey(off, true);
        foreach (var (stored, current) in new[] { (off, on), (on, off) })
        {
            var facts = new ReuseInvocationFacts(stored, "1", GrammarExportFormats.FwData, null, ParserWorkLimit.Default, 1000, false, null);
            var refusal = StoredParseRules.HeaderRefusal(facts, current, "1", GrammarExportFormats.FwData, [], new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default), null);
            Assert.Contains(ListedStemGuesses.SettingName, refusal);
        }
    }

    // Every place that starts a word parse has to say which project's setting it follows.
    [Fact]
    public void NoSourceFileStartsAParseWithoutTheSetting()
    {
        var sources = Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Replace('\\', '/').Split('/').Any(part => part is "bin" or "obj"))
            .ToDictionary(path => Path.GetFileName(path), File.ReadAllText);

        // These parse no word: a grammar check, a digest, why-not (which says so), generate and a version read.
        var plain = new[] { "GrammarCheckQuery.cs", "PanGlossGrammarDigest.cs", "WhyNotQuery.cs",
            "GenerateBatchQuery.cs", "TrialStoredParses.cs" };
        // The runner's one invoker is bound to each project when that project's jobs are built.
        var boundPerProject = new[] { "Program.cs", "InCommandJobs.cs", "MarkedScreenSource.cs" };
        var unbound = sources
            .Where(source => !plain.Contains(source.Key) && !boundPerProject.Contains(source.Key))
            .Where(source => Regex.Matches(source.Value, @"new PanGlossInvoker\([^()]*\)(?!\s*\.(ForProject|WithListedStemRefusal)\()")
                .Count > 0)
            .Select(source => source.Key).ToArray();
        Assert.Empty(unbound);
        Assert.Contains("shared.ForProject(project.FullFwDataPath)", sources["ProjectJobHandlers.cs"]);

        // The parse index and the resident parser build their own command lines.
        Assert.All(sources.Values.SelectMany(text => Regex.Matches(text, @"new PanGlossIndexBuilder\(.*")),
            match => Assert.Contains("refused", match.Value + "refused", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(sources.Values.SelectMany(text => Regex.Matches(text, @"BatchBuilder\(parserPath, [\w.]+(\([^()]*\))?\)[,);]")));
        var serving = sources.Where(source => source.Value.Contains("[\"serve\"", StringComparison.Ordinal)).ToArray();
        Assert.Equal(["WarmPanGlossPool.cs"], serving.Select(source => source.Key));
        Assert.Contains("AddListedStemRefusal(serveArguments", serving[0].Value);
        Assert.Equal(["PanGlossInvoker.cs"],
            sources.Where(source => source.Value.Contains(".AddArguments(", StringComparison.Ordinal)).Select(source => source.Key));
        Assert.Contains("AddListedStemRefusal(startInfo.ArgumentList", sources["PanGlossInvoker.cs"]);
    }

    [RealParserFact]
    public async Task TheRealParserRefusesAListedStemAndStillGuessesAnUnknownName()
    {
        using var project = new ConformanceProject();
        MakeItGuess(project.FwDataPath);
        var words = new[] { "k", "xk", "kk", "xkk" };

        var off = await Parse(project.FwDataPath, words);
        TurnOn(project.FwDataPath);
        var on = await Parse(project.FwDataPath, words);
        // A copy that does not guess, under a project whose setting is on: the option must be left out.
        var notGuessing = Path.Combine(Path.GetDirectoryName(project.FwDataPath)!, "not-guessing.fwdata");
        File.WriteAllText(notGuessing, File.ReadAllText(project.FwDataPath)
            .Replace("&lt;GuessRoots&gt;true", "&lt;GuessRoots&gt;false"));
        var older = await Parse(project.FwDataPath, words, notGuessing);

        Assert.True(on["xk"].Readings < off["xk"].Readings, $"{on["xk"].Readings} of {off["xk"].Readings}");
        Assert.Contains("refusedListedStemGuesses", on["xk"].Row);
        Assert.Equal(off["kk"].Readings, on["kk"].Readings);
        Assert.True(on["kk"].Readings > 0);
        Assert.Equal(off["k"].Readings, on["k"].Readings);
        Assert.Equal(0, older["kk"].Readings);
        Assert.DoesNotContain(off.Values, word => word.Row.Contains("refusedListedStemGuesses", StringComparison.Ordinal));
    }

    private static async Task<Dictionary<string, (int Readings, string Row)>> Parse(string project, string[] words,
        string? grammar = null)
    {
        var folder = MachineScope.UniqueScratch("motif-listed-stem-batch-");
        Directory.CreateDirectory(folder);
        try
        {
            using var invoker = new PanGlossInvoker(PanGlossExecutable.TryLocate()).ForProject(project);
            var outcome = await invoker.RunAsync(new PanGlossRequest.Batch(grammar ?? project, words, TimeSpan.FromSeconds(30),
                ParserWorkLimit.Default) { CollectAnalyses = true, ScreenFirst = true, WorkDirectory = folder },
                "test:listed-stem", CancellationToken.None);
            Assert.True(outcome is PanGlossOutcome.Completed, outcome.ToString());
            return File.ReadAllLines(Path.Combine(folder, "analyses.jsonl")).Select(line =>
            {
                using var row = JsonDocument.Parse(line);
                return (Word: row.RootElement.GetProperty("word").GetString()!,
                    Value: (row.RootElement.GetProperty("analyses").GetArrayLength(), line));
            }).ToDictionary(item => item.Word, item => item.Value);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    // A root pattern of any number of the project's sounds, which is what lets HermitCrab guess a root.
    private static void MakeItGuess(string fwDataPath)
    {
        var loader = new FwDataProjectLoader();
        using (var cache = loader.LoadCache(fwDataPath))
        {
            var services = cache.ServiceLocator;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var data = cache.LangProject.PhonologicalDataOA;
                var any = services.GetInstance<IPhNCSegmentsFactory>().Create();
                data.NaturalClassesOS.Add(any);
                any.Name.set_String(cache.DefaultAnalWs, "Any");
                any.Abbreviation.set_String(cache.DefaultAnalWs, "Any");
                foreach (var phoneme in data.PhonemeSetsOS.SelectMany(set => set.PhonemesOC)) any.SegmentsRC.Add(phoneme);
                var stem = services.GetInstance<ILexEntryRepository>().AllInstances()
                    .First(entry => entry.LexemeFormOA.Form.VernacularDefaultWritingSystem.Text == "k");
                var pattern = services.GetInstance<ILexEntryFactory>().Create();
                var form = services.GetInstance<IMoStemAllomorphFactory>().Create();
                pattern.LexemeFormOA = form;
                form.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
                form.Form.set_String(cache.DefaultVernWs, "[Any]*[Any]");
                var msa = services.GetInstance<IMoStemMsaFactory>().Create();
                pattern.MorphoSyntaxAnalysesOC.Add(msa);
                msa.PartOfSpeechRA = ((IMoStemMsa)stem.MorphoSyntaxAnalysesOC.First()).PartOfSpeechRA;
                var sense = services.GetInstance<ILexSenseFactory>().Create();
                pattern.SensesOS.Add(sense);
                sense.Gloss.set_String(cache.DefaultAnalWs, "name");
                sense.MorphoSyntaxAnalysisRA = msa;
            });
            loader.Save(cache);
        }
        const string Anchor = "&lt;AcceptUnspecifiedGraphemes&gt;";
        var text = File.ReadAllText(fwDataPath);
        Assert.Contains(Anchor, text);
        File.WriteAllText(fwDataPath, text.Replace(Anchor, "&lt;GuessRoots&gt;true&lt;/GuessRoots&gt;" + Anchor));
    }

    private const string ParserFileDigest = "sha256:654126dcba2b4b06646f0786f36f749dc6eb3e1dce8ac185af7851ab59473580";
    private const string ResumeKeyBefore = "70b6195a141f405a4edbc09e5c2a58571eb12d741ff4b9713f16b69ab1d65698";
    private const string IndexIdentityBefore = "sha256:f5d425cef09cef8ae888404f44584fd9065e1eaaeb01952a4ce3b904e1be5c87";

    private PanGlossRequest.Batch Request() => new(_project, ["k"], null, ParserWorkLimit.Default) { CollectAnalyses = true };

    private PanGlossIndexBuilder Index(bool refused) =>
        new(_parser, new ParseLimitsUsed(ParserWorkLimit.Default, null, "default"), refused);

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Motif.sln"))) directory = directory.Parent;
        return directory!.FullName;
    }
}
