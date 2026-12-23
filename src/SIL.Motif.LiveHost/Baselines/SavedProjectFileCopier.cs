using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Projection;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace SIL.Motif.LiveHost.Baselines;

/// <summary>The saved files copied out of a held project, and the freshness evidence read while copying.</summary>
public sealed record SavedProjectFilesCopy(
    PrivateProjectCopy Copy,
    IReadOnlyList<string> WritingSystemPaths,
    DateTimeOffset SourceLastWriteUtc)
{
    /// <summary>Full path to the copied <c>.fwdata</c> file.</summary>
    public string FwDataPath => Copy.FwDataPath;
}

/// <summary>The project file changed or was incomplete while it was copied.</summary>
public sealed class SavedProjectChangedException(string message, Exception? inner = null)
    : IOException(message, inner);

/// <summary>
/// Copies a FieldWorks project's saved <c>.fwdata</c> and writing systems into an owned directory
/// without ever asking FieldWorks' own save to wait.
/// </summary>
/// <remarks>
/// On Windows, a handle sharing only <see cref="FileShare.Read"/> blocks another process from
/// renaming the file it holds open; adding <see cref="FileShare.Delete"/> lets that rename proceed
/// while this reader keeps reading the original file's data to completion, which is exactly the
/// temp-then-rename shape FieldWorks' save uses. Neither the project's lock file nor its <c>.bak</c>
/// is ever opened or read; whether FieldWorks holds the project is observed elsewhere, from the lock
/// file's mere presence.
/// </remarks>
public sealed class SavedProjectFileCopier
{
    private const int CopyBufferSize = 32 * 1024;
    private const string WritingSystemStore = "WritingSystemStore";

    /// <summary>
    /// Awaited immediately after the <c>.fwdata</c> source handle opens and before any byte is copied.
    /// Exists so a test can pause the copier there to race a concurrent rename against it.
    /// </summary>
    internal Func<Task>? AfterFwDataHandleOpened { get; set; }

    /// <summary>
    /// The saved files a capture takes from a project, each with its path relative to the project folder.
    /// </summary>
    public static IEnumerable<(string Relative, string Path)> CapturedFiles(string fwDataPath)
    {
        var folder = System.IO.Path.GetDirectoryName(fwDataPath)!;
        yield return (System.IO.Path.GetFileName(fwDataPath), fwDataPath);
        var store = System.IO.Path.Combine(folder, WritingSystemStore);
        if (Directory.Exists(store))
            foreach (var path in Directory.EnumerateFiles(store, "*.ldml", SearchOption.TopDirectoryOnly)
                         .OrderBy(System.IO.Path.GetFileName, StringComparer.Ordinal))
                yield return (WritingSystemStore + "/" + System.IO.Path.GetFileName(path), path);
        foreach (var path in WritingSystemSettingsFiles.Find(folder))
            yield return ("SharedSettings/" + System.IO.Path.GetFileName(path), path);
    }

    /// <summary>
    /// Copies <paramref name="sourceFwDataPath"/> and its project's top-level
    /// <c>WritingSystemStore/*.ldml</c> files into <paramref name="destinationDirectory"/>, which is
    /// created if needed. Validates the copied <c>.fwdata</c> is a complete <c>languageproject</c>
    /// document before returning.
    /// </summary>
    /// <exception cref="SavedProjectChangedException">
    /// The copied <c>.fwdata</c> ends before a closing <c>languageproject</c> element — the source was
    /// read mid-write rather than as a FieldWorks-completed save.
    /// </exception>
    public async Task<SavedProjectFilesCopy> CopyAsync(
        string sourceFwDataPath,
        string destinationDirectory,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sourceFwDataPath))
            throw new ArgumentException("A source .fwdata path is required.", nameof(sourceFwDataPath));
        if (string.IsNullOrWhiteSpace(destinationDirectory))
            throw new ArgumentException("A destination directory is required.", nameof(destinationDirectory));
        cancellationToken.ThrowIfCancellationRequested();

        Directory.CreateDirectory(destinationDirectory);
        var destinationFwDataPath = Path.Combine(destinationDirectory, Path.GetFileName(sourceFwDataPath));
        var sourceLastWriteUtc = await CopyFileAsync(
            sourceFwDataPath, destinationFwDataPath, AfterFwDataHandleOpened, cancellationToken).ConfigureAwait(false);
        ValidateCompleteLanguageProject(destinationFwDataPath);

        if (!CapturedFiles(sourceFwDataPath).Any(file => file.Relative.StartsWith(WritingSystemStore + "/", StringComparison.Ordinal)))
            throw ProjectWritingSystemsUnavailableException.MissingStore(sourceFwDataPath);
        var writingSystemPaths = new List<string>();
        foreach (var (relative, path) in CapturedFiles(sourceFwDataPath).Skip(1))
        {
            var destination = Path.Combine(destinationDirectory, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await CopyFileAsync(path, destination, null, cancellationToken).ConfigureAwait(false);
            if (relative.StartsWith(WritingSystemStore + "/", StringComparison.Ordinal)) writingSystemPaths.Add(destination);
        }

        return new SavedProjectFilesCopy(new PrivateProjectCopy(destinationFwDataPath), writingSystemPaths, sourceLastWriteUtc);
    }

    private static async Task<DateTimeOffset> CopyFileAsync(
        string sourcePath,
        string destinationPath,
        Func<Task>? afterHandleOpened,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var source = OpenSavedFile(sourcePath);
        var sourceLastWriteUtc = WindowsSavedFileMetadata.GetLastWriteTimeUtc(source.SafeFileHandle);
        if (afterHandleOpened is not null) await afterHandleOpened().ConfigureAwait(false);

        await ScratchCopies.CopyFileAsync(source, destinationPath, cancellationToken).ConfigureAwait(false);
        return sourceLastWriteUtc;
    }

    /// <summary>
    /// Opens a saved project file the one way that lets FieldWorks' save-time rename proceed while
    /// this handle is still open: delete sharing, asynchronous, sequential-scan.
    /// </summary>
    internal static FileStream OpenSavedFile(string path) => new(
        path,
        FileMode.Open,
        FileAccess.Read,
        FileShare.Read | FileShare.Delete,
        CopyBufferSize,
        FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static void ValidateCompleteLanguageProject(string copiedFwDataPath)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        string? finalElementName = null;
        try
        {
            using var reader = XmlReader.Create(copiedFwDataPath, settings);
            while (reader.Read())
            {
                if (reader.NodeType is XmlNodeType.Element or XmlNodeType.EndElement)
                    finalElementName = reader.LocalName;
            }
        }
        catch (XmlException ex)
        {
            throw new SavedProjectChangedException(
                $"The copied project file '{copiedFwDataPath}' is incomplete: {ex.Message}", ex);
        }

        if (!string.Equals(finalElementName, "languageproject", StringComparison.Ordinal))
        {
            throw new SavedProjectChangedException(
                $"The copied project file '{copiedFwDataPath}' does not end with a closing languageproject element.");
        }
    }
}
