using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Baselines;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Pins the after-grammar cache's caps, atomic publish, hold-while-in-use and key.</summary>
public sealed class AfterGrammarCacheTests : IDisposable
{
    private readonly string _managed = MachineScope.Scratch("SIL.Motif.AfterGrammarCacheTests", Guid.NewGuid().ToString("N"));
    private readonly SteppedClock _clock = new(new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero), readStep: TimeSpan.FromSeconds(1));

    public void Dispose()
    {
        try { Directory.Delete(_managed, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private AfterGrammarCache CacheOf(long maxBytes = 1 << 20, int maxEntries = 3) =>
        AfterGrammarCache.ForBaseline(Path.Combine(_managed, "baselines", "p", "digest"), maxBytes, maxEntries,
            _clock)!;

    private static string Build(AfterGrammarCache cache, int bytes = 100)
    {
        var directory = cache.NewBuildDirectory();
        Directory.CreateDirectory(Path.Combine(directory, "proj"));
        File.WriteAllBytes(Path.Combine(directory, "proj", "p.fwdata"), new byte[bytes]);
        return directory;
    }

    private static string Publish(AfterGrammarCache cache, string key, int bytes = 100)
    {
        using var entry = cache.Publish(key, Build(cache, bytes), Path.Combine("proj", "p.fwdata"))!;
        return entry.Directory;
    }

    private bool Has(string key) => Directory.Exists(Path.Combine(_managed, AfterGrammarCache.FolderName, key));

    [Fact]
    public void ABaselineOutsideABaselinesFolderHasNoCache() =>
        Assert.Null(AfterGrammarCache.ForBaseline(Path.Combine(_managed, "elsewhere"), 1, 1, null));

    [Fact]
    public void APublishedEntryIsFoundAndAMissIsNull()
    {
        var cache = CacheOf();
        Publish(cache, "k1");

        using var hit = cache.TryGet("k1");
        Assert.NotNull(hit);
        Assert.True(File.Exists(hit!.ProjectFile));
        Assert.Null(cache.TryGet("other"));
    }

    [Fact]
    public void TheEntryCapEvictsTheLeastRecentlyUsedEntry()
    {
        var cache = CacheOf(maxEntries: 2);
        Publish(cache, "a");
        Publish(cache, "b");
        cache.TryGet("a")!.Dispose();

        Publish(cache, "c");

        Assert.True(Has("a"));
        Assert.False(Has("b"));
        Assert.True(Has("c"));
    }

    [Fact]
    public void TheByteCapEvictsUntilTheEntriesFitAndRefusesOneEntryOverTheCap()
    {
        var cache = CacheOf(maxBytes: 500, maxEntries: 10);
        Publish(cache, "a", 200);
        Publish(cache, "b", 200);
        Publish(cache, "c", 200);

        Assert.False(Has("a"));
        Assert.True(Has("b") && Has("c"));
        var oversize = Build(cache, 600);
        Assert.Null(cache.Publish("big", oversize, Path.Combine("proj", "p.fwdata")));
        Assert.True(Directory.Exists(oversize));
        Assert.False(Has("big"));
    }

    [Fact]
    public void AnEntryInUseSurvivesEvictionUntilItsHolderLetsGo()
    {
        var cache = CacheOf(maxEntries: 1);
        var held = cache.Publish("a", Build(cache), Path.Combine("proj", "p.fwdata"))!;
        using var other = cache.Publish("b", Build(cache), Path.Combine("proj", "p.fwdata"))!;

        Assert.True(File.Exists(held.ProjectFile));
        Assert.True(Has("a") && Has("b"));
        held.Dispose();
        Assert.False(Has("a"));
        Assert.True(Has("b"));
    }

    [Fact]
    public void ConcurrentPublishersOfOneKeyLeaveOneCompleteEntry()
    {
        var cache = CacheOf();
        var builds = Enumerable.Range(0, 8).Select(_ => Build(cache)).ToArray();

        var entries = builds.AsParallel().WithDegreeOfParallelism(8)
            .Select(build => cache.Publish("same", build, Path.Combine("proj", "p.fwdata"))).ToArray();

        Assert.All(entries, entry => { Assert.NotNull(entry); Assert.True(File.Exists(entry!.ProjectFile)); });
        Assert.Single(entries.Select(entry => entry!.ProjectFile).Distinct());
        foreach (var entry in entries) entry!.Dispose();
        Assert.Single(Directory.GetDirectories(Path.Combine(_managed, AfterGrammarCache.FolderName), "*"),
            directory => !Path.GetFileName(directory).StartsWith('.'));
        Assert.Empty(Directory.GetDirectories(Path.Combine(_managed, AfterGrammarCache.FolderName, ".building")));
    }

    private string Root => Path.Combine(_managed, AfterGrammarCache.FolderName);

    private static object? Call(AfterGrammarCache cache, string name, string arg) =>
        typeof(AfterGrammarCache).GetMethod(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.Static)!.Invoke(cache, [arg]);

    [Fact]
    public void AKeyFolderWithNoEntryFileIsSweptAndDoesNotStopAPublish()
    {
        var cache = CacheOf();
        var junk = Path.Combine(Root, "k", ".users");
        Directory.CreateDirectory(junk);
        File.WriteAllBytes(Path.Combine(junk, "x"), []);
        var build = Build(cache);

        using var entry = cache.Publish("k", build, Path.Combine("proj", "p.fwdata"));

        Assert.NotNull(entry);
        Assert.True(File.Exists(entry!.ProjectFile));
        Assert.True(File.Exists(Path.Combine(Root, "k", "entry.json")));
    }

    [Fact]
    public void APublishThatCannotMoveTheBuildLeavesItForTheCallerToUse()
    {
        var cache = CacheOf();
        using var winner = cache.Publish("k", Build(cache), Path.Combine("proj", "p.fwdata"))!;
        var build = Build(cache);
        File.Delete(Path.Combine(Root, "k", "proj", "p.fwdata"));

        var entry = cache.Publish("k", build, Path.Combine("proj", "p.fwdata"));

        Assert.Null(entry);
        Assert.True(File.Exists(Path.Combine(build, "proj", "p.fwdata")), "the build stays usable");
    }

    [Fact]
    public void AHoldAfterAnEvictionIsAMissAndLeavesNoFolderBehind()
    {
        var cache = CacheOf();
        using (cache.Publish("k", Build(cache), Path.Combine("proj", "p.fwdata"))) { }
        var entry = Path.Combine(Root, "k");

        Assert.True((bool)Call(cache, "TryRemove", entry)!);
        Assert.ThrowsAny<Exception>(() => Call(cache, "Hold", entry));

        Assert.False(Directory.Exists(entry));
        Assert.Null(cache.TryGet("k"));
        using var rebuilt = cache.Publish("k", Build(cache), Path.Combine("proj", "p.fwdata"));
        Assert.NotNull(rebuilt);
    }

    [Fact]
    public void AHoldOfAProcessThatIsGoneDoesNotPinTheEntry()
    {
        var cache = CacheOf(maxEntries: 1);
        Publish(cache, "a");
        File.WriteAllBytes(Path.Combine(Root, "a", ".users", "2147483646-dead"), []);

        Publish(cache, "b");

        Assert.False(Has("a"));
        Assert.True(Has("b"));
    }

    [Fact]
    public void ABuildFolderIsSweptOnlyWhenItsOwningProcessIsDead()
    {
        var cache = CacheOf();
        var live = Build(cache);
        Directory.CreateDirectory(Path.Combine(live, "proj"));
        File.WriteAllBytes(Path.Combine(live, "proj", "p.fwdata"), new byte[10]);
        Directory.SetLastWriteTimeUtc(live, DateTime.UtcNow.AddDays(-2));
        var dead = Path.Combine(Path.GetDirectoryName(live)!, "2147483646-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dead);

        cache.SweepOrphans();

        Assert.True(Directory.Exists(live));
        Assert.False(Directory.Exists(dead));
    }

    [Fact]
    public void EveryInputOfTheBuildChangesTheKey()
    {
        var token = new BaselineToken("p", "sha256:" + new string('1', 64), "v1", "2026-09-24T10:00:00Z", "sha256:" + new string('2', 64));
        string Key(string intent = "i", string[]? prerequisites = null, BaselineToken? baseline = null, string parser = "p1",
            string build = "b1") => AfterGrammarCache.Key(intent, prerequisites ?? ["x"], baseline ?? token, parser, build);
        var keys = new[]
        {
            Key(), Key(intent: "i2"), Key(prerequisites: ["y"]), Key(prerequisites: []), Key(parser: "p2"), Key(build: "b2"),
            Key(baseline: new BaselineToken("p", "sha256:" + new string('3', 64), "v1", "2026-09-24T10:00:00Z", token.BundleDigest)),
            Key(baseline: new BaselineToken("p", token.SemanticSnapshotDigest, "v1", "2026-09-24T10:00:00Z", "sha256:" + new string('4', 64))),
        };

        Assert.Equal(keys.Length, keys.Distinct().Count());
        Assert.Equal(Key(), Key());
    }
}
