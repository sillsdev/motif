using System.Text.Json;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Apply;

public sealed class PrerequisiteFootprintTests(PristineProjectFixture pristine)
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

    [Fact]
    public void ADryRunOfCreatingOperationsDoesLinearWork()
    {
        var source = new CreatingProposal(pristine);
        (ReadCounter Reads, int Operations) Measure(int size)
        {
            var operations = source.Operations(size, existingTargets: false);
            var reads = new ReadCounter();
            using var scratch = DryRunScratch.Adopt(
                new FwDataProjectLoader().LoadScratchCopy(pristine.CopyProjectFile()), "prerequisite growth");
            ProposalDryRunner.Run(scratch, CreatingProposal.Of(new CountedList<OperationEnvelope>(operations, reads)));
            return (reads, operations.Count);
        }
        var small = Measure(200);
        var large = Measure(2_000);

        WorkBudget.AssertReadGrowth(small.Reads, small.Operations, large.Reads, large.Operations, "the Dry Run");
    }
}
