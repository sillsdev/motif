using SIL.Motif.Host;
using System.Security.Cryptography;
using SIL.Motif.Contract.Baselines;

namespace SIL.Motif.Worker.Jobs;

/// <summary>The exact published Baseline files a Dry Run was queued against.</summary>
/// <param name="SourceFiles">
/// Each bound <c>WritingSystemStore/*.ldml</c>'s digest by relative name, so a failed check names the file that
/// changed (the <c>.fwdata</c> is named when none of these differ). Required: a binding queued without it is refused and
/// its Dry Run must be run again.
/// </param>
public sealed record DryRunSourceBinding(BaselineToken Token, string RootDirectory, string FwDataPath,
    string SourceSha256, IReadOnlyDictionary<string, string> SourceFiles)
{
    /// <summary>Two bindings are equal when every field is, comparing the per-file digests by content.</summary>
    public bool Equals(DryRunSourceBinding? other) =>
        other is not null && Token == other.Token && RootDirectory == other.RootDirectory &&
        FwDataPath == other.FwDataPath && SourceSha256 == other.SourceSha256 &&
        SourceFiles.Count == other.SourceFiles.Count &&
        SourceFiles.All(pair => other.SourceFiles.TryGetValue(pair.Key, out var value) && value == pair.Value);

    // SourceFiles is left out: equal bindings share SourceSha256, which already covers every digest in it.
    public override int GetHashCode() => HashCode.Combine(Token, RootDirectory, FwDataPath, SourceSha256);

    /// <summary>Binds a published Baseline's current bytes, recording each file's digest.</summary>
    public static DryRunSourceBinding Capture(BaselineToken token, string rootDirectory, string fwDataPath) =>
        new(token, rootDirectory, fwDataPath,
            SIL.Motif.Host.PanGloss.BatchInvocationEvidence.DigestSource(fwDataPath),
            SIL.Motif.Host.PanGloss.BatchInvocationEvidence.DigestWritingSystemFiles(fwDataPath));

    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Token);
        if (SourceFiles is null)
            throw new InvalidDataException("This Dry Run job lacks frozen source or Proposal evidence. Rerun its Dry Run.");
        if (string.IsNullOrWhiteSpace(RootDirectory) || string.IsNullOrWhiteSpace(FwDataPath) ||
            !File.Exists(FwDataPath) || !Directory.Exists(RootDirectory))
            throw new FileNotFoundException("The original Baseline source for this Dry Run is unavailable.", FwDataPath);
        var root = MachineScope.FullPath(RootDirectory);
        var project = MachineScope.FullPath(FwDataPath);
        var relative = Path.GetRelativePath(root, project);
        if (Path.IsPathRooted(relative) || relative is "." or ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("The Dry Run project path is outside its recorded Baseline bundle.");
        var actual = SIL.Motif.Host.PanGloss.BatchInvocationEvidence.DigestSource(project);
        if (!StringComparer.Ordinal.Equals(actual, SourceSha256))
            throw new InvalidDataException("The recorded Baseline project bytes changed after the Dry Run was queued: " +
                DescribeChange(project) + " The published Baseline must never be written by a run.");
    }

    private string DescribeChange(string project)
    {
        var now = SIL.Motif.Host.PanGloss.BatchInvocationEvidence.DigestWritingSystemFiles(project);
        var changed = SourceFiles.Keys.Union(now.Keys, StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal)
            .Select(name => (SourceFiles.TryGetValue(name, out var before), now.TryGetValue(name, out var after), name) switch
            {
                (true, false, _) => $"{name} was removed",
                (false, true, _) => $"{name} was added",
                (true, true, _) when SourceFiles[name] != now[name] => $"{name} was modified",
                _ => null,
            }).Where(entry => entry is not null).ToArray();
        return changed.Length == 0
            ? $"{Path.GetFileName(project)} was modified."
            : string.Join("; ", changed) + ".";
    }
}
