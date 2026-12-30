using SIL.Motif.Host;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SIL.Motif.Cli;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Cli;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class ProgramUnexpectedFailureTests(PristineProjectFixture pristine)
{
    [Fact]
    public void UnexpectedExceptionInJsonModeUsesAFailureEnvelope()
    {
        var (path, proposalId) = CreateProposal();

        var result = Run(path, proposalId, asJson: true,
            new InvalidOperationException("injected runner failure"));

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.InternalError), result.ExitCode);
        Assert.Empty(result.Output);
        var envelope = ProjectionJson.Deserialize<FailureEnvelope>(result.Error)!;
        Assert.Equal("cli.unexpected", envelope.Code);
        Assert.Equal(FailureReason.InternalError, envelope.Reason);
        Assert.Contains("injected runner failure", envelope.Message, StringComparison.Ordinal);
        Assert.Contains("not found to be damaged", envelope.Message, StringComparison.Ordinal);
        Assert.Contains("report the message", envelope.Next, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StoredDataThatCouldNotBeReadIsNeverCalledUndamaged(bool json)
    {
        var (path, proposalId) = CreateProposal();
        Exception failure = json
            ? new System.Text.Json.JsonException("injected unreadable stored value")
            : new KeyNotFoundException("injected missing retained row");

        var result = Run(path, proposalId, asJson: true, failure);

        var envelope = ProjectionJson.Deserialize<FailureEnvelope>(result.Error)!;
        Assert.Equal(FailureReason.InternalError, envelope.Reason);
        Assert.Contains("could not read the stored data", envelope.Message, StringComparison.Ordinal);
        Assert.Contains("motif store backup", envelope.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("damaged", envelope.Message + envelope.Next, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DamageAStoreCheckFoundIsStillCalledDamage(bool sqlite)
    {
        var (path, proposalId) = CreateProposal();
        Exception failure = sqlite
            ? new IOException("The read failed.", new Microsoft.Data.Sqlite.SqliteException("database disk image is malformed", 11))
            : new InvalidDataException("injected integrity check failure");

        var result = Run(path, proposalId, asJson: true, failure);

        var envelope = ProjectionJson.Deserialize<FailureEnvelope>(result.Error)!;
        Assert.Equal(FailureReason.StoreInconsistent, envelope.Reason);
        Assert.Equal(failure.Message, envelope.Message);
        Assert.Contains("is damaged", envelope.Next, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALockedStoreIsARetryableBusyRefusalAndNeverStoreInconsistent(bool asJson)
    {
        var (path, proposalId) = CreateProposal();
        var failure = new IOException("The Motif machine database is unavailable.",
            new Microsoft.Data.Sqlite.SqliteException("database is locked", 5));

        var result = Run(path, proposalId, asJson, failure);

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Busy), result.ExitCode);
        Assert.NotEqual(FailureEnvelope.ExitCodeFor(FailureReason.StoreInconsistent), result.ExitCode);
        Assert.Empty(result.Output);
        if (asJson)
        {
            var envelope = ProjectionJson.Deserialize<FailureEnvelope>(result.Error)!;
            Assert.Equal("cli.store-busy", envelope.Code);
            Assert.Equal(FailureReason.Busy, envelope.Reason);
            Assert.Contains("repeat", envelope.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Repeat this command", envelope.Next, StringComparison.Ordinal);
        }
        else
        {
            Assert.StartsWith("cli.store-busy: ", result.Error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ALockRaceThatOutlastsATrialWaitIsARetryableWaitTimeoutThatLeavesTheJobStateUnknown()
    {
        var refusal = WaitForATrialWhoseStatusReadsFail(15, "1000", out var exitCode);

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Busy), exitCode);
        Assert.Equal("job.wait-timeout", refusal.Code);
        Assert.True(refusal.RetrySafe);
        var jobId = refusal.Detail!["jobId"];
        Assert.Contains("jobs wait " + jobId + " --project", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("state now is unknown", refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("keeps running", refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("damaged", refusal.Message + refusal.Next, StringComparison.Ordinal);
    }

    [Fact]
    public void AStorageFailureWhileTheTrialIsUnfinishedNamesTheJobAndHowToWaitAgain()
    {
        var refusal = WaitForATrialWhoseStatusReadsFail(1, "60000", out var exitCode, onlyOnce: true);

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Busy), exitCode);
        Assert.Equal("job.wait-failed", refusal.Code);
        Assert.True(refusal.RetrySafe);
        var jobId = refusal.Detail!["jobId"];
        Assert.Contains("The job has not finished; its status is queued.", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("jobs wait " + jobId + " --project", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("jobs wait " + jobId, refusal.Next, StringComparison.Ordinal);
        Assert.DoesNotContain("damaged", refusal.Message + refusal.Next, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(11)]
    [InlineData(26)]
    public void CorruptionDuringATrialWaitIsStillReportedAsDamage(int code)
    {
        var refusal = WaitForATrialWhoseStatusReadsFail(code, "60000", out var exitCode);

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.StoreInconsistent), exitCode);
        Assert.Equal(FailureReason.StoreInconsistent, refusal.Reason);
        Assert.Contains("damaged", refusal.Next, StringComparison.Ordinal);
    }

    // The first status read succeeds, so the wait has seen the job before the failure starts.
    private FailureEnvelope WaitForATrialWhoseStatusReadsFail(
        int code, string timeoutMilliseconds, out int exitCode, bool onlyOnce = false)
    {
        var (path, proposalId) = CreateProposal();
        var jobId = QueueDryRun(path, proposalId);
        var workerRoot = MachineScope.UniqueScratch("motif-cli-wait-failure-");
        Directory.CreateDirectory(workerRoot);
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal) { [MotifSettings.WorkerRoot] = workerRoot };
        using var output = new StringWriter();
        using var error = new StringWriter();
        var reads = 0;
        using var fault = TestPoints.JobWaitRead.Set(() =>
        {
            var read = Interlocked.Increment(ref reads);
            if (read == 2 || read > 2 && !onlyOnce)
                throw new Microsoft.Data.Sqlite.SqliteException("locking protocol", code);
        });
        try
        {
            exitCode = global::SIL.Motif.Cli.Program.Run(
                ["jobs", "wait", jobId, "--project", path, "--wait-timeout-ms", timeoutMilliseconds, "--json"],
                output, error, environment, (_, _) => { });
            var text = error.ToString();
            return ProjectionJson.Deserialize<FailureEnvelope>(text[text.IndexOf('{')..])!;
        }
        finally
        {
            if (Directory.Exists(workerRoot)) Directory.Delete(workerRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OutOfMemoryIsARefusalAndNeverStoreInconsistent(bool asJson)
    {
        var (path, proposalId) = CreateProposal();

        var result = Run(path, proposalId, asJson, new OutOfMemoryException("injected memory failure"));

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Refused), result.ExitCode);
        Assert.NotEqual(FailureEnvelope.ExitCodeFor(FailureReason.StoreInconsistent), result.ExitCode);
        Assert.Empty(result.Output);
        if (asJson)
        {
            var envelope = ProjectionJson.Deserialize<FailureEnvelope>(result.Error)!;
            Assert.Equal("cli.out-of-memory", envelope.Code);
            Assert.Equal(FailureReason.Refused, envelope.Reason);
        }
        else
        {
            Assert.StartsWith("cli.out-of-memory: '", result.Error, StringComparison.Ordinal);
            Assert.Contains("MB of managed memory in use against a budget of", result.Error, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CancellationUsesTheCancelledFailureInJsonAndText(bool asJson)
    {
        var (path, proposalId) = CreateProposal();

        var result = Run(path, proposalId, asJson, new OperationCanceledException("injected cancellation"));

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Cancelled), result.ExitCode);
        Assert.Empty(result.Output);
        if (asJson)
        {
            var envelope = ProjectionJson.Deserialize<FailureEnvelope>(result.Error)!;
            Assert.Equal("cli.cancelled", envelope.Code);
            Assert.Equal(FailureReason.Cancelled, envelope.Reason);
            Assert.Contains("injected cancellation", envelope.Message, StringComparison.Ordinal);
        }
        else
        {
            var lines = result.Error.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(3, lines.Length);
            Assert.Equal("cli.cancelled: injected cancellation", lines[0]);
            Assert.Equal("Why: The operation was stopped before it finished.", lines[1]);
            Assert.Equal("Next: The work was cancelled. Try again if it is still wanted.", lines[2]);
        }
    }

    [Theory]
    [InlineData("runner-warning")]
    [InlineData("lcm-warning")]
    [InlineData("wait")]
    [InlineData("worker-runtime")]
    public void AJsonCallPutsEveryNoticeInTheOneEnvelopeOnStandardError(string source)
    {
        var (path, proposalId) = CreateProposal();
        var jobId = QueueDryRun(path, proposalId);
        var workerRoot = MachineScope.UniqueScratch("motif-cli-notices-");
        Directory.CreateDirectory(workerRoot);
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal) { [MotifSettings.WorkerRoot] = workerRoot };
        using var output = new StringWriter();
        using var error = new StringWriter();
        try
        {
            global::SIL.Motif.Cli.Program.Run(["jobs", "show", jobId, "--project", path, "--json"], output, error, environment,
                (_, warn) =>
                {
                    switch (source)
                    {
                        case "runner-warning": warn!("warning: the runner is slow to start"); break;
                        case "lcm-warning":
                            new SIL.Motif.Host.LcmUtils.HeadlessLcmUi(new InlineInvoker())
                                .DisplayMessage(SIL.LCModel.MessageType.Warning, "lcm notice text", "caption", "");
                            break;
                        case "worker-runtime":
                            new SIL.Motif.Worker.Assess.AssessmentRunStore(SIL.Motif.Worker.Store.WorkspaceOwnership.Bootstrap(workerRoot))
                                .ReportCleanup("warning: stats cleanup notice");
                            break;
                        default:
                            SIL.Motif.Host.Output.InvocationOutput.Notice(SIL.Motif.Host.Output.NoticeKinds.Wait, "waiting for a slot");
                            break;
                    }
                    throw new InvalidOperationException("injected runner failure");
                });
            var written = error.ToString();
            // A wait is also written as plain text while it lasts, ahead of the envelope that still holds it.
            if (source == "wait")
            {
                var waitLine = "waiting for a slot" + Environment.NewLine;
                Assert.StartsWith(waitLine, written, StringComparison.Ordinal);
                written = written[waitLine.Length..];
            }
            var envelope = System.Text.Json.JsonDocument.Parse(written).RootElement;
            Assert.Equal("cli.unexpected", envelope.GetProperty("code").GetString());
            var texts = envelope.GetProperty("notices").EnumerateArray().Select(n => n.GetProperty("text").GetString()!).ToArray();
            Assert.Contains(texts, text => text.Contains("slow to start") || text.Contains("lcm notice text") || text.Contains("waiting for a slot") || text.Contains("stats cleanup notice"));
        }
        finally
        {
            if (Directory.Exists(workerRoot)) Directory.Delete(workerRoot, recursive: true);
        }
    }

    private sealed class InlineInvoker : System.ComponentModel.ISynchronizeInvoke
    {
        public bool InvokeRequired => false;
        public IAsyncResult BeginInvoke(Delegate method, object?[]? args) => throw new NotSupportedException();
        public object EndInvoke(IAsyncResult result) => throw new NotSupportedException();
        public object Invoke(Delegate method, object?[]? args) => method.DynamicInvoke(args)!;
    }

    // A job no runner has taken: showing it starts one, and waiting on it never ends by itself.
    [Theory]
    [InlineData("unexpected", "cli.unexpected", "InternalError", "InvalidOperationException")]
    [InlineData("cancelled", "cli.cancelled", "Cancelled", null)]
    [InlineData("memory", "cli.out-of-memory", "Refused", null)]
    [InlineData("busy", "cli.store-busy", "Busy", null)]
    public void AnEscapedExceptionIsLoggedWithItsCodeAndNeverItsMessage(
        string kind, string code, string reason, string? errorType)
    {
        var (path, proposalId) = CreateProposal();
        const string Private = "private-word in /private/path";
        Exception failure = kind switch
        {
            "cancelled" => new OperationCanceledException(Private),
            "memory" => new OutOfMemoryException(Private),
            "busy" => new IOException(Private, new Microsoft.Data.Sqlite.SqliteException("database is locked", 5)),
            _ => new InvalidOperationException(Private),
        };
        var log = MachineScope.UniqueScratch("motif-cli-failure-log-");
        try
        {
            Run(path, proposalId, asJson: true, failure, log);

            var line = System.Text.Json.Nodes.JsonNode.Parse(
                File.ReadAllLines(Directory.GetFiles(log, "calls-*.jsonl").Single()).Single())!;
            Assert.Equal(code, (string?)line["code"]);
            Assert.Equal(reason, (string?)line["reason"]);
            Assert.Equal(errorType, (string?)line["errorType"]);
            Assert.DoesNotContain("private-word", line.ToJsonString(), StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(log)) Directory.Delete(log, recursive: true);
        }
    }

    private static string QueueDryRun(string path, string proposalId)
    {
        var queued = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(path, MotifProductVersion.CurrentText, proposalId));
        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        return queued.Value!.JobId;
    }

    private (string Path, string ProposalId) CreateProposal()
    {
        var seed = pristine.Seed;
        string path;
        using (var scratch = pristine.NewScratch())
        {
            path = scratch.ProjectId.Path;
            SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(scratch, path, "registered");
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(scratch);
        }
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, "1.0", "cli-exception", "CLI exception handling"), TestActors.Person).Succeeded);
        Assert.True(DraftRationale.Write(path, "1.0", "cli-exception",
            "Exercise CLI failures after a valid Proposal is finalized.").Succeeded);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, "1.0", "cli-exception",
            CanonicalId.FromGuid(seed.FirstSenseId).Value, NewLangProjFixture.AnalysisTag, "injected"), TestActors.Person).Succeeded);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(path, "1.0", "cli-exception"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        return (path, finalized.Value!.ProposalId);
    }

    private static CliProcessResult Run(string path, string proposalId, bool asJson, Exception failure, string? log = null)
    {
        var workerRoot = MachineScope.UniqueScratch("motif-cli-unexpected-");
        Directory.CreateDirectory(workerRoot);
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [MotifSettings.WorkerRoot] = workerRoot,
        };
        using var output = new StringWriter();
        using var error = new StringWriter();
        var jobId = QueueDryRun(path, proposalId);
        if (log is not null) environment[MotifSettings.CallLog] = log;

        try
        {
            var arguments = asJson
                ? new[] { "jobs", "show", jobId, "--project", path, "--json" }
                : new[] { "jobs", "show", jobId, "--project", path };
            var exitCode = CliCallNote.Run(environment, arguments, () => global::SIL.Motif.Cli.Program.Run(
                arguments, output, error, environment, (_, _) => throw failure));
            return new CliProcessResult(exitCode, output.ToString(), error.ToString());
        }
        finally
        {
            if (Directory.Exists(workerRoot)) Directory.Delete(workerRoot, recursive: true);
        }
    }
}
