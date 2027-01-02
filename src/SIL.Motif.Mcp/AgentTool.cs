using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Mcp;

/// <summary>Everything a tool call needs from the server that is not in its arguments.</summary>
internal sealed class ServerContext(string projectPath, string productVersion, IJobRunnerLauncher runner,
    ActivityLog activity, ToolProfile profile, TextWriter log, string? parserPath = null, SIL.Motif.Commands.Queries.FormsQuerySnapshotCache? queryCache = null,
    System.Collections.Concurrent.ConcurrentQueue<SIL.Motif.Host.Store.StoreUpgradeNotice>? pendingUpgrades = null, Actor? actor = null)
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> Gates = new();

    public SIL.Motif.Commands.Queries.FormsQuerySnapshotCache QueryCache { get; } = queryCache ?? new();

    /// <summary>Upgrades done by a resource read, held until the next tool result can tell the person.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<SIL.Motif.Host.Store.StoreUpgradeNotice> PendingUpgrades { get; } =
        pendingUpgrades ?? new();

    /// <summary>Sends a parse's status to the client of this call, or null when it asked for no progress.</summary>
    public Action<SIL.Motif.Host.PanGloss.ParseStatusLine>? OnParseStatus { get; init; }

    public ServerContext ForProject(string path) => new(path, ProductVersion, runner, Activity, Profile, Log,
        ParserPath, QueryCache, PendingUpgrades, actor) { OnParseStatus = OnParseStatus };

    public ServerContext ForActor(Actor bound)
    {
        ArgumentNullException.ThrowIfNull(bound);
        return new(ProjectPath, ProductVersion, runner, Activity, Profile, Log,
            ParserPath, QueryCache, PendingUpgrades, bound) { OnParseStatus = OnParseStatus };
    }

    /// <summary>This context for one call of <paramref name="caller"/>.</summary>
    public ServerContext ForCall(Actor caller, Action<SIL.Motif.Host.PanGloss.ParseStatusLine>? onParseStatus) =>
        new(ProjectPath, ProductVersion, runner, Activity, Profile, Log, ParserPath, QueryCache, PendingUpgrades,
            caller) { OnParseStatus = onParseStatus };

    /// <summary>The agent actor minted at the MCP entry point for this call.</summary>
    public Actor Actor => actor ?? throw new InvalidOperationException("No actor was bound to the MCP server context.");

    public string ProjectPath { get; } = projectPath;

    public string? ParserPath { get; } = parserPath;

    /// <summary>The parser a job queued now is pinned to: exactly the one the launcher starts runners with.</summary>
    public string? JobParserPath => runner.Options.ParserPath;

    public string ProductVersion { get; } = productVersion;

    public string WorkerRoot => runner.Options.Root;

    public ActivityLog Activity { get; } = activity;

    public ToolProfile Profile { get; } = profile;

    /// <summary>Where diagnostics go; standard output belongs to the protocol.</summary>
    public TextWriter Log { get; } = log;

    /// <summary>LibLCM locks a project file exclusively, so calls that open it take turns.</summary>
    public SemaphoreSlim ProjectGate => Gates.GetOrAdd(ProjectPath, _ => new SemaphoreSlim(1, 1));

    /// <summary>Wakes the job runner after a job is queued, as every other front end does.</summary>
    public void StartRunner()
    {
        var previous = RunnerWarning;
        RunnerWarning = null;
        runner.Start(ProjectPath, warning =>
        {
            RunnerWarning = warning;
            if (warning != previous) Log.WriteLine(warning);
        });
    }

    /// <summary>Why the last runner start did not happen, so a job that stays queued can say so.</summary>
    public string? RunnerWarning { get; private set; }
}

/// <summary>The arguments of one tool call, with the closed-schema checks every tool shares.</summary>
internal sealed class ToolArgs
{
    private readonly JsonObject _arguments;

