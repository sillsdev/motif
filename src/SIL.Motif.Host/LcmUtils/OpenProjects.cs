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

    private readonly List<string> _waits = [];
    private readonly List<string> _held = [];

    /// <summary>True makes every parser run in the watched flow wait once, as if the slots were held.</summary>
    internal bool FindsSlotsBusy { get; init; }

    /// <summary>How many projects the watched flow has loaded.</summary>
    internal int Loads { get { lock (_loaded) return _loaded.Count; } }

    /// <summary>The purpose of every such call in the watched flow.</summary>
    internal IReadOnlyList<string> Waits { get { lock (_loaded) return [.. _waits]; } }

    /// <summary>The waits that began with a project still loaded, each with how many.</summary>
    internal IReadOnlyList<string> Held { get { lock (_loaded) return [.. _held]; } }

    /// <summary>Called when a wait for a parser slot begins, and when a run that takes no slot starts its parser.</summary>
    internal void AtParserWait(string purpose)
    {
        var open = Open;
        lock (_loaded)
        {
            _waits.Add(purpose);
            if (open > 0) _held.Add($"{purpose}: {open}");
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
