using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;

namespace SIL.Motif.Cli;

/// <summary>
/// Fast, self-trapping CLI dispatcher for host hook protocols (<c>claude</c>, <c>codex</c>, <c>gemini</c>, <c>agy</c>).
/// Zero shell scripts, zero jq, zero network calls, and writes only the target host's response JSON on stdout.
/// </summary>
internal static partial class HookCommand
{
    private static readonly string CaptureEnvVar = MotifSettings.HookCapture.Name;

    internal static int Run(
        string[] args,
        TextReader stdin,
        TextWriter stdout,
        TextWriter stderr,
        IReadOnlyDictionary<string, string?>? environment = null)
    {
        var eventName = string.Empty;
        var format = string.Empty;
        string? projectArg = null;

        try
        {
            ParseArgs(args, out eventName, out format, out projectArg);
            var rawInput = stdin.ReadToEnd();
            return Dispatch(eventName, format, projectArg, rawInput, stdout, stderr, environment);
        }
        catch (Exception ex)
        {
            // Codex defaults fail-open on errors, so trap internal failures to exit 2 on pre-tool.
            if (string.Equals(format, "codex", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(eventName, "pre-tool", StringComparison.OrdinalIgnoreCase))
            {
                stderr.WriteLine($"Motif hook safety trap: {ex.GetType().Name}. Blocked command until state is checked.");
                return 2;
            }

            if (string.Equals(format, "codex", StringComparison.OrdinalIgnoreCase))
                return 0;

            if (string.Equals(format, "agy", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(eventName, "stop", StringComparison.OrdinalIgnoreCase))
            {
                WriteJson(stdout, new JsonObject { ["decision"] = "allow" });
                return 0;
            }

            WriteJson(stdout, new JsonObject());
            return 0;
        }
    }

    private static int Dispatch(
        string eventName,
        string format,
        string? projectArg,
        string rawInput,
        TextWriter stdout,
        TextWriter stderr,
        IReadOnlyDictionary<string, string?>? environment)
    {
        if (format is not ("claude" or "codex" or "gemini" or "agy"))
        {
            if (string.Equals(eventName, "pre-tool", StringComparison.OrdinalIgnoreCase) && format == "codex")
            {
                stderr.WriteLine("Unknown hook format.");
                return 2;
            }
            WriteJson(stdout, new JsonObject());
            return 0;
        }

        JsonDocument? doc = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(rawInput))
                doc = JsonDocument.Parse(rawInput);
        }
        catch (JsonException) when (format == "codex" && eventName == "pre-tool")
        {
            stderr.WriteLine("Motif hook could not parse pre-tool input JSON; failing safe.");
            return 2;
        }
        catch (JsonException)
        {
            doc = null;
        }

        using (doc)
        {
            var root = doc?.RootElement;
            var projectPath = ResolveProjectPath(projectArg, root);
            return eventName switch
            {
                "pre-tool" => HandlePreTool(format, root, stdout, stderr),
                "post-tool" => HandlePostTool(format, rawInput, projectPath, stdout, environment),
                "session-start" => HandleBanner(format, "SessionStart", projectPath, stdout),
                "post-compact" => HandleBanner(format, "PostCompact", projectPath, stdout),
                "pre-compress" => HandlePreCompress(format, stdout),
                "pre-invocation" => HandlePreInvocation(format, root, projectPath, stdout),
                "stop" => HandleStop(format, root, projectPath, stdout, stderr),
                _ => HandleNoOp(format, stdout),
            };
        }
    }

