using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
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

    [RealParserFact]
    public async Task RefusedListedStemIsPersistedAndSurfacedInWordsCheckAndTrace()
    {
        using var project = new ConformanceProject();
        MakeItGuess(project.FwDataPath);
        TurnOn(project.FwDataPath);
        var words = new[] { "k", "kkk", "xkkk", "xkk" };
        var folder = MachineScope.UniqueScratch("motif-listed-stem-surface-");
        Directory.CreateDirectory(folder);
        try
        {
            using var invoker = new PanGlossInvoker(PanGlossExecutable.TryLocate()).ForProject(project.FwDataPath);
            var outcome = await invoker.RunAsync(new PanGlossRequest.Batch(project.FwDataPath, words, TimeSpan.FromSeconds(30),
                ParserWorkLimit.Default) { CollectAnalyses = true, ScreenFirst = true, WorkDirectory = folder },
                "test:listed-stem-surface", CancellationToken.None);
            Assert.True(outcome is PanGlossOutcome.Completed, outcome.ToString());

            var analysesPath = Path.Combine(folder, "analyses.jsonl");
            var evidence = ParseMorphEvidence.ReadFile(analysesPath, words).ToDictionary(row => row.Word);
            Assert.Equal(["kkk"], RefusedListedStemGuess.StemsOf(evidence["xkkk"].RefusedListedStemGuesses));
            Assert.Null(evidence["xkk"].RefusedListedStemGuesses);

            // WordLayers keeps refusedListedStemGuesses and leaves rows without one compact.
            var dbPath = Path.Combine(folder, "layers.sqlite");
            using (var db = MotifDatabase.OpenOwned(dbPath,
                new Contract.Projects.ProjectLocator(project.FwDataPath, "test"), MotifSchema.CurrentSchema, new Version(1, 0)))
            using (var connection = db.OpenConnection())
            using (var transaction = connection.BeginTransaction())
            {
                var assessed = words.Select(word => new AssessedWord(word,
                    evidence[word].Analyses.Count > 0 ? WordOutcome.Analysed.ToStoredOutcome() : WordOutcome.NoAnalysis.ToStoredOutcome(),
                    [], 0) { Morphology = evidence[word] }).ToArray();
                var layerId = WordLayers.Write(connection, transaction, null, assessed);
                var loaded = WordLayers.Read(connection, transaction, layerId).ToDictionary(row => row.Word);
                Assert.Equal(["kkk"], RefusedListedStemGuess.StemsOf(loaded["xkkk"].Morphology?.RefusedListedStemGuesses));
                Assert.Null(loaded["xkk"].Morphology?.RefusedListedStemGuesses);
                using var extraCmd = connection.CreateCommand();
                extraCmd.Transaction = transaction;
                extraCmd.CommandText = "SELECT ExtraJson FROM WordResults WHERE Word = 'xkk';";
                Assert.DoesNotContain("refusedListedStemGuesses", extraCmd.ExecuteScalar() as string ?? string.Empty,
                    StringComparison.Ordinal);
                extraCmd.CommandText = "SELECT ExtraJson FROM WordResults WHERE Word = 'xkkk';";
                Assert.Contains("refusedListedStemGuesses", extraCmd.ExecuteScalar() as string ?? string.Empty,
                    StringComparison.Ordinal);
                transaction.Commit();
            }

            // query words parse index + JSON projection round-trips refusedListedStemGuesses.
            var built = RealizesParseIndex.FromBatch(analysesPath, words);
            using var buffer = new MemoryStream();
            built.Write(buffer);
            buffer.Position = 0;
            var reloaded = RealizesParseIndex.Read(buffer)!;
            Assert.Equal(["kkk"], reloaded.Get("xkkk")!.RefusedListedStemGuesses);
            Assert.Null(reloaded.Get("xkk")!.RefusedListedStemGuesses);
            var parseNode = ParseJson.Of(RowParse.Of("xkkk", new WordReadings(
                reloaded.Get("xkkk")!.Analyses.Count > 0 ? ReadingStates.Parsed : ReadingStates.None, [],
                reloaded.Get("xkkk")!.RefusedListedStemGuesses)), ["en"]);
            Assert.Equal(["kkk"], parseNode["refusedListedStemGuesses"]!.AsArray().Select(item => item!.GetValue<string>()));
            var offNode = ParseJson.Of(RowParse.Of("xkk", new WordReadings(ReadingStates.Parsed, [])), ["en"]);
            Assert.Null(offNode["refusedListedStemGuesses"]);

            // check JSON + CLI text name the refused listed stem.
            var before = words.ToDictionary(w => w, _ => new CheckCommand.Answer([], null, 0));
            var after = words.ToDictionary(w => w, w => new CheckCommand.Answer([], null, 0) { Evidence = evidence[w] });
            var check = CheckCommand.Compare(words, [], LowercasePass.None, before, after);
            Assert.NotNull(check.RefusedListedStemGuesses);
            var row = Assert.Single(check.RefusedListedStemGuesses!.Rows);
            Assert.Equal("xkkk", row.Word);
            Assert.Equal(["kkk"], row.Stems);
            Assert.Contains("kkk", CommandTextRenderer.Render(
                Contract.Commands.CommandOutcome<CheckResponse>.Success(check), asJson: false).Output);

            // Real WarmPanGlossPool serve launch with --refuse-listed-stem-guesses returns trace-details naming kkk.
            using var pool = new WarmPanGlossPool(PanGlossExecutable.TryLocate()!);
            using var tracer = new WarmFirstTracer(pool, new PanGlossTracer(invoker));
            var traceOutcome = await tracer.TraceAsync(project.FwDataPath, "t1", project.FwDataPath, "xkkk", CancellationToken.None);
            var completed = Assert.IsType<PanGlossTraceOutcome.Completed>(traceOutcome);
            Assert.NotNull(completed.Document);
            Assert.Equal(["kkk"], RefusedListedStemGuess.StemsOf(completed.Document!.Details.RefusedListedStemGuesses));
            var traceResponse = TraceDiagnosticProjection.Build(completed.Document, complete: true, stopReason: null, elapsedMs: 1);
            // Exercise TraceDiagnosticCapture.Attach directly (the live motif trace path).
            var locator = new Contract.Projects.ProjectLocator(project.FwDataPath, "test");
            var baseline = new Worker.Baselines.BaselineRecord(
                "test",
                new Contract.Baselines.BaselineToken("test", "sha256:" + new string('1', 64), "projection-v1",
                    "2026-10-05T00:00:00Z", "sha256:" + new string('2', 64)),
                Path.GetDirectoryName(project.FwDataPath)!,
                project.FwDataPath,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow);
            var attached = TraceDiagnosticCapture.Attach(traceResponse, baseline, locator, wallElapsedMs: 1);
            Assert.Equal(["kkk"], RefusedListedStemGuess.StemsOf(attached.Reading.RefusedListedStemGuesses));
            Assert.Contains("kkk", CommandTextRenderer.Render(
                Contract.Commands.CommandOutcome<WordTraceResponse>.Success(attached), asJson: false).Output);
            var traceJson = CommandTextRenderer.Render(
                Contract.Commands.CommandOutcome<WordTraceResponse>.Success(attached), asJson: true).Output;
            Assert.Contains("refusedListedStemGuesses", traceJson, StringComparison.Ordinal);
            Assert.Contains("kkk", traceJson, StringComparison.Ordinal);
            var explainJson = ExplainOutput.Document(attached).ToJsonString();
            Assert.Contains("refusedListedStemGuesses", explainJson, StringComparison.Ordinal);
            Assert.Contains("kkk", explainJson, StringComparison.Ordinal);
            // Also verify TraceDiagnosticCapture.Attach preserves refused guesses when unparsed with no attempts.
            var unparsed = attached with
            {
                Parsed = false,
                Reading = attached.Reading with { Attempts = [], Analyses = [], NoParseReasons = [] },
            };
            var attachedUnparsed = TraceDiagnosticCapture.Attach(unparsed, baseline, locator, wallElapsedMs: 1);
            Assert.Equal(["kkk"], RefusedListedStemGuess.StemsOf(attachedUnparsed.Reading.RefusedListedStemGuesses));
            Assert.Contains(attachedUnparsed.Reading.NoParseReasons, reason => reason.Contains("kkk", StringComparison.Ordinal));
        }
        finally { Directory.Delete(folder, recursive: true); }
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
