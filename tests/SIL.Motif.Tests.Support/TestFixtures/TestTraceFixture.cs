using System.Text.RegularExpressions;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>Adapts v3 captures for tree-content tests; the captures do not supply the newer counters.</summary>
public static partial class TestTraceFixture
{
    /// <summary>Replaces the v3 profile identifier with the current schema id and version without adding newer fields.</summary>
    public static string Read(string path) => V3Identifier().Replace(File.ReadAllText(path),
        "\"schema\":\"pangloss.trace-details\",\"schemaVersion\":7");

    [GeneratedRegex("\"schemaVersion\"\\s*:\\s*\"pangloss\\.trace-details\\.v3\"")]
    private static partial Regex V3Identifier();
}
