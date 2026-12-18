using SIL.Motif.Generator;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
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
            Assert.Equal(SettingKind.Operator, setting.Kind);
            Assert.False(setting.Name.StartsWith("MOTIF_TEST_", StringComparison.Ordinal));
        });
        Assert.Equal(MotifSettings.All.Count, MotifSettings.All.Select(s => s.Name).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task ConcurrentFlowsPushingOneSettingEachSeeOnlyTheirOwnValueAndRestoreTheOuterOne()
    {
        var setting = MotifSettings.Session;
        var bothPushed = new[] { new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var bothRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<(string? Seen, string? Nested, string? AfterNested, string? After)> Flow(int index, string value)
        {
            using var outer = MotifSettings.Push((setting, "outer-" + value));
            string? seen, nested, afterNested;
            using (MotifSettings.Push((setting, value)))
            {
                bothPushed[index].SetResult();
                await Wait.Bound(Task.WhenAll(bothPushed[0].Task, bothPushed[1].Task), "both flows pushed");
                await Task.Yield();
                seen = MotifSettings.Text(setting);
                using (MotifSettings.Push((setting, value + "-nested"))) nested = MotifSettings.Text(setting);
                afterNested = MotifSettings.Text(setting);
                if (index == 0) bothRead.SetResult(); else await Wait.Bound(bothRead.Task, "the other flow read");
            }
            return (seen, nested, afterNested, MotifSettings.Text(setting));
        }

        var first = Task.Run(() => Flow(0, "first"));
        var second = Task.Run(() => Flow(1, "second"));
        var results = await Wait.Bound(Task.WhenAll(first, second), "both flows finished");

        Assert.Equal(("first", "first-nested", "first", "outer-first"), results[0]);
        Assert.Equal(("second", "second-nested", "second", "outer-second"), results[1]);
        Assert.Null(MotifSettings.Text(setting));
    }

    [Fact]
    public void APushedValueWinsAndAPushedNullHidesTheProcessValue()
    {
        var setting = MotifSettings.Lane;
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
