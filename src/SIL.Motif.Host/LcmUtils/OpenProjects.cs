using SIL.LCModel;

namespace SIL.Motif.Host.LcmUtils;

/// <summary>
/// The projects loaded in one async flow, so a test can see that none stays loaded while that flow waits for the parser.
/// A wait for the parser has no known end, and a loaded project holds hundreds of megabytes through it.
/// </summary>
internal sealed class OpenProjects
{
    internal static readonly AsyncLocal<OpenProjects?> WatchedForTests = new();

    private readonly List<WeakReference<LcmCache>> _loaded = [];

    // `check` still parses with its proposed project loaded.
    private const string HeldThroughItsWaits = "check";

    private readonly List<string> _waits = [];
    private readonly List<string> _held = [];

    /// <summary>The purpose of every wait for a parser slot in the watched flow.</summary>
    internal IReadOnlyList<string> Waits { get { lock (_loaded) return [.. _waits]; } }

    /// <summary>The waits that began with a project still loaded, each with how many.</summary>
    internal IReadOnlyList<string> Held { get { lock (_loaded) return [.. _held]; } }

    /// <summary>Called by the one function that waits for a parser slot, before it waits.</summary>
    internal void AtParserWait(string purpose)
    {
        var open = Open;
        lock (_loaded)
        {
            _waits.Add(purpose);
            if (open > 0 && purpose != HeldThroughItsWaits) _held.Add($"{purpose}: {open}");
        }
    }

    internal static void Loaded(LcmCache cache)
    {
        if (WatchedForTests.Value is not { } watched) return;
        lock (watched._loaded) watched._loaded.Add(new WeakReference<LcmCache>(cache));
    }

    /// <summary>The loaded projects nothing has disposed.</summary>
    internal int Open
    {
        get { lock (_loaded) return _loaded.Count(one => one.TryGetTarget(out var cache) && !cache.IsDisposed); }
    }
}
