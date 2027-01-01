using System.Text.RegularExpressions;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Review;
using SIL.Motif.Model.Receipts;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>Second readings and capped words declared on a finished Trial with <c>proposal trial --refresh-report</c>.</summary>
public sealed partial class AutonomousApplyGateMatrixTests
{
    [Fact]
    public void ADoubledWordHeldThenDeclaredOnTheSavedTrialApplies()
    {
        using var trial = DeclarableTrial.Record("doubled");
        Assert.Contains("alpha", trial.Refusal(), StringComparison.Ordinal);

        var run = trial.Refresh("--expect-gold-doubled", "alpha\ta real second reading\n");

        Assert.True(run.ExitCode == 0, run.Output + run.Error);
        var report = trial.Latest();
        Assert.Equal(TrialGateState.Green, report.Gate!.State);
        Assert.Equal(["alpha\ta real second reading"], report.HeldWaivedWords);
        var declared = Assert.Single(report.LaterDeclarations!);
        Assert.Equal(TrialDeclarationKinds.GoldDoubled, declared.Kind);
        Assert.StartsWith("cli:", declared.DeclaredBy, StringComparison.Ordinal);
        Assert.NotEmpty(declared.DeclaredUtc);
        Assert.Equal(["alpha\ta real second reading"], declared.Lines);
        Assert.Empty(declared.NotMeasured);
        var waiver = trial.Green();
        Assert.Equal(["alpha\ta real second reading"], waiver.GoldDoubled);
        Assert.Equal(declared.DeclaredBy, Assert.Single(waiver.LaterDeclarations!).DeclaredBy);
        var echo = AutonomousTrialGate.EchoOf(waiver)!;
        Assert.Equal(["alpha\ta real second reading"], Assert.Single(echo.LaterDeclarations!).Lines);
        Assert.Equal(waiver.DeclaredSetsDigest, echo.Digest);
    }

    [Fact]
    public void ACappedWordHeldThenDeclaredOnTheSavedTrialApplies()
    {
        using var trial = DeclarableTrial.Record("capped");
        Assert.Contains("beta", trial.Latest().Gate!.StoppedWords);
        Assert.Contains("--refresh-report --expect-capped", trial.Latest().Gate!.Reason, StringComparison.Ordinal);

        var run = trial.Refresh("--expect-capped", "beta\n");

        Assert.True(run.ExitCode == 0, run.Output + run.Error);
        var report = trial.Latest();
        Assert.Equal(TrialGateState.Green, report.Gate!.State);
        Assert.Equal(["beta\twork-limit; parsed before"], report.ExpectedCappedWords);
        Assert.Equal(TrialDeclarationKinds.ExpectedCapped, Assert.Single(report.LaterDeclarations!).Kind);
        Assert.Equal(["beta\twork-limit; parsed before"], trial.Green().ExpectedCapped);
    }

    [Fact]
    public void AWorkRiseHeldThenDeclaredOnTheSavedTrialApplies()
    {
        using var trial = DeclarableTrial.Record("work");
        var (refusal, _) = trial.Check();
        Assert.Contains("Parser work rose to 4.00x", refusal, StringComparison.Ordinal);
        Assert.Contains("--expect-work", refusal, StringComparison.Ordinal);

        var run = trial.Refresh(more: ["--expect-work", "the new rule is meant to search more"]);

        Assert.True(run.ExitCode == 0, run.Output + run.Error);
        var waiver = trial.Green();
        Assert.Equal("the new rule is meant to search more", waiver.ExpectedWork);
        var echo = AutonomousTrialGate.EchoOf(waiver)!;
        Assert.Equal("the new rule is meant to search more", echo.ExpectedWork);
        Assert.Equal(waiver.DeclaredSetsDigest, echo.Digest);
    }

