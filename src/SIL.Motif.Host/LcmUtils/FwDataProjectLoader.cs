// Adapted from languageforge-lexbox's FwDataMiniLcmBridge/LcmUtils/ProjectLoader.cs (SIL Global, MIT).

using SIL.Motif.Host;
using SIL.Motif.Projection;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Core.WritingSystems;
using SIL.LCModel.Infrastructure;
using SIL.LCModel.Utils;
using SIL.WritingSystems;
using SIL.Motif.Host.Platform;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Host.LcmUtils;

/// <summary>
/// Opens an existing FieldWorks <c>.fwdata</c> project headlessly: performs the required ICU/SLDR
/// native initialization once per process, then loads the project via
/// an exclusive XML backend with a non-interactive <see cref="ILcmUI"/> and progress shim.
/// </summary>
public class FwDataProjectLoader
{
    private static bool _init;
    private static readonly object InitLock = new();
    /// <summary>The major version of the bundled SIL ICU: the one place it is named, for library names, data and exported symbols.</summary>
    internal const int IcuMajorVersion = 70;

    private static IntPtr[] _loadedIcuLibraryHandles = [];
    private static string[] _loadedIcuLibraryPaths = [];

    /// <summary>
    /// Initializes ICU and SLDR. Idempotent — only runs once per process. Must happen before any
    /// <see cref="LcmCache"/> is created; this is the classic headless-load blocker if skipped or
    /// ordered wrong. If <c>MOTIF_WRITING_SYSTEM_REPOSITORY_PATH</c> is set before the first call,
    /// its directory becomes this process's global writing-system repository. When unset, this
    /// method leaves the current repository slot untouched. The SLDR answers from its local cache and never from
    /// the network unless <see cref="MotifSettings.SldrOnline"/> is set.
    /// </summary>
    public static void Init()
    {
        if (_init) return;

        lock (InitLock)
        {
            if (_init) return;

            var dataDirectory = MachineScope.FullPath(Path.Combine(
                AppContext.BaseDirectory, "IcuData", $"icudt{IcuMajorVersion}l"));

            var overrideDataPath = MachineScope.FullPath(Path.Combine(
                dataDirectory, "..", "data", "UnicodeDataOverrides.txt"));
            var requiredDataFiles = new[]
            {
                Path.Combine(dataDirectory, "nfc_fw.nrm"),
                Path.Combine(dataDirectory, "nfkc_fw.nrm"),
                overrideDataPath,
            };
            var missingDataFiles = requiredDataFiles.Where(path => !File.Exists(path)).ToArray();
            if (missingDataFiles.Length > 0)
            {
                throw CreateCustomIcuFailure(dataDirectory, [],
                    "bundled FieldWorks normalization data is missing: " + string.Join(", ", missingDataFiles));
            }

            // .NET binds its own ICU on first culture use; after SIL ICU 70 is loaded that bind can abort on macOS.
            _ = string.Compare("a", "b", StringComparison.CurrentCulture);

            string[] loadedLibraries;
            try
            {
                loadedLibraries = LoadBundledIcuLibraries();
                Icu.Wrapper.DataDirectory = dataDirectory;
                RegisterCustomIcuResolver(loadedLibraries);
                InitializeCustomIcuDataDirectory(dataDirectory);
            }
            catch (Exception exception)
            {
                throw CreateCustomIcuFailure(dataDirectory, _loadedIcuLibraryPaths,
                    exception.GetType().Name + ": " + exception.Message, exception);
            }

            if (!CustomIcu.HaveCustomIcuLibrary)
            {
                throw CreateCustomIcuFailure(dataDirectory, loadedLibraries,
                    "LibLCM reports HaveCustomIcuLibrary=false and would use stock normalization");
            }

            EnsureSldr();
            InstallConfiguredGlobalWritingSystemRepository();
            _init = true;
        }
    }

    /// <summary>
    /// The loaded ICU i18n library, which holds the transliterator API, for a call the icu.net wrapper lacks. Call after
    /// <see cref="Init"/>; the bundled libraries load in the order data, uc, i18n, io, tu.
    /// </summary>
    internal static IntPtr IcuI18nHandle() =>
        _loadedIcuLibraryHandles.Length > 2
            ? _loadedIcuLibraryHandles[2]
            : throw new InvalidOperationException("The SIL ICU libraries are not loaded; call FwDataProjectLoader.Init first.");

    private static void InitializeCustomIcuDataDirectory(string dataDirectory)
    {
        var previousIcuDataDirectory = Environment.GetEnvironmentVariable("ICU_DATA");
        try
        {
            Environment.SetEnvironmentVariable("ICU_DATA", dataDirectory, EnvironmentVariableTarget.Process);
            CustomIcu.InitIcuDataDir();
        }
        finally
        {
            Environment.SetEnvironmentVariable(
                "ICU_DATA", previousIcuDataDirectory, EnvironmentVariableTarget.Process);
        }
    }

