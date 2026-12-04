using System.Runtime.InteropServices;
using SIL.LCModel;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.DryRun;

namespace SIL.Motif.Host.Baselines;

/// <summary>
/// Opens the <c>.fwdata</c> recorded inside an immutable, already-published Baseline directory for exactly
/// one Dry Run, from a private per-run staging directory, without copying the project file when the
/// filesystem allows a hard link.
/// </summary>
/// <remarks>
/// <para>
/// This is deliberately not <see cref="ScratchCacheFactory.CreateFromFileCopy"/>, which copies the whole
/// project directory. A published Baseline is an immutable copy, so the large <c>.fwdata</c> need not be
/// copied per run: the staging directory hard-links it (same filesystem) and falls back to a byte copy when
/// the link is refused. The scratch is never saved, so nothing writes through the link.
/// </para>
/// <para>
/// The published directory must come back unwritten, and opening it in place cannot promise that: LibLCM
/// writes a writing system a Proposal adds (<c>WritingSystemStore/&lt;tag&gt;.ldml</c>) and refreshes
/// <c>SharedSettings</c> into the project's own folder, and either changes the Baseline's source digest, so
/// the Dry Run's recorded binding stops validating. Every file other than the <c>.fwdata</c> is therefore
/// copied into the staging directory (they are a few kilobytes each) and the whole directory is removed
/// when the scratch is disposed. The caller must never call <c>FwDataProjectLoader.Save</c> on it.
/// </para>
/// </remarks>
public sealed class BaselineScratchFactory
{
    private static readonly string StagingRoot =
        Path.Combine(Path.GetTempPath(), "SIL.Motif.BaselineDryRun");

    private readonly FwDataProjectLoader _loader;

    public BaselineScratchFactory(FwDataProjectLoader? loader = null)
    {
        _loader = loader ?? new FwDataProjectLoader();
    }

    /// <summary>
    /// Opens <paramref name="publishedFwDataPath"/> — the <c>.fwdata</c> file recorded inside a
    /// published Baseline directory — as a single-use Dry Run scratch from a private staging directory.
    /// </summary>
    /// <param name="publishedFwDataPath">
    /// Full path to the <c>.fwdata</c> file inside the published Baseline directory. That directory is
    /// immutable and is never written; the returned scratch works on a private staging copy that
    /// disposal removes, may be mutated freely, and must be disposed without saving.
    /// </param>
    public DryRunScratch OpenSingleUse(string publishedFwDataPath)
    {
        if (string.IsNullOrWhiteSpace(publishedFwDataPath))
            throw new ArgumentException("Required.", nameof(publishedFwDataPath));
        if (!File.Exists(publishedFwDataPath))
        {
            throw new FileNotFoundException(
                "Published Baseline .fwdata file was not found.", publishedFwDataPath);
        }

        var baselineDirectory = Path.GetDirectoryName(Path.GetFullPath(publishedFwDataPath))
            ?? throw new ArgumentException(
                $"Could not determine the published Baseline directory from '{publishedFwDataPath}'.",
                nameof(publishedFwDataPath));

        var staging = Path.Combine(StagingRoot, Guid.NewGuid().ToString("N"));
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

    // Links the .fwdata (copying it if refused) and copies the rest.
    private static string Stage(string baselineDirectory, string publishedFwDataPath, string staging)
    {
        Directory.CreateDirectory(staging);
        var staged = Path.Combine(staging, Path.GetFileName(publishedFwDataPath));
        if (!TryHardLink(publishedFwDataPath, staged)) File.Copy(publishedFwDataPath, staged);
        CopyTree(baselineDirectory, staging, Path.GetFullPath(publishedFwDataPath));
        return staged;
    }

    private static void CopyTree(string source, string destination, string linkedFwData)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
        {
            if (string.Equals(Path.GetFullPath(file), linkedFwData, StringComparison.Ordinal)) continue;
            // Ownership belongs to the Baseline's own reader, never to this private copy.
            if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }
        foreach (var directory in Directory.GetDirectories(source))
            CopyTree(directory, Path.Combine(destination, Path.GetFileName(directory)), linkedFwData);
    }

    private static void DeleteStaging(string staging)
    {
        try { Directory.Delete(staging, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A locked native handle leaves a temp directory; it holds no Baseline data and the OS temp sweep owns it.
        }
    }

    private static bool TryHardLink(string existing, string link)
    {
        try
        {
            return OperatingSystem.IsWindows()
                ? CreateHardLinkW(link, existing, IntPtr.Zero)
                : OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() ? LinkUnix(existing, link) == 0 : false;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [DllImport("libc", EntryPoint = "link", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int LinkUnix(string existing, string link);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string link, string existing, IntPtr securityAttributes);
}
