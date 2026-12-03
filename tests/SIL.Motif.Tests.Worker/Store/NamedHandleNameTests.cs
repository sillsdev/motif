using Xunit;
using SIL.Motif.Host.LcmUtils;

namespace SIL.Motif.Tests.Store;

public sealed class NamedHandleNameTests
{
    [Fact]
    public void ALongPathYieldsAShortStableName()
    {
        var path = "/private/var/folders/" + new string('a', 279);
        Assert.Equal(300, path.Length);

        var name = NamedHandleName.Create("Motif.PP.", path);

        Assert.True(name.Length <= NamedHandleName.MaxLength, name);
        Assert.Equal(name, NamedHandleName.Create("Motif.PP.", path));
        Assert.NotEqual(name, NamedHandleName.Create("Motif.PP.", path + "b"));
    }

    [Fact]
    public void EveryProjectStartupNameAndMarkerFitsTheMacLimit()
    {
        foreach (var identity in new[]
        {
            new ProjectFileIdentity(ulong.MaxValue, ulong.MaxValue, ulong.MaxValue),
            new ProjectFileIdentity(0, 0, CanonicalPath: new string('x', 300)),
        })
            Assert.True(identity.MutexName.Length + ".I".Length <= NamedHandleName.MaxLength, identity.MutexName);
    }
}
