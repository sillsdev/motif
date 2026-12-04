using System.Text.Json;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// The <c>pangloss.error</c> document a failing PanGloss command prints on standard output under <c>--json</c>.
/// Its exit code is one of the table <c>0</c> ran, <c>1</c> ran and failed or refused, <c>2</c> usage error and
/// <c>3</c> missing prerequisite; the document names the failure's code and message, and the command it came from.
/// </summary>
/// <param name="Code">The failure code, such as <c>usage</c>, <c>missing_prerequisite</c> or <c>grammar_load_failed</c>.</param>
/// <param name="Command">The subcommand that failed, or null when the document names none.</param>
/// <param name="Message">PanGloss's one-line message.</param>
/// <param name="Hint">What PanGloss suggests doing next, or null when it offers nothing.</param>
public sealed record PanGlossError(string Code, string? Command, string Message, string? Hint)
{
    /// <summary>The failure code of a command line that PanGloss refused as malformed (exit 2).</summary>
    public const string Usage = "usage";

    /// <summary>The failure code of a command whose earlier-step input is absent (exit 3).</summary>
    public const string MissingPrerequisite = "missing_prerequisite";

    /// <summary>The failure code of a grammar that could not be loaded or compiled.</summary>
    public const string GrammarLoadFailed = "grammar_load_failed";

    /// <summary>The exit status PanGloss uses when an allocation fails (<c>run.out-of-memory</c> on stderr).</summary>
    public const int OutOfMemoryExit = 75;

    /// <summary>What a nonzero PanGloss exit code means in the exit-code table, or null for a code outside it.</summary>
    public static string? DescribeExit(int exitCode) => exitCode switch
    {
        1 => "ran and failed, or refused the request",
        2 => "usage error",
        3 => "a prerequisite is missing",
        OutOfMemoryExit => "out of memory",
        _ => null,
    };

    /// <summary>Reads the first <c>pangloss.error</c> document on any line of <paramref name="text"/>, or null when there is none.</summary>
    public static PanGlossError? TryRead(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var candidate = line.Trim();
            if (!candidate.StartsWith('{') || !candidate.Contains(PanGlossInterfaceVersions.ErrorSchemaId, StringComparison.Ordinal))
                continue;
            try
            {
                using var document = JsonDocument.Parse(candidate);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || Text(root, "schema") != PanGlossInterfaceVersions.ErrorSchemaId ||
                    !root.TryGetProperty("schemaVersion", out var version) || version.ValueKind != JsonValueKind.Number ||
                    !version.TryGetInt32(out var number) || number != PanGlossInterfaceVersions.ErrorSchemaVersion ||
                    Text(root, "code") is not { Length: > 0 } code || Text(root, "message") is not { } message)
                    continue;
                return new PanGlossError(code, Text(root, "command"), message, Text(root, "hint"));
            }
            catch (JsonException)
            {
                // A line that only starts with a brace is not the document; keep looking.
            }
        }
        return null;
    }

    /// <summary>The failure in words: the exit and its meaning, PanGloss's message and its hint.</summary>
    public string Describe(string subcommand, int exitCode)
    {
        var meaning = DescribeExit(exitCode) is { } text ? $" ({text})" : string.Empty;
        var line = $"pangloss {subcommand} exited {exitCode}{meaning}: {Message}";
        return string.IsNullOrWhiteSpace(Hint) ? line : line + " " + Hint;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
