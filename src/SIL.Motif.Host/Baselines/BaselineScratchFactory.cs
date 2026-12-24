using SIL.Motif.Host;
using SIL.Motif.Host.Platform;
using SIL.Motif.Host.PanGloss;
using System.Runtime.InteropServices;
using SIL.LCModel;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Execution;

namespace SIL.Motif.Host.Baselines;

/// <summary>
/// Stages the <c>.fwdata</c> recorded inside an immutable, already-published Baseline directory in a private
/// per-use directory on the Baseline's own filesystem, for one Dry Run or one read.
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
/// volume by construction and falls outside the <c>baselines</c> folder whose size is budgeted.
/// <see cref="ScratchCopies"/> lends each run's folder there.
/// A link shares one file's sharing state, and LibLCM opens the file it loads for itself alone, so another reader
/// of the published <c>.fwdata</c> is refused while the load runs; <see cref="LinkedFiles"/> waits that out.
/// How Windows treats the two names is unverified (Windows is not a required check).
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

    /// <summary>The staging folder of the Baselines published in <paramref name="baselineRoot"/>.</summary>
    public static string StagingRootFor(string baselineRoot) =>
        Path.TrimEndingDirectorySeparator(baselineRoot) + StagingSuffix;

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
        using var baselineLease = PanGloss.AssessmentRunLock.AcquireForBaseline(publishedFwDataPath);
        if (!File.Exists(publishedFwDataPath))
        {
            if (baselineLease is not null) throw new BaselineFolderMissingException(publishedFwDataPath);
            throw new FileNotFoundException(
                "Published Baseline .fwdata file was not found.", publishedFwDataPath);
        }

        var baselineDirectory = Path.GetDirectoryName(MachineScope.FullPath(publishedFwDataPath))
            ?? throw new ArgumentException(
                $"Could not determine the published Baseline directory from '{publishedFwDataPath}'.",
                nameof(publishedFwDataPath));
        var baselineRoot = Path.GetDirectoryName(baselineDirectory)
            ?? throw new ArgumentException(
                $"The published Baseline directory '{baselineDirectory}' has no root to stage beside.",
                nameof(publishedFwDataPath));
        var stagingRoot = StagingRootFor(baselineRoot);

        ScratchFolder? staging = null;
        LcmCache? cache = null;
        try
        {
            staging = ScratchCopies.LendWithin(stagingRoot, "dry-run");
            var stagedCopy = Stage(baselineDirectory, publishedFwDataPath, staging.Path);
            cache = _loader.LoadScratchCache(stagedCopy);
            return DryRunScratch.Adopt(cache, $"published Baseline directory {baselineDirectory}", staging.Dispose);
        }
        catch
        {
            cache?.Dispose();
            staging?.Dispose();
            throw;
        }
    }

    // Links the .fwdata (refusing if it cannot) and copies only the two folders LibLCM writes.
    internal PrivateProjectCopy Stage(string baselineDirectory, string publishedFwDataPath, string staging)
    {
        var staged = Path.Combine(staging, Path.GetFileName(publishedFwDataPath));
        Link(publishedFwDataPath, staged, _hardLink);
        foreach (var folder in new[] { "WritingSystemStore", "SharedSettings" })
        {
            var source = Path.Combine(baselineDirectory, folder);
            if (Directory.Exists(source)) CopyFolder(source, Path.Combine(staging, folder));
        }
        return new PrivateProjectCopy(staged);
    }

    /// <summary>
    /// Gives a write-once file a second name, so a reader opens it without its bytes being written again. A refused
    /// link is a refusal, with no copy made in its place.
    /// </summary>
    /// <param name="existing">The file to name again.</param>
    /// <param name="link">The new name, on the same volume.</param>
    /// <param name="hardLink">The link step, returning 0 or the OS error code; null for the operating system's.</param>
    /// <exception cref="BaselineStagingException">The filesystem refused the hard link.</exception>
    internal static void Link(string existing, string link, Func<string, string, int>? hardLink = null)
    {
        var error = (hardLink ?? HardLinkFile)(existing, link);
        if (error == 0) return;
        var staging = Path.GetDirectoryName(link)!;
        throw new BaselineStagingException(
            "Motif needs to hard-link the project file into a private staging folder on the same volume, " +
            $"and the operating system refused (error {error}). Staging is '{staging}' for the file at " +
            $"'{existing}'. Keep the Motif data folder, and the Trial scratch " +
            "folder if you set one, on a filesystem that supports hard links (not a FAT/exFAT volume or a network " +
            "share), then run the command again.",
            new Dictionary<string, string>
            {
                ["error"] = error.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["baseline"] = existing,
                ["staging"] = staging,
            });
    }

    private static void CopyFolder(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        foreach (var directory in Directory.GetDirectories(source))
            CopyFolder(directory, Path.Combine(destination, Path.GetFileName(directory)));
    }

    // Returns 0 on success, else the OS error code (errno, or the Win32 error).
    private static int HardLinkFile(string existing, string link)
    {
        try
        {
            if (HostPlatform.IsWindows)
                return NativeWindows.CreateHardLinkW(WindowsExtendedPath(link), WindowsExtendedPath(existing), IntPtr.Zero)
                    ? 0 : Marshal.GetLastPInvokeError();
            return UnixNative.LinkUnix(existing, link) == 0 ? 0 : Marshal.GetLastPInvokeError();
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
        path = MachineScope.FullPath(path);
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return path;
        return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }
}

/// <summary>A project file could not be staged privately because the filesystem refused a hard link.</summary>
public sealed class BaselineStagingException(string message, IReadOnlyDictionary<string, string> facts)
    : ProposalRefusalException(RefusalCodes.JobBaselineStagingUnavailable, FailureReason.Refused, message, facts);
