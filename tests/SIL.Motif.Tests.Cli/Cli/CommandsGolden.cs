using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// Per-command-family golden for released CLI commands and their usage lines:
/// <c>Golden/commands/&lt;family&gt;.txt</c>. Editing commands in different families no longer
/// touches the same file. Set <c>MOTIF_UPDATE_GOLDEN=1</c> to rewrite the folder.
/// </summary>
internal static class CommandsGolden
{
    public static string DirectoryPath(string repositoryRoot) =>
        Path.Combine(repositoryRoot, "tests", "SIL.Motif.Tests.Cli", "Golden", "commands");

    /// <summary>Logical top-level command family for a released CLI command name.</summary>
    public static string FamilyFor(string commandName)
    {
        var space = commandName.IndexOf(' ');
        var head = space < 0 ? commandName : commandName[..space];

        if (head.StartsWith("compose-add-", StringComparison.Ordinal)) return "compose-add";
        if (head.StartsWith("compose-author-", StringComparison.Ordinal)) return "compose-author";
        if (head.StartsWith("compose-delete-", StringComparison.Ordinal)) return "compose-delete";
        if (head.StartsWith("compose-edit-", StringComparison.Ordinal)) return "compose-edit";
        if (head.StartsWith("compose-set-", StringComparison.Ordinal)) return "compose-set";
        if (head == "compose" || head.StartsWith("compose-", StringComparison.Ordinal)) return "compose";

        return head switch
        {
            "add-set-gloss" or "order-allomorphs" or "remove-operations" or "remove-pending-change"
                or "retire-allomorph" or "retire-redundant-zero-affix" => "compose",
            "grammar" or "warnings" or "overview" or "progress" or "coverage" or "report"
                or "forms" or "find-composer" or "hand-analysis" or "phonology-examples" => "grammar",
            "guide" => "guide",
            "issue" => "issue",
            "jobs" or "worker" or "activity" => "jobs",
            "parsimony" => "parsimony",
            "project" or "open" or "config" or "setup" or "selection" or "writing-systems" or "texts" => "project",
            "proposal" or "proposals" or "new" or "label" or "show" or "finalize" or "discard-draft"
                or "defer" or "undefer" or "reject" or "withdraw" or "supersede" or "delete"
                or "apply" or "dry-run" => "proposal",
            "query" or "disposition" or "wordform" or "word-decision" => "query",
            "source" or "current" or "import" or "record" or "evidence" or "list" or "request" => "source",
            "store" or "id" => "store",
            "trial" or "assess" or "baseline" or "check" or "explain" => "trial",
            _ => head,
        };
    }

    /// <summary>Groups command golden lines by family filename (<c>&lt;family&gt;.txt</c>), sorted ordinally.</summary>
    public static SortedDictionary<string, string[]> Partition(IEnumerable<string> lines)
    {
        var grouped = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var colon = line.IndexOf(": ", StringComparison.Ordinal);
            var commandName = colon < 0 ? line : line[..colon];
            var fileName = FamilyFor(commandName) + ".txt";
            if (!grouped.TryGetValue(fileName, out var bucket))
            {
                bucket = [];
                grouped[fileName] = bucket;
            }
            bucket.Add(line);
        }

        var result = new SortedDictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (fileName, bucket) in grouped)
            result[fileName] = [.. bucket.Order(StringComparer.Ordinal)];
        return result;
    }

    /// <summary>Rewrites the family files when <c>MOTIF_UPDATE_GOLDEN=1</c>, removing any stale files.</summary>
    public static SortedDictionary<string, string[]> Sync(string directory, SortedDictionary<string, string[]> actual)
    {
        if (Environment.GetEnvironmentVariable("MOTIF_UPDATE_GOLDEN") == "1")
        {
            Directory.CreateDirectory(directory);
            foreach (var existing in Directory.GetFiles(directory, "*.txt"))
            {
                if (!actual.ContainsKey(Path.GetFileName(existing)))
                    File.Delete(existing);
            }
            foreach (var (fileName, lines) in actual)
                File.WriteAllText(Path.Combine(directory, fileName), string.Join("\n", lines) + "\n");
        }

        var expected = new SortedDictionary<string, string[]>(StringComparer.Ordinal);
        if (!Directory.Exists(directory)) return expected;
        foreach (var file in Directory.GetFiles(directory, "*.txt").Order(StringComparer.Ordinal))
        {
            var text = File.ReadAllText(file).Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n');
            expected[Path.GetFileName(file)] = text.Length == 0 ? [] : text.Split('\n');
        }
        return expected;
    }
}
