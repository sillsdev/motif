using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Tests.Parser;
using Xunit;

namespace SIL.Motif.Tests.Commands.PanGloss;

/// <summary>What the parser does with the listed-stem setting, on a project that guesses roots.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class ListedStemGuessRealParserTests
{
    private static void TurnOn(string project) => File.WriteAllText(
        Path.ChangeExtension(project, ".motif.toml"), "[parser]\nrefuse-listed-stem-guesses = true\n");

    [RealParserFact]
    public async Task TheRealParserRefusesAListedStemAndStillGuessesAnUnknownName()
    {
        using var project = new ConformanceProject();
        MakeItGuess(project.FwDataPath);
        var words = new[] { "k", "kkk", "xkkk", "xkk" };

        var off = await Parse(project.FwDataPath, words);
        TurnOn(project.FwDataPath);
        var on = await Parse(project.FwDataPath, words);
        // A copy that does not guess, under a project whose setting is on: the option must be left out.
        var notGuessing = Path.Combine(Path.GetDirectoryName(project.FwDataPath)!, "not-guessing.fwdata");
        File.WriteAllText(notGuessing, File.ReadAllText(project.FwDataPath)
            .Replace("&lt;GuessRoots&gt;true", "&lt;GuessRoots&gt;false"));
        var older = await Parse(project.FwDataPath, words, notGuessing);
        // The unadmitted index path must also leave the option out on a non-guessing copy.
        var olderUnadmitted = await ParseUnadmitted(notGuessing, words, refuseListedStemGuesses: true);

        // The prefix does not attach to the listed "kkk", so one guess for "xkkk" is the prefix before "kkk".
        Assert.True(on["xkkk"].Readings < off["xkkk"].Readings, $"{on["xkkk"].Readings} of {off["xkkk"].Readings}");
        Assert.Contains("refusedListedStemGuesses", on["xkkk"].Row);
        Assert.Equal(off["xkk"].Readings, on["xkk"].Readings);
        Assert.True(on["xkk"].Readings > 0);
        Assert.Equal(off["kkk"].Readings, on["kkk"].Readings);
        Assert.Equal(off["k"].Readings, on["k"].Readings);
        Assert.Equal(0, older["xkkk"].Readings);
        Assert.Equal(0, olderUnadmitted["xkkk"].Readings);
        Assert.All(older.Values, word => Assert.DoesNotContain("refusedListedStemGuesses", word.Row));
        Assert.DoesNotContain(off.Values, word => word.Row.Contains("refusedListedStemGuesses", StringComparison.Ordinal));
    }

    private static async Task<Dictionary<string, (int Readings, string Row)>> ParseUnadmitted(string grammar, string[] words,
        bool refuseListedStemGuesses)
    {
        var folder = MachineScope.UniqueScratch("motif-listed-stem-unadmitted-");
        Directory.CreateDirectory(folder);
        try
        {
            var outcome = await PanGlossInvoker.RunUnadmittedAsync(PanGlossExecutable.TryLocate()!,
                new PanGlossRequest.Batch(grammar, words, TimeSpan.FromSeconds(30), ParserWorkLimit.Default)
                {
                    CollectAnalyses = true,
                    RefuseListedStemGuesses = refuseListedStemGuesses,
                    WorkDirectory = folder,
                }, "test:listed-stem-unadmitted", CancellationToken.None, TimeSpan.FromSeconds(60));
            Assert.True(outcome is PanGlossOutcome.Completed, outcome.ToString());
            return ReadAnalyses(folder);
        }
        finally { Directory.Delete(folder, recursive: true); }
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
            return ReadAnalyses(folder);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static Dictionary<string, (int Readings, string Row)> ReadAnalyses(string folder) =>
        File.ReadAllLines(Path.Combine(folder, "analyses.jsonl")).Select(line =>
        {
            using var row = JsonDocument.Parse(line);
            return (Word: row.RootElement.GetProperty("word").GetString()!,
                Value: (row.RootElement.GetProperty("analyses").GetArrayLength(), line));
        }).ToDictionary(item => item.Word, item => item.Value);

    // A root pattern of any number of the project's sounds, which is what lets HermitCrab guess a root.
    private static void MakeItGuess(string fwDataPath)
    {
        var loader = new FwDataProjectLoader();
        using (var lease = ProjectApplyLease.TryAcquire(fwDataPath)!)
        using (var cache = loader.LoadCacheForWrite(fwDataPath, lease))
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

                // A listed stem the prefix cannot attach to, being of another part of speech.
                var other = services.GetInstance<IPartOfSpeechFactory>().Create();
                cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(other);
                other.Name.set_String(cache.DefaultAnalWs, "Other");
                var listed = services.GetInstance<ILexEntryFactory>().Create();
                var listedForm = services.GetInstance<IMoStemAllomorphFactory>().Create();
                listed.LexemeFormOA = listedForm;
                listedForm.MorphTypeRA = form.MorphTypeRA;
                listedForm.Form.set_String(cache.DefaultVernWs, "kkk");
                var listedMsa = services.GetInstance<IMoStemMsaFactory>().Create();
                listed.MorphoSyntaxAnalysesOC.Add(listedMsa);
                listedMsa.PartOfSpeechRA = other;
                var listedSense = services.GetInstance<ILexSenseFactory>().Create();
                listed.SensesOS.Add(listedSense);
                listedSense.Gloss.set_String(cache.DefaultAnalWs, "listed");
                listedSense.MorphoSyntaxAnalysisRA = listedMsa;
            });
            loader.Save(cache);
        }
        const string Anchor = "&lt;AcceptUnspecifiedGraphemes&gt;";
        var text = File.ReadAllText(fwDataPath);
        Assert.Contains(Anchor, text);
        File.WriteAllText(fwDataPath, text.Replace(Anchor, "&lt;GuessRoots&gt;true&lt;/GuessRoots&gt;" + Anchor));
    }
}
