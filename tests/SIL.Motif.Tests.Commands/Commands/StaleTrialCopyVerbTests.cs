using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Every verb that reads a Proposal's after grammar resolves it the same way: a Trial copy that is not current for the
/// Proposal is not read, a scratch build of the Proposal is, and the response says which.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class StaleTrialCopyVerbTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Marker = "zyxqword";
    private const string Version = "0.1.0";
    private const string Word = "sagd";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SIL.Motif.StaleTrialCopyVerbTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // A Proposal that adds a word, and a failed Trial of it whose copy lacks the word.
    private (string Path, string ProposalId, IDisposable Scratch, string DecoyPath) ProjectWithAStaleTrialCopy()
    {
        Directory.CreateDirectory(_root);
        var path = pristine.CopyProjectFile();
        string ws;
        using (var cache = new FwDataProjectLoader().LoadScratchCache(path))
            ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root).Succeeded);
        const string draft = "after-word";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Adds a word")).Succeeded);
        var input = JsonSerializer.Serialize(new
        {
            title = "After", ws,
            paragraphs = new[] { new { segments = new[] { new { text = Marker + ".", freeTranslation = "t", notes = Array.Empty<string>() } } } },
        });
        Assert.True(ProposalCommands.ComposeAuthorText(new(path, Version, draft, input)).Succeeded);
        Assert.True(DraftRationale.Write(path, Version, draft, "A text that adds a wordform.").Succeeded);
        var finalized = ProposalCommands.Finalize(new(path, Version, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var proposalId = finalized.Value!.ProposalId;

        var jobId = "stale-" + Guid.NewGuid().ToString("N");
        var scratch = new RemoveOnDispose(TrialScratchPath.ForJob(jobId));
        var decoy = Path.Combine(TrialScratchPath.ForJob(jobId), "copy.fwdata");
        Directory.CreateDirectory(Path.GetDirectoryName(decoy)!);
        File.Copy(path, decoy);
        var recorded = ProjectStoreCommand.Run<string>(path, Version, (database, project) =>
        {
            var record = new ProposalRepository(database).Get(CanonicalId.Parse(proposalId));
            var jobs = new JobRepository(database);
            var json = JsonSerializer.Serialize(new
            {
                proposalJson = JobCommands.CanonicalProposalJson(record), scope = (string?)null, words = new[] { Word },
                allWords = false, baselineAssessmentIds = (string[]?)null, sample = (string?)null, limits = (TrialLimits?)null,
            }, MotifJson.CreateOptions());
            var job = jobs.Create(jobId, ProjectWorkspaceKey.Compute(project), TrialJobHandler.TrialKind, json,
                "2026-09-24T11:00:00Z");
            job = jobs.Transition(job.JobId, JobStatus.Running);
            jobs.Transition(job.JobId, JobStatus.Failed, job.Version, JobFailureCategory.Cancellation);
            return CommandOutcome<string>.Success(job.JobId);
        });
        Assert.True(recorded.Succeeded, recorded.Refusal?.Message);
        return (path, proposalId, scratch, decoy);
    }

    private sealed class RemoveOnDispose(string directory) : IDisposable
    {
        public void Dispose()
        {
            try { Directory.Delete(directory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static FakeInvoker Recording() => new() { Respond = _ => new PanGlossOutcome.Unavailable("no parser in this test") };

    private static string GrammarOf(PanGlossRequest request) => request switch
    {
        PanGlossRequest.RejectionTrace trace => trace.GrammarPath,
        PanGlossRequest.WhyNot whyNot => whyNot.GrammarPath,
        PanGlossRequest.GenerateRequests generate => generate.GrammarPath,
        _ => throw new InvalidOperationException(request.GetType().Name),
    };

    private static void AssertScratchBuild(string described)
    {
        Assert.Contains("a scratch build of the Proposal", described, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSharedResolverBuildsTheAfterGrammarInsteadOfReadingTheStaleCopy()
    {
        var (path, proposalId, scratch, decoy) = ProjectWithAStaleTrialCopy();
        using var _ = scratch;

        var outcome = ProjectStoreCommand.Run<string>(path, Version, (database, project) =>
        {
            var resolved = TracedGrammar.Resolve(database, project, proposalId);
            if (!resolved.Succeeded) return CommandOutcome<string>.Refused(resolved.Refusal!);
            using var traced = resolved.Value!;
            Assert.NotEqual(decoy, traced.FwDataPath);
            Assert.Contains(Marker, File.ReadAllText(traced.FwDataPath), StringComparison.Ordinal);
            Assert.Null(traced.TrialJobId);
            return CommandOutcome<string>.Success(traced.Described);
        });

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.StartsWith("after Proposal ", outcome.Value!, StringComparison.Ordinal);
        AssertScratchBuild(outcome.Value!);
        Assert.Contains("Incomplete", outcome.Value!, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseTraceDoesNotReadAStaleCopy()
    {
        var (path, proposalId, scratch, decoy) = ProjectWithAStaleTrialCopy();
        using var _ = scratch;
        var invoker = Recording();

        RejectionTraceQuery.Parse(new ParseTraceRequest(path, Word, proposalId), invoker, CancellationToken.None);

        AssertTracedAfterGrammar(invoker, decoy);
    }

    [Fact]
    public void WhyNotDoesNotReadAStaleCopy()
    {
        var (path, proposalId, scratch, decoy) = ProjectWithAStaleTrialCopy();
        using var _ = scratch;
        var invoker = Recording();

        WhyNotQuery.Explain(new WhyNotRequest(path, Word, ["sag"], proposalId), invoker, CancellationToken.None);

        AssertTracedAfterGrammar(invoker, decoy);
    }

    [Fact]
    public void GenerateBatchDoesNotReadAStaleCopy()
    {
        var (path, proposalId, scratch, decoy) = ProjectWithAStaleTrialCopy();
        using var _ = scratch;
        var invoker = Recording();
        var batch = Path.Combine(_root, "batch.jsonl");
        File.WriteAllText(batch, "{\"id\":\"r1\",\"entry\":\"" + CanonicalId.FromGuid(Guid.NewGuid()).Value + "\"}\n");

        var outcome = GenerateBatchQuery.Run(new GenerateBatchRequest(path, batch, Path.Combine(_root, "out.jsonl"), proposalId),
            invoker, "test", CancellationToken.None);

        if (invoker.Requests.Count > 0) AssertTracedAfterGrammar(invoker, decoy);
        else Assert.DoesNotContain("trial copy", outcome.Refusal?.Message ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WhyLostDoesNotReadAStaleCopy()
    {
        var (path, proposalId, scratch, _) = ProjectWithAStaleTrialCopy();
        using var _ = scratch;
        var invoker = Recording();

        var outcome = WhyLostQuery.Compare(new WhyLostRequest(path, Word, proposalId), invoker, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.NotEqual("wordtrace.after-unavailable", outcome.Refusal!.Code);
    }

    [Fact]
    public void GrammarReadLexiconAndGroupDoNotReadAStaleCopy()
    {
        var (path, proposalId, scratch, _) = ProjectWithAStaleTrialCopy();
        using var _ = scratch;

        var grammar = GrammarReadQuery.Query(new GrammarReadRequest(path, GrammarReadKind.lexical_entry, At: proposalId));
        var lexicon = LexiconFindCommand.Find(new LexiconFindRequest(path, At: proposalId));
        var group = GroupQueryCommand.Run(new GroupRequest(path, "suffix", Ending: "d", AsOf: proposalId));
        var at = GrammarReadQuery.ReadAtProposal(path, proposalId, _ => CommandOutcome<JsonObject>.Success(new JsonObject()));

        Assert.True(grammar.Succeeded, grammar.Refusal?.Message);
        Assert.True(lexicon.Succeeded, lexicon.Refusal?.Message);
        Assert.True(group.Succeeded, group.Refusal?.Message);
        Assert.True(at.Succeeded, at.Refusal?.Message);
        Assert.Equal("after Proposal " + proposalId, grammar.Value!.At);
        AssertScratchBuild(grammar.Value.AtLabel!);
        Assert.Equal("after Proposal " + proposalId, lexicon.Value!["at"]!.GetValue<string>());
        AssertScratchBuild(lexicon.Value["atLabel"]!.GetValue<string>());
        Assert.StartsWith("after Proposal ", group.Value!.ReadAt, StringComparison.Ordinal);
        AssertScratchBuild(group.Value.ReadAt);
        Assert.Equal("after Proposal " + proposalId, at.Value!["at"]!.GetValue<string>());
        AssertScratchBuild(at.Value["atLabel"]!.GetValue<string>());
    }

    [Fact]
    public void AnUnknownProposalRefusesInsteadOfFallingBackToATrialCopy()
    {
        var (path, proposalId, scratch, _) = ProjectWithAStaleTrialCopy();
        using var _ = scratch;
        var unknown = proposalId[..^1] + (proposalId[^1] == 'a' ? 'b' : 'a');

        var outcome = ProjectStoreCommand.Run<string>(path, Version, (database, project) =>
        {
            var resolved = TracedGrammar.Resolve(database, project, unknown);
            resolved.Value?.Dispose();
            return resolved.Succeeded ? CommandOutcome<string>.Success("resolved")
                : CommandOutcome<string>.Refused(resolved.Refusal!);
        });

        Assert.False(outcome.Succeeded);
        Assert.NotNull(GroupQueryCommand.Run(new GroupRequest(path, "suffix", Ending: "d", AsOf: unknown)).Refusal);
    }

    private static void AssertTracedAfterGrammar(FakeInvoker invoker, string decoy)
    {
        var request = Assert.Single(invoker.Requests).Request;
        var grammar = GrammarOf(request);
        Assert.NotEqual(decoy, grammar);
        Assert.DoesNotContain("trial-scratch", grammar, StringComparison.Ordinal);
    }
}
