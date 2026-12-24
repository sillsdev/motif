using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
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
    public static PrivateProjectCopy Copy(string sourceFwData, string destinationFwData)
    {
        LinkedFiles.Copy(sourceFwData, destinationFwData);
        return CopyWritingSystems(sourceFwData, destinationFwData);
    }

    /// <summary>
    /// <see cref="Copy"/> with the <c>.fwdata</c> hard-linked, for a source Motif never rewrites and a destination
    /// nothing saves.
    /// </summary>
    /// <exception cref="Baselines.BaselineStagingException">The filesystem refused the hard link.</exception>
    internal static PrivateProjectCopy Link(string sourceFwData, string destinationFwData,
        Func<string, string, int>? hardLink = null)
    {
        Baselines.BaselineScratchFactory.Link(MachineScope.FullPath(sourceFwData), destinationFwData, hardLink);
        return CopyWritingSystems(sourceFwData, destinationFwData);
    }

    private static PrivateProjectCopy CopyWritingSystems(string sourceFwData, string destinationFwData)
    {
        var from = Path.Combine(Path.GetDirectoryName(MachineScope.FullPath(sourceFwData))!, Store);
        if (Directory.Exists(from))
        {
            var files = Directory.EnumerateFiles(from, "*.ldml", SearchOption.TopDirectoryOnly).ToArray();
            if (files.Length > 0)
            {
                var to = Path.Combine(Path.GetDirectoryName(MachineScope.FullPath(destinationFwData))!, Store);
                Directory.CreateDirectory(to);
                foreach (var file in files) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
            }
        }
        return new PrivateProjectCopy(destinationFwData);
    }

    /// <summary>
    /// Publishes the project as <c>&lt;directory&gt;/&lt;identity&gt;/source.fwdata</c> with its <c>WritingSystemStore</c>, or
    /// returns the folder already there after verifying it. Two sources that differ only in an LDML file get different folders.
    /// A published Baseline's <c>.fwdata</c> is hard-linked into the folder; any other is copied.
    /// </summary>
    /// <exception cref="Baselines.BaselineStagingException">A published Baseline could not be hard-linked.</exception>
    public static string Publish(string directory, string sourceFwData) => Publish(directory, sourceFwData, null);

    /// <summary><see cref="Publish(string, string)"/> with the link step replaced.</summary>
    internal static string Publish(string directory, string sourceFwData, Func<string, string, int>? hardLink)
    {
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
            if (Baselines.ImmutableSources.IsPublishedBaseline(sourceFwData)) Link(sourceFwData, staged, hardLink);
            else Copy(sourceFwData, staged);
            Verify(staged, digest);
            try { Directory.Move(temporary, folder); }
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
            var full = MachineScope.FullPath(folder);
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
