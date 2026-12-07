using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Parsimony;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Each reader that takes its words from the default Selection drops an excluded Text's word in its own output (#1332):
/// Parsimony, timing, review capture, the grammar check, and a Trial's declared words stay measured.
/// </summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class ExcludedTextsEachConsumerTests : IDisposable
{
    private const string ExtraForm = "mobilesandy";
    private static readonly SelectionParsingLimits Limits = new(ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null);
    private readonly WalkthroughProject _project;
    private readonly string _parser;
    private readonly Guid _extraText;

    public ExcludedTextsEachConsumerTests(PristineProjectFixture pristine)
    {
        var extra = Guid.Empty;
        _project = new WalkthroughProject(pristine,
            configure: (cache, _, _) => extra = SeededProject.SeedExtraText(cache, "Extra Text", ExtraForm));
        _extraText = extra;
        _parser = FakeParser.CopyRecordingInvocations(Path.Combine(_project.ManagedRoot, "parser"));
    }

    public void Dispose() => _project.Dispose();

    private void CaptureBaseline() =>
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_project.FwDataPath), _project.ManagedRoot).Succeeded);

    private void SetDefault(params Guid[] excluded)
    {
        var revision = SelectionCommands.ReadDefault(new ReadDefaultSelectionRequest(_project.FwDataPath)).Value?.Selection?.Revision;
        var saved = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(_project.FwDataPath, "Default",
            excluded.Length == 0 ? [_project.TextId, _extraText] : [], [],
            SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), revision) { ExcludedTextIds = excluded });
        Assert.True(saved.Succeeded, saved.Refusal?.Message);
    }

    [Fact]
    public void AParsimonyReportFreezesTheDefaultSelectionWithoutTheExcludedTextsWord()
    {
        CaptureBaseline();
        SetDefault(_extraText);

        var queued = ParsimonyCommands.Enqueue(new EnqueueParsimonyReportRequest(_project.FwDataPath, "1.0", "P-adhoc-duplicate"));

        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        var input = JsonSerializer.Deserialize<ParsimonyJobInput>(new JobRepository(database).Get(queued.Value!.JobId)!.InputJson,
            MotifJson.CreateOptions())!;
        var selection = input.ScopeBinding!.Selection!;
        Assert.Equal([_project.TextId], selection.TextIds);
        Assert.Contains(SeededProject.AnalysedWordForm, selection.ResolvedWords);
        Assert.DoesNotContain(ExtraForm, selection.ResolvedWords);
    }

    [Fact]
    public void TimingOfTheDefaultSelectionLeavesTheExcludedTextsWordOut()
    {
        CaptureBaseline();
        SetDefault();
        var assessed = TrialBaselines.Assess(_project.FwDataPath, [SeededProject.AnalysedWordForm, ExtraForm],
            _project.ManagedRoot, _parser, CancellationToken.None);
        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
        var assessmentId = assessed.Value!.AssessmentIds[0];
        var request = new TimingRequest(_project.FwDataPath, assessmentId, "Default");

        var everyText = TimingCommand.Timing(request);
        SetDefault(_extraText);
        var excluded = TimingCommand.Timing(request);

        Assert.True(everyText.Succeeded, everyText.Refusal?.Message);
        Assert.True(excluded.Succeeded, excluded.Refusal?.Message);
        Assert.Equal(2, everyText.Value!.WordCount);
        Assert.Equal(1, excluded.Value!.WordCount);
        Assert.DoesNotContain(excluded.Value.SlowestWords, word => word.Word == ExtraForm);
    }

    [Fact]
    public void ReviewCaptureOfTheDefaultSelectionDropsTheExcludedTextsWordButKeepsADeclaredOne()
    {
        CaptureBaseline();
        SetDefault(_extraText);
        var draft = ProposalCommands.New(new NewDraftRequest(_project.FwDataPath, "1.0", "excluded-capture", null));
        Assert.True(draft.Succeeded, draft.Refusal?.Message);
        var request = new EnqueueTrialRequest(_project.FwDataPath, "1.0", draft.Value!.ProposalId);
        var plain = JobCommands.FreezeTrialProposal(request);
        var declared = JobCommands.FreezeTrialProposal(request with { ExpectedLosses = [ExtraForm] });

        var capturedPlain = ReviewTrialCapture.Capture(plain.Value!, null, null);
        var capturedDeclared = ReviewTrialCapture.Capture(declared.Value!, null, null);

        Assert.True(capturedPlain.Succeeded, capturedPlain.Refusal?.Message);
        Assert.Contains(SeededProject.AnalysedWordForm, capturedPlain.Value!.Words!);
        Assert.DoesNotContain(ExtraForm, capturedPlain.Value.Words!);
        Assert.True(capturedDeclared.Succeeded, capturedDeclared.Refusal?.Message);
        Assert.Contains(ExtraForm, capturedDeclared.Value!.Words!);
    }

    [Fact]
    public void TheGrammarCheckDigestsTheSelectionWithoutTheExcludedText()
    {
        CaptureBaseline();
        SetDefault(_extraText);
        var excluded = GrammarCheckQuery.Query(new GrammarCheckRequest(_project.FwDataPath), _parser);
        SetDefault();
        var all = GrammarCheckQuery.Query(new GrammarCheckRequest(_project.FwDataPath), _parser);

        Assert.True(excluded.Succeeded, excluded.Refusal?.Message);
        Assert.True(all.Succeeded, all.Refusal?.Message);
        Assert.NotEqual(excluded.Value!.Provenance!.SelectionSha256, all.Value!.Provenance!.SelectionSha256);
    }
}
