using SIL.Motif.Host;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>What one command did: its project loads, grammar exports, kept bytes and parser processes started.</summary>
public sealed record CommandCost(int ProjectLoads, int GrammarExports, long KeptBytes, int ParserProcesses = 0)
{
    /// <summary>
    /// Runs <paramref name="command"/> and measures it. Only files under <paramref name="roots"/> are counted, asked
    /// for again afterwards so that a folder the command names, such as a Trial's copy, counts too.
    /// </summary>
    public static async Task<(T Result, CommandCost Cost)> OfAsync<T>(Func<Task<T>> command, Func<IEnumerable<string>> roots)
    {
        var before = TrySnapshot(roots);
        using var tally = CostTally.Start();
        var result = await command();
        var after = TrySnapshot(roots);
        // -1 leaves the line unreadable to the report, which then names the figure as not measured.
        var kept = before is null || after is null ? -1
            : after.Where(file => !before.TryGetValue(file.Key, out var was) || was != file.Value).Sum(file => file.Value.Length);
        return (result, new CommandCost(tally.ProjectLoads, tally.GrammarExports, kept, tally.ParserProcesses));
    }

    /// <summary>
    /// The line <c>tools/Report-Costs.ps1</c> reads from the test results and holds against the limits of
    /// <paramref name="command"/>. No test fails on a cost.
    /// </summary>
    public string Line(string command) =>
        $"cost: {command} projectLoads={ProjectLoads} grammarExports={GrammarExports} keptBytes={KeptBytes} parserProcesses={ParserProcesses}";

    // A measurement that cannot be taken must not fail the test that carries it.
    private static Dictionary<string, (long Length, DateTime Written)>? TrySnapshot(Func<IEnumerable<string>> roots)
    {
        try { return Snapshot(roots()); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static Dictionary<string, (long Length, DateTime Written)> Snapshot(IEnumerable<string> roots) => roots.Distinct()
        .Where(Directory.Exists)
        .SelectMany(root => new DirectoryInfo(root).EnumerateFiles("*", SearchOption.AllDirectories))
        // A file that vanished since it was listed is not kept.
        .Where(file => file.Exists)
        .GroupBy(file => file.FullName)
        .ToDictionary(group => group.Key, group => (group.First().Length, group.First().LastWriteTimeUtc));
}
