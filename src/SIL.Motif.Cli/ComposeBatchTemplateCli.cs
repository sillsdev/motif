using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Platform;

namespace SIL.Motif.Cli;

/// <summary>
/// CLI handler for <c>motif compose-batch --template &lt;intent.json&gt; (--for-each &lt;@ids.txt|query&gt; | --rows &lt;file.jsonl&gt;) [--dry-run]</c>.
/// </summary>
internal static class ComposeBatchTemplateCli
{
    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Whether the parsed <c>compose-batch</c> invocation uses any template-expansion option.</summary>
    internal static bool Handles(CliParseResult parsed) =>
        parsed.HasOption("template") || parsed.HasOption("for-each") || parsed.HasOption("rows") || parsed.HasOption("dry-run");

    /// <summary>Validates template options, expands rows in place, and either prints a dry run or stages the batch.</summary>
    internal static CommandResult? Run(
        CliParseResult parsed,
        bool asJson,
        string productVersion,
        bool autonomous,
        Actor actor,
        Func<string?, string?, string, Refusal?> guardInputRead,
        Func<CommandOutcome<ComposedBatchResponse>, CommandResult> renderProposal,
        Func<Refusal, CommandResult> renderRefusal,
        Func<string, CliCommandSyntax> syntaxFor,
        out string? usageError)
    {
        usageError = null;
        var draft = parsed.GetValue("draft");
        var project = parsed.GetValue("project");
        if (string.IsNullOrWhiteSpace(draft) || string.IsNullOrWhiteSpace(project))
        {
            usageError = UsageText(syntaxFor);
            return null;
        }

        var hasIntents = parsed.HasOption("intents");
        var hasTemplate = parsed.HasOption("template");
        var hasForEach = parsed.HasOption("for-each");
        var hasRows = parsed.HasOption("rows");
        var dryRun = parsed.GetFlag("dry-run");

        if (hasIntents)
        {
            usageError = dryRun && !hasTemplate
                ? "--dry-run goes with --template; use --validate to check an --intents file without saving."
                : "Do not combine --intents with --template, --for-each, --rows or --dry-run.";
            return null;
        }
        if (!hasTemplate)
        {
            usageError = "--template <intent.json> is required with --for-each, --rows or --dry-run.";
            return null;
        }
        if (hasForEach == hasRows)
        {
            usageError = "Pass exactly one of --for-each <@ids.txt|query> or --rows <file.jsonl> with --template.";
            return null;
        }

        var templatePath = parsed.GetValue("template")!;
        if (guardInputRead(templatePath, project, "template") is { } templateRefused)
            return renderRefusal(templateRefused);
        if (!File.Exists(templatePath))
        {
            usageError = $"The --template file '{templatePath}' does not exist.";
            return null;
        }

        var templatesOutcome = BatchTemplateExpander.ReadTemplateIntents(File.ReadAllText(templatePath));
        if (!templatesOutcome.Succeeded)
            return renderRefusal(templatesOutcome.Refusal!);

        var rowsOutcome = hasRows
            ? ReadRowsFile(parsed.GetValue("rows")!, project, guardInputRead, out usageError)
            : ReadForEachRows(parsed.GetValue("for-each")!, project, actor, guardInputRead, syntaxFor, out usageError);
        if (usageError is not null) return null;
        if (!rowsOutcome!.Succeeded)
            return renderRefusal(rowsOutcome.Refusal!);

        var expandedOutcome = BatchTemplateExpander.Expand(rowsOutcome.Value!, templatesOutcome.Value!);
        if (!expandedOutcome.Succeeded)
            return renderRefusal(expandedOutcome.Refusal!);

        var expanded = expandedOutcome.Value!;
        if (dryRun) return RenderDryRun(draft, expanded, asJson);

        return renderProposal(ProposalCommands.ComposeBatch(new ComposeBatchRequest(
            project,
            productVersion,
            draft,
            expanded.IntentsJson,
            Path.GetDirectoryName(MachineScope.FullPath(templatePath)),
            parsed.GetFlag("validate"),
            autonomous,
            SkipForEachExpansion: true), actor));
    }

