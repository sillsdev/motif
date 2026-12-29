using System.Text;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Decisions;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.Scripture;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli.Integration;

/// <summary>A measurement, not a test: it fails on purpose so that the figures reach the log.</summary>
[Trait("MotifTestLevel", "System")]
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class DecisionTrialCostMeasureTests(PristineProjectFixture pristine)
{
    [RealParserFact]
    public async Task Measure()
    {
        var path = pristine.CopyProjectFile();
        var workerRoot = MachineScope.UniqueScratch("motif-decision-cost-");
        Directory.CreateDirectory(workerRoot);
        var words = Enumerable.Range(16, 2000)
            .Select(number => Convert.ToString(number, 2)[1..].Replace('0', 't').Replace('1', 'a'))
            .Distinct().Take(1500).ToArray();
        var loader = new FwDataProjectLoader();
        using (var cache = loader.LoadScratchCopy(path))
        {
            SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>();
                foreach (var id in new[] { pristine.Seed.FirstEntryId, pristine.Seed.SecondEntryId })
                    entries.GetObject(id).LexemeFormOA.Form.set_String(cache.DefaultVernWs, "tata");
            });
            RealParserProject.PrepareForParsing(cache, "t", "a");
        }
        using (var cache = loader.LoadScratchCopy(path))
        {
            SeededSourceList.RegisterWords(cache, path, words[0]);
            loader.Save(cache);
        }
        var version = MotifProductVersion.CurrentText;
        var baseline = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), workerRoot);
        Assert.True(baseline.Succeeded, baseline.Refusal?.Message);

        string Proposal(string draft, string word)
        {
            Assert.True(ProposalCommands.New(new NewDraftRequest(path, version, draft, draft), TestActors.Person).Succeeded);
            var file = Path.Combine(Path.GetDirectoryName(path)!, draft + ".jsonl");
            File.WriteAllText(file, "{\"kind\":\"numeral\",\"word\":\"" + word +
                "\",\"by\":\"person\",\"when\":\"2026-12-01T10:00:00Z\"}\n");
            var imported = WordDecisionCommands.Import(new(path, file, "REG", draft), TestActors.Person);
            Assert.True(imported.Succeeded, imported.Refusal?.Message);
            Assert.True(DraftRationale.Write(path, version, draft, "One decision.").Succeeded);
            var finalized = DraftRationale.Finalize(new FinalizeRequest(path, version, draft));
            Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
            return finalized.Value!.ProposalId;
        }

        var report = new StringBuilder($"words {words.Length}\n");
        var first = Proposal("first", words[0]);
        var second = Proposal("second", words[1]);
        foreach (var (label, proposal) in new[] { ("first", first), ("another proposal", second), ("first again", first) })
        {
            var job = await DraftTrials.RunAsync(path, proposal, words,
                IsolatedRunner.Process(workerRoot, PanGlossExecutable.TryLocate()));
            var shown = CliInProcess.Run(workerRoot, PanGlossExecutable.TryLocate(), true,
                "jobs", "show", job, "--project", path, "--json");
            using var database = ProjectMotifDatabase.Open(path);
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT ResultJson FROM Jobs WHERE JobId = $id";
            command.Parameters.AddWithValue("$id", job);
            var result = (string)command.ExecuteScalar()!;
            report.Append($"== {label}\nSHOW {Cut(shown.Output)}\nRESULT {Cut(result)}\n");
        }
        Assert.Fail(report.ToString());
    }

    private static string Cut(string text) => text.Replace("\n", "").Replace("\r", "") is var line && line.Length > 2500
        ? line[..2500] : line;
}
