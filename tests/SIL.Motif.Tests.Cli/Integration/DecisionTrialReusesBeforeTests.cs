using System.Diagnostics;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Decisions;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.Scripture;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Cli.Integration;

/// <summary>A word decision changes nothing the parser reads, so its Trial parses no word a second time.</summary>
[Trait("MotifTestLevel", "System")]
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class DecisionTrialReusesBeforeTests(PristineProjectFixture pristine, ITestOutputHelper output)
{
    [RealParserFact]
    public async Task ATrialOfADecisionOnlyProposalParsesNoWordAfterTheBeforeSide()
    {
        string path;
        var workerRoot = MachineScope.UniqueScratch("motif-decision-reuse-");
        Directory.CreateDirectory(workerRoot);
        var words = Enumerable.Range(16, 40)
            .Select(number => Convert.ToString(number, 2)[1..].Replace('0', 't').Replace('1', 'a'))
            .ToArray();
        using (var cache = pristine.NewScratch())
        {
            path = cache.ProjectId.Path;
            SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>();
                foreach (var id in new[] { pristine.Seed.FirstEntryId, pristine.Seed.SecondEntryId })
                    entries.GetObject(id).LexemeFormOA.Form.set_String(cache.DefaultVernWs, "tata");
            });
            SeededSourceList.RegisterWords(cache, path, words[0]);
            RealParserProject.PrepareForParsing(cache, "t", "a");
        }
        var version = MotifProductVersion.CurrentText;
        var baseline = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), workerRoot);
        Assert.True(baseline.Succeeded, baseline.Refusal?.Message);

        Assert.True(ProposalCommands.New(new NewDraftRequest(path, version, "one", "one"), TestActors.Person).Succeeded);
        var file = Path.Combine(Path.GetDirectoryName(path)!, "one.jsonl");
        File.WriteAllText(file, "{\"kind\":\"numeral\",\"word\":\"" + words[0] +
            "\",\"by\":\"person\",\"when\":\"2026-12-01T10:00:00Z\"}\n");
        var imported = WordDecisionCommands.Import(new(path, file, "REG", "one"), TestActors.Person);
        Assert.True(imported.Succeeded, imported.Refusal?.Message);
        Assert.True(DraftRationale.Write(path, version, "one", "One decision.").Succeeded);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(path, version, "one"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);

        var parser = PanGlossExecutable.TryLocate()!;
        var job = await DraftTrials.RunAsync(path, finalized.Value!.ProposalId, words,
            IsolatedRunner.Process(workerRoot, parser));

        using var database = ProjectMotifDatabase.Open(path);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ResultJson FROM Jobs WHERE JobId = $id";
        command.Parameters.AddWithValue("$id", job);
        using var result = JsonDocument.Parse((string)command.ExecuteScalar()!);
        var takenOver = result.RootElement.GetProperty("takenOver");
        Assert.Equal(words.Length, takenOver.GetProperty("WordsFromBefore").GetInt32());
        var after = result.RootElement.GetProperty("phases").EnumerateArray()
            .Single(phase => phase.GetProperty("name").GetString() == TrialPhaseNames.ParseAfter);
        Assert.Equal(TrialPhaseNames.Reused, after.GetProperty("note").GetString());

        var started = Stopwatch.GetTimestamp();
        Assert.NotNull(await PanGlossGrammarDigest.ReadAsync(parser, path));
        output.WriteLine($"grammar digest of the saved project: {Stopwatch.GetElapsedTime(started).TotalSeconds:0.000} s");
    }

    [RealParserFact]
    public async Task AChangedGrammarHasAnotherDigest()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        var form = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId)
            .LexemeFormOA.Form;
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor,
            () => form.set_String(cache.DefaultVernWs, "tata"));
        RealParserProject.PrepareForParsing(cache, "t", "a");
        var parser = PanGlossExecutable.TryLocate()!;
        var before = await PanGlossGrammarDigest.ReadAsync(parser, path);

        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor,
            () => form.set_String(cache.DefaultVernWs, "taat"));
        new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().SavePrivate(cache);

        Assert.NotNull(before);
        Assert.NotEqual(before, await PanGlossGrammarDigest.ReadAsync(parser, path));
    }
}
