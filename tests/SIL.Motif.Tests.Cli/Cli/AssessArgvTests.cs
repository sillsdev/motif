using SIL.Motif.Host;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// Drives the real <c>motif</c> apphost for <c>assess</c>, restricted to the argv-shaped cases that fail
/// before any subprocess starts: usage, unparseable flags, a missing <c>--words</c> file, and a
/// nonexistent project. A run that actually reaches the Assessor needs a real <c>pangloss</c> executable
/// resolvable on the machine, which this suite does not assume.
/// </summary>
public sealed class AssessArgvTests : IDisposable
{
    private readonly string _workerRoot =
        MachineScope.UniqueScratch("motif-assess-argv-");

    public AssessArgvTests()
    {
        Directory.CreateDirectory(_workerRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_workerRoot, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Theory]
    [InlineData("0")]
    [InlineData("59")]
    [InlineData("not-a-number")]
    public void InvalidWholeRunTimeLimitIsRejected(string seconds)
    {
        var missing = Path.Combine(_workerRoot, "absent.fwdata");
        var result = Run($"assess \"{missing}\" --max-seconds {seconds}");
        Assert.True(result.ExitCode == 1, result.Error);
    }

    [Fact]
    public void MinimumWholeRunTimeLimitReachesProjectValidation()
    {
        var missing = Path.Combine(_workerRoot, "absent.fwdata");
        var result = Run($"assess \"{missing}\" --max-seconds 60 --json");
        Assert.Equal("project.not-found", Envelope(result.Error).Code);
    }

    [Theory]
    [InlineData("59", null)]
    [InlineData("60", "project.not-found")]
    public void ATrialTakesTheSameWholeRunTimeLimit(string seconds, string? code)
    {
        var missing = Path.Combine(_workerRoot, "absent.fwdata");
        var result = Run($"trial --project \"{missing}\" proposal/absent --max-seconds {seconds} --json");
        if (code is not null) Assert.Equal(code, Envelope(result.Error).Code);
        else
        {
            Assert.Equal(1, result.ExitCode);
            Assert.DoesNotContain("project.not-found", result.Error);
        }
    }

    [Fact]
    public void AMeasuredPendingTrialRefusesATimeLimitRatherThanIgnoringIt()
    {
        var missing = Path.Combine(_workerRoot, "absent.fwdata");
        var result = Run($"trial --pending --project \"{missing}\" --words a --wait --max-seconds 600 --json", developer: true);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("motif trial --pending has no flag --max-seconds", result.Error);
    }

    [Fact]
    public void TheCollectOptionIsAcceptedAndReachesProjectValidation()
    {
        var missing = Path.Combine(_workerRoot, "absent.fwdata");
        var result = Run($"assess \"{missing}\" --collect Coverage,Correctness --json");
        Assert.Equal("project.not-found", Envelope(result.Error).Code);
    }

    [Theory]
    [InlineData(" Coverage , Correctness ", "Coverage,Correctness")]
    [InlineData("coverage,cOrReCtNeSs", "Coverage,Correctness")]
    [InlineData("Coverage,Correctness,coverage,CORRECTNESS", "Coverage,Correctness")]
    public void CollectOptionPassesTrimmedCanonicalDistinctNamesToAssessment(string value, string expected)
    {
        var result = RunWithAssessment(value);

        Assert.NotNull(result.Request);
        Assert.Equal(expected.Split(','), result.Request!.Collect);
    }

    [Theory]
    [InlineData("Coverage,")]
    [InlineData("")]
    public void CollectOptionRefusesAnEmptyName(string value)
    {
        var result = RunWithAssessment(value);

        Assert.Null(result.Request);
        Assert.Equal("assess.collect-empty", Envelope(result.Error).Code);
    }

    [Fact]
    public void OmittingTheProjectIsAUsageFailureNamingTheVerb()
    {
        var result = Run("assess");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Usage: motif assess <project>", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnparseableTextsGuidListIsAUsageFailure()
    {
        var missing = Path.Combine(_workerRoot, "absent.fwdata");

        var result = Run($"assess \"{missing}\" --texts not-a-guid");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Usage: motif assess <project>", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnparseableRetryWorkOverIsAUsageFailure()
    {
        var missing = Path.Combine(_workerRoot, "absent.fwdata");

        var result = Run($"assess \"{missing}\" --retry-work-over not-a-number " +
            $"--retry-source-assessment {CanonicalId.Mint("assessment/").Value}");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Usage: motif assess <project>", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void ANegativeRetryWorkOverIsAUsageFailure()
    {
        var missing = Path.Combine(_workerRoot, "absent.fwdata");

        var result = Run($"assess \"{missing}\" --retry-work-over -5 " +
            $"--retry-source-assessment {CanonicalId.Mint("assessment/").Value}");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Usage: motif assess <project>", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void RemovedMillisecondRetryOptionIsNotSilentlyIgnored()
    {
        var missing = Path.Combine(_workerRoot, "absent.fwdata");
        var result = Run($"assess \"{missing}\" --retry-slower-than 100");
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Usage: motif assess <project>", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void RetryFailedRequiresASourceAssessmentBeforeProjectAccess()
    {
        var missing = Path.Combine(_workerRoot, "absent.fwdata");

        var result = Run($"assess \"{missing}\" --retry-failed");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Usage: motif assess <project>", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void RetrySourceAssessmentWithoutRetryIsAUsageFailureBeforeProjectAccess()
    {
        var missing = Path.Combine(_workerRoot, "absent.fwdata");

        var result = Run(
            $"assess \"{missing}\" --retry-source-assessment {CanonicalId.Mint("assessment/").Value}");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Usage: motif assess <project>", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void MalformedRetrySourceAssessmentIsAUsageFailureBeforeProjectAccess()
    {
        var missing = Path.Combine(_workerRoot, "absent.fwdata");

        var result = Run($"assess \"{missing}\" --retry-failed --retry-source-assessment malformed");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Usage: motif assess <project>", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidRetrySourceAssessmentReachesProjectValidation()
    {
        var missing = Path.Combine(_workerRoot, "absent.fwdata");
        var assessmentId = CanonicalId.Mint("assessment/").Value;

        var result = Run(
            $"assess \"{missing}\" --retry-failed --retry-work-over 10 " +
            $"--retry-source-assessment {assessmentId} --json");

        var envelope = Envelope(result.Error);
        Assert.Equal("project.not-found", envelope.Code);
        Assert.Equal(FailureReason.InvalidArgument, envelope.Reason);
        Assert.Equal(1, result.ExitCode);
    }

    [Fact]
    public void MalformedReplacementAssessmentIsAUsageFailureBeforeProjectAccess()
    {
        var missing = Path.Combine(_workerRoot, "absent.fwdata");

        var result = Run($"assess \"{missing}\" --replaces malformed");

        Assert.True(result.ExitCode == 1, result.Error);
        Assert.Contains("Usage: motif assess <project>", result.Error, StringComparison.Ordinal);
        Assert.Contains("--replaces <assessment-id>", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void AMissingWordsFileIsAUsageFailureNotAStoreInconsistency()
    {
        var missingProject = Path.Combine(_workerRoot, "absent.fwdata");
        var missingWordsFile = Path.Combine(_workerRoot, "absent-words.txt");

        var result = Run($"assess \"{missingProject}\" --words \"{missingWordsFile}\"");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("does not exist", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void AMissingWordsFileAsJsonReportsInvalidArgumentNotStoreInconsistent()
    {
        var missingProject = Path.Combine(_workerRoot, "absent.fwdata");
        var missingWordsFile = Path.Combine(_workerRoot, "absent-words.txt");

        var result = Run($"assess \"{missingProject}\" --words \"{missingWordsFile}\" --json");

        var envelope = Envelope(result.Error);
        Assert.Equal(FailureReason.InvalidArgument, envelope.Reason);
        Assert.Equal(1, result.ExitCode);
    }

    // No parser is pointed at deliberately: the project must be resolved before one is ever built.
    [Fact]
    public void ANonexistentProjectRefusesTheWayEveryOtherVerbDoes()
    {
        var missing = Path.Combine(_workerRoot, "absent.fwdata");

        var result = Run($"assess \"{missing}\" --all-wordforms --json");

        var envelope = Envelope(result.Error);
        Assert.Equal("project.not-found", envelope.Code);
        Assert.Equal(FailureReason.InvalidArgument, envelope.Reason);
        Assert.Equal(1, result.ExitCode);
    }

    private static FailureEnvelope Envelope(string stderr) =>
        ProjectionJson.Deserialize<FailureEnvelope>(stderr)!;

    private (AssessRequest? Request, string Error) RunWithAssessment(string collect)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        AssessRequest? captured = null;
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [MotifSettings.WorkerRoot] = _workerRoot,
        };
        global::SIL.Motif.Cli.Program.Run(
            ["assess", Path.Combine(_workerRoot, "absent.fwdata"), "--collect", collect, "--json"],
            output, error, environment, static (_, _) => { }, request =>
            {
                captured = request;
                return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                    "test.assess-intercepted", FailureReason.Refused, "Assessment intercepted by test."));
            });
        return (captured, error.ToString());
    }

    private CliProcessResult Run(string arguments, string? panGlossExecutablePath = null,
        bool developer = false)
    {
        var start = CliProcess.NewStart();
        start.Arguments = arguments;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.Environment[MotifSettings.WorkerRoot] = _workerRoot;
        if (developer) start.Environment[MotifSettings.DeveloperCommands] = "1";
        if (panGlossExecutablePath is not null)
            start.Environment[PanGlossExecutable.PathVariable] = panGlossExecutablePath;
        return TestChildren.Run(start, TestChildren.CliDeadline);
    }
}