    private static string[] LoadBundledIcuLibraries()
    {
        var baseDirectory = AppContext.BaseDirectory;
        string libraryDirectory;
        string[] libraryNames;

        if (HostPlatform.IsWindows && RuntimeInformation.ProcessArchitecture == Architecture.X64)
        {
            libraryDirectory = Path.Combine(baseDirectory, "lib", "win-x64");
            libraryNames = [$"icudt{IcuMajorVersion}.dll", $"icuuc{IcuMajorVersion}.dll", $"icuin{IcuMajorVersion}.dll",
                $"icuio{IcuMajorVersion}.dll", $"icutu{IcuMajorVersion}.dll"];
        }
        else if (HostPlatform.IsLinux && RuntimeInformation.ProcessArchitecture == Architecture.X64)
        {
            libraryDirectory = baseDirectory;
            libraryNames =
            [
                $"libicudata.so.{IcuMajorVersion}", $"libicuuc.so.{IcuMajorVersion}", $"libicui18n.so.{IcuMajorVersion}",
                $"libicuio.so.{IcuMajorVersion}", $"libicutu.so.{IcuMajorVersion}",
            ];
        }
        else if (HostPlatform.IsMacOS && RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.X64)
        {
            libraryDirectory = baseDirectory;
            libraryNames =
            [
                $"libicudata.{IcuMajorVersion}.dylib", $"libicuuc.{IcuMajorVersion}.dylib", $"libicui18n.{IcuMajorVersion}.dylib",
                $"libicuio.{IcuMajorVersion}.dylib", $"libicutu.{IcuMajorVersion}.dylib",
            ];
        }
        else
        {
            throw new PlatformNotSupportedException(
                $"SIL ICU 70 is not configured for {RuntimeInformation.ProcessArchitecture} on {RuntimeInformation.OSDescription}.");
        }

        var paths = libraryNames.Select(name => Path.Combine(libraryDirectory, name)).ToArray();
        var missingPaths = paths.Where(path => !File.Exists(path)).ToArray();
        if (missingPaths.Length > 0)
        {
            throw new DllNotFoundException(
                "Expected bundled SIL ICU libraries were not found: " + string.Join(", ", missingPaths));
        }

        var handles = new List<IntPtr>(paths.Length);
        var loadedPaths = new List<string>(paths.Length);
        try
        {
            foreach (var path in paths)
            {
                handles.Add(NativeLibrary.Load(path));
                loadedPaths.Add(path);
            }
        }
        finally
        {
            _loadedIcuLibraryHandles = handles.ToArray();
            _loadedIcuLibraryPaths = loadedPaths.ToArray();
        }

        return paths;
    }

    private static void RegisterCustomIcuResolver(IReadOnlyCollection<string> loadedLibraries)
    {
        var icuuc = loadedLibraries.First(path => Path.GetFileName(path).StartsWith(
            HostPlatform.IsWindows ? "icuuc" : "libicuuc", StringComparison.OrdinalIgnoreCase));
        NativeLibrary.SetDllImportResolver(typeof(CustomIcu).Assembly, (name, _, _) =>
            string.Equals(name, $"icuuc{IcuMajorVersion}.dll", StringComparison.OrdinalIgnoreCase)
                ? NativeLibrary.Load(icuuc)
                : IntPtr.Zero);
    }

    private static WritingSystemLibraryException CreateCustomIcuFailure(
        string dataDirectory, IReadOnlyCollection<string> loadedLibraries, string cause, Exception? innerException = null)
    {
        var loaded = loadedLibraries.Count == 0
            ? "No bundled ICU native library was loaded."
            : "Bundled ICU native libraries loaded from: " + string.Join(", ", loadedLibraries) + ".";
        return new WritingSystemLibraryException(
            "Motif refuses to open a FieldWorks project without SIL ICU 70. " + cause + ". " + loaded + " " +
            $"Motif's bundled ICU data directory is '{dataDirectory}'. Expected nfc_fw.nrm, nfkc_fw.nrm, " +
            $"and UnicodeDataOverrides.txt beside that directory or its parent data directory.",
            innerException);
    }
    // An online SLDR lookup is a hidden network dependency that serializes concurrent first opens, so it is opt-in.
    private static bool SldrOfflineByDefault() =>
        string.IsNullOrWhiteSpace(MotifSettings.Text(MotifSettings.SldrOnline));

    // Only Init calls this: a command that opens no project cache calls Init before it reads a language tag.
    private static void EnsureSldr()
    {
        lock (InitLock)
        {
            if (Sldr.IsInitialized) return;
            try { InitializeSldr(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or TargetInvocationException)
            {
                var cause = (exception as TargetInvocationException)?.InnerException ?? exception;
                throw new WritingSystemLibraryException(
                    "Motif could not start its writing-system library: " + cause.Message, exception);
            }
        }
    }

    private static void InitializeSldr()
    {
        var cachePath = MotifDataPaths.TrySldrCache();
        if (string.IsNullOrWhiteSpace(cachePath))
        {
            Sldr.Initialize(offlineTestMode: SldrOfflineByDefault());
            return;
        }

        Directory.CreateDirectory(cachePath);
        // The cache-path overload is internal to SIL.WritingSystems; the pinning test fails if it is renamed.
        var initialize = typeof(Sldr).GetMethod(nameof(Sldr.Initialize), BindingFlags.Static | BindingFlags.NonPublic,
            [typeof(bool), typeof(string)]) ?? throw new InvalidOperationException(
            $"SIL.WritingSystems no longer offers Sldr.Initialize(bool, string), which '{nameof(MotifDataPaths)}.{nameof(MotifDataPaths.SldrCache)}' needs.");
        initialize.Invoke(null, [SldrOfflineByDefault(), MachineScope.FullPath(cachePath)]);
    }

    // Installs the serialized repository over the one selected by the environment, or the default.
    private static void InstallConfiguredGlobalWritingSystemRepository()
    {
        var configuredPath = MotifSettings.Text(MotifSettings.WritingSystemRepositoryPath);
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            var repositoryPath = MachineScope.FullPath(configuredPath);
            Directory.CreateDirectory(repositoryPath);
            RedirectDefaultWritingSystemRepository(repositoryPath);
        }

        var repository = SerializedGlobalWritingSystemRepository.Create();

        var key = typeof(CoreGlobalWritingSystemRepository).FullName!;
        if (SingletonsContainer.Item(key) is not null) SingletonsContainer.Remove(key);
        SingletonsContainer.Add(key, repository);
    }

