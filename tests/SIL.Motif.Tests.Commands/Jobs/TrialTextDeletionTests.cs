using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

/// <summary>A Trial of a Text deletion names the words that leave the Texts, loses none, and still measures a gold word.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class TrialTextDeletionTests : IDisposable
{
    private const string Title = "Extra Text";
    private const string GoldForm = "mobilesandy";
    private readonly WalkthroughProject _project;
    private readonly string _parser;
    private readonly IDisposable _screen;
    private readonly Guid _extraText;

    public TrialTextDeletionTests(PristineProjectFixture pristine)
    {
        var extra = Guid.Empty;
        var vernacular = "";
        _project = new WalkthroughProject(pristine, configure: (cache, _, _) =>
        {
            extra = SeededProject.SeedExtraText(cache, Title, GoldForm);
            vernacular = cache.ServiceLocator.WritingSystemManager.Get(cache.DefaultVernWs).Id;
            // A Trial needs a registered corpus; a word the Texts already hold leaves the universe as it was.
            SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(cache, cache.ProjectId.Path, SeededProject.AnalysedWordForm);
        });
        _extraText = extra;
        var folder = Path.GetDirectoryName(_project.FwDataPath)!;
        File.WriteAllText(Path.ChangeExtension(_project.FwDataPath, ".motif.toml"),
            "[trial]\ncanary = 0\n[gate]\nword-sets = [\"gold\"]\n" +
            "[[review-word-set]]\nid = \"gold\"\nname = \"Gold\"\nrole = \"regression\"\nmanifest = \"gold.jsonl\"\n");
        File.WriteAllLines(Path.Combine(folder, "gold.jsonl"),
        [
            "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}",
            "{\"caseId\":\"one\",\"word\":\"" + GoldForm + "\",\"writingSystemId\":\"" + vernacular +
                "\",\"source\":{\"citation\":\"s\"},\"expectationRefs\":[]}",
        ]);
        // The Selection names only the other Text, so the gold set is all that brings the word in.
        var saved = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(_project.FwDataPath, "Default",
            [_project.TextId], [], SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), null));
        Assert.True(saved.Succeeded, saved.Refusal?.Message);
        _parser = FakeParser.CopyRecordingInvocations(Path.Combine(_project.ManagedRoot, "parser"));
        _screen = AffectedSubject.Source.Set(() => new AllNoSource());
    }

    public void Dispose()
    {
        _screen.Dispose();
        _project.Dispose();
    }

    private sealed class AllNoSource : IMarkedScreenSource
    {
        public MarkedScreenRun Screen(MarkedScreenInput input, Action<string> notice, CancellationToken cancellationToken) =>
            new([.. input.Words.Select(word => new MarkedWord(word, "no", [], null))], [], null, MarkedScreenSource.Name, 0.1);
    }

    [Fact]
    public async Task TheReportNamesTheWordsInNoTextAnyMoreLosesNoneAndStillMeasuresTheGoldWord()
    {
        var path = _project.FwDataPath;
        var version = MotifProductVersion.CurrentText;
        var created = ProposalCommands.New(new NewDraftRequest(path, version, "drop-text", "drop-text"), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var composed = ProposalCommands.ComposeIntent(new(path, version, "drop-text", "compose-delete-text",
            "{\"text\":\"" + CanonicalId.FromGuid(_extraText).Value + "\",\"expectedTitle\":\"" + Title + "\"}"),
            TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        DraftRationale.Author(path, "drop-text", "Drop the extra Text", "It is not part of the evidence.");
        var proposalId = created.Value!.ProposalId;
        await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(_project.ManagedRoot));

        var trial = TrialWorkflow.Enqueue(new EnqueueTrialRequest(path, version, proposalId, NoBackground: true),
            _project.ManagedRoot, _parser, BaselineMode.Required, CancellationToken.None);
        Assert.True(trial.Succeeded, trial.Refusal?.Message);
        runner.Start(path);
        var waited = JobCommands.WaitForJob(new WaitForJobRequest(path, trial.Value!.Job.JobId, version,
            TimeSpan.FromMinutes(5)), () => runner.Start(path));
        Assert.Equal(JobStatus.Completed, waited.Value!.Status);
        var read = SIL.Motif.Commands.Review.TrialReviewReads.ReadJobAfterWait(path, version, proposalId,
            trial.Value.Job.JobId, TimeSpan.FromMinutes(1));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        var report = Assert.IsType<AvailableTrialResult>(read.Value).Report;

        if (report.Summary.WordsInNoText is null)
        {
            using var jobs = ProjectMotifDatabase.Open(path);
            var stored = new JobRepository(jobs).Get(trial.Value.Job.JobId)!.DryRunJson ?? "(no stored Dry Run)";
            var at = Math.Max(0, stored.IndexOf("preview", StringComparison.Ordinal));
            Assert.Fail($"effects {report.Summary.Effects.ChangeCount}; pin {report.Pins.DryRun is not null}; " +
                stored.Substring(at, Math.Min(1500, stored.Length - at)));
        }
        Assert.Equal($"1 word stands in no Text any more after this change: {GoldForm}. The Dry Run lists them all.",
            report.Summary.WordsInNoText);
        Assert.Empty(report.Gate!.UnexpectedLosses);
        Assert.Empty(report.Losses?.NewNoParseWords ?? []);
        using var database = ProjectMotifDatabase.Open(path);
        var assessments = new AssessmentRepository(database);
        Assert.All(report.Pins.Checkpoints, checkpoint => Assert.Contains(GoldForm,
            checkpoint.AssessmentIds.SelectMany(id => assessments.Get(id).Words!.Select(word => word.Word))));
        var answer = SIL.Motif.Commands.Review.ProposalTrialReads.Summarize(path,
            Assert.IsType<AvailableTrialResult>(read.Value));
        Assert.Contains("stands in no Text any more", answer.Value!.Json, StringComparison.Ordinal);
    }
}
