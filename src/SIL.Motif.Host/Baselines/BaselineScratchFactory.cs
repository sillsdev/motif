using SIL.Motif.Host.Platform;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Execution;

namespace SIL.Motif.Host.Baselines;

/// <summary>
/// Opens the <c>.fwdata</c> recorded inside an immutable, already-published Baseline directory for exactly
/// one Dry Run, from a private per-run staging directory on the Baseline's own filesystem.
/// </summary>
/// <remarks>
/// <para>
/// This is deliberately not <see cref="ScratchCacheFactory.CreateFromFileCopy"/>, which copies the whole
/// project directory. A published Baseline is an immutable copy, so the large <c>.fwdata</c> is never copied
/// per run: the staging directory hard-links it. When the link is refused the open fails with
/// <see cref="RefusalCodes.JobBaselineStagingUnavailable"/> and a fix hint; it never falls back to a byte
/// copy. The scratch is never saved, and LibLCM saves by writing a temporary file and renaming it over the
/// project, so nothing writes through the link.
/// </para>
/// <para>
/// The published directory must come back unwritten, and opening it in place cannot promise that: LibLCM
/// writes a writing system a Proposal adds (<c>WritingSystemStore/&lt;tag&gt;.ldml</c>) and refreshes
/// <c>SharedSettings</c> into the project's own folder, and either changes the Baseline's source digest, so
/// the Dry Run's recorded binding stops validating. Those two folders (a few kilobytes each) are copied into
/// the staging directory, which is removed when the scratch is disposed.
/// </para>
/// <para>
/// Staging sits beside the Baseline root, in <c>&lt;root&gt;.dryrun-staging</c>, so it shares the Baseline's
/// volume by construction and falls outside the <c>baselines</c> folder whose size is budgeted. Each
/// run's folder is named <c>&lt;pid&gt;-&lt;guid&gt;</c>; the next open removes the folders of dead processes.
/// On Windows a hard link shares one file's sharing state, so a concurrent reader of the published
/// <c>.fwdata</c> can collide with the scratch's open; that is unverified there (Windows is not a required check).
/// </para>
/// </remarks>
public sealed class BaselineScratchFactory
{
    private readonly FwDataProjectLoader _loader;
    private readonly Func<string, string, int> _hardLink;

    public BaselineScratchFactory(FwDataProjectLoader? loader = null)
        : this(loader, HardLinkFile)
    {
    }

    /// <summary>Creates a factory whose link step is <paramref name="hardLink"/>, returning 0 or the OS error code.</summary>
    internal BaselineScratchFactory(FwDataProjectLoader? loader, Func<string, string, int> hardLink)
    {
        _loader = loader ?? new FwDataProjectLoader();
        _hardLink = hardLink;
    }

    /// <summary>Name suffix of the staging folder that sits beside a Baseline root.</summary>
    public const string StagingSuffix = ".dryrun-staging";

    /// <summary>Delete failures the factory recorded in this process, as structured entries.</summary>
    public static IReadOnlyList<string> StagingFailures
    {
        get { lock (FailureGate) return [.. Failures]; }
    }

    private static readonly object FailureGate = new();
    private static readonly List<string> Failures = [];

    /// <summary>
    /// Opens <paramref name="publishedFwDataPath"/> — the <c>.fwdata</c> file recorded inside a
    /// published Baseline directory — as a single-use Dry Run scratch from a private staging directory.
    /// </summary>
    /// <param name="publishedFwDataPath">
    /// Full path to the <c>.fwdata</c> file inside the published Baseline directory. That directory is
    /// immutable and is never written; the returned scratch works on a private staging copy that
    /// disposal removes, may be mutated freely, and must be disposed without saving.
    /// </param>
    /// <exception cref="BaselineStagingException">The staging directory could not hard-link the project.</exception>
    public DryRunScratch OpenSingleUse(string publishedFwDataPath)
    {
        if (string.IsNullOrWhiteSpace(publishedFwDataPath))
            throw new ArgumentException("Required.", nameof(publishedFwDataPath));
        // Held until the hard-linked staging copy exists, so a capture cannot release the Baseline mid-stage.
        using var baselineLease = PanGloss.StatsCacheLock.AcquireForBaseline(publishedFwDataPath);
        if (!File.Exists(publishedFwDataPath))
        {
            if (baselineLease is not null) throw new BaselineFolderMissingException(publishedFwDataPath);
            throw new FileNotFoundException(
                "Published Baseline .fwdata file was not found.", publishedFwDataPath);
        }

        var baselineDirectory = Path.GetDirectoryName(Path.GetFullPath(publishedFwDataPath))
            ?? throw new ArgumentException(
                $"Could not determine the published Baseline directory from '{publishedFwDataPath}'.",
                nameof(publishedFwDataPath));
        var baselineRoot = Path.GetDirectoryName(baselineDirectory)
            ?? throw new ArgumentException(
                $"The published Baseline directory '{baselineDirectory}' has no root to stage beside.",
                nameof(publishedFwDataPath));
        var stagingRoot = baselineRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
            StagingSuffix;

        SweepAbandoned(stagingRoot);
        var staging = Path.Combine(stagingRoot, Environment.ProcessId + "-" + Guid.NewGuid().ToString("N"));
        LcmCache? cache = null;
        try
        {
            var stagedFwDataPath = Stage(baselineDirectory, publishedFwDataPath, staging);
            cache = _loader.LoadScratchCache(stagedFwDataPath);
            return DryRunScratch.Adopt(cache, $"published Baseline directory {baselineDirectory}",
                () => DeleteStaging(staging));
        }
        catch
        {
            cache?.Dispose();
            DeleteStaging(staging);
            throw;
        }
    }

