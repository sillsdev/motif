namespace SIL.Motif.Host.Output;

/// <summary>The kinds a human notice comes in; a reader filters <c>notices[]</c> by them.</summary>
public static class NoticeKinds
{
    /// <summary>A line about work still going on, such as a Trial's progress.</summary>
    public const string Progress = "progress";

    /// <summary>A line about waiting for a slot, a runner or another process.</summary>
    public const string Wait = "wait";

    /// <summary>Something went wrong that did not stop the command.</summary>
    public const string Warning = "warning";

    /// <summary>Why a command that ran to the end still reports failure.</summary>
    public const string Error = "error";

    /// <summary>A fact the person should know, with nothing to fix.</summary>
    public const string Info = "info";

    /// <summary>A store upgrade that happened on the way.</summary>
    public const string Upgrade = "upgrade";
}

/// <summary>One human line a command raised, with its kind.</summary>
public sealed record InvocationNotice(string Kind, string Text);

/// <summary>How a scope delivers the notices raised under it.</summary>
public enum NoticeMode
{
    /// <summary>Each notice is written as a line to the scope's standard error as it is raised.</summary>
    Text,

    /// <summary>Notices are held for the caller to place in the result; a wait is also written to standard error, if given.</summary>
    Collect,
}

/// <summary>The notices one invocation raised, until it is disposed.</summary>
public interface IInvocationOutputScope : IDisposable
{
    /// <summary>Every notice raised so far, oldest first.</summary>
    IReadOnlyList<InvocationNotice> Notices { get; }
}

/// <summary>
/// Owns where the human lines of one command go. A surface opens a scope; library code raises
/// <see cref="Notice"/> and never touches the process console, so a surface that wants only a result (<c>--json</c>,
/// MCP) gets every line in the result instead of on standard error. With no scope open, a notice is written to
/// standard error as raised, so it never vanishes.
/// </summary>
public static class InvocationOutput
{
    private static readonly AsyncLocal<Scope?> Current = new();

    /// <summary>Set by a test host so a notice raised with no live scope throws instead of reaching standard error.</summary>
    internal static bool RequireScope { get; set; }

    /// <summary>Opens a scope for the current asynchronous call, optionally owning its standard input; the innermost open scope receives each notice.</summary>
    public static IInvocationOutputScope Begin(TextWriter? standardError, NoticeMode mode, Stream? standardInput = null)
    {
        var scope = new Scope(Current.Value, standardError, mode, standardInput);
        Current.Value = scope;
        return scope;
    }

    /// <summary>The scope open in this async flow, for work that runs later on a flow that never saw it.</summary>
    internal static object? Capture() => Current.Value;

    /// <summary>Makes a <see cref="Capture"/>d scope the open one until the returned handle is disposed.</summary>
    internal static IDisposable Reinstate(object? captured)
    {
        var previous = Current.Value;
        Current.Value = (Scope?)captured;
        return new Restore(previous);
    }

    private sealed class Restore(Scope? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }

    /// <summary>Opens standard input: the innermost open scope's own stream when it brought one, else the process's.</summary>
    internal static Stream OpenStandardInput()
    {
        for (var scope = Current.Value; scope is not null; scope = scope.Parent)
            if (scope.StandardInput is { } input) return input;
        return Console.OpenStandardInput();
    }

    /// <summary>Raises a notice to the open scope, or to standard error when none is open.</summary>
    public static void Notice(string kind, string text)
    {
        var line = text.TrimEnd('\r', '\n');
        var scope = Current.Value;
        // A disposed scope is as off-scope as none: its collected lines are never read.
        if (RequireScope && (scope is null || scope.IsDisposed))
            throw new InvalidOperationException("A notice was raised with no open invocation scope: " + line);
        if (scope is null)
        {
            lock (Console.Error) Console.Error.WriteLine(line);
            return;
        }
        scope.Raise(new InvocationNotice(kind, line));
    }

    /// <summary>
    /// Writes a line that is news only while it happens: to standard error where the scope has one, and never among the
    /// notices a result holds, which a run of hours would fill.
    /// </summary>
    public static void Passing(string line)
    {
        if (Current.Value is { IsDisposed: false } scope) scope.Pass(line);
        else Notice(NoticeKinds.Progress, line);
    }

    /// <summary>
    /// True the first time <paramref name="key"/> is asked for in the innermost open scope, so a notice is raised once per
    /// call rather than once per process; with no scope open it is always true.
    /// </summary>
    public static bool FirstInScope(string key) => Current.Value is not { } scope || scope.Remember(key);

    // A collected entry carries the kind once, so its own prefix goes; text keeps the line as raised.
    private static string StripKindPrefix(string kind, string line) =>
        kind is NoticeKinds.Warning or NoticeKinds.Error && line.StartsWith(kind + ": ", StringComparison.Ordinal)
            ? line[(kind.Length + 2)..]
            : line;

    private sealed class Scope(Scope? parent, TextWriter? standardError, NoticeMode mode, Stream? standardInput) : IInvocationOutputScope
    {
        public Scope? Parent { get; } = parent;

        public Stream? StandardInput { get; } = standardInput;

        private readonly List<InvocationNotice> _notices = [];

        public IReadOnlyList<InvocationNotice> Notices
        {
            get { lock (_notices) return [.. _notices]; }
        }

        private readonly HashSet<string> _remembered = new(StringComparer.Ordinal);

        public bool Remember(string key)
        {
            lock (_remembered) return _remembered.Add(key);
        }

        public void Pass(string line)
        {
            if (standardError is null)
            {
                System.Diagnostics.Trace.WriteLine(line);
                return;
            }
            lock (standardError) standardError.WriteLine(line);
        }

        public void Raise(InvocationNotice notice)
        {
            if (mode == NoticeMode.Collect)
            {
                lock (_notices) _notices.Add(notice with { Text = StripKindPrefix(notice.Kind, notice.Text) });
                // A wait is only news while it lasts, so it is also written as raised where the scope has a standard error.
                if (notice.Kind != NoticeKinds.Wait || standardError is null) return;
            }
            if (standardError is null)
            {
                System.Diagnostics.Trace.WriteLine($"{notice.Kind}: {notice.Text}");
                return;
            }
            lock (standardError) standardError.WriteLine(notice.Text);
        }

        public bool IsDisposed => Volatile.Read(ref _disposed);

        private bool _disposed;

        public void Dispose()
        {
            Volatile.Write(ref _disposed, true);
            Current.Value = Parent;
        }
    }
}
