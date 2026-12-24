using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SIL.Motif.Host.PanGloss;

/// <summary>Counts words a <c>pangloss batch</c> left unparsed (<c>NOTPARSED</c> / <c>"notParsed":true</c>).</summary>
internal static class BatchNotParsed
{
    internal static int Count(string? tsvPath, string? analysesPath)
    {
        var indices = new HashSet<int>();
        var unindexed = 0;
        if (tsvPath is not null && File.Exists(tsvPath))
            CountTsv(tsvPath, indices, ref unindexed);
        if (analysesPath is not null && File.Exists(analysesPath))
            CountAnalyses(analysesPath, indices, ref unindexed);
        return indices.Count + unindexed;
    }

    internal static bool TryReadNotParsedLine(string line, out int? index)
    {
        index = null;
        if (!line.Contains("\"notParsed\"", StringComparison.Ordinal)) return false;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("notParsed", out var flag) || flag.ValueKind != JsonValueKind.True)
                return false;
            if (root.TryGetProperty("index", out var rawIndex) && rawIndex.TryGetInt32(out var parsedIndex))
                index = parsedIndex;
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static void CountTsv(string path, HashSet<int> indices, ref int unindexed)
    {
        using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        while (reader.ReadLine() is { } raw)
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            var columns = line.Split('\t');
            if (columns.Length < 5) continue;
            if (columns[0] is "index" or "idx" && Array.IndexOf(columns, "word") == 1 &&
                Array.IndexOf(columns, "elapsed_ms") == 2) continue;
            if (!double.TryParse(columns[2], NumberStyles.Float, CultureInfo.InvariantCulture, out _)) continue;
            if (columns[3] != "NOTPARSED") continue;
            if (int.TryParse(columns[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
                indices.Add(index);
            else unindexed++;
        }
    }

    private static void CountAnalyses(string path, HashSet<int> indices, ref int unindexed)
    {
        using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        while (reader.ReadLine() is { } line)
        {
            if (!TryReadNotParsedLine(line, out var index)) continue;
            if (index is { } parsed) indices.Add(parsed);
            else unindexed++;
        }
    }
}
