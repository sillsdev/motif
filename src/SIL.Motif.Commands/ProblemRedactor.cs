using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SIL.Motif.Commands;

/// <summary>
/// Redacts local paths, OS usernames, vernacular words, glosses, Scripture text, and speaker names
/// from diagnostic bundles and opt-in hook traces so unpublished language data never leaves the machine.
/// </summary>
public static partial class ProblemRedactor
{
    public const string ProjectPlaceholder = "<project>";
    public const string UserPlaceholder = "<user>";
    public const string RedactedPlaceholder = "<redacted>";

    // Strict allowlist for RedactJson: every non-allowlisted string value is replaced with <redacted>.
    private static readonly HashSet<string> AllowedTelemetryScalarKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "event", "hookEventName", "tool_name", "toolName", "tool", "status", "code", "decision",
        "permissionDecision", "cacheState", "timestamp", "timestampUtc", "exitCode", "exit_code",
        "ok", "invocationNum", "continuationActive", "durationMs", "duration_ms", "step",
        "totalSteps", "steps", "etaSeconds", "safeToClose", "flexOpen", "externalChangeDetected",
        "pendingUndoCount", "reconciliationNeeded", "staleLocksCleared", "applied", "preview",
        "sent", "count", "limit", "id",
    };

    private static readonly HashSet<string> AllowedContainerKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "tool_input", "toolInput", "tool_args", "toolArgs", "tool_response", "toolResponse",
        "input", "arguments", "args", "result", "output", "payload", "hookSpecificOutput",
        "activeJob", "lastSavedChange", "metadata",
    };

    private static readonly HashSet<string> PathJsonKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "path", "file", "file_path", "filepath", "project", "projectPath", "project_path",
        "fwdata", "fwDataPath", "fw_data_path", "cwd", "dir", "directory", "folder", "home",
        "storePath", "store_path", "logPath", "log_path",
    };

    private static readonly string[] DefaultUsernames = CollectUsernames();

    /// <summary>Standard list of data categories stripped or redacted from diagnostic bundles.</summary>
    public static IReadOnlyList<string> StrippedCategories { get; } =
    [
        "vernacular-words",
        "glosses",
        "scripture-text",
        "speaker-names",
        "os-usernames",
        "local-absolute-paths",
    ];

    /// <summary>
    /// Redacts one freeform diagnostic log line using allowlist extraction for timestamps, refusal codes,
    /// and exception type names while replacing all message payloads, paths, and usernames.
    /// </summary>
    public static string RedactLogLine(string rawLine, string? projectPath = null, IEnumerable<string>? extraUsernames = null)
    {
        if (string.IsNullOrWhiteSpace(rawLine)) return string.Empty;

        var line = rawLine.Trim();
        var parts = new List<string>(3);

        var timestamp = IsoTimestampRegex().Match(line);
        if (timestamp.Success)
            parts.Add(timestamp.Value);

        var code = RefusalCodeTokenRegex().Match(line);
        if (code.Success)
            parts.Add(code.Value);

        var exceptionType = ExceptionTypeRegex().Match(line);
        if (exceptionType.Success)
            parts.Add(exceptionType.Value);

        if (parts.Count == 0)
            return RedactedPlaceholder;

        parts.Add(RedactedPlaceholder);
        var result = string.Join(' ', parts);
        return RedactPathsAndUsers(result, projectPath, extraUsernames);
    }

    /// <summary>Redacts paths, usernames, quoted strings, and labeled sensitive fields from freeform text.</summary>
    public static string RedactText(string rawText, string? projectPath = null, IEnumerable<string>? extraUsernames = null)
    {
        if (string.IsNullOrEmpty(rawText)) return string.Empty;

        var value = RedactPathsAndUsers(rawText, projectPath, extraUsernames);
        value = SensitiveAssignmentRegex().Replace(value, static m => $"{m.Groups[1].Value}{m.Groups[2].Value}{RedactedPlaceholder}");
        value = DoubleQuotedRegex().Replace(value, $"\"{RedactedPlaceholder}\"");
        value = SingleQuotedRegex().Replace(value, $"'{RedactedPlaceholder}'");
        value = UnlabeledSensitiveTokenRegex().Replace(value, RedactedPlaceholder);
        return value;
    }

    /// <summary>Redacts sensitive keys, paths, and usernames from a JSON payload string.</summary>
    public static string RedactJson(string rawJson, string? projectPath = null, IEnumerable<string>? extraUsernames = null)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return "{}";
        try
        {
            var node = JsonNode.Parse(rawJson);
            if (node is null) return "{}";
            var redacted = RedactNode(node, projectPath, extraUsernames);
            return redacted?.ToJsonString() ?? "{}";
        }
        catch (JsonException)
        {
            return JsonSerializer.Serialize(RedactedPlaceholder);
        }
    }

    /// <summary>Replaces project paths, absolute OS paths, and usernames in <paramref name="input"/>.</summary>
    public static string RedactPathsAndUsers(string input, string? projectPath = null, IEnumerable<string>? extraUsernames = null)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        var value = input;

        if (!string.IsNullOrWhiteSpace(projectPath))
        {
            value = ReplaceIgnoreCase(value, projectPath, ProjectPlaceholder);
            var normalized = projectPath.Replace('\\', '/');
            value = ReplaceIgnoreCase(value, normalized, ProjectPlaceholder);
            var directory = Path.GetDirectoryName(projectPath);
            if (!string.IsNullOrWhiteSpace(directory) && directory.Length > 3)
            {
                value = ReplaceIgnoreCase(value, directory, ProjectPlaceholder);
                value = ReplaceIgnoreCase(value, directory.Replace('\\', '/'), ProjectPlaceholder);
            }
            var stem = Path.GetFileNameWithoutExtension(projectPath);
            if (!string.IsNullOrWhiteSpace(stem) && stem.Length >= 4)
                value = ReplaceWordIgnoreCase(value, stem, ProjectPlaceholder);
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home) && home.Length > 2)
        {
            value = ReplaceIgnoreCase(value, home, UserPlaceholder);
            value = ReplaceIgnoreCase(value, home.Replace('\\', '/'), UserPlaceholder);
        }

        value = WindowsPathRegex().Replace(value, RedactedPlaceholder);
        value = UncPathRegex().Replace(value, RedactedPlaceholder);
        value = UnixUserPathRegex().Replace(value, UserPlaceholder);
        value = UnixAbsolutePathRegex().Replace(value, RedactedPlaceholder);

        foreach (var username in EnumerateUsernames(extraUsernames))
            value = ReplaceWordIgnoreCase(value, username, UserPlaceholder);

        return value;
    }

    private static JsonNode? RedactNode(JsonNode? node, string? projectPath, IEnumerable<string>? extraUsernames)
    {
        switch (node)
        {
            case JsonObject obj:
            {
                var copy = new JsonObject();
                foreach (var (key, child) in obj)
                {
                    if (PathJsonKeys.Contains(key))
                    {
                        copy[key] = JsonValue.Create(ProjectPlaceholder);
                    }
                    else if (AllowedContainerKeys.Contains(key) && child is JsonObject or JsonArray)
                    {
                        copy[key] = RedactNode(child, projectPath, extraUsernames);
                    }
                    else if (AllowedTelemetryScalarKeys.Contains(key) && child is JsonValue scalar)
                    {
                        copy[key] = scalar.TryGetValue<string>(out var allowedStr)
                            ? JsonValue.Create(RedactText(allowedStr, projectPath, extraUsernames))
                            : scalar.DeepClone();
                    }
                    else if (child is JsonObject or JsonArray)
                    {
                        copy[key] = RedactNode(child, projectPath, extraUsernames);
                    }
                    else
                    {
                        copy[key] = JsonValue.Create(RedactedPlaceholder);
                    }
                }
                return copy;
            }
            case JsonArray arr:
            {
                var copy = new JsonArray();
                foreach (var item in arr)
                    copy.Add(RedactNode(item, projectPath, extraUsernames));
                return copy;
            }
            case JsonValue val when val.TryGetValue<string>(out _):
                return JsonValue.Create(RedactedPlaceholder);
            default:
                return node?.DeepClone();
        }
    }

    private static IEnumerable<string> EnumerateUsernames(IEnumerable<string>? extraUsernames)
    {
        foreach (var name in DefaultUsernames)
            yield return name;
        if (extraUsernames is null) yield break;
        foreach (var name in extraUsernames)
        {
            if (!string.IsNullOrWhiteSpace(name) && name.Length >= 2)
                yield return name;
        }
    }

    private static string[] CollectUsernames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var homeName = string.IsNullOrWhiteSpace(home) ? null : Path.GetFileName(home.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        foreach (var candidate in new[] { Environment.UserName, homeName })
        {
            if (!string.IsNullOrWhiteSpace(candidate) && candidate.Length >= 2)
                names.Add(candidate);
        }
        return [.. names.OrderByDescending(name => name.Length)];
    }

    private static string ReplaceIgnoreCase(string input, string needle, string replacement) =>
        string.IsNullOrEmpty(needle) ? input : input.Replace(needle, replacement, StringComparison.OrdinalIgnoreCase);

    private static string ReplaceWordIgnoreCase(string input, string word, string replacement) =>
        Regex.Replace(input, $@"\b{Regex.Escape(word)}\b", replacement, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})?", RegexOptions.CultureInvariant)]
    private static partial Regex IsoTimestampRegex();

    [GeneratedRegex(@"\b(?:apply|project|store|trial|dryrun|draft|proposal|parse|query|source|guide|parsimony|worker|job|baseline|assess|paging|agent)\.[a-z0-9-]+", RegexOptions.CultureInvariant)]
    private static partial Regex RefusalCodeTokenRegex();

    [GeneratedRegex(@"\b(?:[A-Za-z_][A-Za-z0-9_]*\.)*[A-Za-z_][A-Za-z0-9_]*Exception\b", RegexOptions.CultureInvariant)]
    private static partial Regex ExceptionTypeRegex();

    [GeneratedRegex(@"\b(vernacular|gloss|glosses|scripture|verse|passage|speaker|consultant|surface|wordform|word|text|definition|citation|example|note|canary)(\s*[=:]\s*)[^\r\n,;}]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveAssignmentRegex();

    [GeneratedRegex(@"""[^""\r\n]*""", RegexOptions.CultureInvariant)]
    private static partial Regex DoubleQuotedRegex();

    [GeneratedRegex(@"'[^'\r\n]*'", RegexOptions.CultureInvariant)]
    private static partial Regex SingleQuotedRegex();

    [GeneratedRegex(@"\b[A-Z]{2,}(?:-[A-Z0-9]{2,})+\b", RegexOptions.CultureInvariant)]
    private static partial Regex UnlabeledSensitiveTokenRegex();

    [GeneratedRegex(@"[A-Za-z]:[\\/](?:[^\\/:*?""<>|\r\n]+[\\/])*[^\s\\/:*?""<>|\r\n]+", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsPathRegex();

    [GeneratedRegex(@"\\\\[^\\/:*?""<>|\r\n]+\\[^\s""']*", RegexOptions.CultureInvariant)]
    private static partial Regex UncPathRegex();

    [GeneratedRegex(@"/(?:home|Users)/(?:[^/\r\n""'<>|]+/)*[^\s/\r\n""'<>|]+", RegexOptions.CultureInvariant)]
    private static partial Regex UnixUserPathRegex();

    [GeneratedRegex(@"(?<!\w)/(?:tmp|var|opt|etc|mnt|private|root|data|workspace|projects)(?:/[^\s""']*)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnixAbsolutePathRegex();
}
