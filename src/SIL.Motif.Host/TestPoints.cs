namespace SIL.Motif.Host;

/// <summary>Every place product code lets a test cause a fault or wait; each is set for one async flow and restored by its scope.</summary>
internal static class TestPoints
{
    /// <summary>The store whose connections wait 100 ms for a lock instead of the production timeout, so a test that really holds the lock sees a refusal at once.</summary>
    internal static readonly TestHook<string> ShortBusyTimeout = new();

    /// <summary>The project whose parser-refusal clear fails as a locked database does; a real lock cannot be timed to that one step.</summary>
    internal static readonly TestHook<string> ParserRefusalClearBusy = new();

    /// <summary>The store whose metadata read fails as a storage outage does.</summary>
    internal static readonly TestHook<string> StorageUnavailable = new();

    /// <summary>When true, a command starts no background runner, for a test that starts and manages its own.</summary>
    internal static readonly TestHook<bool> SuppressKick = new();

    /// <summary>The runner executable to start in place of the one beside the CLI.</summary>
    internal static readonly TestHook<string> WorkerExecutable = new();

    /// <summary>Milliseconds a terminal wait allows for cleanup in place of eight seconds; zero means the default.</summary>
    internal static readonly TestHook<int> TerminalCleanupMilliseconds = new();

    /// <summary>A marker file path that holds the source-index read open until the test creates its .release file.</summary>
    internal static readonly TestHook<string> SourceIndexReadMarker = new();
}
