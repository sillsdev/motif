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

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class ProgramUnexpectedFailureTests(PristineProjectFixture pristine)
{
    [Fact]
    public void UnexpectedExceptionInJsonModeUsesAFailureEnvelope()
    {
        var (path, proposalId) = CreateProposal();

        var result = Run(path, proposalId, asJson: true,
            new InvalidOperationException("injected runner failure"));

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.StoreInconsistent), result.ExitCode);
        Assert.Empty(result.Output);
        var envelope = ProjectionJson.Deserialize<FailureEnvelope>(result.Error)!;
        Assert.Equal("cli.unexpected", envelope.Code);
        Assert.Equal(FailureReason.StoreInconsistent, envelope.Reason);
        Assert.Contains("injected runner failure", envelope.Message, StringComparison.Ordinal);
        Assert.Contains("tell the linguist", envelope.Next, StringComparison.Ordinal);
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
            Assert.Contains("repeat the same request", envelope.Next, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            Assert.StartsWith("cli.store-busy: ", result.Error, StringComparison.Ordinal);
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
            Assert.Equal("cli.cancelled: injected cancellation" + Environment.NewLine, result.Error);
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
        var workerRoot = Path.Combine(Path.GetTempPath(), "motif-cli-notices-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workerRoot);
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal) { [MotifSettings.WorkerRoot] = workerRoot };
        using var output = new StringWriter();
        using var error = new StringWriter();
        try
        {
            global::SIL.Motif.Cli.Program.Run(["dry-run", "--project", path, proposalId, "--json"], output, error, environment,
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
            var envelope = System.Text.Json.JsonDocument.Parse(error.ToString()).RootElement;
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

    private (string Path, string ProposalId) CreateProposal()
    {
        var seed = pristine.Seed;
        string path;
        using (var scratch = pristine.NewScratch()) path = scratch.ProjectId.Path;
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, "1.0", "cli-exception", "CLI exception handling")).Succeeded);
        Assert.True(DraftRationale.Write(path, "1.0", "cli-exception",
            "Exercise CLI failures after a valid Proposal is finalized.").Succeeded);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, "1.0", "cli-exception",
            CanonicalId.FromGuid(seed.FirstSenseId).Value, NewLangProjFixture.AnalysisTag, "injected"), TestActors.Person).Succeeded);
        var finalized = ProposalCommands.Finalize(new FinalizeRequest(path, "1.0", "cli-exception"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        return (path, finalized.Value!.ProposalId);
    }

    private static CliProcessResult Run(string path, string proposalId, bool asJson, Exception failure)
    {
        var workerRoot = Path.Combine(Path.GetTempPath(), "motif-cli-unexpected-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workerRoot);
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [MotifSettings.WorkerRoot] = workerRoot,
        };
        using var output = new StringWriter();
        using var error = new StringWriter();

        try
        {
            var arguments = asJson
                ? new[] { "dry-run", "--project", path, proposalId, "--json" }
                : new[] { "dry-run", "--project", path, proposalId };
            var exitCode = global::SIL.Motif.Cli.Program.Run(arguments, output, error, environment,
                (_, _) => throw failure);
            return new CliProcessResult(exitCode, output.ToString(), error.ToString());
        }
        finally
        {
            if (Directory.Exists(workerRoot)) Directory.Delete(workerRoot, recursive: true);
        }
    }
}