    /// <summary>
    /// Opens an existing <c>.fwdata</c> project under its exclusive file lock, including when project sharing is enabled.
    /// </summary>
    /// <param name="fwDataFilePath">
    /// Full path to the project's .fwdata file. Expected layout is
    /// <c>{projectsFolder}/{projectName}/{projectName}.fwdata</c>, matching FieldWorks' own
    /// project-folder convention.
    /// </param>
    /// <param name="templatesFolder">
    /// Folder LibLCM expects to exist for new-project templates. Its contents are not needed to
    /// open an existing project; defaults to a scratch folder under the temp path.
    /// </param>
    /// <remarks>
    /// Which one do I want? If the caller does not own the project and intend to persist it — a
    /// copy, a temp project, a read-only analysis — use <see cref="LoadScratchCache"/> instead.
    /// </remarks>
    public virtual LcmCache LoadCache(string fwDataFilePath, string? templatesFolder = null) =>
        OpenSerialized(fwDataFilePath, () =>
        {
            using (KeepWritingSystemsInProject ? SuppressGlobalWritingSystemPersistence() : null)
                return LoadCacheCore(fwDataFilePath, templatesFolder, OpenMode.Read, null, false);
        });

    /// <summary>
    /// Opens a live project that the caller will save. <see cref="Save(LcmCache)"/> accepts only a cache opened this way.
    /// </summary>
    /// <remarks>
    /// The lease must already be held when this is called: a lease taken after the load would let a save write a model
    /// that never saw another writer's change. It is not re-entrant, so a caller that holds it passes it down.
    /// </remarks>
    internal virtual LcmCache LoadCacheForWrite(string fwDataFilePath, ProjectApplyLease lease, string? templatesFolder = null)
    {
        ArgumentNullException.ThrowIfNull(lease);
        RequireLease(lease, fwDataFilePath);
        return OpenSerialized(fwDataFilePath, () =>
        {
            using (KeepWritingSystemsInProject ? SuppressGlobalWritingSystemPersistence() : null)
                return LoadCacheCore(fwDataFilePath, templatesFolder, OpenMode.Write, lease, false);
        });
    }

    private static void RequireLease(ProjectApplyLease lease, string fwDataFilePath)
    {
        if (!lease.IsHeld)
            throw new InvalidOperationException($"Refusing to use a released project lease for '{fwDataFilePath}'.");
        if (!string.Equals(lease.FwDataPath, MachineScope.FullPath(fwDataFilePath), HostPaths.Comparison))
            throw new InvalidOperationException(
                $"Refusing to use the lease for '{lease.FwDataPath}' on '{MachineScope.FullPath(fwDataFilePath)}'.");
    }

    /// <summary>
    /// When set, a cache this loader opens saves its writing systems into the project's own <c>WritingSystemStore</c> and never into the
    /// shared repository other projects read. The project is still persisted; only the shared copy is skipped. That covers every
    /// writing-system change the cache saves, an edit to an existing writing system (font, keyboard, default) as much as an added one.
    /// </summary>
    /// <remarks>
    /// Apply sets it. A Proposal that adds a writing system to a copy or to a project under test must not leave that
    /// definition in the repository every other project and every later Dry Run reads: LibLCM seeds a new definition from the
    /// shared one, so a leftover <c>ta-Latn.ldml</c> made the next project's add of <c>ta-Latn</c> refuse as already existing.
    /// </remarks>
    public bool KeepWritingSystemsInProject { get; init; }


    private static LcmCache OpenSerialized(string fwDataFilePath, Func<LcmCache> open)
    {
        // Wait for this file's reader, under any of its names, before the load gate the whole process shares.
        using var startup = ProjectStartupGate.Enter(fwDataFilePath,
            waitBudget: LinkedFiles.IsLinked(fwDataFilePath) ? LinkedFiles.WaitBudget : null);
        return MemoryBudget.Open(fwDataFilePath, () => Serialized(open));
    }

    // One cache opens at a time in a process: LibLCM's startup is not thread-safe, and neither is the decoy swap.
    private static readonly object LoadGate = new();

    /// <summary>
    /// Runs <paramref name="open"/> while no other cache in this process is being opened through this type.
    /// </summary>
    /// <remarks>
    /// Two overlapping opens corrupt LibLCM's own project startup, and two overlapping scratch opens leak the
    /// writing-system decoy into the process-wide slot for good, since the second saves the first's decoy as
    /// the repository to restore. Every later real open would then silently stop persisting writing
    /// systems. Code that creates a cache through LibLCM directly must go through this gate too.
    /// Pinned by <c>ConcurrentScratchLoadsLeaveTheProcessRepositoryInstalled</c>.
    /// </remarks>
    internal static T Serialized<T>(Func<T> open)
    {
        lock (LoadGate) return open();
    }