    public ToolArgs(JsonObject arguments, IEnumerable<string> allowed, string? tool = null)
    {
        _arguments = arguments;
        var known = allowed.ToHashSet(StringComparer.Ordinal);
        foreach (var (name, _) in arguments)
            if (!known.Contains(name))
                throw tool is "motif_trial" or "motif_dry_run" &&
                    name is "wait_seconds" or "wait_terminal" or "no_background"
                    ? new ToolArgumentException("tool.unknown-argument",
                        $"Leave out {name}: {tool} always waits for its result.")
                    : new ToolArgumentException("tool.unknown-argument", $"This tool has no argument '{name}'. " +
                    $"Its arguments are: {string.Join(", ", known.Order(StringComparer.Ordinal))}.");
    }

    /// <summary>The words file as the call read it before the tool ran, or null when it was not read.</summary>
    public byte[]? WordsFileContent { get; init; }

    public bool Has(string name) => _arguments.ContainsKey(name);

    public string Required(string name) =>
        Optional(name) ?? throw new ToolArgumentException("tool.missing-argument", $"Argument '{name}' is required.");

    public string? Optional(string name) =>
        _arguments.TryGetPropertyValue(name, out var node) && node is JsonValue value && value.TryGetValue<string>(out var text)
            && !string.IsNullOrWhiteSpace(text) ? Matchable(name, text.Trim()) : null;

    /// <summary>Returns the exact string value when present as a string (preserving empty strings and whitespace).</summary>
    public string? OptionalExact(string name) =>
        _arguments.TryGetPropertyValue(name, out var node) && node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text : null;

    /// <summary>Returns the raw JSON node for <paramref name="name"/>, or null when absent.</summary>
    public JsonNode? RawNode(string name) =>
        _arguments.TryGetPropertyValue(name, out var node) ? node : null;

    // A word may arrive composed or decomposed; matching is decomposed (ADR 0037).
    private static string Matchable(string name, string text) =>
        name is "word" or "words" or "negative_words" or "morpheme" or "expect" or "with" or "filter" ? SIL.Motif.Contract.Responses.OutputText.Nfd(text) : text;

    public bool RequiredBoolean(string name)
    {
        if (!_arguments.TryGetPropertyValue(name, out var node) || node is null)
            throw new ToolArgumentException("tool.missing-argument", $"Argument '{name}' is required and must be a Boolean.");
        if (node is JsonValue value && value.TryGetValue<bool>(out var flag)) return flag;
        throw new ToolArgumentException("tool.invalid-argument", $"Argument '{name}' must be a Boolean.");
    }

    public JsonObject RequiredObject(string name) =>
        _arguments.TryGetPropertyValue(name, out var node) && node is JsonObject value
            ? (JsonObject)value.DeepClone()
            : throw new ToolArgumentException("tool.missing-argument", $"Argument '{name}' is required and must be an object.");

    internal string IntentJson(params string[] fields)
    {
        var intent = new JsonObject();
        foreach (var field in fields)
            if (_arguments.TryGetPropertyValue(Schema.Snake(field), out var value)) intent[field] = value?.DeepClone();
        return intent.ToJsonString();
    }

    /// <summary>The arguments with top-level names in the camelCase the request and intent records read.</summary>
    public JsonObject Copy() => Schema.CamelKeys(_arguments);

    public bool Flag(string name)
    {
        if (!_arguments.TryGetPropertyValue(name, out var node)) return false;
        if (node is JsonValue value && value.TryGetValue<bool>(out var flag)) return flag;
        throw new ToolArgumentException("tool.invalid-argument", $"Argument '{name}' must be a Boolean.");
    }

    public bool? OptionalBoolean(string name)
    {
        if (!_arguments.TryGetPropertyValue(name, out var node) || node is null) return null;
        if (node is JsonValue value && value.TryGetValue<bool>(out var flag)) return flag;
        throw new ToolArgumentException("tool.invalid-argument", $"Argument '{name}' must be a Boolean.");
    }

    public int Int(string name, int fallback)
    {
        if (!_arguments.TryGetPropertyValue(name, out var node)) return fallback;
        if (node is JsonValue value && value.TryGetValue<int>(out var number)) return number;
        throw new ToolArgumentException("tool.invalid-argument", $"Argument '{name}' must be an integer.");
    }

