using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>A scoped temp root follows MOTIF_TEMP_ROOT for its own flow: parallel flows never see each other's, and the previous one comes back.</summary>
public sealed class MachineScopeTempRootTests
{
    [Fact]
    public void TempRootDefaultsToSystemTempWhenUnsetOrBlankAndFollowsMotifTempRoot()
    {
        using (MotifSettings.Push((MotifSettings.TempRoot, null)))
            Assert.Equal(Path.GetTempPath(), MachineScope.TempRoot);
        using (MotifSettings.Push((MotifSettings.TempRoot, "   ")))
            Assert.Equal(Path.GetTempPath(), MachineScope.TempRoot);
        using (MotifSettings.Push((MotifSettings.TempRoot, "/scoped-temp-root")))
        {
            Assert.Equal("/scoped-temp-root", MachineScope.TempRoot);
            Assert.Equal(Path.Combine("/scoped-temp-root", "a", "b"), MachineScope.Scratch("a", "b"));
        }
    }

    [Fact]
    public void UseTempRootRejectsBlankAndNestsWithMotifSettingsPush()
    {
        Assert.ThrowsAny<ArgumentException>(() => MachineScope.UseTempRoot(""));
        Assert.ThrowsAny<ArgumentException>(() => MachineScope.UseTempRoot("  "));

        using (MotifSettings.Push((MotifSettings.TempRoot, "/outer")))
        {
            using (MachineScope.UseTempRoot("/middle"))
            {
                Assert.Equal("/middle", MachineScope.TempRoot);
                using (MotifSettings.Push((MotifSettings.TempRoot, "/inner")))
                    Assert.Equal("/inner", MachineScope.TempRoot);
                Assert.Equal("/middle", MachineScope.TempRoot);
            }
            Assert.Equal("/outer", MachineScope.TempRoot);
        }
    }

    [Fact]
    public async Task ConcurrentFlowsEachSeeTheirOwnTempRootAndRestoreTheOuterOne()
    {
        var outer = MachineScope.TempRoot;
        var pushed = new[]
        {
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };

        async Task<(string Seen, string Nested, string AfterNested)> Flow(int index, string directory)
        {
            using var scope = MachineScope.UseTempRoot(directory);
            pushed[index].SetResult();
            await Wait.Bound(Task.WhenAll(pushed[0].Task, pushed[1].Task), "both flows scoped");
            await Task.Yield();
            var seen = MachineScope.TempRoot;
            string nested;
            using (MachineScope.UseTempRoot(directory + "-nested")) nested = MachineScope.TempRoot;
            return (seen, nested, MachineScope.TempRoot);
        }

        var results = await Wait.Bound(Task.WhenAll(Task.Run(() => Flow(0, "/first-temp")), Task.Run(() => Flow(1, "/second-temp"))),
            "both flows finished");

        Assert.Equal(("/first-temp", "/first-temp-nested", "/first-temp"), results[0]);
        Assert.Equal(("/second-temp", "/second-temp-nested", "/second-temp"), results[1]);
        Assert.Equal(outer, MachineScope.TempRoot);
    }
}
