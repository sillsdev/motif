using SIL.Motif.Generator;
using SIL.Motif.Host;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Contract.Tooling;

/// <summary>Pins the settings registry: every name is unique and documented, a read honours a pushed layer, and the docs table is the generated one.</summary>
public sealed class MotifSettingsTests
{
    private const string Begin = "<!-- motif-settings:begin -->";
    private const string End = "<!-- motif-settings:end -->";

    [Fact]
    public void EveryNameIsMotifPrefixedUniqueAndDescribed()
    {
        Assert.NotEmpty(MotifSettings.All);
        Assert.All(MotifSettings.All, setting =>
        {
            Assert.StartsWith("MOTIF_", setting.Name, StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(setting.Summary), setting.Name);
            Assert.Equal(setting.Kind == SettingKind.Test, setting.Name.StartsWith("MOTIF_TEST_", StringComparison.Ordinal));
        });
        Assert.Equal(MotifSettings.All.Count, MotifSettings.All.Select(s => s.Name).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void APushedValueWinsAndAPushedNullHidesTheProcessValue()
    {
        var setting = MotifSettings.TestHoldProjectFileFor;
        Assert.Null(MotifSettings.Text(setting));
        using (AmbientEnvironment.Push(new Dictionary<string, string?> { [setting.Name] = "pushed" }))
        {
            Assert.Equal("pushed", MotifSettings.Text(setting));
            using (AmbientEnvironment.Push(new Dictionary<string, string?> { [setting.Name] = null }))
                Assert.Null(MotifSettings.Text(setting));
            Assert.Equal("pushed", MotifSettings.Text(setting));
        }
        Assert.Null(MotifSettings.Text(setting));
    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData("  ", false, false)]
    [InlineData("0", true, false)]
    [InlineData("1", true, true)]
    [InlineData(" TRUE ", true, true)]
    public void BlankAndTruthyReadsFollowTheValue(string? value, bool set, bool truthy)
    {
        var setting = MotifSettings.KeepAffectedScreen;
        using var _ = AmbientEnvironment.Push(new Dictionary<string, string?> { [setting.Name] = value });
        Assert.Equal(set, MotifSettings.IsSet(setting));
        Assert.Equal(truthy, MotifSettings.IsTrue(setting));
    }

    [Fact]
    public void TheConfigurationDocCarriesTheGeneratedTable()
    {
        var text = File.ReadAllText(Path.Combine(RepoPaths.FindRepoRoot(), "docs", "configuration.md")).Replace("\r\n", "\n");
        var start = text.IndexOf(Begin, StringComparison.Ordinal);
        var stop = text.IndexOf(End, StringComparison.Ordinal);
        Assert.True(start >= 0 && stop > start, "docs/configuration.md must hold the settings table between its markers");
        Assert.Equal(MotifSettings.Table(), text[(start + Begin.Length)..stop].TrimStart('\n'));
    }
}
