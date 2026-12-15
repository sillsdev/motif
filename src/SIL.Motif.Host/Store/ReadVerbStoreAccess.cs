namespace SIL.Motif.Host.Store;

/// <summary>
/// The one place that decides whether the verb now running may open a project store for writing.
/// </summary>
/// <remarks>
/// A dispatcher (the CLI and the MCP server) begins a scope when the verb's catalog class is Read; every writable
/// open of a project store then fails here, whichever helper the verb used to reach it. The scope flows with the
/// async context, so tasks the verb starts are covered.
/// </remarks>
public static class ReadVerbStoreAccess
{
    private sealed record State(string Verb, bool WritesAllowed, bool RecaptureAllowed);

    private static readonly AsyncLocal<State?> Current = new();

    /// <summary>Marks the running verb as Read-class until the returned scope is disposed.</summary>
    public static IDisposable BeginRead(string verb)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(verb);
        return Swap(new State(verb, false, false));
    }

    /// <summary>Marks the running verb as one that may write its store but must not recapture a missing Baseline.</summary>
    public static IDisposable BeginWithoutRecapture(string verb)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(verb);
        return Swap(new State(verb, true, false));
    }

    /// <summary>False inside a verb that must leave a missing Baseline for the person to recapture.</summary>
    public static bool RecaptureAllowed => Current.Value is not { RecaptureAllowed: false };

    /// <summary>
    /// Lets one named step of a Read verb open the store for writing, such as a wait cancelling its own job.
    /// Does nothing outside a Read verb.
    /// </summary>
    public static IDisposable AllowWrites() =>
        Current.Value is { } state ? Swap(state with { WritesAllowed = true }) : Swap(null, keep: true);

    /// <summary>Throws when a Read verb is running and has not been allowed to write.</summary>
    /// <exception cref="ReadVerbWriteException">The running verb is Read-class.</exception>
    public static void ThrowIfWriteForbidden()
    {
        if (Current.Value is { WritesAllowed: false } state) throw new ReadVerbWriteException(state.Verb);
    }

    private static Scope Swap(State? next, bool keep = false)
    {
        var previous = Current.Value;
        if (!keep) Current.Value = next;
        return new Scope(previous);
    }

    private sealed class Scope(State? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}

/// <summary>A Read-class verb tried to open a project store for writing.</summary>
public sealed class ReadVerbWriteException(string verb) : InvalidOperationException(
    $"The Read verb '{verb}' tried to open the project store for writing. A Read verb must open it read-only; " +
    "this is a Motif bug, not something to retry.")
{
    /// <summary>The verb that tried to write.</summary>
    public string Verb { get; } = verb;
}