    [Fact]
    public void ARefreshOfOneKindKeepsTheOtherKindsAndReplacesItsOwn()
    {
        using var trial = DeclarableTrial.Record("doubled+capped");

        Assert.Equal(0, trial.Refresh("--expect-gold-doubled", "alpha\tintended\n").ExitCode);
        Assert.NotEqual(TrialGateState.Green, trial.Latest().Gate!.State);
        Assert.Equal(0, trial.Refresh("--expect-capped", "beta\n").ExitCode);

        Assert.Equal(TrialGateState.Green, trial.Latest().Gate!.State);
        Assert.Equal([TrialDeclarationKinds.GoldDoubled, TrialDeclarationKinds.ExpectedCapped],
            trial.Latest().LaterDeclarations!.Select(item => item.Kind));
        // A refresh that declares nothing, or repeats a list, publishes nothing new.
        var reportId = trial.Latest().ReportId;
        Assert.Equal(0, trial.Refresh().ExitCode);
        Assert.Equal(0, trial.Refresh("--expect-gold-doubled", "alpha\tintended\n").ExitCode);
        Assert.Equal(reportId, trial.Latest().ReportId);
        // A new list of one kind replaces that kind only; an empty one withdraws it.
        Assert.Equal(0, trial.Refresh("--expect-gold-doubled", "alpha\ta clearer reason\n").ExitCode);
        Assert.Equal(["alpha\ta clearer reason"], trial.Green().GoldDoubled);
        Assert.Equal(0, trial.Refresh("--expect-gold-doubled", "").ExitCode);
        Assert.Equal(["alpha"], trial.Latest().HeldWords);
        Assert.Equal([TrialDeclarationKinds.ExpectedCapped], trial.Latest().LaterDeclarations!.Select(item => item.Kind));
    }

    [Theory]
    [InlineData("beta\tintended\n")]
    [InlineData("word\treason\nbeta\tintended\n")]
    public void ARefreshReadsAnExpectLossFileAsATrialDoes(string lines)
    {
        using var trial = DeclarableTrial.Record("lost");

        Assert.Equal(0, trial.Refresh("--expect-loss", lines).ExitCode);

        Assert.Equal(TrialGateState.Green, trial.Latest().Gate!.State);
        Assert.Equal(["beta"], trial.Latest().LossDeclarations!.AfterTrialExcused);
    }

    [Fact]
    public void AnIdTheWordDidNotLoseExcusesNothing()
    {
        using var trial = DeclarableTrial.Record("lost");
        var absent = "sha256:" + new string('0', 64);

        Assert.Equal(0, trial.Refresh("--expect-loss", "beta\t" + absent + "\tintended\n").ExitCode);

        Assert.Equal(TrialGateState.Loss, trial.Latest().Gate!.State);
        var refused = Assert.Single(trial.Latest().LossDeclarations!.AfterTrialRefused);
        Assert.Contains("analysis-id-not-lost: " + absent, refused, StringComparison.Ordinal);
    }

    [Fact]
    public void AnIdLineExcusesOnlyTheReadingItNames()
    {
        using var trial = DeclarableTrial.Record("lost+two-readings");
        Assert.Equal(0, trial.Refresh("--expect-loss", "beta\tsha256:" + new string('0', 64) + "\n").ExitCode);
        var lost = Regex.Matches(Assert.Single(trial.Latest().LossDeclarations!.AfterTrialRefused)
            .Split("unnamed-lost-readings: ")[1], "sha256:[0-9a-f]{64}").Select(match => match.Value).ToArray();
        Assert.Equal(2, lost.Length);

        Assert.Equal(0, trial.Refresh("--expect-loss", "beta\t" + lost[0] + "\n").ExitCode);
        Assert.Equal(TrialGateState.Loss, trial.Latest().Gate!.State);
        Assert.Contains("unnamed-lost-readings: " + lost[1],
            Assert.Single(trial.Latest().LossDeclarations!.AfterTrialRefused), StringComparison.Ordinal);

        Assert.Equal(0, trial.Refresh("--expect-loss", "beta\t" + lost[0] + "\nbeta\t" + lost[1] + "\tintended\n").ExitCode);
        Assert.Equal(TrialGateState.Green, trial.Latest().Gate!.State);
    }

    [Theory]
    [InlineData("beta\tno-such-reading\tintended\n")]
    [InlineData("beta\tsha256:abc\n")]
    public void AMalformedIdIsRefusedWithItsLine(string line)
    {
        using var trial = DeclarableTrial.Record("lost");

        var run = trial.Refresh("--expect-loss", "\n" + line);

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("Line 2", run.Error, StringComparison.Ordinal);
    }