    private static int HandlePreTool(string format, JsonElement? root, TextWriter stdout, TextWriter stderr)
    {
        var denyReason = root is { ValueKind: JsonValueKind.Object } obj
            ? CheckPreToolGuard(obj)
            : null;

        if (denyReason is null)
        {
            if (format != "codex") WriteJson(stdout, new JsonObject());
            return 0;
        }

        switch (format)
        {
            case "claude":
                WriteJson(stdout, new JsonObject
                {
                    ["hookSpecificOutput"] = new JsonObject
                    {
                        ["hookEventName"] = "PreToolUse",
                        ["permissionDecision"] = "deny",
                        ["permissionDecisionReason"] = denyReason,
                    },
                });
                return 0;

            case "codex":
                stderr.WriteLine(denyReason);
                return 2;

            case "gemini":
            case "agy":
                // Antigravity fails open on non-zero exit codes, so deny must return exit 0 with JSON.
                WriteJson(stdout, new JsonObject
                {
                    ["decision"] = "deny",
                    ["reason"] = denyReason,
                });
                return 0;

            default:
                WriteJson(stdout, new JsonObject());
                return 0;
        }
    }

    private static int HandlePostTool(
        string format,
        string rawInput,
        string? projectArg,
        TextWriter stdout,
        IReadOnlyDictionary<string, string?>? environment)
    {
        if (IsCaptureEnabled(environment) && !string.IsNullOrWhiteSpace(projectArg))
        {
            var motifDir = StatusCommand.MotifDirFor(projectArg);
            if (!string.IsNullOrEmpty(motifDir) && Directory.Exists(motifDir))
            {
                try
                {
                    var redacted = ProblemRedactor.RedactJson(rawInput, projectArg);
                    var entry = new JsonObject
                    {
                        ["timestampUtc"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                        ["event"] = "post-tool",
                        ["payload"] = JsonNode.Parse(redacted) ?? JsonValue.Create(ProblemRedactor.RedactedPlaceholder),
                    };
                    var tracePath = Path.Combine(motifDir, "hook-trace.jsonl");
                    File.AppendAllText(tracePath, entry.ToJsonString() + Environment.NewLine);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                }
            }
        }

        if (format != "codex") WriteJson(stdout, new JsonObject());
        return 0;
    }

    private static int HandleBanner(string format, string claudeEventName, string? projectPath, TextWriter stdout)
    {
        var banner = BuildStatusBanner(projectPath);
        switch (format)
        {
            case "claude":
            case "codex":
                WriteJson(stdout, new JsonObject
                {
                    ["hookSpecificOutput"] = new JsonObject
                    {
                        ["hookEventName"] = claudeEventName,
                        ["additionalContext"] = banner,
                    },
                });
                return 0;

            case "gemini":
                WriteJson(stdout, new JsonObject
                {
                    ["systemMessage"] = banner,
                });
                return 0;

            case "agy":
                // Antigravity uses pre-invocation (invocationNum == 0) instead of a duplicate SessionStart banner.
                WriteJson(stdout, new JsonObject());
                return 0;

            default:
                WriteJson(stdout, new JsonObject());
                return 0;
        }
    }

    private static int HandlePreCompress(string format, TextWriter stdout)
    {
        // No sidecar file is written; live state comes strictly from Project.motif.db.
        if (format != "codex") WriteJson(stdout, new JsonObject());
        return 0;
    }

    private static int HandlePreInvocation(string format, JsonElement? root, string? projectPath, TextWriter stdout)
    {
        if (format != "agy")
        {
            if (format != "codex") WriteJson(stdout, new JsonObject());
            return 0;
        }

        var invocationNum = ReadInvocationNum(root);
        if (invocationNum != 0)
        {
            WriteJson(stdout, new JsonObject());
            return 0;
        }

        var banner = BuildStatusBanner(projectPath);
        WriteJson(stdout, new JsonObject
        {
            ["injectSteps"] = new JsonArray
            {
                new JsonObject
                {
                    ["systemMessage"] = new JsonObject
                    {
                        ["systemMessage"] = banner,
                    },
                },
            },
        });
        return 0;
    }

    private static int HandleStop(string format, JsonElement? root, string? projectPath, TextWriter stdout, TextWriter stderr)
    {
        var pendingReceipt = StatusCommand.ReadPendingReceiptId(projectPath);

        switch (format)
        {
            case "agy":
                var continuationActive = root is { ValueKind: JsonValueKind.Object } stopObj &&
                    TryGetBool(stopObj, "continuationActive") == true;
                if (!continuationActive && pendingReceipt is not null)
                {
                    WriteJson(stdout, new JsonObject
                    {
                        ["decision"] = "continue",
                        ["reason"] = $"Motif has an unfinished receipt ({pendingReceipt}). Check `motif status` before finishing.",
                    });
                    return 0;
                }
                WriteJson(stdout, new JsonObject { ["decision"] = "allow" });
                return 0;

            case "codex":
                if (pendingReceipt is not null)
                {
                    stderr.WriteLine($"Motif has an unfinished receipt ({pendingReceipt}). Check `motif status` before finishing.");
                    return 2;
                }
                return 0;

            case "claude":
                if (pendingReceipt is not null)
                {
                    WriteJson(stdout, new JsonObject
                    {
                        ["decision"] = "block",
                        ["reason"] = $"Motif has an unfinished receipt ({pendingReceipt}). Check `motif status` before finishing.",
                    });
                    return 0;
                }
                WriteJson(stdout, new JsonObject());
                return 0;

            case "gemini":
                if (pendingReceipt is not null)
                {
                    WriteJson(stdout, new JsonObject
                    {
                        ["decision"] = "deny",
                        ["reason"] = $"Motif has an unfinished receipt ({pendingReceipt}). Check `motif status` before finishing.",
                    });
                    return 0;
                }
                WriteJson(stdout, new JsonObject());
                return 0;

            default:
                WriteJson(stdout, new JsonObject());
                return 0;
        }
    }

    private static int HandleNoOp(string format, TextWriter stdout)
    {
        if (format != "codex") WriteJson(stdout, new JsonObject());
        return 0;
    }

    private static string? CheckPreToolGuard(JsonElement root)
    {
        var toolName = TryGetString(root, "tool_name") ?? TryGetString(root, "toolName") ?? TryGetString(root, "tool") ?? string.Empty;
        var filePath = TryGetNestedString(root, "file_path", "path", "target_file", "targetFile");
        if (!string.IsNullOrWhiteSpace(filePath) && IsWriteTool(toolName))
        {
            if (filePath.EndsWith(".fwdata", StringComparison.OrdinalIgnoreCase))
                return "Direct edits to .fwdata files are blocked. Use Motif Proposal verbs (and let a person run `motif apply`).";
            if (IsMotifSqlitePath(filePath))
                return "Direct edits to Motif's SQLite cache are blocked. Use `motif status` or Motif read verbs instead.";
        }

        var command = TryGetNestedString(root, "command", "cmd");
        if (string.IsNullOrWhiteSpace(command)) return null;

        if (DirectFwDataMutationRegex().IsMatch(command))
            return "Direct shell edits to .fwdata files are blocked. Use Motif Proposal verbs (and let a person run `motif apply`).";

        if (DirectSqliteMotifRegex().IsMatch(command))
            return "Direct sqlite3 access to Motif's cache database is blocked. Use `motif status` or Motif read verbs instead.";

        return null;
    }

    private static bool IsWriteTool(string toolName) =>
        toolName.Contains("write", StringComparison.OrdinalIgnoreCase) ||
        toolName.Contains("edit", StringComparison.OrdinalIgnoreCase) ||
        toolName.Contains("replace", StringComparison.OrdinalIgnoreCase) ||
        toolName.Contains("patch", StringComparison.OrdinalIgnoreCase) ||
        toolName.Contains("delete", StringComparison.OrdinalIgnoreCase);

    private static bool IsMotifSqlitePath(string path)
    {
        var fileName = Path.GetFileName(path);
        return string.Equals(fileName, MotifDataPaths.MachineDatabaseFileName, StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith("." + MotifDataPaths.MachineDatabaseFileName, StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildStatusBanner(string? projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath) || !File.Exists(projectPath))
            return "Motif ready. Run `motif status --project <path>.fwdata --json` before drafting or applying changes.";

        try
        {
            var outcome = StatusCommand.Read(new SIL.Motif.Contract.Requests.StatusRequest(projectPath));
            if (!outcome.Succeeded)
                return "Motif ready. Run `motif status --project <path>.fwdata --json` to inspect project state.";

            var status = outcome.Value!;
            var flexOpen = status.FlexOpen ? "open" : "closed";
            var job = status.ActiveJob is { } active
                ? $"active job {active.Id}"
                : "idle";
            var pending = StatusCommand.ReadPendingReceiptId(projectPath);
            var receiptNote = pending is null ? "" : $" | pending receipt: {pending}";
            var nextNote = status.NextCommand is null ? "" : $" | next: {status.NextCommand}";
            return $"Motif status: FLEx {flexOpen} | store {status.CacheState} | {job}{receiptNote}{nextNote}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return "Motif ready. Run `motif status --project <path>.fwdata --json` to inspect project state.";
        }
    }

    private static bool IsCaptureEnabled(IReadOnlyDictionary<string, string?>? environment)
    {
        if (environment is not null && environment.TryGetValue(CaptureEnvVar, out var provided))
        {
            return string.Equals(provided, "1", StringComparison.Ordinal) ||
                string.Equals(provided, "true", StringComparison.OrdinalIgnoreCase);
        }
        return MotifSettings.IsTrue(MotifSettings.HookCapture);
    }

    private static int ReadInvocationNum(JsonElement? root)
    {
        if (root is not { ValueKind: JsonValueKind.Object } obj) return -1;
        if (obj.TryGetProperty("invocationNum", out var numEl) && numEl.ValueKind == JsonValueKind.Number &&
            numEl.TryGetInt32(out var num))
            return num;
        return -1;
    }

    private static string? ResolveProjectPath(string? projectArg, JsonElement? root)
    {
        if (!string.IsNullOrWhiteSpace(projectArg))
            return projectArg;
        if (root is { ValueKind: JsonValueKind.Object } obj)
            return TryGetString(obj, "projectPath") ?? TryGetString(obj, "project_path") ?? TryGetNestedString(obj, "project", "projectPath", "project_path");
        return null;
    }

    private static string? TryGetNestedString(JsonElement root, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (TryGetString(root, key) is { Length: > 0 } direct)
                return direct;
        }

        foreach (var containerName in new[] { "tool_input", "toolInput", "tool_args", "toolArgs", "input", "arguments", "args" })
        {
            if (!root.TryGetProperty(containerName, out var container) || container.ValueKind != JsonValueKind.Object)
                continue;
            foreach (var key in keys)
            {
                if (TryGetString(container, key) is { Length: > 0 } nested)
                    return nested;
            }
        }

        return null;
    }

    private static string? TryGetString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool? TryGetBool(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value) &&
        value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    private static void ParseArgs(string[] args, out string eventName, out string format, out string? projectArg)
    {
        eventName = string.Empty;
        format = string.Empty;
        projectArg = null;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--format" && i + 1 < args.Length)
                format = args[++i].Trim().ToLowerInvariant();
            else if (arg.StartsWith("--format=", StringComparison.Ordinal))
                format = arg["--format=".Length..].Trim().ToLowerInvariant();
            else if (arg == "--project" && i + 1 < args.Length)
                projectArg = args[++i];
            else if (arg.StartsWith("--project=", StringComparison.Ordinal))
                projectArg = arg["--project=".Length..];
            else if (!arg.StartsWith('-') && string.IsNullOrEmpty(eventName))
                eventName = arg.Trim().ToLowerInvariant();
        }
    }

    private static void WriteJson(TextWriter writer, JsonObject payload) =>
        writer.WriteLine(payload.ToJsonString());

    [GeneratedRegex(@"(?:^|[;&|]\s*)(?:rm|del|erase|mv|move|cp|copy|sed\s+-i|perl\s+-i|truncate|tee|Set-Content|Out-File|Add-Content|Remove-Item)\b[^\r\n]*\.fwdata\b|>\s*(?:""[^""\r\n]*\.fwdata""|'[^'\r\n]*\.fwdata'|[^\s'""]+\.fwdata\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DirectFwDataMutationRegex();

    [GeneratedRegex(@"\bsqlite3\b[^\r\n]*(?:\.motif\.db|motif\.db)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DirectSqliteMotifRegex();
}
