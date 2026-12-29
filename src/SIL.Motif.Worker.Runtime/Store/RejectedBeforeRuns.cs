using System.Text.Json;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Worker.Store;

/// <summary>
/// The parser runs whose stored rows a fresh parse contradicted, each for one Baseline. No Before side or sample of that
/// Baseline takes their rows again; the runs' records stay readable.
/// </summary>
internal static class RejectedBeforeRuns
{
    /// <summary>The kind of the stored Report that holds one rejected run.</summary>
    internal const string Kind = "rejected-before-run";

    private sealed record Mark(string Run, string Baseline);

    internal static void Reject(MotifDatabase database, IEnumerable<string> runs, BaselineSemanticIdentity baseline)
    {
        var reports = new ReportRepository(database);
        var identity = JsonSerializer.Serialize(baseline);
        var read = Read(database, baseline);
        foreach (var run in runs.Where(run => !read.Contains(run)))
            reports.Save(new ReportRecord($"{Kind}/{Guid.NewGuid():N}", null, null,
                JsonSerializer.Serialize(new Mark(run, identity)), null, Kind));
    }

    internal static IReadOnlySet<string> Read(MotifDatabase database, BaselineSemanticIdentity baseline)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT json_extract(ReportJson, '$.Run') FROM Reports " +
            "WHERE Kind = $kind AND json_extract(ReportJson, '$.Baseline') = $baseline;";
        command.Parameters.AddWithValue("$kind", Kind);
        command.Parameters.AddWithValue("$baseline", JsonSerializer.Serialize(baseline));
        using var reader = command.ExecuteReader();
        var runs = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) runs.Add(reader.GetString(0));
        return runs;
    }
}
