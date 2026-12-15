using System;
using System.Threading;
using System.Threading.Tasks;
using SIL.Motif.Host.Output;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>The guard that fails a test run when a notice is raised where no invocation scope reaches it.</summary>
public sealed class OffScopeNoticeTests
{
    [Fact]
    public void ANoticeWithNoLiveScopeFailsInsteadOfReachingStandardError()
    {
        Assert.Throws<InvalidOperationException>(() => InvocationOutput.Notice(NoticeKinds.Info, "off scope"));

        var closed = InvocationOutput.Begin(null, NoticeMode.Collect);
        closed.Dispose();
        Assert.Throws<InvalidOperationException>(() => InvocationOutput.Notice(NoticeKinds.Info, "after the scope"));

        using var open = InvocationOutput.Begin(null, NoticeMode.Collect);
        InvocationOutput.Notice(NoticeKinds.Info, "in scope");
        Assert.Single(open.Notices);
    }

    [Fact]
    public void ANoticeFromAFlowThatStartedBeforeTheScopeFailsTheRun()
    {
        using var started = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        var early = Task.Run(() =>
        {
            started.Set();
            go.Wait();
            InvocationOutput.Notice(NoticeKinds.Wait, "from a lane that began first");
        });
        started.Wait();
        using var scope = InvocationOutput.Begin(null, NoticeMode.Collect);
        go.Set();

        Assert.IsType<InvalidOperationException>(Assert.Throws<AggregateException>(() => early.Wait()).InnerException);
        Assert.Empty(scope.Notices);
    }
}