    private static readonly string AnId = "sha256:" + new string('a', 64);
    private static readonly string AMotifId =
        CanonicalId.FromGuid(new Guid("11111111-2222-3333-4444-555555555555")).Value;

    // What each --expect-loss line declares, as word, id and reason; null when the file is refused.
    public static TheoryData<string, string?> LossLines => new()
    {
        { "beta", "beta" },
        { "beta\tintended", "beta\t\tintended" },
        { "beta\t" + AnId, "beta\t" + AnId },
        { "beta\t" + AnId + "\tintended", "beta\t" + AnId + "\tintended" },
        { "beta\t\tintended", "beta\t\tintended" },
        { "word\treason\nbeta\tintended", "beta\t\tintended" },
        { "word\tanalysisId\nbeta\t" + AnId, "beta\t" + AnId },
        { "beta\tSHA256:" + new string('A', 64), null },
        { "beta\t" + new string('a', 64), null },
        { "beta\tsha256:abc", null },
        { "beta\tno-such-reading\tintended", null },
        { "beta\t\t" + AnId, null },
        { "beta\t" + AnId + "\t" + AnId, null },
        { "word\treason\nbeta\t" + AnId, null },
        { "beta\t@allomorph:" + AMotifId, null },
        { "beta\tmsa:" + AMotifId, null },
        { "beta\t0123456789abcdef", null },
        { "beta\t" + new string('a', 40), null },
        // Words that only could be Motif ids, and name nothing, stay reasons.
        { "beta\tcounterrevolutionaries", "beta\t\tcounterrevolutionaries" },
        { "beta\t" + AMotifId, "beta\t\t" + AMotifId },
    };

    [Theory]
    [MemberData(nameof(LossLines))]
    public void ARefreshReadsEachLossLine(string lines, string? declared)
    {
        using var trial = DeclarableTrial.Record("lost");

        var run = trial.Refresh("--expect-loss", lines + "\n");

        if (declared is null)
        {
            Assert.NotEqual(0, run.ExitCode);
            Assert.Contains("Line " + lines.Split('\n').Length, run.Error, StringComparison.Ordinal);
            return;
        }
        Assert.Equal(0, run.ExitCode);
        Assert.Equal([declared], Assert.Single(trial.Latest().LaterDeclarations!).Lines);
    }

    [Fact]
    public void ATrialQueuedWithOneOfTwoLostReadingsHoldsTheWord()
    {
        string[] lost;
        using (var probe = DeclarableTrial.Record("lost+two-readings", declared: ["beta\t" + AnId]))
        {
            Assert.Equal(TrialGateState.Loss, probe.Latest().Gate!.State);
            lost = Regex.Matches(Assert.Single(probe.Latest().LossDeclarations!.AfterTrialRefused)
                .Split("unnamed-lost-readings: ")[1], "sha256:[0-9a-f]{64}").Select(match => match.Value).ToArray();
        }
        Assert.Equal(2, lost.Length);

        using (var one = DeclarableTrial.Record("lost+two-readings", declared: ["beta\t" + lost[0]]))
        {
            Assert.Equal(TrialGateState.Loss, one.Latest().Gate!.State);
            Assert.Equal(["beta\t" + lost[0]], one.Latest().LossDeclarations!.StartTime);
        }

        using var both = DeclarableTrial.Record("lost+two-readings", declared: ["beta\t" + lost[0], "beta\t" + lost[1]]);
        Assert.Equal(TrialGateState.Green, both.Latest().Gate!.State);
        var waived = Assert.Single(both.Green().Losses);
        Assert.Equal("start-time", waived.Source);
        Assert.Equal(lost.Order(StringComparer.Ordinal), waived.AnalysisIds);
    }

