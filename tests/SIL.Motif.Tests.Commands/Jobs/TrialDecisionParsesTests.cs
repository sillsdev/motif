using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Decisions;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

/// <summary>What a Trial of a Proposal that only records word decisions parses.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class TrialDecisionParsesTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _managedRoot = MachineScope.UniqueScratch("motif-trial-decisions-");

    public void Dispose()
    {
        try { if (Directory.Exists(_managedRoot)) Directory.Delete(_managedRoot, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // The grammar is the same on both sides, yet the after side has no stored parse it may take.
    [Fact]
    public async Task AFirstTrialParsesEveryWordOnBothSides()
    {
        string fwdata;
        using (var cache = pristine.NewScratch())
        {
            SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(cache, cache.ProjectId.Path, "gamma");
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);
            fwdata = cache.ProjectId.Path;
        }
        string[] words = ["gamma", "kappa", "delta"];
        var decisions = Path.Combine(Path.GetDirectoryName(fwdata)!, "decisions.jsonl");
        File.WriteAllText(decisions,
            """{"kind":"numeral","word":"gamma","by":"person","when":"2026-12-01T10:00:00Z"}""" + "\n");
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_managedRoot, "parser"));

        var version = MotifProductVersion.CurrentText;
        var created = ProposalCommands.New(new NewDraftRequest(fwdata, version, "decided", "decided"), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var imported = WordDecisionCommands.Import(new(fwdata, decisions, "REG", "decided"), TestActors.Person);
        Assert.True(imported.Succeeded, imported.Refusal?.Message);
        DraftRationale.Author(fwdata, "decided", "decided", "Why decided is right.");
        Assert.True(ProposalCommands.Finalize(new FinalizeRequest(fwdata, version, "decided"), TestActors.Person).Succeeded);

        await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(_managedRoot, parser));
        var trial = TrialWorkflow.Enqueue(new EnqueueTrialRequest(fwdata, version, created.Value!.ProposalId,
            NoBackground: true) { Words = words }, _managedRoot, parser, BaselineMode.Required, CancellationToken.None);
        Assert.True(trial.Succeeded, trial.Refusal?.Message);
        runner.Start(fwdata);
        var waited = JobCommands.WaitForJob(new WaitForJobRequest(fwdata, trial.Value!.Job.JobId, version,
            TimeSpan.FromMinutes(5)), () => runner.Start(fwdata));
        Assert.Equal(JobStatus.Completed, waited.Value!.Status);

        Assert.Equal(2, FakeParser.Invocations(parser).Count(command => command == "batch"));
        using var database = ProjectMotifDatabase.Open(fwdata);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ResultJson FROM Jobs WHERE JobId = $id";
        command.Parameters.AddWithValue("$id", trial.Value.Job.JobId);
        using var result = JsonDocument.Parse((string)command.ExecuteScalar()!);
        var assessments = new AssessmentRepository(database);
        var after = result.RootElement.GetProperty("assessmentIds").EnumerateArray()
            .Select(id => assessments.Get(id.GetString()!)).ToArray();
        Assert.All(after, record => Assert.Equal(words.Order(), record.Selection.Words.Order()));
    }
}