    private static CommandOutcome<IReadOnlyList<JsonObject>>? ReadRowsFile(
        string rowsPath,
        string project,
        Func<string?, string?, string, Refusal?> guardInputRead,
        out string? usageError)
    {
        usageError = null;
        if (guardInputRead(rowsPath, project, "rows") is { } refused)
            return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(refused);
        if (!File.Exists(rowsPath))
        {
            usageError = $"The --rows file '{rowsPath}' does not exist.";
            return null;
        }
        return BatchTemplateExpander.ReadJsonlRows(File.ReadAllText(rowsPath));
    }

    private static CommandOutcome<IReadOnlyList<JsonObject>>? ReadForEachRows(
        string spec,
        string project,
        Actor actor,
        Func<string?, string?, string, Refusal?> guardInputRead,
        Func<string, CliCommandSyntax> syntaxFor,
        out string? usageError)
    {
        usageError = null;
        if (spec.StartsWith('@'))
        {
            var idsPath = spec[1..];
            if (string.IsNullOrWhiteSpace(idsPath))
            {
                usageError = "--for-each @<file> requires a file path after '@'.";
                return null;
            }
            if (guardInputRead(idsPath, project, "for-each") is { } refused)
                return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(refused);
            if (!File.Exists(idsPath))
            {
                usageError = $"The --for-each file '{idsPath}' does not exist.";
                return null;
            }
            return BatchTemplateExpander.ReadIdsRows(File.ReadAllText(idsPath));
        }

        return RunForEachQuery(spec, project, actor, syntaxFor);
    }

    private static CommandOutcome<IReadOnlyList<JsonObject>> RunForEachQuery(
        string spec,
        string project,
        Actor actor,
        Func<string, CliCommandSyntax> syntaxFor)
    {
        var tokensOutcome = BatchTemplateExpander.SplitArguments(spec);
        if (!tokensOutcome.Succeeded)
            return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(tokensOutcome.Refusal!);

        var tokens = tokensOutcome.Value!;
        if (tokens.Length < 2 || !string.Equals(tokens[0], "query", StringComparison.Ordinal))
            return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(new Refusal(
                RefusalCodes.DraftInvalid, FailureReason.InvalidArgument,
                "The --for-each argument must be @<ids.txt> or a 'query <subject> ...' command."));

        var queryRest = tokens[1..];
        if (!SubjectQueryCli.Handles(queryRest))
            return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(new Refusal(
                RefusalCodes.QueryInvalid, FailureReason.InvalidArgument,
                $"--for-each supports subject queries ({string.Join(", ", SubjectRunner.Names)}); got '{queryRest[0]}'."));

        var parsed = CliOptionParser.Parse(syntaxFor("query subject"), queryRest, enforceRequired: false, enforceGroups: false);
        if (!parsed.Ok)
            return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(new Refusal(
                RefusalCodes.QueryInvalid, FailureReason.InvalidArgument, parsed.Error!));

        if (parsed.Positionals.Count != 1)
            return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(new Refusal(
                RefusalCodes.QueryInvalid, FailureReason.InvalidArgument,
                "The --for-each query must name exactly one subject."));

        if (parsed.HasOption("out") || parsed.HasOption("batch") || parsed.HasOption("schema"))
            return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(new Refusal(
                RefusalCodes.QueryInvalid, FailureReason.InvalidArgument,
                "The --for-each query does not accept --out, --batch or --schema."));

        if (parsed.TryGetValue("project", out var queryProject) &&
            !HostPaths.Comparer.Equals(MachineScope.FullPath(queryProject), MachineScope.FullPath(project)))
            return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(new Refusal(
                RefusalCodes.QueryInvalid, FailureReason.InvalidArgument,
                $"The --for-each query names project '{queryProject}', which differs from --project '{project}'."));

        var flags = FlattenQueryFlags(parsed);
        var (window, pageRefusal) = PagingFlags.Read(flags, ResultPaging.MaxLimit);
        if (pageRefusal is not null)
            return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(pageRefusal);

        var hasExplicitLimit = parsed.HasOption("limit");
        var pageLimit = hasExplicitLimit ? window.Limit : ResultPaging.MaxLimit;
        var cursor = parsed.GetValue("cursor");
        var rows = new List<JsonObject>();
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);