    // Non-virtual, so LoadScratchCache bypasses the virtual LoadCache: overriding one never double-counts.
    private static LcmCache LoadCacheCore(string fwDataFilePath, string? templatesFolder, OpenMode mode, ProjectApplyLease? lease,
        bool allowMigration)
    {
        Init();

        var projectFolder = Path.GetDirectoryName(MachineScope.FullPath(fwDataFilePath))
            ?? throw new ArgumentException($"Could not determine project folder from '{fwDataFilePath}'.", nameof(fwDataFilePath));
        var projectsPath = Path.GetDirectoryName(projectFolder)
            ?? throw new ArgumentException($"Could not determine projects folder from '{fwDataFilePath}'.", nameof(fwDataFilePath));

        templatesFolder ??= MachineScope.Scratch("SIL.Motif.Templates");
        if (!Directory.Exists(projectsPath)) Directory.CreateDirectory(projectsPath);
        if (!Directory.Exists(templatesFolder)) Directory.CreateDirectory(templatesFolder);

        var lcmDirectories = new LcmDirectories(projectsPath, templatesFolder);
        var progress = new LcmThreadedProgress();
        // A reader of a linked file's other name holds it for as long as a whole read, not for an instant.
        var attempts = LinkedFiles.IsLinked(fwDataFilePath) ? LinkedHeldOpenAttempts : HeldOpenAttempts;
        try
        {
            return RetryWhileHeld(fwDataFilePath, () =>
            {
                if (FailsWritingSystemLoadForTest(fwDataFilePath))
                    throw new KeyNotFoundException("The writing system qaa-x-test was not found in this manager.");
                if (HoldsProjectFileForTest(fwDataFilePath))
                    throw new IOException("Injected sharing violation.", unchecked((int)0x80070020));
                var loadStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                var cache = ExclusiveXmlCache.Open(MachineScope.FullPath(fwDataFilePath), lcmDirectories, progress, allowMigration);
                CostTally.RecordProjectLoad(System.Diagnostics.Stopwatch.GetTimestamp() - loadStarted);
                OpenedProjects.Add(cache, new OpenedProject(MachineScope.FullPath(fwDataFilePath), mode, lease));
                OpenProjects.Loaded(cache);
                return cache;
            }, LinkedFiles.Pause, attempts);
        }
        catch (LcmDataMigrationForbiddenException) when (!allowMigration)
        {
            throw new ProjectModelOlderException(fwDataFilePath);
        }
        catch (KeyNotFoundException failure) when (ProjectWritingSystemsUnavailableException.FromLoadFailure(
            failure, fwDataFilePath, SharedWritingSystemRepositoryPath()) is { } explained)
        {
            throw explained;
        }
    }

    private const int HeldOpenAttempts = 8;
    private const int HeldOpenDelayMilliseconds = 100;
    private static readonly int LinkedHeldOpenAttempts =
        (int)(LinkedFiles.WaitBudget.TotalMilliseconds / HeldOpenDelayMilliseconds);

