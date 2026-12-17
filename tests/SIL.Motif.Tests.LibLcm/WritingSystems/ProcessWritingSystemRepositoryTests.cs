using SIL.Motif.Host.Platform;
using SIL.Motif.Host;
using SIL.LCModel.Core.WritingSystems;
using SIL.Motif.Host.LcmUtils;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using SIL.Motif.Cli;
using SIL.Motif.Commands;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.WritingSystems;

/// <summary>
/// Pins that caches opened by this test process save their shared writing systems into the process's
/// own repository and never into the machine-wide one, which concurrent test processes would contend on.
/// </summary>
[Collection(LcmCacheTestCollection.Name)]
public sealed class ProcessWritingSystemRepositoryTests
{
    private static readonly TimeSpan ChildHangGuard = TimeSpan.FromSeconds(90);

    private readonly PristineProjectFixture _pristine;

    public ProcessWritingSystemRepositoryTests(PristineProjectFixture pristine)
    {
        _pristine = pristine;
    }

    [Fact]
    public void RepositoryLockNameMatchesFilesystemAliases()
    {
        var root = Path.Combine(BuildOutput.ProductDirectory, "RepositoryLockIdentity",
            Guid.NewGuid().ToString("N"));
        var repositoryPath = Path.Combine(root, "WritingSystems");
        var aliasPath = HostPlatform.IsWindows || HostPlatform.IsMacOS
            ? Path.Combine(root, "WRITINGSYSTEMS")
            : Path.Combine(root, "writing-systems-link");
        Directory.CreateDirectory(repositoryPath);

        try
        {
            if (!HostPlatform.IsWindows && !HostPlatform.IsMacOS)
                Directory.CreateSymbolicLink(aliasPath, repositoryPath);

            Assert.Equal(
                SerializedGlobalWritingSystemRepository.GetRepositoryLockName(repositoryPath),
                SerializedGlobalWritingSystemRepository.GetRepositoryLockName(aliasPath));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void ConcurrentScratchLoadsLeaveTheProcessRepositoryInstalled()
    {
        var installed = ProcessWritingSystemRepository.CurrentOutsideScratchLoads();
        var projects = Enumerable.Range(0, 8).Select(_ => _pristine.CopyProjectFile()).ToArray();

        Parallel.ForEach(projects, new ParallelOptions { MaxDegreeOfParallelism = projects.Length }, project =>
        {
            using var cache = new FwDataProjectLoader().LoadScratchCache(project);
        });

        Assert.Same(installed, ProcessWritingSystemRepository.CurrentOutsideScratchLoads());
    }

    [Fact]
    public void ConcurrentCacheDisposalsNeverCollideInTheSharedWritingSystemRepository()
    {
        FwDataProjectLoader.Init();
        var repository = Assert.IsType<SerializedGlobalWritingSystemRepository>(
            ProcessWritingSystemRepository.CurrentOutsideScratchLoads());
        const string tag = "qaa-x-race";
        try
        {
            for (var round = 0; round < 20; round++)
            {
                var definitions = Enumerable.Range(0, 8).Select(_ => new CoreWritingSystemDefinition(tag)).ToArray();
                Parallel.ForEach(definitions, new ParallelOptions { MaxDegreeOfParallelism = definitions.Length },
                    definition => repository.Set(definition));
                repository.Remove(tag);
            }
        }
        finally
        {
            if (repository.Contains(tag)) repository.Remove(tag);
        }
    }

    [Fact]
    public async Task DiscardingRepositoryReadsWaitForSharedRepositoryWriters()
    {
        FwDataProjectLoader.Init();
        var decoy = DiscardingGlobalWritingSystemRepository.Create();
        var repository = Assert.IsType<SerializedGlobalWritingSystemRepository>(
            ProcessWritingSystemRepository.CurrentOutsideScratchLoads());
        const string tag = "qaa-x-discarding-remove";
        try
        {
            repository.Set(new CoreWritingSystemDefinition(tag));
            decoy.Remove(tag);
            Assert.True(repository.Contains(tag));
        }
        finally
        {
            if (repository.Contains(tag)) repository.Remove(tag);
        }

        using var writerGate = new WorkerMutexOwner(
            SerializedGlobalWritingSystemRepository.GetRepositoryLockName(decoy.PathToWritingSystems));
        Assert.True(Wait.For(writerGate.TryAcquire, ChildHangGuard));

        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = Task.Run(() =>
        {
            readStarted.SetResult();
            decoy.TryGet("en", out _);
        });

        try
        {
            await readStarted.Task.WaitAsync(ChildHangGuard);
            Assert.NotSame(read, await Task.WhenAny(read, Task.Delay(TimeSpan.FromMilliseconds(100))));
        }
        finally
        {
            writerGate.Release();
        }

        await read.WaitAsync(ChildHangGuard);
    }

    [Fact]
    public async Task ReplacingASharedWritingSystemSwapsItsFileWithoutRemovingIt()
    {
        FwDataProjectLoader.Init();
        var repository = Assert.IsType<SerializedGlobalWritingSystemRepository>(
            ProcessWritingSystemRepository.CurrentOutsideScratchLoads());
        const string tag = "qaa-x-replace-in-place";
        var folder = repository.PathToWritingSystems;
        var fileName = tag + ".ldml";
        var sentinelName = "replace-sentinel-" + Guid.NewGuid().ToString("N") + ".txt";
        var deleted = new ConcurrentQueue<string>();
        var created = new ConcurrentQueue<string>();
        var sentinelSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            repository.Set(new CoreWritingSystemDefinition(tag) { WindowsLcid = "1001" });
            Assert.True(File.Exists(Path.Combine(folder, fileName)));

            using var watcher = new FileSystemWatcher(folder);
            watcher.Deleted += (_, change) => deleted.Enqueue(change.Name!);
            watcher.Created += (_, change) =>
            {
                created.Enqueue(change.Name!);
                if (change.Name == sentinelName) sentinelSeen.TrySetResult();
            };
            watcher.EnableRaisingEvents = true;

            var replacement = new CoreWritingSystemDefinition(repository.Get(tag), cloneId: true)
            {
                WindowsLcid = "2002",
            };
            repository.Replace(tag, replacement);

            File.WriteAllText(Path.Combine(folder, sentinelName), "");
            await sentinelSeen.Task.WaitAsync(ChildHangGuard);

            Assert.DoesNotContain(created, name => name.EndsWith(".localrepoupdate", StringComparison.Ordinal));
            // Only Linux's watcher is relied on to report a rename over the file as a non-delete.
            if (HostPlatform.IsLinux) Assert.DoesNotContain(fileName, deleted);
            Assert.Contains("2002", File.ReadAllText(Path.Combine(folder, fileName)));
        }
        finally
        {
            File.Delete(Path.Combine(folder, sentinelName));
            if (repository.Contains(tag)) repository.Remove(tag);
        }
    }

    [Fact]
    public void ReplacingASharedWritingSystemWithAnEqualDefinitionLeavesItsFileUntouched()
    {
        FwDataProjectLoader.Init();
        var repository = Assert.IsType<SerializedGlobalWritingSystemRepository>(
            ProcessWritingSystemRepository.CurrentOutsideScratchLoads());
        const string tag = "qaa-x-replace-unchanged";
        var path = Path.Combine(repository.PathToWritingSystems, tag + ".ldml");
        try
        {
            repository.Set(new CoreWritingSystemDefinition(tag) { WindowsLcid = "1001" });
            var bytesBefore = File.ReadAllBytes(path);
            var writtenBefore = File.GetLastWriteTimeUtc(path);

            repository.Set(new CoreWritingSystemDefinition(repository.Get(tag), cloneId: true));
            var newer = new CoreWritingSystemDefinition(repository.Get(tag), cloneId: true);
            newer.DateModified = newer.DateModified.AddDays(1);
            repository.Replace(tag, newer);

            Assert.Equal(bytesBefore, File.ReadAllBytes(path));
            Assert.Equal(writtenBefore, File.GetLastWriteTimeUtc(path));
        }
        finally
        {
            if (repository.Contains(tag)) repository.Remove(tag);
        }
    }

    [Fact]
    public void ReplacingASharedWritingSystemUnderANewTagMovesItsFile()
    {
        FwDataProjectLoader.Init();
        var repository = Assert.IsType<SerializedGlobalWritingSystemRepository>(
            ProcessWritingSystemRepository.CurrentOutsideScratchLoads());
        const string oldTag = "qaa-x-replace-old";
        const string newTag = "qaa-x-replace-new";
        var oldPath = Path.Combine(repository.PathToWritingSystems, oldTag + ".ldml");
        var newPath = Path.Combine(repository.PathToWritingSystems, newTag + ".ldml");
        try
        {
            repository.Set(new CoreWritingSystemDefinition(oldTag) { WindowsLcid = "1001" });
            var renamed = new CoreWritingSystemDefinition(repository.Get(oldTag), cloneId: true)
            {
                LanguageTag = newTag,
            };

            repository.Replace(oldTag, renamed);

            Assert.False(File.Exists(oldPath));
            Assert.True(File.Exists(newPath));
            Assert.False(repository.Contains(oldTag));
            Assert.True(repository.Contains(newTag));
            Assert.Contains("1001", File.ReadAllText(newPath));
        }
        finally
        {
            if (repository.Contains(oldTag)) repository.Remove(oldTag);
            if (repository.Contains(newTag)) repository.Remove(newTag);
            File.Delete(oldPath);
        }
    }

    [Fact]
    public async Task ConcurrentSampleBuildersKeepTheSharedWritingSystemRepositoryReadable()
    {
        const int rounds = 3;
        const int buildersPerRound = 16;
        var root = Path.Combine(BuildOutput.ProductDirectory, "ConcurrentSampleBuilders",
            Guid.NewGuid().ToString("N"));
        var repositoryRoot = Path.GetFullPath(Path.Combine(BuildOutput.ProductDirectory, "..", ".."));
        var builderPath = Path.Combine(BuildOutput.ProductDirectory,
            HostPlatform.IsWindows ? "SIL.Motif.SampleProjects.exe" : "SIL.Motif.SampleProjects");
        var samplePath = Path.Combine(SyntheticSampleInputs.SampleDirectory(repositoryRoot, "synthetic-turkic"), "sample.json");
        Directory.CreateDirectory(root);

        try
        {
            for (var round = 0; round < rounds; round++)
            {
                var builds = await Task.WhenAll(Enumerable.Range(0, buildersPerRound).Select(async index =>
                {
                    var outputRoot = Path.Combine(root, $"build-{round}-{index}");
                    var start = new ProcessStartInfo(builderPath)
                    {
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    };
                    start.ArgumentList.Add("build");
                    start.ArgumentList.Add(samplePath);
                    start.ArgumentList.Add(outputRoot);
                    using var process = Process.Start(start)
                        ?? throw new InvalidOperationException("Could not start the sample builder.");
                    var output = process.StandardOutput.ReadToEndAsync();
                    var error = process.StandardError.ReadToEndAsync();
                    var exited = await WaitForChildExitAsync(process, ChildHangGuard);
                    return (
                        OutputRoot: outputRoot,
                        TimedOut: !exited,
                        ExitCode: process.HasExited ? process.ExitCode : (int?)null,
                        Output: await CaptureChildTextAsync(output),
                        Error: await CaptureChildTextAsync(error));
                }));

                Assert.All(builds, build =>
                {
                    var outcome = build.TimedOut
                        ? $"timed out after {ChildHangGuard}"
                        : $"exited with code {build.ExitCode}";
                    Assert.True(!build.TimedOut && build.ExitCode == 0,
                        $"Sample builder {outcome}.\nstderr: {build.Error}\nstdout: {build.Output}");
                });
                Assert.All(builds, build => Assert.True(File.Exists(Path.Combine(build.OutputRoot,
                    "MotifSyntheticTurkic", "WritingSystemStore", "en.ldml"))));
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddingAWritingSystemInAnApplyWritesTheSharedRepositoryOnlyWhenTheLoaderMay(bool keepInProject)
    {
        FwDataProjectLoader.Init();
        var repository = Assert.IsType<SerializedGlobalWritingSystemRepository>(
            ProcessWritingSystemRepository.CurrentOutsideScratchLoads());
        var tag = "qaa-x-w2-" + (keepInProject ? "local" : "shared");
        var project = _pristine.CopyProjectFile();
        var projectStore = Path.Combine(Path.GetDirectoryName(project)!, "WritingSystemStore", tag + ".ldml");
        if (repository.Contains(tag)) repository.Remove(tag);
        try
        {
            var loader = new FwDataProjectLoader { KeepWritingSystemsInProject = keepInProject };
            using (var cacheLease = ProjectApplyLease.TryAcquire(project)!)
            using (var cache = loader.LoadCacheForWrite(project, cacheLease))
            {
                var add = new SIL.Motif.Contract.Model.Proposal(new Dictionary<string, string> { ["writingSystems"] = "1.0" },
                    SIL.Motif.Contract.Ids.CanonicalId.Mint(), null,
                    SIL.Motif.Runner.Composers.AddVernacularWritingSystemComposer.Build(cache, new(tag, null)));
                SIL.Motif.Runner.Apply.ProposalApplier.Apply(cache, add, SIL.Motif.Tests.TestFixtures.ScratchDryRun.Of(cache, add).Anchor, "motif-tests");
                loader.Save(cache);
            }

            Assert.True(File.Exists(projectStore), "the project's own store always holds the definition");
            Assert.Equal(!keepInProject, repository.Contains(tag));
        }
        finally
        {
            if (repository.Contains(tag)) repository.Remove(tag);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EditingAnExistingWritingSystemInAnApplyWritesTheSharedRepositoryOnlyWhenTheLoaderMay(bool keepInProject)
    {
        FwDataProjectLoader.Init();
        var repository = Assert.IsType<SerializedGlobalWritingSystemRepository>(
            ProcessWritingSystemRepository.CurrentOutsideScratchLoads());
        var font = "W2Font" + (keepInProject ? "Local" : "Shared");
        var project = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader { KeepWritingSystemsInProject = keepInProject };
        string tag;
        using (var cacheLease = ProjectApplyLease.TryAcquire(project)!)
        using (var cache = loader.LoadCacheForWrite(project, cacheLease))
        {
            var writingSystem = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem;
            tag = writingSystem.Id;
            writingSystem.DefaultFont = new SIL.WritingSystems.FontDefinition(font);
            cache.ServiceLocator.WritingSystemManager.Set(writingSystem);
            loader.Save(cache);
        }

        var projectStore = Path.Combine(Path.GetDirectoryName(project)!, "WritingSystemStore", tag + ".ldml");
        Assert.Contains(font, File.ReadAllText(projectStore));
        var shared = repository.Contains(tag) && repository.Get(tag).DefaultFont?.Name == font;
        Assert.Equal(!keepInProject, shared);
    }

    [Fact]
    public void ScratchCacheRestoresTheRepositorySelectedForTheProcess()
    {
        var repository = ProcessWritingSystemRepository.CurrentOutsideScratchLoads();

        using (_pristine.NewScratch()) { }

        Assert.Same(repository, ProcessWritingSystemRepository.CurrentOutsideScratchLoads());
    }

    [Fact]
    public void TheSeededMastersWritingSystemsWereSavedIntoTheProcessRepository()
    {
        var saved = Directory.EnumerateFiles(ProcessWritingSystemRepository.BasePath, "*.ldml", SearchOption.AllDirectories)
            .Select(Path.GetFileNameWithoutExtension)
            .ToArray();

        Assert.Contains(NewLangProjFixture.VernacularTag, saved);
    }

    [Fact]
    public async Task ReadOnlyMotifProcessLeavesEveryWritingSystemRepositoryUnchanged()
    {
        var machineStore = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "SIL", "WritingSystemRepository");
        var machineStoreBefore = SnapshotFiles(machineStore);
        var processStoreBefore = SnapshotFiles(ProcessWritingSystemRepository.BasePath);
        var childStore = Path.Combine(
            Path.GetTempPath(), "SIL.Motif.Tests.WritingSystems",
            Environment.ProcessId + "-child-" + Guid.NewGuid().ToString("N"));
        var previousRepositoryPath = Environment.GetEnvironmentVariable(
            ProcessWritingSystemRepository.RepositoryPathVariable);
        var childWorkerRoot = Path.Combine(
            Path.GetTempPath(), "SIL.Motif.Tests.Cli", Environment.ProcessId + "-" + Guid.NewGuid().ToString("N"));

        try
        {
            Environment.SetEnvironmentVariable(ProcessWritingSystemRepository.RepositoryPathVariable, childStore);
            var fwDataPath = _pristine.CopyProjectFile();
            var start = CliProcess.NewStart();
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.Environment[MotifSettings.WorkerRoot] = childWorkerRoot;
            CliProcess.UnderFaultHost(start, "--no-runner");
            start.ArgumentList.Add("open");
            start.ArgumentList.Add(fwDataPath);
            start.ArgumentList.Add("--json");
            using var process = Process.Start(start)!;
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            var exited = await WaitForChildExitAsync(process, ChildHangGuard);
            var output = await CaptureChildTextAsync(outputTask);
            var error = await CaptureChildTextAsync(errorTask);
            Assert.True(exited,
                $"motif open did not exit before {ChildHangGuard}.\nstderr: {error}\nstdout: {output}");

            Assert.True(process.ExitCode == 0, $"motif open failed: {error}\n{output}");
            Assert.Equal(machineStoreBefore, SnapshotFiles(machineStore));
            Assert.Equal(processStoreBefore, SnapshotFiles(ProcessWritingSystemRepository.BasePath));
            Assert.Empty(SnapshotFiles(childStore));
        }
        finally
        {
            Environment.SetEnvironmentVariable(
                ProcessWritingSystemRepository.RepositoryPathVariable, previousRepositoryPath);
            try { Directory.Delete(childStore, recursive: true); }
            catch (DirectoryNotFoundException) { }
            try { Directory.Delete(childWorkerRoot, recursive: true); }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static string[] SnapshotFiles(string root)
    {
        if (!Directory.Exists(root)) return [];

        return Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .OrderBy(path => Path.GetRelativePath(root, path), StringComparer.Ordinal)
            .Select(path => string.Join("|",
                Path.GetRelativePath(root, path),
                new FileInfo(path).Length,
                File.GetLastWriteTimeUtc(path).Ticks,
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))))
            .ToArray();
    }

    private static async Task<bool> WaitForChildExitAsync(Process process, TimeSpan timeout)
    {
        try
        {
            await process.WaitForExitAsync().WaitAsync(Wait.Scaled(timeout));
            return true;
        }
        catch (TimeoutException)
        {
            if (process.HasExited) return true;

            process.Kill(entireProcessTree: true);
            try
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch (TimeoutException)
            {
            }

            return false;
        }
    }

    private static async Task<string> CaptureChildTextAsync(Task<string> capture)
    {
        // A diagnostic read must not fail the test: the caller reports whatever text the child left.
        var finished = await Task.WhenAny(capture, Task.Delay(Wait.Scaled(TimeSpan.FromSeconds(5))));
        return finished == capture ? await capture : "<stream did not close before the diagnostic deadline>";
    }
}