    [Fact]
    public void ALaterLineCompletesWhatATrialWasQueuedWith()
    {
        using var trial = DeclarableTrial.Record("lost+two-readings", declared: ["beta\t" + AnId]);
        var lost = Regex.Matches(Assert.Single(trial.Latest().LossDeclarations!.AfterTrialRefused)
            .Split("unnamed-lost-readings: ")[1], "sha256:[0-9a-f]{64}").Select(match => match.Value).ToArray();

        Assert.Equal(0, trial.Refresh("--expect-loss",
            "beta\t" + lost[0] + "\tretired\nbeta\t" + lost[1] + "\n").ExitCode);

        // The queued id the word never lost is still reported; every Reading it did lose is now named.
        Assert.Equal(TrialGateState.Green, trial.Latest().Gate!.State);
        var waived = Assert.Single(trial.Green().Losses);
        Assert.Equal("after-trial", waived.Source);
        Assert.Contains("beta\t" + lost[0] + "\tretired", Assert.Single(trial.Latest().LaterDeclarations!).Lines);
    }

    [Fact]
    public void ALaterDeclarationKeepsAnEarlierLoss()
    {
        using var trial = DeclarableTrial.Record("doubled+lost");

        Assert.Equal(0, trial.Refresh("--expect-loss", "beta\n").ExitCode);
        Assert.Equal(0, trial.Refresh("--expect-gold-doubled", "alpha\tintended\n").ExitCode);

        Assert.Equal(TrialGateState.Green, trial.Latest().Gate!.State);
        Assert.Equal(["beta"], trial.Latest().LossDeclarations!.AfterTrialExcused);
        Assert.Equal(["beta"], trial.Green().Losses.Select(loss => loss.Word));
    }

    [Fact]
    public void DeclaringAnotherWordStillHoldsTheUndeclaredOne()
    {
        using var trial = DeclarableTrial.Record("doubled");

        Assert.Equal(0, trial.Refresh("--expect-gold-doubled", "beta\tnot the doubled word\ngamme\tmistyped\n").ExitCode);

        var report = trial.Latest();
        Assert.Equal(["alpha"], report.HeldWords);
        Assert.Null(report.HeldWaivedWords);
        Assert.Equal(["gamme"], Assert.Single(report.LaterDeclarations!).NotMeasured);
        Assert.Contains("alpha", trial.Refusal(), StringComparison.Ordinal);
    }

    [Fact]
    public void ACappedDeclarationOfAWordThatParsedIsOnlyNoted()
    {
        using var trial = DeclarableTrial.Record("capped");

        Assert.Equal(0, trial.Refresh("--expect-capped", "alpha\n").ExitCode);

        Assert.Equal(["alpha"], trial.Latest().DeclaredCappedButParsed);
        Assert.Contains("beta", trial.Latest().Gate!.StoppedWords);
    }

    [Theory]
    [InlineData("--expect-gold-doubled", "alpha\treason\n")]
    [InlineData("--expect-capped", "beta\n")]
    public void ADeclarationIsRefusedForOtherDeclaredSetsOrAnotherBuild(string flag, string lines)
    {
        using var trial = DeclarableTrial.Record("doubled+capped");
        var otherSets = trial.Refresh(flag, lines, "--expect-declared-sets", new string('a', 64));
        Assert.NotEqual(0, otherSets.ExitCode);
        Assert.Contains("declared", otherSets.Output + otherSets.Error, StringComparison.Ordinal);
        Assert.Null(trial.Latest().LaterDeclarations);

        using var otherBuild = DeclarableTrial.Record("doubled+capped", "other-sha");
        var refused = otherBuild.Refresh(flag, lines);
        Assert.NotEqual(0, refused.ExitCode);
        Assert.Contains("the Motif build differs", refused.Output + refused.Error, StringComparison.Ordinal);
        Assert.Null(otherBuild.Latest().LaterDeclarations);
    }

    [Theory]
    [InlineData("--expect-gold-doubled", "alpha with no reason\n")]
    [InlineData("--expect-capped", null)]
    public void AnUnreadableDeclarationFileDeclaresNothing(string flag, string? lines)
    {
        using var trial = DeclarableTrial.Record("doubled");

        var run = trial.Refresh(flag, lines);

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains(flag, run.Output + run.Error, StringComparison.Ordinal);
        Assert.Null(trial.Latest().LaterDeclarations);
    }

