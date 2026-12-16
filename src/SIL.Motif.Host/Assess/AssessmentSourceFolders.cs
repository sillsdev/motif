using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Output;

namespace SIL.Motif.Host.Assess;

/// <summary>
/// A retained Assessment source is a folder that mirrors a FieldWorks project: the <c>.fwdata</c> beside its
/// <c>WritingSystemStore/*.ldml</c>. The parser reads the default vernacular's exemplar characters from those
/// files, and PanGloss finds them as the <c>.fwdata</c>'s sibling, so one folder is both the parse input and the
/// scratch a later read opens. Its identity is <see cref="BatchInvocationEvidence.DigestSource"/>.
/// </summary>
public static class AssessmentSourceFolders
{
    /// <summary>The file name of the <c>.fwdata</c> inside a retained source folder.</summary>
    public const string FwDataName = "source.fwdata";

    private const string Store = "WritingSystemStore";

    /// <summary>Copies a project's <c>.fwdata</c> and its sibling <c>WritingSystemStore/*.ldml</c> to a new <c>.fwdata</c> path.</summary>
    public static void Copy(string sourceFwData, string destinationFwData)
    {
        File.Copy(sourceFwData, destinationFwData);
        var from = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(sourceFwData))!, Store);
        if (!Directory.Exists(from)) return;
        var files = Directory.EnumerateFiles(from, "*.ldml", SearchOption.TopDirectoryOnly).ToArray();
        if (files.Length == 0) return;
        var to = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(destinationFwData))!, Store);
        Directory.CreateDirectory(to);
        foreach (var file in files) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
    }

    /// <summary>
    /// Publishes the project as <c>&lt;directory&gt;/&lt;identity&gt;/source.fwdata</c> with its <c>WritingSystemStore</c>, or
    /// returns the folder already there after verifying it. Two sources that differ only in an LDML file get different folders.
    /// </summary>
    public static string Publish(string directory, string sourceFwData) => Publish(directory, sourceFwData, out _);

    /// <summary>As <see cref="Publish(string, string)"/>; <paramref name="created"/> says this call made the folder.</summary>
    public static string Publish(string directory, string sourceFwData, out bool created)
    {
        created = false;
        var digest = BatchInvocationEvidence.DigestSource(sourceFwData);
        var folder = Path.Combine(directory, digest["sha256:".Length..]);
        var destination = Path.Combine(folder, FwDataName);
        if (Directory.Exists(folder))
        {
            Verify(destination, digest);
            Touch(folder);
            return destination;
        }

        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, ".tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(temporary);
            var staged = Path.Combine(temporary, FwDataName);
            Copy(sourceFwData, staged);
            Verify(staged, digest);
            try
            {
                Directory.Move(temporary, folder);
                created = true;
            }
            catch (IOException) when (Directory.Exists(folder)) { Verify(destination, digest); }
            return destination;
        }
        finally
        {
            if (Directory.Exists(temporary)) Directory.Delete(temporary, recursive: true);
        }
    }

    private static readonly object TouchGate = new();
    private static readonly HashSet<string> TouchFailed = new(StringComparer.Ordinal);

    /// <summary>
    /// Records a use: the folder's last-write time is its last-use time, which the worker's retention reads to
    /// evict the least recently used copy first. A folder that cannot be touched is logged once and listed for
    /// <see cref="TakeTouchFailures"/>, so the next sweep treats it as recent. <paramref name="setTime"/> is a test seam.
    /// </summary>
    public static bool Touch(string folder, Action<string, DateTime>? setTime = null)
    {
        try
        {
            (setTime ?? Directory.SetLastWriteTimeUtc)(folder, DateTime.UtcNow);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            var full = Path.GetFullPath(folder);
            lock (TouchGate) TouchFailed.Add(full);
            if (InvocationOutput.FirstInScope("touch:" + full))
                InvocationOutput.Notice(NoticeKinds.Warning, "warning: could not record a use of retained source '" + full + "': " + exception.Message);
            return false;
        }
    }

    /// <summary>The folders whose last use could not be recorded since the last call; a retention sweep keeps them as recent.</summary>
    public static IReadOnlyCollection<string> TakeTouchFailures()
    {
        lock (TouchGate)
        {
            var taken = TouchFailed.ToArray();
            TouchFailed.Clear();
            return taken;
        }
    }

    /// <summary>Throws unless the folder holding <paramref name="fwDataPath"/> still has the recorded identity.</summary>
    public static void Verify(string fwDataPath, string digest)
    {
        if (!File.Exists(fwDataPath) || BatchInvocationEvidence.DigestSource(fwDataPath) != digest)
            throw new InvalidDataException("A retained Assessment source does not match its recorded identity.");
    }
}
