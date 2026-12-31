namespace SIL.Motif.Host;

/// <summary>Every place product code lets a test cause a fault or wait; each is set for one async flow and restored by its scope.</summary>
internal static class TestPoints
{
    /// <summary>The store whose connections wait 100 ms for a lock instead of the production timeout, so a test that really holds the lock sees a refusal at once.</summary>
    internal static readonly TestHook<string> ShortBusyTimeout = new();

    /// <summary>How long a reader waits for a store held exclusively, in place of the busy timeout.</summary>
    internal static readonly TestHook<Func<TimeSpan>> ReadLeasePatience = new();

    /// <summary>Stands in for the block-sharing clone of a store backup, so its locking runs on any disk.</summary>
    internal static readonly TestHook<Func<string, string, bool>> StoreClone = new();

    /// <summary>Runs once an MCP assessment has parsed its words and before it pages them, so a test can edit an input.</summary>
    internal static readonly TestHook<Action> AssessParsed = new();

    /// <summary>The project whose parser-refusal clear fails as a locked database does; a real lock cannot be timed to that one step.</summary>
    internal static readonly TestHook<string> ParserRefusalClearBusy = new();

    /// <summary>Runs before each status read of a job wait, so a test can fail one as SQLite would.</summary>
    internal static readonly TestHook<Action> JobWaitRead = new();

    /// <summary>Runs at each read of stored Proposal content, so a test can count who opens it.</summary>
    internal static readonly TestHook<Action> ProposalContentRead = new();

    /// <summary>The store whose metadata read fails as a storage outage does.</summary>
    internal static readonly TestHook<string> StorageUnavailable = new();

    /// <summary>When true, a command starts no background runner, for a test that starts and manages its own.</summary>
    internal static readonly TestHook<bool> SuppressKick = new();

    /// <summary>The runner executable to start in place of the one beside the CLI.</summary>
    internal static readonly TestHook<string> WorkerExecutable = new();

    /// <summary>Milliseconds a terminal wait allows for cleanup in place of eight seconds; zero means the default.</summary>
    internal static readonly TestHook<int> TerminalCleanupMilliseconds = new();

    /// <summary>Milliseconds a run parses before it may give way, in place of five minutes; zero means the default.</summary>
    internal static readonly TestHook<int> LeastTurnMilliseconds = new();

    /// <summary>Milliseconds between a run's status lines, in place of five seconds; zero means the default.</summary>
    internal static readonly TestHook<int> StatusIntervalMilliseconds = new();

    /// <summary>A marker file path that holds the source-index read open until the test creates its .release file.</summary>
    internal static readonly TestHook<string> SourceIndexReadMarker = new();

    /// <summary>A project path whose Apply holds the lease until killed, so a test can verify cleanup.</summary>
    internal static readonly TestHook<string> HoldApplyLeaseFor = new();

    /// <summary>A project path whose Apply before-evidence bind fails.</summary>
    internal static readonly TestHook<string> FailBindFor = new();

    /// <summary>A project path whose live Apply fails to load a writing system.</summary>
    internal static readonly TestHook<string> FailLiveApplyWritingSystemFor = new();

    /// <summary>A project path whose receipt write fails as a locked database does.</summary>
    internal static readonly TestHook<string> BusyReceiptWriteFor = new();

    /// <summary>A project path whose receipt write fails.</summary>
    internal static readonly TestHook<string> FailReceiptWriteFor = new();

    /// <summary>A project path whose cache disposal fails after Apply.</summary>
    internal static readonly TestHook<string> FailCacheDisposeFor = new();

    /// <summary>A project path whose Apply post-receipt housekeeping fails.</summary>
    internal static readonly TestHook<string> FailAfterReceiptFor = new();

    /// <summary>A project file path whose every open fails as a file another process holds does.</summary>
    internal static readonly TestHook<string> HoldProjectFileFor = new();

    /// <summary>A .fwdata file name whose every open fails as a missing writing system does.</summary>
    internal static readonly TestHook<string> FailWritingSystemFor = new();
}