    [Fact]
    public void AnAgentDeclaresAsItMayALoss()
    {
        using var trial = DeclarableTrial.Record("doubled");

        Assert.Equal(0, trial.Refresh("--expect-gold-doubled", "alpha\tintended\n", "--autonomous").ExitCode);

        Assert.True(Assert.Single(trial.Latest().LaterDeclarations!).DeclaredBy.Length > 0);
        Assert.Equal(TrialGateState.Green, trial.Latest().Gate!.State);
    }

    [Fact]
    public void ARedeclarationAfterAWithdrawalIsCreditedToWhoeverRedeclared()
    {
        using var trial = DeclarableTrial.Record("capped");
        var first = trial.Declare("cli:first", capped: ["beta"]);
        trial.Declare("cli:first", capped: []);

        var again = trial.Declare("cli:second", capped: ["beta"]);

        Assert.NotEqual(first.ReportId, again.ReportId);
        Assert.Equal("cli:second", Assert.Single(again.LaterDeclarations!).DeclaredBy);
        Assert.Equal("cli:second", Assert.Single(trial.Green().LaterDeclarations!).DeclaredBy);
    }

    [Fact]
    public void ARefreshOverlappingAWithdrawalDoesNotBringItBack()
    {
        using var trial = DeclarableTrial.Record("doubled+lost");
        trial.Declare("cli:first", losses: ["beta"]);
        TrialReviewPublisher.BeforeStoringForTests.Value = () =>
        {
            TrialReviewPublisher.BeforeStoringForTests.Value = null;
            trial.Declare("cli:second", losses: []);
        };

        var report = trial.Declare("cli:third", gold: ["alpha\tintended"]);

        Assert.Equal([TrialDeclarationKinds.GoldDoubled], report.LaterDeclarations!.Select(item => item.Kind));
        Assert.Equal(TrialGateState.Loss, report.Gate!.State);
        Assert.NotNull(trial.Check().Refusal);
    }

    [Fact]
    public void ARefreshThatIsAlwaysOvertakenIsRefusedAsBusy()
    {
        using var trial = DeclarableTrial.Record("doubled+capped");
        var turn = 0;
        void Overtake()
        {
            TrialReviewPublisher.BeforeStoringForTests.Value = null;
            trial.Declare("cli:other", gold: ["alpha\treason " + turn++]);
            TrialReviewPublisher.BeforeStoringForTests.Value = Overtake;
        }
        TrialReviewPublisher.BeforeStoringForTests.Value = Overtake;

        var outcome = trial.Produce("cli:first", capped: ["beta"]);
        TrialReviewPublisher.BeforeStoringForTests.Value = null;

        Assert.Equal(RefusalCodes.ProjectBusy, outcome.Refusal?.Code);
        Assert.DoesNotContain(trial.Latest().LaterDeclarations!, item => item.Kind == TrialDeclarationKinds.ExpectedCapped);
    }

    [Theory]
    [InlineData("capped", "--expect-capped", "beta\n")]
    [InlineData("lost", "--expect-loss", "beta\n")]
    public void AnEmptyFileWithdrawsWhatWasDeclared(string scenario, string flag, string lines)
    {
        using var trial = DeclarableTrial.Record(scenario);
        Assert.Equal(0, trial.Refresh().ExitCode);
        var undeclared = trial.Latest();
        Assert.Equal(0, trial.Refresh(flag, lines).ExitCode);
        Assert.Equal(TrialGateState.Green, trial.Latest().Gate!.State);

        Assert.Equal(0, trial.Refresh(flag, "").ExitCode);

        Assert.Equal(undeclared.ReportId, trial.Latest().ReportId);
        Assert.Null(trial.Latest().LaterDeclarations);
        Assert.NotEqual(TrialGateState.Green, trial.Latest().Gate!.State);
    }

    [Fact]
    public void ADeclarationInCapitalsDoesNotExcuseTheWord()
    {
        using var trial = DeclarableTrial.Record("doubled");

        Assert.Equal(0, trial.Refresh("--expect-gold-doubled", "ALPHA\tintended\n").ExitCode);

        Assert.Equal(["alpha"], trial.Latest().HeldWords);
        Assert.Equal(["ALPHA"], Assert.Single(trial.Latest().LaterDeclarations!).NotMeasured);
    }

