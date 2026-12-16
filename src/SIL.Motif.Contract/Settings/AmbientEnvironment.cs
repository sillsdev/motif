namespace SIL.Motif.Contract.Settings;

/// <summary>
/// The environment variables Motif settings read. A process reads its own; an in-process caller (the CLI entry
/// point under test, an MCP server given its own environment) pushes a dictionary that stands in for the child
/// process's environment for the calling flow only, so concurrent callers do not share variables.
/// </summary>
public static class AmbientEnvironment
{
    private static readonly AsyncLocal<IReadOnlyDictionary<string, string?>?> Current = new();

    /// <summary>The variable's value in the pushed layers (a pushed null hides it), else the process's.</summary>
    internal static string? Get(string name) => Current.Value is { } pushed && pushed.TryGetValue(name, out var value)
        ? value
        : Environment.GetEnvironmentVariable(name);

    /// <summary>
    /// Layers <paramref name="environment"/> over this flow's current environment until the result is disposed:
    /// its entries win, every other variable stays visible from the layers below and the process.
    /// </summary>
    public static IDisposable Push(IReadOnlyDictionary<string, string?> environment)
    {
        var previous = Current.Value;
        var layered = previous is null
            ? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string?>(previous, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in environment) layered[name] = value;
        Current.Value = layered;
        return new Restore(previous);
    }

    private sealed class Restore(IReadOnlyDictionary<string, string?>? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}
