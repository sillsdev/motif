using System.Diagnostics;
using SIL.Motif.Mcp.Exposure;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Mcp;

/// <summary>What <c>motif mcp</c> was asked to serve.</summary>
/// <param name="Profile">A profile file or shipped profile name; <see langword="null"/> uses the built-in profile.</param>
/// <param name="Runner">
/// What wakes the job runner after a job is queued, or <see langword="null"/> for the one the environment selects.
/// </param>
/// <param name="ParserPath">The parser the server's jobs use, or <see langword="null"/> to locate one.</param>
/// <param name="Environment">
/// The environment variables the server's settings read (worker root, test timeouts), or <see langword="null"/>
/// for the process's own. An in-process host gives its server its own without touching the process.
/// </param>
/// <param name="Calls">The daily call log each tool call is written to, or <see langword="null"/> for none.</param>
public sealed record McpLaunchOptions(
    string? Profile = null, IJobRunnerLauncher? Runner = null,
    string? ParserPath = null,
    IReadOnlyDictionary<string, string?>? Environment = null, CallLog? Calls = null);

/// <summary>
/// The MCP server over Motif's command catalog: it lists the tools a profile selects and runs each call
/// in-process through the same handlers the CLI and the window use. A refusal becomes a tool error the model
/// can act on. Only the protocol uses standard output; everything else goes to the log writer.
/// </summary>
public static class MotifMcpServer
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions Readable = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    private const string ListRequestsTool = "motif_list_requests";
    private const string OpenRequestsPromptName = "motif_work_on_open_requests";

    /// <summary>Serves one client over <paramref name="input"/> and <paramref name="output"/> until it disconnects.</summary>
    public static async Task RunAsync(McpLaunchOptions options, Stream input, Stream output, TextWriter log,
        CancellationToken cancellation)
    {
        using var ambient = options.Environment is null ? null : AmbientEnvironment.Push(options.Environment);
        var profile = options.Profile is null ? ToolProfile.Builtin : ToolProfile.Load(options.Profile);
        var context = new ServerContext(string.Empty, MotifProductVersion.CurrentText,
            options.Runner ?? ProcessRunnerLauncher.FromEnvironment(), new ActivityLog(options.Calls), profile, log, options.ParserPath);
        var policy = ExposurePolicy.Create(new ExposureSettings(
            new SIL.Motif.Commands.Catalog.CommandSurfacePolicy(false), profile), AgentTools.All);
        var exposed = policy.Tools;
        var includeParsimonyResources = policy.Exposes("parsimony measures");
        var includeReviewResources = exposed.Any(tool => tool.Tool.Name == "motif_trial");
        var prompts = new[]
        {
            new Prompt
            {
                Name = OpenRequestsPromptName,
                Title = "Work on Open Requests",
                Description = "Answer the linguist's open Requests with one Proposal.",
                Arguments = [],
            },
        };
        using var loggerFactory = new StderrLoggerFactory(log);
        var server = McpServer.Create(new StreamServerTransport(input, output, "motif"), new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "motif", Version = MotifProductVersion.CurrentText },
            ServerInstructions = policy.Instructions,
            Capabilities = new ServerCapabilities
            {
                Tools = new ToolsCapability(),
                Resources = new ResourcesCapability(),
                Prompts = new PromptsCapability(),
            },
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult
                {
                    Tools = exposed.Select(tool => tool.Describe()).ToList(),
                }),
                CallToolHandler = async (request, token) => await CallAsync(
                    context, exposed, request.Params?.Name ?? string.Empty, request.Params?.Arguments, token,
                    ProgressSender(request.Server, request.Params?.ProgressToken, log)),
                ListPromptsHandler = (_, _) => ValueTask.FromResult(new ListPromptsResult
                {
                    Prompts = prompts,
                }),
                GetPromptHandler = (request, _) =>
                {
                    if (request.Params?.Name != OpenRequestsPromptName)
                        throw new McpProtocolException("The requested prompt is not available.", McpErrorCode.InvalidParams);
                    return ValueTask.FromResult(new GetPromptResult
                    {
                        Description = "Answer the linguist's open Requests with one Proposal.",
                        Messages =
                        [
                            new PromptMessage
                            {
                                Role = Role.User,
                                Content = new TextContentBlock { Text = DefaultInstructions.OpenRequestsPrompt },
                            },
                        ],
                    });
                },
                ListResourcesHandler = (_, _) => ValueTask.FromResult(
                    ParsimonyTools.ListResources(includeParsimonyResources)),
                ListResourceTemplatesHandler = (_, _) => ValueTask.FromResult(includeReviewResources
                    ? ReviewReportResources.Templates() : new ListResourceTemplatesResult { ResourceTemplates = [] }),
                ReadResourceHandler = (request, _) => ValueTask.FromResult(ReadResourceNotingUpgrades(context, () =>
                    request.Params?.Uri is { } uri && uri.StartsWith(ReviewReportResources.Prefix, StringComparison.Ordinal)
                        ? includeReviewResources ? ReviewReportResources.Read(uri, context.ProductVersion, SIL.Motif.Worker.RunnerOptions.ResolveRoot(),
                            parserPath: context.JobParserPath)
                            : throw new McpProtocolException("Report resources are unavailable.", McpErrorCode.InvalidParams)
                        : includeParsimonyResources && request.Params?.Uri == ParsimonyTools.MeasuresResourceUri
                            ? ParsimonyTools.ReadMeasuresResource(string.Empty, MotifProductVersion.CurrentText)
                            : EncodingGuides.ReadResource(request.Params?.Uri ?? string.Empty))),
            },
        }, loggerFactory);
        await using (server)
            await server.RunAsync(cancellation);
    }

    // A resource read has no result to carry the upgrade notice, so the next tool result does.
    private static ReadResourceResult ReadResourceNotingUpgrades(ServerContext context, Func<ReadResourceResult> read)
    {
        using var upgrades = SIL.Motif.Host.Store.StoreUpgradeNotices.Begin();
        try
        {
            return read();
        }
        finally
        {
            foreach (var notice in upgrades.Notices) context.PendingUpgrades.Enqueue(notice);
        }
    }

    /// <summary>The tools <paramref name="profile"/> exposes, in a stable order.</summary>
    internal static IReadOnlyList<ExposedTool> Expose(ToolProfile profile) =>
        ExposurePolicy.Create(new ExposureSettings(
            new SIL.Motif.Commands.Catalog.CommandSurfacePolicy(false), profile), AgentTools.All).Tools;

    internal static async ValueTask<CallToolResult> CallAsync(ServerContext context, IReadOnlyList<ExposedTool> tools,
        string name, IDictionary<string, JsonElement>? arguments, CancellationToken cancellation,
        Action<SIL.Motif.Host.PanGloss.ParseStatusLine>? onParseStatus = null)
    {
        using var upgrades = SIL.Motif.Host.Store.StoreUpgradeNotices.Begin();
        using var raised = SIL.Motif.Host.Output.InvocationOutput.Begin(null, SIL.Motif.Host.Output.NoticeMode.Collect);
        using var patience = SIL.Motif.Host.PanGloss.PanGlossSlotWait.WaitAsMcpCall();
        var clock = Stopwatch.StartNew();
        var args = new JsonObject();
        foreach (var (key, value) in arguments ?? new Dictionary<string, JsonElement>())
            args[key] = JsonNode.Parse(value.GetRawText());
        var tool = tools.FirstOrDefault(candidate => candidate.Name == name);
        ToolOutcome outcome;
        CallToolResult result;
        if (tool is null)
        {
            outcome = ToolOutcome.Refused("tool.unknown", FailureReason.InvalidArgument,
                $"There is no tool named '{name}'. The tools are: {string.Join(", ", tools.Select(t => t.Name))}.");
            result = RefusalMapper.ToResult(outcome.Refusal!, tools, args);
        }
        else
        {
            var actor = SIL.Motif.Contract.Requests.Actor.Agent(context.Activity.Caller);
            outcome = await RunAsync(context.ForCall(actor, onParseStatus), tool, args, cancellation);
            result = outcome.Refusal is { } refusal ? RefusalMapper.ToResult(refusal, tools, args) : Success(tool, outcome, args);
        }
        var told = new List<SIL.Motif.Host.Store.StoreUpgradeNotice>();
        while (context.PendingUpgrades.TryDequeue(out var pending)) told.Add(pending);
        told.AddRange(upgrades.Notices);
        result = StoreUpgradedNotice.Apply(told, result);
        result = RaisedNotices.Apply(raised.Notices, result);
        result = OpenRequestsNotice.Apply(context, args, result);
        context.Activity.Record(new ActivityEntry(DateTimeOffset.UtcNow, tool?.Tool.Name ?? name, args,
            result.IsError == true, outcome.Refusal?.Code, ResultBytes(result), clock.ElapsedMilliseconds,
            outcome.JobId, context.Profile.Name, outcome.FindComposer,
            tool is null ? [] : ComposerVerbs(tool.Tool, args), Reason: outcome.Refusal?.Reason),
            outcome.Refusal is { } refused ? RefusalMapper.NextFor(refused, tools, args) : outcome.Next);
        return result;
    }

    // A client that gave no progress token asked for none.
    private static Action<SIL.Motif.Host.PanGloss.ParseStatusLine>? ProgressSender(McpServer server,
        ProgressToken? token, TextWriter log)
    {
        if (token is not { } asked) return null;
        var sent = 0f;
        async Task SendAsync(ProgressNotificationValue value)
        {
            try { await server.NotifyProgressAsync(asked, value, null, CancellationToken.None); }
            // Progress is advisory: the call's result does not depend on it.
            catch (Exception exception) { await log.WriteLineAsync($"progress not sent: {exception.Message}"); }
        }
        return status =>
        {
            // The protocol requires each value to be larger than the last, and a line may be said again.
            sent = status.Done > sent ? status.Done : MathF.BitIncrement(sent);
            _ = SendAsync(new ProgressNotificationValue
            {
                Progress = sent,
                Total = status.Total > 0 ? status.Total : null,
                Message = status.Text,
            });
        };
    }

    /// <summary>The Composer verbs a call addresses, from its typed verb or catalog commands.</summary>
    private static string[] ComposerVerbs(AgentTool tool, JsonObject args)
    {
        if (tool.ComposerVerb is { } composerVerb) return [composerVerb];
        var verbs = new List<string>();
        foreach (var command in CommandCatalog.All.Where(command => tool.Requests.Contains(command.RequestType)))
        {
            if (command.RequestType == typeof(SIL.Motif.Commands.Requests.ComposeBatchRequest))
            {
                if (args["intents"] is JsonArray intents)
                    verbs.AddRange(intents.Select(intent => intent?["verb"] is JsonValue value &&
                        value.TryGetValue<string>(out var verb) ? verb : null).OfType<string>());
            }
            else if (command.Name.StartsWith("compose-", StringComparison.Ordinal) || command.Name == "order-allomorphs")
                verbs.Add(command.Name);
        }
        return verbs.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static async Task<ToolOutcome> RunAsync(ServerContext context, ExposedTool tool, JsonObject args,
        CancellationToken cancellation)
    {
        var gated = tool.Tool.Serialized;
        using var memoryCommand = MemoryBudget.Command("tool " + tool.Name);
        try
        {
            using var guideScope = GuideArgument.Take(tool.Tool, ref args);
            // As at the CLI: a destination this caller may not write is refused before the tool reads anything.
            static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
            if (SIL.Motif.Commands.OutFileGuard.ForbiddenOutput(Text(args["out"]), context.Actor) is { } forbidden)
                return ToolOutcome.Refused(forbidden);
            var toolArgs = new ToolArgs(args, tool.Tool.ArgumentNames, tool.Tool.Name);
            ValidateDetailAndLimit(tool, args);
            if (tool.Tool.ArgumentNames.Contains("project"))
            {
                if (tool.Tool.NeedsProject)
                    context = context.ForProject(ProjectResolver.Resolve(toolArgs.Required("project"),
                        SIL.Motif.Worker.RunnerOptions.ResolveRoot()));
                else if (toolArgs.Optional("project") is { } optionalProject)
                    context = context.ForProject(ProjectResolver.Resolve(optionalProject,
                        SIL.Motif.Worker.RunnerOptions.ResolveRoot()));
            }
            // Copied now, so what a tool later adds to its arguments is not part of the query.
            var asked = args.DeepClone().AsObject();
            // Read once: the tool and the cursor must see the same words, whatever happens to the file during the parse.
            var wordsFile = Given(asked["words_file"]) is { } wordsPath ? ReadWordsFile(wordsPath, context) : null;
            if (wordsFile is not null)
                toolArgs = new ToolArgs(args, tool.Tool.ArgumentNames, tool.Tool.Name) { WordsFileContent = wordsFile };
            var unreadableInput = false;
            var cursorKey = new Lazy<string>(() => tool.Tool.Name == "motif_assess" && Given(asked["assessment"]) is { } assessment
                ? SIL.Motif.Commands.Assess.StoredAssessmentRead.CursorKey(assessment)
                : CursorKey(tool.Name, asked, wordsFile, () => unreadableInput = true));
            // An input the key could not read fails the tool, whose own error then says why.
            if (!PageCursorBinding.Matches(Given(args["cursor"]), () => cursorKey.Value) && !unreadableInput)
                return ToolOutcome.Refused(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument,
                    $"This cursor came from a {tool.Name} call with other arguments, so following it would skip rows. " +
                    "Call again without cursor, or repeat the first call exactly and add it.");
            using var boundCursors = PageCursorBinding.Begin(() => cursorKey.Value);
            if (gated) await context.ProjectGate.WaitAsync(cancellation);
            using var readVerbStores = tool.Tool.Class == AgentClass.Read
                ? SIL.Motif.Host.Store.ReadVerbStoreAccess.BeginRead(tool.Name)
                : tool.Tool.NeverRecapturesBaseline ? SIL.Motif.Host.Store.ReadVerbStoreAccess.BeginWithoutRecapture(tool.Name) : null;
            try
            {
                var run = await tool.Tool.Run(context, toolArgs, cancellation);
                return CommentsNotice.Apply(context, args,
                    tool.Tool.Name == ListRequestsTool ? OpenRequestsNotice.QuoteNotes(run) : run);
            }
            finally { if (gated) context.ProjectGate.Release(); }
        }
        catch (ProfileException exception)
        {
            return ToolOutcome.Refused("project.unknown", FailureReason.InvalidArgument, exception.Message);
        }
        catch (SIL.Motif.Projection.ProjectWritingSystemsUnavailableException exception)
        {
            // A read opens a private copy; the remedy must name the project's own folder, not that deleted copy.
            return ToolOutcome.Refused(ProjectStoreCommand.WritingSystemRefusal(exception, context.ProjectPath));
        }
        catch (SIL.Motif.Host.LockFolderUnwritableException exception)
        {
            return ToolOutcome.Refused(exception.Refusal);
        }
        catch (ToolArgumentException exception)
        {
            return ToolOutcome.Refused(exception.Code, exception.Reason, exception.Message);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return ToolOutcome.Refused("tool.cancelled", FailureReason.Cancelled, "The call was cancelled.");
        }
        catch (OutOfMemoryException exception)
        {
            var message = MemoryBudget.Refusal(exception);
            await context.Log.WriteLineAsync($"tool {tool.Name} ran out of memory: {message}");
            return ToolOutcome.Refused(HostRefusalCodes.ToolOutOfMemory, FailureReason.Refused, message,
                new Dictionary<string, string> { ["toolName"] = tool.Name });
        }
        catch (Exception exception)
        {
            // Busy, not Refused: an unexpected failure may be transient, and the code's hint caps the retry at one.
            await context.Log.WriteLineAsync($"tool {tool.Name} failed: {exception}");
            return ToolOutcome.Refused("tool.failed", FailureReason.Busy,
                $"The tool failed unexpectedly: {exception.Message}",
                new Dictionary<string, string> { ["toolName"] = tool.Name });
        }
    }

    private static string CursorKey(string tool, JsonObject args, byte[]? wordsFile, Action unreadable)
    {
        // No tool's boolean defaults to true, so a false one is one left out; the text "false" is a value.
        var arguments = args
            .Where(pair => pair.Value is not null && pair.Value.GetValueKind() != JsonValueKind.False &&
                (pair.Value.GetValueKind() != JsonValueKind.String || Given(pair.Value) is not null))
            .Select(pair => KeyValuePair.Create(pair.Key, Given(pair.Value) ?? pair.Value!.ToJsonString())).ToList();
        // A word list can change under the same file name.
        if (Given(args["words_file"]) is not null)
        {
            if (wordsFile is null) unreadable();
            else arguments.Add(new("words-file-content", System.Text.Encoding.UTF8.GetString(wordsFile)));
        }
        return PageCursorBinding.KeyOf(tool, arguments, name => SIL.Motif.Host.MachineScope.FullPath(name), unreadable);
    }

    // As ToolArgs.Optional reads a string, so the key and the tool agree on what was given.
    private static string? Given(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)
            ? text.Trim() : null;

    // Null when refused or unreadable. Reading just past the size limit is enough for the tool to refuse it.
    private static byte[]? ReadWordsFile(string path, ServerContext context)
    {
        try
        {
            if (SIL.Motif.Commands.ReadFileGuard.Check(path, context.ProjectPath, context.Actor, argument: "words_file")
                is not null || !File.Exists(path))
                return null;
            using var stream = File.OpenRead(path);
            using var content = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while (content.Length <= SIL.Motif.Commands.Assess.WordListFile.MaxBytes &&
                   (read = stream.Read(chunk, 0, chunk.Length)) > 0)
                content.Write(chunk, 0, read);
            return content.ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }

    internal static CallToolResult Success(ExposedTool tool, ToolOutcome outcome, JsonObject args)
    {
        var detailed = (args["detail"] is JsonValue detailValue && detailValue.TryGetValue<string>(out var chosen) ? chosen : tool.DefaultDetail) == "detailed";
        var limit = args["limit"]?.GetValue<int>() ?? 25;
        var isDryRun = tool.Tool.Name == "motif_dry_run";
        var value = tool.Tool.HasDetail && !detailed && !isDryRun
            ? ResultShaper.Concise(outcome.Value, limit, pagedByServer: args["limit"] is null && tool.Tool.PagesByBudget)
            : outcome.Value;
        var envelope = new JsonObject { ["ok"] = true, ["result"] = value?.DeepClone() };
        if (outcome.Next is not null) envelope["next"] = outcome.Next;
        OutputText.NfcTree(envelope);
        // A Trial's summary is held to a size in bytes, so its words are not escaped here either.
        var text = envelope.ToJsonString(tool.Tool.Name is "motif_proposal_trial" or "motif_trial" ? Readable : Json);
        var content = new List<ContentBlock> { new TextContentBlock { Text = outcome.Next is null ? text : text + "\nNext: " + outcome.Next } };
        if (tool.Tool.Name == "motif_trial")
            AddReportLinks(value, content, new HashSet<string>(StringComparer.Ordinal));
        return new CallToolResult
        {
            Content = content,
            StructuredContent = JsonSerializer.SerializeToElement(envelope),
        };
    }

    private static void AddReportLinks(JsonNode? node, List<ContentBlock> content, HashSet<string> seen)
    {
        if (node is JsonObject item)
        {
            if (item["kind"] is JsonValue kind && kind.TryGetValue<string>(out var text) && text == "resource" &&
                item["uri"] is JsonValue address && address.TryGetValue<string>(out var uri) &&
                uri.StartsWith(ReviewReportResources.Prefix, StringComparison.Ordinal) && seen.Add(uri) && seen.Count <= 50)
            {
                var name = item["name"] is JsonValue label && label.TryGetValue<string>(out var value) ? value : "Trial report";
                content.Add(new ResourceLinkBlock { Uri = uri, Name = name, MimeType = "application/json" });
            }
            foreach (var child in item) AddReportLinks(child.Value, content, seen);
        }
        else if (node is JsonArray array)
            foreach (var child in array) AddReportLinks(child, content, seen);
    }

    private static void ValidateDetailAndLimit(ExposedTool tool, JsonObject args)
    {
        if (tool.Tool.ArgumentNames.Contains("detail") && tool.Tool.InputSchema["properties"]?["detail"]?["enum"] is JsonArray)
        {
            if (!args.TryGetPropertyValue("detail", out var detailNode))
            {
                var latestTrial = tool.Tool.Name == "motif_trial" && args["latest"] is JsonValue latest &&
                    latest.TryGetValue<bool>(out var enabled) && enabled;
                if (!latestTrial && (tool.Tool.Name is not ("motif_trial" or "motif_progress") ||
                    tool.DefaultDetail != "summary"))
                    args["detail"] = tool.DefaultDetail;
            }
            else
            {
                var choices = (tool.Tool.InputSchema["properties"]?["detail"]?["enum"] as JsonArray)?
                    .Select(choice => choice?.GetValue<string>() ?? string.Empty).ToArray() ?? [];
                if (detailNode is not JsonValue detailValue || !detailValue.TryGetValue<string>(out var detail) ||
                    !choices.Contains(detail, StringComparer.Ordinal))
                    throw new ToolArgumentException("tool.invalid-argument",
                        $"Argument 'detail' must be one of: {string.Join(", ", choices)}.");
            }
        }

        if (tool.Tool.InputSchema["properties"]?["limit"] is JsonObject limitSchema &&
            args.TryGetPropertyValue("limit", out var limitNode))
        {
            var minimum = limitSchema["minimum"]?.GetValue<int>() ?? 1;
            var maximum = limitSchema["maximum"]?.GetValue<int>() ?? 200;
            if (limitNode is not JsonValue limitValue || !limitValue.TryGetValue<int>(out var limit) ||
                limit < minimum || limit > maximum)
                throw new ToolArgumentException("tool.invalid-argument",
                    $"Argument 'limit' must be an integer from {minimum} to {maximum}.");
        }
    }

    private static int ResultBytes(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().Sum(block => System.Text.Encoding.UTF8.GetByteCount(block.Text));
}

/// <summary>A tool as one profile shows it: the model's name and description, and its default detail level.</summary>
internal sealed record ExposedTool(AgentTool Tool, string Name, string Description, string DefaultDetail)
{
    /// <summary>The MCP listing entry, including the hints a client may use to decide what to confirm.</summary>
    public Tool Describe() => new()
    {
        Name = Name,
        Title = Tool.Title,
        Description = Description,
        InputSchema = JsonSerializer.SerializeToElement(Tool.InputSchema),
        OutputSchema = Tool.OutputSchema is null ? null : JsonSerializer.SerializeToElement(Tool.OutputSchema),
        Annotations = new ToolAnnotations
        {
            ReadOnlyHint = Tool.ReadOnly,
            DestructiveHint = false,
            IdempotentHint = Tool.Idempotent,
            OpenWorldHint = false,
        },
    };
}