    [Theory]
    [InlineData("doubled+old-baseline")]
    [InlineData("doubled+old-revision")]
    public void ADeclarationDoesNotLiftTheRefusalOfAChangedProposalOrBaseline(string scenario)
    {
        using var trial = DeclarableTrial.Record(scenario);
        var before = trial.Check().Refusal;

        trial.Refresh("--expect-gold-doubled", "alpha\tintended\n");

        Assert.NotNull(before);
        Assert.NotNull(trial.Check().Refusal);
    }

    [Theory]
    [InlineData("doubled", "gold")]
    [InlineData("capped", "capped")]
    [InlineData("lost", "loss")]
    [InlineData("doubled+capped+lost", "loss+gold+capped")]
    public void ANewlyParsingNegativeStaysHeldAfterLaterDeclarations(string scenario, string kinds)
    {
        foreach (var parses in new[] { false, true })
        {
            using var trial = DeclarableTrial.Record(scenario, shape:
                [new("alpha", "pp"), new("beta", "pp"), new("gamma", "pp"), new("zzz", parses ? "np" : "nn", Negative: true)]);

            var report = trial.Declare("cli:first",
                losses: kinds.Contains("loss") ? ["gamma", "zzz"] : null,
                gold: kinds.Contains("gold") ? ["alpha\tintended", "zzz\tintended"] : null,
                capped: kinds.Contains("capped") ? ["beta", "zzz"] : null);

            // Without the new parse the same declarations clear the gate, so only the negative word holds it.
            if (!parses)
            {
                Assert.Equal(TrialGateState.Green, report.Gate!.State);
                trial.Green();
                continue;
            }
            Assert.Equal(TrialGateState.Unmeasured, report.Gate!.State);
            Assert.Contains("never (1 word(s): zzz)", report.Gate.Reason, StringComparison.Ordinal);
            Assert.Contains("never (1 word(s): zzz)", trial.Check().Refusal, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("Alpha", "loss")]
    [InlineData("alpha", "loss")]
    [InlineData("Alpha", "loss+gold+capped")]
    [InlineData("alpha", "loss+gold+capped")]
    public void ALostLowercaseFormStaysALossAfterLaterDeclarations(string spelling, string kinds)
    {
        using var trial = DeclarableTrial.Record("green", shape: [new("Alpha", "rr", "pn"), new("beta", "pp")]);

        var report = trial.Declare("cli:first", losses: [spelling],
            gold: kinds.Contains("gold") ? [spelling + "\tintended"] : null,
            capped: kinds.Contains("capped") ? [spelling] : null);

        Assert.Equal(TrialGateState.Loss, report.Gate!.State);
        Assert.Equal(["alpha"], report.Gate.UnexpectedLosses);
        Assert.NotNull(trial.Check().Refusal);
    }

    [Theory]
    [InlineData("loss")]
    [InlineData("loss+gold+capped")]
    public void AnUnmeasuredLowercaseFormStaysHeldAfterLaterDeclarations(string kinds)
    {
        using var trial = DeclarableTrial.Record("lost", shape: [new("Alpha", "rr", "r-"), new("beta", "pp")]);
        string[] named = ["beta", "Alpha", "alpha"];

        var report = trial.Declare("cli:first", losses: named,
            gold: kinds.Contains("gold") ? named.Select(word => word + "\tintended").ToArray() : null,
            capped: kinds.Contains("capped") ? named : null);

        Assert.Equal(TrialGateState.Unmeasured, report.Gate!.State);
        Assert.Contains("lowercase form", report.Gate.Reason, StringComparison.Ordinal);
        Assert.Contains("lowercase form", trial.Check().Refusal, StringComparison.Ordinal);
    }

    private sealed class DeclarableTrial : IDisposable
    {
        private readonly SqliteProjectFixture _fixture = new();
        private readonly ProjectLocator _project;
        private readonly string _key, _proposalId;
        private int _files;

        private DeclarableTrial(string scenario, string build, GateWord[]? shape, string[]? declared = null)
        {
            WriteGateConfiguration(_fixture.Project, shape, declareNegative: true);
            _project = new ProjectLocator(_fixture.Project, Path.GetFileNameWithoutExtension(_fixture.Project));
            _key = ProjectWorkspaceKey.Compute(_project);
            _proposalId = SeedProposalAndBaseline(_fixture.Project, _project, _key, realIntent: true);
            RecordGate(_fixture.Project, _project, _key, _proposalId, scenario, build, shape, declared);
        }

        internal static DeclarableTrial Record(string scenario, string build = "current", GateWord[]? shape = null,
            string[]? declared = null) => new(scenario, build, shape, declared);

        private string Folder => Path.GetDirectoryName(_fixture.Project)!;

        /// <summary>Runs <c>proposal trial --refresh-report</c>, with a file of <paramref name="lines"/> for <paramref name="flag"/>; null lines name no file.</summary>
        internal CliProcessResult Refresh(string? flag = null, string? lines = null, params string[] more)
        {
            var arguments = new List<string> { "proposal", "trial", "--project", _fixture.Project, _proposalId, "--refresh-report" };
            if (flag is not null)
            {
                var file = Path.Combine(Folder, "declared-" + _files++ + ".txt");
                if (lines is not null) File.WriteAllText(file, lines);
                arguments.AddRange([flag, file]);
            }
            var run = CliInProcess.Run(Folder, null, false, [.. arguments, .. more]);
            if (run.ExitCode == 0)
            {
                // Pins the refreshed report to the running parser, as the recorded one is.
                using var database = ProjectMotifDatabase.Open(_fixture.Project);
                PinReportParser(database, new ReviewReportId(Latest(database).ReportId), "green");
            }
            return run;
        }

        private ReportView Latest(SIL.Motif.Host.Store.MotifDatabase database)
        {
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT ReportId FROM ReviewReports ORDER BY " + ReviewReportRepository.JudgedAtSql() + " DESC LIMIT 1;";
            return new ReviewReportRepository(database).ReadManifest(new ReviewReportId((string)command.ExecuteScalar()!))!.Summary;
        }

        internal ReportView Latest()
        {
            using var database = ProjectMotifDatabase.Open(_fixture.Project);
            return Latest(database);
        }

        internal CommandOutcome<TrialReviewResult> Produce(string by, string[]? losses = null, string[]? gold = null,
            string[]? capped = null)
        {
            using var database = ProjectMotifDatabase.Open(_fixture.Project);
            var outcome = new TrialReviewCommands(database).ProduceAsync(new ReviewProduceRequest(_key, _proposalId, null, null,
                losses, null, gold, capped, by)).GetAwaiter().GetResult();
            if (outcome.Succeeded)
                PinReportParser(database, new ReviewReportId(Assert.IsType<AvailableTrialResult>(outcome.Value).Report.ReportId), "green");
            return outcome;
        }

        internal ReportView Declare(string by, string[]? losses = null, string[]? gold = null, string[]? capped = null)
        {
            var outcome = Produce(by, losses, gold, capped);
            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            return Latest();
        }

        internal (string? Refusal, TrialGateWaiver? Waiver) Check()
        {
            using var database = ProjectMotifDatabase.Open(_fixture.Project);
            var proposal = new ProposalRepository(database).Get(CanonicalId.Parse(_proposalId));
            var refusal = AutonomousTrialGate.Check(database, _project, proposal, out var waiver);
            return (refusal?.Message, waiver);
        }

        internal string Refusal()
        {
            var (refusal, _) = Check();
            Assert.NotNull(refusal);
            Assert.Contains("--expect-gold-doubled", refusal, StringComparison.Ordinal);
            Assert.Contains("--expect-capped", refusal, StringComparison.Ordinal);
            return refusal;
        }

        internal TrialGateWaiver Green()
        {
            var (refusal, waiver) = Check();
            Assert.Null(refusal);
            return waiver!;
        }

        public void Dispose()
        {
            _fixture.Dispose();
        }
    }
}
