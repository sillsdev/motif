using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Tests.QueryScale;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Apply;

public sealed class LargeLaneScaleTests(PristineProjectFixture pristine, ITestOutputHelper output)
    : IClassFixture<PristineProjectFixture>
{
    [SlowScaleFact]
    [Trait("Category", "SlowScale")]
    public async Task ADryRunTrialAndApplyOfALargeLanesDraft()
    {
        var watch = Stopwatch.StartNew();
        void Lap(string stage)
        {
            using var process = Process.GetCurrentProcess();
            output.WriteLine($"LARGE_LANE stage={stage} ms={watch.ElapsedMilliseconds} " +
                $"hostPeakWorkingBytes={process.PeakWorkingSet64}");
            watch.Restart();
        }

        var (path, proposal) = LargeLaneProposal.Build(pristine,
            new(Stems: 7_000, Derived: 6_000, Glosses: 1_000, Retargets: 1_000, Judgments: 100));
        output.WriteLine($"LARGE_LANE operations={proposal.Operations.Count}");
        Lap("build");
        var root = Path.Combine(Path.GetDirectoryName(path)!, "worker-root");
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        Lap("baseline-capture");

        var parser = FakeParser.Copy(Path.Combine(Path.GetDirectoryName(path)!, "parser"));
        FakeParser.WriteGrammarDigest(parser, new string('b', 64));
        var id = proposal.ProposalId.Value;
        using (var database = ProjectMotifDatabase.Open(path))
            StoredProposalRevision.Save(database, Document(proposal));
        Lap("store");

        var version = MotifProductVersion.CurrentText;
        var dryRun = DryRunJobRunner.Run(path, version, id);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        Lap("dry-run");

        await using (var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(root, parser)))
        {
            var jobId = await DraftTrials.RunAsync(path, id, ["dada"], runner);
            Lap("trial");
            var trial = await JobWait.WaitAsync(path, jobId, null, CancellationToken.None, TimeSpan.FromMinutes(5),
                version, wakeRunner: () => runner.Start(path));
            foreach (var phase in trial.Value!.Phases ?? [])
                output.WriteLine($"LARGE_LANE trial-phase={phase.Name} seconds={phase.Seconds:0.00}");
            await runner.WhenIdleAsync();
        }
        watch.Restart();

        using var found = AmbientEnvironment.Push(new Dictionary<string, string?>
            { [SIL.Motif.Host.Parser.PanGlossExecutable.PathVariable] = parser });
        var applied = PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, id, null, TestActors.Person), parserPath: parser);
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.True(applied.Value!.Applied);
        Lap("apply");
    }

    // The document a finalized revision holds; a null member is left out, as the parser requires.
    private static string Document(Proposal proposal) => JsonSerializer.Serialize(new
    {
        contractVersions = proposal.ContractVersions,
        proposalId = proposal.ProposalId.Value,
        requires = Array.Empty<string>(),
        operations = proposal.Operations.Select(operation => new
        {
            operationId = operation.OperationId.Value,
            kind = operation.Kind,
            entityId = operation.EntityId?.Value,
            target = operation.Target?.Value,
            placement = operation.Placement is { } place
                ? new { after = place.After?.Value, before = place.Before?.Value } : null,
            dependsOn = operation.DependsOn.Select(edge => edge.OperationId.Value),
            after = operation.After,
        }),
    }, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
}
