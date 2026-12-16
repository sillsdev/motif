using SIL.Motif.Host;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Store;

public sealed class AmbientEnvironmentTests
{
    private const string Unrelated = "MOTIF_TEST_AMBIENT_UNRELATED";
    private const string Pushed = "MOTIF_TEST_AMBIENT_PUSHED";

    [Fact]
    public void AnUnrelatedVariableStaysVisibleInsideAPush()
    {
        Environment.SetEnvironmentVariable(Unrelated, "from-process");
        try
        {
            using (AmbientEnvironment.Push(new Dictionary<string, string?> { [Pushed] = "p" }))
            {
                Assert.Equal("p", AmbientEnvironment.Get(Pushed));
                Assert.Equal("from-process", AmbientEnvironment.Get(Unrelated));
            }
            Assert.Null(AmbientEnvironment.Get(Pushed));
        }
        finally { Environment.SetEnvironmentVariable(Unrelated, null); }
    }

    [Fact]
    public void ANestedPushLayersOverTheOneBelowAndRestoresIt()
    {
        using var outer = AmbientEnvironment.Push(new Dictionary<string, string?> { [Unrelated] = "outer", [Pushed] = "outer" });
        using (AmbientEnvironment.Push(new Dictionary<string, string?> { [Pushed] = "inner" }))
        {
            Assert.Equal("inner", AmbientEnvironment.Get(Pushed));
            Assert.Equal("outer", AmbientEnvironment.Get(Unrelated));
        }
        Assert.Equal("outer", AmbientEnvironment.Get(Pushed));
    }

    [Fact]
    public void APushedNullHidesTheProcessValue()
    {
        Environment.SetEnvironmentVariable(Unrelated, "from-process");
        try
        {
            using var hidden = AmbientEnvironment.Push(new Dictionary<string, string?> { [Unrelated] = null });
            Assert.Null(AmbientEnvironment.Get(Unrelated));
        }
        finally { Environment.SetEnvironmentVariable(Unrelated, null); }
    }
}
