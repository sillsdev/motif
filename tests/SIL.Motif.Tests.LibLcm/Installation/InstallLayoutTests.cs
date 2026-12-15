using SIL.Motif.Host;
using SIL.Motif.Host.Platform;
using Xunit;

namespace SIL.Motif.Tests.LibLcm.Installation;

public sealed class InstallLayoutTests
{
    private static Func<string, string?> Env(params (string Name, string? Value)[] values) =>
        name => values.FirstOrDefault(pair => pair.Name == name).Value;

    [Fact]
    public void OnlyWindowsExecutablesCarryASuffix()
    {
        Assert.Equal("motif.exe", InstallLayout.ExecutableName("motif", windows: true));
        Assert.Equal("motif", InstallLayout.ExecutableName("motif", windows: false));
    }

    [Fact]
    public void LinuxConfigFollowsAnAbsoluteXdgFolderAndIgnoresARelativeOne()
    {
        var home = Path.GetFullPath("home-folder");
        var xdg = Path.GetFullPath("xdg-folder");
        Assert.Equal(Path.Combine(xdg, "SIL", "Motif"),
            InstallLayout.ConfigFolder(Env(("XDG_CONFIG_HOME", xdg)), home, windows: false, macOs: false, "SIL", "Motif"));
        Assert.Equal(Path.Combine(home, ".config", "Claude"),
            InstallLayout.ConfigFolder(Env(("XDG_CONFIG_HOME", "relative")), home, windows: false, macOs: false, "Claude"));
        Assert.Equal(Path.Combine(home, ".config", "Claude"),
            InstallLayout.ConfigFolder(Env(("XDG_CONFIG_HOME", " ")), home, windows: false, macOs: false, "Claude"));
    }

    [Fact]
    public void MacConfigIsApplicationSupportWhateverXdgSays()
    {
        var home = Path.GetFullPath("home-folder");
        Assert.Equal(Path.Combine(home, "Library", "Application Support", "Code"),
            InstallLayout.ConfigFolder(Env(("XDG_CONFIG_HOME", Path.GetFullPath("xdg"))), home, windows: false, macOs: true, "Code"));
    }

    [Fact]
    public void WindowsConfigIsTheRoamingFolderTheEnvironmentNames()
    {
        var roaming = Path.GetFullPath("roaming");
        Assert.Equal(Path.Combine(roaming, "Code"),
            InstallLayout.ConfigFolder(Env(("APPDATA", roaming)), Path.GetFullPath("home"), windows: true, macOs: false, "Code"));
    }

    [Fact]
    public void AMacBundleIsFoundAboveItsExecutableFolderAndNotElsewhere()
    {
        var root = Path.Combine(Path.GetTempPath(), "install-layout-" + Guid.NewGuid().ToString("N"));
        try
        {
            var inside = Path.Combine(root, "Motif.app", "Contents", "MacOS");
            Directory.CreateDirectory(inside);
            Assert.Equal(Path.Combine(root, "Motif.app"), InstallLayout.MacAppBundle(inside));
            Assert.Null(InstallLayout.MacAppBundle(root));
            Assert.Equal(Path.Combine(root, "Motif.app", "Contents", "MacOS", "motif"),
                InstallLayout.MacBundleCliPath(Path.Combine(root, "Motif.app")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void TheAgentPackageFolderStaysUnderHomeWhateverXdgDataHomeSays()
    {
        var home = Path.GetFullPath("home-folder");
        Assert.Equal(Path.Combine(home, ".local", "share", "SIL", "Motif"), InstallLayout.AgentPackageFolder(home, windows: false));
        var before = InstallLayout.AgentPackageFolder();
        using (AmbientEnvironment.Push(new Dictionary<string, string?> { ["XDG_DATA_HOME"] = Path.GetFullPath("xdg-data") }))
            Assert.Equal(before, InstallLayout.AgentPackageFolder());
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("  ", true)]
    [InlineData(null, true)]
    [InlineData("/apps/Motif.AppImage", false)]
    public void OnlyANonEmptyVariableOnLinuxNamesAnAppImage(string? variable, bool linux) =>
        Assert.Null(InstallLayout.AppImagePath(variable, linux));

    [Fact]
    public void ANonEmptyVariableOnLinuxNamesTheAppImage() =>
        Assert.Equal("/apps/Motif.AppImage", InstallLayout.AppImagePath("/apps/Motif.AppImage", linux: true));
}
