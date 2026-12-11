using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Installation;

namespace SIL.Motif.Cli;

/// <summary>
/// <c>motif mcp install --client vscode|claude-code|claude-desktop [--preview] [--config &lt;file&gt;]</c>: registers
/// <c>motif mcp</c> with one assistant client. One JSON document goes to standard output on success and a failure
/// envelope to standard error on refusal; both stay small and carry a <c>next</c> sentence.
/// </summary>
internal static class McpInstallCommand
{
    internal const string Usage =
        "Usage: motif mcp install --client vscode|claude-code|claude-desktop [--preview] [--config <file>]";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static int Run(string[] args, TextWriter output, TextWriter error,
        IReadOnlyDictionary<string, string?> environment, string? commandPath = null)
    {
        string? client = null, config = null;
        var preview = false;
        for (var index = 0; index < args.Length; index++)
        {
            var value = index + 1 < args.Length ? args[index + 1] : null;
            switch (args[index])
            {
                case "--client" when value is not null: client = value; index++; break;
                case "--config" when value is not null: config = value; index++; break;
                case "--preview": preview = true; break;
                default:
                    return Refuse(error, FailureReason.InvalidArgument, HostRefusalCodes.CliMcpClientUnknown,
                        $"motif mcp install does not take '{args[index]}'. {Usage}", "Repeat the command with only the flags in its usage line.");
            }
        }

        commandPath ??= Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory,
            OperatingSystem.IsWindows() ? "motif.exe" : "motif");
        return client switch
        {
            "vscode" => InstallJsonConfig(client, "servers", config ?? VsCodeConfig(environment), preview, commandPath,
                output, error, withType: true,
                next: "Reload VS Code (Developer: Reload Window), then enable the motif server in the Chat tools list."),
            "claude-desktop" => InstallJsonConfig(client, "mcpServers", config ?? ClaudeDesktopConfig(environment), preview,
                commandPath, output, error, withType: false,
                next: "Restart Claude Desktop; the motif tools appear in new conversations. Upload motif-plugin.zip in Customize, Plugins for the skills."),
            "claude-code" => InstallClaudeCode(preview, commandPath, environment, output, error),
            _ => Refuse(error, FailureReason.InvalidArgument, HostRefusalCodes.CliMcpClientUnknown,
                client is null ? "motif mcp install needs --client. " + Usage
                    : $"Unknown client '{client}'. " + Usage,
                "Repeat the command with --client vscode, claude-code or claude-desktop."),
        };
    }

    private static int InstallJsonConfig(string client, string serversKey, string path, bool preview, string commandPath,
        TextWriter output, TextWriter error, bool withType, string next)
    {
        JsonObject root;
        if (File.Exists(path))
        {
            try
            {
                var text = File.ReadAllText(path);
                root = string.IsNullOrWhiteSpace(text)
                    ? new JsonObject()
                    : JsonNode.Parse(text) as JsonObject
                        ?? throw new JsonException("The top level is not a JSON object.");
            }
            catch (JsonException exception)
            {
                if (preview) return Manual(client, serversKey, path, withType, commandPath, output, exception.Message);
                return Refuse(error, FailureReason.Refused, HostRefusalCodes.CliMcpConfigUnreadable,
                    $"{path} is not plain JSON that Motif can rewrite: {exception.Message}",
                    "Add the motif entry by hand (run with --preview to see it), or pass --config with another file.");
            }
            catch (IOException exception)
            {
                return Refuse(error, FailureReason.Refused, HostRefusalCodes.CliMcpConfigUnreadable,
                    $"{path} could not be read: {exception.Message}", "Fix the file's permissions and repeat the command.");
            }
        }
        else root = new JsonObject();

        var entry = new JsonObject();
        if (withType) entry["type"] = "stdio";
        entry["command"] = commandPath;
        entry["args"] = new JsonArray("mcp");

        var servers = root[serversKey] as JsonObject;
        if (root[serversKey] is not null && servers is null)
            return preview
                ? Manual(client, serversKey, path, withType, commandPath, output, $"\"{serversKey}\" is not an object.")
                : Refuse(error, FailureReason.Refused, HostRefusalCodes.CliMcpConfigUnreadable,
                $"\"{serversKey}\" in {path} is not an object.", "Fix that entry by hand, or pass --config with another file.");
        var before = servers?["motif"];
        var action = before is null ? "add" : JsonNode.DeepEquals(before, entry) ? "unchanged" : "update";
        if (!preview && action != "unchanged")
        {
            servers ??= new JsonObject();
            servers["motif"] = entry.DeepClone();
            root[serversKey] = servers;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var temporary = path + ".motif-" + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, root.ToJsonString(Indented) + Environment.NewLine);
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            if (client == "claude-desktop") TryMarkConnected("ClaudeDesktop");
        }

        var result = new JsonObject
        {
            ["ok"] = true,
            ["client"] = client,
            ["preview"] = preview,
            ["configFile"] = path,
            ["action"] = action,
            ["written"] = !preview && action != "unchanged",
            ["serversKey"] = serversKey,
            ["before"] = before?.DeepClone(),
            ["after"] = entry,
            ["next"] = preview
                ? $"Run the same command without --preview to write {path}."
                : action == "unchanged" ? "Motif is already registered; nothing was written." : next,
        };
        output.WriteLine(result.ToJsonString(Indented));
        return 0;
    }

    private static int Manual(string client, string serversKey, string path, bool withType, string commandPath,
        TextWriter output, string reason)
    {
        var entry = new JsonObject();
        if (withType) entry["type"] = "stdio";
        entry["command"] = commandPath;
        entry["args"] = new JsonArray("mcp");
        var result = new JsonObject
        {
            ["ok"] = true,
            ["client"] = client,
            ["preview"] = true,
            ["configFile"] = path,
            ["action"] = "manual",
            ["written"] = false,
            ["serversKey"] = serversKey,
            ["after"] = entry,
            ["reason"] = reason.Length > 200 ? reason[..200] : reason,
            ["next"] = $"Motif cannot rewrite {path}. Add this entry under \"{serversKey}\" -> \"motif\" by hand.",
        };
        output.WriteLine(result.ToJsonString(Indented));
        return 0;
    }

    private static int InstallClaudeCode(bool preview, string commandPath,
        IReadOnlyDictionary<string, string?> environment, TextWriter output, TextWriter error)
    {
        var store = MotifAgentPackageStore.ForInstallation();
        if (!store.IsBundled)
            return Refuse(error, FailureReason.Refused, HostRefusalCodes.CliMcpInstallFailed,
                "This motif has no plugin folder beside it, so there is no plugin to register with Claude Code.",
                "Run motif from an extracted Motif package, or use --client vscode or claude-desktop.");
        var paths = store.Paths;
        var steps = new[]
        {
            new[] { "claude", "plugin", "marketplace", "add", paths.PackageRoot, "--scope", "user" },
            new[] { "claude", "plugin", "install", "motif@motif", "--scope", "user" },
        };
        var claude = FindOnPath("claude", environment);
        if (!preview)
        {
            if (claude is null)
                return Refuse(error, FailureReason.Refused, HostRefusalCodes.CliMcpClientUnavailable,
                    "The claude command is not on PATH.",
                    "Install Claude Code or put claude on PATH, repeat the command, or run it with --preview to see the commands.");
            try
            {
                store.Refresh();
                foreach (var step in steps) Run(claude, step[1..], environment);
                store.MarkClientConnected("ClaudeCode");
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or
                UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                return Refuse(error, FailureReason.Refused, HostRefusalCodes.CliMcpInstallFailed, exception.Message,
                    "Fix the cause and repeat the command; it is safe to repeat.");
            }
        }

        var result = new JsonObject
        {
            ["ok"] = true,
            ["client"] = "claude-code",
            ["preview"] = preview,
            ["action"] = preview ? "plan" : "installed",
            ["written"] = !preview,
            ["packageRoot"] = paths.PackageRoot,
            ["server"] = new JsonObject { ["command"] = paths.CommandPath, ["args"] = new JsonArray("mcp") },
            ["commands"] = new JsonArray(steps.Select(step => (JsonNode?)string.Join(' ', step.Select(Quote))).ToArray()),
            ["claudeOnPath"] = claude is not null,
            ["next"] = preview
                ? "Run the same command without --preview to copy the plugin and run these commands."
                : "Start a new Claude Code session and run /mcp to see the motif server.",
        };
        output.WriteLine(result.ToJsonString(Indented));
        return 0;
    }

    private static void TryMarkConnected(string client)
    {
        try { MotifAgentPackageStore.ForInstallation().MarkClientConnected(client); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidDataException or JsonException) { }
    }

    private static string Quote(string value) => value.Contains(' ') ? "\"" + value + "\"" : value;

    private static string VsCodeConfig(IReadOnlyDictionary<string, string?> environment) =>
        Path.Combine(ConfigRoot(environment, "Code"), "User", "mcp.json");

    private static string ClaudeDesktopConfig(IReadOnlyDictionary<string, string?> environment) =>
        Path.Combine(ConfigRoot(environment, "Claude"), "claude_desktop_config.json");

    private static string ConfigRoot(IReadOnlyDictionary<string, string?> environment, string application)
    {
        string? Get(string name) => environment.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;
        var home = Get("HOME") ?? Get("USERPROFILE") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
            return Path.Combine(Get("APPDATA") ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), application);
        if (OperatingSystem.IsMacOS())
            return Path.Combine(home, "Library", "Application Support", application);
        var xdg = Get("XDG_CONFIG_HOME");
        return Path.Combine(xdg is not null && Path.IsPathRooted(xdg) ? xdg : Path.Combine(home, ".config"), application);
    }

    private static string? FindOnPath(string name, IReadOnlyDictionary<string, string?> environment)
    {
        var path = environment.TryGetValue("PATH", out var value) ? value : Environment.GetEnvironmentVariable("PATH");
        var extensions = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", ".bat" } : new[] { string.Empty };
        foreach (var directory in (path ?? string.Empty).Split(Path.PathSeparator,
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(directory, name + extension);
                if (File.Exists(candidate)) return candidate;
            }
        return null;
    }

    private static void Run(string tool, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string?> environment)
    {
        var start = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (environment.TryGetValue("PATH", out var path) && path is not null) start.Environment["PATH"] = path;
        using var process = Process.Start(start) ?? throw new IOException($"Could not start {tool}.");
        process.StandardInput.Close();
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60000))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            throw new IOException($"{Path.GetFileName(tool)} did not exit within 60 seconds.");
        }
        if (process.ExitCode != 0)
        {
            var text = (standardError.GetAwaiter().GetResult() + standardOutput.GetAwaiter().GetResult()).Trim();
            throw new IOException($"{Path.GetFileName(tool)} {string.Join(' ', arguments.Take(2))} exited with {process.ExitCode}: " +
                (text.Length > 400 ? text[..400] + "..." : text));
        }
    }

    private static int Refuse(TextWriter error, FailureReason reason, string code, string message, string next)
    {
        var envelope = new FailureEnvelope(reason, message, code: code, next: next);
        error.WriteLine(ProjectionJson.Serialize(envelope));
        return FailureEnvelope.ExitCodeFor(reason);
    }
}
