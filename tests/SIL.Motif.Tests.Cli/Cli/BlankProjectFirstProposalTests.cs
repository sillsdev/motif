using SIL.Motif.Host;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Cli;

[Collection(LcmCacheParallelCollections.Group1)]
[Trait("MotifTestLevel", "System")]
public sealed class BlankProjectFirstProposalTests(ITestOutputHelper output)
{
    private const string ProductVersion = "0.1.0";

    /// <summary>
    /// A project <c>motif project create</c> made takes its first phonology through a Proposal: it can be Assessed
    /// before any phoneme exists, and the phoneme Proposal composes, Dry Runs and reaches the parser in a Trial.
    /// </summary>
    [RealParserFact]
    public async Task CreatedProjectIsAssessedThenTrialsItsFirstPhonemeProposal()
    {
        var parser = PanGlossExecutable.TryLocate()!;
        var root = MachineScope.UniqueScratch("motif-blank-first-proposal-");
        var projectRoot = Path.Combine(root, "project");
        var workerRoot = Path.Combine(root, "worker");
        Directory.CreateDirectory(projectRoot);
        Directory.CreateDirectory(workerRoot);
        var wordsPath = Path.Combine(root, "trial-words.txt");
        File.WriteAllLines(wordsPath, ["kwa", "heri", "kiti", "kwa'heri"]);
        var runner = new JobRunnerLaunchOptions(workerRoot, parser)
        {
            WorkerExecutable = BuildOutput.Worker,
            OwnerNamespace = "motif-blank-first-" + Guid.NewGuid().ToString("N"),
            IdleTimeout = TimeSpan.FromSeconds(1),
        };

        try
        {
            var created = await RunAsync(runner, "project", "create", "--into", projectRoot,
                "--name", "Kiswahili", "--vernacular", "swh", "--word-forming", "'", "--json");
            Report("project create", created);
            Assert.True(created.ExitCode == 0, created.Error);
            var projectPath = JsonDocument.Parse(created.Output).RootElement.GetProperty("fwDataPath").GetString()!;

            // A Trial measures the project's own words' Affected Set, so the four words are a word-list Source.
            var corpora = Path.Combine(Path.GetDirectoryName(projectPath)!, "corpora");
            Directory.CreateDirectory(corpora);
            File.Copy(wordsPath, Path.Combine(corpora, "trial-words.txt"), overwrite: true);
            var source = await RunAsync(runner, "source", "add", "--project", projectPath, "words", "--name", "Trial words",
                "--kind", "word-list", "--path", "trial-words.txt", "--json");
            Report("source add", source);
            Assert.True(source.ExitCode == 0, source.Error + Environment.NewLine + source.Output);
            await using (var inProcess = new InProcessRunnerLauncher(runner, reconcileParkedJobs: true))
            {
                var applied = PendingChangesWorkflow.Apply(
                    new SIL.Motif.Contract.Requests.ApplyPendingRequest(projectPath, DraftId: null, Revision: null, TestActors.Person, NoBackground: true),
                    runnerLauncher: inProcess);
                Assert.True(applied.Succeeded, applied.Refusal?.Message);
                await Wait.Bound(inProcess.WhenIdleAsync(), "source add apply jobs to finish", TimeSpan.FromMinutes(2));
            }

            var baseline = await RunAsync(runner, "baseline", "capture", "--project", projectPath, "--no-background", "--json");
            Report("baseline capture", baseline);
            Assert.True(baseline.ExitCode == 0, baseline.Error + Environment.NewLine + baseline.Output);

            var blank = await RunAsync(runner, "assess", projectPath, "--words", wordsPath, "--json");
            Report("assess before any phoneme", blank);
            Assert.True(blank.ExitCode == 0, blank.Error + Environment.NewLine + blank.Output);

            const string draft = "first-phonemes";
            var newDraft = ProposalCommands.New(new NewDraftRequest(projectPath, ProductVersion, draft, "First phonemes"), TestActors.Person);
            Assert.True(newDraft.Succeeded, newDraft.Refusal?.Message);
            var firstIntent = JsonSerializer.Serialize(new { name = "k", representations = new[] { "k" } });
            var firstComposed = await RunAsync(runner, "compose-author-phoneme", "--project", projectPath,
                "--draft", draft, "--intent", firstIntent);
            Report("compose k", firstComposed);
            Assert.True(firstComposed.ExitCode == 0, firstComposed.Error + Environment.NewLine + firstComposed.Output);

            var rootMorph = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphRoot).Value;
            var entry = ProposalCommands.ComposeBatch(new ComposeBatchRequest(projectPath, ProductVersion, draft, $$$$"""
                {"intents":[
                  {"verb":"compose-author-phoneme","intent":{"name":"w","representations":["w"]}},
                  {"verb":"compose-author-phoneme","intent":{"name":"a","representations":["a"]}},
                  {"verb":"compose-author-phoneme","intent":{"name":"h","representations":["h"]}},
                  {"verb":"compose-author-phoneme","intent":{"name":"e","representations":["e"]}},
                  {"verb":"compose-author-phoneme","intent":{"name":"r","representations":["r"]}},
                  {"verb":"compose-author-phoneme","intent":{"name":"i","representations":["i"]}},
                  {"verb":"compose-author-phoneme","intent":{"name":"t","representations":["t"]}},
                  {"verb":"compose-author-part-of-speech","as":"noun","intent":{"name":"Noun","abbreviation":"n","ws":"en"}},
                  {"verb":"compose-author-lexical-entry","intent":{"form":"kiti","formWs":"swh","morphType":"{{{{rootMorph}}}}",
                   "gloss":"chair","analysisWs":"en","msa":{"kind":"stem","category":"@noun"}}}
                ]}
                """), TestActors.Person);
            Assert.True(entry.Succeeded, entry.Refusal?.Message);
            var check = await RunAsync(runner, "check", draft, "--project", projectPath, "--words", "kiti", "--json");
            Report("check a tiny grammar", check);
            var parsed = ProjectionJson.Deserialize<CheckResponse>(check.Output)!;
            Assert.Equal("kiti", Assert.Single(parsed.Gained.Rows).Word);

            Assert.True(ProposalCommands.Label(new LabelRequest(projectPath, ProductVersion, draft,
                "First phonemes")).Succeeded);
            Assert.True(DraftRationale.Write(projectPath, ProductVersion, draft,
                "A blank project's first sound system.").Succeeded);
            var finalized = DraftRationale.Finalize(new FinalizeRequest(projectPath, ProductVersion, draft));
            Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
            var proposalId = finalized.Value!.ProposalId;

            var dryRun = await RunAsync(runner, "dry-run", "--project", projectPath,
                proposalId, "--json");
            Report("dry-run", dryRun);
            Assert.True(dryRun.ExitCode == 0, dryRun.Error + Environment.NewLine + dryRun.Output);

            var trial = await RunAsync(runner, "trial", "--project", projectPath,
                proposalId, "--wait-timeout-ms", "180000",
                "--expect-work", "the first root gives the parser something to find", "--json");
            Report("trial", trial);
            Assert.True(trial.ExitCode == 0, trial.Error + Environment.NewLine + trial.Output);
            using (var answer = JsonDocument.Parse(trial.Output))
                Assert.Equal("available", answer.RootElement.GetProperty("alerts").GetProperty("status").GetString());
            // A waited Trial prints its review summary, so the job's own status is read back.
            var shown = await RunAsync(runner, "jobs", "show", JobProgress.LatestJobId(projectPath, JobCommands.TrialKind)!,
                "--project", projectPath, "--json");
            Assert.True(shown.ExitCode == 0, shown.Error + Environment.NewLine + shown.Output);
            var trialStatus = ProjectionJson.Deserialize<JobStatusResponse>(shown.Output)!;
            Assert.Equal(JobStatus.Completed, trialStatus.Status);
            Assert.Equal(4, trialStatus.TrialProgress?.Completed);
            Assert.Equal(4, trialStatus.TrialProgress?.Total);

            using (var database = ProjectMotifDatabase.Open(projectPath))
            {
                using var completion = JsonDocument.Parse(new JobRepository(database).Get(trialStatus.JobId)!.ResultJson!);
                var assessmentIds = completion.RootElement.GetProperty("assessmentIds")
                    .EnumerateArray().Select(value => value.GetString()!).ToArray();
                Assert.NotEmpty(assessmentIds);
                Assert.Equal(assessmentIds.Length, assessmentIds.Distinct(StringComparer.Ordinal).Count());

                var assessments = new AssessmentRepository(database);
                var receipts = assessmentIds.Select(assessments.Get).ToArray();
                Assert.All(receipts, receipt => Assert.Equal(proposalId, receipt.ProposalId?.Value));
            }

            using var reopened = new FwDataProjectLoader().LoadScratchCopy(projectPath);
            Assert.Empty(Assert.Single(reopened.LangProject.PhonologicalDataOA.PhonemeSetsOS).PhonemesOC);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private void Report(string step, (int ExitCode, string Output, string Error) result) =>
        output.WriteLine($"== {step}: exit {result.ExitCode}\n{result.Output}\n{result.Error}");

    private static Task<(int ExitCode, string Output, string Error)> RunAsync(
        JobRunnerLaunchOptions runner, params string[] arguments)
    {
        var start = CliProcess.Start(runner, arguments);
        start.Environment[MotifSettings.DeveloperCommands] = "1";
        // The same switch makes Apply need --message, so only project creation gets it.
        if (arguments is ["project", "create", ..])
            start.Environment[SIL.Motif.Commands.Catalog.CommandSurfacePolicy.AutonomousEnvironmentVariable] = "1";
        return CliInProcess.RunDrainingAsync(start);
    }
}
