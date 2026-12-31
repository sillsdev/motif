using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;

namespace SIL.Motif.Cli;

/// <summary>The query a command line names, which its <c>--cursor</c> values are bound to.</summary>
internal static class CliCursorBinding
{
    internal static string KeyOf(string command, IReadOnlyList<string> positionals, IReadOnlyDictionary<string, string> flags,
        IReadOnlyList<string> forwarded, IReadOnlyList<string> tokens, Func<string, string?> documentText,
        Action unreadable)
    {
        // The flags hold one --where, and a forms query reads every one of them.
        var arguments = flags.Where(flag => !flag.Key.EndsWith("-cursor", StringComparison.Ordinal) && flag.Key != "where" &&
            // An import of a folder writes its report; elsewhere --report names what is read.
            !(flag.Key == "report" && flags.ContainsKey("dir"))).ToList();
        for (var i = 0; i + 1 < tokens.Count; i++)
            if (tokens[i] == "--where")
                arguments.Add(new("where", tokens[i + 1]));
        arguments.Add(new("", string.Join('\0', positionals.Concat(forwarded))));
        // A query document can change under the same file name.
        if (flags.TryGetValue("query-json", out var document) && documentText(document) is { } content)
            arguments.Add(new("query-document", content));
        return PageCursorBinding.KeyOf(command, arguments, path => MachineScope.FullPath(path), unreadable);
    }

    internal static Refusal? Refusal(string command, IReadOnlyDictionary<string, string> flags, Func<string> key, Func<bool> unreadable) =>
        flags.Where(flag => flag.Key == "cursor" || flag.Key.EndsWith("-cursor", StringComparison.Ordinal))
            // An input the key could not read fails the command, whose own error then says why.
            .All(flag => PageCursorBinding.Matches(flag.Value, key)) || unreadable()
            ? null
            : new Refusal(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument,
                $"This --cursor came from a motif {command} run with other arguments, so following it would skip rows. " +
                "Run again without --cursor, or repeat the first command exactly and add it.");
}