    /// <summary>Whether the caller named a page (<c>cursor</c> or <c>limit</c>).</summary>
    public bool HasPaging => _arguments.ContainsKey("cursor") || _arguments.ContainsKey("limit");

    /// <summary>The first row the <c>cursor</c> argument names: zero without one, a refusal for one this API did not issue.</summary>
    public int Offset()
    {
        if (!SIL.Motif.Contract.Responses.ResultPaging.TryOffset(Optional("cursor"), out var offset))
            throw new ToolArgumentException(SIL.Motif.Contract.Commands.RefusalCodes.PagingInvalid,
                "cursor must be the nextCursor a previous page returned.");
        return offset;
    }

    /// <summary>
    /// The page <paramref name="window"/> cuts from the <c>cursor</c> and <c>limit</c> arguments, refusing a window
    /// outside the range every paged read accepts.
    /// </summary>
    public T Page<T>(Func<int, int, T> window, int defaultLimit = SIL.Motif.Contract.Responses.ResultPaging.HeavyRowLimit)
    {
        var offset = Offset();
        var limit = Int("limit", defaultLimit);
        if (!SIL.Motif.Contract.Responses.ResultPaging.IsValid(offset, limit))
            throw new ToolArgumentException(SIL.Motif.Contract.Commands.RefusalCodes.PagingInvalid,
                $"Use a limit from 1 to {SIL.Motif.Contract.Responses.ResultPaging.MaxLimit}.");
        return window(offset, limit);
    }

    /// <summary>
    /// Like <see cref="Page{T}"/>, but with no <c>limit</c> argument the page holds as many rows, up to
    /// <paramref name="defaultLimit"/>, as fit the default byte budget.
    /// </summary>
    public T FitPage<T>(Func<int, int, T> window, int defaultLimit = SIL.Motif.Contract.Responses.ResultPaging.HeavyRowLimit,
        bool costlyRows = false)
        where T : class
    {
        if (_arguments.ContainsKey("limit")) return Page(window, defaultLimit);
        var offset = Offset();
        return SIL.Motif.Contract.Query.Subjects.ReadBudget.Fit(defaultLimit, rows => window(offset, rows),
            costlyRows: costlyRows);
    }

    /// <summary>An integer argument, or <see langword="null"/> when it was not given.</summary>
    public int? OptionalInt(string name)
    {
        if (!_arguments.TryGetPropertyValue(name, out var node) || node is null) return null;
        if (node is JsonValue value && value.TryGetValue<int>(out var number)) return number;
        throw new ToolArgumentException("tool.invalid-argument", $"Argument '{name}' must be an integer.");
    }