    /// <summary>
    /// Runs <paramref name="open"/>, and when it fails because another holder has the project file, tries again a
    /// bounded number of times (about 0.7 s in all) before refusing as held.
    /// </summary>
    /// <remarks>
    /// LibLCM reports a sharing violation as an <see cref="LcmInitializationException"/> carrying only the operating
    /// system's text, and the holder may let go before a probe afterwards looks, so the failure's own message counts
    /// as held. A transient hold then retries, and a lasting one is the retryable in-use refusal, never an
    /// unreadable project.
    /// </remarks>
    internal static T RetryWhileHeld<T>(string fwDataFilePath, Func<T> open, Action<int> sleepMilliseconds,
        int attempts = HeldOpenAttempts)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return open();
            }
            catch (Exception failure) when (failure is LcmInitializationException and not LcmFileLockedException ||
                ProjectFileHeldException.IsSharingViolation(failure))
            {
                // Probe here, not in the filter: a filter runs before the failed open's own handles are released.
                var held = ProjectFileHeldException.IsSharingViolation(failure) ||
                    ProjectFileHeldException.MentionsSharingViolation(failure) ||
                    ProjectFileHeldException.IsHeld(fwDataFilePath);
                if (!held) throw;
                // Only Motif gives a project file a second name, so whoever holds a linked one is Motif.
                if (attempt >= attempts)
                    throw LinkedFiles.IsLinked(fwDataFilePath)
                        ? new ProjectStartupBusyException(fwDataFilePath, holderKind: null)
                        : new ProjectFileHeldException(fwDataFilePath);
                sleepMilliseconds(HeldOpenDelayMilliseconds);
            }
        }
    }

    // Test seam: names the full path of a project whose every open fails as a file another process holds does.
    private static bool HoldsProjectFileForTest(string fwDataFilePath)
    {
        var held = TestPoints.HoldProjectFileFor.Value;
        var comparison = HostPaths.Comparison;
        return held is { Length: > 0 } && string.Equals(
            MachineScope.FullPath(held), MachineScope.FullPath(fwDataFilePath), comparison);
    }

    // Test seam: names a .fwdata file name whose every open, copies included, fails as LibLCM's missing tag does.
    private static bool FailsWritingSystemLoadForTest(string fwDataFilePath) =>
        TestPoints.FailWritingSystemFor.Value is { Length: > 0 } name &&
        string.Equals(Path.GetFileName(fwDataFilePath), name, StringComparison.Ordinal);

    // The folder the installed shared repository reads, for a message that must name it.
    private static string? SharedWritingSystemRepositoryPath() =>
        (SingletonsContainer.Item(typeof(CoreGlobalWritingSystemRepository).FullName!) as
            CoreGlobalWritingSystemRepository)?.PathToWritingSystems;

    /// <summary>
    /// Creates a new, blank <c>.fwdata</c> project through LibLCM and returns it open; the caller saves and disposes it.
    /// </summary>
    /// <remarks>
    /// The project gets one vernacular and one analysis writing system, written to its own <c>WritingSystemStore</c>
    /// and to the process's global writing-system repository as any persisted open does. It holds no phonology,
    /// lexicon or texts. The project folder (<c>{projectsFolder}/{name}/</c>) must not exist yet.
    /// </remarks>
    internal virtual LcmCache CreateBlankProject(string fwDataFilePath, string vernacularTag, string analysisTag,
        ProjectApplyLease lease, string? templatesFolder = null)
    {
        ArgumentNullException.ThrowIfNull(lease);
        RequireLease(lease, fwDataFilePath);
        Init();
        var fullPath = MachineScope.FullPath(fwDataFilePath);
        var projectFolder = Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException($"Could not determine project folder from '{fwDataFilePath}'.", nameof(fwDataFilePath));
        var projectsPath = Path.GetDirectoryName(projectFolder)
            ?? throw new ArgumentException($"Could not determine projects folder from '{fwDataFilePath}'.", nameof(fwDataFilePath));
        templatesFolder ??= MachineScope.Scratch("SIL.Motif.Templates");
        Directory.CreateDirectory(templatesFolder);
        Directory.CreateDirectory(projectFolder);

        var progress = new LcmThreadedProgress();
        var cache = Serialized(() => LcmCache.CreateCacheWithNewBlankLangProj(
            new FileProjectId(fullPath), BootstrapTag, BootstrapTag, BootstrapTag,
            new HeadlessLcmUi(progress.SynchronizeInvoke),
            new LcmDirectories(projectsPath, templatesFolder), new LcmSettings()));
        try
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var manager = cache.ServiceLocator.WritingSystemManager;
                var writingSystems = cache.ServiceLocator.WritingSystems;
                manager.GetOrSet(vernacularTag, out var vernacular);
                manager.GetOrSet(analysisTag, out var analysis);
                Replace(writingSystems.VernacularWritingSystems, writingSystems.CurrentVernacularWritingSystems, vernacular);
                Replace(writingSystems.AnalysisWritingSystems, writingSystems.CurrentAnalysisWritingSystems, analysis);
                cache.LangProject.HomographWs = vernacular.Id;
            });
            OpenedProjects.Add(cache, new OpenedProject(fullPath, OpenMode.Write, lease));
            OpenProjects.Loaded(cache);
            return cache;
        }
        catch
        {
            cache.Dispose();
            throw;
        }

        static void Replace(ICollection<CoreWritingSystemDefinition> all, IList<CoreWritingSystemDefinition> current,
            CoreWritingSystemDefinition only)
        {
            current.Clear();
            all.Clear();
            all.Add(only);
            current.Add(only);
        }
    }

    /// <summary>
    /// Creates a project as FieldWorks' New Project does, removes the template's grammar, applies
    /// <paramref name="configure"/> and saves it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Phonemes, natural classes and parts of speech are removed, so only what a person writes is in the grammar; the
    /// boundary markers stay. The project's <c>.fwdata</c> must not exist yet.
    /// </para>
    /// <para>
    /// The project is built and saved in <see cref="CreationStagingFolder"/> inside its folder, and its <c>.fwdata</c>
    /// moves into place last: a creation stopped earlier leaves no project.
    /// </para>
    /// </remarks>
    internal virtual void CreateProject(string fwDataFilePath, string vernacularTag, string analysisTag,
        ProjectApplyLease lease, Action<LcmCache> configure)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(configure);
        RequireLease(lease, fwDataFilePath);
        Init();
        var fullPath = MachineScope.FullPath(fwDataFilePath);
        var projectFolder = Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException($"Could not determine project folder from '{fwDataFilePath}'.", nameof(fwDataFilePath));
        var staging = Path.Combine(projectFolder, CreationStagingFolder);
        var staged = CreateFromTemplate(staging, vernacularTag, analysisTag);

        using (var stagedLease = ProjectApplyLease.TryAcquire(staged)
            ?? throw new IOException($"The new project at '{staged}' is already held."))
        using (var cache = LoadCacheForWrite(staged, stagedLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var phonology = cache.LangProject.PhonologicalDataOA;
                foreach (var set in phonology.PhonemeSetsOS) set.PhonemesOC.Clear();
                phonology.NaturalClassesOS.Clear();
                cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Clear();
                configure(cache);
            });
            Save(cache);
        }

        var created = Path.GetDirectoryName(staged)!;
        foreach (var directory in Directory.GetDirectories(created))
            Directory.Move(directory, Path.Combine(projectFolder, Path.GetFileName(directory)));
        foreach (var file in Directory.GetFiles(created))
        {
            var name = Path.GetFileName(file);
            if (!name.StartsWith(PlainName + ".", StringComparison.Ordinal))
                File.Move(file, Path.Combine(projectFolder, name));
        }
        PublishProject(staged, fullPath);
        try { Directory.Delete(staging, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The folder inside a project folder that holds a creation until it is finished.</summary>
    internal const string CreationStagingFolder = ".motif-creating";

    private const string PlainName = "project";

    // LibLCM rewrites brackets and non-ASCII letters in a project name, so it creates one under a plain name.
    private string CreateFromTemplate(string staging, string vernacularTag, string analysisTag)
    {
        var templates = MachineScope.UniqueScratch("motif-new-project-");
        Directory.CreateDirectory(templates);
        try
        {
            PrepareTemplates(templates);
            Directory.CreateDirectory(staging);
            var progress = new LcmThreadedProgress();
            var requested = new WritingSystemManager();
            Serialized(() => LcmCache.CreateNewLangProj(null, PlainName, new LcmDirectories(staging, templates),
                progress.SynchronizeInvoke, requested.Set(analysisTag), requested.Set(vernacularTag)));
            return Path.Combine(staging, PlainName, PlainName + ".fwdata");
        }
        finally
        {
            try { Directory.Delete(templates, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    internal virtual void PublishProject(string stagedFwDataPath, string fwDataPath) =>
        File.Move(stagedFwDataPath, fwDataPath);

    internal virtual void PrepareTemplates(string folder) => FieldWorksTemplate.PrepareForNewProject(folder);

    internal virtual void AddMissingLists(LcmCache cache) => FieldWorksTemplate.AddMissingLists(cache);

    // LibLCM creates a project only with a writing system it already knows; the requested ones replace it.
    private const string BootstrapTag = "en";

    /// <summary>
    /// Opens an existing <c>.fwdata</c> project the same way <see cref="LoadCache"/> does, except that
    /// disposing the returned cache cannot persist writing-system changes to the process's global repository.
    /// </summary>
    /// <remarks>
    /// For a throwaway scratch (ADR 0017), persisting writing-system changes is wrong: a Dry Run scratch
    /// is a proposal being tried and discarded. See <see cref="DiscardingGlobalWritingSystemRepository"/>
    /// for the mechanism. <see cref="LoadCache"/> remains the method for a real, persisted project open.
    /// </remarks>
    public virtual LcmCache LoadScratchCache(PrivateProjectCopy copy, string? templatesFolder = null)
    {
        ArgumentNullException.ThrowIfNull(copy);
        Init();
        return OpenSerialized(copy.FwDataPath, () =>
        {
            using (SuppressGlobalWritingSystemPersistence())
                return LoadCacheCore(copy.FwDataPath, templatesFolder, OpenMode.Read, null, true);
        });
    }

    /// <summary>
    /// Opens a live project to read, without persisting writing systems and without upgrading an older model, which would
    /// rewrite the file. Use it, not <see cref="LoadScratchCache"/>, on a project Motif does not own a copy of.
    /// </summary>
    /// <exception cref="ProjectModelOlderException">The project was saved by an older model.</exception>
    public virtual LcmCache LoadLiveReadCache(string fwDataFilePath, string? templatesFolder = null)
    {
        Init();
        return OpenSerialized(fwDataFilePath, () =>
        {
            using (SuppressGlobalWritingSystemPersistence())
                return LoadCacheCore(fwDataFilePath, templatesFolder, OpenMode.Read, null, false);
        });
    }

    // A repository's lock is named after its path, so a machine-wide default queued every test process's disposals.
    private static void RedirectDefaultWritingSystemRepository(string repositoryPath)
    {
        // Each closed generic keeps its own default; the parameterless constructor reads the plain one.
        foreach (var type in new[]
                 {
                     typeof(GlobalWritingSystemRepository<WritingSystemDefinition>),
                     typeof(GlobalWritingSystemRepository<CoreWritingSystemDefinition>),
                 })
        {
            var field = type.GetField("_defaultBasePath", BindingFlags.Static | BindingFlags.NonPublic) ??
                throw new InvalidOperationException("SIL.WritingSystems no longer keeps the default repository " +
                    $"path where '{MotifSettings.WritingSystemRepositoryPath}' sets it.");
            field.SetValue(null, repositoryPath);
        }
    }

    // Key SingletonsContainer stores the shared writing-system repository under (BackendProvider.cs).
    private static readonly string GlobalWritingSystemRepositoryKey =
        typeof(CoreGlobalWritingSystemRepository).FullName!;

    // One per process, as its base holds a GlobalMutex; built after Init picks the path that lock is named after.
    private static DiscardingGlobalWritingSystemRepository? _sharedDecoy;

    // Swaps the decoy in for one cache open, so that cache is wired to it for life (see the decoy's remarks).
    private static IDisposable SuppressGlobalWritingSystemPersistence()
    {
        var restore = SingletonsContainer.Item(GlobalWritingSystemRepositoryKey) as CoreGlobalWritingSystemRepository;
        if (restore is not null) SingletonsContainer.Remove(GlobalWritingSystemRepositoryKey);

        SingletonsContainer.Add(GlobalWritingSystemRepositoryKey,
            _sharedDecoy ??= DiscardingGlobalWritingSystemRepository.Create());
        return new RestoreGlobalWritingSystemRepository(restore);
    }

    // Undoes SuppressGlobalWritingSystemPersistence: later cache opens see the real repository again.
    private sealed class RestoreGlobalWritingSystemRepository : IDisposable
    {
        private readonly CoreGlobalWritingSystemRepository? _restore;

        public RestoreGlobalWritingSystemRepository(CoreGlobalWritingSystemRepository? restore)
        {
            _restore = restore;
        }

        public void Dispose()
        {
            SingletonsContainer.Remove(GlobalWritingSystemRepositoryKey);
            if (_restore is not null) SingletonsContainer.Add(GlobalWritingSystemRepositoryKey, _restore);
        }
    }

    /// <summary>
    /// Persists every committed change in <paramref name="cache"/> to its backing <c>.fwdata</c>
    /// file, and <b>does not return until the bytes are actually there</b>. The core does not save
    /// projects itself (the Change Set contract's Application Receipt semantics):
    /// <c>SIL.Motif.Runner.Apply.ProposalApplier.Apply</c> commits its unit of work but never calls
    /// this — it is the host's job, called only after every unit of work has closed (never while a
    /// task is open — ADR 0017 decision 7; ADR 0017 decision 5). The save guarantee is pinned by
    /// `ABackendWriteFailureDoesNotReturnASuccessfulSave`.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The <see cref="IActionHandler.Commit"/> call mirrors
    /// <c>FwDataMiniLcmBridge.Api.FwDataMiniLcmApi.Save()</c>
    /// (languageforge-lexbox/backend/FwLite/FwDataMiniLcmBridge/Api/FwDataMiniLcmApi.cs): for this
    /// backend, <c>Commit()</c> is both "close out the undo/redo bookkeeping since the last commit" and
    /// the save trigger — there is no separate LibLCM "save" verb to call instead.
    /// </para>
    /// <para>
    /// <b>But <c>Commit()</c> alone does not put anything on disk.</b>
    /// <c>XMLBackendProvider.PerformCommit</c> (liblcm
    /// <c>Infrastructure/Impl/XMLBackendProvider.cs:458-467</c>) only enqueues a <c>CommitWork</c> item
    /// on a background <c>ConsumerThread</c> and returns; the write lands whenever that thread gets to
    /// it. <c>IUndoStackManager.Save()</c> is no better — <c>UnitOfWorkService.SaveInternal</c> reaches
    /// the same <c>Commit</c>. Nothing in Motif noticed until the Dry Run started copying the project
    /// file immediately after saving and read a file that was still one operation behind, which
    /// surfaced as "footprint drift" on an apply where nothing had drifted.
    /// </para>
    /// <para>
    /// LibLCM's own answer is the <c>CompleteAllCommits()</c> barrier, which waits for that thread to go
    /// idle, and both places liblcm needs the file to be authoritative pair the two calls:
    /// <c>ProjectLockingService.UnlockCurrentProject</c> (<c>DomainServices/ProjectLockingService.cs:37-41</c>)
    /// and <c>ProjectBackupService</c> (<c>:61</c>). So this is the documented sequence, not an invention.
    /// </para>
    /// <para>
    /// Waiting does not establish success: the XML backend reports write failures through
    /// <see cref="ILcmUI.DisplayMessage"/> and lets its background thread finish normally. The headless
    /// UI retains errors so this method rejects the failed save and subsequent saves of that cache,
    /// pinned by `ABackendWriteFailureDoesNotReturnASuccessfulSave`. The caller must discard the
    /// cache and reload rather than treating unchanged disk bytes as the committed candidate.
    /// </para>
    /// <para>
    /// <b>The one wart:</b> that barrier is not on Motif's side of the fence. It is declared on the
    /// <c>internal</c> <c>IDataStorer</c>, so the only reachable route is the public
    /// <c>ILcmServiceLocator.DataSetup</c> property — which returns the very same backend-provider
    /// instance (liblcm <c>LcmCache.cs:631</c> casts it: <c>var bep = (IDataStorer)m_serviceLocator.DataSetup;</c>)
    /// — and then its <c>public virtual CompleteAllCommits</c> by reflection. It is one call, resolved
    /// once, and it throws rather than degrading if a future liblcm renames it, because silently
    /// falling back to the asynchronous behaviour would restore a bug whose symptom points at the wrong
    /// component entirely. <b>Making a synchronous save publicly reachable is an upstream ask on
    /// liblcm</b> (ADR 0017), and this reflection is what should be
    /// deleted when it lands.
    /// </para>
    /// <para>
    /// <b>The writing systems are saved too.</b> A writing system lives in the project's
    /// <c>WritingSystemStore</c>, outside the <c>.fwdata</c> file and outside the unit of work, so committing
    /// the backend alone left a changed writing system in memory: a file copy, a Trial's exported candidate
    /// and a reload all read the old LDML (ADR 0014). Saving writes only the writing systems that changed.
    /// </para>
    /// </remarks>
    public virtual void Save(LcmCache cache)
    {
        if (cache is null) throw new ArgumentNullException(nameof(cache));

        if (!OpenedProjects.TryGetValue(cache, out var opened))
            throw new InvalidOperationException(
                "Refusing to save a cache this loader did not open. Open a live project with LoadCacheForWrite under its lease.");
        RequireProjectPath(cache, opened.Path);
        RequireWritable(opened);

        var ui = cache.ServiceLocator.GetInstance<ILcmUI>() as HeadlessLcmUi;
        ui?.ThrowReportedErrors();
        cache.ServiceLocator.WritingSystemManager.Save();
        cache.ActionHandlerAccessor.Commit();
        WaitForPendingWritesToReachDisk(cache);
        ui?.ThrowReportedErrors();
    }

    private enum OpenMode { Read, Write, PrivateCopy }

    private sealed record OpenedProject(string Path, OpenMode Mode, ProjectApplyLease? Lease);

    private static void RequireWritable(OpenedProject opened)
    {
        switch (opened.Mode)
        {
            case OpenMode.Write when opened.Lease is { IsHeld: true } lease && string.Equals(lease.FwDataPath, opened.Path, HostPaths.Comparison):
            case OpenMode.PrivateCopy:
                return;
            case OpenMode.Write:
                throw new InvalidOperationException(
                    $"Refusing to save '{opened.Path}': the project lease it was opened under has been released.");
            default:
                throw new InvalidOperationException(
                    $"Refusing to save '{opened.Path}': it was opened without a held project lease. " +
                    "Take the lease first and open with LoadCacheForWrite.");
        }
    }

    /// <summary>
    /// Registers a cache a test or tool built or opened on a project of its own, so it can save without a lease.
    /// </summary>
    /// <remarks>
    /// Internal, but <c>InternalsVisibleTo</c> reaches more assemblies than tests, so the build enforces the rule: the
    /// hygiene check bans a call from anywhere under <c>src/</c>, and product code cannot mint a saveable cache with it.
    /// </remarks>
    internal static LcmCache AdoptPrivateProject(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        // A cache this loader opened under a lease is a live project's; it is never made private.
        if (OpenedProjects.TryGetValue(cache, out var existing) && existing.Mode == OpenMode.Write)
            throw new InvalidOperationException($"Refusing to treat the lease-opened '{existing.Path}' as a private project.");
        OpenedProjects.AddOrUpdate(cache, new OpenedProject(MachineScope.FullPath(cache.ProjectId.Path), OpenMode.PrivateCopy, null));
        return cache;
    }

    /// <summary>
    /// Lets a cache opened on a copy this process just made save. Only <see cref="ScratchCacheFactory"/> calls it, after
    /// copying the project to a destination other than its source, so a live project's cache never carries it.
    /// </summary>
    internal static void MarkPrivateCopy(LcmCache cache, string sourceFwDataPath)
    {
        if (!OpenedProjects.TryGetValue(cache, out var opened))
            throw new InvalidOperationException("Only a cache this loader opened can be a private copy.");
        if (string.Equals(ResolvedPath(opened.Path), ResolvedPath(sourceFwDataPath), HostPaths.Comparison))
            throw new InvalidOperationException($"Refusing to treat '{opened.Path}' as a private copy of itself.");
        OpenedProjects.Remove(cache);
        OpenedProjects.Add(cache, opened with { Mode = OpenMode.PrivateCopy });
    }

    // Resolves links, so a link to the live folder does not pass as a different path.
    private static string ResolvedPath(string path)
    {
        var full = MachineScope.FullPath(path);
        var folder = Path.GetDirectoryName(full)!;
        var resolvedFolder = new DirectoryInfo(folder).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? folder;
        var resolved = Path.Combine(resolvedFolder, Path.GetFileName(full));
        return new FileInfo(resolved).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? resolved;
    }

    private static readonly ConditionalWeakTable<LcmCache, OpenedProject> OpenedProjects = new();

    /// <summary>Whether no unit of work is open and every committed one has been saved.</summary>
    public static bool HasNoPendingChange(LcmCache cache) =>
        cache.ActionHandlerAccessor.CurrentDepth == 0 &&
        !cache.ServiceLocator.GetInstance<IUndoStackManager>().HasUnsavedChanges;

    internal static bool IsOpenedForWrite(LcmCache cache) =>
        OpenedProjects.TryGetValue(cache, out var opened) && opened.Mode == OpenMode.Write;

    /// <summary>Saves only when the cache belongs to the exact project file requested by the caller.</summary>
    public void Save(LcmCache cache, string requestedFwDataPath)
    {
        RequireProjectPath(cache, requestedFwDataPath);
        Save(cache);
    }

    /// <summary>
    /// Refuses a cache whose backing path differs from the request or which can exchange changes through a
    /// shared commit log. Call before changing project data or saving writing systems as well as before saving.
    /// </summary>
    /// <remarks>
    /// Pinned by `SaveRefusesADifferentRequestedPathBeforeCommitting` and
    /// `SaveRefusesANameSharedBackendEvenWhenItsReportedPathMatches`.
    /// </remarks>
    public static void RequireProjectPath(LcmCache cache, string requestedFwDataPath)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestedFwDataPath);
        var requested = MachineScope.FullPath(requestedFwDataPath);
        var actual = cache.ProjectId.Path;
        var comparison = HostPaths.Comparison;
        if (string.IsNullOrWhiteSpace(actual) || !string.Equals(requested, MachineScope.FullPath(actual), comparison))
            throw new InvalidOperationException(
                $"Refusing to write project '{actual}': the request targets '{requested}'.");
        if (OpenedProjects.TryGetValue(cache, out var opened) && !string.Equals(requested, opened.Path, comparison))
            throw new InvalidOperationException(
                $"Refusing to redirect a cache opened from '{opened.Path}' to '{requested}'.");
        if (cache.ServiceLocator.DataSetup.GetType().FullName != "SIL.LCModel.Infrastructure.Impl.XMLBackendProvider")
            throw new InvalidOperationException(
                $"Refusing to write '{requested}' through a shared or unsupported backend. An exclusive XML cache is required.");
    }

    private static MethodInfo? _completeAllCommits;

    /// <summary>Blocks until the commit thread drains; see <see cref="Save"/>'s remarks for why.</summary>
    private static void WaitForPendingWritesToReachDisk(LcmCache cache)
    {
        var backend = cache.ServiceLocator.DataSetup;

        var flush = _completeAllCommits ??= backend.GetType().GetMethod(
            "CompleteAllCommits", BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes);

        if (flush is null)
        {
            throw new InvalidOperationException(
                $"This LibLCM's backend provider ({backend.GetType().FullName}) has no public " +
                "CompleteAllCommits() to wait on, so Save cannot guarantee the .fwdata file is current. " +
                "Refusing rather than returning from a save that has not saved: a Dry Run copies the " +
                "file immediately afterwards, and a stale copy produces a false 'footprint drift' " +
                "report on apply (ADR 0017).");
        }

        flush.Invoke(backend, null);
    }
}
