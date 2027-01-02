using SIL.Motif.Host.Platform;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Assess;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.LcmUtils;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.DomainServices;
using SIL.Motif.Host.Gdr;
using SIL.LCModel.Infrastructure;
using SIL.LCModel.Core.Text;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// The trap ADR 0020's Trial amendment names, driven through the real <c>apply</c> verb on a real project:
/// applying promotes the Proposal's candidate Assessment to current, and a sweep of the Proposal's own
/// working Assessments must not take the promoted one with it. Also covers regression gating (ADR 0020
/// decision 5), including the default refusal and an explicit forced Apply.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class ApplyPromotionGatingAndSweepTests
    : ApplyPromotionGatingFixtureBase, IClassFixture<ApplyPromotionGatingAndSweepTests.SharedApplyPromotionFixture>
{
    private const string SharedPlainGloss = "shared plain gloss";
    private const string SharedGatedGloss = "shared gated gloss";

    private readonly PristineProjectFixture _pristine;
    private readonly SharedApplyPromotionFixture _shared;

    public ApplyPromotionGatingAndSweepTests(
        PristineProjectFixture pristine,
        SharedApplyPromotionFixture shared) : base(pristine.Seed, shared.WorkFwDataPath)
    {
        _pristine = pristine;
        _shared = shared;
    }

    public sealed class SharedApplyPromotionFixture : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-apply-promotion-shared-");
        private readonly string _workDir;
        private readonly string _workStorePath;
        private sealed record SnapshotEntry(
            string SnapshotDir,
            string? BaselineTargetDir,
            string? BaselineFwDataPath,
            object? State);

        private readonly Dictionary<string, SnapshotEntry> _snapshots = new(StringComparer.Ordinal);

        public string WorkFwDataPath { get; }

        public SharedApplyPromotionFixture()
        {
            _workDir = Path.Combine(_root, "work");
            WorkFwDataPath = Path.Combine(_workDir, NewLangProjFixture.ProjectName + ".fwdata");
            var locator = new ProjectLocator(Path.GetFullPath(WorkFwDataPath),
                Path.GetFileNameWithoutExtension(WorkFwDataPath));
            _workStorePath = ProjectDatabaseCatalog.DatabasePathFor(locator);
        }

        internal T RestoreOrBuild<T>(
            string templateKey,
            PristineProjectFixture pristine,
            Func<T> build,
            string? baseTemplateKey = null)
        {
            if (_snapshots.TryGetValue(templateKey, out var cached))
            {
                RestoreSnapshot(cached);
                return (T)cached.State!;
            }

            if (baseTemplateKey is not null)
                RestoreSnapshot(_snapshots[baseTemplateKey]);
            else
                PrepareCleanWorkDir(pristine);

            var state = build();
            var snapshotDir = Path.Combine(_root, templateKey + "-snapshot");
            var (baselineTargetDir, baselineFwDataPath) = SnapshotWorkDirAtomic(snapshotDir);
            _snapshots[templateKey] = new SnapshotEntry(snapshotDir, baselineTargetDir, baselineFwDataPath, state);
            return state;
        }

        private void PrepareCleanWorkDir(PristineProjectFixture pristine)
        {
            StoreFiles.Quiesce(_workStorePath);
            if (Directory.Exists(_workDir))
            {
                StoreFiles.DeleteOrphanSidecars(_workStorePath);
                Directory.Delete(_workDir, recursive: true);
            }
            var copiedPath = pristine.CopyProjectFile();
            CopyDirectory(Path.GetDirectoryName(copiedPath)!, _workDir);
        }

        private (string? BaselineTargetDir, string? BaselineFwDataPath) SnapshotWorkDirAtomic(string targetDir)
        {
            string? baselineTargetDir = null;
            string? baselineFwDataPath = null;
            if (File.Exists(_workStorePath))
            {
                var locator = new ProjectLocator(Path.GetFullPath(WorkFwDataPath),
                    Path.GetFileNameWithoutExtension(WorkFwDataPath));
                using var database = ProjectMotifDatabase.Open(WorkFwDataPath);
                var current = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(locator));
                if (current is not null)
                {
                    baselineFwDataPath = current.FwDataPath;
                    baselineTargetDir = Path.GetDirectoryName(current.FwDataPath);
                }
            }

            StoreFiles.Quiesce(_workStorePath);
            if (File.Exists(_workStorePath))
                MotifDatabase.CheckpointHeldExclusively(_workStorePath);

            var stagingDir = targetDir + ".staging";
            try
            {
                if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true);
                CopyDirectory(_workDir, Path.Combine(stagingDir, "work"));
                if (baselineTargetDir is not null && Directory.Exists(baselineTargetDir))
                    CopyDirectory(baselineTargetDir, Path.Combine(stagingDir, "baseline"));
                if (Directory.Exists(targetDir)) Directory.Delete(targetDir, recursive: true);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); }
                catch { /* best effort cleanup of failed snapshot staging */ }
                throw;
            }
            return (baselineTargetDir, baselineFwDataPath);
        }

        private void RestoreSnapshot(SnapshotEntry entry)
        {
            StoreFiles.Quiesce(_workStorePath);
            if (Directory.Exists(_workDir))
            {
                StoreFiles.DeleteOrphanSidecars(_workStorePath);
                Directory.Delete(_workDir, recursive: true);
            }
            CopyDirectory(Path.Combine(entry.SnapshotDir, "work"), _workDir);
            StoreFiles.DeleteOrphanSidecars(_workStorePath);

            var baselineSnapshotDir = Path.Combine(entry.SnapshotDir, "baseline");
            if (entry.BaselineTargetDir is not null &&
                entry.BaselineFwDataPath is not null &&
                Directory.Exists(baselineSnapshotDir) &&
                !File.Exists(entry.BaselineFwDataPath))
            {
                var stagingDir = entry.BaselineTargetDir + ".restore-staging-" + Guid.NewGuid().ToString("N");
                try
                {
                    CopyDirectory(baselineSnapshotDir, stagingDir);
                    if (Directory.Exists(entry.BaselineTargetDir))
                        Directory.Delete(entry.BaselineTargetDir, recursive: true);
                    Directory.CreateDirectory(Path.GetDirectoryName(entry.BaselineTargetDir)!);
                    Directory.Move(stagingDir, entry.BaselineTargetDir);
                }
                catch
                {
                    try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); }
                    catch { /* best effort cleanup of failed baseline restore staging */ }
                    throw;
                }
            }
        }

        private static void CopyDirectory(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (var directory in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destDir, Path.GetRelativePath(sourceDir, directory)));
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
                var destination = Path.Combine(destDir, Path.GetRelativePath(sourceDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }
        }

        public void Dispose()
        {
            try { StoreFiles.Quiesce(_workStorePath); }
            catch { /* best effort quiesce during test fixture cleanup */ }
            try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
            catch { /* best effort cleanup of test scratch */ }
        }
    }

    private string UsePlainTrial() =>
        _shared.RestoreOrBuild("plain-trial", _pristine, () =>
            FinalizeAndTrial("shared-plain", SharedPlainGloss));

    private string UsePlainMeasured()
    {
        var proposalId = UsePlainTrial();
        return _shared.RestoreOrBuild("plain-measured", _pristine, () =>
        {
            RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
            return proposalId;
        }, baseTemplateKey: "plain-trial");
    }

    private (string ProposalId, string PreviousId) UseRegressionGated()
    {
        var proposalId = UsePlainTrial();
        return _shared.RestoreOrBuild("regression-gated", _pristine, () =>
        {
            WriteConfiguration(gateOnRegression: true);
            var previousId = PromotePrevious(("alpha", true));
            return (proposalId, previousId);
        }, baseTemplateKey: "plain-trial");
    }

    private string UseGatedTrial() =>
        _shared.RestoreOrBuild("gated-trial", _pristine, () =>
        {
            WriteGateConfiguration();
            return FinalizeAndTrial("shared-gated", SharedGatedGloss);
        });

    private string UseGatedMeasured()
    {
        var proposalId = UseGatedTrial();
        return _shared.RestoreOrBuild("gated-measured", _pristine, () =>
        {
            RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
            return proposalId;
        }, baseTemplateKey: "gated-trial");
    }

    private string UseGatedGreen()
    {
        var proposalId = UseGatedMeasured();
        return _shared.RestoreOrBuild("gated-green", _pristine, () =>
        {
            RecordGate(proposalId, "green");
            return proposalId;
        }, baseTemplateKey: "gated-measured");
    }

    private void UseGuideBase() =>
        _shared.RestoreOrBuild("guide-base", _pristine, () =>
        {
            var loader = new FwDataProjectLoader();
            using (var cacheLease = ProjectApplyLease.TryAcquire(_fwDataPath)!)
            using (var cache = loader.LoadCacheForWrite(_fwDataPath, cacheLease))
            {
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    foreach (var name in new[] { "Heading 3", "Bulleted List" })
                    {
                        var style = cache.ServiceLocator.GetInstance<IStStyleFactory>().Create();
                        cache.LangProject.StylesOC.Add(style);
                        style.Name = name;
                        style.Type = StyleType.kstParagraph;
                    }
                });
                loader.Save(cache);
            }
            Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath)).Succeeded);
            return true;
        });

    private (string ProposalId, Guid WordformId) UseMisspellingMeasured() =>
        _shared.RestoreOrBuild("misspelling-measured", _pristine, () =>
        {
            var wordformGuid = CreateWordform("motifmisspelt");
            WriteGateConfiguration();
            var wordform = CanonicalId.FromGuid(wordformGuid).Value;
            var proposalId = FinalizeAndTrial("autonomous-spelling-gate", draft => Assert.True(
                ProposalCommands.ComposeEditAnalysisDecision(new(_fwDataPath, ProductVersion, draft, JsonSerializer.Serialize(new
                {
                    decision = "misspelled", wordform,
                    intendedForm = new { form = "motifmisspelled", writingSystem = NewLangProjFixture.VernacularTag },
                })), TestActors.Person).Succeeded));
            RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
            return (proposalId, wordformGuid);
        });

    [Fact]
    public void ApplyWithPurgeOnDefault_PromotesTheCandidate_AndTheProposalsOtherAssessmentsAreGone()
    {
        var proposalId = UsePlainTrial();
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        using var parserScope = UseFixedDigestParser(out var parserPath);
        var (candidateId, coverageId) = RecordVerifiedAssessmentPair(proposalId, intentDigest, parserPath, ("alpha", true));
        var scratchId = RecordAssessment(proposalId, intentDigest, "Coverage", ("alpha", true));

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));
        Assert.True(result.Succeeded);

        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var assessments = new AssessmentRepository(database);
        // Asserted after the sweep already ran: the promoted candidate and its bound Coverage survive by identity.
        Assert.Equal(candidateId, assessments.GetCurrent()!.AssessmentId);
        Assert.Equal(candidateId, assessments.Get(candidateId).AssessmentId);
        Assert.Throws<KeyNotFoundException>(() => assessments.Get(scratchId));
        var remaining = assessments.ListByProposal(CanonicalId.Parse(proposalId));
        Assert.Equal(new[] { candidateId, coverageId }.OrderBy(id => id, StringComparer.Ordinal),
            remaining.Select(record => record.AssessmentId).OrderBy(id => id, StringComparer.Ordinal));
    }

    private ApplyProposalRequest APersonsApply(string proposalId) => new(_fwDataPath, proposalId, null, TestActors.Person,
        new ApplyAttribution("Review confirmed"), NoTrial: true);

    private string? ReceiptValue(string proposalId, string path)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT json_extract(ReceiptJson, $path) FROM Receipts WHERE ProposalId = $id;";
        command.Parameters.AddWithValue("$id", proposalId);
        command.Parameters.AddWithValue("$path", path);
        return command.ExecuteScalar() as string;
    }

    [Fact]
    public void APersonsApplyIsHeldByTheDeclaredGateAndSaysWhatIsHeldAndHowToGoOn()
    {
        var proposalId = UseGatedMeasured();
        RecordGate(proposalId, "loss");

        var held = PendingChangesWorkflow.Apply(APersonsApply(proposalId));

        Assert.Equal("apply.trial-gate", held.Refusal?.Code);
        var message = held.Refusal!.Message;
        Assert.Contains("2 word(s) would lose their analysis or a confirmed reading: alpha, beta", message, StringComparison.Ordinal);
        Assert.Contains("--refresh-report", message, StringComparison.Ordinal);
        Assert.Contains("motif apply --proposal " + proposalId, message, StringComparison.Ordinal);
        Assert.Contains("--force does not cover", message, StringComparison.Ordinal);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Theory]
    [InlineData("loss", "apply.trial-gate")]
    [InlineData(null, "apply.trial-missing")]
    public void AForcedApplyOverAHoldRecordsWhatItOverrodeAndShowsItAfterwards(string? gate, string overridden)
    {
        using var parser = SIL.Motif.Contract.Settings.AmbientEnvironment.Push(new Dictionary<string, string?>
            { [PanGlossExecutable.PathVariable] = FakeParser.ExecutablePath });
        var proposalId = UseGatedTrial();
        if (gate is not null) RecordGate(proposalId, gate);

        var forced = PendingChangesWorkflow.Apply(APersonsApply(proposalId) with { NoTrial = false, Force = true });

        Assert.True(forced.Succeeded, forced.Refusal?.Message);
        var reasons = ReceiptValue(proposalId, "$.forced.reasons");
        Assert.Contains(overridden, reasons, StringComparison.Ordinal);
        Assert.DoesNotContain("nothing was applied", reasons, StringComparison.Ordinal);
        if (gate == "loss")
            Assert.Contains("2 word(s) would lose their analysis or a confirmed reading: alpha, beta", reasons,
                StringComparison.Ordinal);
        var shown = SIL.Motif.Commands.Review.ProposalTrialReads.Run(
            new ProposalTrialRequest(_fwDataPath, proposalId), TestActors.Person);
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Contains(overridden, shown.Value!.Json, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutADeclaredGateAPersonAppliesAsBeforeAndNothingIsRecordedAsForced()
    {
        var proposalId = UsePlainMeasured();

        var applied = PendingChangesWorkflow.Apply(APersonsApply(proposalId));

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.Null(ReceiptValue(proposalId, "$.forced"));
        Assert.Null(ReceiptValue(proposalId, "$.TrialGateWaiver"));
    }

    [Fact]
    public void AHoldTooLongForTheReceiptKeepsItsCountAndSaysHowManyWordsItLeftOut()
    {
        var words = Enumerable.Range(0, 12).Select(index => new string((char)('a' + index), 150)).ToArray();

        var text = AutonomousTrialGate.Describe(new TrialHold(TrialHoldKind.OpenWords, 30, words, "Remedy.", null), 1000);

        Assert.True(text.Length <= 1000, text);
        Assert.StartsWith("30 approved or gold word(s) have no reading: " + words[0], text, StringComparison.Ordinal);
        Assert.EndsWith(words[5] + " and 24 more", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("failed-latest")]
    [InlineData("cancelled-latest")]
    [InlineData("not-measured")]
    [InlineData("interrupted")]
    public void ATrialThatDidNotMeasureEverythingCannotBeForced(string scenario)
    {
        using var parser = SIL.Motif.Contract.Settings.AmbientEnvironment.Push(new Dictionary<string, string?>
            { [PanGlossExecutable.PathVariable] = FakeParser.ExecutablePath });
        var proposalId = UseGatedTrial();
        RecordGate(proposalId, scenario);

        var forced = PendingChangesWorkflow.Apply(APersonsApply(proposalId) with { NoTrial = false, Force = true });

        Assert.Equal("apply.trial-gate", forced.Refusal?.Code);
        Assert.Contains("--force does not", forced.Refusal!.Message, StringComparison.Ordinal);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void AWordStoppedAtALimitCountsAsMeasuredAndCanBeForced()
    {
        using var parser = SIL.Motif.Contract.Settings.AmbientEnvironment.Push(new Dictionary<string, string?>
            { [PanGlossExecutable.PathVariable] = FakeParser.ExecutablePath });
        var proposalId = UseGatedTrial();
        RecordGate(proposalId, "unmeasured");

        var forced = PendingChangesWorkflow.Apply(APersonsApply(proposalId) with { NoTrial = false, Force = true });

        Assert.True(forced.Succeeded, forced.Refusal?.Message);
        Assert.Contains("stopped before they finished", ReceiptValue(proposalId, "$.forced.reasons"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AWordStoppedBeforeAndAfterThatTheGateDoesNotJudgeStopsApplyAsTheTrialAnswerSays(bool agent)
    {
        var proposalId = UseGatedTrial();
        var jobId = RecordCorrectnessTrialWithCappedWord(proposalId, "memory-capped", cappedBefore: true,
            startTimeExpectedCapped: null, outsideWord: "gamma");

        var refused = PendingChangesWorkflow.Apply(AnApply(proposalId, agent));

        Assert.Equal("apply.not-ready", refused.Refusal?.Code);
        Assert.Contains("\"gamma\"", refused.Refusal!.Message, StringComparison.Ordinal);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
        var shown = CliInProcess.Run(Path.GetDirectoryName(_fwDataPath)!, null, false,
            "proposal", "trial", "--project", _fwDataPath, proposalId, "--job", jobId, "--json");
        Assert.True(shown.ExitCode == 0, shown.Output + shown.Error);
        Assert.Contains("Apply will refuse", shown.Output, StringComparison.Ordinal);
        Assert.Contains("--expect-capped", shown.Output, StringComparison.Ordinal);
        if (agent) return;
        var forced = PendingChangesWorkflow.Apply(APersonsApply(proposalId) with { NoTrial = false, Force = true });
        Assert.True(forced.Succeeded, forced.Refusal?.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheCommandTheRefusalAndTheTrialAnswerPrintRunsAsPrintedAndApplyThenPasses(bool agent)
    {
        var proposalId = UseGatedTrial();
        var jobId = RecordCorrectnessTrialWithCappedWord(proposalId, "memory-capped", cappedBefore: true,
            startTimeExpectedCapped: null, outsideWord: "gamma");

        var refused = PendingChangesWorkflow.Apply(AnApply(proposalId, agent));

        var printed = PrintedDeclaration(refused.Refusal!.Message);
        var line = (string?)JsonNode.Parse(ShownTrial(proposalId, jobId))!["applyWillRefuse"];
        Assert.Equal(printed, PrintedDeclaration(line!));
        var cappedFile = Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "expect-capped-printed.txt");
        File.WriteAllText(cappedFile, "gamma\n");
        var refresh = CliInProcess.RunCommandLine(Path.GetDirectoryName(_fwDataPath)!, null, false,
            printed.Replace("<file>", "\"" + cappedFile + "\"", StringComparison.Ordinal));
        Assert.True(refresh.ExitCode == 0, refresh.Output + refresh.Error);
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
        {
            var latest = new ReviewReportRepository(database).ReadLatestForTrial(jobId)!.Value.ReportId;
            PinReportParser(database, new ReviewReportId(latest), "green");
        }

        var applied = PendingChangesWorkflow.Apply(AnApply(proposalId, agent));

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
    }

    // The command between backticks that declares a stop, without the program name.
    private static string PrintedDeclaration(string text)
    {
        var command = System.Text.RegularExpressions.Regex.Match(text, "`motif (proposal trial [^`]*--expect-capped <file>)`");
        Assert.True(command.Success, text);
        return command.Groups[1].Value;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AStoppedWordOutsideTheGateSetsPassesOnceItIsDeclared(bool agent)
    {
        var proposalId = UseGatedTrial();
        RecordCorrectnessTrialWithCappedWord(proposalId, "memory-capped", cappedBefore: true,
            startTimeExpectedCapped: ["gamma"], outsideWord: "gamma");

        var applied = PendingChangesWorkflow.Apply(AnApply(proposalId, agent));

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnApprovedWordOutsideTheGateSetsStoppedWithAnotherReadingStopsApply(bool agent)
    {
        var proposalId = UseGatedTrial();
        RecordCorrectnessTrialWithCappedWord(proposalId, "memory-capped", cappedBefore: true,
            startTimeExpectedCapped: null, outsideWord: "gamma", anotherReadingAfter: true);

        var refused = PendingChangesWorkflow.Apply(AnApply(proposalId, agent));

        Assert.Equal("apply.not-ready", refused.Refusal?.Code);
        Assert.Contains("\"gamma\"", refused.Refusal!.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("pending-latest", true)]
    [InlineData("pending-latest", false)]
    [InlineData("running-latest", true)]
    [InlineData("running-latest", false)]
    public void ATrialStillQueuedOrRunningIsWaitedForNotRunAgain(string scenario, bool force)
    {
        using var parser = SIL.Motif.Contract.Settings.AmbientEnvironment.Push(new Dictionary<string, string?>
            { [PanGlossExecutable.PathVariable] = FakeParser.ExecutablePath });
        var proposalId = UseGatedTrial();
        RecordGate(proposalId, scenario);

        var refused = PendingChangesWorkflow.Apply(APersonsApply(proposalId) with { NoTrial = false, Force = force });

        var message = refused.Refusal!.Message;
        Assert.Contains("motif jobs wait ", message, StringComparison.Ordinal);
        Assert.Contains("--wait-timeout-ms", message, StringComparison.Ordinal);
        Assert.DoesNotContain("--wait-terminal", message, StringComparison.Ordinal);
        Assert.DoesNotContain("has not been tried", message, StringComparison.Ordinal);
        Assert.DoesNotContain("Run a complete Trial", message, StringComparison.Ordinal);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Theory]
    [InlineData("timed-out", "timed-out", false)]
    [InlineData("timed-out", "capped", true)]
    public void AStopThatNoDeclarationExcusesIsAnnouncedWithWhatDoesHelp(string before, string after, bool declared)
    {
        var proposalId = UseGatedTrial();
        var jobId = RecordCorrectnessTrialWithCappedWord(proposalId, after, cappedBefore: true,
            startTimeExpectedCapped: declared ? ["gamma"] : null, outsideWord: "gamma", beforeOutcome: before,
            promoteBefore: true);

        var refused = PendingChangesWorkflow.Apply(AnApply(proposalId, agent: true));

        Assert.Equal("apply.not-ready", refused.Refusal?.Code);
        Assert.Contains("--expect-capped does not excuse", refused.Refusal!.Message, StringComparison.Ordinal);
        Assert.Contains("per-word-limit-ms", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("`motif trial --project ", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("--refresh-report --expect-capped", refused.Refusal.Message, StringComparison.Ordinal);
        var shown = ShownTrial(proposalId, jobId);
        Assert.Contains("Apply will refuse", shown, StringComparison.Ordinal);
        Assert.Contains("--expect-capped does not excuse", shown, StringComparison.Ordinal);
        Assert.Contains("per-word-limit-ms", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("--refresh-report --expect-capped", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void AProposalReadinessExemptsIsNotSaidToBeRefusedForAStoppedWord()
    {
        UseGuideBase();
        WriteGateConfiguration();
        var proposalId = FinalizeAndTrial("guide-only", draft =>
        {
            var added = GdrAddCommands.Add(new GdrAddRequest(_fwDataPath, "Stems",
                Markdown: "### How it works\n\nStems are listed here.", Draft: draft), TestActors.Person);
            Assert.True(added.Succeeded, added.Refusal?.Message);
        });
        var jobId = RecordCorrectnessTrialWithCappedWord(proposalId, "memory-capped", cappedBefore: true,
            startTimeExpectedCapped: null, outsideWord: "gamma");

        Assert.DoesNotContain("Apply will refuse", ShownTrial(proposalId, jobId), StringComparison.Ordinal);
        var applied = PendingChangesWorkflow.Apply(AnApply(proposalId, agent: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
    }

    [Fact]
    public void AnOlderTrialsReportSaysNothingAboutWhatApplyRefuses()
    {
        var proposalId = UseGatedTrial();
        var older = RecordCorrectnessTrialWithCappedWord(proposalId, "memory-capped", cappedBefore: true,
            startTimeExpectedCapped: null, outsideWord: "gamma");
        var newest = RecordCorrectnessTrialWithCappedWord(proposalId, "memory-capped", cappedBefore: true,
            startTimeExpectedCapped: null, outsideWord: "gamma");

        Assert.Null(JsonNode.Parse(ShownTrial(proposalId, older))!["applyWillRefuse"]);
        Assert.Contains("Apply will refuse", ShownTrial(proposalId, newest), StringComparison.Ordinal);
    }

    [Fact]
    public void AFailureWhileWeighingTheStoppedWordsIsSaidInTheReport()
    {
        var proposalId = UseGatedTrial();
        var jobId = RecordCorrectnessTrialWithCappedWord(proposalId, "memory-capped", cappedBefore: true,
            startTimeExpectedCapped: null, outsideWord: "gamma");
        var read = SIL.Motif.Commands.Review.TrialReviewReads.ReadStoredWhole(_fwDataPath,
            new ReviewReadRequest("", proposalId, JobId: jobId));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        Assert.NotSame(read, ApplyAuthorization.WithRefusedStops(read, database, TestActors.Person, null));
        File.AppendAllText(Path.ChangeExtension(_fwDataPath, ".motif.toml"), "\n[gate\n");

        var answer = ApplyAuthorization.WithRefusedStops(read, database, TestActors.Person, null);

        var line = Assert.IsType<AvailableTrialResult>(answer.Value).Report.StoppedUnheldLine();
        Assert.Contains("could not read whether Apply would refuse", line, StringComparison.Ordinal);
    }

    private string ShownTrial(string proposalId, string jobId)
    {
        var shown = CliInProcess.Run(Path.GetDirectoryName(_fwDataPath)!, null, false,
            "proposal", "trial", "--project", _fwDataPath, proposalId, "--job", jobId, "--json");
        Assert.True(shown.ExitCode == 0, shown.Output + shown.Error);
        return shown.Output;
    }

    private ApplyProposalRequest AnApply(string proposalId, bool agent) => agent
        ? new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent, new ApplyAttribution("Apply"))
        : APersonsApply(proposalId);

    // Full 16-case gate matrix runs on SQLite in AutonomousApplyGateMatrixTests.
    [Theory]
    [InlineData("missing-report")]
    [InlineData("loss")]
    [InlineData("failed-latest")]
    [InlineData("setting-changed")]
    public void AutonomousApplyRequiresTheGateTrialsCurrentGreenGate(string scenario)
    {
        var proposalId = UseGatedMeasured();
        if (scenario != "missing-report")
        {
            RecordGate(proposalId, "green");
            RecordGate(proposalId, scenario);
        }
        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Review confirmed")));
        if (scenario is "old-revision" or "old-baseline" or "missing-report" or "parser-changed" or "parser-missing" or "setting-changed")
        {
            Assert.False(result.Succeeded);
            Assert.Equal("apply.trial-stale", result.Refusal!.Code);
            result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
                new ApplyAttribution("Review confirmed"), NoTrial: true));
        }
        else if (scenario is "failed-latest" or "cancelled-latest" or "pending-latest" or "running-latest")
        {
            Assert.False(result.Succeeded);
            Assert.Equal("apply.trial-missing", result.Refusal!.Code);
            result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
                new ApplyAttribution("Review confirmed"), NoTrial: true));
        }

        Assert.False(result.Succeeded);
        Assert.Equal("apply.trial-gate", result.Refusal!.Code);
        Assert.Contains("Trial", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("--expect-loss", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
        if (scenario is "failed-latest" or "cancelled-latest" or "pending-latest" or "running-latest")
        {
            var latest = TrialReviewReads.ReadStored(_fwDataPath, new ReviewReadRequest("project", proposalId, Latest: true));
            Assert.Equal(result.Refusal.Facts["jobId"], Assert.IsType<TrialJobResult>(latest.Value).JobId);
        }
    }

    [Theory]
    [InlineData("another-source")]
    [InlineData("queued-only")]
    public void APersonsApplyIsRefusedEvidenceAnotherBuildsTrialMadeUnlessForced(string recorded)
    {
        var proposalId = UsePlainMeasured();
        if (recorded == "another-source") StampStoredTrialsWithAnotherSource();
        else RemoveTheRunnersBuildFromStoredResults();
        var request = new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Person,
            new ApplyAttribution("Review confirmed"), NoTrial: true);

        var refused = PendingChangesWorkflow.Apply(request);

        Assert.Equal("apply.trial-build-differs", refused.Refusal?.Code);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
        var forced = PendingChangesWorkflow.Apply(request with { Force = true });
        Assert.True(forced.Succeeded, forced.Refusal?.Message);
    }

    [Fact]
    public void ApplyProposalRefusesItsGateTrialWhenAnotherBuildMadeIt()
    {
        var proposalId = UsePlainMeasured();
        StampStoredTrialsWithAnotherSource();

        var refused = PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Person));

        Assert.True("apply.trial-build-differs" == refused.Refusal?.Code, refused.Refusal?.Message);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    private void StampStoredTrialsWithAnotherSource() => ChangeStoredResults(
        "UPDATE Jobs SET ResultJson = json_set(ResultJson, '$.build.motifSourceSha', $sha) " +
        "WHERE json_extract(ResultJson, '$.build') IS NOT NULL");

    // The queued input keeps its build, as it does when a runner too old to record one makes the Trial.
    private void RemoveTheRunnersBuildFromStoredResults() => ChangeStoredResults(
        "UPDATE Jobs SET ResultJson = json_remove(ResultJson, '$.build') " +
        "WHERE json_extract(ResultJson, '$.build') IS NOT NULL");

    private void ChangeStoredResults(string sql)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$sha", new string('a', 40));
        Assert.True(command.ExecuteNonQuery() > 0);
    }

    [Theory]
    [InlineData("nothing")]
    [InlineData("queued")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    [InlineData("chosen-words")]
    public void ApplyProposalRefusesTheNewestCorpusTrialOfAnotherBuildWhateverRanAfterIt(string later)
    {
        var proposalId = UsePlainMeasured();
        StoredTrialJob.Record(_fwDataPath, proposalId);
        var corpus = StoredTrialJob.RecordAs(_fwDataPath, proposalId, allWords: true, JobStatus.Completed);
        ChangeStoredResults("UPDATE Jobs SET CreatedUtc = '2090-01-01T00:00:00.0000000Z', UpdatedUtc = '2090-01-01T00:00:00.0000000Z', " +
            "ArchivedUtc = '2090-01-01T00:00:00.0000000Z', " +
            $"ResultJson = json_set(ResultJson, '$.build.motifSourceSha', $sha) WHERE JobId = '{corpus}'");
        if (later != "nothing")
        {
            var after = StoredTrialJob.RecordAs(_fwDataPath, proposalId, allWords: later != "chosen-words", later switch
            {
                "queued" => JobStatus.Queued,
                "failed" => JobStatus.Failed,
                "cancelled" => JobStatus.Cancelled,
                _ => JobStatus.Completed,
            });
            ChangeStoredResults("UPDATE Jobs SET CreatedUtc = '2099-01-01T00:00:00.0000000Z', " +
                $"UpdatedUtc = '2099-01-01T00:00:00.0000000Z', " +
                "ArchivedUtc = CASE WHEN ArchivedUtc IS NULL THEN NULL ELSE '2099-01-01T00:00:00.0000000Z' END " +
                $"WHERE JobId = '{after}' AND $sha IS NOT NULL");
        }

        var refused = PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Person, NoTrial: true));

        Assert.True("apply.trial-build-differs" == refused.Refusal?.Code, refused.Refusal?.Message);
        Assert.Contains(corpus, refused.Refusal!.Message);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Theory]
    [InlineData("missing", "missing")]
    [InlineData("not-executable", "not executable")]
    public void AutonomousApplyNamesAnUnavailableParserAndTheFix(string kind, string verdict)
    {
        if (kind == "not-executable" && HostPlatform.IsWindows) return;
        var proposalId = UseGatedGreen();
        var unusable = Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "unusable-pangloss");
        if (kind == "not-executable")
        {
            File.WriteAllText(unusable, "not a program");
            File.SetUnixFileMode(unusable, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        using var _ = SIL.Motif.Contract.Settings.AmbientEnvironment.Push(new Dictionary<string, string?>
            { [PanGlossExecutable.PathVariable] = unusable });

        var stale = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Review confirmed")));
        Assert.Equal("apply.trial-stale", stale.Refusal!.Code);
        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Review confirmed"), NoTrial: true));

        Assert.Equal("apply.trial-gate", result.Refusal!.Code);
        Assert.Contains("parser-unavailable", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains(unusable + " (" + verdict + ")", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains(PanGlossExecutable.PathVariable, result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("beside motif", result.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("no verifiable current identity", result.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ANewerWordListTrialLeavesTheGateVerdictUnchanged()
    {
        var proposalId = UseGatedGreen();
        var greenJob = GateJobId(proposalId);
        var before = GateCheck(proposalId);

        RecordGate(proposalId, "working-set");

        var after = GateCheck(proposalId);
        Assert.Equal(greenJob, GateJobId(proposalId));
        Assert.Null(before);
        Assert.Null(after);
    }

    [Fact]
    public void AnAffectedTrialThatMeasuredTheDeclaredGateSetsPassesTheAutonomousGate()
    {
        var proposalId = UseGatedMeasured();
        RecordGate(proposalId, "affected-green");

        Assert.Null(GateCheck(proposalId));
        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Review confirmed")));
        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Equal("autonomous", result.Value!.Receipt!.AppliedLogEntry.Mode);
        Assert.Equal("applied", GetRecord(proposalId).Status);
    }

    [Fact]
    public void AnAgentAppliesAProposalWithAGreenGateAndNoPersonApprovals()
    {
        var proposalId = UseGatedGreen();

        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Review confirmed")));

        Assert.True(result.Succeeded, result.Refusal?.Code + ": " + result.Refusal?.Message);
        Assert.Equal("autonomous", result.Value!.Receipt!.AppliedLogEntry.Mode);
        Assert.Equal("applied", GetRecord(proposalId).Status);
    }

    private string GateJobId(string proposalId)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var project = new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath));
        return Trials.SelectGateJob(database, ProjectWorkspaceKey.Compute(project), proposalId)!.JobId;
    }

    private Refusal? GateCheck(string proposalId)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var project = new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath));
        return AutonomousTrialGate.Check(database, project, new ProposalRepository(database).Get(CanonicalId.Parse(proposalId)),
            out _);
    }

    [Fact]
    public void TheReportCarriesTheDeclaredSetsFrozenForItsTrial()
    {
        var proposalId = UseGatedTrial();
        RecordGate(proposalId, "green");
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var key = ProjectWorkspaceKey.Compute(new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath)));
        var read = new TrialReviewCommands(database).Read(new ReviewReadRequest(key, proposalId));
        var report = Assert.IsType<AvailableTrialResult>(read.Value).Report;

        var reported = report.DeclaredGate!.DeclaredSets;
        Assert.Equal(2, Assert.Single(reported.Sets).Count);
        var project = new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath));
        var job = Trials.NewestFirst(Trials.JobsFor(database, project, CanonicalId.Parse(proposalId))).First();
        var frozen = TrialCoverage.FrozenDeclaredSets(database, job).Sets!;
        Assert.Equal(frozen.Digest, reported.Digest);
        Assert.Equal(frozen.Sets, reported.Sets);
    }

    [Fact]
    public void LossesDeclaredAfterTheTrialExcuseOnlyTheNamedWords_AndAnUndeclaredLossStillRefuses()
    {
        var proposalId = UseGatedMeasured();
        RecordGate(proposalId, "loss-signed");
        DeclareExpectedLossesAfterTheTrial(proposalId, "alpha");

        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Review confirmed")));

        Assert.False(result.Succeeded);
        Assert.Equal("apply.trial-gate", result.Refusal!.Code);
        Assert.Contains("1 measured word(s) lost", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("loss", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void ApplyJudgesTheDeclarationMadeLast_EvenWhenAnEarlierReportHasTheSameDigest()
    {
        var proposalId = UseGatedMeasured();
        RecordGate(proposalId, "loss-signed");
        DeclareExpectedLossesAfterTheTrial(proposalId, "alpha", "beta");
        DeclareExpectedLossesAfterTheTrial(proposalId, "alpha");
        // The narrower declaration is the last one made, so it is the one judged, though a wider report exists.
        var narrowed = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Review confirmed")));
        Assert.Equal("apply.trial-gate", narrowed.Refusal!.Code);
        // Declaring the wider list again makes its report the newest.
        DeclareExpectedLossesAfterTheTrial(proposalId, "beta", "alpha");
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var key = ProjectWorkspaceKey.Compute(new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath)));
        var read = new TrialReviewCommands(database).Read(new ReviewReadRequest(key, proposalId));
        Assert.Equal(new[] { "alpha", "beta" }, Assert.IsType<AvailableTrialResult>(read.Value).Report.Gate!.ExpectedLosses);
    }

    [Fact]
    public void TheDeclaredSetsEchoCarriesGoldDoubledWordsAndAlwaysHasADigest()
    {
        var losses = new[] { new SIL.Motif.Model.Receipts.WaivedLoss("beta", "start-time", null, [], []) };
        var stored = new SIL.Motif.Model.Receipts.TrialGateWaiver("review-report/1", "sha256:abc", losses,
            ["gamma\tintended"], AutonomousTrialGate.DeclaredSetsDigest("sha256:abc", losses, ["gamma\tintended"]));
        var echo = AutonomousTrialGate.EchoOf(stored)!;
        Assert.Equal(["beta"], echo.ExpectedLosses);
        Assert.Equal(["gamma\tintended"], echo.GoldDoubled);
        Assert.Equal(stored.DeclaredSetsDigest, echo.Digest);
        // A waiver saved before the digest existed gets the same digest recomputed from its own sets.
        var older = AutonomousTrialGate.EchoOf(stored with { DeclaredSetsDigest = null })!;
        Assert.Equal(echo.Digest, older.Digest);
        Assert.NotEqual(AutonomousTrialGate.DeclaredSetsDigest("sha256:abc", losses, []), echo.Digest);
    }

    [Fact]
    public void ADeclaredCauseOfLostReadingsReachesTheReceiptWithItsWordCountAndChangesTheDigest()
    {
        var group = new SIL.Motif.Contract.Review.TrialLostCause("@allomorph:a", 7, ["gamma"], 1, "retired");
        var digest = AutonomousTrialGate.DeclaredSetsDigest("sha256:abc", [], [], lostReadings: [group]);
        var stored = new SIL.Motif.Model.Receipts.TrialGateWaiver("review-report/1", "sha256:abc", [], LostReadings: [group]);

        var echo = AutonomousTrialGate.EchoOf(stored)!;

        Assert.Equal((7L, "retired"), (echo.LostReadings![0].WordCount, echo.LostReadings[0].Reason));
        Assert.Equal(digest, echo.Digest);
        Assert.NotEqual(AutonomousTrialGate.DeclaredSetsDigest("sha256:abc", [], []), digest);
    }

    [Fact]
    public void AutonomousApplyRequiresADeclaredGateAndShowsExactToml()
    {
        var id = UsePlainMeasured();
        var stale = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, id, null, TestActors.Agent,
            new ApplyAttribution("Review confirmed")));
        Assert.Equal("apply.trial-stale", stale.Refusal!.Code);
        var refused = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, id, null, TestActors.Agent,
            new ApplyAttribution("Review confirmed"), NoTrial: true));
        Assert.False(refused.Succeeded);
        Assert.Equal("apply.gate-undeclared", refused.Refusal!.Code);
        Assert.Contains("[gate]\nword-sets = [\"gold\"]", refused.Refusal.Message);
        Assert.Contains("[[review-word-set]]", refused.Refusal.Message);
        Assert.Contains("selection = \"Gold words\"", refused.Refusal.Message);
        Assert.Contains("[gate] word-sets key", refused.Refusal.Message);
        Assert.Contains("motif help config show", refused.Refusal.Message);
        var next = SIL.Motif.Cli.CliNext.For(refused.Refusal.Reason, refused.Refusal.Code, refused.Refusal.Message, refused.Refusal.Facts);
        Assert.Contains("word-sets", next);
        Assert.Contains("Gold Selection", next);
        Assert.Contains("motif help config show", next);
        Assert.Contains("Declare an Autonomous Apply gate", next);
        foreach (var code in new[] { "apply.trial-gate", "config.invalid" })
        {
            var other = SIL.Motif.Cli.CliNext.For(FailureReason.Refused, code, "m");
            Assert.Contains("motif help config show", other);
            Assert.Contains("Declare an Autonomous Apply gate", other);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AutonomousApplyRefusesExternalChangesOutsideTheProposalFootprint(bool writingSystem, bool recapture)
    {
        var id = UseGatedGreen();
        if (writingSystem)
        {
            var path = Directory.GetFiles(Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "WritingSystemStore"), "*.ldml")[0];
            var document = System.Xml.Linq.XDocument.Load(path);
            var special = new System.Xml.Linq.XElement("special",
                new System.Xml.Linq.XElement(System.Xml.Linq.XName.Get("caseAlias", "urn://palaso.org/ldmlExtensions/v2"),
                    new System.Xml.Linq.XAttribute("value", "tr")));
            document.Root!.Add(special);
            document.Save(path);
        }
        else
        {
            var loader = new FwDataProjectLoader();
            using var cacheLease = ProjectApplyLease.TryAcquire(_fwDataPath)!;
            using var cache = loader.LoadCacheForWrite(_fwDataPath, cacheLease);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.LangProject.PartsOfSpeechOA.PossibilitiesOS[0].Name.set_String(cache.DefaultAnalWs,
                    TsStringUtils.MakeString("External category", cache.DefaultAnalWs)));
            loader.Save(cache);
        }
        if (recapture)
        {
            using var database = ProjectMotifDatabase.Open(_fwDataPath);
            var key = ProjectWorkspaceKey.Compute(new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath)));
            var before = new BaselineRepository(database).GetCurrent(key)!.Token;
            var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath));
            Assert.True(captured.Succeeded, captured.Refusal?.Message);
            var after = new BaselineRepository(database).GetCurrent(key)!.Token;
            Assert.Equal(before.SemanticIdentity, after.SemanticIdentity);
            Assert.NotEqual(before.BundleDigest, after.BundleDigest);
            Assert.True(DryRunJobRunner.Run(_fwDataPath, ProductVersion, id).Succeeded);
        }
        var bytes = File.ReadAllBytes(_fwDataPath);
        var refused = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, id, null, TestActors.Agent,
            new ApplyAttribution("Review confirmed")));
        Assert.False(refused.Succeeded);
        Assert.Equal("apply.trial-gate", refused.Refusal!.Code);
        Assert.Equal(bytes, File.ReadAllBytes(_fwDataPath));
        Assert.Equal("proposed", GetRecord(id).Status);
    }

    [Fact]
    public void ApplyKeepsTheCurrentAssessmentAndReleasesTheRestOfTheAppliedTrialEvidence()
    {
        var proposalId = UsePlainTrial();
        WriteConfiguration(gateOnRegression: false);
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        using var parserScope = UseFixedDigestParser(out var parserPath);
        var (candidateId, coverageId) = RecordVerifiedAssessmentPair(proposalId, intentDigest, parserPath, ("alpha", true));
        var scratchId = RecordAssessment(proposalId, intentDigest, "Coverage", ("alpha", true));

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));
        Assert.True(result.Succeeded);

        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var assessments = new AssessmentRepository(database);
        Assert.Equal(candidateId, assessments.GetCurrent()!.AssessmentId);
        Assert.Equal(candidateId, assessments.Get(candidateId).AssessmentId);
        Assert.Throws<KeyNotFoundException>(() => assessments.Get(scratchId));
        Assert.Equal(new[] { candidateId, coverageId }.OrderBy(id => id, StringComparer.Ordinal),
            assessments.ListByProposal(CanonicalId.Parse(proposalId))
                .Select(record => record.AssessmentId).OrderBy(id => id, StringComparer.Ordinal));
    }

    [Fact]
    public void ProposalTrialStraightAfterApplySaysAppliedAndNamesTheReportThatIsStillThere()
    {
        using var parser = SIL.Motif.Contract.Settings.AmbientEnvironment.Push(new Dictionary<string, string?>
            { [PanGlossExecutable.PathVariable] = FakeParser.ExecutablePath });
        var proposalId = UseGatedMeasured();
        // Apply's release keeps the newest Trial that recorded what its screen cost.
        RecordGate(proposalId, "screened-green");
        var applied = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);

        var answer = SIL.Motif.Commands.Review.ProposalTrialReads.Run(
            new ProposalTrialRequest(_fwDataPath, proposalId), TestActors.Person);

        Assert.True(answer.Succeeded, answer.Refusal?.Message);
        var json = answer.Value!.Json;
        Assert.Contains("proposal-applied", json);
        Assert.Contains("can still be read by naming job gate-", json);
    }

    [Fact]
    public void IssueShowStillSaysHowAnAppliedProposalWasTriedAndWhoAppliedIt()
    {
        using var parser = SIL.Motif.Contract.Settings.AmbientEnvironment.Push(new Dictionary<string, string?>
            { [PanGlossExecutable.PathVariable] = FakeParser.ExecutablePath });
        var proposalId = UseGatedMeasured();
        RecordGate(proposalId, "green");
        using (var cache = FwDataProjectLoader.AdoptPrivateProject(new FwDataProjectLoader().LoadCache(_fwDataPath)))
        {
            SIL.Motif.LiveHost.Issues.MotifIssueSchema.Create(cache);
            new FwDataProjectLoader().Save(cache, _fwDataPath);
        }
        Assert.True(IssueCommands.Add(new AddIssueRequest(_fwDataPath, ProductVersion, "Gloss"), TestActors.Person).Succeeded);
        Assert.True(IssueCommands.Link(new LinkIssueRequest(_fwDataPath, ProductVersion, "BI-1", ResolvedBy: proposalId),
            TestActors.Person).Succeeded);
        var before = Assert.Single(IssueCommands.Show(new ShowIssueRequest(_fwDataPath, ProductVersion, "BI-1"))
            .Value!.Item.Proposals!).Trial;
        var applied = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);

        var shown = IssueCommands.Show(new ShowIssueRequest(_fwDataPath, ProductVersion, "BI-1"));

        var proposal = Assert.Single(shown.Value!.Item.Proposals!);
        Assert.Equal(TrialStandingKind.Current, before?.Kind);
        Assert.Equal(before, proposal.Trial);
        Assert.NotNull(proposal.TrialJobId);
        Assert.NotNull(proposal.TrialCompletedUtc);
        Assert.Equal("green", proposal.TrialGate);
        Assert.True(proposal.TrialFromReceipt);
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT json_extract(ReceiptJson, '$.trial') FROM Receipts WHERE ProposalId = $id;";
            command.Parameters.AddWithValue("$id", proposalId);
            using var stored = System.Text.Json.JsonDocument.Parse((string)command.ExecuteScalar()!);
            Assert.Equal(["JobId", "Standing", "Reason", "Gate", "CompletedUtc"],
                stored.RootElement.EnumerateObject().Select(property => property.Name).ToArray());
        }
        var text = global::SIL.Motif.Cli.Rendering.IssueRenderer.RenderItem(shown.Value);
        Assert.Contains($"Trial when applied: Current, gate green, finished ", text, StringComparison.Ordinal);
        Assert.Matches(@" applied by (a person|\S.* \(person\)) at \d{4}-\d\d-\d\d \d\d:\d\d UTC", text);
        Assert.DoesNotContain(proposal.AppliedUtc!, text, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAutonomousRepeatOfAnAppliedProposalNeedsNoGateTrialAndItsReceiptKeepsTheFirstTrialTime()
    {
        var proposalId = UsePlainTrial();
        WriteConfiguration(gateOnRegression: false);
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        RecordAssessment(proposalId, intentDigest, "Correctness", ("alpha", true));
        Assert.True(ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person)).Succeeded);

        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
        {
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM Jobs WHERE Kind = 'trial';";
            Assert.Equal(0L, command.ExecuteScalar());
            command.CommandText = "SELECT json_extract(ReceiptJson, '$.firstTrialUtc') FROM Receipts WHERE ProposalId = $id;";
            command.Parameters.AddWithValue("$id", proposalId);
            Assert.False(string.IsNullOrEmpty(command.ExecuteScalar() as string));
        }

        var again = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Repeat after a post-apply step failed")));

        Assert.True(again.Succeeded, again.Refusal?.Message);
    }

    [Fact]
    public void AnAutonomousRepeatOfAnAppliedProposalTheProjectNoLongerHoldsIsRefusedAndWritesNothing()
    {
        var proposalId = UsePlainTrial();
        WriteConfiguration(gateOnRegression: false);
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        RecordAssessment(proposalId, intentDigest, "Correctness", ("alpha", true));
        var beforeApply = File.ReadAllBytes(_fwDataPath);
        Assert.True(ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person)).Succeeded);
        File.WriteAllBytes(_fwDataPath, beforeApply);

        var again = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Repeat after a restored backup")));

        Assert.False(again.Succeeded);
        Assert.Equal("apply.applied-not-in-project", again.Refusal!.Code);
        Assert.Equal(beforeApply, File.ReadAllBytes(_fwDataPath));

        var trial = SIL.Motif.Commands.Review.ProposalTrialReads.Run(
            new ProposalTrialRequest(_fwDataPath, proposalId), TestActors.Person);
        Assert.False(trial.Succeeded);
        Assert.Equal("apply.applied-not-in-project", trial.Refusal!.Code);

        var shown = ProposalCommands.Show(new ShowProposalRequest(_fwDataPath, ProductVersion, proposalId), TestActors.Person);
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.False(shown.Value!.AppliedRecord!.InProject);
    }

    [Fact]
    public void RegressionByDefault_Gates_SoAnUnconfiguredProjectIsStillProtected()
    {
        var proposalId = UsePlainTrial();
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        PromotePrevious(("alpha", true));
        RecordAssessment(proposalId, intentDigest, "Correctness", ("alpha", false));

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

        Assert.False(result.Succeeded);
        Assert.Equal("apply.regression", result.Refusal!.Code);
        Assert.Equal(FailureReason.Refused, result.Refusal.Reason);
        Assert.Contains("not ready to apply", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void FreshBaselineEvidenceGatesARegressionBeforeAnyAssessmentIsPromoted()
    {
        var proposalId = UsePlainTrial();
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        RecordAssessment(null, null, "Correctness", ("alpha", true));
        RecordAssessment(proposalId, intentDigest, "Correctness", ("alpha", false));
        Assert.Null(GetCurrentAssessmentId());

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

        Assert.False(result.Succeeded);
        Assert.Equal("apply.regression", result.Refusal!.Code);
        Assert.Contains("alpha", result.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RecapturingUnchangedStateKeepsMeasuredEvidenceReadyToApply()
    {
        var proposalId = UsePlainMeasured();
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var projectKey = ProjectWorkspaceKey.Compute(new ProjectLocator(_fwDataPath,
            Path.GetFileNameWithoutExtension(_fwDataPath)));
        var before = new BaselineRepository(database).GetCurrent(projectKey)!.Token;
        var recaptured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath));
        Assert.True(recaptured.Succeeded, recaptured.Refusal?.Message);
        var after = new BaselineRepository(database).GetCurrent(projectKey)!.Token;
        Assert.Equal(before.SemanticIdentity, after.SemanticIdentity);

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

        Assert.True(result.Succeeded, result.Refusal?.Message);
    }

    [Fact]
    public void ApplyWithNoAssessmentAtAll_IsRefused_BecauseNothingHasMeasuredWhatItWouldDo()
    {
        var proposalId = UsePlainTrial();

        var refused = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

        Assert.False(refused.Succeeded);
        Assert.Equal("apply.not-ready", refused.Refusal!.Code);
        Assert.Contains("no Assessment covers its current content", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal("proposed", GetRecord(proposalId).Status);

        Assert.True(ProposalCommands.Apply(new ApplyRequest(
            _fwDataPath, ProductVersion, proposalId, TestActors.Person, Force: true)).Succeeded);
        Assert.Equal("applied", GetRecord(proposalId).Status);
    }

    [Fact]
    public void ApplyProposalWithForceAppliesTheBoundDryRunAndSkipsReadiness()
    {
        var proposalId = UsePlainTrial();

        var plain = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Person));
        Assert.False(plain.Succeeded);
        Assert.Equal("apply.trial-missing", plain.Refusal!.Code);
        Assert.Equal("proposed", GetRecord(proposalId).Status);

        var forced = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Person, Force: true));

        Assert.True(forced.Succeeded, forced.Refusal?.Message);
        Assert.True(forced.Value!.Receipt!.Readiness!.Forced);
        Assert.Equal("applied", GetRecord(proposalId).Status);
    }

    [Fact]
    public void ApplyProposalWithNoTrialChecksReadinessOnTheBoundDryRunAndNeedsNoTrial()
    {
        var proposalId = UsePlainTrial();

        var unassessed = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Person, NoTrial: true));
        Assert.Equal("apply.not-ready", unassessed.Refusal!.Code);
        Assert.Contains("no Assessment covers its current content", unassessed.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal("proposed", GetRecord(proposalId).Status);

        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        var applied = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Person, NoTrial: true));

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.False(applied.Value!.Receipt!.Readiness!.Forced);
        Assert.Equal("applied", GetRecord(proposalId).Status);
    }

    [Theory]
    [InlineData("memory-capped", false)]
    [InlineData("memory-capped", true)]
    [InlineData("capped", false)]
    public void AutonomousApplySucceedsWithStartTimeExpectCapped(string outcome, bool cappedBefore)
    {
        var proposalId = UseGatedTrial();
        RecordCorrectnessTrialWithCappedWord(proposalId, outcome, cappedBefore, startTimeExpectedCapped: ["beta"]);

        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Apply with start-time expected-capped")));

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Equal("applied", GetRecord(proposalId).Status);
    }

    [Fact]
    public void AutonomousApplySucceedsAfterRefreshReportExpectCappedOnMemoryLimit()
    {
        var proposalId = UseGatedTrial();
        var jobId = RecordCorrectnessTrialWithCappedWord(proposalId, "memory-capped", cappedBefore: false,
            startTimeExpectedCapped: null);

        var gateRefused = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null,
            TestActors.Agent, new ApplyAttribution("Apply before expect-capped")));
        Assert.Equal("apply.trial-gate", gateRefused.Refusal?.Code);

        var personRefused = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null,
            TestActors.Person, NoTrial: true));
        Assert.Equal("apply.trial-gate", personRefused.Refusal?.Code);

        var cappedFile = Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "expect-capped.txt");
        File.WriteAllText(cappedFile, "beta\n");
        var refresh = CliInProcess.Run(Path.GetDirectoryName(_fwDataPath)!, null, false,
            "proposal", "trial", "--project", _fwDataPath, proposalId, "--job", jobId,
            "--refresh-report", "--expect-capped", cappedFile);
        Assert.True(refresh.ExitCode == 0, refresh.Output + refresh.Error);

        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
        {
            var latestId = new ReviewReportRepository(database).ReadLatestForTrial(jobId)!.Value.ReportId;
            var latest = new ReviewReportRepository(database).ReadManifest(new ReviewReportId(latestId))!.Summary;
            Assert.Equal(TrialGateState.Green, latest.Gate!.State);
            PinReportParser(database, new ReviewReportId(latestId), "green");
        }

        var applied = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null,
            TestActors.Agent, new ApplyAttribution("Apply after refresh-report expect-capped")));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.Equal("applied", GetRecord(proposalId).Status);
    }

    [Fact]
    public async Task WithdrawingExpectCappedHoldsAPersonAndAnotherTrialsDeclarationExcusesNoReadinessCandidate()
    {
        var proposalId = UseGatedTrial();
        var firstJobId = RecordCorrectnessTrialWithCappedWord(proposalId, "memory-capped", cappedBefore: false,
            startTimeExpectedCapped: null);

        var cappedFile = Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "expect-capped-one.txt");
        File.WriteAllText(cappedFile, "beta\n");
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
        {
            var project = new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath));
            var key = ProjectWorkspaceKey.Compute(project);
            var declared = await new TrialReviewCommands(database).ProduceAsync(new ReviewProduceRequest(
                key, proposalId, firstJobId, null, null, null, null, ["beta"], TestActors.Person.Identity));
            Assert.True(declared.Succeeded, declared.Refusal?.Message);
            var report = Assert.IsType<AvailableTrialResult>(declared.Value).Report;
            PinReportParser(database, new ReviewReportId(report.ReportId), "green");

            var record = new ProposalRepository(database).Get(CanonicalId.Parse(proposalId));
            var content = SIL.Motif.Contract.Parsing.ProposalJsonParser.Parse(record.ProposalJson!);
            var manifest = SIL.Motif.Commands.Store.ProposalRecordMapping.ToManifest(record);
            Assert.True(ApplyAuthorization.Evaluate(database, project, record, content, manifest, TestActors.Person)
                .Authorized(force: false));

            var withdrawn = await new TrialReviewCommands(database).ProduceAsync(new ReviewProduceRequest(
                key, proposalId, firstJobId, null, null, null, null, [], TestActors.Person.Identity));
            Assert.True(withdrawn.Succeeded, withdrawn.Refusal?.Message);
            var withdrawnReport = Assert.IsType<AvailableTrialResult>(withdrawn.Value).Report;
            PinReportParser(database, new ReviewReportId(withdrawnReport.ReportId), "green");

            var afterWithdraw = ApplyAuthorization.Evaluate(database, project, record, content, manifest, TestActors.Person);
            Assert.False(afterWithdraw.Authorized(force: false));
            Assert.Equal("apply.trial-gate", afterWithdraw.GateRefusal?.Code);
            Assert.Contains("stopped before they finished", afterWithdraw.GateRefusal!.Message, StringComparison.Ordinal);
        }

        // An unrelated Trial declaring --expect-capped beta must not excuse the first Trial's candidate.
        RecordCorrectnessTrialWithCappedWord(proposalId, "memory-capped", cappedBefore: false,
            startTimeExpectedCapped: ["beta"], recordCorrectnessAssessment: false);
        using var later = ProjectMotifDatabase.Open(_fwDataPath);
        var after = new ProposalRepository(later).Get(CanonicalId.Parse(proposalId));
        // Where no gate judges the words, as for apply --all-pending, Readiness still does.
        var ungated = ApplyAuthorization.Evaluate(later,
            new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath)), after,
            SIL.Motif.Contract.Parsing.ProposalJsonParser.Parse(after.ProposalJson!),
            SIL.Motif.Commands.Store.ProposalRecordMapping.ToManifest(after), TestActors.Person, null, null, judgeGate: false);
        Assert.Contains(ungated.Readiness.Reasons, reason => reason.Contains("memory limit"));
    }

    private string RecordCorrectnessTrialWithCappedWord(string proposalId, string outcome, bool cappedBefore,
        string[]? startTimeExpectedCapped, bool recordCorrectnessAssessment = true, string? outsideWord = null,
        bool anotherReadingAfter = false, string? beforeOutcome = null, bool promoteBefore = false)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var project = new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath));
        var key = ProjectWorkspaceKey.Compute(project);
        var proposal = new ProposalRepository(database).Get(CanonicalId.Parse(proposalId));
        var saved = new BaselineRepository(database).GetCurrent(key)!;
        var baseline = saved.Token;
        var baselineJson = JsonSerializer.Serialize(baseline, MotifJson.CreateOptions());
        // A word of no gate set is one the corpus holds that is neither gold nor, unless it says so, approved.
        string[] words = outsideWord is null ? ["alpha", "beta"] : ["alpha", "beta", outsideWord];
        var stopped = outsideWord ?? "beta";
        var configuration = new ProjectConfigurationReader().Read(project);
        var manifest = ReviewWordSetManifestReader.Read(
            Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "gold.jsonl"), "regression");
        var inputs = new FrozenReviewInputs(key, proposalId, "scope", "manifest", null,
            [new ReviewSetBinding("gold", "Gold", "regression", "members", "expectations", manifest.SourceDigest, [])], [],
            words.Select(word => new ReviewPlannedCase("case-" + word, "key-" + word, word, "ws", null,
                word == outsideWord ? [] : [new ReviewMembership("gold", "case-" + word, "regression", 1, null, null, [])],
                [])).ToArray());
        inputs = inputs with { DeclaredGate = DeclaredTrialGatePolicy.Capture(configuration, inputs) };
        var reference = ReviewInputArtifacts.Store(database,
            new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>())
            { Baseline = baseline, BaselineSidecarDigest = ProgressSourceIdentity.CaptureSidecars(saved.FwDataPath)!.Digest });
        var morph = new ParseMorph("11111111-1111-1111-1111-111111111111",
            "22222222-2222-2222-2222-222222222222", null, null);
        var expected = new ApprovedMorphology([new(morph.Form, morph.Msa, null, [])]);
        ParseWordEvidence Complete(string word) => new(ParseMorphEvidence.Schema, 0, word, 1, false, false, false,
            [new ParseAnalysis([morph])], []);
        ParseWordEvidence Capped(string word) => new(ParseMorphEvidence.Schema, 0, word, 1, Capped: true, TimedOut: false,
            InvalidShape: false, [], []);
        var another = new ParseMorph("33333333-3333-3333-3333-333333333333",
            "44444444-4444-4444-4444-444444444444", null, null);
        ParseWordEvidence Stopped(string word, string how) => how == "timed-out"
            ? Capped(word) with { Capped = false, TimedOut = true }
            : Capped(word);
        var beforeObservations = words.Select(word => word == stopped && cappedBefore
            ? new TrialReviewObservation("case-" + word, word, beforeOutcome ?? outcome, Stopped(word, beforeOutcome ?? outcome))
            : new TrialReviewObservation("case-" + word, word, "analysed", Complete(word))).ToArray();
        var afterObservations = words.Select(word => word == stopped
            ? new TrialReviewObservation("case-" + word, word, outcome,
                anotherReadingAfter ? Capped(word) with { Analyses = [new ParseAnalysis([another])] } : Stopped(word, outcome))
            : new TrialReviewObservation("case-" + word, word, "analysed", Complete(word))).ToArray();
        AssessedWord AssessedOf(TrialReviewObservation row) => new(row.Word, row.Outcome, [])
        {
            Morphology = row.Morphology,
            Correctness = row.Word == outsideWord && !anotherReadingAfter
                ? new WordCorrectness(0, 0, "incomplete", [], [])
                : row.Outcome == "analysed"
                ? new WordCorrectness(1, 1, "covered", [expected], [])
                : new WordCorrectness(1, 0, "incomplete", [expected], [0]),
        };
        var selection = Selection.Create("scope", words);
        var assessmentId = "assessment/" + Guid.NewGuid().ToString("N");
        var kind = recordCorrectnessAssessment ? "Correctness" : "Coverage";
        new AssessmentRepository(database).Record(new NewAssessmentRecord(
            assessmentId, CanonicalId.Parse(proposalId), proposal.IntentDigest, "pangloss", kind,
            """{"perWordLimitMs":1000,"perWordParserWorkLimit":{"steps":200000,"isUnbounded":false}}""",
            "sha256:" + new string('a', 64), new AssessmentSubject.Words(selection, "none", "1"),
            baselineJson, "sha256:" + new string('b', 64), "sha256:" + new string('c', 64),
            GrammarSha, "model", "pipeline", 0,
            new AssessmentRecordMaterial.Words(afterObservations.Select(AssessedOf).ToArray(), null)));
        if (promoteBefore)
        {
            // A project measured before has a current Assessment of the Baseline, whose words Readiness compares.
            var before = "assessment/" + Guid.NewGuid().ToString("N");
            var repository = new AssessmentRepository(database);
            repository.Record(new NewAssessmentRecord(
                before, CanonicalId.Parse(proposalId), "sha256:" + new string('d', 64), "pangloss", kind,
                """{"perWordLimitMs":1000,"perWordParserWorkLimit":{"steps":200000,"isUnbounded":false}}""",
                "sha256:" + new string('a', 64), new AssessmentSubject.Words(selection, "none", "1"),
                baselineJson, "sha256:" + new string('b', 64), "sha256:" + new string('c', 64),
                GrammarSha, "model", "pipeline", 0,
                new AssessmentRecordMaterial.Words(beforeObservations.Select(AssessedOf).ToArray(), null)));
            repository.PromoteToCurrent(before);
        }
        var input = new TrialJobInput(StoredProposalRevision.Content(database, proposal.ProposalJson!), null, ReviewInputs: reference)
        {
            Build = TrialBuildIdentity.Running(PanGlossExecutable.TryLocate()),
            ExpectedCapped = startTimeExpectedCapped,
            ReviewBeforePartial = TrialReviewEvidence.StoreBefore(database, beforeObservations),
        };
        var jobs = new JobRepository(database);
        var job = jobs.Create("capped-" + Guid.NewGuid().ToString("N"), key, "trial",
            JsonSerializer.Serialize(input, MotifJson.CreateOptions()), JobTimestamp.FormatUtc(DateTimeOffset.UtcNow));
        var running = jobs.Transition(job.JobId, JobStatus.Running);
        if (StoredTrialJob.LatestDryRunJson(jobs, key, proposalId) is { } dryRunJson)
            running = jobs.PublishDryRun(running.JobId, dryRunJson, running.Version);
        var completion = JsonSerializer.Serialize(new
        {
            baselineToken = baseline,
            assessmentIds = recordCorrectnessAssessment ? new[] { assessmentId } : Array.Empty<string>(),
            allWords = false,
            droppedGrammar = new DroppedGrammar([], 0),
            build = TrialBuildIdentity.Running(PanGlossExecutable.TryLocate()),
            reviewAfter = new[] { new ReviewAfterPartition("ws", afterObservations.Select(row => row.CaseKey).ToArray(), [assessmentId]) },
        }, MotifJson.CreateOptions());
        jobs.Transition(running.JobId, JobStatus.Completed, completion);
        var ledger = new TrialReviewLedger(job.JobId, reference, beforeObservations, afterObservations, []);
        var reportId = new TrialReviewPublisher(database)
            .PublishAsync(new ReviewPublishRequest(job.JobId), ledger).GetAwaiter().GetResult();
        PinReportParser(database, reportId, "green");
        return job.JobId;
    }

    [Fact]
    public void ApplyProposalWithNoTrialIsAllowedInAutonomousModeAndKeepsItsGate()
    {
        var proposalId = UseGatedMeasured();

        var refused = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("agent"), NoTrial: true));

        Assert.Equal("apply.trial-gate", refused.Refusal!.Code);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public async Task NoTrialWithForceIsRefusedBecauseForceAlreadySkipsMore()
    {
        var id = UsePlainTrial();
        var root = Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "no-trial-force-worker");

        var run = await CliInProcess.RunAsync(root, null, developerCommands: false,
            "apply", "--proposal", id, "--project", _fwDataPath, "--no-trial", "--force", "--json");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("--no-trial", run.Output + run.Error, StringComparison.Ordinal);
        Assert.Equal("proposed", GetRecord(id).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AGuideOnlyProposalAppliesAutonomouslyWithNoTrial(bool addsASource)
    {
        UseGuideBase();
        var proposalId = FinalizeAndTrial("guide-only", draft =>
        {
            var added = GdrAddCommands.Add(new GdrAddRequest(_fwDataPath, "Stems", Markdown: "### How it works\n\nStems are listed here.", Draft: draft), TestActors.Person);
            Assert.True(added.Succeeded, added.Refusal?.Message);
            if (!addsASource) return;
            var source = GuideSourceCommands.Add(new GuideSourceAddRequest(_fwDataPath, "grammar", "A Grammar of Koro",
                Citation: "Smith 1998", Edition: "2", Draft: draft), TestActors.Person);
            Assert.True(source.Succeeded, source.Refusal?.Message);
        });

        var applied = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Guide section"), NoTrial: false));

        Assert.True(applied.Succeeded, applied.Refusal?.Code + ": " + applied.Refusal?.Message);
        Assert.Equal("applied", GetRecord(proposalId).Status);
    }

    [Fact]
    public void ApplyProposalWithForceIsRefusedInAutonomousMode()
    {
        var proposalId = UsePlainTrial();

        var refused = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("agent"), Force: true));

        Assert.Equal("apply.autonomous-force", refused.Refusal!.Code);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void CoverageOnlyAssessmentsKeepApplyGatedAndExplainRequiredCorrectness()
    {
        var proposalId = UsePlainTrial();
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        RecordAssessment(proposalId, intentDigest, "Coverage", ("alpha", true));

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

        Assert.False(result.Succeeded);
        Assert.Equal("apply.not-ready", result.Refusal!.Code);
        Assert.Contains("Apply requires a Correctness Assessment", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("approved morphology comparisons", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("timing-only evidence cannot satisfy", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("no stems", result.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain($"trial {proposalId}", result.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("--force", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void ApplyIsRefusedWhenTheAssessmentMeasuredADifferentProjectStateThanTheCurrentOne()
    {
        var proposalId = UsePlainTrial();
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        PromotePrevious(("alpha", true));
        RecordAssessment(proposalId, intentDigest, "Correctness", baselineToken: """{"snapshot":"moved"}""",
            words: ("alpha", true));

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

        Assert.False(result.Succeeded);
        Assert.Equal("apply.not-ready", result.Refusal!.Code);
        Assert.Contains("not been re-run since the project moved", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void RegressionGated_WithoutAnOverride_RefusesAndNamesTheRegression()
    {
        var (proposalId, previousId) = UseRegressionGated();
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        RecordAssessment(proposalId, intentDigest, "Correctness", ("alpha", false));

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

        Assert.False(result.Succeeded);
        Assert.Equal("apply.regression", result.Refusal!.Code);
        Assert.Contains("regression", result.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("alpha", result.Refusal.Message, StringComparison.Ordinal);
        // Nothing moved: the previous Assessment is still current, and the Proposal was never applied.
        Assert.Equal(previousId, GetCurrentAssessmentId());
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void ANewerNotReadyAssessmentDoesNotHideAnOlderReadyOne_AndTheSweepKeepsTheOneRead()
    {
        var (proposalId, _) = UseRegressionGated();
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        using var parserScope = UseFixedDigestParser(out var parserPath);
        var firstSavedUtc = DateTimeOffset.UtcNow.AddSeconds(-10);
        var (olderReadyId, olderCoverageId) = RecordVerifiedAssessmentPairAt(
            proposalId, intentDigest, parserPath, firstSavedUtc, ("alpha", true));
        var newerRegressingId = RecordAssessmentAt(proposalId, intentDigest, "Correctness",
            firstSavedUtc.AddSeconds(1), ("alpha", false));

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Equal("applied", GetRecord(proposalId).Status);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var assessments = new AssessmentRepository(database);
        Assert.Equal(olderReadyId, assessments.GetCurrent()!.AssessmentId);
        Assert.Throws<KeyNotFoundException>(() => assessments.Get(newerRegressingId));
        Assert.Equal(new[] { olderReadyId, olderCoverageId }.OrderBy(id => id, StringComparer.Ordinal),
            assessments.ListByProposal(CanonicalId.Parse(proposalId))
                .Select(record => record.AssessmentId).OrderBy(id => id, StringComparer.Ordinal));
    }

    [Fact]
    public void WhenBothAssessmentsAreReadyTheNewestIsTheOneRead()
    {
        var (proposalId, _) = UseRegressionGated();
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        using var parserScope = UseFixedDigestParser(out var parserPath);
        var firstSavedUtc = DateTimeOffset.UtcNow.AddSeconds(-10);
        RecordVerifiedAssessmentPairAt(proposalId, intentDigest, parserPath, firstSavedUtc, ("alpha", true));
        var (newerId, _) = RecordVerifiedAssessmentPairAt(
            proposalId, intentDigest, parserPath, firstSavedUtc.AddSeconds(1), ("alpha", true));

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Equal(newerId, GetCurrentAssessmentId());
    }

    [Fact]
    public void WhenNoAssessmentIsReadyTheRefusalNamesTheNewestInItsFactsAndMessage()
    {
        var (proposalId, _) = UseRegressionGated();
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        var firstSavedUtc = DateTimeOffset.UtcNow.AddSeconds(-10);
        RecordAssessmentAt(proposalId, intentDigest, "Correctness", firstSavedUtc, ("alpha", false));
        var newestId = RecordAssessmentAt(proposalId, intentDigest, "Correctness",
            firstSavedUtc.AddSeconds(1), ("alpha", false));

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

        Assert.Equal("apply.regression", result.Refusal!.Code);
        Assert.Equal(newestId, result.Refusal.Facts["assessmentId"]);
        Assert.Equal(proposalId, result.Refusal.Facts["proposalId"]);
        Assert.Contains($"Apply read Correctness Assessment {newestId}", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("the other 1 Assessment(s) of this revision were checked too and none is ready",
            result.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void RegressionGated_WithForce_AppliesAnyway()
    {
        var (proposalId, _) = UseRegressionGated();
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        using var parserScope = UseFixedDigestParser(out var parserPath);
        var (candidateId, _) = RecordVerifiedAssessmentPair(proposalId, intentDigest, parserPath, ("alpha", false));

        var result = ProposalCommands.Apply(new ApplyRequest(
            _fwDataPath, ProductVersion, proposalId, TestActors.Person, Force: true));

        Assert.True(result.Succeeded);
        Assert.Equal("applied", GetRecord(proposalId).Status);
        Assert.Equal(candidateId, GetCurrentAssessmentId());
    }

    [Fact]
    public async Task ReleasedApplyProposalForceProcessConsumesBoundDryRunAndPersistsItsReceipt()
    {
        const bool force = true;
        var gloss = SharedPlainGloss;
        var id = UsePlainTrial();
        var root = Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "released-plain-apply-worker");
        var arguments = new List<string> { "apply", "--proposal", id, "--project", _fwDataPath, "--json" };
        var plain = await CliInProcess.RunAsync(root, null, developerCommands: false, arguments.ToArray());
        Assert.Equal(2, plain.ExitCode);
        Assert.Empty(plain.Output);
        Assert.Equal("apply.trial-missing", ProjectionJson.Deserialize<FailureEnvelope>(plain.Error)!.Code);
        arguments.Add("--force");

        var applied = await CliInProcess.RunAsync(root, null, developerCommands: false, arguments.ToArray());

        Assert.True(applied.ExitCode == 0, applied.Error + applied.Output);
        Assert.Empty(applied.Error);
        var response = ProjectionJson.Deserialize<ApplyPendingResult>(applied.Output)!;
        Assert.True(response.Ok);
        Assert.True(response.Applied);
        Assert.Equal(id, response.Receipt!.ProposalId);
        Assert.Equal(force, response.Receipt.Readiness!.Forced);
        Assert.Equal("applied", GetRecord(id).Status);
        using var cache = new FwDataProjectLoader().LoadScratchCopy(_fwDataPath);
        Assert.Equal(gloss, cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(_seed.FirstSenseId)
            .Gloss.get_String(cache.WritingSystemFactory.GetWsFromStr(NewLangProjFixture.AnalysisTag)).Text);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Receipts WHERE ProposalId = $id;";
        command.Parameters.AddWithValue("$id", id);
        Assert.Equal(1L, command.ExecuteScalar());
    }

    // The rig gate's flag set: --proposal, --project, --force, --json.
    [Fact]
    public async Task TheRigGateFlagSetAppliesTheBoundDryRunWithReadinessSkipped()
    {
        var id = UsePlainTrial();
        var root = Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "rig-gate-worker");

        var applied = await CliInProcess.RunAsync(root, null, developerCommands: false,
            "apply", "--proposal", id, "--project", _fwDataPath, "--force", "--json");

        Assert.Equal(0, applied.ExitCode);
        Assert.Empty(applied.Error);
        var response = ProjectionJson.Deserialize<ApplyPendingResult>(applied.Output)!;
        Assert.True(response.Applied);
        Assert.True(response.Receipt!.Readiness!.Forced);
        Assert.Equal(id, response.Receipt.ProposalId);
        Assert.NotNull(response.Timings);
        Assert.True(response.Timings!.TotalSeconds >= 0);
        Assert.Equal(1, response.Timings.ProjectLoads);
        Assert.True(response.Timings.Stages.ContainsKey("liblcm-load"));
        Assert.Equal("applied", GetRecord(id).Status);
    }

    [Fact]
    public async Task ReleasedApplyProposalForceCannotOverrideProjectDrift()
    {
        var id = UsePlainTrial();
        var loader = new FwDataProjectLoader();
        using (var cacheLease = ProjectApplyLease.TryAcquire(_fwDataPath)!)
        using (var cache = loader.LoadCacheForWrite(_fwDataPath, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(_seed.FirstSenseId).Gloss
                    .set_String(cache.WritingSystemFactory.GetWsFromStr(NewLangProjFixture.AnalysisTag),
                        TsStringUtils.MakeString("FieldWorks edit after Dry Run", cache.DefaultAnalWs)));
            loader.Save(cache);
        }
        var bytes = File.ReadAllBytes(_fwDataPath);
        var root = Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "released-drift-worker");

        var refused = await CliInProcess.RunAsync(root, null, developerCommands: false,
            "apply", "--proposal", id, "--project", _fwDataPath, "--force", "--json");

        Assert.NotEqual(0, refused.ExitCode);
        Assert.Empty(refused.Output);
        var failure = ProjectionJson.Deserialize<FailureEnvelope>(refused.Error)!;
        Assert.Equal("apply.precondition-failed", failure.Code);
        Assert.Equal(bytes, File.ReadAllBytes(_fwDataPath));
        Assert.Equal("proposed", GetRecord(id).Status);
    }

    [Theory]
    [InlineData("loss")]
    [InlineData("failed-latest")]
    public void AnAgentApplyOfAMisspellingIsRefusedForThePersonsApprovalWhateverTheTrial(string scenario)
    {
        var (proposalId, wordformGuid) = UseMisspellingMeasured();
        RecordGate(proposalId, scenario);

        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Mark the misspelling")));

        Assert.False(result.Succeeded);
        Assert.Equal(RefusalCodes.ApplyPersonApprovalsNeedPerson, result.Refusal!.Code);
        Assert.Equal(0, SpellingStatusOf(wordformGuid));
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void AnAgentStillCannotApplyThroughTheAgentSurface()
    {
        Assert.Equal(SIL.Motif.Commands.Catalog.AgentClass.HumanOnly,
            SIL.Motif.Commands.Catalog.CommandCatalog.All.Single(command => command.Name == "apply --proposal").Agent);
        Assert.Equal(SIL.Motif.Commands.Catalog.AgentClass.Draft,
            SIL.Motif.Commands.Catalog.CommandCatalog.All.Single(command => command.Name == "compose-edit-analysis-decision").Agent);
    }

    [Fact]
    public void ApplyRefusesProjectDriftAsAPreconditionNotAnUntrustworthyCache()
    {
        var id = UsePlainTrial();
        var loader = new FwDataProjectLoader();
        using (var cacheLease = ProjectApplyLease.TryAcquire(_fwDataPath)!)
        using (var cache = loader.LoadCacheForWrite(_fwDataPath, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(_seed.FirstSenseId).Gloss
                    .set_String(cache.WritingSystemFactory.GetWsFromStr(NewLangProjFixture.AnalysisTag),
                        TsStringUtils.MakeString("FieldWorks edit after Dry Run", cache.DefaultAnalWs)));
            loader.Save(cache);
        }

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, id, TestActors.Person, Force: true));

        Assert.False(result.Succeeded);
        Assert.Equal("apply.precondition-failed", result.Refusal!.Code);
        Assert.NotEqual(FailureReason.StoreInconsistent, result.Refusal.Reason);
        Assert.DoesNotContain("no longer trustworthy", result.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplyRefusesATargetDeletedAfterTheDryRunWithItsPreconditionKind()
    {
        var id = UsePlainTrial();
        var loader = new FwDataProjectLoader();
        using (var cacheLease = ProjectApplyLease.TryAcquire(_fwDataPath)!)
        using (var cache = loader.LoadCacheForWrite(_fwDataPath, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(_seed.FirstSenseId).Delete());
            loader.Save(cache);
        }

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, id, TestActors.Person, Force: true));

        Assert.False(result.Succeeded);
        Assert.Equal("apply.precondition-failed", result.Refusal!.Code);
        Assert.Equal("target-gone", result.Refusal.Facts["precondition"]);
        Assert.Equal(CanonicalId.FromGuid(_seed.FirstSenseId).Value, result.Refusal.Facts["target"]);
        Assert.True(result.Refusal.Facts.ContainsKey("operationId"));
        Assert.Equal(id, result.Refusal.Facts["proposalId"]);
    }

    private IDisposable UseFixedDigestParser(out string parserPath)
    {
        var dir = Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "verified-parser-" + Guid.NewGuid().ToString("N"));
        parserPath = FakeParser.Copy(dir);
        FakeParser.WriteGrammarDigest(parserPath, new string('b', 64));
        return AmbientEnvironment.Push(new Dictionary<string, string?> { [PanGlossExecutable.PathVariable] = parserPath });
    }

    private (string CorrectnessId, string CoverageId) RecordVerifiedAssessmentPairAt(
        string proposalId, string intentDigest, string parserPath, DateTimeOffset savedUtc,
        params (string Word, bool Analysed)[] words)
    {
        var pair = RecordVerifiedAssessmentPair(proposalId, intentDigest, parserPath, words);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Assessments SET SavedUtc = $savedUtc WHERE AssessmentId IN ($correctness, $coverage);";
        command.Parameters.AddWithValue("$savedUtc",
            savedUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$correctness", pair.CorrectnessId);
        command.Parameters.AddWithValue("$coverage", pair.CoverageId);
        command.ExecuteNonQuery();
        return pair;
    }

    private (string CorrectnessId, string CoverageId) RecordVerifiedAssessmentPair(
        string proposalId, string intentDigest, string parserPath, params (string Word, bool Analysed)[] words)
    {
        var wordList = words.Select(w => w.Word).ToArray();
        var selection = Selection.Create("test", wordList);
        var assessedWords = words.Select(w => CorrectnessFixture.Word(w.Word, w.Analysed)).ToArray();
        string expectations;
        using (var cache = new FwDataProjectLoader().LoadCache(_fwDataPath))
            expectations = SIL.Motif.Host.Analysis.ApprovedExpectationsDigest.Compute(
                SIL.Motif.Host.Analysis.ApprovedMorphologyReader.Read(cache,
                    SIL.Motif.Host.Analysis.ApprovedMorphologyReader.FormsOf(wordList)));
        var invocation = new BatchInvocationEvidence(
            InvocationId: "inv-" + Guid.NewGuid().ToString("N"),
            SourcePath: null,
            SourceBytesSha256: GrammarSha,
            ExecutableBytesSha256: BatchInvocationEvidence.DigestFile(parserPath),
            WordsPath: null,
            WordsSha256: "sha256:" + new string('1', 64),
            TsvPath: null,
            TsvSha256: "sha256:" + new string('2', 64),
            StandardErrorPath: null,
            StandardErrorSha256: "sha256:" + new string('3', 64),
            PerWordTimeoutMs: 1000,
            PerWordParserWorkLimit: new SIL.Motif.Contract.Assess.ParserWorkLimit(200_000),
            Threads: 1)
        {
            ExecutableVersion = FakeParser.ReadVersion(parserPath),
            ApprovedExpectationsSha256 = expectations,
            GrammarDigest = "sha256:" + new string('b', 64),
            GrammarDigestSemantics = PanGlossInterfaceVersions.GrammarDigestSemantics,
        };
        var coverageId = CanonicalId.Mint("assessment/").Value;
        var correctnessId = CanonicalId.Mint("assessment/").Value;
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
        {
            var project = new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath));
            var baselineToken = JsonSerializer.Serialize(new BaselineRepository(database)
                .GetCurrent(ProjectWorkspaceKey.Compute(project))!.Token, MotifJson.CreateOptions());
            var repository = new AssessmentRepository(database);
            foreach (var (id, kind) in new[] { (coverageId, "Coverage"), (correctnessId, "Correctness") })
            {
                repository.Record(new NewAssessmentRecord(
                    AssessmentId: id,
                    ProposalId: CanonicalId.Parse(proposalId),
                    ProposalIntentDigest: intentDigest,
                    Assessor: "pangloss",
                    Kind: kind,
                    ScopeJson: """{"perWordLimitMs":1000,"perWordParserWorkLimit":{"steps":200000,"isUnbounded":false}}""",
                    ScopeDigest: "sha256:" + new string('a', 64),
                    Subject: new AssessmentSubject.Words(selection, "none", "1"),
                    BaselineToken: baselineToken,
                    OutcomeDigest: "sha256:" + new string('b', 64),
                    SemanticDigest: "sha256:" + new string('c', 64),
                    GrammarSourceSha256: GrammarSha,
                    ModelFingerprint: "model",
                    Pipeline: "pipeline",
                    DiagnosticCount: 0,
                    Material: new AssessmentRecordMaterial.Words(assessedWords, invocation)
                ));
            }
        }
        StoredTrialJob.Record(_fwDataPath, proposalId, correctnessId);
        return (correctnessId, coverageId);
    }

    private string RecordAssessmentAt(string proposalId, string intentDigest, string kind, DateTimeOffset savedUtc,
        params (string Word, bool Analysed)[] words)
    {
        var assessmentId = RecordAssessment(proposalId, intentDigest, kind, words);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Assessments SET SavedUtc = $savedUtc WHERE AssessmentId = $assessmentId;";
        command.Parameters.AddWithValue("$savedUtc",
            savedUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$assessmentId", assessmentId);
        command.ExecuteNonQuery();
        return assessmentId;
    }
}