    public IReadOnlyList<string> List(string name)
    {
        if (!_arguments.TryGetPropertyValue(name, out var node)) return [];
        if (node is not JsonArray array)
            throw new ToolArgumentException("tool.invalid-argument", $"Argument '{name}' must be an array of strings.");
        var values = new List<string>(array.Count);
        foreach (var item in array)
        {
            if (item is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
                values.Add(Matchable(name, text));
            else
                throw new ToolArgumentException("tool.invalid-argument", $"Every item in '{name}' must be a nonempty string.");
        }
        return values;
    }

    public IReadOnlyList<string> RequiredList(string name)
    {
        if (!_arguments.TryGetPropertyValue(name, out var node))
            throw new ToolArgumentException("tool.missing-argument", $"Argument '{name}' is required and must be an array of strings.");
        if (node is not JsonArray array)
            throw new ToolArgumentException("tool.invalid-argument", $"Argument '{name}' must be an array of strings.");
        var values = new List<string>(array.Count);
        foreach (var item in array)
        {
            if (item is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
                values.Add(Matchable(name, text));
            else
                throw new ToolArgumentException("tool.invalid-argument", $"Every item in '{name}' must be a nonempty string.");
        }
        return values;
    }
}

/// <summary>A tool call whose arguments cannot be used; reported as a refusal the model can fix.</summary>
internal sealed class ToolArgumentException(string code, string message,
    FailureReason reason = FailureReason.InvalidArgument) : Exception(message)
{
    public string Code { get; } = code;

    public FailureReason Reason { get; } = reason;
}

/// <summary>One thing the model can call: its text, input schema, hints, and how it runs.</summary>
/// <param name="Name">The built-in tool name; a profile may show the model another.</param>
/// <param name="Description">Generated from catalog classification, shared Help and request-field documentation.</param>
/// <param name="Class">The class of every catalogued command this tool is built over, or the tool's own.</param>
/// <param name="InputSchema">JSON Schema for the arguments, including the Known project selector.</param>
/// <param name="ReadOnly">The MCP <c>readOnlyHint</c>: the call changes nothing in Motif's store or the project.</param>
/// <param name="Idempotent">The MCP <c>idempotentHint</c>: repeating the call with the same arguments adds nothing.</param>
/// <param name="HasDetail">Whether the tool honours <c>detail</c> and <c>limit</c>.</param>
/// <param name="Serialized">Whether the call opens the project and must take its turn.</param>
/// <param name="Run">Runs the call; it returns refusals rather than throwing for anything the command declines.</param>
internal sealed record AgentTool(
    string Name,
    string Description,
    AgentClass Class,
    JsonObject InputSchema,
    bool ReadOnly,
    bool Idempotent,
    bool HasDetail,
    bool Serialized,
    Func<ServerContext, ToolArgs, CancellationToken, Task<ToolOutcome>> Run)
{
    public IReadOnlyList<Type> Requests { get; init; } = [];

    /// <summary>Set by a tool whose page is cut by the budget though no request type carries the limit.</summary>
    public bool BudgetPaged { get; init; }

    /// <summary>True when a request of the tool takes an optional <c>Limit</c> (<c>int?</c>): left out, the read fills the 8 KB budget itself and its cursor names the rows it showed.</summary>
    public bool PagesByBudget => BudgetPaged || Requests.Any(request => request.GetProperty("Limit")?.PropertyType == typeof(int?));

    public JsonObject? OutputSchema { get; init; }

    /// <summary>
    /// For a tool whose arguments are named differently from its request's fields: the request field to the argument
    /// that supplies it, or <see langword="null"/> for a field Motif fills in itself. Null leaves every field as is.
    /// </summary>
    public IReadOnlyDictionary<string, string?>? FieldNames { get; init; }

    /// <summary>The composer verb a typed composer tool is, or <see langword="null"/> for any other tool.</summary>
    public string? ComposerVerb { get; init; }

    /// <summary>The argument path whose value picks a composer verb in a tool serving several, such as a batch.</summary>
    public string? VerbSelector { get; init; }

    /// <summary>The catalogued commands this tool carries out, by command name; derived once by the route table.</summary>
    public IReadOnlyList<Exposure.ToolRoute> Routes { get; init; } = [];

    /// <summary>True when every catalogued command the tool carries out only reads the store, so it never recaptures a missing Baseline.</summary>
    public bool NeverRecapturesBaseline => Class == AgentClass.Read || NeverRecapturesBaselineExplicit ||
        Routes.Count > 0 && Routes.All(route => SIL.Motif.Commands.Catalog.CommandCatalog.All
            .Any(command => command.Name == route.Command && command.NeverRecapturesBaseline));

    /// <summary>Set by a tool that is built over no catalogued command and only reads the store.</summary>
    public bool NeverRecapturesBaselineExplicit { get; init; }

    public bool NeedsProject { get; init; } = true;

    /// <summary>Whether the tool stages grammar changes that cite Guide sections but is not derived from a catalog command that does.</summary>
    public bool CitesGuide { get; init; }

    /// <summary>The short human title a client may show beside the name, or <see langword="null"/> for none.</summary>
    public string? Title { get; init; }

    /// <summary>The argument names the schema declares.</summary>
    public IEnumerable<string> ArgumentNames => ((JsonObject)InputSchema["properties"]!).Select(pair => pair.Key);
}
