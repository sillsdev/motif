using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Review;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli.Integration;

/// <summary>Checks a Trial's parser work figure against a sum over what the parser itself wrote.</summary>
[Trait("MotifTestLevel", "System")]
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class TrialParserWorkRealParserTests(PristineProjectFixture pristine)
{
    private static readonly string[] Words = ["tata", "kata", "taka", "tatata"];

    [RealParserFact]
    public async Task TheReportsParserWorkIsTheSumOfTheParsersOwnCounts()
    {
        var path = pristine.CopyProjectFile();
        var workerRoot = MachineScope.UniqueScratch("motif-parser-work-");
        Directory.CreateDirectory(workerRoot);
        var loader = new FwDataProjectLoader();
        using (var cache = loader.LoadScratchCopy(path))
        {
            SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var first = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
                first.LexemeFormOA.Form.set_String(cache.DefaultVernWs, "tata");
            });
            RealParserProject.PrepareForParsing(cache, "k", "a", "t");
        }
        var baseline = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), workerRoot);
        Assert.True(baseline.Succeeded, baseline.Refusal?.Message);
        var before = await ParserWorkAsync(path);

        const string draft = "parser-work";
        var created = ProposalCommands.New(new NewDraftRequest(path, MotifProductVersion.CurrentText, draft, "A rule"),
            TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        CanonicalId k, t, a;
        using (var cache = loader.LoadScratchCopy(path))
        {
            CanonicalId Phoneme(string letter) => CanonicalId.FromGuid(cache.LangProject.PhonologicalDataOA.PhonemeSetsOS
                .SelectMany(set => set.PhonemesOC).Single(phoneme => phoneme.CodesOS.Any(code =>
                    code.Representation.get_String(cache.DefaultVernWs)?.Text == letter)).Guid);
            (k, t, a) = (Phoneme("k"), Phoneme("t"), Phoneme("a"));
        }
        var intent = JsonSerializer.Serialize(new
        {
            name = "k becomes t before a", direction = "left-to-right",
            input = new[] { new { phoneme = k.Value } }, output = new[] { new { phoneme = t.Value } },
            left = Array.Empty<object>(), right = new[] { new { phoneme = a.Value } },
        });
        var added = ProposalCommands.ComposeIntent(new ComposeIntentRequest(
            path, MotifProductVersion.CurrentText, draft, "compose-author-phonological-rule", intent), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        Assert.True(DraftRationale.Write(path, MotifProductVersion.CurrentText, draft, "Adds a rule to measure.").Succeeded);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(path, MotifProductVersion.CurrentText, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var proposalId = finalized.Value!.ProposalId;

        await DraftTrials.RunAsync(path, proposalId, Words, IsolatedRunner.Process(workerRoot, PanGlossExecutable.TryLocate()));

        // The parser's own count of the words after the change, from the project with the rule applied.
        using (var lease = ProjectApplyLease.TryAcquire(path)!)
        using (var cache = loader.LoadCacheForWrite(path, lease))
        {
            var proposal = ProposalJsonParser.Parse(ProjectStoreCommand.Run<string>(path, MotifProductVersion.CurrentText,
                (database, _) => CommandOutcome<string>.Success(JobCommands.CanonicalProposalJson(
                    new ProposalRepository(database).Get(CanonicalId.Parse(proposalId))))).Value!);
            var dryRun = ScratchDryRun.Of(cache, proposal);
            ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "parser-work", "", ApplyModes.Person);
            loader.Save(cache);
        }
        var after = await ParserWorkAsync(path);
        // Words the sound screen rejected on either side are left out of the comparison, as the report does.
        var kept = Words.Where(word => !before.Screened.Contains(word) && !after.Screened.Contains(word)).ToArray();
        var screenedEitherSide = Words.Length - kept.Length;

        // Wait for the isolated runner to publish the review report after marking the Trial job Completed.
        CommandOutcome<TrialReviewResult>? read = null;
        await Wait.UntilAsync(() =>
        {
            read = ProjectStoreCommand.Run<TrialReviewResult>(path, MotifProductVersion.CurrentText, (database, project) =>
                new TrialReviewCommands(database).Read(new ReviewReadRequest(ProjectWorkspaceKey.Compute(project), proposalId)));
            return !read.Succeeded && read.Refusal?.Reason != FailureReason.Busy ||
                read.Succeeded && read.Value is not TrialJobResult;
        }, why: "the Trial review report to be published",
            timeout: TimeSpan.FromMinutes(1),
            detail: () => read?.Refusal?.Message ?? (read?.Value is TrialJobResult job
                ? $"TrialJobResult(JobId={job.JobId}, JobStatus={job.JobStatus})"
                : read?.Value?.GetType().Name ?? "no read yet"));
        Assert.True(read!.Succeeded, read.Refusal?.Message);
        var work = Assert.IsType<AvailableTrialResult>(read.Value).Report.Summary.ParserWork;
        Assert.Equal((kept.Length, kept.Sum(word => before.Work[word]), kept.Sum(word => after.Work[word])),
            (work.WordsCompared, work.WorkBefore, work.WorkAfter));
        Assert.Equal(screenedEitherSide, work.LeftOut.Screened);
        Assert.Equal((double)work.WorkAfter / work.WorkBefore, work.Ratio!.Value, 9);
        Assert.NotEqual(work.WorkBefore, work.WorkAfter);
    }

    /// <summary>The parser's per-word work, and the words its sound screen rejected without a full parse.</summary>
    private sealed record ParserRun(IReadOnlyDictionary<string, long> Work, IReadOnlySet<string> Screened);

    private static async Task<ParserRun> ParserWorkAsync(string path)
    {
        var folder = MachineScope.UniqueScratch("motif-parser-work-batch-");
        Directory.CreateDirectory(folder);
        using var invoker = new PanGlossInvoker();
        var outcome = await invoker.RunAsync(new PanGlossRequest.Batch(path, Words, TimeSpan.FromSeconds(30),
            ParserWorkLimit.Default) { CollectAnalyses = true, ScreenFirst = true, WorkDirectory = folder }, "test:parser-work",
            CancellationToken.None);
        Assert.True(outcome is PanGlossOutcome.Completed, outcome.ToString());
        var rows = BatchTsvParser.ReadFile(Path.Combine(folder, "out.tsv"));
        return new ParserRun(
            rows.Where(row => !row.Screened).ToDictionary(row => Words[row.Index], row => row.ParserWork!.Value),
            rows.Where(row => row.Screened).Select(row => Words[row.Index]).ToHashSet());
    }
}
