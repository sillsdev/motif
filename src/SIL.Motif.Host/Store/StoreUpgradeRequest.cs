namespace SIL.Motif.Host.Store;

/// <summary>
/// Marks the current request as one that may upgrade a project store. Without it an older store is refused, so only
/// the verbs that say what an upgrade does ever run one.
/// </summary>
public static class StoreUpgradeRequest
{
    private static readonly AsyncLocal<Request?> Current = new();

    internal static Request? Active => Current.Value;

    /// <summary>Allows an upgrade until the result is disposed.</summary>
    /// <param name="deleteSavedResults">Whether the upgrade may delete saved Jobs, Assessments, word results and review reports.</param>
    public static IDisposable Allow(bool deleteSavedResults)
    {
        var earlier = Current.Value;
        Current.Value = new Request(deleteSavedResults);
        return new Restore(earlier);
    }

    internal sealed record Request(bool DeleteSavedResults);

    private sealed class Restore(Request? earlier) : IDisposable
    {
        public void Dispose() => Current.Value = earlier;
    }
}

/// <summary>The saved results a project store holds that an upgrade does not carry.</summary>
/// <param name="Jobs">Background Jobs.</param>
/// <param name="Assessments">Stored Assessments.</param>
/// <param name="WordResults">Stored parse results, one per word and layer.</param>
/// <param name="ReviewReports">Trial review reports.</param>
public sealed record SavedResultCounts(long Jobs, long Assessments, long WordResults, long ReviewReports)
{
    internal static readonly IReadOnlyList<string> Tables = ["Jobs", "Assessments", "WordResults", "ReviewReports"];

    internal bool Any => Jobs + Assessments + WordResults + ReviewReports > 0;

    internal static SavedResultCounts From(IReadOnlyDictionary<string, long> rows) => new(rows.GetValueOrDefault(Tables[0]),
        rows.GetValueOrDefault(Tables[1]), rows.GetValueOrDefault(Tables[2]), rows.GetValueOrDefault(Tables[3]));
}
