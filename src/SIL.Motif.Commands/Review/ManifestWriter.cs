using SIL.Motif.Host;
using System.Text;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Commands.Review;

/// <summary>Writes the retired and added expected-change manifests from a Reading delta, in the lane format.</summary>
internal static class ManifestWriter
{
    private static readonly string[] Levels = ["entryId", "msaId", "allomorphId"];

    /// <summary>
    /// Writes both files, replacing earlier ones, and summarises each. Known non-words that stopped parsing get no row:
    /// that is the intended result and needs no waiver. Every other measured form with a change gets its full delta.
    /// </summary>
    internal static IReadOnlyList<ReadingManifestSummary> Write(string directory, IReadOnlyList<ReadingDeltaForm> forms,
        IReadOnlyDictionary<string, string>? aliases, bool keepCase, string filePrefix = "")
    {
        Directory.CreateDirectory(directory);
        var included = forms.Where(form => !form.Classes.Contains(ReadingDeltaClasses.Rejected))
            .Select(form => keepCase ? form : form with { Word = ManifestWord(form.Word) })
            .GroupBy(form => form.Word, StringComparer.Ordinal).Select(group => group.First()).ToArray();
        return
        [
            One(directory, filePrefix + ReadingManifestFormat.RetiredFile, "retired", included, form => form.Retired, form => form.Added, true, aliases),
            One(directory, filePrefix + ReadingManifestFormat.AddedFile, "added", included, form => form.Added, form => form.Retired, false, aliases),
        ];
    }

    /// <summary>The lines of the remapped file, in word then Reading order, and their sha256.</summary>
    internal static (IReadOnlyList<string> Rows, long Readings, string Digest) RemappedRows(IReadOnlyList<ReadingDeltaForm> forms,
        IReadOnlyDictionary<string, string>? aliases, bool keepCase)
    {
        var rows = forms.Where(form => form.EntryMergedPairs.Count > 0)
            .SelectMany(form => form.EntryMergedPairs.Select(pair => (Word: keepCase ? form.Word : ManifestWord(form.Word), Pair: pair)))
            .Select(item => ReadingManifestFormat.RemappedRow(item.Word, item.Pair.Retired, item.Pair.Added, item.Pair.Count, aliases))
            .Order(StringComparer.Ordinal).ToArray();
        var readings = forms.Sum(form => form.EntryMergedPairs.Sum(pair => pair.Count));
        var digest = "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            new UTF8Encoding(false).GetBytes(string.Concat(rows.Select(row => row + "\n")))));
        return (rows, readings, digest);
    }

    /// <summary>Writes the remapped file beside the manifests and summarises it.</summary>
    internal static ReadingRemappedManifest WriteRemapped(string directory, IReadOnlyList<ReadingDeltaForm> forms,
        IReadOnlyDictionary<string, string>? aliases, bool keepCase)
    {
        Directory.CreateDirectory(directory);
        var (rows, readings, digest) = RemappedRows(forms, aliases, keepCase);
        var path = MachineScope.FullPath(Path.Combine(directory, ReadingManifestFormat.RemappedFile));
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, string.Concat(rows.Select(row => row + "\n")), new UTF8Encoding(false));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return new ReadingRemappedManifest(path, rows.Count, readings, digest);
    }

    /// <summary>The spelling the lane gate keys a word by: lower-cased, then composed.</summary>
    internal static string ManifestWord(string word) => word.ToLowerInvariant().Normalize(NormalizationForm.FormC);

    private static ReadingManifestSummary One(string directory, string file, string kind, IEnumerable<ReadingDeltaForm> forms,
        Func<ReadingDeltaForm, IReadOnlyList<(SIL.Motif.Contract.HandAnalysis.ReadingSignature Signature, long Count)>> pick,
        Func<ReadingDeltaForm, IReadOnlyList<(SIL.Motif.Contract.HandAnalysis.ReadingSignature Signature, long Count)>> pickOther,
        bool isRetired, IReadOnlyDictionary<string, string>? aliases)
    {
        string A(string id) => aliases is not null && aliases.TryGetValue(id, out var label) ? label : id;
        var text = new StringBuilder();
        long rows = 0, readings = 0;
        var groups = Levels.ToDictionary(level => level,
            _ => new Dictionary<string, (long Readings, HashSet<string> Words)>(StringComparer.Ordinal), StringComparer.Ordinal);
        var mechanisms = ReadingMechanisms.All.ToDictionary(name => name, _ => (Rows: 0L, Readings: 0L), StringComparer.Ordinal);
        var mergeGroups = new Dictionary<string, (long Rows, long Readings, HashSet<string> Words)>(StringComparer.Ordinal);
        foreach (var form in forms)
        {
            var ordered = pick(form).OrderBy(item => ReadingManifestFormat.Key(item.Signature, aliases), StringComparer.Ordinal).ToArray();
            var classes = ReadingMechanisms.ClassifyWithChange([.. ordered.Select(item => item.Signature)],
                [.. pickOther(form).Select(item => item.Signature)], isRetired, form.EntryMerges);
            for (var row = 0; row < ordered.Length; row++)
            {
                var (signature, count) = ordered[row];
                text.Append(ReadingManifestFormat.Row(form.Word, signature, count, aliases, classes[row].Mechanism)).Append('\n');
                rows++;
                readings += count;
                var mechanism = classes[row].Mechanism;
                mechanisms[mechanism] = (mechanisms[mechanism].Rows + 1, mechanisms[mechanism].Readings + count);
                if (classes[row].Change is { } change)
                {
                    mergeGroups.TryGetValue(change, out var group);
                    group.Words ??= new HashSet<string>(StringComparer.Ordinal);
                    group.Words.Add(form.Word);
                    mergeGroups[change] = (group.Rows + 1, group.Readings + count, group.Words);
                }
                foreach (var morpheme in signature.Morphemes)
                    foreach (var (level, id) in new[] { (Levels[0], morpheme.EntryId), (Levels[1], morpheme.MsaId), (Levels[2], morpheme.AllomorphId) })
                    {
                        var group = groups[level];
                        var named = A(id!);
                        group.TryGetValue(named, out var found);
                        found.Words ??= new HashSet<string>(StringComparer.Ordinal);
                        found.Words.Add(form.Word);
                        group[named] = (found.Readings + count, found.Words);
                    }
            }
        }
        var path = MachineScope.FullPath(Path.Combine(directory, file));
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, text.ToString(), new UTF8Encoding(false));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        var byObject = groups.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<ReadingDeltaObject>)
            [.. pair.Value.OrderByDescending(item => item.Value.Readings).ThenBy(item => item.Key, StringComparer.Ordinal)
                .Select(item => new ReadingDeltaObject(item.Key, item.Value.Readings, item.Value.Words.Count))],
            StringComparer.Ordinal);
        return new ReadingManifestSummary(kind, path, rows, readings, byObject,
            [.. mechanisms.Select(item => new ReadingMechanismCount(item.Key, item.Value.Rows, item.Value.Readings))],
            [.. mergeGroups.OrderByDescending(item => item.Value.Readings).ThenBy(item => item.Key, StringComparer.Ordinal)
                .Select(item => new EntryMergeGroup(item.Key, item.Value.Rows, item.Value.Readings, item.Value.Words.Count))]);
    }
}
