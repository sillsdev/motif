namespace SIL.Motif.Host;

/// <summary>
/// The Grammar Guide sections a call cites for every change it stages: the CLI's <c>--guide</c> and an MCP tool's <c>guide</c>
/// argument. A row of a compose call that names its own sections replaces this default for that row.
/// </summary>
public static class GuideCitation
{
    private static readonly AsyncLocal<IReadOnlyList<string>?> Named = new();

    /// <summary>The sections the current call cites, or <see langword="null"/> when it names none.</summary>
    public static IReadOnlyList<string>? Default => Named.Value;

    /// <summary>Makes <paramref name="sections"/> the call's default until the result is disposed.</summary>
    public static IDisposable Enter(IReadOnlyList<string> sections)
    {
        var previous = Named.Value;
        Named.Value = sections;
        return new Restore(previous);
    }

    /// <summary>Reads a comma list of sections, such as <c>GDR-62,GDR-61</c>; blank entries are dropped.</summary>
    public static IReadOnlyList<string> ParseList(string? commaList) =>
        (commaList ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private sealed class Restore(IReadOnlyList<string>? previous) : IDisposable
    {
        public void Dispose() => Named.Value = previous;
    }
}
