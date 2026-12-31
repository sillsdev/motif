using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Cli;

/// <summary>The query a command line names, which its <c>--cursor</c> values are bound to.</summary>
internal static class CliCursorBinding
{
    internal static string KeyOf(string command, IReadOnlyList<string> positionals, IReadOnlyDictionary<string, string> flags,
        IReadOnlyList<string> forwarded)
    {
        var arguments = flags.Where(flag => !flag.Key.EndsWith("-cursor", StringComparison.Ordinal)).ToList();
        arguments.Add(new("", string.Join('\0', positionals.Concat(forwarded))));
        // A query document can change under the same file name.
        if (flags.TryGetValue("query-json", out var document) && File.Exists(document))
            arguments.Add(new("query-document", File.ReadAllText(document)));
        return PageCursorBinding.KeyOf(command, arguments);
    }

    internal static Refusal? Refusal(string command, IReadOnlyDictionary<string, string> flags, string key) =>
        flags.Where(flag => flag.Key == "cursor" || flag.Key.EndsWith("-cursor", StringComparison.Ordinal))
            .All(flag => PageCursorBinding.Matches(flag.Value, key))
            ? null
            : new Refusal(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument,
                $"This --cursor came from a motif {command} run with other arguments, so following it would skip rows. " +
                "Run again without --cursor, or repeat the first command exactly and add it.");
}
