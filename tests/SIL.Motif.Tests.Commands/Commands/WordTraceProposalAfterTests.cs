using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Pins <c>trace --proposal</c>: the word is traced on the grammar after the Proposal, and says so.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class WordTraceProposalAfterTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Marker = "zyxqword";
    private const string Version = "0.1.0";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SIL.Motif.WordTraceProposalAfterTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Answers by the grammar file it is given, with or without the Proposal's text.</summary>
    private sealed class GrammarReadingTracer : IPanGlossTracer
    {
        public List<string> Grammars { get; } = [];

        public Task<PanGlossTraceOutcome> TraceAsync(string grammarPath, string word, CancellationToken cancellationToken,
            TimeSpan? timeout = null)
        {
            Grammars.Add(grammarPath);
            var after = File.ReadAllText(grammarPath).Contains(Marker, StringComparison.Ordinal);
            var output = TraceEnvelope.Of(after ? "32+AFTER|sag+?d" : "32+BEFORE|sag+?d", null);
            return new PanGlossTracer(new FakeInvoker
            {
                Respond = _ => new PanGlossOutcome.Completed(output, string.Empty, TimeSpan.Zero),
            }).TraceAsync(grammarPath, word, cancellationToken, timeout);
        }
    }

    private (string Path, string ProposalId) ProjectWithAProposalThatAddsAWord()
    {
        Directory.CreateDirectory(_root);
        var path = pristine.CopyProjectFile();
        string ws;
        using (var cache = new FwDataProjectLoader().LoadScratchCache(path))
            ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        const string draft = "after-word";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Adds a word")).Succeeded);
        var input = JsonSerializer.Serialize(new
        {
            title = "After", ws,
            paragraphs = new[] { new { segments = new[] { new { text = Marker + ".", freeTranslation = "t", notes = Array.Empty<string>() } } } },
        });
        var staged = ProposalCommands.ComposeAuthorText(new(path, Version, draft, input));
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.True(DraftRationale.Write(path, Version, draft, "A text that adds a wordform.").Succeeded);
        var finalized = ProposalCommands.Finalize(new(path, Version, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        return (path, finalized.Value!.ProposalId);
    }

    [Fact]
    public void AProposalTraceRunsOnTheGrammarAfterTheProposalAndSaysSo()
    {
        var (path, proposalId) = ProjectWithAProposalThatAddsAWord();
        var tracer = new GrammarReadingTracer();

        var baseline = WordTraceQuery.Query(new WordTraceRequest(path, "sagd"), tracer, CancellationToken.None);
        var after = WordTraceQuery.Query(new WordTraceRequest(path, "sagd", proposalId), tracer, CancellationToken.None);

        Assert.True(baseline.Succeeded, baseline.Refusal?.Message);
        Assert.True(after.Succeeded, after.Refusal?.Message);
        Assert.Contains("BEFORE", baseline.Value!.DiagnosticJson);
        Assert.Contains("AFTER", after.Value!.DiagnosticJson);
        Assert.DoesNotContain("BEFORE", after.Value.DiagnosticJson);
        Assert.Null(baseline.Value.Subject);
        Assert.Equal("after Proposal " + proposalId, after.Value.Subject!.TracedAgainst);
        Assert.Contains("scratch build", after.Value.Subject.BuiltFrom, StringComparison.Ordinal);
        Assert.DoesNotContain("Recorded baseline evidence", after.Value.Provenance!.Warning, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("baseline", after.Value.Before!.TracedAgainst);
        Assert.False(Directory.Exists(Path.GetDirectoryName(tracer.Grammars[^2])), "the scratch build is deleted after the trace");
    }

    [Fact]
    public void AProposalThatIsNotInTheStoreRefusesAndShowsNoBaselineEvidence()
    {
        var (path, _) = ProjectWithAProposalThatAddsAWord();
        var tracer = new GrammarReadingTracer();

        var outcome = WordTraceQuery.Query(
            new WordTraceRequest(path, "sagd", "proposal/does-not-exist"), tracer, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Empty(tracer.Grammars);
    }

    [Theory]
    [InlineData(TrialFreshness.Current, true)]
    [InlineData(TrialFreshness.ParserChanged, true)]
    [InlineData(TrialFreshness.ProposalChanged, false)]
    [InlineData(TrialFreshness.BaselineMoved, false)]
    [InlineData(TrialFreshness.Unknown, true)]
    [InlineData(TrialFreshness.Incomplete, false)]
    public void OnlyATrialThatStillDescribesTheProposalSuppliesTheCopy(TrialFreshness freshness, bool usable) =>
        Assert.Equal(usable, ProposalAfterGrammar.TrialCopyDescribesProposal(freshness));
}
