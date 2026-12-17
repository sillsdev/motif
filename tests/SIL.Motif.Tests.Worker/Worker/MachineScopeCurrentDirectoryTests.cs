using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>A scoped working directory belongs to its own flow: parallel flows never see each other's, and the previous one comes back.</summary>
public sealed class MachineScopeCurrentDirectoryTests
{
    [Fact]
    public async Task ConcurrentFlowsEachSeeTheirOwnWorkingDirectoryAndRestoreTheOuterOne()
    {
        var processDirectory = MachineScope.CurrentDirectory;
        var pushed = new[] { new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };

        async Task<(string Seen, string Nested, string AfterNested)> Flow(int index, string directory)
        {
            using var scope = MachineScope.UseCurrentDirectory(directory);
            pushed[index].SetResult();
            await Wait.Bound(Task.WhenAll(pushed[0].Task, pushed[1].Task), "both flows scoped");
            await Task.Yield();
            var seen = MachineScope.CurrentDirectory;
            string nested;
            using (MachineScope.UseCurrentDirectory(directory + "-nested")) nested = MachineScope.CurrentDirectory;
            return (seen, nested, MachineScope.CurrentDirectory);
        }

        var results = await Wait.Bound(Task.WhenAll(Task.Run(() => Flow(0, "/first")), Task.Run(() => Flow(1, "/second"))), "both flows finished");

        Assert.Equal(("/first", "/first-nested", "/first"), results[0]);
        Assert.Equal(("/second", "/second-nested", "/second"), results[1]);
        Assert.Equal(processDirectory, MachineScope.CurrentDirectory);
    }
}

/// <summary>The one absolute-path helper resolves against the scoped working directory, never the process one.</summary>
public sealed class MachineScopeFullPathTests
{
    [Fact]
    public void ARelativePathResolvesAgainstTheScopedWorkingDirectoryAnAbsoluteOneIsKeptAndABaseWins()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "fullpath-scope"));
        using (MachineScope.UseCurrentDirectory(root))
        {
            Assert.Equal(Path.Combine(root, "a", "b.txt"), MachineScope.FullPath(Path.Combine("a", "b.txt")));
            Assert.Equal(Path.Combine(root, "x.txt"), MachineScope.FullPath(Path.Combine(root, "x.txt")));
            Assert.Equal(Path.Combine(root, "other", "c.txt"), MachineScope.FullPath("c.txt", Path.Combine(root, "other")));
        }
        Assert.Equal(Path.Combine(Directory.GetCurrentDirectory(), "a.txt"), MachineScope.FullPath("a.txt"));
    }

    [Fact]
    public void AFullyQualifiedPathNeverConsultsTheBase()
    {
        var absolute = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "fullpath-absolute", "x.txt"));
        Assert.Equal(absolute, MachineScope.FullPath(absolute, "not-an-absolute-base"));
    }
}