        while (true)
        {
            var pageFlags = new Dictionary<string, string>(flags, StringComparer.Ordinal);
            if (cursor is not null) pageFlags["cursor"] = cursor;
            if (!SubjectQueryCli.TryBuildRequest(parsed.Positionals[0], project, parsed.GetValue("at"), pageFlags, pageLimit, out var request))
                return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(new Refusal(
                    RefusalCodes.QueryInvalid, FailureReason.InvalidArgument,
                    "The --for-each query has an invalid numeric option."));

            var pageOutcome = SubjectQueryCommand.Run(request!, actor);
            if (!pageOutcome.Succeeded)
                return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(pageOutcome.Refusal!);

            var page = pageOutcome.Value!;
            if ((page["rows"] ?? page["groups"]) is JsonArray items)
            {
                foreach (var item in items)
                    if (item is JsonObject obj) rows.Add((JsonObject)obj.DeepClone());
            }

            if (hasExplicitLimit) break;
            var nextCursor = page["nextCursor"] is JsonValue nextValue && nextValue.TryGetValue<string>(out var next) ? next : null;
            if (string.IsNullOrEmpty(nextCursor) || !seenCursors.Add(nextCursor)) break;
            cursor = nextCursor;
        }

        return rows.Count == 0
            ? CommandOutcome<IReadOnlyList<JsonObject>>.Refused(new Refusal(
                RefusalCodes.DraftForEachEmpty, FailureReason.InvalidArgument,
                "The --for-each query matched 0 rows; nothing was staged."))
            : CommandOutcome<IReadOnlyList<JsonObject>>.Success(rows);
    }

    /// <summary>Flattens query flags, joining repeatable values such as <c>--twin</c> with newlines.</summary>
    internal static Dictionary<string, string> FlattenQueryFlags(CliParseResult parsed) =>
        parsed.Values.ToDictionary(pair => pair.Key, pair => string.Join('\n', pair.Value), StringComparer.Ordinal);

    private static CommandResult RenderDryRun(string draft, BatchTemplateExpansion expanded, bool asJson)
    {
        if (asJson)
        {
            var intents = new JsonArray();
            foreach (var intent in expanded.Intents) intents.Add(intent.DeepClone());
            var payload = new JsonObject
            {
                ["draftName"] = draft,
                ["dryRun"] = true,
                ["rowCount"] = expanded.RowCount,
                ["intentCount"] = expanded.IntentCount,
                ["intents"] = intents,
            };
            return CommandTextRenderer.Render(CommandOutcome<JsonObject>.Success(payload), asJson: true);
        }

        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture,
            $"Dry run for draft '{draft}': {expanded.IntentCount} intent(s) from {expanded.RowCount} row(s); nothing was staged.");
        for (var i = 0; i < expanded.Intents.Count; i++)
        {
            var entry = expanded.Intents[i];
            var verb = entry["verb"]?.GetValue<string>() ?? "<unknown>";
            var intentJson = entry["intent"]?.ToJsonString(CompactJson) ?? "null";
            text.AppendLine(CultureInfo.InvariantCulture, $"  [{i}] {verb} {intentJson}");
        }
        return new CommandResult(0, text.ToString());
    }

    private static string UsageText(Func<string, CliCommandSyntax> syntaxFor) =>
        "Usage: motif " + syntaxFor("compose-batch").RenderUsage();
}
