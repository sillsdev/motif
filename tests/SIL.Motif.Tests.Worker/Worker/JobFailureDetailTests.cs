using SIL.Motif.Contract.Jobs;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Worker.Jobs;
using Xunit;

namespace SIL.Motif.Tests.Worker.Worker;

public sealed class JobFailureDetailTests
{
    [Fact]
    public void ProposalRefusalIsClassifiedAsSemanticNotUnknown()
    {
        var exception = new PreconditionRefusal(PreconditionKind.TargetGone, "Target does not exist.");
        Assert.Equal(JobFailureCategory.Semantic, JobFailureDetail.Category(exception));
    }
}
