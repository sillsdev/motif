using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

/// <summary>A whole Trial with a declared set that repeats the text's words parses each spelling once per side.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class TrialSharedParsesTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _managedRoot = MachineScope.UniqueScratch("motif-trial-shared-");

    public void Dispose()
    {
        try { if (Directory.Exists(_managedRoot)) Directory.Delete(_managedRoot, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task ADeclaredSetOfTheTextsWordsAddsNoBatchAndItsRecordNamesItsOwnWords()
    {
        string fwdata, writingSystem;
        SeededProject seed;
        using (var cache = pristine.NewScratch())
        {
            seed = pristine.Seed;
            SeededProject.SeedText(cache, seed);
            SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(cache, cache.ProjectId.Path, "gamma");
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);
            fwdata = cache.ProjectId.Path;
            writingSystem = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
        }
        string[] words = ["gamma", "kappa", "delta"];
        string[] declared = ["delta", "gamma"];
        File.WriteAllText(Path.ChangeExtension(fwdata, ".motif.toml"), "[trial]\ncanary = 0\n[gate]\nword-sets = [\"picked\"]\n" +
            "[[review-word-set]]\nid = \"picked\"\nname = \"Picked\"\nrole = \"regression\"\nmanifest = \"picked.jsonl\"\n");
        File.WriteAllLines(Path.Combine(Path.GetDirectoryName(fwdata)!, "picked.jsonl"),
            new[] { """{"schema":"motif.review-word-set","schemaVersion":1}""" }.Concat(declared.Select(word =>
                JsonSerializer.Serialize(new { caseId = word, word, writingSystemId = writingSystem,
                    source = new { citation = "test" }, expectationRefs = Array.Empty<string>() }))));
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_managedRoot, "parser"));

        var version = MotifProductVersion.CurrentText;
        var created = ProposalCommands.New(new NewDraftRequest(fwdata, version, "shared", "shared"), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        Assert.True(ProposalCommands.AddDeleteLexemeForm(new AddDeleteLexemeFormRequest(
            fwdata, version, "shared", CanonicalId.FromGuid(seed.FirstEntryId).Value), TestActors.Person).Succeeded);
        DraftRationale.Author(fwdata, "shared", "shared", "Why shared is right.");
        Assert.True(ProposalCommands.Finalize(new FinalizeRequest(fwdata, version, "shared"), TestActors.Person).Succeeded);

        await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(_managedRoot, parser));
        var trial = TrialWorkflow.Enqueue(new EnqueueTrialRequest(fwdata, version, created.Value!.ProposalId,
            NoBackground: true) { Words = words }, _managedRoot, parser, BaselineMode.Required, CancellationToken.None);
        Assert.True(trial.Succeeded, trial.Refusal?.Message);
        runner.Start(fwdata);
        var waited = JobCommands.WaitForJob(new WaitForJobRequest(fwdata, trial.Value!.Job.JobId, version,
            TimeSpan.FromMinutes(5)), () => runner.Start(fwdata));
        Assert.Equal(JobStatus.Completed, waited.Value!.Status);

        // One batch for each side: the declared words are all the text's.
        Assert.Equal(2, FakeParser.Invocations(parser).Count(command => command == "batch"));

        using var database = ProjectMotifDatabase.Open(fwdata);
        var assessments = new AssessmentRepository(database);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ResultJson FROM Jobs WHERE JobId = $id";
        command.Parameters.AddWithValue("$id", trial.Value.Job.JobId);
        using var result = JsonDocument.Parse((string)command.ExecuteScalar()!);
        var after = JsonSerializer.Deserialize<ReviewAfterPartition[]>(
            result.RootElement.GetProperty("reviewAfter").GetRawText(), MotifJson.CreateOptions())!;
        Assert.Equal(2, after.Length);
        foreach (var id in after.SelectMany(partition => partition.AssessmentIds))
        {
            var record = assessments.Get(id);
            // The digest grammar coverage asks for: the record's own words, one a line.
            var named = string.Concat(record.Selection.Words.Select(word => word + Environment.NewLine));
            Assert.Equal("sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(named))),
                record.Invocation!.WordsSha256);
        }
    }
}
