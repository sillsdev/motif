namespace SIL.Motif.Host;

/// <summary>
/// Counts the project loads and saves and the grammar exports made by work started inside one <see cref="Start"/> scope, for the
/// per-command limits (ADR 0050). Outside a scope nothing is counted.
/// </summary>
internal sealed class CostTally : IDisposable
{
    private static readonly AsyncLocal<CostTally?> Ambient = new();
    private int _projectLoads;
    private int _projectSaves;
    private int _grammarExports;

    internal int ProjectLoads => Volatile.Read(ref _projectLoads);
    internal int ProjectSaves => Volatile.Read(ref _projectSaves);
    internal int GrammarExports => Volatile.Read(ref _grammarExports);

    internal static CostTally Start() => Ambient.Value = new CostTally();

    internal static void CountProjectLoad() { if (Ambient.Value is { } tally) Interlocked.Increment(ref tally._projectLoads); }

    internal static void CountProjectSave() { if (Ambient.Value is { } tally) Interlocked.Increment(ref tally._projectSaves); }

    internal static void CountGrammarExport() { if (Ambient.Value is { } tally) Interlocked.Increment(ref tally._grammarExports); }

    public void Dispose() => Ambient.Value = null;
}
