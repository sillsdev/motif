using System.Diagnostics;
using System.Text.Json;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Tests.QueryScale;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Apply;

public sealed class PrerequisiteFootprintTests(PristineProjectFixture pristine, ITestOutputHelper output)
    : IClassFixture<PristineProjectFixture>
{
    [Fact]
    public void TheFootprintOfManyCreatesReadsTheOperationsAFixedNumberOfTimes()
    {
        var operations = new CreatingProposal(pristine).Operations(2_000, existingTargets: false);
        var reads = new ReadCounter();
        using var cache = pristine.NewScratch();

        FootprintProbe.ComputeCurrentFootprintDigest(cache,
            CreatingProposal.Of(new CountedList<OperationEnvelope>(operations, reads)));

        WorkBudget.AssertReads(reads, operations.Count, 20, "the footprint");
    }

    [SlowScaleFact]
    [Trait("Category", "SlowScale")]
    public void ADryRunOfTwentyThousandCreatingOperationsDoesLinearWork()
    {
        var source = new CreatingProposal(pristine);
        var measured = new List<(ReadCounter Reads, int Operations)>();
        foreach (var size in new[] { 2_000, 20_000 })
        {
            var operations = source.Operations(size, existingTargets: false);
            var reads = new ReadCounter();
            using var scratch = DryRunScratch.Adopt(
                new FwDataProjectLoader().LoadScratchCopy(pristine.CopyProjectFile()), "prerequisite scale");
            var watch = Stopwatch.StartNew();

            ProposalDryRunner.Run(scratch, CreatingProposal.Of(new CountedList<OperationEnvelope>(operations, reads)));

            using var process = Process.GetCurrentProcess();
            output.WriteLine($"PREREQUISITE_SCALE operations={operations.Count} dryRunMs={watch.ElapsedMilliseconds} " +
                $"operationReads={reads.Count} hostPeakWorkingBytes={process.PeakWorkingSet64}");
            measured.Add((reads, operations.Count));
        }
        // Both sizes are measured and printed before either is judged.
        foreach (var (reads, operations) in measured)
            WorkBudget.AssertReads(reads, operations, 60, "the Dry Run");
    }
}
