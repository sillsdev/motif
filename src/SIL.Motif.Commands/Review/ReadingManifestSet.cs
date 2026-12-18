using SIL.Motif.Host;
using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Commands.Review;

/// <summary>One file of a manifest set: where it is, how many rows and Reading copies it holds, and the hash of its bytes.</summary>
/// <param name="Kind">retired or added.</param>
/// <param name="Path">The file.</param>
/// <param name="Rows">Rows in the file.</param>
/// <param name="Readings">Reading copies across the rows.</param>
/// <param name="Sha256">The hash of the file's bytes, as <c>sha256:</c> and lower-case hex.</param>
public sealed record ReadingManifestFile(string Kind, string Path, long Rows, long Readings, string Sha256);

/// <summary>The sense-changes file of a manifest set; with no sense change there is no file, so path and digest are null.</summary>
/// <param name="Path">The file.</param>
/// <param name="Rows">Rows in the file.</param>
/// <param name="Pairs">Reading copies that changed only in sense resolution, across the rows.</param>
/// <param name="Digest">The hash of the file's bytes, as <c>sha256:</c> and lower-case hex.</param>
public sealed record ReadingSenseChangesFile(string? Path, long Rows, long Pairs, string? Digest);

/// <summary>The four manifest files of one Trial, as written.</summary>
/// <param name="Directory">The directory the files are in.</param>
/// <param name="Manifests">The retired and added manifests, in that order.</param>
/// <param name="Remapped">The remapped file.</param>
/// <param name="SenseChanges">The sense-changes file.</param>
public sealed record ReadingManifestSet(string Directory, IReadOnlyList<ReadingManifestFile> Manifests,
    ReadingRemappedManifest Remapped, ReadingSenseChangesFile SenseChanges);

/// <summary>Writes the four manifest files together: under temporary names first, renamed only when all four are complete.</summary>
internal static class ReadingManifestSetWriter
{
    internal static ReadingManifestSet Write(string directory, IReadOnlyList<ReadingDeltaForm> forms, string jobId,
        IReadOnlyDictionary<string, string>? aliases, bool keepCase)
    {
        directory = MachineScope.FullPath(directory);
        Directory.CreateDirectory(directory);
        var prefix = ".tmp-" + Guid.NewGuid().ToString("N") + "-";
        var names = new[] { ReadingManifestFormat.RetiredFile, ReadingManifestFormat.AddedFile, ReadingManifestFormat.RemappedFile, ReadingManifestFormat.SenseChangesFile };
        var backup = ".bak-" + Guid.NewGuid().ToString("N") + "-";
        var moved = new List<string>();
        var backed = new List<string>();
        try
        {
            var summaries = ManifestWriter.Write(directory, forms, aliases, keepCase, prefix);
            var (remappedRows, remappedReadings, remappedDigest) = ManifestWriter.RemappedRows(forms, aliases, keepCase);
            Utf8(Path.Combine(directory, prefix + ReadingManifestFormat.RemappedFile), remappedRows);
            var senseRows = SenseChangeRows(forms, jobId, aliases, keepCase);
            if (senseRows.Rows.Count > 0) Utf8(Path.Combine(directory, prefix + ReadingManifestFormat.SenseChangesFile), senseRows.Rows);
            var staged = names.Where(name => File.Exists(Path.Combine(directory, prefix + name))).ToArray();
            var digests = staged.ToDictionary(name => name, name => Digest(Path.Combine(directory, prefix + name)), StringComparer.Ordinal);
            // Every old file leaves first, so a failed rename can put the whole old set back.
            foreach (var name in names.Where(name => File.Exists(Path.Combine(directory, name))))
            {
                File.Move(Path.Combine(directory, name), Path.Combine(directory, backup + name));
                backed.Add(name);
            }
            foreach (var name in staged)
            {
                File.Move(Path.Combine(directory, prefix + name), Path.Combine(directory, name));
                moved.Add(name);
            }
            string Final(string name) => Path.Combine(directory, name);
            return new ReadingManifestSet(directory,
                [.. summaries.Select(item => new ReadingManifestFile(item.Kind, Final(item.Kind == "retired" ? names[0] : names[1]),
                    item.Rows, item.Readings, digests[item.Kind == "retired" ? names[0] : names[1]]))],
                new ReadingRemappedManifest(Final(names[2]), remappedRows.Count, remappedReadings, remappedDigest),
                senseRows.Rows.Count == 0 ? new ReadingSenseChangesFile(null, 0, 0, null)
                    : new ReadingSenseChangesFile(Final(names[3]), senseRows.Rows.Count, senseRows.Pairs, digests[names[3]]));
        }
        catch
        {
            foreach (var name in moved) File.Delete(Path.Combine(directory, name));
            foreach (var name in backed) File.Move(Path.Combine(directory, backup + name), Path.Combine(directory, name), overwrite: true);
            backed.Clear();
            throw;
        }
        finally
        {
            foreach (var name in names)
            {
                foreach (var leftover in new[] { prefix + name, backup + name })
                    if (File.Exists(Path.Combine(directory, leftover))) File.Delete(Path.Combine(directory, leftover));
            }
        }
    }

    /// <summary>One row per sense change, the first case context of each word, in the word order the manifests use.</summary>
    internal static (IReadOnlyList<string> Rows, long Pairs) SenseChangeRows(IReadOnlyList<ReadingDeltaForm> forms, string jobId,
        IReadOnlyDictionary<string, string>? aliases, bool keepCase)
    {
        var rows = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long pairs = 0;
        foreach (var form in forms.Where(form => form.SenseChanges is { Count: > 0 }))
        {
            var word = keepCase ? form.Word : ManifestWriter.ManifestWord(form.Word);
            if (!seen.Add(word)) continue;
            foreach (var (before, after, count) in form.SenseChanges!)
            {
                rows.Add(ReadingManifestFormat.SenseChangeRow(word, before, after, count, jobId, aliases));
                pairs += count;
            }
        }
        return (rows, pairs);
    }

    private static void Utf8(string path, IEnumerable<string> rows) =>
        File.WriteAllText(path, string.Concat(rows.Select(row => row + "\n")), new UTF8Encoding(false));

    private static string Digest(string path) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
}
