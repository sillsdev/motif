using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Cli;

[Collection(LcmCacheParallelCollections.Group2)]
[Trait("MotifTestLevel", "System")]
public sealed class DuplicateRootTrialRealParserTests(ITestOutputHelper output)
{
    /// <summary>A Proposal that re-adds a root the project already has gives its words a second reading, and both a Trial and a word query against the Baseline report them.</summary>
    [RealParserFact]
    public async Task AProposalThatReAddsAnExistingRootChangesItsWordsInTheTrialAndTheWordQuery()
    {
        var parser = PanGlossExecutable.TryLocate()!;
        var root = Path.Combine(Path.GetTempPath(), "motif-dup-root-" + Guid.NewGuid().ToString("N"));
        var projectRoot = Path.Combine(root, "project");
        var workerRoot = Path.Combine(root, "worker");
        Directory.CreateDirectory(projectRoot);
        Directory.CreateDirectory(workerRoot);
        var wordsPath = Path.Combine(root, "words.txt");
        File.WriteAllLines(wordsPath, ["bag", "gab"]);
        var runner = new JobRunnerLaunchOptions(workerRoot, parser)
        {
            WorkerExecutable = BuildOutput.Worker,
            OwnerNamespace = "motif-dup-root-" + Guid.NewGuid().ToString("N"),
            IdleTimeout = TimeSpan.FromSeconds(1),
        };
        try
        {
            var created = await RunAsync(runner, "project", "create", "--into", projectRoot, "--name", "Dup", "--vernacular", "swh", "--json");
            Assert.True(created.ExitCode == 0, created.Error);
            var project = JsonDocument.Parse(created.Output).RootElement.GetProperty("fwDataPath").GetString()!;

            string category, vernacular, analysis;
            using (var cache = new FwDataProjectLoader().LoadCache(project))
            {
                RealParserProject.PrepareForParsing(cache, "b", "a", "g");
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    var services = cache.ServiceLocator;
                    var pos = services.GetInstance<IPartOfSpeechFactory>().Create();
                    cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(pos);
                    pos.Name.set_String(cache.DefaultAnalWs, "noun");
                    var entry = services.GetInstance<ILexEntryFactory>().Create();
                    var form = services.GetInstance<IMoStemAllomorphFactory>().Create();
                    entry.LexemeFormOA = form;
                    form.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
                    form.Form.set_String(cache.DefaultVernWs, "bag");
                    var msa = services.GetInstance<IMoStemMsaFactory>().Create();
                    entry.MorphoSyntaxAnalysesOC.Add(msa);
                    msa.PartOfSpeechRA = pos;
                    var sense = services.GetInstance<ILexSenseFactory>().Create();
                    entry.SensesOS.Add(sense);
                    sense.MorphoSyntaxAnalysisRA = msa;
                    sense.Gloss.set_String(cache.DefaultAnalWs, "bag");
                    category = pos.Guid.ToString();
                });
                category = cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Single().Guid.ToString();
                vernacular = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
                analysis = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
                new FwDataProjectLoader().Save(cache);
            }

            var corpora = Path.Combine(Path.GetDirectoryName(project)!, "corpora");
            Directory.CreateDirectory(corpora);
            File.Copy(wordsPath, Path.Combine(corpora, "words.txt"), overwrite: true);
            Ok(await RunAsync(runner, "source", "add", "--project", project, "words", "--name", "Words", "--kind", "word-list", "--path", "words.txt", "--apply", "--json"), "source add");
            Ok(await RunAsync(runner, "baseline", "capture", "--project", project, "--json"), "baseline capture");

            const string draft = "again";
            Assert.True(ProposalCommands.New(new NewDraftRequest(project, "0.1.0", draft, "Add bag again")).Succeeded);
            var intent = JsonSerializer.Serialize(new
            {
                form = "bag", formWs = vernacular, morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value,
                gloss = "bag", analysisWs = analysis, msa = new { kind = "stem", category = CanonicalId.FromGuid(Guid.Parse(category)).Value },
            });
            Ok(RunInProcess(runner, "compose-author-lexical-entry", "--project", project, "--draft", draft, "--intent", intent), "compose");
            Assert.True(ProposalCommands.Label(new LabelRequest(project, "0.1.0", draft, "Add bag again")).Succeeded);
            Assert.True(DraftRationale.Write(project, "0.1.0", draft, "The root is added a second time.").Succeeded);
            var finalized = ProposalCommands.Finalize(new FinalizeRequest(project, "0.1.0", draft));
            Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
            var proposal = finalized.Value!.ProposalId;

            Ok(await RunAsync(runner, "dry-run", "--project", project, proposal, "--wait", "--json"), "dry-run");
            Ok(await RunAsync(runner, "trial", "--project", project, proposal, "--wait", "--wait-timeout-ms", "180000", "--json"), "trial");
            var job = JobProgress.LatestJobId(project, JobCommands.TrialKind)!;

            var readings = await RunAsync(runner, "query", "readings", "--project", project, "--in", "trial:" + job, "--at", "trial:" + job, "--vs", "baseline", "--json");
            output.WriteLine("== readings: " + readings.ExitCode + "\n" + readings.Output + readings.Error);
            var words = await RunAsync(runner, "query", "words", "--project", project, "--in", "file:" + wordsPath, "--at", proposal, "--vs", "baseline", "--json");
            output.WriteLine("== words: " + words.ExitCode + "\n" + words.Output + words.Error);
            using var readingRows = JsonDocument.Parse(readings.Output);
            var row = Assert.Single(readingRows.RootElement.GetProperty("rows").EnumerateArray());
            Assert.Equal("bag", row.GetProperty("word").GetString());
            Assert.Equal("doubled", Assert.Single(row.GetProperty("change").EnumerateArray()).GetString());
            using var wordRows = JsonDocument.Parse(words.Output);
            var bag = wordRows.RootElement.GetProperty("rows").EnumerateArray().Single(item => item.GetProperty("form").GetString() == "bag");
            Assert.Equal("doubled", bag.GetProperty("changeKind").GetString());
            Assert.Equal(2, bag.GetProperty("readings").GetInt32());
            Assert.Equal(1, bag.GetProperty("vs").GetProperty("readings").GetInt32());
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private string Ok((int ExitCode, string Output, string Error) result, string step)
    {
        output.WriteLine($"== {step}: exit {result.ExitCode}\n{result.Output}\n{result.Error}");
        Assert.True(result.ExitCode == 0, step + ": " + result.Error + Environment.NewLine + result.Output);
        return result.Output;
    }

    private static Task<(int ExitCode, string Output, string Error)> RunAsync(JobRunnerLaunchOptions runner, params string[] arguments)
    {
        var start = CliProcess.Start(runner, arguments);
        start.Environment[MotifSettings.DeveloperCommands] = "1";
        if (arguments is ["project", "create", ..])
            start.Environment[SIL.Motif.Commands.Catalog.CommandSurfacePolicy.AutonomousEnvironmentVariable] = "1";
        return CliProcess.RunAsync(start);
    }

    private static (int ExitCode, string Output, string Error) RunInProcess(JobRunnerLaunchOptions runner, params string[] arguments)
    {
        var start = CliProcess.Start(runner, arguments);
        start.Environment[MotifSettings.DeveloperCommands] = "1";
        var result = CliInProcess.Run(start, arguments);
        return (result.ExitCode, result.Output, result.Error);
    }
}