    // Links the .fwdata (refusing if it cannot) and copies only the two folders LibLCM writes.
    private string Stage(string baselineDirectory, string publishedFwDataPath, string staging)
    {
        Directory.CreateDirectory(staging);
        var staged = Path.Combine(staging, Path.GetFileName(publishedFwDataPath));
        var error = _hardLink(publishedFwDataPath, staged);
        if (error != 0)
        {
            throw new BaselineStagingException(
                "A Dry Run needs to hard-link the Baseline project into a private staging folder on the same volume, " +
                $"and the operating system refused (error {error}). Staging is '{staging}' for the Baseline at " +
                $"'{publishedFwDataPath}'. Keep the Motif data folder on a filesystem that supports hard links " +
                "(not a FAT/exFAT volume or a network share), then run the Dry Run again.",
                new Dictionary<string, string>
                {
                    ["error"] = error.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["baseline"] = publishedFwDataPath,
                    ["staging"] = staging,
                });
        }
        foreach (var folder in new[] { "WritingSystemStore", "SharedSettings" })
        {
            var source = Path.Combine(baselineDirectory, folder);
            if (Directory.Exists(source)) CopyFolder(source, Path.Combine(staging, folder));
        }
        return staged;
    }

    private static void CopyFolder(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        foreach (var directory in Directory.GetDirectories(source))
            CopyFolder(directory, Path.Combine(destination, Path.GetFileName(directory)));
    }

    // Removes run folders whose owning process is gone (killed before disposal).
    private static void SweepAbandoned(string stagingRoot)
    {
        if (!Directory.Exists(stagingRoot)) return;
        foreach (var folder in Directory.GetDirectories(stagingRoot))
        {
            var name = Path.GetFileName(folder);
            var dash = name.IndexOf('-');
            if (dash <= 0 || !int.TryParse(name[..dash], out var owner) || owner == Environment.ProcessId ||
                IsAlive(owner))
                continue;
            DeleteStaging(folder);
        }
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static void DeleteStaging(string staging)
    {
        try
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            RemoveRootWhenEmpty(Path.GetDirectoryName(staging));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            var entry = JsonSerializer.Serialize(new
            {
                kind = "baseline-staging-delete-failed", path = staging, error = exception.Message,
                atUtc = DateTimeOffset.UtcNow,
            });
            lock (FailureGate) Failures.Add(entry);
            try
            {
                var root = Path.GetDirectoryName(staging);
                if (root is not null && Directory.Exists(root))
                    File.AppendAllText(Path.Combine(root, "delete-failures.jsonl"), entry + "\n");
            }
            catch (Exception writeFailure) when (writeFailure is IOException or UnauthorizedAccessException)
            {
                // The in-memory list above still carries the entry.
            }
        }
    }

    // A non-empty root is another run's, so a refused delete here is expected and not a failure.
    private static void RemoveRootWhenEmpty(string? root)
    {
        if (root is null || !Directory.Exists(root) || Directory.EnumerateFileSystemEntries(root).Any()) return;
        try { Directory.Delete(root); }
        catch (IOException) { }
    }

    // Returns 0 on success, else the OS error code (errno, or the Win32 error).
    private static int HardLinkFile(string existing, string link)
    {
        try
        {
            if (HostPlatform.IsWindows)
                return CreateHardLinkW(WindowsExtendedPath(link), WindowsExtendedPath(existing), IntPtr.Zero)
                    ? 0 : Marshal.GetLastPInvokeError();
            return LinkUnix(existing, link) == 0 ? 0 : Marshal.GetLastPInvokeError();
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or
                                              BadImageFormatException)
        {
            return -1;
        }
    }

    /// <summary>
    /// The extended-length (<c>\\?\</c>) form of an absolute path. <c>CreateHardLinkW</c> takes its paths literally
    /// and answers a path over 259 characters with error 3 (path not found), where .NET's own file calls lengthen
    /// the path for the caller. A Baseline file sits a 64-digit hash folder deep, so a project in a deep folder passes it.
    /// </summary>
    internal static string WindowsExtendedPath(string path)
    {
        path = Path.GetFullPath(path);
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return path;
        return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }

    [DllImport("libc", EntryPoint = "link", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int LinkUnix(string existing, string link);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string link, string existing, IntPtr securityAttributes);
}

/// <summary>A Dry Run could not stage the Baseline privately because the filesystem refused a hard link.</summary>
public sealed class BaselineStagingException(string message, IReadOnlyDictionary<string, string> facts)
    : ProposalRefusalException(RefusalCodes.JobBaselineStagingUnavailable, FailureReason.Refused, message, facts);
