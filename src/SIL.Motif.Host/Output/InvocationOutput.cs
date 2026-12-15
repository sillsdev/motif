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

    /// <summary>Notices are held for the caller to place in the result.</summary>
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
/// MCP) gets every line in the result instead of on standard error. With no scope open, a notice goes to
/// <see cref="System.Diagnostics.Trace"/>.
/// </summary>
public static class InvocationOutput
{
    private static readonly AsyncLocal<Scope?> Current = new();

    /// <summary>Opens a scope for the current asynchronous call; the innermost open scope receives each notice.</summary>
    public static IInvocationOutputScope Begin(TextWriter? standardError, NoticeMode mode)
    {
        var scope = new Scope(Current.Value, standardError, mode);
        Current.Value = scope;
        return scope;
    }

    /// <summary>Raises a notice to the open scope, or to <see cref="System.Diagnostics.Trace"/> when none is open.</summary>
    public static void Notice(string kind, string text)
    {
        var line = StripKindPrefix(kind, text.TrimEnd('\r', '\n'));
        if (Current.Value is not { } scope)
        {
            System.Diagnostics.Trace.WriteLine($"{kind}: {line}");
            return;
        }
        scope.Raise(new InvocationNotice(kind, line));
    }

    /// <summary>
    /// True the first time <paramref name="key"/> is asked for in the innermost open scope, so a notice is raised once per
    /// call rather than once per process; with no scope open it is always true.
    /// </summary>
    public static bool FirstInScope(string key) => Current.Value is not { } scope || scope.Remember(key);

    // The kind says what a leading "warning: " or "error: " would, so the list carries it once.
    private static string StripKindPrefix(string kind, string line) =>
        kind is NoticeKinds.Warning or NoticeKinds.Error && line.StartsWith(kind + ": ", StringComparison.OrdinalIgnoreCase)
            ? line[(kind.Length + 2)..]
            : line;

    private sealed class Scope(Scope? parent, TextWriter? standardError, NoticeMode mode) : IInvocationOutputScope
    {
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

        public void Raise(InvocationNotice notice)
        {
            if (mode == NoticeMode.Collect)
            {
                lock (_notices) _notices.Add(notice);
                return;
            }
            if (standardError is null)
            {
                System.Diagnostics.Trace.WriteLine($"{notice.Kind}: {notice.Text}");
                return;
            }
            var shown = notice.Kind is NoticeKinds.Warning or NoticeKinds.Error ? notice.Kind + ": " + notice.Text : notice.Text;
            lock (standardError) standardError.WriteLine(shown);
        }

        public void Dispose() => Current.Value = parent;
    }
}
