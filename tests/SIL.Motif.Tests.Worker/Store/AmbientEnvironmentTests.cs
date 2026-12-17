using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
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
        using var process = TestProcessEnvironment.Set(Unrelated, "from-process");
        using (AmbientEnvironment.Push(new Dictionary<string, string?> { [Pushed] = "p" }))
        {
            Assert.Equal("p", AmbientEnvironment.Get(Pushed));
            Assert.Equal("from-process", AmbientEnvironment.Get(Unrelated));
        }
        Assert.Null(AmbientEnvironment.Get(Pushed));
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
        using var process = TestProcessEnvironment.Set(Unrelated, "from-process");
        using var hidden = AmbientEnvironment.Push(new Dictionary<string, string?> { [Unrelated] = null });
        Assert.Null(AmbientEnvironment.Get(Unrelated));
    }
}
