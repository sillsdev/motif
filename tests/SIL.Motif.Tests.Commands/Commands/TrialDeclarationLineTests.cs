using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Declaration lines that name nothing, judged before a Trial parses.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class TrialDeclarationLineTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Version = "0.1.0";
    private readonly string _root = MachineScope.UniqueScratch("motif-declaration-lines-");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void EveryBadLineIsRefusedAtOnceAndNothingIsParsed()
    {
        var path = pristine.CopyProjectFile();
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root).Succeeded);
        var draft = ProposalCommands.New(new(path, Version, "lines", "Nothing"), TestActors.Person);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "parser"));
        var allomorph = pristine.Seed.FirstLexemeFormId;
        var motifId = CanonicalId.FromGuid(allomorph).Value;
        var unknown = CanonicalId.Mint().Value;

        var trial = TrialWorkflow.Enqueue(new EnqueueTrialRequest(path, Version, draft.Value!.ProposalId)
        {
            ExpectedLostReadings =
            [
                "@allomorph:" + allomorph + "\tintended",
                "@allomorph:" + motifId + "\tintended",
                "@msa:nonsense\tintended",
                "@entry:" + unknown + "\tintended",
                "allomorph:" + motifId + "\tintended",
                "@msa:" + motifId + "\tintended",
                "no reason given",
            ],
            ExpectedLosses = ["sag\t" + allomorph],
        }, _root, parser, CancellationToken.None);

        Assert.False(trial.Succeeded);
        var message = trial.Refusal!.Message;
        Assert.Equal(RefusalCodes.TrialDeclarationLinesInvalid, trial.Refusal.Code);
        Assert.Contains("7 declaration lines", message, StringComparison.Ordinal);
        Assert.Contains("expect_lost_reading line 1:", message, StringComparison.Ordinal);
        Assert.Contains("@allomorph:" + motifId, message, StringComparison.Ordinal);
        Assert.DoesNotContain("expect_lost_reading line 2:", message, StringComparison.Ordinal);
        foreach (var line in new[] { 3, 4, 5, 6, 7 })
            Assert.Contains($"expect_lost_reading line {line}:", message, StringComparison.Ordinal);
        Assert.Contains("expect_loss line 1:", message, StringComparison.Ordinal);
        Assert.Empty(FakeParser.Invocations(parser));
        using var database = ProjectMotifDatabase.Open(path);
        Assert.Empty(new JobRepository(database).ListByProjectAndKind(
            SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(
                new SIL.Motif.Contract.Projects.ProjectLocator(path, Path.GetFileNameWithoutExtension(path))),
            JobCommands.TrialKind));
    }

    [Fact]
    public void AFileLineIsNamedByTheNumberAnEditorShows()
    {
        var path = pristine.CopyProjectFile();
        var draft = ProposalCommands.New(new(path, Version, "files", "Nothing"), TestActors.Person);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "files"));
        var lossFile = Path.Combine(_root, "loss.tsv");
        Directory.CreateDirectory(_root);
        File.WriteAllText(lossFile, "word\tanalysisId\n\nsag\t" + pristine.Seed.FirstLexemeFormId + "\n");

        var trial = TrialWorkflow.Enqueue(new EnqueueTrialRequest(path, Version, draft.Value!.ProposalId)
        {
            Declarations = new("--expect-loss loss.tsv",
                SIL.Motif.Commands.Assess.WordListFile.ReadLossLines(lossFile).Value,
                "--expect-lost-reading lost.tsv", ["", "@msa:nonsense\tintended", "", "talked"]),
        }, _root, parser, CancellationToken.None);

        var message = trial.Refusal!.Message;
        Assert.Contains("--expect-loss loss.tsv line 3:", message, StringComparison.Ordinal);
        Assert.Contains("--expect-lost-reading lost.tsv line 2:", message, StringComparison.Ordinal);
        Assert.Contains("--expect-lost-reading lost.tsv line 4:", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMistypedIdInTheSecondColumnIsNotTakenForAReason(bool fromFile)
    {
        var path = pristine.CopyProjectFile();
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root).Succeeded);
        var draft = ProposalCommands.New(new(path, Version, "second", "Nothing"), TestActors.Person);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "second"));
        var motifId = CanonicalId.FromGuid(pristine.Seed.FirstLexemeFormId).Value;
        string[] mistyped =
        [
            motifId,
            "0123456789abcdef",
            new string('a', 40),
            "sha256:0123456789ab",
            "@allomorph:" + motifId,
            "msa:" + motifId,
        ];
        string[] reasons =
        [
            "the old reading was wrong", "counterrevolutionaries", "retired", "deadbeef", "entry: merged away",
            "msa:changed",
        ];
        string[] lines = [.. mistyped.Concat(reasons).Select(second => "sag\t" + second)];
        var lossFile = Path.Combine(_root, "second.tsv");
        File.WriteAllText(lossFile, string.Join('\n', lines) + "\n");
        var request = new EnqueueTrialRequest(path, Version, draft.Value!.ProposalId);

        var trial = TrialWorkflow.Enqueue(fromFile
            ? request with
            {
                Declarations = new("expect_loss",
                    SIL.Motif.Commands.Assess.WordListFile.ReadLossLines(lossFile).Value, null, null),
            }
            : request with { ExpectedLosses = lines }, _root, parser, CancellationToken.None);

        var message = trial.Refusal!.Message;
        Assert.Equal(RefusalCodes.TrialDeclarationLinesInvalid, trial.Refusal.Code);
        Assert.StartsWith($"{mistyped.Length} declaration lines ", message, StringComparison.Ordinal);
        for (var line = 1; line <= mistyped.Length; line++)
            Assert.Contains($"expect_loss line {line}:", message, StringComparison.Ordinal);
    }

    [Fact]
    public void AListOfManyBadLinesIsCutAndCounted()
    {
        var path = pristine.CopyProjectFile();
        var draft = ProposalCommands.New(new(path, Version, "many", "Nothing"), TestActors.Person);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "many"));

        var trial = TrialWorkflow.Enqueue(new EnqueueTrialRequest(path, Version, draft.Value!.ProposalId)
        {
            ExpectedLostReadings = Enumerable.Range(0, 30).Select(_ => "@msa:nonsense\tintended").ToArray(),
        }, _root, parser, CancellationToken.None);

        Assert.Equal(RefusalCodes.TrialDeclarationLinesInvalid, trial.Refusal?.Code);
        Assert.Contains("30 declaration lines", trial.Refusal!.Message, StringComparison.Ordinal);
        Assert.Contains("line 20:", trial.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("line 21:", trial.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("10 more", trial.Refusal.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HeadedWordReasonFilesRefuseIdsInTheReasonColumn(bool fromFile)
    {
        var path = pristine.CopyProjectFile();
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root).Succeeded);
        var draft = ProposalCommands.New(new(path, Version, "hdr-reason", "Nothing"), TestActors.Person);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "hdr-reason"));
        var motifId = CanonicalId.FromGuid(pristine.Seed.FirstLexemeFormId).Value;
        string[] lines =
        [
            "word\treason",
            "sag\t@allomorph:" + motifId,
            "kolo\tmsa:" + motifId,
            "muna\t0123456789abcdef",
            "pata\t" + motifId,
            "telo\tretired",
            "lima\tentry: merged away",
        ];
        var lossFile = Path.Combine(_root, "hdr-reason.tsv");
        File.WriteAllText(lossFile, string.Join('\n', lines) + "\n");
        var request = new EnqueueTrialRequest(path, Version, draft.Value!.ProposalId);

        var trial = TrialWorkflow.Enqueue(fromFile
            ? request with
            {
                Declarations = new("expect_loss",
                    SIL.Motif.Commands.Assess.WordListFile.ReadLossLines(lossFile).Value, null, null),
            }
            : request with { ExpectedLosses = lines }, _root, parser, CancellationToken.None);

        Assert.Equal(RefusalCodes.TrialDeclarationLinesInvalid, trial.Refusal?.Code);
        var message = trial.Refusal!.Message;
        Assert.StartsWith("4 declaration lines ", message, StringComparison.Ordinal);
        foreach (var line in new[] { 2, 3, 4, 5 })
            Assert.Contains($"expect_loss line {line}:", message, StringComparison.Ordinal);
        Assert.DoesNotContain("expect_loss line 6:", message, StringComparison.Ordinal);
        Assert.DoesNotContain("expect_loss line 7:", message, StringComparison.Ordinal);
    }

    [Fact]
    public void SharedLossLineTableGivesTheSameAnswerInTrialRefreshAndQueryWords()
    {
        var path = pristine.CopyProjectFile();
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root).Succeeded);
        var draft = ProposalCommands.New(new(path, Version, "parity", "Nothing"), TestActors.Person);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "parity"));
        var formId = pristine.Seed.FirstLexemeFormId;
        var motifId = CanonicalId.FromGuid(formId).Value;
        (string Label, string[] Lines, bool ExpectAccepted)[] cases =
        [
            ("bare-motif-id", ["sag\t" + motifId], false),
            ("headed-bare-motif-id", ["word\treason", "sag\t" + motifId], false),
            ("headed-marked-allomorph", ["word\treason", "sag\t@allomorph:" + motifId], false),
            ("headed-marked-msa", ["word\treason", "sag\tmsa:" + motifId], false),
            ("headed-16-hex", ["word\treason", "sag\t0123456789abcdef"], false),
            ("guid", ["sag\t" + formId], false),
            ("truncated-sha256", ["sag\tsha256:0123456789ab"], false),
            ("hex-40", ["sag\t" + new string('a', 40)], false),
            ("valid-prose", ["sag\tthe old reading was wrong"], true),
            ("valid-long-word", ["sag\tcounterrevolutionaries"], true),
            ("valid-short-word", ["sag\tretired"], true),
            ("valid-hex-word", ["sag\tdeadbeef"], true),
            ("valid-entry-prose", ["sag\tentry: merged away"], true),
            ("valid-msa-prose", ["sag\tmsa:changed"], true),
            ("headed-valid-prose", ["word\treason", "sag\tretired"], true),
        ];
        Directory.CreateDirectory(_root);
        foreach (var (label, lines, expectAccepted) in cases)
        {
            var lossFile = Path.Combine(_root, label + ".tsv");
            File.WriteAllText(lossFile, string.Join('\n', lines) + "\n");

            var trial = TrialWorkflow.Enqueue(new EnqueueTrialRequest(path, Version, draft.Value!.ProposalId)
            {
                Declarations = new("expect_loss",
                    SIL.Motif.Commands.Assess.WordListFile.ReadLossLines(lossFile).Value, null, null),
            }, _root, parser, CancellationToken.None);
            var trialAccepted = trial.Refusal?.Code != RefusalCodes.TrialDeclarationLinesInvalid;

            var refresh = SIL.Motif.Commands.Review.ProposalTrialReads.Run(new ProposalTrialRequest(
                path, draft.Value.ProposalId, RefreshReport: true, ExpectLoss: lossFile), TestActors.Person, parser);
            var refreshAccepted = refresh.Refusal?.Code != RefusalCodes.AssessWordsFileBadRow;

            var (declared, problem, queryRefusal) =
                SIL.Motif.Commands.Review.DeclaredReadingChanges.Read(lossFile, null, null, path);
            var queryAccepted = declared is not null && problem is null && queryRefusal is null;

            Assert.True(trialAccepted == expectAccepted, $"{label}: Trial got {trialAccepted} ({trial.Refusal?.Code}: {trial.Refusal?.Message})");
            Assert.True(refreshAccepted == expectAccepted, $"{label}: Refresh got {refreshAccepted} ({refresh.Refusal?.Code}: {refresh.Refusal?.Message})");
            Assert.True(queryAccepted == expectAccepted, $"{label}: Query got {queryAccepted} ({queryRefusal?.Code}: {queryRefusal?.Message ?? problem})");
        }
    }
}
