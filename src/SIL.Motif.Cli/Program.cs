using SIL.Motif.Projection;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Installation;
using SIL.Motif.Host.Parsimony;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Text.RegularExpressions;
using SIL.Motif.Cli;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Records;
using SIL.Motif.Commands.Workset;
using SIL.Motif.Commands.Screen;
using SIL.Motif.Commands.Grammar;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.HandAnalyses;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Phonology;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Help;
using SIL.Motif.Mcp;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Cli;

internal static class Program
{
public static int Main(string[] args)
{
    CrashDialogs.Suppress();
    InterruptSignal.RestoreIfIgnored();
    if (MemoryBudget.Start("motif " + string.Join(' ', args.TakeWhile(arg => !arg.StartsWith('-')).Take(2))) is { } unusableBudget)
    {
        InvocationOutput.Notice(NoticeKinds.Error, unusableBudget);
        return FailureEnvelope.ExitCodeFor(FailureReason.Refused);
    }
    if (args.Length > 0 && args[0] == "tunnel-supervise")
        return TunnelSuperviseCommand.RunAsync(args[1..]).GetAwaiter().GetResult();
    if (args.Length > 1 && args[0] == "mcp" && args[1] == "install")
    {
        var processEnvironment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            processEnvironment[(string)entry.Key] = entry.Value?.ToString();
        return McpInstallCommand.Run(args[2..], Console.Out, Console.Error, processEnvironment);
    }

    if (args.Length > 0 && args[0] == "mcp")
        return McpCommand.Run(args[1..], Console.Error);

    if (args.Length == 1 && args[0] == "--version")
    {
        Console.WriteLine(MotifProductVersion.DisplayText);
        return 0;
    }

    // Emit UTF-8 on stdout and stderr so Windows does not encode CLI output in the console code page.
    Console.OutputEncoding = new UTF8Encoding(false);

    var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
    foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        environment[(string)entry.Key] = entry.Value?.ToString();
    return CliCallNote.Run(environment, args, () => Run(args, Console.Out, Console.Error, environment,
        static (project, reportWarning) => ProcessRunnerLauncher.FromEnvironment().Start(project, reportWarning)));
}

/// <summary>The exit code <c>jobs wait</c> gives a job that ended without completing, or <see langword="null"/> when it completed.</summary>
internal static int? JobWaitExitCode(SIL.Motif.Contract.Jobs.JobStatus status) => status switch
{
    SIL.Motif.Contract.Jobs.JobStatus.Failed or SIL.Motif.Contract.Jobs.JobStatus.CompletedWithAssessmentFailure
        or SIL.Motif.Contract.Jobs.JobStatus.Interrupted => FailureEnvelope.JobFailedExitCode,
    SIL.Motif.Contract.Jobs.JobStatus.Cancelled => FailureEnvelope.JobCancelledExitCode,
    _ => null,
};

/// <summary>The exit code a waited Trial's gate maps to: 0 green, <see cref="FailureEnvelope.TrialLossExitCode"/> loss, the refusal code otherwise.</summary>
internal static int TrialGateExitCode(TrialGate gate) => gate.State switch
{
    TrialGateState.Green => 0,
    TrialGateState.Loss => FailureEnvelope.TrialLossExitCode,
    _ => FailureEnvelope.ExitCodeFor(FailureReason.Refused),
};

/// <summary>
/// The exit code of <c>check</c>: <see cref="FailureEnvelope.TrialLossExitCode"/> for a word that stopped parsing or lost
/// an approved reading, as a Trial's gate judges it, or a never-form that parses; else the refusal code when something
/// holds the words or was not measured; else 0. Unlike a Trial's gate, a gold or approved word with no reading before
/// or after does not count, since the Draft did not cause it.
/// </summary>
internal static int CheckExitCode(CheckResponse check) => check.Verdict switch
{
    TrialGateState.Green => 0,
    TrialGateState.Loss => FailureEnvelope.TrialLossExitCode,
    _ => FailureEnvelope.ExitCodeFor(FailureReason.Refused),
};

/// <summary>The read-only store scope a catalog verb runs in, or <see langword="null"/> for a verb that may write.</summary>
internal static IDisposable? ReadVerbScope(CommandDescriptor? command) =>
    command?.Agent == AgentClass.Read ? ReadVerbStoreAccess.BeginRead(command.Name)
    : command is { NeverRecapturesBaseline: true } ? ReadVerbStoreAccess.BeginWithoutRecapture(command.Name) : null;

internal static int Run(
    string[] args,
    TextWriter output,
    TextWriter error,
    IReadOnlyDictionary<string, string?> environment,
    Action<string, Action<string>?> startRunner,
    Func<AssessRequest, CommandOutcome<AssessCommandResponse>>? assess = null)
{
    if (Array.IndexOf(args, "--json") < 0)
    {
        using var text = InvocationOutput.Begin(OutputText.Displaying(error), NoticeMode.Text);
        MemoryBudget.ReportStartup();
        if (TryRunHelpOrUsage(args, output, error, environment, out var helpExit))
            return helpExit;
        if (TryRunOpen(args, output, error, environment, null, out var openExit))
            return openExit;
        return RunCore(args, output, error, environment, startRunner, assess, null);
    }
    // A --json call holds its streams until the end, for one envelope; a wait alone is also written at once.
    var heldOutput = new StringWriter();
    var heldError = new StringWriter();
    var named = new NamedProject();
    IReadOnlyList<InvocationNotice> notices = [];
    using var scope = InvocationOutput.Begin(OutputText.Displaying(error), NoticeMode.Collect);
    MemoryBudget.ReportStartup();
    try
    {
        if (TryRunHelpOrUsage(args, heldOutput, heldError, environment, out var helpExit))
            return helpExit;
        if (TryRunOpen(args, heldOutput, heldError, environment, named, out var openExit))
            return openExit;
        return RunCore(args, heldOutput, heldError, environment, startRunner, assess, named);
    }
    finally
    {
        notices = scope.Notices;
        var root = environment.TryGetValue(MotifSettings.WorkerRoot, out var configured) && !string.IsNullOrWhiteSpace(configured)
            ? configured : MotifDataPaths.DefaultWorkerRoot;
        NoticeEnvelope.Write(output, error, heldOutput.ToString(), heldError.ToString(), notices,
            line => { if (named.Path is null || !ProjectDiagnosticLog.AppendLine(named.Path, line)) ProjectDiagnosticLog.AppendMachineLine(root, line); });
    }
}

// Runs empty-arg usage and help (`help ...`, `--help`, `<verb> --help`) without JIT-compiling RunCore.
private static bool TryRunHelpOrUsage(
    string[] args,
    TextWriter output,
    TextWriter error,
    IReadOnlyDictionary<string, string?> environment,
    out int exitCode)
{
    exitCode = 0;
    if (args is [CommandSurfacePolicy.AutonomousFlag, var leadingVerb, .. var afterVerb])
        args = [leadingVerb, CommandSurfacePolicy.AutonomousFlag, .. afterVerb];
    if (HelpFlagRewrite(args) is { } helpArguments)
        args = helpArguments;
    if (args.Length > 0 && args[0] != "help")
        return false;

    output = OutputText.Displaying(output);
    error = OutputText.Displaying(error);
    using var ambient = AmbientEnvironment.Push(environment);
    var usageArguments = args.Length > 0
        ? ParseArgs(args[1..], isQuery: false)
        : (Flags: new Dictionary<string, string>(StringComparer.Ordinal), Positionals: new List<string>(),
            Forwarded: (IReadOnlyList<string>)Array.Empty<string>(), Repeated: default((string Name, IReadOnlyList<string> Values)?));
    var usageCommand = args.Length == 0 ? "cli" : "help";
    CliCallNote.Current?.Name(usageCommand, usageArguments.Flags, usageArguments.Positionals);

    var autonomousFlag = usageArguments.Flags.TryGetValue("autonomous", out var autonomousRaw) && IsTruthyFlag(autonomousRaw);
    var commandPolicy = CommandSurfacePolicy.FromEnvironment(
        environment.GetValueOrDefault(MotifSettings.DeveloperCommands),
        autonomousValue: environment.GetValueOrDefault(CommandSurfacePolicy.AutonomousEnvironmentVariable),
        autonomousFlag: autonomousFlag);

    if (args.Length == 0)
    {
        PrintUsage(error, commandPolicy);
        exitCode = 1;
        return true;
    }

    exitCode = HelpCommand.Run(args[1..], commandPolicy, output, error);
    return true;
}

// Runs valid `motif open` without JITting RunCore or initializing ProposalCommands.
private static bool TryRunOpen(
    string[] args,
    TextWriter output,
    TextWriter error,
    IReadOnlyDictionary<string, string?> environment,
    NamedProject? named,
    out int exitCode)
{
    exitCode = 0;
    if (args is [CommandSurfacePolicy.AutonomousFlag, var leadingVerb, .. var afterVerb])
        args = [leadingVerb, CommandSurfacePolicy.AutonomousFlag, .. afterVerb];
    if (args.Length == 0 || args[0] != "open")
        return false;

    var (flags, positionals, forwarded, repeated) = ParseArgs(args[1..], isQuery: false);
    if (repeated is not null || forwarded.Count > 0 || positionals.Count != 1 ||
        flags.Keys.Any(key => key is not ("json" or "autonomous")))
        return false;

    var asJson = flags.ContainsKey("json");
    var projectPath = positionals[0];
    output = OutputText.Displaying(output);
    error = OutputText.Displaying(error);
    using var ambient = AmbientEnvironment.Push(environment);
    using var storeUpgrades = StoreUpgradeNotices.Begin();
    void NoteStoreUpgrades() => StoreUpgradeReport.Apply(storeUpgrades.Notices, new CommandResult(1, string.Empty), false);
    CliCallNote.Current?.Name("open", flags, positionals);
    if (named is not null) named.Path = projectPath;

    try
    {
        var outcome = ProjectOpenCommand.Open(new OpenRequest(projectPath, MotifProductVersion.CurrentText));
        CliCallNote.Current?.Refused(outcome.Refusal);
        var result = StoreUpgradeReport.Apply(storeUpgrades.Notices, ProposalCommandRenderer.Render(outcome, asJson), asJson);
        if (result.ExitCode == 0)
            output.Write(result.Output);
        else
            error.Write(result.Output);
        exitCode = result.ExitCode;
        return true;
    }
    catch (Exception ex)
    {
        exitCode = HandleCliException(ex, asJson, projectPath, error, NoteStoreUpgrades);
        return true;
    }
}

private static int HandleCliException(
    Exception ex, bool asJson, string? namedProject, TextWriter error, Action noteStoreUpgrades)
{
    noteStoreUpgrades();
    switch (ex)
    {
        case ProjectWritingSystemsUnavailableException writingSystems:
        {
            // A setup problem the message explains, never an unexpected failure, even outside a project-store command.
            var refusal = ProjectStoreCommand.WritingSystemRefusal(writingSystems, namedProject);
            if (asJson)
                error.WriteLine(ProjectionJson.Serialize(
                    CliNext.Envelope(refusal.Reason, refusal.Message, refusal.Facts, refusal.Code,
                        jobId: refusal.Facts.GetValueOrDefault("jobId"))));
            else
                error.WriteLine($"{refusal.Code}: {refusal.Message}");
            return FailureEnvelope.ExitCodeFor(refusal.Reason);
        }
        case OperationCanceledException canceled:
        {
            var message = string.IsNullOrWhiteSpace(canceled.Message) ? "The CLI operation was cancelled." : canceled.Message;
            if (asJson)
                error.WriteLine(ProjectionJson.Serialize(
                    CliNext.Envelope(FailureReason.Cancelled, message, code: "cli.cancelled")));
            else
                error.WriteLine($"cli.cancelled: {message}");
            return FailureEnvelope.ExitCodeFor(FailureReason.Cancelled);
        }
        case OutOfMemoryException outOfMemory:
        {
            // A memory shortage says nothing about the store, so it is a refusal, not the "something broke" bucket.
            var message = MemoryBudget.Refusal(outOfMemory);
            if (asJson)
                error.WriteLine(ProjectionJson.Serialize(
                    CliNext.Envelope(FailureReason.Refused, message, code: HostRefusalCodes.CliOutOfMemory)));
            else
                error.WriteLine($"{HostRefusalCodes.CliOutOfMemory}: {message}");
            return FailureEnvelope.ExitCodeFor(FailureReason.Refused);
        }
        case var busy when SqliteConnections.IsBusyInChain(busy):
        {
            // Another process held a store lock past the busy timeout. Nothing is damaged; the same call can be repeated.
            const string message = "Motif's store is locked by another process. Wait a few seconds and repeat the same call.";
            if (asJson)
                error.WriteLine(ProjectionJson.Serialize(
                    CliNext.Envelope(FailureReason.Busy, message, code: HostRefusalCodes.CliStoreBusy)));
            else
                error.WriteLine($"{HostRefusalCodes.CliStoreBusy}: {message}");
            return FailureEnvelope.ExitCodeFor(FailureReason.Busy);
        }
        default:
        {
            // Nothing decided this; it escaped. That is a bug, not a refusal, and it gets its own code.
            var reason = SIL.Motif.Host.Store.UnexpectedFailure.ReasonFor(ex);
            var message = SIL.Motif.Host.Store.UnexpectedFailure.MessageFor(ex);
            if (asJson)
                error.WriteLine(ProjectionJson.Serialize(CliNext.Envelope(reason, message, code: "cli.unexpected")));
            else
                error.WriteLine($"error: {message}");
            return FailureEnvelope.ExitCodeFor(reason);
        }
    }
}

private static (Dictionary<string, string> Flags, List<string> Positionals, IReadOnlyList<string> Forwarded,
    (string Name, IReadOnlyList<string> Values)? Repeated) ParseArgs(string[] tokens, bool isQuery = false)
{
    var flags = new Dictionary<string, string>(StringComparer.Ordinal);
    var positionals = new List<string>();
    // Every value given, so a repeat that does not join is reported.
    var given = new Dictionary<string, List<string>>(StringComparer.Ordinal);

    bool Joins(string name) =>
        name is "assessment" or "expect" or "job" or "with" or "twin" or "tried" || (name == "corpus" && isQuery);

    void Set(string name, string value)
    {
        if (!given.TryGetValue(name, out var values)) given[name] = values = [];
        values.Add(value);
        flags[name] = Joins(name) && flags.TryGetValue(name, out var previous) ? previous + "\n" + value : value;
    }

    (string, IReadOnlyList<string>)? FirstRepeated()
    {
        foreach (var (name, values) in given)
        {
            if (values.Count < 2 || Joins(name)) continue;
            // A forms or wordforms query reads every --where from the raw tokens.
            if (name == "where" && isQuery && positionals is ["forms" or "wordforms", ..]) continue;
            return (name, values);
        }
        return null;
    }

    for (var i = 0; i < tokens.Length; i++)
    {
        var token = tokens[i];
        // A standalone "--" ends Motif's own vocabulary; everything after it is left unparsed.
        if (token == "--")
            return (flags, positionals, tokens[(i + 1)..], FirstRepeated());

        if (token.StartsWith("--", StringComparison.Ordinal))
        {
            var name = token[2..];
            // Bare canonical ids can start with "--"; keep one positional unless it names a known flag.
            if (CliFlagCheck.IsPlainCanonicalId(token))
            {
                positionals.Add(token);
                continue;
            }
            if (name is "latest" or "invocations" or "wait-terminal" or "refresh-report" or "trace" or "apply" or "bulk" or "effects" or "no-background" or "verbose" or "replace" or "json" or "current" or "tokens" or "strict" or "fold-case" or "split-hyphens" or "affected" or "thorough" or "no-wait" or "with-counts" or "no-run" or "with-store" or "build" or "validate" or "claims" or "check" || (tokens.Length > 0 && tokens[0] == "backlog" && name is "done" or "open" or "closed" or "question" or "blocked" or "cascade" or "no-parent"))
            {
                Set(name, "true");
                continue;
            }
            // --autonomous and --force are switches: the next token stays a positional unless it is true or false.
            if (name == CommandSurfacePolicy.AutonomousFlag[2..] || name == "force")
            {
                var explicitValue = i + 1 < tokens.Length && tokens[i + 1] is "true" or "false";
                Set(name, explicitValue ? tokens[++i] : "true");
                continue;
            }
            // Canonical ids can start with "--", so recognize those before treating a token as another switch.
            if (i + 1 >= tokens.Length ||
                (tokens[i + 1].StartsWith("--", StringComparison.Ordinal) &&
                    !CanonicalId.TryParse(tokens[i + 1], out _)))
                Set(name, "true");
            else
            {
                Set(name, CliOptionParser.NormalizeValue(name, tokens[++i]));
            }
        }
        else
        {
            positionals.Add(token);
        }
    }

    return (flags, positionals, Array.Empty<string>(), FirstRepeated());
}

// The leading non-flag words name the verb; a help flag after `--` belongs to the forwarded command.
private static string[]? HelpFlagRewrite(string[] arguments)
{
    if (arguments.Length == 0 || arguments[0] == "help") return null;
    var separator = Array.IndexOf(arguments, "--");
    var own = separator < 0 ? arguments : arguments[..separator];
    if (!own.Any(argument => argument is "--help" or "-h")) return null;
    var words = own.TakeWhile(argument => !argument.StartsWith('-')).ToArray();
    var autonomous = own.Where(argument => argument == CommandSurfacePolicy.AutonomousFlag);
    return ["help", .. words, .. autonomous];
}

private static bool IsTruthyFlag(string value) => !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);

private static void PrintUsage(TextWriter writer, CommandSurfacePolicy policy)
{
    writer.WriteLine("Usage: motif <command> [options]");
    writer.WriteLine();
    PrintSection(writer, "Commands", "Commands:", policy);
    PrintSection(
        writer, "Configuration",
        "Configuration (the declared Assessment scopes and policy beside the project):", policy);
    PrintSection(
        writer, "Reports", "Reports (a presentation of an Assessment's stored evidence; --kind is a registry):", policy);
    PrintSection(writer, "Corpus", "Corpus (text Motif measures against; never part of the FieldWorks project):", policy);
    PrintSection(writer, "Project", "Project (initialization, stored Selection and read-only Assessment summaries):", policy);
    PrintSection(
        writer, "Baseline",
        "Baseline (a saved-file capture of a project FieldWorks may hold open, synchronous, no queue):", policy);
    PrintSection(
        writer, "Assess",
        "Assess (a synchronous PanGloss run over a Selection, stored as Assessments; no queue):", policy);
    PrintSection(
        writer, "Trace",
        "Trace (one word through the Baseline grammar, attempt by attempt, as Why This Analysis? reads it):", policy);
    PrintSection(
        writer, "Jobs", "Jobs (the durable queue; --project selects which project's queue, except list --all):", policy);
    var jsonVerbs = CommandCatalog.CliCommands
        .Where(command => command.Cli!.UsageLines.Any(line => line.Contains("[--json]", StringComparison.Ordinal)))
        .Where(policy.IsAvailable)
        .Select(command => command.Cli!.Verb)
        .Distinct(StringComparer.Ordinal);
    writer.WriteLine("Global options: --json  (structured output; supported by " +
        string.Join('/', jsonVerbs) + ")");
}

/// <summary>Prints one usage banner section: its header, then every catalogued verb's usage line(s).</summary>
private static void PrintSection(TextWriter writer, string section, string header, CommandSurfacePolicy policy)
{
    var verbs = CommandCatalog.CliCommands
        .Where(command => command.Cli!.Section == section)
        .Where(policy.IsAvailable)
        .ToList();
    if (verbs.Count == 0) return;

    writer.WriteLine(header);
    foreach (var verb in verbs)
    {
        foreach (var line in verb.Cli!.UsageLines)
            writer.WriteLine("  " + line);
    }
    writer.WriteLine();
}

/// <summary>The project a call named, which the held-stream wrapper logs to.</summary>
private sealed class NamedProject { public string? Path { get; set; } }

private static int RunCore(
    string[] args,
    TextWriter output,
    TextWriter error,
    IReadOnlyDictionary<string, string?> environment,
    Action<string, Action<string>?> startRunner,
    Func<AssessRequest, CommandOutcome<AssessCommandResponse>>? assess,
    NamedProject? named)
{
    // What a person or agent reads is composed text (NFC); matching stays decomposed (ADR 0037).
    output = OutputText.Displaying(output);
    error = OutputText.Displaying(error);
    using var ambient = AmbientEnvironment.Push(environment);
    using var storeUpgrades = StoreUpgradeNotices.Begin();
    void NoteStoreUpgrades() => StoreUpgradeReport.Apply(storeUpgrades.Notices, new CommandResult(1, string.Empty), false);
    // A leading --autonomous is the global flag; it moves behind the verb so the verb is still args[0].
    if (args is [CommandSurfacePolicy.AutonomousFlag, var leadingVerb, ..var afterVerb])
        args = [leadingVerb, CommandSurfacePolicy.AutonomousFlag, .. afterVerb];
string ResolveRoot() => environment.TryGetValue(MotifSettings.WorkerRoot, out var root)
    && !string.IsNullOrWhiteSpace(root) ? root : MotifDataPaths.DefaultWorkerRoot;

var usageVerb = args[0];
var usageArguments = ParseArgs(args[1..], usageVerb == "query");
var resolvedUsageCommand = CliCommandNames.Resolve(usageVerb, usageArguments.Item1, usageArguments.Item2);
var usageCommand = CommandCatalog.Find(resolvedUsageCommand) is not null
    ? resolvedUsageCommand
    : "unknown";
CliCallNote.Current?.Name(usageCommand, usageArguments.Item1, usageArguments.Item2);

var autonomousFlag = usageArguments.Item1.TryGetValue("autonomous", out var autonomousRaw) && IsTruthyFlag(autonomousRaw);
var commandPolicy = CommandSurfacePolicy.FromEnvironment(
    environment.GetValueOrDefault(MotifSettings.DeveloperCommands),
    autonomousValue: environment.GetValueOrDefault(CommandSurfacePolicy.AutonomousEnvironmentVariable),
    autonomousFlag: autonomousFlag);
var cliIdentity = SIL.Motif.Contract.Requests.Actor.CliPrefix + (
    MotifSettings.Text(MotifSettings.Agent) is { Length: > 0 } agent ? agent
    : MotifSettings.Text(MotifSettings.Lane) is { Length: > 0 } lane ? lane
    : Environment.UserName).Trim();
var actor = commandPolicy.AutonomousEnabled
    ? SIL.Motif.Contract.Requests.Actor.Agent(cliIdentity)
    : SIL.Motif.Contract.Requests.Actor.Person(cliIdentity);

Refusal? GuardInputRead(string? path, string? project, string argument, bool allowStdin = false) =>
    path is null || (allowStdin && path == "-") ? null : ReadFileGuard.Check(path, project, actor, argument: argument);

var verb = args[0];
var rest = args[1..];
var asJson = Array.IndexOf(args, "--json") >= 0;
var HypothesisFileOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    PropertyNameCaseInsensitive = true,
};
string? namedProject = null;

try
{
    var (flags, parsedPositionals, _, repeated) = usageArguments;
    if (repeated is { } twice)
        return Usage(RepeatedFlags.Message(resolvedUsageCommand, parsedPositionals, twice.Name, twice.Values),
            flags.ContainsKey("json") || asJson);
    // A count outside a block's expect fails the exit code; other findings stay advisory.
    var guideCountMismatch = false;
    int? checkExit = null;
    CommandResult GuideCheckResult(CommandOutcome<GdrCheckResponse> outcome)
    {
        guideCountMismatch = outcome.Value is { } report && report.Findings.Any(f => f.Code is GdrSyncCodes.QueryCountMismatch or GdrSyncCodes.ClaimExampleMismatch or GdrSyncCodes.ClaimNeverAccepted or GdrSyncCodes.ClaimDoesNotFit);
        return RenderCommand(outcome);
    }

    CommandResult RenderExplain(CommandOutcome<object> outcome, ExplainRequest request)
    {
        if (!outcome.Succeeded) return RenderCommand(outcome);
        var answer = outcome.Value!;
        if (asJson)
            return RenderCommand(ExplainOutput.Shape(request, answer, actor));
        CommandResult rendered = answer switch
        {
            WordTraceResponse r => RenderCommand(CommandOutcome<WordTraceResponse>.Success(r)),
            RejectionTraceResponse r => RenderCommand(CommandOutcome<RejectionTraceResponse>.Success(r)),
            WhyNotResponse r => RenderCommand(CommandOutcome<WhyNotResponse>.Success(r)),
            WhyLostResponse r => RenderCommand(CommandOutcome<WhyLostResponse>.Success(r)),
            FormsExplainResponse r => RenderCommand(CommandOutcome<FormsExplainResponse>.Success(r)),
            GenerateBatchResponse r => RenderCommand(CommandOutcome<GenerateBatchResponse>.Success(r)),
            _ => RenderCommand(CommandOutcome<object>.Success(answer)),
        };
        if (request.Out is null || request.Batch is not null) return rendered;
        var (receipt, refusal) = ExplainOutput.WriteFull(ExplainOutput.Document(answer), request.Out, request.Force, actor, request.ProjectPath);
        if (refusal is not null) return RenderCommand(CommandOutcome<object>.Refused(refusal));
        return rendered with { Output = rendered.Output + "Full answer: " + receipt!["path"] + " (" + receipt["bytes"] +
            " bytes, sha256 " + receipt["sha256"] + ")" + Environment.NewLine };
    }

    // Pinned by `ASuccessfulJsonVerbPrintsExactlyOneDocumentAndPickKeepsTheNamedFields`.
    var pickSpec = flags.Remove("pick", out var pickValue) ? pickValue : null;
    var positionals = parsedPositionals;
    var waitForTerminal = flags.ContainsKey("wait-terminal");
    if (waitForTerminal && !(verb is "dry-run" or "trial" && flags.ContainsKey("wait")) &&
        !(verb == "jobs" && positionals.FirstOrDefault() == "wait"))
        return Usage("Use --wait-terminal with dry-run --wait, trial --wait, or jobs wait.", asJson);
    if (flags.ContainsKey("latest") && !(verb == "proposal" && positionals.FirstOrDefault() == "trial"))
        return Usage("Use --latest with proposal trial.", asJson);
    namedProject = flags.TryGetValue("project", out var flaggedProject) ? flaggedProject
        : verb == "open" && positionals.Count == 1 ? positionals[0] : null;
    if (named is not null) named.Path = namedProject;
    var commandName = CliCommandNames.Resolve(verb, flags, positionals);
    var command = CommandCatalog.Find(commandName);
    // A Read verb runs inside a read-only store scope.
    using var readVerbStores = ReadVerbScope(command);
    // A switch that promises nothing commits after the command returns must never be ignored or half-read.
    if (flags.Keys.Any(key => key.StartsWith("no-background", StringComparison.Ordinal)) &&
        (flags.Keys.Any(key => key.StartsWith("no-background", StringComparison.Ordinal) && key != "no-background") ||
         verb is not ("baseline" or "assess" or "dry-run" or "trial" or "apply") ||
         (verb == "baseline" && positionals.FirstOrDefault() != "capture")))
        return Usage("--no-background is a switch without a value, taken by baseline capture, assess, dry-run, " +
            "trial and apply.", flags.ContainsKey("json") || asJson);
    if (command is not null && !commandPolicy.IsAvailable(command))
        return RefuseUnavailableCommand(commandName, flags.ContainsKey("json"), error, command);
    if (command is not null && ProposalCommands.AgentHumanOnlyRefusal(command, actor) is { } personOnly)
    {
        var refused = ProposalCommandRenderer.Render(CommandOutcome<ApplyPendingResult>.Refused(personOnly), flags.ContainsKey("json"));
        error.Write(refused.Output);
        return refused.ExitCode;
    }
    // One arity check from the usage lines, before any verb reads its arguments.
    if (!(verb == "query" && CorpusQueryCli.IsRetired(flags, positionals)) &&
        CliPositionalArity.StrayMessage(verb, flags, positionals) is { } strayMessage)
        return Usage(strayMessage, flags.ContainsKey("json") || asJson);

    // One flag check from the same usage lines: a flag the command does not declare is refused, never dropped.
    if (!(verb == "query" && CorpusQueryCli.IsRetired(flags, positionals)) &&
        CliFlagCheck.Unknown(commandName, flags.Keys) is var (flagMessage, flagUsage))
    {
        if (flags.ContainsKey("json") || asJson)
            error.WriteLine(ProjectionJson.Serialize(new FailureEnvelope(FailureReason.InvalidArgument, flagMessage,
                code: HostRefusalCodes.CliUnknownFlag, next: flagUsage)));
        else
            error.WriteLine(flagMessage + Environment.NewLine + flagUsage);
        return FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument);
    }

    if ((verb == "apply" || (flags.ContainsKey("apply") && commandName != "store prune")) &&
        ApplyAttributionCheck.Refusal(actor, ApplyAttributionFromFlags(flags), flags.ContainsKey("force"))
            is { } attributionRefusal)
    {
        var refusal = ProposalCommandRenderer.Render(
            CommandOutcome<ApplyPendingResult>.Refused(attributionRefusal), flags.ContainsKey("json"));
        error.Write(refusal.Output);
        return refusal.ExitCode;
    }

    // A named project is upserted into the machine store (ADR 0023 decision 4), never by a Read verb.
    if (flags.TryGetValue("project", out var projectForRegistry) && command?.Agent != AgentClass.Read &&
        commandName is not ("project initialize" or "project copy" or "project tag" or "project tag --set" or "store relocate" or "hand-analysis check") &&
        !(commandName == "proposal rationale" && flags.ContainsKey("check")))
    {
        var recordFailure = RecordKnownProject(projectForRegistry, ResolveRoot());
        // An unrecorded project's jobs never run: refuse now.
        if (recordFailure is ProjectTagException tagFailure && QueuesJobs(verb, positionals))
            return RefuseProjectTag(tagFailure, flags.ContainsKey("json"), error);
    }

    // Every migrated read surface renders both ways from one projection (ADR 0018 decision 1).
    asJson = flags.ContainsKey("json");
    CommandResult result;
    // RenderProposal below already fully renders text or JSON; the bottom printer must not wrap it again.
    var alreadyRendered = false;
    var resultsOnStdout = false;

    CommandResult RenderProposal<T>(CommandOutcome<T> outcome, bool includeEffects = false) where T : class
    {
        alreadyRendered = true;
        CliCallNote.Current?.Refused(outcome.Refusal);
        return ProposalCommandRenderer.Render(outcome, asJson, includeEffects);
    }

    int PagingUsage(string message)
    {
        var refused = RenderCommand(CommandOutcome<object>.Refused(PagingWindow.Invalid(message)));
        error.Write(refused.Output);
        return refused.ExitCode;
    }

    CommandResult RenderCommand<T>(CommandOutcome<T> outcome, bool successAsJson = true,
        bool includeEffects = false) where T : class?
    {
        alreadyRendered = true;
        CliCallNote.Current?.Refused(outcome.Refusal);
        return CommandTextRenderer.Render(outcome, asJson, successAsJson, includeEffects);
    }

    // Pinned by `ASuccessfulJsonVerbPrintsExactlyOneDocumentAndPickKeepsTheNamedFields`.
    var pickRefused = false;
    int? jobWaitExit = null;
    CommandResult Picked(CommandResult printed)
    {
        // A failing command keeps its own failure; projecting its text would replace the real error.
        if (pickSpec is null || !asJson || printed.ExitCode != 0) return printed;
        var picked = PickProjection.Apply(printed, pickSpec);
        if (picked.ExitCode == 0) return picked;
        pickRefused = true;
        error.Write(picked.Output);
        return picked with { Output = "" };
    }
    if (pickSpec is not null && !asJson)
    {
        error.Write(PickProjection.NeedsJson().Output);
        return FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument);
    }

    CommandOutcome<ApplyPendingResult> WriteApplyEffectsArtifact(
        CommandOutcome<ApplyPendingResult> outcome, string projectPath)
    {
        if (!outcome.Succeeded || outcome.Value?.Receipt is not { } receipt) return outcome;
        try
        {
            var path = EffectsArtifactWriter.WriteApply(ResolveRoot(), projectPath, receipt.ProposalId,
                receipt.EffectDigest, receipt.Effects);
            return CommandOutcome<ApplyPendingResult>.Success(ApplyPendingResult.AppliedWith(
                receipt with { EffectsFile = path }, outcome.Value.Summary));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return CommandOutcome<ApplyPendingResult>.Success(ApplyPendingResult.AppliedWith(
                receipt with { Warnings = receipt.Warnings.Append("The full effects file could not be written.").ToArray() },
                outcome.Value.Summary));
        }
    }

    CommandOutcome<RecordImportResponse> WriteImportReport(CommandOutcome<RecordImportResponse> outcome, string? reportPath)
    {
        if (!outcome.Succeeded || outcome.Value?.ReportRows is not { } rows || reportPath is null) return outcome;
        try
        {
            var refused = OutFileGuard.WriteWith(reportPath, true, flags.GetValueOrDefault("project"), actor, temporary =>
            {
                using var writer = new StreamWriter(temporary, append: false, new UTF8Encoding(false)) { NewLine = "\n" };
                foreach (var row in rows) writer.WriteLine(ProjectionJson.SerializeLine(row));
            });
            return refused is null ? outcome : CommandOutcome<RecordImportResponse>.Refused(refused);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A staged Draft stays whether or not the report could be written, so the refusal names it.
            var draft = outcome.Value.DraftName;
            return CommandOutcome<RecordImportResponse>.Refused(new Refusal(RefusalCodes.RecordExportOutputUnwritable,
                FailureReason.InvalidArgument,
                "The report file could not be written" + (draft is null ? "." : "; Draft '" + draft + "' was staged."),
                new Dictionary<string, string> { ["file"] = Path.GetFileName(reportPath) }));
        }
    }

    CommandOutcome<DryRunProjection> WriteDryRunEffectsArtifact(
        CommandOutcome<DryRunProjection> outcome, string projectPath, string jobId)
    {
        if (!outcome.Succeeded || outcome.Value is null) return outcome;
        try
        {
            var path = EffectsArtifactWriter.WriteDryRun(ResolveRoot(), projectPath, jobId, outcome.Value);
            return CommandOutcome<DryRunProjection>.Success(outcome.Value with { EffectsFile = path });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return CommandOutcome<DryRunProjection>.Success(outcome.Value with
            {
                Warnings = outcome.Value.Warnings.Append("The full effects file could not be written.").ToArray(),
            });
        }
    }

    // --apply stages the change, then applies every pending change like apply --all-pending.
    static SourceCorpusProvenance? CorpusProvenanceFromFlags(IReadOnlyDictionary<string, string> sourceFlags)
    {
        bool? Tri(string name) => sourceFlags.TryGetValue(name, out var text) && bool.TryParse(text, out var parsed) ? parsed : null;
        var names = new[] { "uri", "tokeniser", "tokeniser-version", "tokeniser-notes", "licence-basis", "may-derive", "may-redistribute",
            "may-use-commercially", "requires-attribution" };
        if (!names.Any(sourceFlags.ContainsKey)) return null;
        return new SourceCorpusProvenance(sourceFlags.GetValueOrDefault("uri"), sourceFlags.GetValueOrDefault("tokeniser"),
            sourceFlags.GetValueOrDefault("tokeniser-version"), sourceFlags.GetValueOrDefault("tokeniser-notes"),
            sourceFlags.GetValueOrDefault("licence-basis"), Tri("may-derive"), Tri("may-redistribute"), Tri("may-use-commercially"),
            Tri("requires-attribution"));
    }

    CommandOutcome<ApplyPendingResult> RollBackStagingWhenRefused(CommandOutcome<ApplyPendingResult> outcome, string projectPath,
        PendingChanges.PendingStagingMark? before, PendingChanges.PendingStagingMark? after, object? stagedValue)
    {
        // Reconciliation refusal: the project may have changed, so pending changes are not this call's to undo.
        if (outcome.Succeeded || outcome.Refusal is not { } refusal || refusal.Code == "apply.reconciliation-needed")
            return outcome;
        var source = stagedValue as SourceStageResponse;
        var ownOperations = (stagedValue switch
        {
            SourceStageResponse response => response.Operations,
            SourceApprovalStageResponse response => response.Operations,
            _ => [],
        }).Select(operation => operation.OperationId).ToArray();
        var undo = PendingChanges.UndoStaging(projectPath, before, after, ownOperations, source?.Folder is null ? null : source.Source);
        var facts = refusal.Facts.ToDictionary(pair => pair.Key, pair => pair.Value);
        facts[RefusalFactNames.Staged] = undo switch
        {
            PendingChanges.StagingUndo.Left => RefusalFactNames.StagedLeft,
            PendingChanges.StagingUndo.Unknown => RefusalFactNames.StagedUnknown,
            _ => RefusalFactNames.StagedNone,
        };
        var note = undo switch
        {
            PendingChanges.StagingUndo.Undone =>
                " Nothing was staged: this --apply took back the change it staged, and earlier pending changes are untouched.",
            PendingChanges.StagingUndo.NothingStaged => " This command staged no change, so no pending change was added or removed.",
            PendingChanges.StagingUndo.Left =>
                " The pending changes held more than this command staged, so what it staged was left in place; see them with 'pending-changes' and remove them with 'remove-pending-change'.",
            _ =>
                " The pending changes could not be read, so whether this command's staged change is still there is not known; see them with 'pending-changes' and remove them with 'remove-pending-change'.",
        };
        return CommandOutcome<ApplyPendingResult>.Refused(new Refusal(refusal.Code, refusal.Reason, refusal.Message + note, facts,
            refusal.ParserDiagnostic));
    }

    CommandResult StageSource<TStaged>(string projectPath, Func<CommandOutcome<TStaged>> stage) where TStaged : class
    {
        if (!flags.ContainsKey("apply")) return RenderCommand(stage());
        var attribution = ApplyAttributionFromFlags(flags);
        if (ApplyAttributionCheck.Refusal(actor, attribution) is { } refusal)
            return RenderProposal(CommandOutcome<ApplyPendingResult>.Refused(refusal));
        // The stage and the apply are one unit: a refused apply takes back exactly what this call staged.
        var before = PendingChanges.MarkPending(projectPath);
        var staged = stage();
        if (!staged.Succeeded) return RenderCommand(staged);
        var after = PendingChanges.MarkPending(projectPath);
        var request = new ApplyPendingRequest(projectPath, DraftId: null, Revision: null, actor, Attribution: attribution);
        var applied = RunWithConsoleCancellation(cancellationToken => RenderProposal(
            RollBackStagingWhenRefused(WriteApplyEffectsArtifact(PendingChangesWorkflow.Apply(request, cancellationToken), projectPath),
                projectPath, before, after, staged.Value),
            includeEffects: flags.ContainsKey("effects")));
        if (applied.ExitCode == 0) startRunner(projectPath, Warn);
        return applied;
    }

    // --guide is the call's default Grammar Guide sections for every change it stages; a typed verb has one intent.
    using var guideScope = flags.TryGetValue("guide", out var guideFlag) && ProposalCommands.CitesGuideSections(verb)
        ? SIL.Motif.Host.GuideCitation.Enter(SIL.Motif.Host.GuideCitation.ParseList(guideFlag))
        : null;
    if (guideScope is not null && (guideFlag == "true" || SIL.Motif.Host.GuideCitation.ParseList(guideFlag).Count == 0))
        return Usage("--guide needs a comma list of Grammar Guide sections, such as --guide GDR-62,GDR-61.", asJson);

    var hasCitationFlag = flags.ContainsKey("cite-source") || flags.ContainsKey("cite-locator");
    SIL.Motif.Contract.Model.OperationCitation? commandCitation = null;
    if (hasCitationFlag)
    {
        var citationSupported = verb is "add-set-gloss" or "add-delete-lexeme-form" or "promote-gloss" ||
                                ProposalCommands.DraftComposers.ContainsKey(verb);
        if (!citationSupported)
            return Usage("--cite-source and --cite-locator are available on Draft-authoring commands.", asJson);
        if (!TryReadCitation(flags, out commandCitation, out var citationError))
            return Usage(citationError!, asJson);
    }

    // A destination this caller may not write is refused before the command reads or computes anything.
    if ((OutFileGuard.ForbiddenOutput(flags.GetValueOrDefault("out"), actor)
            ?? OutFileGuard.ForbiddenOutput(flags.GetValueOrDefault("write-receipt"), actor)) is { } forbidden)
    {
        var refused = RenderCommand(CommandOutcome<object>.Refused(forbidden));
        error.Write(refused.Output);
        return refused.ExitCode;
    }

    switch (verb)
    {
        case var typedVerb when ProposalCommands.ComposerDescriptors.Any(composer => composer.Verb == typedVerb && composer.CliVerb):
            if (typedVerb == "compose-edit-text-notes" && flags.TryGetValue("notes-tsv", out var notesTsv))
            {
                if (flags.ContainsKey("intent"))
                    return Usage("Give --notes-tsv or --intent, not both.", asJson);
                if (GuardInputRead(notesTsv, flags.GetValueOrDefault("project"), "notes-tsv") is { } notesRefused)
                {
                    result = RenderCommand(CommandOutcome<object>.Refused(notesRefused));
                    break;
                }
                if (!File.Exists(notesTsv)) return Usage($"The --notes-tsv file '{notesTsv}' does not exist.", asJson);
                try
                {
                    flags["intent"] = SIL.Motif.Runner.Composers.EditTextNotesIntentParser
                        .FromTsv(File.ReadAllText(notesTsv), flags.GetValueOrDefault("analysis-ws")).GetRawText();
                }
                catch (SIL.Motif.Contract.Parsing.ContractParseException exception)
                {
                    return Usage("The --notes-tsv file is not usable: " + exception.Message, asJson);
                }
            }
            if (typedVerb == "compose-set-entry-attribution" && flags.TryGetValue("entries-file", out var entriesFile))
            {
                if (flags.ContainsKey("intent"))
                    return Usage("Give --entries-file or --intent, not both.", asJson);
                if (!flags.TryGetValue("tag", out var attributionTag))
                    return Usage("--entries-file needs --tag '<source>@<revision> <licence>'.", asJson);
                if (GuardInputRead(entriesFile, flags.GetValueOrDefault("project"), "entries-file") is { } entriesRefused)
                {
                    result = RenderCommand(CommandOutcome<object>.Refused(entriesRefused));
                    break;
                }
                if (!File.Exists(entriesFile)) return Usage($"The --entries-file '{entriesFile}' does not exist.", asJson);
                try
                {
                    flags["intent"] = SIL.Motif.Runner.Composers.SetEntryAttributionIntentParser
                        .FromList(File.ReadAllText(entriesFile), attributionTag, flags.GetValueOrDefault("analysis-ws")).GetRawText();
                }
                catch (SIL.Motif.Contract.Parsing.ContractParseException exception)
                {
                    return Usage("The --entries-file is not usable: " + exception.Message, asJson);
                }
            }
            if (typedVerb == "compose-edit-analysis-decision" && flags.TryGetValue("changes-tsv", out var decisionTsvPath))
            {
                if (!flags.TryGetValue("draft", out var decisionDraft) ||
                    !flags.TryGetValue("project", out var decisionProject) ||
                    flags.ContainsKey("intent"))
                    return Usage("Usage: motif " + CommandCatalog.ComposerUsage(typedVerb), asJson);
                if (flags.ContainsKey("cite-source"))
                    return Usage("--changes-tsv cannot be combined with --cite-source: cite each Answer in its rationale column.", asJson);
                if (GuardInputRead(decisionTsvPath, decisionProject, "changes-tsv") is { } decisionRefused)
                {
                    result = RenderCommand(CommandOutcome<object>.Refused(decisionRefused));
                    break;
                }
                result = RenderProposal(ProposalCommands.ComposeEditAnalysisDecision(new ComposeEditAnalysisDecisionRequest(
                    decisionProject, CliProductVersion(), decisionDraft, "", commandPolicy.AutonomousEnabled, File.ReadAllText(decisionTsvPath)), actor));
                break;
            }
            if (!flags.TryGetValue("draft", out var typedDraft) ||
                !flags.TryGetValue("project", out var typedProject) ||
                !flags.TryGetValue("intent", out var typedIntent))
                return Usage("Usage: motif " + CommandCatalog.ComposerUsage(typedVerb), asJson);
            result = RenderProposal(
                ProposalCommands.ComposeIntent(new(typedProject, CliProductVersion(), typedDraft, typedVerb,
                    typedIntent, commandCitation, commandPolicy.AutonomousEnabled), actor));
            break;

        case "open":
            var openParsed = CliOptionParser.Parse(SyntaxFor("open"), rest);
            if (!openParsed.Ok)
                return Usage("Usage: motif open <path-to-.fwdata> [--json]", asJson);
            result = RenderProposal(ProposalCommands.Open(new OpenRequest(openParsed.Positionals[0], CliProductVersion())));
            break;

        case "new":
            var newParsed = CliOptionParser.Parse(SyntaxFor("new"), rest);
            if (!newParsed.Ok)
                return Usage("Usage: motif " + UsageLineFor("new"), asJson);
            result = RenderProposal(
                ProposalCommands.New(new NewDraftRequest(
                    newParsed.GetValue("project")!, CliProductVersion(), newParsed.GetValue("draft")!,
                    newParsed.GetValue("label"), newParsed.GetValue("request")), actor));
            break;

        case "import" when positionals.Count == 0:
            var recordImportParsed = CliOptionParser.Parse(SyntaxFor("import"), rest, enforceGroups: false);
            if (!recordImportParsed.Ok ||
                recordImportParsed.HasOption("file") == recordImportParsed.HasOption("dir") ||
                !recordImportParsed.HasOption("dir") && (recordImportParsed.GetFlag("rows") || recordImportParsed.GetFlag("refused-only") ||
                    recordImportParsed.HasOption("report") || recordImportParsed.HasOption("source") ||
                    recordImportParsed.HasOption("revision") || recordImportParsed.HasOption("licence")) ||
                recordImportParsed.GetFlag("refused-only") && !recordImportParsed.GetFlag("rows") && !recordImportParsed.HasOption("cursor") ||
                recordImportParsed.HasOption("dir") && recordImportParsed.HasOption("limit") && !recordImportParsed.GetFlag("rows") && !recordImportParsed.HasOption("cursor") ||
                recordImportParsed.GetValue("draft") == "true" ||
                recordImportParsed.GetFlag("strict") && !recordImportParsed.HasOption("draft"))
                return Usage(UsageLineFor("import"), asJson);
            var (importWindow, importPagingRefusal) = PagingFlags.Read(flags, RecordImportPaging.PageSize);
            if (importPagingRefusal is not null)
            {
                result = RenderCommand(CommandOutcome<RecordImportResponse>.Refused(importPagingRefusal));
                break;
            }
            var importReport = recordImportParsed.GetValue("report");
            result = RenderCommand(WriteImportReport(RecordImportCommand.Run(new RecordImportRequest(
                recordImportParsed.GetValue("project")!, recordImportParsed.GetValue("file"), recordImportParsed.GetValue("draft"),
                recordImportParsed.GetValue("cursor"), recordImportParsed.GetFlag("strict"), recordImportParsed.GetValue("dir"),
                recordImportParsed.GetFlag("rows") || recordImportParsed.HasOption("cursor") ? true : null,
                recordImportParsed.GetFlag("refused-only") ? true : null, importReport,
                recordImportParsed.GetValue("source"), recordImportParsed.GetValue("revision"), recordImportParsed.GetValue("licence"),
                recordImportParsed.HasOption("limit") ? importWindow.Limit : null, commandPolicy.AutonomousEnabled), actor),
                importReport));
            break;

        case "import" when positionals is ["lexicon-document"]:
            var lexiconParsed = CliOptionParser.Parse(SyntaxFor("import lexicon-document"), rest, commandWordCount: 1);
            if (!lexiconParsed.Ok ||
                lexiconParsed.GetValue("file") is "true" or "" ||
                lexiconParsed.GetValue("draft") is "true" or "")
                return Usage(UsageLineFor("import lexicon-document"), asJson);
            var (lexiconWindow, lexiconPaging) = PagingFlags.Read(flags, 25);
            if (lexiconPaging is not null)
            {
                result = RenderCommand(CommandOutcome<LexiconDocumentImportResponse>.Refused(lexiconPaging));
                break;
            }
            result = RenderCommand(SIL.Motif.Commands.Lexicon.LexiconDocumentImport.Run(new LexiconDocumentImportRequest(
                lexiconParsed.GetValue("project")!, lexiconParsed.GetValue("file")!, lexiconParsed.GetValue("draft"),
                lexiconParsed.GetValue("cursor"), lexiconParsed.HasOption("limit") ? lexiconWindow.Limit : null,
                commandPolicy.AutonomousEnabled), actor));
            break;

        case "record":
            if (positionals is not ["export"])
                return Usage(UsageLineFor("record export"), asJson);
            var recordExportParsed = CliOptionParser.Parse(
                SyntaxFor("record export"), rest, commandWordCount: 1, enforceRequired: false, enforceGroups: false);
            if (!recordExportParsed.Ok ||
                !recordExportParsed.TryGetValue("project", out var recordExportProject) ||
                recordExportParsed.GetValue("out") is not { Length: > 0 } recordExportOut)
                return Usage(UsageLineFor("record export"), asJson);
            result = RenderCommand(RecordExportCommand.Run(new RecordExportRequest(
                recordExportProject, recordExportOut,
                recordExportParsed.GetValue("record"), recordExportParsed.GetValue("kind"),
                recordExportParsed.GetFlag("all"), recordExportParsed.GetFlag("force")), actor));
            break;

        case "add-set-gloss":
            var addGlossParsed = CliOptionParser.Parse(SyntaxFor("add-set-gloss"), rest, enforceGroups: false);
            if (!addGlossParsed.Ok)
            {
                return Usage(
                    "Usage: motif add-set-gloss --project <fwdata> --draft <name> --target <canonicalId> " +
                    "--ws <wsTag> --text <text> [--depends-on <opId>[,<opId>...]] " +
                    "[--cite-source <text> [--cite-locator <text>]]", asJson);
            }
            var addDependsOn = addGlossParsed.TryGetValue("depends-on", out var addDependsOnRaw)
                ? addDependsOnRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : null;
            result = RenderProposal(
                ProposalCommands.AddSetGloss(new AddSetGlossRequest(
                    addGlossParsed.GetValue("project")!, CliProductVersion(), addGlossParsed.GetValue("draft")!,
                    addGlossParsed.GetValue("target")!, addGlossParsed.GetValue("ws")!,
                    addGlossParsed.GetValue("text")!, addDependsOn),
                    actor, commandCitation));
            break;

        case "add-delete-lexeme-form":
            var addDelParsed = CliOptionParser.Parse(SyntaxFor("add-delete-lexeme-form"), rest, enforceGroups: false);
            if (!addDelParsed.Ok)
            {
                return Usage(
                    "Usage: motif add-delete-lexeme-form --project <fwdata> --draft <name> --target <canonicalId>",
                    asJson);
            }
            result = RenderProposal(
                ProposalCommands.AddDeleteLexemeForm(
                    new AddDeleteLexemeFormRequest(addDelParsed.GetValue("project")!, CliProductVersion(),
                        addDelParsed.GetValue("draft")!, addDelParsed.GetValue("target")!),
                    actor, commandCitation));
            break;

        case "compose-batch":
            var batchParsed = CliOptionParser.Parse(SyntaxFor("compose-batch"), rest, enforceGroups: false);
            if (!batchParsed.Ok)
                return Usage("Usage: motif compose-batch --draft <name> --project <fwdata> --intents <file.json> [--validate] [--json]",
                    asJson);
            var batchProject = batchParsed.GetValue("project")!;
            var batchFile = batchParsed.GetValue("intents")!;
            if (GuardInputRead(batchFile, batchProject, "intents") is { } batchRefused)
            {
                result = RenderCommand(CommandOutcome<object>.Refused(batchRefused));
                break;
            }
            if (!File.Exists(batchFile))
                return Usage($"The --intents file '{batchFile}' does not exist.", asJson);
            result = RenderProposal(ProposalCommands.ComposeBatch(new ComposeBatchRequest(
                batchProject, CliProductVersion(), batchParsed.GetValue("draft")!, File.ReadAllText(batchFile),
                Path.GetDirectoryName(MachineScope.FullPath(batchFile)), batchParsed.GetFlag("validate"), commandPolicy.AutonomousEnabled), actor));
            break;

        case "compose":
            var composeParsed = CliOptionParser.Parse(SyntaxFor("compose"), rest, enforceGroups: false);
            if (!composeParsed.Ok)
                return Usage("Usage: motif compose --draft <name> --project <fwdata> --steps '<json array>' " +
                    "[--remove <id>[,<id>...]] [--json]  (--draft names a Draft or a Proposal)", asJson);
            IReadOnlyList<ComposeStepRequest> callComposeSteps;
            try
            {
                callComposeSteps = ComposeStepRequest.ParseList(composeParsed.GetValue("steps")!);
            }
            catch (InvalidOperationException exception)
            {
                return Usage("The --steps value is not usable: " + exception.Message, asJson);
            }
            var callComposeRemove = composeParsed.TryGetValue("remove", out var callComposeRemoveText)
                ? callComposeRemoveText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : null;
            result = RenderProposal(ProposalCommands.Compose(new ComposeRequest(
                composeParsed.GetValue("project")!, CliProductVersion(), composeParsed.GetValue("draft")!,
                callComposeSteps, callComposeRemove, commandPolicy.AutonomousEnabled), actor));
            break;

        case "promote-gloss":
            var promoteParsed = CliOptionParser.Parse(SyntaxFor("promote-gloss"), rest, enforceGroups: false);
            if (!promoteParsed.Ok)
            {
                return Usage(
                    "Usage: motif promote-gloss --project <fwdata> --draft <name> --target <canonicalId> " +
                    "--ws <wsTag> --text <text> --corpus <corpusId> [--document <docId>]", asJson);
            }
            result = RenderProposal(
                ProposalCommands.PromoteGloss(new PromoteGlossRequest(
                    promoteParsed.GetValue("project")!, CliProductVersion(), promoteParsed.GetValue("draft")!,
                    promoteParsed.GetValue("target")!, promoteParsed.GetValue("ws")!,
                    promoteParsed.GetValue("text")!, promoteParsed.GetValue("corpus")!,
                    promoteParsed.GetValue("document")), actor, commandCitation));
            break;

        case "label":
            var labelParsed = CliOptionParser.Parse(SyntaxFor("label"), rest);
            if (!labelParsed.Ok)
                return Usage("Usage: motif label --project <fwdata> --draft <name> <text>", asJson);
            result = RenderProposal(
                ProposalCommands.Label(new LabelRequest(labelParsed.GetValue("project")!, CliProductVersion(),
                    labelParsed.GetValue("draft")!, labelParsed.Positionals[0])));
            break;

        case "finalize":
            var finalizeParsed = CliOptionParser.Parse(SyntaxFor("finalize"), rest);
            if (!finalizeParsed.Ok)
                return Usage("Usage: motif finalize --project <fwdata> --draft <name>", asJson);
            result = RenderProposal(
                ProposalCommands.Finalize(new FinalizeRequest(finalizeParsed.GetValue("project")!,
                    CliProductVersion(), finalizeParsed.GetValue("draft")!)));
            break;

        case "discard-draft":
            var discardParsed = CliOptionParser.Parse(SyntaxFor("discard-draft"), rest);
            if (!discardParsed.Ok)
                return Usage("Usage: motif discard-draft --project <fwdata> --draft <name> [--revision <r>]", asJson);
            result = RenderProposal(
                ProposalCommands.DiscardNamedDraft(
                    new DiscardDraftRequest(discardParsed.GetValue("project")!, CliProductVersion(),
                        discardParsed.GetValue("draft")!, discardParsed.GetValue("revision")), actor));
            break;

        case "reopen":
            var reopenParsed = CliOptionParser.Parse(SyntaxFor("reopen --proposal"), rest);
            if (!reopenParsed.Ok || string.IsNullOrWhiteSpace(reopenParsed.GetValue("proposal")) ||
                reopenParsed.TryGetValue("draft", out var reopenDraft) && string.IsNullOrWhiteSpace(reopenDraft))
                return Usage(UsageLineFor("reopen --proposal"), asJson);
            result = RenderCommand(ProposalLifecycleCommand.Reopen(new ReopenProposalRequest(
                reopenParsed.GetValue("project")!, reopenParsed.GetValue("proposal")!, reopenParsed.GetValue("draft")), actor));
            break;

        case "reject" when flags.ContainsKey("proposal"):
            var declineParsed = CliOptionParser.Parse(SyntaxFor("reject --proposal"), rest);
            if (!declineParsed.Ok || string.IsNullOrWhiteSpace(declineParsed.GetValue("proposal")))
                return Usage(UsageLineFor("reject --proposal"), asJson);
            result = RenderCommand(ProposalLifecycleCommand.Decline(new DeclineProposalRequest(
                declineParsed.GetValue("project")!, declineParsed.GetValue("proposal")!), actor));
            break;

        case "withdraw":
            var withdrawParsed = CliOptionParser.Parse(SyntaxFor("withdraw"), rest);
            if (!withdrawParsed.Ok || string.IsNullOrWhiteSpace(withdrawParsed.GetValue("proposal")))
                return Usage(UsageLineFor("withdraw"), asJson);
            result = RenderCommand(ProposalLifecycleCommand.Withdraw(new WithdrawProposalRequest(
                withdrawParsed.GetValue("project")!, withdrawParsed.GetValue("proposal")!), actor));
            break;

        case "remove-operations":
            var removeParsed = CliOptionParser.Parse(SyntaxFor("remove-operations"), rest);
            if (!removeParsed.Ok)
            {
                return Usage(
                    "Usage: motif remove-operations --project <fwdata> --draft <name> <operationId> " +
                    "[<operationId>...] [--force]", asJson);
            }
            result = RenderProposal(
                ProposalCommands.RemoveOperations(new RemoveOperationsRequest(
                    removeParsed.GetValue("project")!, CliProductVersion(), removeParsed.GetValue("draft")!,
                    removeParsed.Positionals, removeParsed.GetFlag("force"))));
            break;

        case "defer":
            var deferParsed = CliOptionParser.Parse(SyntaxFor("defer"), rest);
            if (!deferParsed.Ok)
                return Usage("Usage: motif defer --project <fwdata> <proposalId>", asJson);
            result = RenderProposal(
                ProposalCommands.Defer(new DeferRequest(deferParsed.GetValue("project")!,
                    CliProductVersion(), deferParsed.Positionals[0]), actor));
            break;

        case "undefer":
            var undeferParsed = CliOptionParser.Parse(SyntaxFor("undefer"), rest);
            if (!undeferParsed.Ok)
                return Usage("Usage: motif " + UsageLineFor("undefer"), asJson);
            result = RenderProposal(
                ProposalCommands.Undefer(new UndeferRequest(undeferParsed.GetValue("project")!,
                    CliProductVersion(), undeferParsed.Positionals[0]), actor));
            break;

        case "supersede":
            var supersedeParsed = CliOptionParser.Parse(SyntaxFor("supersede"), rest);
            if (!supersedeParsed.Ok)
                return Usage("Usage: motif supersede --project <fwdata> <proposalId> <supersededByProposalId>", asJson);
            result = RenderProposal(
                ProposalCommands.Supersede(new SupersedeRequest(
                    supersedeParsed.GetValue("project")!, CliProductVersion(),
                    supersedeParsed.Positionals[0], supersedeParsed.Positionals[1]), actor));
            break;

        case "list":
            if (positionals is ["hypotheses"])
            {
                var listHypothesesParsed = CliOptionParser.Parse(SyntaxFor("list hypotheses"), rest, commandWordCount: 1, enforceGroups: false);
                if (!listHypothesesParsed.Ok)
                    return Usage(UsageLineFor("list hypotheses"), asJson);
                int? hypothesesLimit = null;
                if (listHypothesesParsed.HasOption("limit"))
                {
                    if (!PagingFlags.TryLimit(listHypothesesParsed.GetValue("limit"), 0, out var hypothesesLimitNumber))
                        return PagingUsage(PagingFlags.LimitMessage);
                    hypothesesLimit = hypothesesLimitNumber;
                }
                result = RenderCommand(HypothesisCommands.List(new ListHypothesesRequest(
                    listHypothesesParsed.GetValue("project")!, CliProductVersion(), listHypothesesParsed.GetValue("status"),
                    listHypothesesParsed.GetValue("id"), listHypothesesParsed.GetValue("cursor"), hypothesesLimit)));
                break;
            }
            if (positionals is ["requests"])
            {
                var listRequestsParsed = CliOptionParser.Parse(SyntaxFor("list requests"), rest, commandWordCount: 1);
                if (!listRequestsParsed.Ok)
                    return Usage(UsageLineFor("list requests"), asJson);
                int? requestsLimit = null;
                if (listRequestsParsed.HasOption("limit"))
                {
                    if (!PagingFlags.TryLimit(listRequestsParsed.GetValue("limit"), 0, out var requestsLimitNumber))
                        return PagingUsage(PagingFlags.LimitMessage);
                    requestsLimit = requestsLimitNumber;
                }
                result = RenderCommand(RequestCommands.List(new ListRequestsRequest(
                    listRequestsParsed.GetValue("project")!, CliProductVersion(), listRequestsParsed.GetValue("status"),
                    listRequestsParsed.GetValue("cursor"), requestsLimit)));
                break;
            }
            return Usage(UsageLineFor("list requests") + " OR " + UsageLineFor("list hypotheses"), asJson);

        case "show":
            var showProposalParsed = CliOptionParser.Parse(SyntaxFor("show"), rest, enforceGroups: false);
            var showOutMissing = flags.TryGetValue("out", out var showOutText) && showOutText is "true" or "";
            if (showOutMissing)
            {
                if (!flags.ContainsKey("project") || positionals.Count != 1)
                    return Usage("Usage: motif " + UsageLineFor("show"), asJson);
                result = RenderProposal(CommandOutcome<ProposalDetailProjection>.Refused(new Refusal(
                    RefusalCodes.ProposalSelectInvalid, FailureReason.InvalidArgument,
                    (flags.ContainsKey("select") || flags.ContainsKey("out")) && (flags.ContainsKey("limit") || flags.ContainsKey("cursor"))
                        ? "--select and --out cannot be combined with --limit or --cursor."
                        : "--out needs a file path.", new Dictionary<string, string>())));
                break;
            }
            if (!showProposalParsed.Ok)
                return Usage("Usage: motif " + UsageLineFor("show"), asJson);
            var showProject = showProposalParsed.GetValue("project")!;
            var showTarget = showProposalParsed.Positionals[0];
            if ((showProposalParsed.HasOption("select") || showProposalParsed.HasOption("out")) &&
                (showProposalParsed.HasOption("limit") || showProposalParsed.HasOption("cursor")))
            {
                result = RenderProposal(CommandOutcome<ProposalDetailProjection>.Refused(new Refusal(
                    RefusalCodes.ProposalSelectInvalid, FailureReason.InvalidArgument,
                    "--select and --out cannot be combined with --limit or --cursor.", new Dictionary<string, string>())));
                break;
            }
            var (showWindow, showPagingRefusal) = PagingFlags.Read(flags, ResultPaging.HeavyRowLimit);
            if (showPagingRefusal is not null)
            {
                result = RenderProposal(CommandOutcome<ProposalDetailProjection>.Refused(showPagingRefusal));
                break;
            }
            ProposalDetailProjection ShowPage(ProposalDetailProjection detail)
            {
                ProposalDetailProjection Step(ProposalDetailProjection page) => page.WithNextStep(
                    next => PagingFlags.NextCommand("show", showProposalParsed.Positionals, flags, next,
                        showProposalParsed.HasOption("limit") ? showWindow.Limit : null));
                return Step(PagingFlags.Page(showWindow, flags, detail.Window, Step));
            }
            result = RenderProposal(
                ProposalCommands.Show(new ShowProposalRequest(showProject, CliProductVersion(), showTarget,
                    showProposalParsed.GetFlag("current"),
                    showProposalParsed.GetFlag("records") || showProposalParsed.HasOption("sort") || showProposalParsed.GetFlag("refused")
                        ? new ShowRecordGrouping(showProposalParsed.GetValue("sort") ?? "path", showProposalParsed.GetFlag("refused")) : null,
                    showProposalParsed.GetValue("select"), showProposalParsed.GetValue("out"), showProposalParsed.GetFlag("force")), actor)
                .Map(detail => detail.Out is not null || detail.Intents is not null ? detail
                    : ShowPage(detail)));
            break;

        case "pending-changes":
            var pendingParsed = CliOptionParser.Parse(SyntaxFor("pending-changes"), rest);
            if (!pendingParsed.Ok)
                return Usage("Usage: motif pending-changes --project <fwdata> [--json]", asJson);
            result = RenderProposal(PendingChanges.Load(new PendingChangesRequest(
                pendingParsed.GetValue("project")!, CliProductVersion())));
            break;

        case "remove-analysis":
            var removeAnalysisParsed = CliOptionParser.Parse(SyntaxFor("remove-analysis"), rest, enforceGroups: false);
            var hasSingleAnalysis = removeAnalysisParsed.TryGetValue("analysis-id", out var removeAnalysisId);
            var hasAnalysisSelection = removeAnalysisParsed.TryGetValue("analysis-ids", out var removeAnalysisIdsText);
            var hasAnalysisText = removeAnalysisParsed.TryGetValue("text-id", out var removeAnalysisTextId);
            var removeAnalysisTextGuid = Guid.Empty;
            var removeAnalysisIds = hasAnalysisSelection
                ? removeAnalysisIdsText!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : null;
            if (!removeAnalysisParsed.Ok ||
                (hasSingleAnalysis ? 1 : 0) + (hasAnalysisSelection ? 1 : 0) + (hasAnalysisText ? 1 : 0) != 1 ||
                hasSingleAnalysis && (!removeAnalysisParsed.HasOption("change-id") ||
                    !removeAnalysisParsed.HasOption("wordform-id") || !removeAnalysisParsed.HasOption("word")) ||
                hasAnalysisSelection && removeAnalysisIds!.Length == 0 ||
                hasAnalysisText && !TryObjectGuid(removeAnalysisTextId, out removeAnalysisTextGuid))
                return Usage("Usage: motif remove-analysis --project <fwdata> " +
                    "--expected-revision <revision> (--analysis-id <id> --change-id <id> " +
                    "--wordform-id <id> --word <word> | --analysis-ids <id,id,...> | --text-id <guid>) [--json]",
                    asJson);
            result = RenderProposal(PendingChanges.RemoveAnalysis(new RemoveAnalysisRequest(
                removeAnalysisParsed.GetValue("project")!, CliProductVersion(),
                removeAnalysisParsed.GetValue("expected-revision")!,
                removeAnalysisParsed.GetValue("change-id"), removeAnalysisParsed.GetValue("wordform-id"),
                removeAnalysisParsed.GetValue("word"), hasSingleAnalysis ? removeAnalysisId : null, removeAnalysisIds,
                hasAnalysisText ? removeAnalysisTextGuid : null), actor));
            break;

        case "remove-pending-change":
            var removePendingParsed = CliOptionParser.Parse(SyntaxFor("remove-pending-change"), rest);
            var removePendingIds = removePendingParsed.GetValue("change-ids") is { } removePendingIdsText
                ? removePendingIdsText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : null;
            if (!removePendingParsed.Ok || removePendingIds is { Length: 0 })
                return Usage("Usage: motif remove-pending-change --project <fwdata> " +
                    "--expected-revision <revision> (--change-id <id> | --change-ids <id,id,...> | --all-agent-staged) [--json]", asJson);
            result = RenderProposal(PendingChanges.Remove(new RemovePendingChangeRequest(
                removePendingParsed.GetValue("project")!, CliProductVersion(),
                removePendingParsed.GetValue("expected-revision")!, removePendingParsed.GetValue("change-id"),
                ChangeIds: removePendingIds, AllAgentStaged: removePendingParsed.GetFlag("all-agent-staged")), actor));
            break;

        case "find-composer":
            var findComposerParsed = CliOptionParser.Parse(SyntaxFor("find-composer"), rest);
            if (!findComposerParsed.Ok)
                return Usage("Usage: motif " + UsageLineFor("find-composer"), asJson);
            result = RenderCommand(FindComposerCommand.Find(new FindComposerRequest(
                findComposerParsed.GetValue("goal"), findComposerParsed.GetValue("subject"),
                findComposerParsed.GetValue("detail") ?? "concise")));
            break;

        case "check":
            var checkParsed = CliOptionParser.Parse(SyntaxFor("check"), rest, enforceRequired: false, enforceGroups: false);
            if (!checkParsed.Ok || checkParsed.Positionals.Count != 1 || !checkParsed.TryGetValue("project", out var checkProject))
                return Usage(UsageLineFor("check"), asJson);
            var checkWords = CheckWords(flags, "words", checkProject, actor);
            var checkNever = CheckWords(flags, "never", checkProject, actor);
            if (!checkWords.Succeeded || !checkNever.Succeeded)
                result = RenderCommand(CommandOutcome<CheckResponse>.Refused((checkWords.Refusal ?? checkNever.Refusal)!));
            else
                result = WaitWithConsoleCancellation(true, token =>
                {
                    var checkedOutcome = CheckCommand.Run(
                        new CheckRequest(checkProject, checkParsed.Positionals[0], checkWords.Value!, checkNever.Value), token);
                    if (checkedOutcome.Value is { } report) checkExit = CheckExitCode(report);
                    return RenderCommand(checkedOutcome);
                });
            break;

        case "dry-run":
            var dryRunHasWait = rest.TakeWhile(token => token != "--").Contains("--wait", StringComparer.Ordinal);
            var dryRunParsed = CliOptionParser.Parse(
                SyntaxFor(dryRunHasWait ? "dry-run --wait" : "dry-run"), rest, enforceGroups: false);
            if (!dryRunParsed.Ok)
            {
                if (!dryRunHasWait && rest.TakeWhile(token => token != "--").Contains("--effects", StringComparer.Ordinal))
                    return Usage("Usage: motif dry-run --project <fwdata> <proposalId> --wait [--effects] [--json]", asJson);
                if (!dryRunHasWait && rest.TakeWhile(token => token != "--").Contains("--no-background", StringComparer.Ordinal))
                    return Usage("--no-background needs --wait: the Dry Run is the foreground work, and the command " +
                        "returns only once it has ended. Usage: motif dry-run --project <fwdata> <proposalId> --wait " +
                        "[--no-background] [--json]", asJson);
                return Usage(
                    "Usage: motif dry-run --project <fwdata> <proposalId> [--wait] [--no-background] [--json]", asJson);
            }
            var dryRunProject = dryRunParsed.GetValue("project")!;
            var dryRunProposalId = dryRunParsed.Positionals[0];
            var dryRunWaitTimeout = JobCommands.DefaultWaitTimeout;
            if (dryRunHasWait && ParseWaitTimeoutValue(dryRunParsed.GetValue("wait-timeout-ms"),
                "Usage: motif dry-run --project <fwdata> <proposalId> --wait " +
                "[--wait-terminal] [--wait-timeout-ms <ms>] [--no-background] [--effects] [--json]", asJson, out dryRunWaitTimeout) is { } dryRunUsage)
                return dryRunUsage;
            result = WaitWithConsoleCancellation(dryRunHasWait, token =>
            {
                var enqueued = JobCommands.EnqueueDryRun(
                    new EnqueueDryRunRequest(dryRunProject, CliProductVersion(), dryRunProposalId,
                        dryRunHasWait && dryRunParsed.GetFlag("no-background")));
                if (!enqueued.Succeeded) return RenderCommand(enqueued, successAsJson: false);
                if (!dryRunHasWait)
                {
                    startRunner(dryRunProject, Warn);
                    return RenderCommand(enqueued, successAsJson: false);
                }
                var dryRunJobId = enqueued.Value!.JobId;
                var warnings = RunnerWarnings.Once(Warn);
                var waited = JobCommands.WaitForDryRun(
                    new WaitForDryRunRequest(dryRunProject, CliProductVersion(), dryRunProposalId, dryRunJobId,
                        dryRunWaitTimeout, waitForTerminal), token,
                    wakeRunner: () => startRunner(dryRunProject, warnings), reportStall: Progress,
                    wakeImmediately: true);
                return RenderCommand(WriteDryRunEffectsArtifact(waited, dryRunProject, dryRunJobId),
                    includeEffects: dryRunHasWait && dryRunParsed.GetFlag("effects"));
            });
            break;

        case "trial":
            const string TrialUsage = "Usage: motif trial --project <fwdata> <proposalId> [--scope auto|affected|all] [--max-words <N|all>] [--max-seconds <seconds>] [--wait] [--no-background] [--expect-loss <file>] [--expect-gold-doubled <file>] [--expect-capped <file>] [--expect-gain <file>] [--cost-top <n>] [--json]";
            var trialHasWait = rest.TakeWhile(token => token != "--").Contains("--wait", StringComparer.Ordinal);
            var trialParsed = CliOptionParser.Parse(
                SyntaxFor(trialHasWait ? "trial --wait" : "trial"), rest, enforceGroups: false);
            if (!trialParsed.Ok)
                return Usage(TrialUsage, asJson);
            var trialProject = trialParsed.GetValue("project")!;
            var trialProposalId = trialParsed.Positionals[0];
            if (trialParsed.TryGetValue("scope", out var trialScope) && !SIL.Motif.Contract.Responses.TrialUniverse.Scopes.Contains(trialScope))
                return Usage("--scope takes 'auto' (the default: screen for the words the Proposal can change when that pays), " +
                    "'affected' (always screen) or 'all' (every word of the Texts and the corpus). " + TrialUsage, asJson);
            string? trialMaxWords = null;
            if (trialParsed.TryGetValue("max-words", out var trialMaxWordsRaw))
            {
                try { _ = MaxWordsLimit.Parse(trialMaxWordsRaw); }
                catch (Exception exception) when (exception is FormatException or ArgumentException)
                {
                    return Usage(TrialUsage, asJson);
                }
                trialMaxWords = trialMaxWordsRaw;
            }
            int? trialBudgetSeconds = null;
            if (trialParsed.TryGetValue("max-seconds", out var trialBudgetRaw))
            {
                if (!int.TryParse(trialBudgetRaw, out var parsedBudget) || parsedBudget is < 60 or > 4294967)
                    return Usage(TrialUsage, asJson);
                trialBudgetSeconds = parsedBudget;
            }
            if (!TrialCostCli.TryRead(trialParsed.GetValue("cost-top"), out var trialCostTop))
                return Usage(TrialCostCli.Problem, asJson);
            IReadOnlyList<string>? expectedLosses = null;
            if (trialParsed.TryGetValue("expect-loss", out var expectLossPath))
            {
                if (!trialHasWait)
                    return Usage("--expect-loss needs --wait: the gate is read when the Trial completes.", asJson);
                if (GuardInputRead(expectLossPath, trialProject, "expect-loss") is { } lossRefused)
                {
                    result = RenderCommand(CommandOutcome<object>.Refused(lossRefused));
                    break;
                }
                var expectedList = DeclaredReadingChanges.ReadWordList(expectLossPath);
                if (!expectedList.Succeeded)
                {
                    result = RenderCommand(expectedList);
                    break;
                }
                expectedLosses = expectedList.Value!;
            }
            IReadOnlyList<string>? expectedGoldDoubled = null;
            if (trialParsed.TryGetValue("expect-gold-doubled", out var goldDoubledPath))
            {
                if (!trialHasWait)
                    return Usage("--expect-gold-doubled needs --wait: the gate is read when the Trial completes.", asJson);
                if (GuardInputRead(goldDoubledPath, trialProject, "expect-gold-doubled") is { } doubledRefused)
                {
                    result = RenderCommand(CommandOutcome<object>.Refused(doubledRefused));
                    break;
                }
                var (goldDoubledLines, goldDoubledProblem) = DeclaredReadingChanges.ReadGoldDoubled(goldDoubledPath);
                if (goldDoubledLines is null) return Usage(goldDoubledProblem!, asJson);
                expectedGoldDoubled = goldDoubledLines;
            }
            IReadOnlyList<string>? expectedOpen = null;
            if (trialParsed.TryGetValue("expect-open", out var openPath))
            {
                if (!trialHasWait)
                    return Usage("--expect-open needs --wait: the gate is read when the Trial completes.", asJson);
                if (GuardInputRead(openPath, trialProject, "expect-open") is { } openRefused)
                {
                    result = RenderCommand(CommandOutcome<object>.Refused(openRefused));
                    break;
                }
                var (openLines, openProblem) = DeclaredReadingChanges.ReadOpen(openPath);
                if (openLines is null) return Usage(openProblem!, asJson);
                expectedOpen = openLines;
            }
            var expectedWork = trialParsed.GetValue("expect-work");
            if (expectedWork is not null && !trialHasWait)
                return Usage("--expect-work needs --wait: the gate is read when the Trial completes.", asJson);
            if (TrialGateEvaluation.WorkReasonProblem(expectedWork) is { } reasonProblem)
                return Usage(reasonProblem, asJson);
            IReadOnlyList<string>? expectedCapped = null;
            if (trialParsed.TryGetValue("expect-capped", out var expectCappedPath))
            {
                if (!trialHasWait)
                    return Usage("--expect-capped needs --wait: the gate is read when the Trial completes.", asJson);
                if (GuardInputRead(expectCappedPath, trialProject, "expect-capped") is { } cappedRefused)
                {
                    result = RenderCommand(CommandOutcome<object>.Refused(cappedRefused));
                    break;
                }
                var cappedList = DeclaredReadingChanges.ReadWordList(expectCappedPath);
                if (!cappedList.Succeeded)
                {
                    result = RenderCommand(cappedList);
                    break;
                }
                expectedCapped = cappedList.Value!;
            }
            IReadOnlyList<string>? expectedGain = null;
            if (trialParsed.TryGetValue("expect-gain", out var expectGainPath))
            {
                if (!trialHasWait)
                    return Usage("--expect-gain needs --wait: the targets are reported when the Trial completes.", asJson);
                if (GuardInputRead(expectGainPath, trialProject, "expect-gain") is { } gainRefused)
                {
                    result = RenderCommand(CommandOutcome<object>.Refused(gainRefused));
                    break;
                }
                var gainList = DeclaredReadingChanges.ReadWordList(expectGainPath);
                if (!gainList.Succeeded)
                {
                    result = RenderCommand(gainList);
                    break;
                }
                expectedGain = gainList.Value!;
            }
            if (trialParsed.GetFlag("no-background") && !trialHasWait)
                return Usage("--no-background needs --wait: the Trial is the foreground work, and the command " +
                    "returns only once it has ended.", asJson);
            var trialWaitTimeout = JobCommands.DefaultWaitTimeout;
            if (trialHasWait && ParseWaitTimeoutValue(trialParsed.GetValue("wait-timeout-ms"),
                "Usage: motif trial --project <fwdata> <proposalId> [--scope auto|affected|all] [--max-words <N|all>] " +
                "--wait [--max-seconds <seconds>] [--wait-terminal] [--wait-timeout-ms <ms>] [--no-background] [--expect-loss <file>] [--expect-gold-doubled <file>] [--expect-capped <file>] [--expect-gain <file>] [--expect-open <file>] [--expect-work <reason>] [--cost-top <n>] [--verbose] [--json]", asJson, out trialWaitTimeout) is { } trialUsage)
                return trialUsage;
            var trialResultExit = 0;
            var trialWarnings = RunnerWarnings.Once(Warn);
            result = RunWithConsoleCancellation(cancellationToken =>
            {
                using var slotWait = SIL.Motif.Host.PanGloss.PanGlossSlotWait.Begin("trial before-assess", trialProject,
                    trialHasWait && trialParsed.HasOption("wait-timeout-ms") ? trialWaitTimeout : null);
                var queued = TrialWorkflow.Enqueue(
                    new EnqueueTrialRequest(
                        trialProject, CliProductVersion(), trialProposalId, trialParsed.GetValue("scope"),
                        NoBackground: trialHasWait && trialParsed.GetFlag("no-background"))
                    { BudgetSeconds = trialBudgetSeconds, MaxWords = trialMaxWords, ExpectedLosses = expectedLosses, ExpectedGoldDoubled = expectedGoldDoubled, ExpectedCapped = expectedCapped, ExpectedGain = expectedGain, ExpectedOpen = expectedOpen, ExpectedWork = expectedWork },
                    ResolveRoot(), null, BaselineMode.BestEffort, cancellationToken,
                    // A waiting Trial needs a runner; once admitted its cold start overlaps the pre-queue work.
                    onAdmitted: trialHasWait ? () => startRunner(trialProject, trialWarnings) : null,
                    onProgress: Progress);
                if (!queued.Succeeded)
                    return RenderCommand(CommandOutcome<JobEnqueuedResponse>.Refused(queued.Refusal!), successAsJson: false);
                if (queued.Value!.AffectedNote is { } affectedNote)
                    Note(affectedNote);
                if (queued.Value!.BaselineWarning is { } reason)
                    Warn(
                        "warning: the Trial has no Baseline Assessment, so `difference produce` will refuse it: " + reason);
                if (queued.Value!.ParserWarning is { } parserWarning)
                    Warn("warning: " + parserWarning);
                if (!trialHasWait)
                {
                    startRunner(trialProject, Warn);
                    return RenderCommand(CommandOutcome<JobEnqueuedResponse>.Success(queued.Value.Job), successAsJson: false);
                }
                var trialJobId = queued.Value.Job.JobId;
                var waited = JobCommands.WaitForJob(
                    new WaitForJobRequest(trialProject, trialJobId, CliProductVersion(), trialWaitTimeout, waitForTerminal),
                    () => startRunner(trialProject, trialWarnings), Progress, cancellationToken,
                    trialProposal: trialProposalId, wakeImmediately: true);
                if (waited.Value is { Status: SIL.Motif.Contract.Jobs.JobStatus.Completed })
                {
                    var reportStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                    var trialReview = TrialReviewReads.ReadJobAfterWait(
                        trialProject, CliProductVersion(), trialProposalId, trialJobId, trialWaitTimeout, cancellationToken,
                        reportWait: trialParsed.HasOption("wait-timeout-ms") && !waitForTerminal ? trialWaitTimeout : null,
                        onProgress: Progress);
                    var shownReview = TrialCostCli.Apply(trialReview, trialCostTop);
                    if (asJson) shownReview = ProposalTrialReads.WithAlerts(trialProject, shownReview);
                    var rendered = RenderCommand(shownReview);
                    if (trialParsed.GetFlag("verbose"))
                        WriteTrialPhases(trialProject, trialProposalId, trialJobId, System.Diagnostics.Stopwatch.GetElapsedTime(reportStarted));
                    if (rendered.ExitCode == 0 && trialReview.Value is AvailableTrialResult { Gate: { } gate } &&
                        gate.State != TrialGateState.Green)
                    {
                        Fail("error: " + gate.Reason);
                        trialResultExit = TrialGateExitCode(gate);
                    }
                    return rendered;
                }
                if (waited.Value is { } trialEnded && TrialReviewReads.UnfinishedReason(trialEnded) is { } unfinished)
                {
                    Fail("error: " + unfinished);
                    trialResultExit = FailureEnvelope.ExitCodeFor(FailureReason.Refused);
                }
                return RenderCommand(waited);
            });
            if (trialResultExit != 0)
            {
                result = StoreUpgradeReport.Apply(storeUpgrades.Notices, result, asJson);
                var pickedTrial = Picked(result);
                output.Write(pickedTrial.Output);
                return pickRefused ? pickedTrial.ExitCode : trialResultExit;
            }
            break;

        case "apply":
            if (flags.ContainsKey("receipt") && (flags["receipt"] is "true" or "" || flags.ContainsKey("all-pending")))
                return Usage("--receipt <file> names a Trial receipt and applies to 'apply --proposal' only.", asJson);
            var applyAllPending = rest.TakeWhile(token => token != "--").Contains("--all-pending", StringComparer.Ordinal);
            var applyHasProposal = rest.TakeWhile(token => token != "--").Contains("--proposal", StringComparer.Ordinal);
            if (applyAllPending || applyHasProposal)
            {
                var applySyntaxName = applyAllPending ? "apply --all-pending" : "apply --proposal";
                var applyParsed = CliOptionParser.Parse(SyntaxFor(applySyntaxName), rest, enforceGroups: false);
                var applyAttribution = ApplyAttributionFromFlags(flags);
                var applyNoBackground = applyParsed.GetFlag("no-background");
                if (ApplyAttributionCheck.Refusal(actor, applyAttribution, applyParsed.GetFlag("force")) is { } applyAttributionRefusal)
                {
                    result = RenderProposal(CommandOutcome<ApplyPendingResult>.Refused(applyAttributionRefusal));
                    break;
                }
                if (applyParsed.TryGetValue("receipt", out var receiptFlag))
                    applyAttribution = applyAttribution with { ReceiptPath = receiptFlag };
                TimeSpan? applyLockWait = null;
                if (applyParsed.TryGetValue("lock-wait-timeout-ms", out var lockWaitText))
                {
                    if (!int.TryParse(lockWaitText, NumberStyles.None, CultureInfo.InvariantCulture, out var lockWaitMs))
                        return Usage("--lock-wait-timeout-ms takes a whole number of milliseconds. " + UsageLineFor("apply --proposal"), asJson);
                    applyLockWait = TimeSpan.FromMilliseconds(lockWaitMs);
                }
                if (applyAllPending)
                {
                    if (!applyParsed.Ok || flags.ContainsKey("user"))
                        return Usage(
                            "Usage: motif apply --all-pending --project <fwdata> [--revision <r>] " +
                            "[--autonomous] [--message <text>] [--note] [--lock-wait-timeout-ms <ms>] [--no-background] [--effects] [--json]", asJson);
                    var pendingApplyProject = applyParsed.GetValue("project")!;
                    var pendingRequest = new ApplyPendingRequest(pendingApplyProject,
                        DraftId: null, Revision: applyParsed.GetValue("revision"), Actor: actor,
                        Attribution: applyAttribution, NoBackground: applyNoBackground, LockWait: applyLockWait);
                    result = RunWithConsoleCancellation(cancellationToken => RenderProposal(
                        WriteApplyEffectsArtifact(PendingChangesWorkflow.Apply(pendingRequest, cancellationToken),
                            pendingApplyProject), includeEffects: applyParsed.GetFlag("effects")));
                    if (result.ExitCode == 0 && !applyNoBackground) startRunner(pendingApplyProject, Warn);
                    break;
                }
                if (applyParsed.GetFlag("no-trial") && applyParsed.GetFlag("force"))
                    return Usage("--no-trial applies the bound Dry Run with Readiness checked, and --force skips Readiness as well, so give one. " +
                        UsageLineFor("apply --proposal"), asJson);
                if (!applyParsed.Ok || flags.ContainsKey("user") ||
                    string.IsNullOrWhiteSpace(applyParsed.GetValue("proposal")))
                    return Usage(UsageLineFor("apply --proposal"), asJson);
                var proposalApplyProject = applyParsed.GetValue("project")!;
                var proposalRequest = new ApplyProposalRequest(proposalApplyProject, applyParsed.GetValue("proposal")!,
                    applyParsed.GetValue("revision"), actor, applyAttribution, applyNoBackground,
                    Force: applyParsed.GetFlag("force"), NoTrial: applyParsed.GetFlag("no-trial"), LockWait: applyLockWait);
                result = RunWithConsoleCancellation(cancellationToken => RenderProposal(
                    WriteApplyEffectsArtifact(PendingChangesWorkflow.Apply(proposalRequest, cancellationToken),
                        proposalApplyProject), includeEffects: applyParsed.GetFlag("effects")));
                if (result.ExitCode == 0 && !applyNoBackground) startRunner(proposalApplyProject, Warn);
                break;
            }
            return Usage(UsageLineFor("apply --proposal"), asJson);

        case "log":
            var logParsed = CliOptionParser.Parse(SyntaxFor("log"), rest, enforceGroups: false);
            if (!logParsed.Ok)
                return Usage(UsageLineFor("log"), asJson);
            int? logLimit = null;
            if (logParsed.HasOption("limit"))
            {
                if (!PagingFlags.TryLimit(logParsed.GetValue("limit"), 0, out var logLimitNumber))
                    return PagingUsage(PagingFlags.LimitMessage);
                logLimit = logLimitNumber;
            }
            var logNextFlags = flags.Where(flag => flag.Key is not ("out" or "force")).ToDictionary(flag => flag.Key, flag => flag.Value);
            result = RenderProposal(ProposalCommands.Log(new LogRequest(logParsed.GetValue("project")!, logLimit,
                logParsed.GetValue("cursor"), logParsed.GetValue("out"), logParsed.GetFlag("force"),
                next => PagingFlags.NextCommand("log", [], logNextFlags, next, logLimit)), actor));
            break;

        case "evidence":
            if (positionals.Count >= 1 && positionals[0] == "show")
            {
                var evidenceShowParsed = CliOptionParser.Parse(SyntaxFor("evidence show"), rest, commandWordCount: 1);
                if (!evidenceShowParsed.Ok)
                    return Usage(UsageLineFor("evidence show"), asJson);
                if (!PagingFlags.TryOptionalLimit(evidenceShowParsed.GetValue("limit"), out var evidenceShowLimit))
                    return PagingUsage(PagingFlags.LimitMessage);
                result = RenderProposal(ProposalCommands.EvidenceShow(
                    new EvidenceShowRequest(evidenceShowParsed.GetValue("project")!, CliProductVersion(),
                        evidenceShowParsed.Positionals[0], evidenceShowLimit, evidenceShowParsed.GetValue("cursor"))));
                break;
            }
            if (positionals is ["list"])
            {
                var evidenceListParsed = CliOptionParser.Parse(SyntaxFor("evidence list"), rest, commandWordCount: 1);
                if (!evidenceListParsed.Ok)
                    return Usage(UsageLineFor("evidence list"), asJson);
                int? evidenceLimit = null;
                if (evidenceListParsed.HasOption("limit"))
                {
                    if (!PagingFlags.TryLimit(evidenceListParsed.GetValue("limit"), 0, out var evidenceLimitNumber))
                        return PagingUsage(PagingFlags.LimitMessage);
                    evidenceLimit = evidenceLimitNumber;
                }
                result = RenderProposal(ProposalCommands.EvidenceList(new EvidenceListRequest(
                    evidenceListParsed.GetValue("project")!, CliProductVersion(), evidenceListParsed.GetValue("tier"),
                    evidenceListParsed.GetValue("cursor"), evidenceLimit)));
                break;
            }
            if (positionals is ["export"])
            {
                var evidenceExportParsed = CliOptionParser.Parse(SyntaxFor("evidence export"), rest, commandWordCount: 1);
                if (!evidenceExportParsed.Ok ||
                    evidenceExportParsed.TryGetValue("out", out var exportOutText) && exportOutText.Length == 0)
                    return Usage(UsageLineFor("evidence export"), asJson);
                if (!PagingFlags.TryLimit(evidenceExportParsed.GetValue("limit"), EvidenceExportCli.DefaultPageSize, out var exportPageSize) ||
                    exportPageSize is < 1 or > 500)
                    return PagingUsage("The limit must be a whole number from 1 to 500.");
                alreadyRendered = true;
                result = EvidenceExportCli.Run(evidenceExportParsed.GetValue("project")!, CliProductVersion(),
                    evidenceExportParsed.GetValue("tier"), exportPageSize, evidenceExportParsed.GetValue("out"),
                    output, asJson, actor);
                break;
            }
            return Usage(UsageLineFor("evidence show"), asJson);

        case "config":
            if (positionals.Count == 0)
                return Usage(ConfigUsage(), asJson);
            switch (positionals[0])
            {
                case "show":
                    var configParsed = CliOptionParser.Parse(SyntaxFor("config show"), rest, commandWordCount: 1);
                    if (!configParsed.Ok)
                        return Usage(ConfigUsage(), asJson);
                    result = RenderCommand(
                        ConfigCommands.Show(new ShowConfigRequest(configParsed.GetValue("project")!, CliProductVersion())));
                    break;

                default:
                    return Usage(ConfigUsage(), asJson);
            }
            break;

        case "id":
            if (positionals.Count < 1 || positionals[0] != "convert")
                return Usage(UsageLineFor("id convert"), asJson);
            var idParsed = CliOptionParser.Parse(SyntaxFor("id convert"), rest, commandWordCount: 1);
            if (!idParsed.Ok)
                return Usage(UsageLineFor("id convert"), asJson);
            var idConverted = IdConvertCommand.Convert(new IdConvertRequest(idParsed.Positionals.ToArray()));
            result = RenderCommand(idConverted);
            // An argument that is not an id fails the call, but every other argument has already printed.
            if (result.ExitCode == 0 && idConverted.Value!.HasInvalid)
            {
                output.Write(result.Output);
                return FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument);
            }
            break;

        case "report":
            if (rest.TakeWhile(token => token != "--").Contains("--list-kinds", StringComparer.Ordinal))
            {
                var listKindsParsed = CliOptionParser.Parse(SyntaxFor("report --list-kinds"), rest);
                if (!listKindsParsed.Ok)
                    return Usage(ReportUsage(), asJson);
                result = RenderCommand(ReportCommands.ListKinds(new ListReportKindsRequest()));
                break;
            }
            var produceReportParsed = CliOptionParser.Parse(SyntaxFor("report"), rest, enforceGroups: false);
            if (!produceReportParsed.Ok)
                return Usage(ReportUsage(), asJson);
            result = RenderCommand(ReportCommands.Produce(new ProduceReportRequest(
                produceReportParsed.GetValue("project")!, CliProductVersion(), produceReportParsed.GetValue("assessment")!,
                produceReportParsed.GetValue("kind")!, produceReportParsed.GetValue("word"), produceReportParsed.GetValue("text"),
                produceReportParsed.GetValue("out"), produceReportParsed.GetFlag("force")), actor));
            break;

        case "parsimony":
            if (flags.GetValueOrDefault("out") is "true" or "")
                return Usage("--out needs a file path.", asJson);
            if (flags.ContainsKey("rule-attempts"))
            {
                var ruleAttemptsParsed = CliOptionParser.Parse(SyntaxFor("parsimony --rule-attempts"), rest);
                if (!ruleAttemptsParsed.Ok)
                    return Usage(UsageLineFor("parsimony --rule-attempts"), asJson);
                var attemptProject = ruleAttemptsParsed.GetValue("project")!;
                var attemptPlan = ruleAttemptsParsed.GetValue("plan")!;
                if (GuardInputRead(attemptPlan, attemptProject, "plan") is { } planRefused)
                {
                    result = RenderCommand(CommandOutcome<object>.Refused(planRefused));
                    break;
                }
                if (!File.Exists(attemptPlan))
                    return Usage($"The --plan file '{attemptPlan}' does not exist.", asJson);
                result = RenderCommand(RuleAttemptCommands.Check(
                    new CheckRuleAttemptsRequest(attemptProject, CliProductVersion(), File.ReadAllText(attemptPlan))));
                break;
            }
            if (positionals.Count == 2 && positionals[0] == "revise")
            {
                const string reviseCommandName = "parsimony revise";
                var reviseParsed = CliOptionParser.Parse(SyntaxFor(reviseCommandName), rest, commandWordCount: 1, enforceGroups: false);
                if (!reviseParsed.Ok)
                    return Usage(UsageLineFor(reviseCommandName), asJson);
                JsonNode? heads;
                try { heads = JsonNode.Parse(reviseParsed.GetValue("expected-heads")!); }
                catch (JsonException) { return Usage(UsageLineFor(reviseCommandName), asJson); }
                if (heads is not JsonArray) return Usage(UsageLineFor(reviseCommandName), asJson);
                var intent = new JsonObject
                {
                    ["recordId"] = reviseParsed.Positionals[0],
                    ["expectedHeads"] = heads,
                    ["disposition"] = reviseParsed.GetValue("disposition")!,
                };
                if (reviseParsed.TryGetValue("reason", out var reviseReason)) intent["reason"] = reviseReason;
                if (reviseParsed.GetFlag("clear-reason")) intent["clearReason"] = true;
                if (reviseParsed.TryGetValue("question", out var reviseQuestion)) intent["question"] = reviseQuestion;
                result = RenderProposal(ParsimonyCommands.ReviseDisposition(
                    new ReviseParsimonyDispositionRequest(reviseParsed.GetValue("project")!, CliProductVersion(),
                        reviseParsed.GetValue("draft")!, intent.ToJsonString()), actor));
                break;
            }
            if (positionals.Count == 2 && positionals[0] == "retract")
            {
                const string retractCommandName = "parsimony retract";
                var retractParsed = CliOptionParser.Parse(SyntaxFor(retractCommandName), rest, commandWordCount: 1);
                if (!retractParsed.Ok)
                    return Usage(UsageLineFor(retractCommandName), asJson);
                JsonNode? heads;
                try { heads = JsonNode.Parse(retractParsed.GetValue("expected-heads")!); }
                catch (JsonException) { return Usage(UsageLineFor(retractCommandName), asJson); }
                if (heads is not JsonArray) return Usage(UsageLineFor(retractCommandName), asJson);
                var intent = new JsonObject
                {
                    ["recordId"] = retractParsed.Positionals[0],
                    ["expectedHeads"] = heads,
                };
                result = RenderProposal(ParsimonyCommands.RetractDisposition(
                    new RetractParsimonyDispositionRequest(retractParsed.GetValue("project")!, CliProductVersion(),
                        retractParsed.GetValue("draft")!, intent.ToJsonString()), actor));
                break;
            }
            if (positionals.SequenceEqual(new[] { "expectations" }))
            {
                var expectationsParsed = CliOptionParser.Parse(
                    SyntaxFor("parsimony expectations"), rest, commandWordCount: 1, enforceGroups: false);
                if (!expectationsParsed.Ok)
                    return Usage(UsageLineFor("parsimony expectations"), asJson);
                int? expectationLimit = null;
                if (expectationsParsed.HasOption("limit"))
                {
                    if (!PagingFlags.TryLimit(expectationsParsed.GetValue("limit"), 0, out var expectationLimitNumber))
                        return PagingUsage(PagingFlags.LimitMessage);
                    expectationLimit = expectationLimitNumber;
                }
                var expectationNextFlags = flags.Where(flag => flag.Key is not ("out" or "force")).ToDictionary(flag => flag.Key, flag => flag.Value);
                result = RenderCommand(ParsimonyCommands.ReadExpectations(
                    new ReadParsimonyExpectationsRequest(expectationsParsed.GetValue("project")!, CliProductVersion(), expectationLimit,
                        expectationsParsed.GetValue("cursor"), expectationsParsed.GetValue("out"), expectationsParsed.GetFlag("force"),
                        next => PagingFlags.NextCommand("parsimony expectations", [], expectationNextFlags, next, expectationLimit)), actor));
                break;
            }
            if (positionals.Count == 2 && positionals[0] == "retirement-review")
            {
                var retirementParsed = CliOptionParser.Parse(SyntaxFor("parsimony retirement-review"), rest, commandWordCount: 1);
                if (!retirementParsed.Ok)
                    return Usage(UsageLineFor("parsimony retirement-review"), asJson);
                result = RenderCommand(ParsimonyCommands.ReadRetirementReview(
                    new ReadRetirementReviewRequest(retirementParsed.GetValue("project")!, CliProductVersion(), retirementParsed.Positionals[0])));
                break;
            }
            if (positionals.Count == 2 && positionals[0] == "negative" &&
                positionals[1] is "confirm" or "retract")
            {
                var retract = positionals[1] == "retract";
                var negativeCommandName = retract ? "parsimony negative retract" : "parsimony negative confirm";
                var negativeParsed = CliOptionParser.Parse(SyntaxFor(negativeCommandName), rest, commandWordCount: 2);
                if (!negativeParsed.Ok)
                    return Usage(UsageLineFor(negativeCommandName), asJson);
                result = RenderProposal(retract
                    ? ParsimonyCommands.RetractReviewedNegative(new RetractReviewedNegativeRequest(
                        negativeParsed.GetValue("project")!, CliProductVersion(), negativeParsed.GetValue("draft")!,
                        negativeParsed.GetValue("intent")!, negativeParsed.GetValue("confirm")!), actor)
                    : ParsimonyCommands.ConfirmReviewedNegative(new ConfirmReviewedNegativeRequest(
                        negativeParsed.GetValue("project")!, CliProductVersion(), negativeParsed.GetValue("draft")!,
                        negativeParsed.GetValue("intent")!, negativeParsed.GetValue("confirm")!), actor));
                break;
            }
            if (positionals.FirstOrDefault() == "record-types")
            {
                var recordTypesParsed = CliOptionParser.Parse(SyntaxFor("parsimony record-types"), rest, commandWordCount: 1);
                if (!recordTypesParsed.Ok)
                    return Usage(UsageLineFor("parsimony record-types"), asJson);
                result = RenderCommand(ParsimonyCommands.ListNotebookRecordTypes(
                    new ListNotebookRecordTypesRequest(recordTypesParsed.GetValue("project")!, CliProductVersion())));
                break;
            }
            if (positionals.FirstOrDefault() == "dispose")
            {
                var disposeParsed = CliOptionParser.Parse(SyntaxFor("parsimony dispose"), rest, commandWordCount: 1);
                if (!disposeParsed.Ok)
                    return Usage(UsageLineFor("parsimony dispose"), asJson);
                result = RenderProposal(ParsimonyCommands.RecordDisposition(
                    new RecordParsimonyDispositionFromFindingRequest(
                        disposeParsed.GetValue("project")!, CliProductVersion(), disposeParsed.GetValue("report")!,
                        disposeParsed.GetValue("finding")!, disposeParsed.GetValue("disposition")!,
                        disposeParsed.GetValue("record-type")!, disposeParsed.GetValue("draft")!,
                        disposeParsed.GetValue("reason"), disposeParsed.GetValue("question")), actor));
                break;
            }
            if (flags.ContainsKey("dry-run"))
            {
                var candidateHasWait = rest.TakeWhile(token => token != "--").Contains("--wait", StringComparer.Ordinal);
                var candidateParsed = CliOptionParser.Parse(
                    SyntaxFor(candidateHasWait ? "parsimony --dry-run --wait" : "parsimony --dry-run"), rest);
                if (!candidateParsed.Ok)
                    return Usage("Usage: motif parsimony --project <fwdata> --dry-run <job-id> " +
                        "[--measure <measure-id>] [--evidence-scope project-approved|default-selection] " +
                        "[--assessment <Coverage-id> ...] [--wait] [--wait-timeout-ms <ms>] [--json]", asJson);
                var candidateProject = candidateParsed.GetValue("project")!;
                var candidateDryRunJobId = candidateParsed.GetValue("dry-run")!;
                var candidateScope = candidateParsed.GetValue("evidence-scope") switch
                {
                    null or "project-approved" => ParsimonyEvidenceScopeKind.ProjectApproved,
                    "default-selection" => ParsimonyEvidenceScopeKind.DefaultSelection,
                    _ => (ParsimonyEvidenceScopeKind?)null,
                };
                if (candidateScope is null)
                    return Usage("--evidence-scope must be 'default-selection' or 'project-approved'.", asJson);
                var candidateTimeout = JobCommands.DefaultWaitTimeout;
                if (candidateHasWait && ParseWaitTimeoutValue(candidateParsed.GetValue("wait-timeout-ms"),
                    "Usage: motif parsimony --project <fwdata> --dry-run <job-id> --wait " +
                    "[--measure <measure-id>] [--evidence-scope project-approved|default-selection] " +
                    "[--wait-timeout-ms <ms>] [--json]", asJson, out candidateTimeout) is { } candidateUsage)
                    return candidateUsage;
                var queuedCandidate = ParsimonyCommands.EnqueueCandidate(new EnqueueParsimonyCandidateRequest(
                    candidateProject, CliProductVersion(), candidateDryRunJobId,
                    candidateParsed.GetValue("measure") ?? "P-adhoc-duplicate", candidateScope.Value,
                    CleanRepeatedValues(candidateParsed.GetValues("assessment"))), SIL.Motif.Host.Parser.PanGlossExecutable.TryLocate());
                result = RenderCommand(queuedCandidate);
                if (queuedCandidate.Succeeded)
                {
                    startRunner(candidateProject, Warn);
                    if (candidateHasWait)
                    {
                        var candidateWakeWarnings = RunnerWarnings.Once(Warn);
                        result = RunWithConsoleCancellation(cancellationToken => RenderCommand(
                            ParsimonyCommands.WaitCandidate(new WaitForParsimonyCandidateRequest(candidateProject,
                                CliProductVersion(), queuedCandidate.Value!.JobId, candidateTimeout),
                                cancellationToken, () => startRunner(candidateProject, candidateWakeWarnings))));
                    }
                }
                break;
            }
            if (positionals.FirstOrDefault() == "status")
            {
                var statusParsed = CliOptionParser.Parse(SyntaxFor("parsimony status"), rest, commandWordCount: 1);
                if (!statusParsed.Ok)
                    return Usage("Usage: motif " + UsageLineFor("parsimony status"), asJson);
                result = RenderCommand(ProposalParsimonyStatusCommand.Read(new ReadProposalParsimonyStatusRequest(
                    statusParsed.GetValue("project")!, CliProductVersion(), statusParsed.GetValue("proposal")!),
                    SIL.Motif.Host.Parser.PanGlossExecutable.TryLocate()));
                break;
            }
            if (positionals.FirstOrDefault() == "measures")
            {
                var measuresParsed = CliOptionParser.Parse(
                    SyntaxFor("parsimony measures"), rest, commandWordCount: 1, enforceGroups: false);
                if (!measuresParsed.Ok)
                    return Usage(UsageLineFor("parsimony measures"), asJson);
                int? measureLimit = null;
                if (measuresParsed.HasOption("limit"))
                {
                    if (!PagingFlags.TryLimit(measuresParsed.GetValue("limit"), 0, out var measureLimitNumber))
                        return PagingUsage(PagingFlags.LimitMessage);
                    measureLimit = measureLimitNumber;
                }
                var measureNextFlags = flags.Where(flag => flag.Key is not ("out" or "force")).ToDictionary(flag => flag.Key, flag => flag.Value);
                result = RenderCommand(ParsimonyMeasuresCommand.Measures(new ListParsimonyMeasuresRequest(
                    measuresParsed.GetValue("project")!, CliProductVersion(), measureLimit,
                    measuresParsed.GetValue("cursor"), measuresParsed.GetValue("out"), measuresParsed.GetFlag("force"),
                    next => PagingFlags.NextCommand("parsimony measures", [], measureNextFlags, next, measureLimit)), actor));
                break;
            }
            if (flags.ContainsKey("group") && !flags.ContainsKey("dry-run"))
            {
                const string groupUsage = "Usage: motif parsimony --project <fwdata> --group grammar|text|all " +
                    "[--measure <measure-id>] [--assessment <Coverage-id> ...] [--wait-timeout-ms <ms>] [--json]";
                if (positionals.Count == 0 && flags.ContainsKey("project") && flags.ContainsKey("evidence-scope"))
                    return Usage("--evidence-scope is not used with --group; the group names its own evidence. " +
                        groupUsage, asJson);
                var groupParsed = CliOptionParser.Parse(SyntaxFor("parsimony --group"), rest, enforceGroups: false);
                if (!groupParsed.Ok)
                    return Usage(groupUsage, asJson);
                var groupProject = groupParsed.GetValue("project")!;
                var parsimonyGroup = groupParsed.GetValue("group")!;
                var groupTimeout = JobCommands.DefaultWaitTimeout;
                if (ParsimonyOutRefusal(groupParsed.GetValue("out"), groupParsed.GetFlag("force"), groupProject, actor) is { } groupOutRefusal)
                {
                    result = RenderCommand(CommandOutcome<ParsimonyReportSetResponse>.Refused(groupOutRefusal));
                    break;
                }
                if (groupParsed.HasOption("wait-timeout-ms") &&
                    ParseWaitTimeoutValue(groupParsed.GetValue("wait-timeout-ms"), groupUsage, asJson, out groupTimeout) is { } groupWaitUsage)
                    return groupWaitUsage;
                var enqueuedGroup = ParsimonyCommands.EnqueueGroup(new EnqueueParsimonyGroupRequest(groupProject,
                    CliProductVersion(), parsimonyGroup, groupParsed.GetValue("measure"),
                    CleanRepeatedValues(groupParsed.GetValues("assessment"))), SIL.Motif.Host.Parser.PanGlossExecutable.TryLocate());
                result = RenderCommand(enqueuedGroup);
                if (enqueuedGroup.Succeeded)
                {
                    startRunner(groupProject, Warn);
                    var groupJobId = enqueuedGroup.Value!.JobId;
                    var groupWarnings = RunnerWarnings.Once(Warn);
                    result = RunWithConsoleCancellation(cancellationToken => RenderCommand(ParsimonyReportBudget.Deliver(
                        ParsimonyCommands.WaitAll(new WaitForParsimonyReportSetRequest(groupProject, CliProductVersion(),
                            groupJobId, groupTimeout), cancellationToken, () => startRunner(groupProject, groupWarnings)),
                        groupParsed.GetValue("out"), groupParsed.GetFlag("force"), groupProject, actor,
                        ParsimonyWholeReportStep(flags))));
                }
                break;
            }
            var parsimonyHasWait = rest.TakeWhile(token => token != "--").Contains("--wait", StringComparer.Ordinal);
            var parsimonyIsAll = flags.GetValueOrDefault("measure") == ParsimonyAdmission.AllMeasures;
            var parsimonyParsed = CliOptionParser.Parse(
                SyntaxFor(parsimonyHasWait ? (parsimonyIsAll ? "parsimony --measure all --wait" : "parsimony --wait") : "parsimony"),
                rest, enforceGroups: false);
            if (!parsimonyParsed.Ok)
            {
                if ((flags.ContainsKey("out") || flags.ContainsKey("force")) && !parsimonyHasWait)
                    return Usage("--out writes a finished Report, so it needs --wait or --group.", asJson);
                return Usage("Usage: motif parsimony --project <fwdata> [--measure <measure-id>|all] [--group grammar|text|all] " +
                    "[--evidence-scope default-selection|project-approved] [--assessment <Coverage-id> ...] [--wait] " +
                    "[--wait-timeout-ms <ms>] [--json]", asJson);
            }
            var parsimonyProject = parsimonyParsed.GetValue("project")!;
            var evidenceScope = parsimonyParsed.GetValue("evidence-scope") switch
            {
                null or "default-selection" => ParsimonyEvidenceScopeKind.DefaultSelection,
                "project-approved" => ParsimonyEvidenceScopeKind.ProjectApproved,
                _ => (ParsimonyEvidenceScopeKind?)null,
            };
            if (evidenceScope is null)
                return Usage("--evidence-scope must be 'default-selection' or 'project-approved'.", asJson);
            if ((parsimonyParsed.HasOption("out") || parsimonyParsed.HasOption("force")) && !parsimonyHasWait)
                return Usage("--out writes a finished Report, so it needs --wait or --group.", asJson);
            if (ParsimonyOutRefusal(parsimonyParsed.GetValue("out"), parsimonyParsed.GetFlag("force"), parsimonyProject, actor) is { } outRefusal)
            {
                result = RenderCommand(CommandOutcome<ParsimonyReportResponse>.Refused(outRefusal));
                break;
            }
            var parsimonyWaitTimeout = JobCommands.DefaultWaitTimeout;
            if (parsimonyHasWait && ParseWaitTimeoutValue(parsimonyParsed.GetValue("wait-timeout-ms"),
                "Usage: motif parsimony --project <fwdata> [--measure <measure-id>] --wait " +
                "[--evidence-scope default-selection|project-approved] [--wait-timeout-ms <ms>] [--json]",
                asJson, out parsimonyWaitTimeout) is { } parsimonyUsage)
                return parsimonyUsage;
            var enqueuedParsimony = ParsimonyCommands.Enqueue(new EnqueueParsimonyReportRequest(
                parsimonyProject, CliProductVersion(), parsimonyParsed.GetValue("measure") ?? "P-adhoc-duplicate",
                evidenceScope.Value, CleanRepeatedValues(parsimonyParsed.GetValues("assessment"))), SIL.Motif.Host.Parser.PanGlossExecutable.TryLocate());
            result = RenderCommand(enqueuedParsimony);
            if (enqueuedParsimony.Succeeded)
            {
                startRunner(parsimonyProject, Warn);
                if (parsimonyHasWait)
                {
                    var parsimonyJobId = enqueuedParsimony.Value!.JobId;
                    var parsimonyWakeWarnings = RunnerWarnings.Once(Warn);
                    result = parsimonyParsed.GetValue("measure") == ParsimonyAdmission.AllMeasures
                        ? RunWithConsoleCancellation(cancellationToken =>
                        {
                            var waitedAll = ParsimonyCommands.WaitAll(
                                new WaitForParsimonyReportSetRequest(parsimonyProject, CliProductVersion(),
                                    parsimonyJobId, parsimonyWaitTimeout), cancellationToken,
                                () => startRunner(parsimonyProject, parsimonyWakeWarnings));
                            if (waitedAll.Succeeded && parsimonyParsed.TryGetValue("trend", out var trendPath))
                            {
                                // An append to an existing file counts as a replace.
                                var trendRefusal = OutFileGuard.Check(trendPath, true, parsimonyProject, actor);
                                if (trendRefusal is null)
                                {
                                    var trendRows = SweepTrend.Rows(DateOnly.FromDateTime(DateTime.UtcNow), waitedAll.Value!.Reports.SelectMany(report => report.MeasureRuns));
                                    var trendText = SweepTrend.Appended(File.Exists(trendPath) ? File.ReadAllText(trendPath) : null, trendRows);
                                    trendRefusal = OutFileGuard.WriteFile(trendPath, new UTF8Encoding(false).GetBytes(trendText), true, parsimonyProject, actor);
                                }
                                if (trendRefusal is not null) return RenderCommand(CommandOutcome<ParsimonyReportSetResponse>.Refused(trendRefusal));
                            }
                            return RenderCommand(ParsimonyReportBudget.Deliver(waitedAll, parsimonyParsed.GetValue("out"),
                                parsimonyParsed.GetFlag("force"), parsimonyProject, actor, ParsimonyWholeReportStep(flags)));
                        })
                        : RunWithConsoleCancellation(cancellationToken => RenderCommand(ParsimonyReportBudget.Deliver(
                            ParsimonyCommands.Wait(new WaitForParsimonyReportRequest(parsimonyProject, CliProductVersion(),
                                parsimonyJobId, parsimonyWaitTimeout), cancellationToken,
                                () => startRunner(parsimonyProject, parsimonyWakeWarnings)),
                            parsimonyParsed.GetValue("out"), parsimonyParsed.GetFlag("force"), parsimonyProject, actor,
                            ParsimonyWholeReportStep(flags))));
                }
            }
            break;

        case "baseline":
            if (positionals.Count == 0)
                return Usage(BaselineUsage(), asJson);
            switch (positionals[0])
            {
                case "capture":
                    var captureParsed = CliOptionParser.Parse(SyntaxFor("baseline capture"), rest, commandWordCount: 1);
                    if (!captureParsed.Ok || string.IsNullOrWhiteSpace(captureParsed.GetValue("project")))
                        return Usage(BaselineUsage(), asJson);
                    var captureProject = captureParsed.GetValue("project")!;
                    var captureNoBackground = captureParsed.GetFlag("no-background");
                    var captured = CaptureBaseline(captureProject, ResolveRoot(), captureNoBackground);
                    result = RenderCommand(captured);
                    if (result.ExitCode == 0 && !captureNoBackground)
                    {
                        _ = BaselineSummaryPrebuild.QueueAfterCapture(
                            captureProject, JobRunnerLaunchOptions.FromEnvironment().ParserPath);
                        if (BaselineSummaryPrebuild.NeedsRunner(captureProject, captured.Value!))
                            startRunner(captureProject, Warn);
                    }
                    break;

                default:
                    return Usage(BaselineUsage(), asJson);
            }
            break;

        case "overview":
            var overviewParsed = CliOptionParser.Parse(SyntaxFor("overview"), rest);
            if (!overviewParsed.Ok)
                return Usage(UsageLineFor("overview"), asJson);
            result = RenderCommand(OverviewCommand.Overview(new OverviewRequest(
                overviewParsed.GetValue("project")!, overviewParsed.GetValue("proposal"))));
            break;

        case "group":
        {
            var groupParsed = CliOptionParser.Parse(SyntaxFor("group"), rest, enforceGroups: false);
            if (!groupParsed.Ok || groupParsed.Positionals[0] is not ("suffix" or "prefix"))
                return Usage(UsageLineFor("group"), asJson);
            if (groupParsed.TryGetValue("format", out var groupFormat))
            {
                if (groupFormat is not ("table" or "json")) return Usage("--format must be table or json.", asJson);
                if (groupFormat == "json") asJson = true;
            }
            int? groupLimit = null;
            string? groupCursor = null;
            if (groupParsed.TryGetValue("limit", out var groupLimitText))
            {
                if (!int.TryParse(groupLimitText, NumberStyles.None, CultureInfo.InvariantCulture, out var limitNumber) || limitNumber < 1)
                    return PagingUsage(PagingFlags.LimitMessage);
                groupLimit = limitNumber;
            }
            if (groupParsed.TryGetValue("cursor", out var groupCursorText))
            {
                if (groupCursorText == "true" || !ResultPaging.TryOffset(groupCursorText, out _))
                    return PagingUsage(PagingFlags.CursorMessage);
                groupCursor = groupCursorText;
            }
            int? groupMinStem = null;
            if (groupParsed.TryGetValue("min-stem", out var groupMinStemText))
            {
                if (!int.TryParse(groupMinStemText, NumberStyles.None, CultureInfo.InvariantCulture, out var minStemNumber) || minStemNumber < 1)
                    return Usage("--min-stem must be a positive integer.", asJson);
                groupMinStem = minStemNumber;
            }
            result = RenderCommand(GroupQueryCommand.Run(new GroupRequest(groupParsed.GetValue("project")!,
                groupParsed.Positionals[0], groupParsed.GetValue("ending"), groupParsed.GetValue("start"),
                groupParsed.GetValue("pattern"), groupParsed.GetValue("parse-state"), groupLimit, groupCursor,
                groupParsed.GetValue("as-of"), groupParsed.GetValue("fold"), groupMinStem)));
            break;
        }

        case "workset":
        {
            if (positionals is not ["build"])
                return Usage(UsageLineFor("workset build"), asJson);
            var worksetParsed = CliOptionParser.Parse(SyntaxFor("workset build"), rest, commandWordCount: 1);
            if (!worksetParsed.Ok)
                return Usage(UsageLineFor("workset build"), asJson);
            var worksetProject = worksetParsed.GetValue("project")!;
            int? WorksetNumber(string name, out bool bad)
            {
                bad = false;
                if (!worksetParsed.TryGetValue(name, out var text)) return null;
                if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number)) return number;
                bad = true;
                return null;
            }
            var worksetMax = WorksetNumber("max", out var badMax);
            var worksetSanity = WorksetNumber("sanity", out var badSanity);
            long? worksetSeed = null;
            if (worksetParsed.TryGetValue("seed", out var worksetSeedText))
            {
                if (!long.TryParse(worksetSeedText, NumberStyles.None, CultureInfo.InvariantCulture, out var seedNumber))
                    return Usage("--seed must be a whole number.", asJson);
                worksetSeed = seedNumber;
            }
            if (badMax || badSanity)
                return Usage(UsageLineFor("workset build"), asJson);
            var worksetOut = worksetParsed.GetValue("out");
            if (worksetOut is not null && OutFileGuard.Check(worksetOut, true, worksetProject, actor) is { } worksetConfined)
            {
                result = RenderCommand(CommandOutcome<WorksetBuildResponse>.Refused(worksetConfined));
                break;
            }
            var worksetOutcome = WorksetBuildCommand.Run(new WorksetBuildRequest(worksetProject,
                worksetParsed.GetValue("hypothesis")!, worksetMax, worksetSanity, worksetSeed));
            if (worksetOutcome.Succeeded && worksetOut is not null)
            {
                try
                {
                    if (OutFileGuard.WriteFile(worksetOut, new UTF8Encoding(false).GetBytes(string.Concat(worksetOutcome.Value!.Words.Select(word => word + "\n"))), true, worksetProject, actor) is { } worksetBlocked)
                    {
                        result = RenderCommand(CommandOutcome<WorksetBuildResponse>.Refused(worksetBlocked));
                        break;
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    return Usage($"The --out '{worksetOut}' cannot be written: {exception.Message}", asJson);
                }
            }
            result = RenderCommand(worksetOutcome);
            break;
        }

        case "proposal":
            if (positionals.Count == 1 && positionals[0] == "review")
            {
                var reviewParsed = CliOptionParser.Parse(SyntaxFor("proposal review"), rest, commandWordCount: 1);
                if (!reviewParsed.Ok)
                    return Usage(UsageLineFor("proposal review"), asJson);
                result = RenderCommand(ProposalReview.Read(new ProposalReviewRequest(
                    reviewParsed.GetValue("project")!, reviewParsed.GetValue("proposal")), actor));
                break;
            }
            if (positionals.Count >= 1 && positionals[0] == "comment")
            {
                var commentSub = positionals.Count >= 2 ? positionals[1] : "";
                var commentUsage = commentSub is "add" or "edit" or "delete"
                    ? UsageLineFor("proposal comment " + commentSub)
                    : "proposal comment (add | edit | delete) <proposalId> ... --project <fwdata>";
                if (commentSub is not ("add" or "edit" or "delete"))
                    return Usage(commentUsage, asJson);
                var commentParsed = CliOptionParser.Parse(SyntaxFor("proposal comment " + commentSub), rest, commandWordCount: 2);
                if (!commentParsed.Ok)
                    return Usage(commentUsage, asJson);
                var commentProject = commentParsed.GetValue("project")!;
                var commentBody = commentParsed.GetValue("text") ?? "";
                if (commentParsed.GetValue("file") is { } commentFile)
                {
                    if (GuardInputRead(commentFile, commentProject, "file") is { } commentRefused)
                    {
                        result = RenderCommand(CommandOutcome<object>.Refused(commentRefused));
                        break;
                    }
                    if (!File.Exists(commentFile))
                        return Usage("The file '" + commentFile + "' does not exist. " + commentUsage, asJson);
                    commentBody = File.ReadAllText(commentFile);
                }
                if (commentSub == "add")
                {
                    result = RenderCommand(ProposalComments.Add(new AddCommentRequest(commentProject, CliProductVersion(),
                        commentParsed.Positionals[0], commentBody, commentParsed.GetValue("person") ?? Environment.UserName,
                        commentParsed.GetValue("author"))));
                    break;
                }
                if (!long.TryParse(commentParsed.Positionals[1], out var commentId))
                    return Usage(commentUsage, asJson);
                result = RenderCommand(commentSub == "edit"
                    ? ProposalComments.Edit(new EditCommentRequest(
                        commentProject, CliProductVersion(), commentParsed.Positionals[0], commentId, commentBody))
                    : ProposalComments.Delete(new DeleteCommentRequest(
                        commentProject, CliProductVersion(), commentParsed.Positionals[0], commentId)));
                break;
            }
            if (positionals.Count >= 2 && positionals[0] == "picture" && positionals[1] is "add" or "remove")
            {
                var pictureSub = positionals[1];
                var pictureUsage = UsageLineFor("proposal picture " + pictureSub);
                var pictureParsed = CliOptionParser.Parse(SyntaxFor("proposal picture " + pictureSub), rest, commandWordCount: 2);
                if (!pictureParsed.Ok)
                    return Usage(pictureUsage, asJson);
                var pictureProject = pictureParsed.GetValue("project")!;
                if (pictureSub == "add")
                {
                    var pictureFile = pictureParsed.GetValue("file")!;
                    if (GuardInputRead(pictureFile, pictureProject, "file") is { } pictureRefused)
                    {
                        result = RenderCommand(CommandOutcome<object>.Refused(pictureRefused));
                        break;
                    }
                    if (!File.Exists(pictureFile))
                        return Usage("The file '" + pictureFile + "' does not exist. " + pictureUsage, asJson);
                    long? pictureComment = null;
                    if (pictureParsed.GetValue("comment") is { } pictureCommentText)
                    {
                        if (!long.TryParse(pictureCommentText, out var parsedComment)) return Usage(pictureUsage, asJson);
                        pictureComment = parsedComment;
                    }
                    if (new FileInfo(pictureFile).Length > PictureScaler.MaxSourceBytes)
                        return Usage("This file is " + new FileInfo(pictureFile).Length + " bytes; Motif reads picture files up to " +
                            PictureScaler.MaxSourceBytes + " bytes. Reduce it and try again. " + pictureUsage, asJson);
                    result = RenderCommand(ProposalPictures.Add(new AddPictureRequest(pictureProject, CliProductVersion(),
                        pictureParsed.Positionals[0], File.ReadAllBytes(pictureFile), pictureComment,
                        pictureParsed.GetValue("caption"))));
                    break;
                }
                if (!long.TryParse(pictureParsed.Positionals[1], out var removePictureId))
                    return Usage(pictureUsage, asJson);
                result = RenderCommand(ProposalPictures.Remove(new RemovePictureRequest(
                    pictureProject, CliProductVersion(), pictureParsed.Positionals[0], removePictureId)));
                break;
            }
            if (positionals.Count >= 2 && positionals[0] == "picture")
            {
                var pictureUsage = positionals[1] == "show"
                    ? UsageLineFor("proposal picture show")
                    : "proposal picture (add | remove | show) <proposalId> ... --project <fwdata>";
                if (positionals[1] != "show")
                    return Usage(pictureUsage, asJson);
                var pictureShowParsed = CliOptionParser.Parse(SyntaxFor("proposal picture show"), rest, commandWordCount: 2);
                if (!pictureShowParsed.Ok)
                    return Usage(pictureUsage, asJson);
                long? showPictureId = null;
                if (pictureShowParsed.Positionals.Count == 2)
                {
                    if (!long.TryParse(pictureShowParsed.Positionals[1], out var parsedShow) || !pictureShowParsed.HasOption("out"))
                        return Usage(pictureUsage, asJson);
                    showPictureId = parsedShow;
                }
                else if (pictureShowParsed.Positionals.Count != 1 || pictureShowParsed.HasOption("out"))
                    return Usage(pictureUsage, asJson);
                var pictureProject = pictureShowParsed.GetValue("project")!;
                var pictureOut = pictureShowParsed.GetValue("out");
                if (pictureOut is not null &&
                    OutFileGuard.Check(pictureOut, true, pictureProject, actor) is { } pictureConfined)
                {
                    result = RenderCommand(CommandOutcome<ProposalPicturesResponse>.Refused(pictureConfined));
                    break;
                }
                var shown = ProposalPictures.Show(new ShowPicturesRequest(
                    pictureProject, CliProductVersion(), pictureShowParsed.Positionals[0], showPictureId));
                if (shown is { Succeeded: true, Value.DataBase64: { } shownData })
                {
                    if (OutFileGuard.WriteFile(pictureOut!, Convert.FromBase64String(shownData), true, pictureProject, actor) is { } pictureBlocked)
                    {
                        result = RenderCommand(CommandOutcome<ProposalPicturesResponse>.Refused(pictureBlocked));
                        break;
                    }
                }
                result = RenderCommand(shown.Succeeded
                    ? CommandOutcome<ProposalPicturesResponse>.Success(shown.Value! with { DataBase64 = null })
                    : shown);
                break;
            }
            if (positionals.Count >= 1 && positionals[0] == "label")
            {
                var labelSub = positionals.Count > 1 ? positionals[1] : "";
                var metaUsage = labelSub is "add" or "remove"
                    ? UsageLineFor("proposal label " + labelSub)
                    : "proposal label (add | remove) <proposalId|draftName> <label>[,<label>...] --project <fwdata>";
                if (labelSub is not ("add" or "remove")) return Usage(metaUsage, asJson);
                var labelMetaParsed = CliOptionParser.Parse(SyntaxFor("proposal label " + labelSub), rest, commandWordCount: 2);
                if (!labelMetaParsed.Ok) return Usage(metaUsage, asJson);
                var metaLabels = labelMetaParsed.Positionals[1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                result = RenderCommand(labelSub == "add"
                    ? BacklogCommands.AddProposalLabels(new AddProposalLabelRequest(
                        labelMetaParsed.GetValue("project")!, CliProductVersion(), labelMetaParsed.Positionals[0], metaLabels), actor)
                    : BacklogCommands.RemoveProposalLabels(new RemoveProposalLabelRequest(
                        labelMetaParsed.GetValue("project")!, CliProductVersion(), labelMetaParsed.Positionals[0], metaLabels), actor));
                break;
            }
            if (positionals.Count >= 1 && positionals[0] is ("link" or "unlink" or "black"))
            {
                var metaName = "proposal " + positionals[0];
                var metaUsage = UsageLineFor(metaName);
                var metaParsed = CliOptionParser.Parse(SyntaxFor(metaName), rest, commandWordCount: 1, enforceGroups: false);
                if (!metaParsed.Ok) return Usage(metaUsage, asJson);
                var metaProject = metaParsed.GetValue("project")!;
                var metaTarget = metaParsed.Positionals[0];
                switch (metaName)
                {
                    case "proposal link":
                        result = RenderCommand(BacklogCommands.LinkProposal(new LinkProposalRequest(metaProject, CliProductVersion(), metaTarget,
                            metaParsed.GetValue("resolves"), metaParsed.GetValue("blocked-by"), metaParsed.GetValue("found-during"),
                            metaParsed.GetValue("follow-up-of"), metaParsed.GetValue("guide"), metaParsed.GetValue("needs-decision"),
                            metaParsed.GetValue("ask")), actor));
                        break;
                    case "proposal black":
                        int? blackRung = null;
                        if (metaParsed.TryGetValue("rung", out var blackRungText))
                        {
                            if (!int.TryParse(blackRungText, out var parsedRung))
                                return Usage("The rung is a number from 1 to 6. " + metaUsage, asJson);
                            blackRung = parsedRung;
                        }
                        var blackTried = metaParsed.GetValues("tried")
                            .SelectMany(value => value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            .ToArray();
                        result = RenderCommand(ProposalCommands.SetBlackRecord(new SetBlackRecordRequest(metaProject, CliProductVersion(), metaTarget,
                            blackRung, metaParsed.GetValue("section"),
                            blackTried.Length > 0 ? blackTried : null,
                            metaParsed.GetValue("not-applicable"), metaParsed.GetValue("reason"), metaParsed.GetValue("corrects")), actor));
                        break;
                    case "proposal unlink":
                        result = RenderCommand(BacklogCommands.UnlinkProposal(new UnlinkProposalRequest(metaProject, CliProductVersion(), metaTarget,
                            metaParsed.GetValue("resolves"), metaParsed.GetValue("blocked-by"), metaParsed.GetValue("found-during"),
                            metaParsed.GetValue("follow-up-of"), metaParsed.GetValue("guide"), metaParsed.GetValue("needs-decision"),
                            metaParsed.GetValue("answer")), actor));
                        break;
                    default:
                        return Usage(metaUsage, asJson);
                }
                break;
            }
            if (positionals.Count >= 1 && positionals[0] == "rationale" &&
                (positionals.Count == 2 || flags.ContainsKey("check")))
            {
                var isCheck = flags.ContainsKey("check");
                var textUsage = UsageLineFor("proposal rationale", isCheck ? 1 : 0);
                var textParsed = CliOptionParser.Parse(SyntaxFor("proposal rationale"), rest, commandWordCount: 1,
                    enforceRequired: !isCheck, enforceGroups: !isCheck);
                if (!textParsed.Ok) return Usage(textUsage, asJson);
                if (isCheck)
                {
                    if (textParsed.Positionals.Count > 0 || textParsed.HasOption("author") || textParsed.HasOption("person"))
                        return Usage("--check only checks the text and does not write a Proposal; omit <proposalId>, --author and --person. " + textUsage, asJson);
                    var hasText = textParsed.HasOption("text");
                    var hasFile = textParsed.HasOption("file");
                    if (hasText == hasFile)
                        return Usage("Give exactly one of --text or --file. " + textUsage, asJson);
                }
                var textProject = textParsed.GetValue("project");
                var textBody = textParsed.GetValue("text") ?? "";
                if (textParsed.GetValue("file") is { } textFile)
                {
                    if (GuardInputRead(textFile, textProject, "file", allowStdin: true) is { } textRefused)
                    {
                        result = RenderCommand(CommandOutcome<object>.Refused(textRefused));
                        break;
                    }
                    if (textFile == "-")
                    {
                        textBody = InvocationInput.ReadAllStdin();
                    }
                    else
                    {
                        if (!File.Exists(textFile))
                            return Usage("The file '" + textFile + "' does not exist. " + textUsage, asJson);
                        textBody = File.ReadAllText(textFile);
                    }
                }
                if (isCheck)
                {
                    result = RenderCommand(ProposalTexts.CheckText(new CheckRationaleTextRequest(textBody, textProject)));
                    break;
                }
                var rationaleAuthor = textParsed.GetValue("author");
                if (rationaleAuthor is null && textParsed.HasOption("person"))
                    return Usage("--person names who is speaking for the --author; give --author as well. " + textUsage,
                        asJson);
                result = RenderCommand(ProposalTexts.SetRationale(new SetRationaleRequest(
                    textProject!, CliProductVersion(), textParsed.Positionals[0], textBody, rationaleAuthor,
                    rationaleAuthor is null ? null : textParsed.GetValue("person") ?? Environment.UserName)));
                break;
            }
            if (positionals.Count == 1 && positionals[0] == "looked-at")
            {
                var markParsed = CliOptionParser.Parse(SyntaxFor("proposal looked-at"), rest, commandWordCount: 1);
                if (!markParsed.Ok)
                    return Usage(UsageLineFor("proposal looked-at"), asJson);
                var markEntry = markParsed.GetValue("entry")!;
                if (markEntry != "proposal.rationale" &&
                    (!markParsed.HasOption("content-digest") || !markParsed.HasOption("evidence-digest")))
                    return Usage(UsageLineFor("proposal looked-at"), asJson);
                result = RenderCommand(ReviewMarks.Set(new ReviewMarkRequest(
                    markParsed.GetValue("project")!, markParsed.GetValue("proposal")!, markEntry,
                    markParsed.GetValue("content-digest") ?? "", markParsed.GetValue("evidence-digest") ?? "",
                    !markParsed.GetFlag("clear"))));
                break;
            }
            if (positionals.Count != 2 || positionals[0] != "trial" || !flags.ContainsKey("project"))
                return Usage(UsageLineFor("proposal trial"), asJson);
            var proposalTrialParsed = CliOptionParser.Parse(SyntaxFor("proposal trial"), rest, commandWordCount: 1, enforceGroups: false);
            if (!proposalTrialParsed.Ok)
                return Usage(proposalTrialParsed.Error + " " + UsageLineFor("proposal trial"), asJson);
            var trialRequest = TrialCli.Request(
                proposalTrialParsed.GetValue("project")!, proposalTrialParsed.Positionals[0], flags, out var trialProblem);
            if (trialRequest is null) return Usage(trialProblem + " " + UsageLineFor("proposal trial"), asJson);
            if (ProposalTrialReads.Validate(trialRequest, actor) is { } trialInvalid)
            {
                if (trialInvalid.Code == RefusalCodes.ReadInputOutsideAllowedRoots)
                {
                    result = RenderCommand(CommandOutcome<ProposalTrialAnswer>.Refused(trialInvalid));
                    alreadyRendered = true;
                    break;
                }
                return Usage(trialInvalid.Message + " " + UsageLineFor("proposal trial"), asJson);
            }
            var trialOutcome = ProposalTrialReads.Run(trialRequest, actor, JobRunnerLaunchOptions.ResolveParserPath());
            result = RenderCommand(trialOutcome);
            alreadyRendered = true;
            // A check that is not green still prints its whole answer; only the exit code fails the command.
            if (trialOutcome is { Succeeded: true, Value.Green: false } && result.ExitCode == 0)
            {
                var projected = Picked(result);
                if (pickRefused) return projected.ExitCode;
                output.Write(projected.Output);
                return FailureEnvelope.TrialLossExitCode;
            }
            break;

        case "hand-analysis":
            if (!positionals.SequenceEqual(new[] { "check" }))
                return Usage(UsageLineFor("hand-analysis check"), asJson);
            var handParsed = CliOptionParser.Parse(SyntaxFor("hand-analysis check"), rest, commandWordCount: 1);
            if (!handParsed.Ok)
                return Usage(UsageLineFor("hand-analysis check"), asJson);
            var handProject = handParsed.GetValue("project")!;
            var handInput = handParsed.GetValue("input")!;
            if (GuardInputRead(handInput, handProject, "input") is { } handRefused)
            {
                result = RenderCommand(CommandOutcome<HandAnalysisCheckResponse>.Refused(handRefused));
                break;
            }
            string handJson;
            try { handJson = File.ReadAllText(handInput); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                result = RenderCommand(CommandOutcome<HandAnalysisCheckResponse>.Refused(new(
                    RefusalCodes.HandAnalysisInvalidLink, FailureReason.InvalidArgument,
                    "The hand-analysis input file cannot be read.", new Dictionary<string, string> { ["input"] = handInput })));
                break;
            }
            result = RenderCommand(HandAnalysisCommands.Check(new HandAnalysisCheckRequest(handProject, handJson)));
            break;

        case "writing-systems":
            var writingSystemsParsed = CliOptionParser.Parse(SyntaxFor("writing-systems"), rest);
            if (!writingSystemsParsed.Ok)
                return Usage(UsageLineFor("writing-systems"), asJson);
            result = RenderCommand(WritingSystemsQuery.Query(new WritingSystemsRequest(writingSystemsParsed.GetValue("project")!)));
            break;

        case "guide":
            if (positionals.Count > 0 && positionals[0] == "source")
            {
                var gdrSourceCommand = positionals.Count > 1 ? positionals[1] : "";
                if (gdrSourceCommand is not ("add" or "link" or "list"))
                    return Usage("Usage: motif guide source (add | link | list) ... --project <fwdata>", asJson);
                var gdrSourceName = "guide source " + gdrSourceCommand;
                var gdrSourceParsed = CliOptionParser.Parse(SyntaxFor(gdrSourceName), rest, commandWordCount: 2);
                if (!gdrSourceParsed.Ok)
                    return Usage(UsageLineFor(gdrSourceName), asJson);
                var gdrSourceProject = gdrSourceParsed.GetValue("project")!;
                switch (gdrSourceCommand)
                {
                    case "add":
                        result = RenderCommand(GuideSourceCommands.Add(new GuideSourceAddRequest(
                            gdrSourceProject, gdrSourceParsed.GetValue("kind")!, gdrSourceParsed.GetValue("title")!,
                            gdrSourceParsed.GetValue("citation"), gdrSourceParsed.GetValue("url"),
                            gdrSourceParsed.GetValue("repo"), gdrSourceParsed.GetValue("revision"),
                            gdrSourceParsed.GetValue("author"), gdrSourceParsed.GetValue("edition"),
                            gdrSourceParsed.GetValue("license"), gdrSourceParsed.GetValue("draft")), actor));
                        break;
                    case "link":
                        result = RenderCommand(GuideSourceCommands.Link(new GuideSourceLinkRequest(
                            gdrSourceProject, gdrSourceParsed.Positionals[0], gdrSourceParsed.Positionals[1],
                            gdrSourceParsed.GetValue("at"), gdrSourceParsed.GetValue("draft")), actor));
                        break;
                    default:
                        if (!PagingFlags.TryLimit(gdrSourceParsed.GetValue("limit"), GuideSourceCommands.DefaultLimit, out var gdrSourceLimit))
                            return PagingUsage(PagingFlags.LimitMessage);
                        var gdrSourceCursor = gdrSourceParsed.GetValue("cursor");
                        if (gdrSourceCursor is not null && !ResultPaging.TryOffset(gdrSourceCursor, out _))
                            return PagingUsage(PagingFlags.CursorMessage);
                        result = RenderCommand(GuideSourceCommands.List(new GuideSourceListRequest(
                            gdrSourceProject, gdrSourceParsed.GetValue("kind"), gdrSourceParsed.GetValue("section"),
                            gdrSourceParsed.GetValue("source"), gdrSourceParsed.HasOption("limit") ? gdrSourceLimit : null,
                            gdrSourceCursor)));
                        break;
                }
                break;
            }
            if (positionals is ["reaffirm"])
            {
                var reaffirmParsed = CliOptionParser.Parse(SyntaxFor("guide reaffirm"), rest, commandWordCount: 1, enforceRequired: false);
                if (!reaffirmParsed.Ok || !reaffirmParsed.HasOption("project"))
                    return Usage(UsageLineFor("guide reaffirm"), asJson);
                result = RenderCommand(GuidePatternCommands.Reaffirm(new GuideReaffirmRequest(
                    reaffirmParsed.GetValue("project")!, reaffirmParsed.GetValue("reason") ?? "",
                    reaffirmParsed.GetValue("section"), reaffirmParsed.GetValue("draft")), actor));
                break;
            }
            if (positionals.Count > 0 && positionals[0] == "pattern")
            {
                var gdrPatternCommand = positionals.Count > 1 ? positionals[1] : "";
                if (gdrPatternCommand is not ("add" or "retire" or "approve"))
                    return Usage("Usage: motif guide pattern (add | retire | approve) ... --project <fwdata>", asJson);
                var gdrPatternName = "guide pattern " + gdrPatternCommand;
                var gdrPatternParsed = CliOptionParser.Parse(SyntaxFor(gdrPatternName), rest, commandWordCount: 2);
                if (!gdrPatternParsed.Ok)
                    return Usage(UsageLineFor(gdrPatternName), asJson);
                var gdrPatternProject = gdrPatternParsed.GetValue("project")!;
                var gdrPatternDraft = gdrPatternParsed.GetValue("draft");
                result = gdrPatternCommand switch
                {
                    "add" => RenderCommand(GuidePatternCommands.Add(new GuidePatternAddRequest(
                        gdrPatternProject, gdrPatternParsed.Positionals[0],
                        gdrPatternParsed.Positionals.Skip(1).ToArray(), gdrPatternParsed.GetValue("pos"),
                        gdrPatternParsed.GetValue("infl-class"), gdrPatternParsed.GetValue("slot"), gdrPatternDraft), actor)),
                    "approve" => RenderCommand(GuidePatternCommands.Approve(new GuidePatternApproveRequest(
                        gdrPatternProject, gdrPatternParsed.Positionals[0], gdrPatternDraft), actor)),
                    _ => RenderCommand(GuidePatternCommands.Retire(new GuidePatternRetireRequest(
                        gdrPatternProject, gdrPatternParsed.Positionals[0], gdrPatternDraft), actor)),
                };
                break;
            }
            if (positionals is ["add"])
            {
                var gdrAddParsed = CliOptionParser.Parse(SyntaxFor("guide add"), rest, commandWordCount: 1);
                if (!gdrAddParsed.Ok)
                    return Usage(UsageLineFor("guide add"), asJson);
                var gdrAddProject = gdrAddParsed.GetValue("project")!;
                string? gdrAddBody = null;
                if (gdrAddParsed.GetValue("from-file") is { } gdrAddFile)
                {
                    if (GuardInputRead(gdrAddFile, gdrAddProject, "from-file", allowStdin: true) is { } gdrAddRefused)
                    {
                        result = RenderCommand(CommandOutcome<object>.Refused(gdrAddRefused));
                        break;
                    }
                    try
                    {
                        gdrAddBody = gdrAddFile == "-"
                            ? InvocationInput.ReadAllStdin()
                            : File.ReadAllText(gdrAddFile);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        return Usage($"The --from-file '{gdrAddFile}' cannot be read: {exception.Message}", asJson);
                    }
                }
                result = RenderCommand(GdrAddCommands.Add(new GdrAddRequest(
                    gdrAddProject, gdrAddParsed.GetValue("title")!, gdrAddParsed.GetValue("parent"),
                    gdrAddParsed.GetValue("after"), gdrAddBody, gdrAddParsed.GetValue("ws"),
                    gdrAddParsed.GetValue("draft")), actor));
                break;
            }
            if (positionals is ["move", _])
            {
                var gdrMoveParsed = CliOptionParser.Parse(SyntaxFor("guide move"), rest, commandWordCount: 1, enforceGroups: false);
                if (!gdrMoveParsed.Ok)
                    return Usage(UsageLineFor("guide move"), asJson);
                result = RenderCommand(GdrMoveCommands.Move(new GdrMoveRequest(
                    gdrMoveParsed.GetValue("project")!, gdrMoveParsed.Positionals[0],
                    gdrMoveParsed.GetValue("parent"), gdrMoveParsed.GetValue("after"),
                    gdrMoveParsed.GetValue("before"), gdrMoveParsed.GetValue("draft")), actor));
                break;
            }
            if (positionals is ["refresh-tables"] or ["refresh-tables", _])
            {
                var gdrRefreshParsed = CliOptionParser.Parse(SyntaxFor("guide refresh-tables"), rest, commandWordCount: 1);
                if (!gdrRefreshParsed.Ok)
                    return Usage(UsageLineFor("guide refresh-tables"), asJson);
                result = RenderCommand(GdrTableCommands.Refresh(new GdrRefreshTablesRequest(
                    gdrRefreshParsed.GetValue("project")!, gdrRefreshParsed.Positionals.FirstOrDefault(),
                    gdrRefreshParsed.GetValue("draft"), gdrRefreshParsed.GetValue("query")),
                    actor, JobRunnerLaunchOptions.ResolveParserPath()));
                break;
            }
            if (positionals is ["list"])
            {
                var gdrListParsed = CliOptionParser.Parse(SyntaxFor("guide list"), rest, commandWordCount: 1, enforceGroups: false);
                if (!gdrListParsed.Ok)
                    return Usage(UsageLineFor("guide list"), asJson);
                int? gdrListLimit = null;
                if (gdrListParsed.HasOption("limit"))
                {
                    if (!PagingFlags.TryLimit(gdrListParsed.GetValue("limit"), 0, out var gdrListLimitNumber))
                        return PagingUsage(PagingFlags.LimitMessage);
                    gdrListLimit = gdrListLimitNumber;
                }
                var gdrListNextFlags = flags.Where(flag => flag.Key is not ("out" or "force")).ToDictionary(flag => flag.Key, flag => flag.Value);
                result = RenderCommand(GdrQuery.List(new GdrListRequest(
                    gdrListParsed.GetValue("project")!, null, gdrListLimit, gdrListParsed.GetValue("cursor"),
                    gdrListParsed.GetValue("out"), gdrListParsed.GetFlag("force"),
                    next => PagingFlags.NextCommand("guide list", [], gdrListNextFlags, next, gdrListLimit)), actor));
                break;
            }
            if (positionals is ["decide"] && flags.ContainsKey("from"))
            {
                var decideBatchParsed = CliOptionParser.Parse(SyntaxFor("guide decide"), rest, commandWordCount: 1, enforceGroups: false);
                if (!decideBatchParsed.Ok || decideBatchParsed.Positionals.Count != 0 ||
                    !decideBatchParsed.TryGetValue("from", out var gdrBatchFrom) ||
                    decideBatchParsed.HasOption("choosing") || decideBatchParsed.HasOption("over") || decideBatchParsed.HasOption("because") ||
                    gdrBatchFrom == "true" || decideBatchParsed.GetValue("draft") == "true")
                    return Usage(string.Join(" OR ", CommandCatalog.Find("guide decide")!.Cli!.UsageLines), asJson);
                var gdrBatchProject = decideBatchParsed.GetValue("project")!;
                if (GuardInputRead(gdrBatchFrom, gdrBatchProject, "from", allowStdin: true) is { } gdrBatchRefused)
                {
                    result = RenderCommand(CommandOutcome<object>.Refused(gdrBatchRefused));
                    break;
                }
                string gdrBatchText;
                try
                {
                    gdrBatchText = gdrBatchFrom == "-"
                        ? InvocationInput.ReadAllStdin()
                        : File.ReadAllText(gdrBatchFrom);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    return Usage($"The --from '{gdrBatchFrom}' cannot be read: {exception.Message}", asJson);
                }
                var gdrRows = GdrEditCommands.ParseDecisions(gdrBatchText);
                result = gdrRows.Succeeded
                    ? RenderCommand(GdrEditCommands.DecideBatch(new GdrDecideBatchRequest(gdrBatchProject, gdrRows.Value!,
                        decideBatchParsed.GetValue("draft"), decideBatchParsed.GetFlag("dry-run")), actor))
                    : RenderCommand(CommandOutcome<GdrDecideBatchResponse>.Refused(gdrRows.Refusal!));
                break;
            }
            if (positionals is ["edit", _])
            {
                var gdrEditParsed = CliOptionParser.Parse(SyntaxFor("guide edit"), rest, commandWordCount: 1);
                if (!gdrEditParsed.Ok)
                    return Usage(UsageLineFor("guide edit"), asJson);
                var gdrEditProject = gdrEditParsed.GetValue("project")!;
                var gdrFile = gdrEditParsed.GetValue("from-file")!;
                if (GuardInputRead(gdrFile, gdrEditProject, "from-file", allowStdin: true) is { } gdrFileRefused)
                {
                    result = RenderCommand(CommandOutcome<object>.Refused(gdrFileRefused));
                    break;
                }
                string gdrMarkdown;
                try
                {
                    gdrMarkdown = gdrFile == "-"
                        ? InvocationInput.ReadAllStdin()
                        : File.ReadAllText(gdrFile);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    return Usage($"The --from-file '{gdrFile}' cannot be read: {exception.Message}", asJson);
                }
                result = RenderCommand(GdrEditCommands.Edit(new GdrEditRequest(
                    gdrEditProject, gdrEditParsed.Positionals[0], gdrMarkdown, gdrEditParsed.GetValue("draft")), actor));
                break;
            }
            if (positionals is ["decide", _])
            {
                var decideParsed = CliOptionParser.Parse(SyntaxFor("guide decide"), rest, commandWordCount: 1, enforceGroups: false);
                if (!decideParsed.Ok || decideParsed.Positionals.Count != 1 ||
                    !decideParsed.TryGetValue("choosing", out var gdrChoosing) ||
                    !decideParsed.TryGetValue("over", out var gdrOver) ||
                    !decideParsed.TryGetValue("because", out var gdrBecause) ||
                    decideParsed.HasOption("from") ||
                    gdrChoosing == "true" || gdrOver == "true" || gdrBecause == "true" ||
                    decideParsed.GetValue("draft") == "true")
                    return Usage(UsageLineFor("guide decide"), asJson);
                var gdrEditProject2 = decideParsed.GetValue("project")!;
                var gdrEditId = decideParsed.Positionals[0];
                var gdrDraft = decideParsed.GetValue("draft");
                // A check is the batch path's dry run over one row, so it reads the text exactly as staging would.
                if (decideParsed.GetFlag("dry-run"))
                {
                    result = RenderCommand(GdrEditCommands.DecideBatch(new GdrDecideBatchRequest(gdrEditProject2,
                        [new GdrDecisionRow(1, gdrEditId, gdrChoosing, gdrOver, gdrBecause)], gdrDraft, DryRun: true), actor));
                    break;
                }
                result = RenderCommand(GdrEditCommands.Decide(new GdrDecideRequest(gdrEditProject2, gdrEditId, gdrChoosing, gdrOver, gdrBecause, gdrDraft), actor));
                break;
            }
            if (positionals is not (["check"] or ["show", _]))
                return Usage(UsageLineFor("guide list") + " OR " + UsageLineFor("guide show") + " OR " + UsageLineFor("guide check") +
                    " OR " + UsageLineFor("guide edit") + " OR " + UsageLineFor("guide add") + " OR " + UsageLineFor("guide move") + " OR " + UsageLineFor("guide decide") + " OR " + UsageLineFor("guide refresh-tables"), asJson);
            var gdrParsed = CliOptionParser.Parse(SyntaxFor("guide " + positionals[0]), rest, commandWordCount: 1, enforceGroups: false);
            if (!gdrParsed.Ok)
                return Usage(UsageLineFor("guide " + positionals[0]), asJson);
            var gdrProject = gdrParsed.GetValue("project")!;
            if (positionals[0] == "check" && (
                    gdrParsed.GetFlag("wording") && gdrParsed.Values.Keys.Any(key => key is not ("project" or "json" or "autonomous" or "pick" or "wording" or "file" or "allow")) ||
                    !gdrParsed.GetFlag("wording") && (gdrParsed.HasOption("file") || gdrParsed.HasOption("allow")) ||
                    gdrParsed.GetValue("file") == "true" || gdrParsed.GetValue("allow") == "true" ||
                    !gdrParsed.GetFlag("claims") && (gdrParsed.HasOption("limit") || gdrParsed.HasOption("cursor") || gdrParsed.HasOption("out") || gdrParsed.HasOption("force")) ||
                    gdrParsed.HasOption("force") && !gdrParsed.HasOption("out") ||
                    gdrParsed.GetValue("cursor") == "true" || gdrParsed.GetValue("out") == "true" ||
                    gdrParsed.HasOption("approved") && !gdrParsed.GetFlag("claims") ||
                    gdrParsed.HasOption("at") && !gdrParsed.GetFlag("claims") ||
                    gdrParsed.GetValue("approved") == "true" || gdrParsed.GetValue("at") == "true" ||
                    gdrParsed.GetFlag("no-run") && gdrParsed.GetFlag("build") ||
                    gdrParsed.TryGetValue("timeout", out var gdrTimeoutText) &&
                    (!int.TryParse(gdrTimeoutText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var gdrTimeout) || gdrTimeout < 1)))
                return Usage(UsageLineFor("guide check"), asJson);
            var gdrAsOf = gdrParsed.GetValue("as-of");
            if (gdrAsOf == "true") return Usage(UsageLineFor("guide show"), asJson);
            int? gdrLimit = null;
            if (positionals[0] == "show" && gdrParsed.HasOption("limit"))
            {
                if (!PagingFlags.TryLimit(gdrParsed.GetValue("limit"), 0, out var gdrLimitNumber)) return PagingUsage(PagingFlags.LimitMessage);
                gdrLimit = gdrLimitNumber;
            }
            var gdrNextFlags = flags.Where(flag => flag.Key is not ("out" or "force")).ToDictionary(flag => flag.Key, flag => flag.Value);
            if (gdrParsed.TryGetValue("format", out var gdrFormat))
            {
                if (positionals[0] != "show" || gdrFormat != "fw-md" || asJson ||
                    gdrParsed.HasOption("limit") || gdrParsed.HasOption("cursor"))
                    return Usage("Use --format fw-md with guide show, without --json, --limit or --cursor; --out <file> [--force] writes the whole document.", asJson);
                var shown = GdrQuery.ShowMarkdown(new GdrShowRequest(gdrProject, gdrParsed.Positionals[0], AsOf: gdrAsOf,
                    Out: gdrParsed.GetValue("out"), Force: gdrParsed.GetFlag("force")), Path.GetFileNameWithoutExtension(gdrProject), actor);
                result = shown.Succeeded ? new CommandResult(0, shown.Value!) : RenderCommand(shown);
                break;
            }
            int? gdrCheckLimit = null;
            if (positionals[0] == "check" && gdrParsed.HasOption("limit"))
            {
                if (!PagingFlags.TryLimit(gdrParsed.GetValue("limit"), 0, out var gdrCheckLimitNumber)) return PagingUsage(PagingFlags.LimitMessage);
                gdrCheckLimit = gdrCheckLimitNumber;
            }
            var gdrCheckNextFlags = flags.Where(flag => flag.Key is not ("out" or "force")).ToDictionary(flag => flag.Key, flag => flag.Value);
            result = positionals[0] switch
            {
                "check" => GuideCheckResult(GdrQuery.Check(new GdrCheckRequest(gdrProject, RunBlocks: !gdrParsed.GetFlag("no-run"),
                    BlockTimeoutSeconds: gdrParsed.TryGetValue("timeout", out var gdrBlockTimeout) ? int.Parse(gdrBlockTimeout, CultureInfo.InvariantCulture) : 60,
                    BuildIndex: gdrParsed.GetFlag("build"), Claims: gdrParsed.GetFlag("claims"), Approved: gdrParsed.GetValue("approved"), At: gdrParsed.GetValue("at"),
                    Limit: gdrCheckLimit, Cursor: gdrParsed.GetValue("cursor"), Out: gdrParsed.GetValue("out"), Force: gdrParsed.GetFlag("force"),
                    Wording: gdrParsed.GetFlag("wording"), File: gdrParsed.GetValue("file"),
                    Allow: gdrParsed.TryGetValue("allow", out var gdrAllow) ? gdrAllow.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : null,
                    NextStep: next => PagingFlags.NextCommand("guide check", [], gdrCheckNextFlags, next, gdrCheckLimit)),
                    actor, JobRunnerLaunchOptions.ResolveParserPath())),
                _ => RenderCommand(GdrQuery.Show(new GdrShowRequest(gdrProject, gdrParsed.Positionals[0], AsOf: gdrAsOf, Limit: gdrLimit,
                    Cursor: gdrParsed.GetValue("cursor"), Out: gdrParsed.GetValue("out"), Force: gdrParsed.GetFlag("force"),
                    NextStep: next => PagingFlags.NextCommand("guide show", [gdrParsed.Positionals[0]], gdrNextFlags, next, gdrLimit)), actor)),
            };
            break;

        case "source":
            if (!flags.TryGetValue("project", out var sourceProject) || positionals.Count < 1)
                return Usage(UsageLineFor("source list") + " OR " + UsageLineFor("source show") + " OR " + UsageLineFor("source where"), asJson);
            CliParseResult? sourceParsed = positionals[0] is "list" or "show" or "passage" or "where" or "set-folder" or "clear-folder" or "add" or "approve" or "clear"
                ? CliOptionParser.Parse(SyntaxFor("source " + positionals[0]), rest, commandWordCount: 1,
                    enforceGroups: positionals[0] is not ("clear" or "add" or "approve"))
                : null;
            switch (positionals[0])
            {
                case "list" when sourceParsed!.Ok:
                    if (!PagingFlags.TryOptionalLimit(sourceParsed.GetValue("limit"), out var sourceListLimit)) return PagingUsage(PagingFlags.LimitMessage);
                    result = RenderCommand(SourceQuery.List(new SourceListRequest(sourceParsed.GetValue("project")!,
                        sourceParsed.GetFlag("all"), null, sourceListLimit, sourceParsed.GetValue("cursor"))));
                    break;
                case "show" when sourceParsed!.Ok:
                    if (!PagingFlags.TryOptionalLimit(sourceParsed.GetValue("limit"), out var sourceShowLimit)) return PagingUsage(PagingFlags.LimitMessage);
                    result = RenderCommand(SourceQuery.Show(new SourceShowRequest(sourceParsed.GetValue("project")!,
                        sourceParsed.Positionals[0], null, sourceShowLimit, sourceParsed.GetValue("cursor"))));
                    break;
                case "passage":
                    if (!sourceParsed!.Ok) return Usage(UsageLineFor("source passage"), asJson);
                    if (!PagingFlags.TryOptionalLimit(sourceParsed.GetValue("limit"), out var passageLimit)) return PagingUsage(PagingFlags.LimitMessage);
                    result = RenderCommand(SourcePassageQuery.Query(new SourcePassageRequest(
                        sourceParsed.GetValue("project")!, sourceParsed.GetValue("source")!,
                        sourceParsed.GetValue("ref")!, passageLimit, sourceParsed.GetValue("cursor"))));
                    break;
                case "where" when sourceParsed!.Ok:
                    if (!PagingFlags.TryOptionalLimit(sourceParsed.GetValue("limit"), out var sourceWhereLimit)) return PagingUsage(PagingFlags.LimitMessage);
                    result = RenderCommand(SourceQuery.Where(new SourceWhereRequest(
                        sourceParsed.GetValue("project")!, sourceParsed.Positionals[0],
                        sourceParsed.GetValue("source"), null, sourceWhereLimit, sourceParsed.GetValue("cursor"))));
                    break;
                case "set-folder" when sourceParsed!.Ok:
                    var setFolderProject = sourceParsed.GetValue("project")!;
                    result = RenderCommand(SourceLocalCommand.SetFolder(new SourceSetFolderRequest(
                        setFolderProject, sourceParsed.Positionals[0], sourceParsed.Positionals[1])));
                    if (result.ExitCode == 0) startRunner(setFolderProject, Warn);
                    break;
                case "clear-folder" when sourceParsed!.Ok:
                    var clearFolderProject = sourceParsed.GetValue("project")!;
                    result = RenderCommand(SourceLocalCommand.ClearFolder(new SourceClearFolderRequest(
                        clearFolderProject, sourceParsed.Positionals[0])));
                    if (result.ExitCode == 0) startRunner(clearFolderProject, Warn);
                    break;
                case "add" when sourceParsed!.Ok &&
                    ((sourceParsed.GetValue("kind") ?? "paratext").ToLowerInvariant() == "paratext"
                        ? sourceParsed.HasOption("versification") && sourceParsed.HasOption("context")
                        : sourceParsed.HasOption("path")):
                    var sourceAddProject = sourceParsed.GetValue("project")!;
                    result = StageSource(sourceAddProject, () => ProposalCommands.StageSourceAdd(new SourceAddRequest(
                        sourceAddProject, sourceParsed.Positionals[0], sourceParsed.GetValue("name")!,
                        sourceParsed.GetValue("versification") ?? "", sourceParsed.GetValue("context") ?? "",
                        sourceParsed.GetValue("kind") ?? "paratext", sourceParsed.GetValue("folder"),
                        sourceParsed.GetValue("path"), sourceParsed.GetValue("origin"), sourceParsed.GetValue("licence"),
                        sourceParsed.GetValue("filter"), CorpusProvenanceFromFlags(flags),
                        sourceParsed.GetValue("bundle")), actor));
                    break;
                case "approve" when sourceParsed!.Ok:
                    var sourceApproveProject = sourceParsed.GetValue("project")!;
                    result = StageSource(sourceApproveProject, () => ProposalCommands.StageSourceApprove(new SourceApproveRequest(
                        sourceApproveProject, sourceParsed.Positionals[0], sourceParsed.Positionals[1],
                        sourceParsed.GetValue("analysis"), sourceParsed.GetValue("wordform"),
                        sourceParsed.GetValue("reading"), sourceParsed.GetFlag("bulk")), actor));
                    break;
                case "clear" when sourceParsed!.Ok:
                    var clearProject = sourceParsed.GetValue("project")!;
                    result = StageSource(clearProject, () => ProposalCommands.StageSourceClearApproval(
                        new SourceClearApprovalRequest(clearProject, sourceParsed.Positionals[0], sourceParsed.Positionals[1]), actor));
                    break;
                default:
                    return Usage(string.Join(" OR ", new[]
                    {
                        "source list", "source show", "source passage", "source where", "source set-folder", "source clear-folder", "source add",
                        "source approve", "source clear",
                    }.Select(UsageLineFor)), asJson);
            }
            break;

        case "current":
            var currentUsage = UsageLineFor("current get") + " OR " + UsageLineFor("current set") + " OR " + UsageLineFor("current set --clear");
            if (positionals.Count < 1)
                return Usage(currentUsage, asJson);
            switch (positionals[0])
            {
                case "get":
                    var currentGetParsed = CliOptionParser.Parse(SyntaxFor("current get"), rest, commandWordCount: 1);
                    if (!currentGetParsed.Ok) return Usage(currentUsage, asJson);
                    result = RenderCommand(SourceQuery.CurrentGet(new CurrentGetRequest(
                        currentGetParsed.GetValue("project")!, currentGetParsed.GetValue("source"))));
                    break;
                case "set":
                    var currentClear = flags.ContainsKey("clear");
                    var currentSetParsed = CliOptionParser.Parse(
                        SyntaxFor(currentClear ? "current set --clear" : "current set"), rest, commandWordCount: 1);
                    // Reject a token attached to --clear (such as --clear false) instead of using it as <id>.
                    if (!currentSetParsed.Ok || currentClear && positionals.Count != 2)
                        return Usage(currentUsage, asJson);
                    result = currentClear
                        ? RenderCommand(SourceLocalCommand.ClearCurrent(
                            new CurrentClearRequest(currentSetParsed.GetValue("project")!, currentSetParsed.Positionals[0])))
                        : RenderCommand(SourceLocalCommand.SetCurrent(
                            new CurrentSetRequest(currentSetParsed.GetValue("project")!, currentSetParsed.Positionals[0], currentSetParsed.Positionals[1])));
                    break;
                default:
                    return Usage(currentUsage, asJson);
            }
            break;

        case "query":
        {
            if (SubjectQueryCli.Handles(positionals))
            {
                var subjectParsed = CliOptionParser.Parse(SyntaxFor("query subject"), rest, enforceRequired: false, enforceGroups: false);
                if (!subjectParsed.Ok) return Usage(UsageLineFor("query subject"), asJson);
                var subjectRead = RunWithConsoleCancellation(cancellationToken => SubjectQueryCli.Run(subjectParsed.Positionals, flags, asJson, actor, cancellationToken));
                if (subjectRead is null) return Usage(UsageLineFor("query subject"), asJson);
                result = subjectRead;
                alreadyRendered = true;
                break;
            }
            if (CorpusQueryCli.IsRetired(flags, positionals))
            {
                result = RenderCommand(CommandOutcome<object>.Refused(CorpusRunLine.Retired()));
                break;
            }
            var queryUsage = UsageLineFor("query forms");
            var queryWordCount = positionals.FirstOrDefault() is "forms" or "wordforms" ? 1
                : positionals.FirstOrDefault() is "saved" or "evidence" ? positionals.Count : 0;
            var queryParsed = CliOptionParser.Parse(SyntaxFor("query forms"), rest, commandWordCount: queryWordCount, enforceRequired: false, enforceGroups: false);
            if (!queryParsed.Ok) return Usage(queryUsage, asJson);
            if (queryParsed.GetFlag("schema"))
            {
                if (positionals.Count != 0 || queryParsed.Values.Keys.Any(key => key is not ("schema" or "json" or "pick"))) return Usage(queryUsage, asJson);
                result = new CommandResult(0, QuerySchema.Generate());
                break;
            }
            QueryArguments? queryArguments;
            // A file: state is read in place, so --project may be left out for it (checked once the record is built).
            var queryProject = queryParsed.GetValue("project") ?? "";
            if (queryProject.Length == 0 && QueryState.FilePathOf(queryParsed.GetValue("at")) is null && !queryParsed.HasOption("query-json")) return Usage(queryUsage, asJson);
            if (queryParsed.TryGetValue("query-json", out var queryJsonSource))
            {
                if (positionals.Count != 0 || queryParsed.Values.Keys.Any(key => key is not ("project" or "query-json" or "json" or "pick" or "cursor" or "out" or "force")))
                    return Usage(queryUsage, asJson);
                if (GuardInputRead(queryJsonSource, queryProject, "query-json", allowStdin: true) is { } queryJsonRefused)
                {
                    result = RenderCommand(CommandOutcome<object>.Refused(queryJsonRefused));
                    break;
                }
                string queryJson;
                try
                {
                    queryJson = queryJsonSource == "-"
                        ? InvocationInput.ReadAllStdin()
                        : File.ReadAllText(queryJsonSource);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    return Usage($"The --query-json '{queryJsonSource}' cannot be read: {exception.Message}", asJson);
                }
                QueryRecord? documentRecord = null;
                Refusal? documentRefusal;
                try
                {
                    if (QueryDocument.TryParse(queryJson, out var queryDocument, out documentRefusal))
                        documentRecord = queryDocument.ToRecord();
                }
                catch (QueryRefusalException refused)
                {
                    documentRefusal = refused.Refusal;
                }
                if (documentRecord is null)
                {
                    result = RenderCommand(CommandOutcome<FormsQueryResponse>.Refused(documentRefusal!));
                    break;
                }
                queryArguments = new QueryArguments(documentRecord, queryProject, false);
            }
            else if (!QueryRunLine.TryBuildQuery(
                flags.Where(flag => flag.Key is not ("cursor" or "out" or "force")).ToDictionary(flag => flag.Key, flag => flag.Value),
                positionals, rest, out queryArguments, out var buildRefusal))
            {
                if (buildRefusal.Code is not (RefusalCodes.QueryNotYetAvailable or RefusalCodes.QueryStateInvalid or RefusalCodes.QueryInvalid)) return Usage(queryUsage, asJson);
                result = RenderCommand(CommandOutcome<FormsQueryResponse>.Refused(buildRefusal));
                break;
            }
            var record = queryArguments.Record;
            if (queryProject.Length == 0 && !FormsQueryCommand.ReadsFilesOnly(record)) return Usage(queryUsage, asJson);
            if (record.At is not null || record.Vs is not null) asJson = true;
            var groups = record.Group;
            var nextWords = WithoutPageFlags(rest)
                .Select(word => word.Length > 0 && word.All(character => !char.IsWhiteSpace(character) && character != '"') ? word
                    : "\"" + word.Replace("\"", "\\\"") + "\"").ToList();
            var queryOutcome = FormsQueryCommand.Run(new FormsQueryRequest(queryProject, CliProductVersion(), record,
                queryParsed.GetValue("cursor"), queryParsed.GetValue("out"), queryParsed.GetFlag("force"),
                next => "motif query " + string.Join(' ', nextWords) + " --cursor " + next), actor);
            if (asJson || !queryOutcome.Succeeded)
            {
                if (queryOutcome.Succeeded && (record.At is not null || record.Vs is not null))
                    foreach (var note in queryOutcome.Value!.NotMeasured) Warn(note);
                result = RenderCommand(queryOutcome);
            }
            else
            {
                alreadyRendered = true;
                var response = queryOutcome.Value!;
                var lines = new List<string>();
                if (response.IsStale && record.Ids) Note("This evidence is stale: a newer Trial or project save exists.");
                if (!record.Ids) lines.Add($"Trial {response.TrialId} | grammar {response.GrammarHash}");
                if (response.IsStale && !record.Ids) lines.Add("This evidence is stale: a newer Trial or project save exists.");
                foreach (var note in response.NotMeasured) (record.Ids ? (Action<string>)Note : lines.Add)(note);
                var columns = QuerySources.StoredColumns(record.From == "forms" ? "stems" : record.From);
                string Item(QueryItem item) => item.Id + "\t" + string.Join("\t", columns.Select(c => string.Join(",", item.Values[c])));
                if (response.Result.Phon is { } phonReport)
                {
                    var phonHeader = new StringBuilder();
                    PhonText.Append(phonHeader, phonReport);
                    var phonLines = phonHeader.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.TrimEnd('\r'));
                    foreach (var line in phonLines) (record.Ids ? (Action<string>)Note : lines.Add)(line);
                }
                if (record.Ids)
                    lines.AddRange(response.Result.Ids);
                else if (groups.Count == 0 && record.From != "forms")
                    lines.AddRange((response.Result.Items ?? []).Select(Item));
                else if (groups.Count == 0)
                    lines.AddRange(response.Result.Rows.Select(row =>
                        $"{row.Form}\t{row.Base}\t{row.Kind}\t{row.Id}\t{row.Entry}\t{row.MorphType}\t" +
                        $"{row.VariantType}\t{string.Join(",", row.Environments)}\t{string.Join(",", row.Category)}" +
                        (row.Matches is { Count: > 0 } ? "\t" + PhonText.Spans(row.Matches) : "")));
                else
                    foreach (var group in response.Result.Groups)
                    {
                        lines.Add($"{string.Join(", ", group.Key)}\t{group.Count}\t{new string('█', Math.Min(group.Count, 40))}" +
                            (group.Tokens is { } tokens ? $"\ttokens={tokens}" : ""));
                        foreach (var example in group.Examples) lines.Add($"  {example.Form}" +
                            (example.Tokens is { } exampleTokens ? $"\t{exampleTokens}" : ""));
                        foreach (var sample in group.Samples ?? []) lines.Add("  " + Item(sample));
                    }
                if (response.Out is { } queryOut) lines.Add($"Wrote {queryOut.Rows} rows to {queryOut.Path} ({queryOut.Sha256}).");
                if (response.Result.Truncated is { } queryCut)
                    lines.Add($"{queryCut.Rows} more of {queryCut.Total}. " + (response.NextStep is { } step ? $"Next: {step}" : "Raise --limit") +
                        " or write them all with --out <file>.");
                result = new CommandResult(0, string.Join(Environment.NewLine, lines) + Environment.NewLine);
            }
            break;
        }

        case "phonology-examples":
            if (positionals.Count < 1)
                return Usage(UsageLineFor("phonology-examples save") + " OR " +
                    UsageLineFor("phonology-examples list") + " OR " +
                    UsageLineFor("phonology-examples show") + " OR " +
                    UsageLineFor("phonology-examples check") + " OR " +
                    UsageLineFor("phonology-examples results"), asJson);
            switch (positionals[0])
            {
                case "save":
                    var peSaveParsed = CliOptionParser.Parse(SyntaxFor("phonology-examples save"), rest, commandWordCount: 1);
                    if (!peSaveParsed.Ok)
                        return Usage(UsageLineFor("phonology-examples save"), asJson);
                    var peSaveProject = peSaveParsed.GetValue("project")!;
                    var peSaveFile = peSaveParsed.GetValue("file")!;
                    if (GuardInputRead(peSaveFile, peSaveProject, "file") is { } phonologyRefused)
                    {
                        result = RenderCommand(CommandOutcome<object>.Refused(phonologyRefused));
                        break;
                    }
                    if (!File.Exists(peSaveFile))
                        return Usage(UsageLineFor("phonology-examples save"), asJson);
                    try
                    {
                        var payload = ReadBoundedUtf8File(peSaveFile,
                            PhonologyExampleValidation.MaxPayloadUtf8Bytes);
                        var request = PhonologyExampleValidation.ParseSaveFile(payload, peSaveProject);
                        result = RenderCommand(PhonologyExampleCommands.Save(request));
                    }
                    catch (Exception exception) when (exception is ArgumentException or IOException or
                        DecoderFallbackException)
                    {
                        return Usage("The Example Set file is invalid: " + exception.Message, asJson);
                    }
                    break;
                case "list":
                    var peListParsed = CliOptionParser.Parse(SyntaxFor("phonology-examples list"), rest, commandWordCount: 1);
                    if (!peListParsed.Ok)
                        return Usage(UsageLineFor("phonology-examples list"), asJson);
                    if (!PagingFlags.TryOptionalLimit(peListParsed.GetValue("limit"), out var phonologyListLimit))
                        return PagingUsage(PagingFlags.LimitMessage);
                    result = RenderCommand(PhonologyExampleCommands.List(new ListPhonologyExamplesRequest(
                        peListParsed.GetValue("project")!, phonologyListLimit, peListParsed.GetValue("cursor"))));
                    break;
                case "show":
                    var peShowParsed = CliOptionParser.Parse(SyntaxFor("phonology-examples show"), rest, commandWordCount: 1);
                    if (!peShowParsed.Ok)
                        return Usage(UsageLineFor("phonology-examples show"), asJson);
                    if (!PagingFlags.TryOptionalLimit(peShowParsed.GetValue("limit"), out var peShowLimit))
                        return PagingUsage(PagingFlags.LimitMessage);
                    result = RenderCommand(PhonologyExampleCommands.Show(new ShowPhonologyExamplesRequest(
                        peShowParsed.GetValue("project")!, peShowParsed.Positionals[0], peShowLimit, peShowParsed.GetValue("cursor"))));
                    break;
                case "check":
                    var peCheckParsed = CliOptionParser.Parse(SyntaxFor("phonology-examples check"), rest, commandWordCount: 1);
                    if (!peCheckParsed.Ok)
                        return Usage(UsageLineFor("phonology-examples check"), asJson);
                    var peCheckProject = peCheckParsed.GetValue("project")!;
                    var checkLimits = PhonologyExampleValidation.DefaultLimits;
                    if (!TryReadCheckCeiling(peCheckParsed.GetValue("work-cap"), checkLimits.WorkCap, out var checkWorkCap) ||
                        !TryReadCheckCeiling(peCheckParsed.GetValue("timeout-ms"), checkLimits.TimeoutMs, out var checkTimeout) ||
                        checkTimeout > uint.MaxValue)
                        return Usage("--work-cap and --timeout-ms must be whole numbers.", asJson);
                    var checkWaitTimeout = JobCommands.DefaultWaitTimeout;
                    if (peCheckParsed.GetFlag("wait") && ParseWaitTimeoutValue(peCheckParsed.GetValue("wait-timeout-ms"),
                        UsageLineFor("phonology-examples check"), asJson, out checkWaitTimeout) is { } checkUsage)
                        return checkUsage;
                    var queuedCheck = PhonologyExampleCommands.Check(new PhonologyCheckRequest(peCheckProject,
                        peCheckParsed.Positionals[0], null, new PhonologyLimits(checkWorkCap, (uint)checkTimeout)),
                        SIL.Motif.Host.Parser.PanGlossExecutable.TryLocate());
                    result = RenderCommand(queuedCheck);
                    if (queuedCheck.Succeeded)
                    {
                        startRunner(peCheckProject, Warn);
                        if (peCheckParsed.GetFlag("wait"))
                            result = RenderCommand(JobCommands.WaitForJob(new WaitForJobRequest(peCheckProject,
                                queuedCheck.Value!.JobId, CliProductVersion(), checkWaitTimeout),
                                reportStall: Progress));
                    }
                    break;
                case "results":
                    var peResultsParsed = CliOptionParser.Parse(SyntaxFor("phonology-examples results"), rest, commandWordCount: 1);
                    if (!peResultsParsed.Ok)
                        return Usage(UsageLineFor("phonology-examples results"), asJson);
                    if (!PagingFlags.TryOptionalLimit(peResultsParsed.GetValue("limit"), out var phonologyLimit))
                        return PagingUsage(PagingFlags.LimitMessage);
                    var phonologyProject = peResultsParsed.GetValue("project")!;
                    var phonologyCursor = peResultsParsed.GetValue("cursor");
                    PhonologyResultsRead resultsRead;
                    if (peResultsParsed.TryGetValue("example", out var resultsExample))
                    {
                        if (peResultsParsed.HasOption("limit") || peResultsParsed.HasOption("cursor") ||
                            string.IsNullOrWhiteSpace(resultsExample))
                            return Usage("--example reads one complete example and cannot be combined with " +
                                "--limit or --cursor.", asJson);
                        resultsRead = new PhonologyResultsRead.Example(resultsExample);
                    }
                    else
                    {
                        resultsRead = new PhonologyResultsRead.Page(phonologyLimit, phonologyCursor);
                    }
                    var resultsOutcome = PhonologyExampleCommands.Results(new PhonologyResultsRequest(
                        phonologyProject, peResultsParsed.Positionals[0], resultsRead));
                    if (peResultsParsed.TryGetValue("out", out var resultsOut) && resultsOutcome.Succeeded)
                    {
                        try
                        {
                            if (OutFileGuard.WriteFile(resultsOut, new UTF8Encoding(false).GetBytes(ProjectionJson.Serialize(resultsOutcome.Value!) +
                                Environment.NewLine), true, phonologyProject, actor) is { } resultsBlocked)
                            {
                                result = RenderCommand(CommandOutcome<PhonologyResultsResponse>.Refused(resultsBlocked));
                                break;
                            }
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                        {
                            return Usage("--out could not be written: " + exception.Message, asJson);
                        }
                    }
                    result = RenderCommand(resultsOutcome);
                    break;
                default:
                    return Usage(UsageLineFor("phonology-examples save") + " OR " +
                        UsageLineFor("phonology-examples list") + " OR " +
                        UsageLineFor("phonology-examples show") + " OR " +
                        UsageLineFor("phonology-examples check") + " OR " +
                        UsageLineFor("phonology-examples results"), asJson);
            }
            break;

        case "delete":
            var deleteParsed = CliOptionParser.Parse(SyntaxFor("delete --proposal"), rest);
            if (!deleteParsed.Ok || string.IsNullOrWhiteSpace(deleteParsed.GetValue("proposal")))
                return Usage(UsageLineFor("delete --proposal"), asJson);
            result = RenderCommand(ProposalLifecycleCommand.Delete(new DeleteProposalRequest(
                deleteParsed.GetValue("project")!, deleteParsed.GetValue("proposal")!)));
            break;

        case "proposals":
            var proposalsParsed = CliOptionParser.Parse(SyntaxFor("proposals"), rest, enforceGroups: false);
            if (!proposalsParsed.Ok)
                return Usage(UsageLineFor("proposals"), asJson);
            var proposalsStatus = proposalsParsed.GetValue("status");
            if (proposalsStatus is not null && string.IsNullOrWhiteSpace(proposalsStatus))
                return Usage(UsageLineFor("proposals"), asJson);
            var proposalsComposer = proposalsParsed.GetValue("composer");
            if (proposalsComposer is not null && string.IsNullOrWhiteSpace(proposalsComposer))
                return Usage(UsageLineFor("proposals"), asJson);
            var proposalsLabel = proposalsParsed.GetValue("label");
            if (proposalsLabel is not null && (string.IsNullOrWhiteSpace(proposalsLabel) || proposalsLabel == "true"))
                return Usage(UsageLineFor("proposals"), asJson);
            var (proposalsWindow, proposalsPagingRefusal) = PagingFlags.Read(flags, ResultPaging.DefaultLimit);
            if (proposalsPagingRefusal is not null)
            {
                result = RenderCommand(CommandOutcome<ProposalStandings>.Refused(proposalsPagingRefusal));
                break;
            }
            result = RenderCommand(ProposalStandingsCommand.Read(new ProposalStandingsRequest(
                proposalsParsed.GetValue("project")!, proposalsParsed.GetFlag("include-set-aside"), proposalsStatus,
                proposalsParsed.GetFlag("applied"), proposalsComposer, proposalsLabel), parserPath: null,
                standings => PagingFlags.Paged(standings, proposalsWindow, flags, "proposals", actor, (all, offset, rows) => all.Window(offset, rows),
                    all => all.Proposals.Count, (page, step) => page.WithNextStep(step), (page, receipt) => page with { Out = receipt },
                    costlyRows: true)));
            break;

        case "request":
            if (positionals.Count >= 1 && positionals[0] == "create")
            {
                var reqCreateParsed = CliOptionParser.Parse(SyntaxFor("request create"), rest, commandWordCount: 1);
                if (!reqCreateParsed.Ok)
                    return Usage(UsageLineFor("request create"), asJson);
                result = RenderCommand(RequestCommands.Create(new CreateRequestRequest(
                    reqCreateParsed.GetValue("project")!, CliProductVersion(), reqCreateParsed.GetValue("kind")!,
                    reqCreateParsed.GetValue("target")!, reqCreateParsed.GetValue("label")!, reqCreateParsed.GetValue("note"))));
                break;
            }
            if (positionals.Count >= 1 && positionals[0] is "withdraw" or "ask-again")
            {
                var reqName = "request " + positionals[0];
                var reqParsed = CliOptionParser.Parse(SyntaxFor(reqName), rest, commandWordCount: 1);
                if (!reqParsed.Ok)
                    return Usage("Usage: motif request (create | withdraw | ask-again) ... --project <fwdata>", asJson);
                result = positionals[0] == "withdraw"
                    ? RenderCommand(RequestCommands.Withdraw(
                        new WithdrawRequestRequest(reqParsed.GetValue("project")!, CliProductVersion(), reqParsed.Positionals[0])))
                    : RenderCommand(RequestCommands.AskAgain(
                        new AskAgainRequest(reqParsed.GetValue("project")!, CliProductVersion(), reqParsed.Positionals[0])));
                break;
            }
            return Usage("Usage: motif request (create | withdraw | ask-again) ... --project <fwdata>", asJson);

        case "backlog":
        {
            var backlogSub = positionals.Count > 0 ? positionals[0] : "";
            var labelSub = backlogSub == "label" ? (positionals.Count > 1 ? positionals[1] : "") : null;
            var backlogName = labelSub is not null ? "backlog label " + labelSub : "backlog " + backlogSub;
            string[]? Names(string? list) => list?.Split(new[] { ',', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            int? ParseBacklogNumber(string? text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
            bool TryParseRungTried(string? raw, out int[]? triedValues)
            {
                var texts = Names(raw);
                if (texts?.Any(text => !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out _)) == true)
                {
                    triedValues = null;
                    return false;
                }
                triedValues = texts?.Select(text => int.Parse(text, CultureInfo.InvariantCulture)).ToArray();
                return true;
            }
            switch (backlogName)
            {
                case "backlog add":
                {
                    var addParsed = CliOptionParser.Parse(SyntaxFor(backlogName), rest, commandWordCount: 1, enforceGroups: false);
                    if (!addParsed.Ok || addParsed.GetValue("title") is not { } addTitle || addTitle == "true")
                        return Usage(UsageLineFor(backlogName), asJson);
                    if (!TryParseRungTried(addParsed.GetValue("rung-tried"), out var addTried))
                        return Usage("--rung-tried takes whole numbers from 1, separated by commas. " + UsageLineFor(backlogName), asJson);
                    if (addParsed.HasOption("at") && ParseBacklogNumber(addParsed.GetValue("at")) is null)
                        return Usage("--at takes a whole number from 1. " + UsageLineFor(backlogName), asJson);
                    if (addParsed.HasOption("rung") && ParseBacklogNumber(addParsed.GetValue("rung")) is null)
                        return Usage("--rung takes a whole number from 1. " + UsageLineFor(backlogName), asJson);
                    result = RenderCommand(BacklogCommands.Add(new AddBacklogItemRequest(addParsed.GetValue("project")!, CliProductVersion(), addTitle,
                        addParsed.GetValue("intent"), addParsed.GetValue("parent"), ParseBacklogNumber(addParsed.GetValue("at")),
                        addParsed.GetValue("scope"), addParsed.GetValue("word-set"), Names(addParsed.GetValue("words")),
                        addParsed.GetValue("effect"), ParseBacklogNumber(addParsed.GetValue("rung")), addParsed.GetValue("guide"),
                        Names(addParsed.GetValue("label")), Names(addParsed.GetValue("blocked-by")), Names(addParsed.GetValue("cite")),
                        addParsed.GetFlag("question"), addTried), actor));
                    break;
                }
                case "backlog list":
                {
                    var listParsed = CliOptionParser.Parse(SyntaxFor(backlogName), rest, commandWordCount: 1, enforceGroups: false);
                    if (!listParsed.Ok) return Usage(UsageLineFor(backlogName), asJson);
                    int? backlogLimit = null;
                    if (listParsed.HasOption("limit"))
                    {
                        if (!PagingFlags.TryLimit(listParsed.GetValue("limit"), 0, out var backlogLimitNumber))
                            return PagingUsage(PagingFlags.LimitMessage);
                        backlogLimit = backlogLimitNumber;
                    }
                    if (listParsed.GetValue("group-by") == "true")
                        return Usage("--group-by takes a label prefix, such as layer:. " + UsageLineFor(backlogName), asJson);
                    result = RenderCommand(BacklogCommands.List(new ListBacklogRequest(listParsed.GetValue("project")!, CliProductVersion(),
                        listParsed.GetFlag("open"), listParsed.GetFlag("closed"), listParsed.GetValue("outcome"),
                        listParsed.GetFlag("question"), listParsed.GetValue("needs-decision"), listParsed.GetValue("stage"),
                        listParsed.GetValue("label"), listParsed.GetValue("parent"), listParsed.GetFlag("blocked"),
                        listParsed.GetValue("blocked-by"), listParsed.GetValue("found-during"), listParsed.GetValue("cursor"),
                        backlogLimit, listParsed.GetValue("group-by"))));
                    break;
                }
                case "backlog show":
                {
                    var showParsed = CliOptionParser.Parse(SyntaxFor(backlogName), rest, commandWordCount: 1);
                    if (!showParsed.Ok) return Usage(UsageLineFor(backlogName), asJson);
                    result = RenderCommand(BacklogCommands.Show(new ShowBacklogItemRequest(
                        showParsed.GetValue("project")!, CliProductVersion(), showParsed.Positionals[0])));
                    break;
                }
                case "backlog edit":
                {
                    var editParsed = CliOptionParser.Parse(SyntaxFor(backlogName), rest, commandWordCount: 1, enforceGroups: false);
                    if (!editParsed.Ok) return Usage(UsageLineFor(backlogName), asJson);
                    if (!TryParseRungTried(editParsed.GetValue("rung-tried"), out var editTried))
                        return Usage("--rung-tried takes whole numbers from 1, separated by commas. " + UsageLineFor(backlogName), asJson);
                    if (editParsed.HasOption("at") && ParseBacklogNumber(editParsed.GetValue("at")) is null)
                        return Usage("--at takes a whole number from 1. " + UsageLineFor(backlogName), asJson);
                    if (editParsed.HasOption("rung") && ParseBacklogNumber(editParsed.GetValue("rung")) is null)
                        return Usage("--rung takes a whole number from 1. " + UsageLineFor(backlogName), asJson);
                    result = RenderCommand(BacklogCommands.Edit(new EditBacklogItemRequest(editParsed.GetValue("project")!, CliProductVersion(),
                        editParsed.Positionals[0], editParsed.GetValue("title"), editParsed.GetValue("intent"), editParsed.GetValue("scope"),
                        editParsed.GetValue("parent"), editParsed.GetFlag("no-parent"), ParseBacklogNumber(editParsed.GetValue("at")),
                        ParseBacklogNumber(editParsed.GetValue("rung")), editParsed.GetValue("guide"), editTried), actor));
                    break;
                }
                case "backlog label add":
                case "backlog label remove":
                {
                    var blLabelParsed = CliOptionParser.Parse(SyntaxFor(backlogName), rest, commandWordCount: 2);
                    if (!blLabelParsed.Ok || Names(blLabelParsed.Positionals[1]) is not { Length: > 0 } labelNames)
                        return Usage(UsageLineFor(backlogName), asJson);
                    result = RenderCommand(labelSub == "add"
                        ? BacklogCommands.AddLabels(new AddBacklogLabelRequest(
                            blLabelParsed.GetValue("project")!, CliProductVersion(), blLabelParsed.Positionals[0], labelNames), actor)
                        : BacklogCommands.RemoveLabels(new RemoveBacklogLabelRequest(
                            blLabelParsed.GetValue("project")!, CliProductVersion(), blLabelParsed.Positionals[0], labelNames), actor));
                    break;
                }
                case "backlog label define":
                {
                    var defineParsed = CliOptionParser.Parse(SyntaxFor(backlogName), rest, commandWordCount: 2);
                    if (!defineParsed.Ok) return Usage(UsageLineFor(backlogName), asJson);
                    result = RenderCommand(BacklogCommands.DefineLabel(new DefineBacklogLabelRequest(
                        defineParsed.GetValue("project")!, CliProductVersion(), defineParsed.Positionals[0],
                        defineParsed.GetValue("description")!)));
                    break;
                }
                case "backlog label list":
                {
                    var labelListParsed = CliOptionParser.Parse(SyntaxFor(backlogName), rest, commandWordCount: 2);
                    if (!labelListParsed.Ok) return Usage(UsageLineFor(backlogName), asJson);
                    result = RenderCommand(BacklogCommands.ListLabels(new ListBacklogLabelsRequest(
                        labelListParsed.GetValue("project")!, CliProductVersion())));
                    break;
                }
                case "backlog export":
                {
                    var exportParsed = CliOptionParser.Parse(SyntaxFor(backlogName), rest, commandWordCount: 1, enforceGroups: false);
                    if (!exportParsed.Ok) return Usage(UsageLineFor(backlogName), asJson);
                    result = RenderCommand(BacklogCommands.Export(new ExportBacklogRequest(
                        exportParsed.GetValue("project")!, CliProductVersion(),
                        exportParsed.GetValue("out"), exportParsed.GetFlag("force")), actor));
                    break;
                }
                case "backlog import":
                {
                    var importParsed = CliOptionParser.Parse(SyntaxFor(backlogName), rest, commandWordCount: 1);
                    if (!importParsed.Ok) return Usage(UsageLineFor(backlogName), asJson);
                    result = RenderCommand(BacklogCommands.Import(new ImportBacklogRequest(
                        importParsed.GetValue("project")!, CliProductVersion(), importParsed.GetValue("file")!), actor));
                    break;
                }
                default:
                    if (backlogName is not ("backlog close" or "backlog link" or "backlog unlink"))
                        return Usage("Usage: motif backlog (add | list | show | edit | close | label | link | unlink | export | import) ... --project <fwdata>", asJson);
                    var blMetaParsed = CliOptionParser.Parse(SyntaxFor(backlogName), rest, commandWordCount: 1, enforceGroups: false);
                    if (!blMetaParsed.Ok)
                        return Usage(UsageLineFor(backlogName), asJson);
                    var backlogProject = blMetaParsed.GetValue("project")!;
                    var backlogItemId = blMetaParsed.Positionals[0];
                    switch (backlogName)
                    {
                        case "backlog close":
                            result = RenderCommand(BacklogCommands.Close(new CloseBacklogItemRequest(backlogProject, CliProductVersion(), backlogItemId,
                                blMetaParsed.GetFlag("done"), blMetaParsed.GetValue("answer"), blMetaParsed.GetValue("guide"),
                                blMetaParsed.GetValue("drop"), blMetaParsed.GetValue("superseded-by"),
                                blMetaParsed.GetValue("merged-into"), blMetaParsed.GetFlag("cascade")), actor));
                            break;
                        case "backlog link":
                            result = RenderCommand(BacklogCommands.Link(new LinkBacklogItemRequest(backlogProject, CliProductVersion(), backlogItemId,
                                blMetaParsed.GetValue("blocked-by"), blMetaParsed.GetValue("found-during"),
                                blMetaParsed.GetValue("follow-up-of"), blMetaParsed.GetValue("resolved-by"),
                                blMetaParsed.GetValue("guide"), blMetaParsed.GetValue("needs-decision"),
                                blMetaParsed.GetValue("ask")), actor));
                            break;
                        case "backlog unlink":
                            result = RenderCommand(BacklogCommands.Unlink(new UnlinkBacklogItemRequest(backlogProject, CliProductVersion(), backlogItemId,
                                blMetaParsed.GetValue("blocked-by"), blMetaParsed.GetValue("found-during"),
                                blMetaParsed.GetValue("follow-up-of"), blMetaParsed.GetValue("resolved-by"),
                                blMetaParsed.GetValue("guide"), blMetaParsed.GetValue("needs-decision"),
                                blMetaParsed.GetValue("answer")), actor));
                            break;
                        default:
                            return Usage("Usage: motif backlog (add | list | show | edit | close | label | link | unlink | export | import) ... --project <fwdata>", asJson);
                    }
                    break;
            }
            break;
        }

        case "hypothesis":
        {
            var sub = positionals.Count > 0 ? positionals[0] : "";
            var hypothesisId = positionals.Count > 1 ? positionals[1] : null;
            string[]? Split(string? list) => list?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            switch (sub)
            {
                case "add":
                {
                    var addParsed = CliOptionParser.Parse(SyntaxFor("hypothesis add"), rest, commandWordCount: 1);
                    if (!addParsed.Ok)
                        return Usage(UsageLineFor("hypothesis add"), asJson);
                    var hypAddProject = addParsed.GetValue("project")!;
                    var addFile = addParsed.GetValue("file")!;
                    if (GuardInputRead(addFile, hypAddProject, "file") is { } addRefused)
                    {
                        result = RenderCommand(CommandOutcome<object>.Refused(addRefused));
                        break;
                    }
                    if (!File.Exists(addFile))
                        return Usage(UsageLineFor("hypothesis add"), asJson);
                    try
                    {
                        var draft = JsonSerializer.Deserialize<HypothesisDraft>(File.ReadAllText(addFile), HypothesisFileOptions)!;
                        result = RenderCommand(HypothesisCommands.Add(new AddHypothesisRequest(hypAddProject, CliProductVersion(), draft)));
                    }
                    catch (Exception exception) when (exception is JsonException or NullReferenceException)
                    {
                        return Usage($"The file '{addFile}' is not a valid hypothesis record. " + UsageLineFor("hypothesis add"), asJson);
                    }
                    break;
                }
                case "test":
                {
                    var hypTestParsed = CliOptionParser.Parse(SyntaxFor("hypothesis test"), rest, commandWordCount: 1, enforceGroups: false);
                    if (!hypTestParsed.Ok)
                        return Usage("Usage: motif hypothesis (add | test | decide | link | grade | answer | neighbours | report) ... --project <fwdata>", asJson);
                    var hypothesisProject = hypTestParsed.GetValue("project")!;
                    var nonWords = hypTestParsed.GetValue("non-words");
                    if (hypTestParsed.HasOption("non-words") && string.IsNullOrWhiteSpace(nonWords))
                        return Usage(UsageLineFor("hypothesis test"), asJson);
                    var hypothesisFile = hypTestParsed.GetValue("file");
                    if (GuardInputRead(hypothesisFile, hypothesisProject, "file") is { } hypothesisRefused)
                    {
                        result = RenderCommand(CommandOutcome<object>.Refused(hypothesisRefused));
                        break;
                    }
                    if (hypothesisFile is null ? nonWords is null : !File.Exists(hypothesisFile))
                        return Usage(UsageLineFor("hypothesis test"), asJson);
                    var fileJson = hypothesisFile is null ? "{}" : File.ReadAllText(hypothesisFile);
                    try
                    {
                        var testRecord = JsonSerializer.Deserialize<HypothesisTestResult>(fileJson, HypothesisFileOptions)!;
                        result = RenderCommand(HypothesisCommands.RecordTest(new RecordHypothesisTestRequest(hypothesisProject,
                            CliProductVersion(), hypTestParsed.Positionals[0],
                            testRecord with { Command = hypTestParsed.GetValue("command") ?? testRecord.Command }, nonWords), actor));
                    }
                    catch (Exception exception) when (exception is JsonException or NullReferenceException)
                    {
                        return Usage($"The file '{hypothesisFile}' is not a valid test result record. " +
                            UsageLineFor("hypothesis test"), asJson);
                    }
                    break;
                }
                case "decide":
                {
                    var decideParsed = CliOptionParser.Parse(SyntaxFor("hypothesis decide"), rest, commandWordCount: 1);
                    if (!decideParsed.Ok)
                        return Usage(UsageLineFor("hypothesis decide"), asJson);
                    result = RenderCommand(HypothesisCommands.Decide(new DecideHypothesisRequest(
                        decideParsed.GetValue("project")!, CliProductVersion(), decideParsed.Positionals[0],
                        decideParsed.GetValue("status")!, decideParsed.GetValue("decision")!,
                        decideParsed.GetValue("superseded-by"), Split(decideParsed.GetValue("supersedes")))));
                    break;
                }
                case "link":
                    var hypLinkParsed = CliOptionParser.Parse(SyntaxFor("hypothesis link"), rest, commandWordCount: 1, enforceGroups: false);
                    if (!hypLinkParsed.Ok)
                        return Usage("Usage: motif hypothesis (add | test | decide | link | grade | answer | neighbours | report) ... --project <fwdata>", asJson);
                    result = RenderCommand(HypothesisCommands.Link(new LinkHypothesisRequest(hypLinkParsed.GetValue("project")!,
                        CliProductVersion(), hypLinkParsed.Positionals[0], Split(hypLinkParsed.GetValue("proposal")),
                        hypLinkParsed.GetValue("guide"), hypLinkParsed.GetValue("guide-section"),
                        hypLinkParsed.GetValue("guide-none"))));
                    break;
                case "grade":
                {
                    var gradeParsed = CliOptionParser.Parse(SyntaxFor("hypothesis grade"), rest, commandWordCount: 1);
                    if (!gradeParsed.Ok)
                        return Usage(UsageLineFor("hypothesis grade"), asJson);
                    int? Count(string name) => int.TryParse(gradeParsed.GetValue(name), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
                    double? Hours(string name) => double.TryParse(gradeParsed.GetValue(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var h) ? h : null;
                    foreach (var name in new[] { "word-questions", "objects-before", "types-before", "objects-after", "types-after" })
                        if (gradeParsed.HasOption(name) && Count(name) is null) return Usage(UsageLineFor("hypothesis grade"), asJson);
                    foreach (var name in new[] { "agent-hours", "alternative-hours" })
                        if (gradeParsed.HasOption(name) && Hours(name) is null) return Usage(UsageLineFor("hypothesis grade"), asJson);
                    result = RenderCommand(HypothesisCommands.Grade(new GradeHypothesisRequest(
                        gradeParsed.GetValue("project")!, CliProductVersion(), gradeParsed.Positionals[0],
                        gradeParsed.GetValue("sealed-verdict"), gradeParsed.GetValue("verdict-source"),
                        Count("word-questions"), Count("objects-before"), Count("types-before"),
                        Count("objects-after"), Count("types-after"), Hours("agent-hours"), Hours("alternative-hours"))));
                    break;
                }
                case "answer":
                {
                    var answerParsed = CliOptionParser.Parse(SyntaxFor("hypothesis answer"), rest, commandWordCount: 1);
                    if (!answerParsed.Ok || !int.TryParse(answerParsed.GetValue("question"), out var questionNumber))
                        return Usage(UsageLineFor("hypothesis answer"), asJson);
                    result = RenderCommand(HypothesisCommands.AnswerQuestion(new AnswerHypothesisQuestionRequest(
                        answerParsed.GetValue("project")!, CliProductVersion(), answerParsed.Positionals[0],
                        questionNumber, answerParsed.GetValue("answer")!)));
                    break;
                }
                case "neighbours":
                {
                    var neighboursParsed = CliOptionParser.Parse(
                        SyntaxFor("hypothesis neighbours"), rest, commandWordCount: 1, enforceGroups: false);
                    if (!neighboursParsed.Ok)
                        return Usage(UsageLineFor("hypothesis neighbours"), asJson);
                    int? neighbourLimit = null;
                    if (neighboursParsed.HasOption("limit"))
                    {
                        if (!PagingFlags.TryLimit(neighboursParsed.GetValue("limit"), 0, out var neighbourLimitNumber))
                            return PagingUsage(PagingFlags.LimitMessage);
                        neighbourLimit = neighbourLimitNumber;
                    }
                    var neighbourNextFlags = flags.Where(flag => flag.Key is not ("out" or "force")).ToDictionary(flag => flag.Key, flag => flag.Value);
                    result = RenderCommand(HypothesisCommands.Neighbours(new HypothesisNeighboursRequest(
                        neighboursParsed.GetValue("project")!, CliProductVersion(), neighboursParsed.GetValue("change")!,
                        neighboursParsed.GetValue("environment"), neighboursParsed.GetValue("host-class"),
                        neighboursParsed.GetValue("slot"), neighbourLimit, neighboursParsed.GetValue("cursor"),
                        neighboursParsed.GetValue("out"), neighboursParsed.GetFlag("force"),
                        next => PagingFlags.NextCommand("hypothesis neighbours", [], neighbourNextFlags, next, neighbourLimit)), actor));
                    break;
                }
                case "report":
                {
                    var reportParsed = CliOptionParser.Parse(
                        SyntaxFor("hypothesis report"), rest, commandWordCount: 1, enforceGroups: false);
                    if (!reportParsed.Ok)
                        return Usage(UsageLineFor("hypothesis report"), asJson);
                    result = RenderCommand(HypothesisCommands.Report(new HypothesisReportRequest(
                        reportParsed.GetValue("project")!, CliProductVersion(), reportParsed.GetValue("kind")!,
                        reportParsed.GetValue("out"), reportParsed.GetFlag("force")), actor));
                    break;
                }
                default:
                    return Usage("Usage: motif hypothesis (add | test | decide | link | grade | answer | neighbours | report) ... --project <fwdata>", asJson);
            }
            break;
        }

        case "wordform":
        {
            var wordformCommand = positionals.Count > 0 ? positionals[0] : "";
            if (wordformCommand == "dispose" && flags.ContainsKey("from-file"))
            {
                var bulkParsed = CliOptionParser.Parse(SyntaxFor("wordform dispose --from-file"), rest, commandWordCount: 1);
                if (!bulkParsed.Ok)
                    return Usage(UsageLineFor("wordform dispose --from-file"), asJson);
                if (commandPolicy.AutonomousEnabled && bulkParsed.HasOption("by"))
                    return Usage("--by cannot be used with --autonomous: an Autonomous call is recorded as the Motif assistant.", asJson);
                var bulkBy = commandPolicy.AutonomousEnabled
                    ? SIL.Motif.Worker.Store.CorpusWordOpinionAgents.Assistant
                    : bulkParsed.GetValue("by");
                string? inputFormat = null;
                var outputLines = false;
                if (bulkParsed.TryGetValue("format", out var bulkFormat))
                {
                    if (bulkFormat == "json") outputLines = true;
                    else if (bulkFormat is "tsv" or "jsonl" or "ledger") inputFormat = bulkFormat;
                    else return Usage("--format must be tsv, jsonl or ledger (the file's format) or json (one JSON object per row).", asJson);
                }
                var bulk = WordTypeDispositionCommands.RecordFromFile(new DisposeFromFileRequest(
                    bulkParsed.GetValue("project")!, CliProductVersion(), bulkParsed.GetValue("from-file")!,
                    inputFormat, bulkParsed.GetFlag("replace"), bulkParsed.GetFlag("dry-run"), outputLines, bulkBy), actor);
                result = RenderCommand(bulk, successAsJson: !outputLines);
                if (outputLines && bulk.Succeeded)
                    result = result with { Output = DispositionRenderer.RenderFromFileLines(bulk.Value!) };
                // The per-row results are the answer, so the tail prints them to stdout although some row was refused.
                if (bulk.Value is { Refused: > 0 })
                {
                    resultsOnStdout = true;
                    result = result with { ExitCode = FailureEnvelope.ExitCodeFor(FailureReason.Refused), Reason = FailureReason.Refused };
                }
                break;
            }
            if (wordformCommand is not ("dispose" or "undispose"))
                return Usage("Usage: motif wordform (dispose | undispose) <form>... --project <fwdata>", asJson);
            var wfParsed = CliOptionParser.Parse(SyntaxFor("wordform " + wordformCommand), rest, commandWordCount: 1);
            if (!wfParsed.Ok)
                return Usage(UsageLineFor("wordform " + wordformCommand), asJson);
            if (commandPolicy.AutonomousEnabled && wfParsed.HasOption("by"))
                return Usage("--by cannot be used with --autonomous: an Autonomous call is recorded as the Motif assistant.", asJson);
            var dispositionBy = commandPolicy.AutonomousEnabled
                ? SIL.Motif.Worker.Store.CorpusWordOpinionAgents.Assistant
                : wfParsed.GetValue("by");
            var wordForms = wfParsed.Positionals.ToArray();
            if (wordformCommand == "undispose")
            {
                result = RenderCommand(WordTypeDispositionCommands.Clear(new UndisposeWordFormsRequest(
                    wfParsed.GetValue("project")!, CliProductVersion(), wordForms, wfParsed.GetValue("reason"), dispositionBy)));
                break;
            }
            result = RenderCommand(WordTypeDispositionCommands.Record(new DisposeWordFormsRequest(
                wfParsed.GetValue("project")!, CliProductVersion(), wordForms, wfParsed.GetValue("as")!,
                wfParsed.GetValue("evidence")!, wfParsed.GetValue("intended"), wfParsed.GetFlag("replace"), dispositionBy)));
            break;
        }

        case "coverage":
        {
            var coverageUsage = UsageLineFor("coverage");
            var coverageParsed = CliOptionParser.Parse(SyntaxFor("coverage"), rest, enforceGroups: false);
            if (!coverageParsed.Ok)
                return Usage(coverageUsage, asJson);
            int? coverageLimit = null;
            if (coverageParsed.TryGetValue("limit", out var coverageLimitText))
            {
                if (!int.TryParse(coverageLimitText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedLimit))
                    return Usage("--limit must be a positive integer.", asJson);
                coverageLimit = parsedLimit;
            }
            result = RenderCommand(CoverageCommands.Coverage(new CoverageRequest(
                coverageParsed.GetValue("project")!, CliProductVersion(), coverageParsed.GetValue("ledger")!,
                coverageParsed.GetValue("sidecar")!, coverageParsed.GetValue("frequency")!,
                coverageParsed.GetValue("frequency-format"), coverageParsed.GetValue("audit-dir"),
                coverageParsed.GetValue("protected"), coverageLimit, coverageParsed.GetFlag("tokens"),
                coverageParsed.GetValue("out"), coverageParsed.GetFlag("force")), actor,
                JobRunnerLaunchOptions.ResolveParserPath(), Warn));
            break;
        }

        case "disposition":
        {
            var dispositionUsage = "Usage: motif disposition (show <form> | list) --project <fwdata>";
            var dispositionCommand = positionals.Count > 0 ? positionals[0] : "";
            if (dispositionCommand is not ("show" or "list"))
                return Usage(dispositionUsage, asJson);
            var dispositionParsed = CliOptionParser.Parse(SyntaxFor("disposition " + dispositionCommand), rest, commandWordCount: 1);
            if (!dispositionParsed.Ok)
                return Usage(dispositionUsage, asJson);
            if (dispositionCommand == "show")
            {
                result = RenderCommand(WordTypeDispositionCommands.Show(new ShowDispositionRequest(
                    dispositionParsed.GetValue("project")!, CliProductVersion(), dispositionParsed.Positionals[0])));
                break;
            }
            if (dispositionParsed.TryGetValue("format", out var dispositionFormat))
            {
                if (dispositionFormat is not ("table" or "json")) return Usage("--format must be table or json.", asJson);
                if (dispositionFormat == "json") asJson = true;
            }
            int? dispositionLimit = null;
            if (dispositionParsed.HasOption("limit"))
            {
                if (!PagingFlags.TryLimit(dispositionParsed.GetValue("limit"), 0, out var dispositionLimitNumber))
                    return PagingUsage(PagingFlags.LimitMessage);
                dispositionLimit = dispositionLimitNumber;
            }
            string? dispositionCursor = null;
            if (dispositionParsed.TryGetValue("cursor", out var dispositionCursorText))
            {
                if (dispositionCursorText == "true" || !ResultPaging.TryOffset(dispositionCursorText, out _))
                    return PagingUsage(PagingFlags.CursorMessage);
                dispositionCursor = dispositionCursorText;
            }
            result = RenderCommand(WordTypeDispositionCommands.List(new ListDispositionsRequest(
                dispositionParsed.GetValue("project")!, CliProductVersion(), dispositionParsed.GetValue("as"),
                dispositionLimit, dispositionCursor)));
            break;
        }

        case "warnings":
            var warningsParsed = CliOptionParser.Parse(SyntaxFor("warnings"), rest, enforceGroups: false);
            if (!warningsParsed.Ok ||
                warningsParsed.TryGetValue("kind", out var warningKind) && string.IsNullOrWhiteSpace(warningKind))
                return Usage(UsageLineFor("warnings"), asJson);
            var (warningsWindow, warningsPagingRefusal) = PagingFlags.Read(flags, ResultPaging.HeavyRowLimit);
            if (warningsPagingRefusal is not null)
            {
                result = RenderCommand(CommandOutcome<WarningsResponse>.Refused(warningsPagingRefusal));
                break;
            }
            result = RenderCommand(WarningsCommand.Warnings(new WarningsRequest(
                warningsParsed.GetValue("project")!, warningsParsed.GetValue("kind"), warningsParsed.GetFlag("left-out"),
                warningsParsed.GetValue("proposal"))).Then(warnings => PagingFlags.Paged(warnings, warningsWindow, flags, "warnings", actor,
                (all, offset, rows) => all.Window(offset, rows), all => all.Findings.Count, (page, step) => page.WithNextStep(step),
                (page, receipt) => page with { Out = receipt })));
            break;

        case "difference":
            if (positionals is ["produce"])
            {
                var diffParsed = CliOptionParser.Parse(SyntaxFor("difference produce"), rest, commandWordCount: 1, enforceGroups: false);
                if (!diffParsed.Ok)
                    return Usage(UsageLineFor("difference produce"), asJson);
                if (!PagingFlags.TryOptionalLimit(diffParsed.GetValue("limit"), out var differenceLimit))
                    return PagingUsage(PagingFlags.LimitMessage);
                if (diffParsed.TryGetValue("cursor", out var differenceCursor) &&
                    (differenceCursor == "true" || !ResultPaging.TryStamped(differenceCursor, out _, out var differenceStamp) || differenceStamp is null))
                    return PagingUsage(PagingFlags.CursorMessage);
                result = RenderCommand(ProposalDifferenceCommands.ProduceRead(new ProposalDifferenceProduceRequest(
                    diffParsed.GetValue("project")!, diffParsed.GetValue("proposal")!, diffParsed.GetValue("text")!,
                    diffParsed.GetValue("job"), diffParsed.GetValue("cursor"), differenceLimit, diffParsed.GetValue("word"),
                    diffParsed.GetFlag("saved")),
                    diffParsed.GetValue("reference") ?? ProposalDifferenceReferences.Human), asJson);
                break;
            }
            return Usage(UsageLineFor("difference"), asJson);

        case "grammar":
            if (positionals.Count >= 1 && positionals[0] == "progress")
            {
                var grammarProgressParsed = CliOptionParser.Parse(SyntaxFor("grammar progress"), rest, commandWordCount: 1, enforceGroups: false);
                if (!grammarProgressParsed.Ok)
                    return Usage(UsageLineFor("grammar progress"), asJson);
                int? grammarProgressLimit = null;
                if (grammarProgressParsed.HasOption("limit"))
                {
                    if (!PagingFlags.TryLimit(grammarProgressParsed.GetValue("limit"), 0, out var grammarProgressLimitNumber))
                        return PagingUsage(PagingFlags.LimitMessage);
                    grammarProgressLimit = grammarProgressLimitNumber;
                }
                var progressNextFlags = flags.Where(flag => flag.Key is not ("out" or "force")).ToDictionary(flag => flag.Key, flag => flag.Value);
                result = RenderCommand(GrammarProgressCommand.Run(new GrammarProgressRequest(
                    grammarProgressParsed.GetValue("project")!, grammarProgressLimit,
                    grammarProgressParsed.GetValue("cursor"), grammarProgressParsed.GetValue("out"),
                    grammarProgressParsed.GetFlag("force"),
                    next => PagingFlags.NextCommand("grammar progress", [], progressNextFlags, next, grammarProgressLimit)), actor));
                break;
            }
            if (positionals.Count >= 1 && positionals[0] == "duplication")
            {
                var duplicationParsed = CliOptionParser.Parse(SyntaxFor("grammar duplication"), rest, commandWordCount: 1);
                if (!duplicationParsed.Ok)
                    return Usage(UsageLineFor("grammar duplication"), asJson);
                int? duplicationLimit = null;
                if (duplicationParsed.HasOption("limit"))
                {
                    if (!PagingFlags.TryLimit(duplicationParsed.GetValue("limit"), 0, out var duplicationLimitNumber))
                        return PagingUsage(PagingFlags.LimitMessage);
                    duplicationLimit = duplicationLimitNumber;
                }
                var duplicationNextFlags = flags.ToDictionary(flag => flag.Key, flag => flag.Value);
                result = RenderCommand(GrammarDuplicationCommand.Run(new GrammarDuplicationRequest(
                    duplicationParsed.GetValue("project")!, duplicationLimit, duplicationParsed.GetValue("cursor"),
                    next => PagingFlags.NextCommand("grammar duplication", [], duplicationNextFlags, next, duplicationLimit))));
                break;
            }
            if (positionals.Count < 1 || positionals[0] != "check")
                return Usage(UsageLineFor("grammar check"), asJson);
            var grammarCheckParsed = CliOptionParser.Parse(SyntaxFor("grammar check"), rest, commandWordCount: 1, enforceGroups: false);
            if (!grammarCheckParsed.Ok)
                return Usage(UsageLineFor("grammar check"), asJson);
            StoredAnalysisComparison? storedAnalyses = null;
            if (grammarCheckParsed.TryGetValue("stored-analyses", out var storedAnalysesWord))
            {
                storedAnalyses = storedAnalysesWord switch
                {
                    "budget" => StoredAnalysisComparison.Budget,
                    "all" => StoredAnalysisComparison.All,
                    "off" => StoredAnalysisComparison.Off,
                    _ => null,
                };
                if (storedAnalyses is null) return Usage(UsageLineFor("grammar check"), asJson);
            }
            var (checkWindow, checkPagingRefusal) = PagingFlags.Read(flags, ResultPaging.HeavyRowLimit);
            if (checkPagingRefusal is not null)
            {
                result = RenderCommand(CommandOutcome<GrammarCheckResponse>.Refused(checkPagingRefusal));
                break;
            }
            result = RunWithConsoleCancellation(token => RenderCommand(
                GrammarCheckQuery.Query(new GrammarCheckRequest(grammarCheckParsed.GetValue("project")!, StoredAnalyses: storedAnalyses), token)
                    .Then(check => PagingFlags.Paged(check, checkWindow, flags, "grammar check", actor, (all, offset, rows) => all.Window(offset, rows),
                        all => all.Findings.Count, (page, step) => page.WithNextStep(step), (page, receipt) => page with { Out = receipt }))));
            break;

        case "activity":
            var activityParsed = CliOptionParser.Parse(SyntaxFor("activity"), rest);
            if (!activityParsed.Ok)
                return Usage(UsageLineFor("activity"), asJson);
            if (!PagingFlags.TryOptionalLimit(activityParsed.GetValue("limit"), out var activityLimit))
                return PagingUsage(PagingFlags.LimitMessage);
            result = RenderCommand(ActivityQuery.Read(
                new ActivityRequest(activityParsed.GetValue("log")!, activityLimit, activityParsed.GetValue("cursor")),
                SIL.Motif.Mcp.ToolProfile.Builtin.Tools.Select(selection => selection.Tool), actor));
            break;


        case "forms" when positionals.FirstOrDefault() == "transduce":
        {
            var transduceParsed = CliOptionParser.Parse(SyntaxFor("forms transduce"), rest, commandWordCount: 1, enforceGroups: false);
            if (transduceParsed.TryGetValue("print-example", out var exampleName))
            {
                var example = transduceParsed.Ok &&
                    transduceParsed.Values.Keys.All(key => key is "print-example" or "pick") &&
                    transduceParsed.Positionals.Count == 0 && exampleName != "true"
                    ? HelpCatalog.ReadExample(exampleName) : null;
                if (example is not null) { result = new CommandResult(0, example); break; }
                return Usage("Usage: motif " + UsageLineFor("forms transduce") + " Examples: " + string.Join(", ", HelpCatalog.ExampleNames()) + ".", asJson);
            }
            if (!transduceParsed.Ok ||
                !transduceParsed.TryGetValue("project", out var transduceProject) ||
                !transduceParsed.TryGetValue("from", out var transduceFrom) ||
                !transduceParsed.TryGetValue("to", out var transduceTo) ||
                transduceParsed.HasOption("converter") == transduceParsed.HasOption("converter-rules") ||
                transduceParsed.GetValue("converter-rules") == "true" || transduceParsed.GetValue("kinds") == "true" ||
                transduceParsed.Positionals.Count != 0 ||
                transduceFrom == "true" || transduceTo == "true" || transduceParsed.GetValue("converter") == "true" ||
                transduceParsed.GetValue("draft") == "true" ||
                transduceParsed.TryGetValue("guide", out var transduceGuide) &&
                (transduceGuide == "true" || SIL.Motif.Host.GuideCitation.ParseList(transduceGuide).Count == 0))
                return Usage("Usage: motif " + UsageLineFor("forms transduce"), asJson);
            // --write stages a grammar change like any compose, so --guide cites its sections.
            using var transduceGuideScope = transduceParsed.TryGetValue("guide", out var transduceCited)
                ? SIL.Motif.Host.GuideCitation.Enter(SIL.Motif.Host.GuideCitation.ParseList(transduceCited)) : null;
            result = RenderCommand(FormsTransduceCommand.Run(new FormsTransduceRequest(transduceProject, transduceFrom, transduceTo,
                transduceParsed.GetValue("converter"), transduceParsed.GetFlag("overwrite"), transduceParsed.GetFlag("write"),
                transduceParsed.GetValue("draft"), transduceParsed.GetValue("converter-rules"), transduceParsed.GetValue("kinds")), actor));
            break;
        }

        case "explain":
        {
            var explainParsed = CliOptionParser.Parse(SyntaxFor("explain"), rest, enforceGroups: false);
            string? Text(string name) => explainParsed.TryGetValue(name, out var value) && value != "true" ? value : null;
            long? Number(string name) => long.TryParse(Text(name), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : null;
            if (!explainParsed.Ok ||
                explainParsed.Values.Keys.All(flag => flag is "json" or "format" or "autonomous" or "pick") ||
                new[] { "max-paths", "max-work", "timeout-ms", "limit" }.Any(name => explainParsed.HasOption(name) && Number(name) is null) ||
                explainParsed.GetValue("format") is { } explainFormat && (explainFormat != "md" || asJson))
                return Usage("Usage: motif " + UsageLineFor("explain"), asJson);
            var explainRequest = new ExplainRequest(Text("project"), Text("word"), Text("morpheme"),
                CleanRepeatedValues(explainParsed.GetValues("with")), CleanRepeatedValues(explainParsed.GetValues("expect")), Text("batch"), Text("load"),
                Text("at"), Text("vs"), Text("show"), (int?)Number("max-paths"), Number("max-work"), (int?)Number("timeout-ms"),
                Text("out"), explainParsed.GetFlag("force"), Text("cursor"), (int?)Number("limit"));
            if ((explainRequest.Cursor is not null || explainRequest.Limit is not null) && !asJson)
                return Usage("--cursor and --limit page the JSON answer; add --json. Usage: motif " + UsageLineFor("explain"), asJson);
            result = RunWithConsoleCancellation(token => RenderExplain(ExplainQuery.Run(explainRequest, actor, token, Progress), explainRequest));
            break;
        }

        case "selection":
            if (positionals.Count != 1)
                return Usage(UsageLineFor("selection show") + " OR " + UsageLineFor("selection set-default") +
                    " OR " + UsageLineFor("selection set-parsimony") + " OR " + UsageLineFor("selection set-limits"), asJson);
            switch (positionals[0])
            {
                case "show":
                    var selShowParsed = CliOptionParser.Parse(SyntaxFor("selection show"), rest, commandWordCount: 1);
                    if (!selShowParsed.Ok)
                        return Usage(UsageLineFor("selection show"), asJson);
                    result = RenderCommand(SelectionCommands.ReadDefault(
                        new ReadDefaultSelectionRequest(selShowParsed.GetValue("project")!)));
                    break;
                case "set-default":
                    var selDefaultParsed = CliOptionParser.Parse(
                        SyntaxFor("selection set-default"), rest, commandWordCount: 1, enforceGroups: false);
                    if (!selDefaultParsed.Ok ||
                        !TryParseGuidList(selDefaultParsed.GetValue("texts"), out var selectionTexts) ||
                        !TryParseGuidList(selDefaultParsed.GetValue("exclude-texts"), out var selectionExcludedTexts))
                        return Usage(UsageLineFor("selection set-default"), asJson);
                    var selectionProject = selDefaultParsed.GetValue("project")!;
                    IReadOnlyList<string> addedWords = selDefaultParsed.TryGetValue("add-words", out var addedWordsRaw)
                        ? addedWordsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        : Array.Empty<string>();
                    var wordsFilePath = selDefaultParsed.GetValue("words-file");
                    if (GuardInputRead(wordsFilePath, selectionProject, "words-file") is { } selectionWordsRefused)
                    {
                        result = RenderCommand(CommandOutcome<object>.Refused(selectionWordsRefused));
                        break;
                    }
                    var wordFile = WordListFile.ResolveWithCounts(addedWords, wordsFilePath);
                    if (!wordFile.Succeeded)
                    {
                        result = RenderCommand(wordFile);
                        break;
                    }
                    addedWords = wordFile.Value!.Words;
                    if (!TryReadSelectionLimits(selDefaultParsed, out var limits))
                        return Usage(UsageLineFor("selection set-default"), asJson);
                    var existingSelection = SelectionCommands.ReadDefault(new ReadDefaultSelectionRequest(selectionProject));
                    if (existingSelection.Value?.Selection is { } savedSelection)
                        limits = limits with { AssessBudgetSeconds = savedSelection.Limits.AssessBudgetSeconds };
                    result = RenderCommand(SelectionCommands.SetDefault(new SetDefaultSelectionRequest(
                        selectionProject, selDefaultParsed.GetValue("name")!, selectionTexts, addedWords, limits,
                        selDefaultParsed.GetValue("expected-revision"))
                        { WordList = wordFile.Value.List, ExcludedTextIds = selectionExcludedTexts }));
                    break;
                case "set-parsimony":
                    var selParsimonyParsed = CliOptionParser.Parse(SyntaxFor("selection set-parsimony"), rest, commandWordCount: 1);
                    if (!selParsimonyParsed.Ok ||
                        !TryParseGuidList(selParsimonyParsed.GetValue("texts"), out var parsimonyTexts) ||
                        selParsimonyParsed.HasOption("texts") && parsimonyTexts.Count == 0)
                        return Usage(UsageLineFor("selection set-parsimony"), asJson);
                    result = RenderCommand(SelectionCommands.SetParsimony(new SetParsimonySelectionRequest(
                        selParsimonyParsed.GetValue("project")!, selParsimonyParsed.GetValue("name")!,
                        selParsimonyParsed.HasOption("texts") ? parsimonyTexts : null)));
                    break;
                case "set-limits":
                    var selLimitsParsed = CliOptionParser.Parse(SyntaxFor("selection set-limits"), rest, commandWordCount: 1);
                    if (!selLimitsParsed.Ok || !TryReadSelectionLimits(selLimitsParsed, out var limitsForSelection))
                        return Usage(UsageLineFor("selection set-limits"), asJson);
                    var limitsProject = selLimitsParsed.GetValue("project")!;
                    var currentSelection = SelectionCommands.ReadDefault(new ReadDefaultSelectionRequest(limitsProject));
                    if (currentSelection.Value?.Selection is { } savedLimits)
                        limitsForSelection = limitsForSelection with { AssessBudgetSeconds = savedLimits.Limits.AssessBudgetSeconds };
                    result = RenderCommand(SelectionCommands.SetLimits(new SetSelectionLimitsRequest(
                        limitsProject, selLimitsParsed.GetValue("name")!,
                        selLimitsParsed.GetValue("expected-revision")!, limitsForSelection)));
                    break;
                default:
                    return Usage(UsageLineFor("selection show") + " OR " + UsageLineFor("selection set-default") +
                        " OR " + UsageLineFor("selection set-parsimony") + " OR " + UsageLineFor("selection set-limits"), asJson);
            }
            break;

        case "project":
            if (positionals is ["create"])
            {
                var createParsed = CliOptionParser.Parse(SyntaxFor("project create"), rest, commandWordCount: 1);
                if (!createParsed.Ok)
                    return Usage(UsageLineFor("project create"), asJson);
                var created = ProjectCreateCommand.Create(new ProjectCreateRequest(
                    createParsed.GetValue("into")!, createParsed.GetValue("name")!, createParsed.GetValue("vernacular")!,
                    createParsed.GetValue("vernacular-name"), createParsed.GetValue("word-forming"),
                    createParsed.GetValue("analysis")));
                if (created.Succeeded) RecordKnownProject(created.Value!.FwDataPath, ResolveRoot());
                result = RenderCommand(created);
                break;
            }
            if (positionals is ["word-forming"])
            {
                var wordFormingParsed = CliOptionParser.Parse(SyntaxFor("project word-forming"), rest, commandWordCount: 1);
                if (!wordFormingParsed.Ok)
                    return Usage(UsageLineFor("project word-forming"), asJson);
                result = RenderCommand(ProjectWordFormingCommand.Add(
                    new ProjectWordFormingRequest(wordFormingParsed.GetValue("project")!, wordFormingParsed.GetValue("add")!)));
                break;
            }
            if (positionals is ["tag"])
            {
                var tagHasSet = rest.TakeWhile(token => token != "--").Contains("--set", StringComparer.Ordinal);
                var tagParsed = CliOptionParser.Parse(SyntaxFor(tagHasSet ? "project tag --set" : "project tag"), rest, commandWordCount: 1);
                if (!tagParsed.Ok)
                    return Usage(tagHasSet ? UsageLineFor("project tag --set") : UsageLineFor("project tag") + " OR " + UsageLineFor("project tag --set"), asJson);
                result = RenderCommand(tagParsed.TryGetValue("set", out var newTag)
                    ? ProjectTagCommands.Set(new SetProjectTagRequest(tagParsed.GetValue("project")!, newTag))
                    : ProjectTagCommands.Read(new ReadProjectTagRequest(tagParsed.GetValue("project")!)));
                break;
            }
            if (positionals is ["copy"])
            {
                var copyParsed = CliOptionParser.Parse(SyntaxFor("project copy"), rest, commandWordCount: 1);
                if (!copyParsed.Ok)
                    return Usage(UsageLineFor("project copy"), asJson);
                result = RenderCommand(ProjectCopyCommand.Copy(new ProjectCopyRequest(
                    copyParsed.GetValue("project")!, copyParsed.GetValue("to")!,
                    copyParsed.GetFlag("with-store")), actor));
                break;
            }
            if (positionals is ["export"])
            {
                var exportParsed = CliOptionParser.Parse(SyntaxFor("project export"), rest, commandWordCount: 1);
                if (!exportParsed.Ok || exportParsed.GetValue("out") is not { Length: > 0 } exportOut)
                    return Usage(UsageLineFor("project export"), asJson);
                result = RenderCommand(ProjectExportCommand.ExportBackup(new ProjectExportRequest(
                    exportParsed.GetValue("project")!, exportOut,
                    exportParsed.GetValue("comment"), exportParsed.GetFlag("include-configuration"),
                    exportParsed.GetFlag("include-linked-files"), exportParsed.GetFlag("include-supporting-files"),
                    exportParsed.GetFlag("include-spell-check"), exportParsed.GetFlag("include-send-receive"),
                    exportParsed.GetFlag("force")), actor));
                break;
            }
            if (positionals is not ["initialize"])
                return Usage(UsageLineFor("project initialize"), asJson);
            var initParsed = CliOptionParser.Parse(SyntaxFor("project initialize"), rest, commandWordCount: 1, enforceRequired: false);
            if (!initParsed.Ok || !initParsed.TryGetValue("project", out var initializationProject))
                return Usage(UsageLineFor("project initialize"), asJson);
            result = RunWithConsoleCancellation(cancellationToken => RenderCommand(
                ProjectInitializationCommand.Initialize(
                    new ProjectInitializationRequest(initializationProject, initParsed.GetValue("confirm")),
                    ResolveRoot(), cancellationToken: cancellationToken)));
            break;

        case "progress":
            var progressParsed = CliOptionParser.Parse(SyntaxFor("progress"), rest);
            if (!progressParsed.Ok)
                return Usage(UsageLineFor("progress"), asJson);
            var progressIds = new List<Guid>();
            if (progressParsed.TryGetValue("texts", out var progressTexts))
                foreach (var value in progressTexts.Split(','))
                {
                    if (!TryObjectGuid(value, out var parsedText)) return Usage(UsageLineFor("progress"), asJson);
                    progressIds.Add(parsedText);
                }
            if (!PagingFlags.TryOptionalLimit(progressParsed.GetValue("limit"), out var progressLimit))
                return PagingUsage(PagingFlags.LimitMessage);
            var progressProject = progressParsed.GetValue("project")!;
            if (progressParsed.TryGetValue("source", out var progressSource))
            {
                if (progressParsed.HasOption("since-revision")) return Usage(UsageLineFor("progress"), asJson);
                result = RenderCommand(SourceProgressQuery.Query(progressProject, progressSource,
                    progressParsed.GetValue("detail") ?? "summary", progressLimit, progressParsed.GetValue("cursor")));
                break;
            }
            result = RenderCommand(ProgressQuery.Query(new ProgressRequest(progressProject,
                new ProgressScope("texts", progressIds), progressParsed.GetValue("detail") ?? "summary", progressLimit,
                progressParsed.GetValue("cursor"), progressParsed.GetValue("since-revision"))));
            break;

        case "texts":
            if (positionals is not ["list"])
                return Usage(UsageLineFor("texts list"), asJson);
            var textsParsed = CliOptionParser.Parse(SyntaxFor("texts list"), rest, commandWordCount: 1);
            if (!textsParsed.Ok)
                return Usage(UsageLineFor("texts list"), asJson);
            if (!PagingFlags.TryOptionalLimit(textsParsed.GetValue("limit"), out var textsLimit))
                return PagingUsage(PagingFlags.LimitMessage);
            result = RenderCommand(TextInventoryQuery.Query(new TextInventoryRequest(
                textsParsed.GetValue("project")!, textsLimit, textsParsed.GetValue("cursor"))));
            break;

        case "word":
            if (positionals.Count != 1 || positionals[0] != "read-state")
                return Usage(UsageLineFor("word read-state"), asJson);
            var readStateParsed = CliOptionParser.Parse(SyntaxFor("word read-state"), rest, commandWordCount: 1, enforceGroups: false);
            if (!readStateParsed.Ok)
                return Usage(UsageLineFor("word read-state"), asJson);
            var wantsRead = readStateParsed.GetFlag("read");
            var wantsUnread = readStateParsed.GetFlag("unread");
            if (!TryObjectGuid(readStateParsed.GetValue("text")!, out var readStateTextId) ||
                wantsRead && wantsUnread ||
                !TryParseReadOccurrences(readStateParsed.GetValue("occurrences"), readStateTextId,
                    out var readStateOccurrences))
                return Usage(UsageLineFor("word read-state"), asJson);
            if (readStateOccurrences is not null && !wantsRead && !wantsUnread)
                return Usage(UsageLineFor("word read-state"), asJson);
            if (!TryParseExpectedContext(readStateParsed.GetValue("expected-context"), out var readExpectedContext))
                return Usage("--expected-context must contain one ExpectedContext object.", asJson);
            bool? isRead = wantsRead ? true : wantsUnread ? false : null;
            result = RenderCommand(ReadStateCommands.Execute(new WordReadStateRequest(
                readStateParsed.GetValue("project")!, readStateTextId, readStateOccurrences, isRead)
                { ExpectedContext = readExpectedContext }));
            break;

        case "setup":
            if (positionals is not ["skip"])
                return Usage(UsageLineFor("setup skip"), asJson);
            var setupParsed = CliOptionParser.Parse(SyntaxFor("setup skip"), rest, commandWordCount: 1);
            if (!setupParsed.Ok)
                return Usage(UsageLineFor("setup skip"), asJson);
            result = RenderCommand(ProjectSetupCommands.Skip(new SkipSetupRequest(setupParsed.GetValue("project")!)));
            break;

        case "worker":
            if (positionals is not ["stop"])
                return Usage(UsageLineFor("worker stop"), asJson);
            var workerParsed = CliOptionParser.Parse(SyntaxFor("worker stop"), rest, commandWordCount: 1);
            if (!workerParsed.Ok)
                return Usage(UsageLineFor("worker stop"), asJson);
            var workerRoot = workerParsed.GetValue("root");
            if (workerRoot is not null && string.IsNullOrWhiteSpace(workerRoot))
                return Usage(UsageLineFor("worker stop"), asJson);
            result = RenderCommand(WorkerStopCommand.Run(new WorkerStopRequest(
                workerParsed.GetValue("project"),
                workerRoot)));
            break;

        case "store":
            if (positionals is ["backup"])
            {
                var backupParsed = CliOptionParser.Parse(SyntaxFor("store backup"), rest, commandWordCount: 1);
                if (!backupParsed.Ok)
                    return Usage(UsageLineFor("store backup"), asJson);
                result = RenderCommand(StoreBackupCommand.Backup(
                    new StoreBackupRequest(backupParsed.GetValue("project")!, backupParsed.GetValue("to")), actor));
                break;
            }
            if (positionals is ["restore", ..])
            {
                var restoreParsed = CliOptionParser.Parse(SyntaxFor("store restore"), rest, commandWordCount: 1);
                if (!restoreParsed.Ok)
                    return Usage(UsageLineFor("store restore"), asJson);
                result = RenderCommand(StoreBackupCommand.Restore(new StoreRestoreRequest(
                    restoreParsed.GetValue("project")!, restoreParsed.Positionals[0], restoreParsed.GetFlag("force"))));
                break;
            }
            if (positionals is ["restore-point"])
            {
                var pointParsed = CliOptionParser.Parse(SyntaxFor("store restore-point"), rest, commandWordCount: 1);
                if (!pointParsed.Ok)
                    return Usage(UsageLineFor("store restore-point"), asJson);
                result = RenderCommand(ApplyRestorePoint.Restore(new StoreRestorePointRequest(pointParsed.GetValue("project")!)));
                break;
            }
            if (positionals is ["relocate"])
            {
                var relocateParsed = CliOptionParser.Parse(SyntaxFor("store relocate"), rest, commandWordCount: 1, enforceRequired: false);
                if (!relocateParsed.Ok || !relocateParsed.TryGetValue("project", out var relocateProject))
                    return Usage(UsageLineFor("store relocate"), asJson);
                var relocateOutcome = StoreRelocateCommand.Run(
                    new StoreRelocateRequest(relocateProject, relocateParsed.GetValue("confirm"),
                        relocateParsed.GetFlag("match-by-name")),
                    ResolveRoot());
                if (relocateOutcome.Succeeded && relocateOutcome.Value!.RegistrationFailure is { } registrationFailure)
                    Warn("warning: this project could not be recorded for background work (" +
                        registrationFailure.Message + "). Queued jobs will not run until it is.");
                result = RenderCommand(relocateOutcome);
                break;
            }
            if (positionals is not ["prune"])
                return Usage(UsageLineFor("store prune"), asJson);
            var pruneParsed = CliOptionParser.Parse(SyntaxFor("store prune"), rest, commandWordCount: 1);
            if (!pruneParsed.Ok)
                return Usage(UsageLineFor("store prune"), asJson);
            var pruneApply = pruneParsed.GetFlag("apply");
            var forgetMissing = pruneParsed.GetValue("forget-missing") switch
            {
                "true" or "all" => StorePruneRequest.AllMissing,
                var path => path,
            };
            result = RenderCommand(StorePruneCommand.Run(new StorePruneRequest(
                pruneParsed.GetValue("project")!, pruneApply, pruneParsed.GetValue("plan"), forgetMissing)));
            break;

        case "assess":
            var assessParsed = CliOptionParser.Parse(SyntaxFor("assess"), rest, enforceGroups: false);
            if (!assessParsed.Ok) return Usage(AssessUsage(), asJson);
            var assessProject = assessParsed.Positionals[0];
            var assessReplaces = assessParsed.GetValue("replaces");
            if (assessReplaces is not null && !CanonicalId.TryParse(assessReplaces, out _))
                return Usage(AssessUsage(), asJson);
            var assessRetryFailed = assessParsed.GetFlag("retry-failed");
            var hasAssessRetryWorkOver = assessParsed.HasOption("retry-work-over");
            var hasAssessRetrySource = assessParsed.TryGetValue("retry-source-assessment", out var assessRetrySource);
            if (hasAssessRetrySource != (assessRetryFailed || hasAssessRetryWorkOver))
                return Usage(AssessUsage(), asJson);
            if (hasAssessRetrySource && !CanonicalId.TryParse(assessRetrySource, out _))
                return Usage(AssessUsage(), asJson);
            if (!TryParseGuidList(assessParsed.GetValue("texts"), out var assessTextIds))
                return Usage(AssessUsage(), asJson);
            var assessWordsFile = assessParsed.GetValue("words");
            if (GuardInputRead(assessWordsFile, assessProject, "words") is { } assessWordsRefused)
            {
                result = RenderCommand(CommandOutcome<object>.Refused(assessWordsRefused));
                break;
            }
            var assessWordList = WordListFile.Resolve(null, assessWordsFile);
            if (!assessWordList.Succeeded)
            {
                result = RenderCommand(assessWordList);
                break;
            }
            var assessWords = assessWordList.Value!;
            var assessSummary = assessParsed.GetFlag("summary");
            var assessPageOffset = 0;
            int? assessPageLimit;
            if ((assessParsed.HasOption("cursor") || assessParsed.HasOption("limit")) && !assessSummary)
                return Usage(AssessUsage(), asJson);
            if (assessParsed.TryGetValue("cursor", out var assessCursorRaw) &&
                    (assessCursorRaw == "true" || !ResultPaging.TryOffset(assessCursorRaw, out assessPageOffset)))
                return PagingUsage(PagingFlags.CursorMessage);
            if (!PagingFlags.TryOptionalLimit(assessParsed.GetValue("limit"), out assessPageLimit) || assessPageLimit < 1)
                return PagingUsage(PagingFlags.LimitMessage);
            long? assessRetryWorkOver = null;
            if (hasAssessRetryWorkOver)
            {
                if (!long.TryParse(assessParsed.GetValue("retry-work-over"), out var assessRetryWorkOverLabel) ||
                    assessRetryWorkOverLabel < 0)
                    return Usage(AssessUsage(), asJson);
                assessRetryWorkOver = assessRetryWorkOverLabel;
            }
            int? assessTimeLimitMs = null;
            if (assessParsed.TryGetValue("time-limit-ms", out var assessTimeLimitRaw))
            {
                if (!int.TryParse(assessTimeLimitRaw, out var parsedTimeLimitMs) || parsedTimeLimitMs <= 0)
                    return Usage(AssessUsage(), asJson);
                assessTimeLimitMs = parsedTimeLimitMs;
            }
            int? assessBudgetSeconds = null;
            if (assessParsed.TryGetValue("max-seconds", out var assessBudgetRaw))
            {
                if (!int.TryParse(assessBudgetRaw, out var parsedBudget) || parsedBudget is < 60 or > 4294967)
                    return Usage(AssessUsage(), asJson);
                assessBudgetSeconds = parsedBudget;
            }
            ParserWorkLimit? assessParserWorkLimit = null;
            if (assessParsed.TryGetValue("parser-work-limit", out var assessParserWorkLimitRaw))
            {
                try { assessParserWorkLimit = ParserWorkLimit.Parse(assessParserWorkLimitRaw); }
                catch (FormatException) { return Usage(AssessUsage(), asJson); }
            }
            string? assessMaxWords = null;
            if (assessParsed.TryGetValue("max-words", out var assessMaxWordsRaw))
            {
                try { _ = MaxWordsLimit.Parse(assessMaxWordsRaw); }
                catch (Exception exception) when (exception is FormatException or ArgumentException)
                {
                    return Usage(AssessUsage(), asJson);
                }
                assessMaxWords = assessMaxWordsRaw;
            }
            string[]? assessCollect = null;
            if (assessParsed.TryGetValue("collect", out var assessCollectRaw))
            {
                var names = assessCollectRaw.Split(',', StringSplitOptions.TrimEntries);
                if (names.Any(string.IsNullOrEmpty))
                {
                    result = RenderCommand(CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                        "assess.collect-empty", FailureReason.InvalidArgument,
                        "Name at least one collector, or leave collect unset for the default.")));
                    break;
                }
                var uniqueNames = new List<string>(names.Length);
                var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var name in names)
                {
                    var canonicalName = Enum.TryParse<AssessmentKind>(name, ignoreCase: true, out var kind) &&
                        Enum.IsDefined(kind) ? kind.ToString() : name;
                    if (seenNames.Add(canonicalName)) uniqueNames.Add(canonicalName);
                }
                assessCollect = uniqueNames.ToArray();
            }
            var selectionWasRequested = assessParsed.GetFlag("all-wordforms") || assessParsed.HasOption("texts") ||
                assessWordsFile is not null || assessRetryFailed || assessRetryWorkOver is not null;
            var assessSelection = selectionWasRequested
                ? new SelectionRequest(assessParsed.GetFlag("all-wordforms"), assessTextIds,
                    assessWords, assessRetryFailed, assessRetryWorkOver, assessRetrySource)
                : null;
            using (var activityLease = MotifUpdateGate.TryAcquire())
            {
                if (activityLease is null)
                    return RefuseActivityDuringUpdate();
                result = RunWithConsoleCancellation(cancellationToken =>
                {
                    var request = new AssessRequest(assessProject, assessSelection, assessTimeLimitMs,
                        assessParserWorkLimit, assessReplaces,
                        assessBudgetSeconds, assessCollect, assessParsed.GetFlag("no-background"),
                        assessMaxWords);
                    var assessed = assess is null
                        ? AssessCommand.Assess(request, asJson ? null : progress => Progress(progress.Message),
                            cancellationToken)
                        : assess(request);
                    if (!assessSummary || !assessed.Succeeded) return RenderCommand(assessed);
                    alreadyRendered = true;
                    return CommandTextRenderer.RenderAssessSummary(
                        AssessSummary.Page(assessed.Value!, assessPageOffset, assessPageLimit, detailed: false), asJson);
                });
            }
            break;

        case "jobs":
            if (positionals.Count == 0)
                return Usage(JobsUsage(), asJson);
            switch (positionals[0])
            {
                case "wait":
                    var jobsWaitUsage = "Usage: motif " + UsageLineFor("jobs wait");
                    var jobsWaitParsed = CliOptionParser.Parse(SyntaxFor("jobs wait"), rest, commandWordCount: 1);
                    if (!jobsWaitParsed.Ok)
                        return Usage(jobsWaitUsage, asJson);
                    if (ParseWaitTimeoutValue(jobsWaitParsed.GetValue("wait-timeout-ms"), jobsWaitUsage, asJson, out var jobsWaitTimeout) is { } jobsWaitError)
                        return jobsWaitError;
                    var jobsWaitProject = jobsWaitParsed.GetValue("project")!;
                    var jobWaitWarnings = RunnerWarnings.Once(Warn);
                    var waitedJob = WaitWithConsoleCancellation(waitForTerminal, token => JobCommands.Wait(
                        new JobsWaitRequest(jobsWaitProject, jobsWaitParsed.Positionals[0], CliProductVersion(), jobsWaitTimeout, waitForTerminal),
                        token, waitForTerminal ? () => startRunner(jobsWaitProject, jobWaitWarnings) : null));
                    result = RenderCommand(waitedJob);
                    // The status stays on stdout; only the exit code says how the job ended.
                    if (result.ExitCode == 0 && waitedJob.Value?.Status is { } endedStatus)
                        jobWaitExit = JobWaitExitCode(endedStatus);
                    break;

                case "show":
                    var jobsShowUsage = "Usage: motif " + UsageLineFor("jobs show");
                    var jobsShowParsed = CliOptionParser.Parse(SyntaxFor("jobs show"), rest, commandWordCount: 1);
                    if (!jobsShowParsed.Ok)
                        return Usage(jobsShowUsage, asJson);
                    if (!PagingFlags.TryOptionalLimit(jobsShowParsed.GetValue("limit"), out var jobsShowLimit))
                        return PagingUsage(PagingFlags.LimitMessage);
                    var jobsShowProject = jobsShowParsed.GetValue("project")!;
                    var shownJob = JobCommands.Show(
                        new ShowJobRequest(jobsShowProject, jobsShowParsed.Positionals[0], CliProductVersion(),
                            jobsShowParsed.GetFlag("invocations"), jobsShowLimit, jobsShowParsed.GetValue("cursor")));
                    result = RenderCommand(shownJob);
                    // A job nobody is running would otherwise stay put until some other command queued work.
                    if (shownJob.Value is { } job && (job.ClaimLost || job.Status == SIL.Motif.Contract.Jobs.JobStatus.Queued))
                        startRunner(jobsShowProject, Warn);
                    break;

                case "assessments":
                    var jobsAssessmentsParsed = CliOptionParser.Parse(SyntaxFor("jobs assessments"), rest, commandWordCount: 1);
                    if (!jobsAssessmentsParsed.Ok)
                        return Usage("Usage: motif " + UsageLineFor("jobs assessments"), asJson);
                    result = RenderCommand(JobCommands.Assessments(
                        new JobAssessmentsRequest(jobsAssessmentsParsed.GetValue("project")!, jobsAssessmentsParsed.Positionals[0], CliProductVersion())));
                    break;

                case "list":
                    var jobsListParsed = CliOptionParser.Parse(SyntaxFor("jobs list"), rest, commandWordCount: 1);
                    if (!jobsListParsed.Ok)
                        return Usage("Usage: motif " + UsageLineFor("jobs list"), asJson);
                    if (!PagingFlags.TryOptionalLimit(jobsListParsed.GetValue("limit"), out var jobsListLimit))
                        return PagingUsage(PagingFlags.LimitMessage);
                    result = RenderCommand(JobCommands.ListAll(
                        new ListActiveJobsRequest(CliProductVersion(), jobsListLimit, jobsListParsed.GetValue("cursor"))));
                    break;

                case "cancel":
                    var jobsCancelParsed = CliOptionParser.Parse(SyntaxFor("jobs cancel"), rest, commandWordCount: 1);
                    if (!jobsCancelParsed.Ok)
                        return Usage("Usage: motif " + UsageLineFor("jobs cancel"), asJson);
                    result = RenderCommand(JobCommands.Cancel(
                        new CancelJobRequest(jobsCancelParsed.GetValue("project")!, jobsCancelParsed.Positionals[0], CliProductVersion())));
                    break;

                case "requeue":
                    var jobsRequeueParsed = CliOptionParser.Parse(SyntaxFor("jobs requeue"), rest, commandWordCount: 1);
                    if (!jobsRequeueParsed.Ok)
                        return Usage("Usage: motif " + UsageLineFor("jobs requeue"), asJson);
                    var jobsRequeueProject = jobsRequeueParsed.GetValue("project")!;
                    result = RenderCommand(JobCommands.Requeue(
                        new RequeueJobRequest(jobsRequeueProject, jobsRequeueParsed.Positionals[0], CliProductVersion())));
                    if (result.ExitCode == 0) startRunner(jobsRequeueProject, Warn);
                    break;

                case "move":
                    var jobsMoveParsed = CliOptionParser.Parse(SyntaxFor("jobs move"), rest, commandWordCount: 1);
                    if (!jobsMoveParsed.Ok)
                        return Usage(JobsMoveUsage(), asJson);
                    var jobsMoveTarget = jobsMoveParsed.TryGetValue("before", out var jobsMoveBefore)
                        ? JobMoveTarget.Before(jobsMoveBefore)
                        : jobsMoveParsed.GetFlag("to-top") ? JobMoveTarget.ToTop()
                        : JobMoveTarget.ToBottom();
                    result = RenderCommand(JobCommands.Move(new MoveJobRequest(
                        jobsMoveParsed.GetValue("project")!, jobsMoveParsed.Positionals[0], CliProductVersion(), jobsMoveTarget)));
                    break;

                default:
                    return Usage(JobsUsage(), asJson);
            }
            break;

        default:
            return Usage($"Unknown command '{verb}'.", asJson, withUsageBanner: true);
    }

    result = StoreUpgradeReport.Apply(storeUpgrades.Notices, result, asJson);
    result = Picked(result);
    if (result.ExitCode == 0 || resultsOnStdout)
    {
        output.Write(result.Output);
        return result.ExitCode != 0 ? result.ExitCode : guideCountMismatch ? FailureEnvelope.GuideCountMismatchExitCode : checkExit ?? jobWaitExit ?? result.ExitCode;
    }
    if (pickRefused) return result.ExitCode;
    // A caller that asked for JSON gets JSON when it goes wrong too; a Proposal verb already did this itself.
    error.Write(!alreadyRendered && asJson && result.Reason is { } reason
        ? ProjectionJson.Serialize(CliNext.Envelope(reason, result.Output.Trim())) + Environment.NewLine
        : result.Output);
    return result.ExitCode;
}
catch (Exception ex)
{
    return HandleCliException(ex, asJson, namedProject, error, NoteStoreUpgrades);
}

static bool TryReadCitation(IReadOnlyDictionary<string, string> flags, out SIL.Motif.Contract.Model.OperationCitation? citation,
    out string? error)
{
    citation = null;
    error = null;
    var hasSource = flags.TryGetValue("cite-source", out var source);
    var hasLocator = flags.TryGetValue("cite-locator", out var locator);
    if (!hasSource && !hasLocator) return true;
    // ParseArgs records a flag given no value as "true", which is never a meant source or locator.
    if (source == "true" || locator == "true")
    {
        error = "--cite-source and --cite-locator each need a value.";
        return false;
    }
    if (!hasSource)
    {
        error = "--cite-locator needs --cite-source: a citation names the work it cites.";
        return false;
    }
    try
    {
        citation = SIL.Motif.Contract.Model.OperationCitation.Create(source, locator);
        return true;
    }
    catch (SIL.Motif.Contract.Parsing.ContractParseException exception)
    {
        error = exception.Message;
        return false;
    }
}



static void Warn(string line) => InvocationOutput.Notice(NoticeKinds.Warning, line);
static void Progress(string line) => InvocationOutput.Notice(NoticeKinds.Progress, line);
static void Note(string line) => InvocationOutput.Notice(NoticeKinds.Info, line);
static void Fail(string line) => InvocationOutput.Notice(NoticeKinds.Error, line);

int Usage(string message, bool asJson = false, bool withUsageBanner = false)
{
    if (asJson)
    {
        error.WriteLine(ProjectionJson.Serialize(
            CliNext.Envelope(FailureReason.InvalidArgument, message)));
        return FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument);
    }
    error.WriteLine(message);
    if (withUsageBanner) PrintUsage(error, commandPolicy);
    return FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument);
}

int RefuseActivityDuringUpdate()
{
    error.WriteLine("Motif cannot update while a Worker job, Assessment, or pending apply is running.");
    return 3;
}

int? ParseWaitTimeoutValue(string? raw, string usageLine, bool asJson, out TimeSpan timeout)
{
    timeout = Contention.Budgets.JobWaitDefaultTimeout;
    if (raw is null) return null;
    if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var milliseconds))
        return Usage(usageLine, asJson);
    timeout = TimeSpan.FromMilliseconds(milliseconds);
    return null;
}

static string ConfigUsage() => UsageLineFor("config show");

static string ReportUsage() => UsageLineFor("report");

static string BaselineUsage() => "Usage: motif " + UsageLineFor("baseline capture");

static CommandOutcome<BaselineCaptureResponse> CaptureBaseline(string selector, string managedRoot, bool noBackground)
{
    var selectorIsPath = Path.IsPathRooted(selector) || selector.EndsWith(".fwdata", StringComparison.OrdinalIgnoreCase) ||
                         selector.Contains(Path.DirectorySeparatorChar) || selector.Contains(Path.AltDirectorySeparatorChar);
    if (selectorIsPath)
        return BaselineCaptureCommand.Capture(new BaselineCaptureRequest(selector, noBackground));

    try
    {
        var projectPath = ProjectResolver.Resolve(selector, managedRoot);
        return BaselineCaptureCommand.Capture(new BaselineCaptureRequest(projectPath, noBackground));
    }
    catch (ProfileException exception)
    {
        return CommandOutcome<BaselineCaptureResponse>.Refused(new Refusal(
            "project.unknown", FailureReason.InvalidArgument, exception.Message));
    }
}

static string AssessUsage() => "Usage: motif " + UsageLineFor("assess");


// Guid or canonical id (ObjectId); a prefixed id such as an operation id is never a text id.
static bool TryObjectGuid(string? text, out Guid guid)
{
    if (ObjectId.TryParse(text, out var id) && id.Prefix.Length == 0)
    {
        guid = id.ToGuid();
        return true;
    }
    guid = default;
    return false;
}

static bool TryParseGuidList(string? raw, out List<Guid> guids)
{
    guids = new List<Guid>();
    if (string.IsNullOrEmpty(raw)) return true;

    foreach (var token in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        if (!TryObjectGuid(token, out var guid)) return false;
        guids.Add(guid);
    }
    return true;
}

static bool TryReadSelectionLimits(CliParseResult parsed, out SelectionParsingLimits limits)
{
    limits = new SelectionParsingLimits(ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null);
    var timeMode = SelectionTimeLimitMode.Estimated;
    if (parsed.TryGetValue("time-mode", out var mode))
    {
        if (StringComparer.OrdinalIgnoreCase.Equals(mode, "estimated")) timeMode = SelectionTimeLimitMode.Estimated;
        else if (StringComparer.OrdinalIgnoreCase.Equals(mode, "explicit")) timeMode = SelectionTimeLimitMode.Explicit;
        else return false;
    }

    int? explicitTime = null;
    if (parsed.TryGetValue("time-limit-ms", out var timeText))
    {
        if (!int.TryParse(timeText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedTime) || parsedTime <= 0)
            return false;
        explicitTime = parsedTime;
    }
    if ((timeMode == SelectionTimeLimitMode.Explicit) != (explicitTime is not null)) return false;

    var parserWorkLimit = ParserWorkLimit.Default;
    if (parsed.TryGetValue("parser-work-limit", out var workText))
    {
        if (StringComparer.OrdinalIgnoreCase.Equals(workText, "none")) parserWorkLimit = ParserWorkLimit.Unbounded;
        else
        {
            try { parserWorkLimit = ParserWorkLimit.Parse(workText); }
            catch (FormatException) { return false; }
        }
    }

    if (parserWorkLimit.IsUnbounded && timeMode != SelectionTimeLimitMode.Estimated) return false;
    limits = new SelectionParsingLimits(parserWorkLimit, timeMode, explicitTime);
    return limits.ValidationError() is null;
}

// Cleanup is recorded after the commit, so ask again briefly.
static void WriteTrialPhases(string project, string proposalId, string jobId, TimeSpan cliReport)
{
    IReadOnlyList<TrialPhase>? phases = null;
    var deadline = DateTime.UtcNow.AddSeconds(30);
    while (true)
    {
        var read = Trials.Read(new ReadTrialRequest(project, proposalId));
        phases = read.Succeeded && read.Value is { } record && record.JobId == jobId ? record.Phases : null;
        if (phases is null || phases.Any(phase => phase.Name == TrialPhaseNames.Cleanup && phase.Note != TrialPhaseNames.NotRun) ||
            DateTime.UtcNow >= deadline) break;
        Thread.Sleep(250);
    }
    if (phases is null) { Note("Trial phases: this Trial recorded none."); return; }
    Note(TrialPhaseTable.Render(phases, new TrialPhase("cli-report", Math.Round(cliReport.TotalSeconds, 3))));
}

static string JobsUsage() =>
    "Usage: motif jobs wait <jobId> --project <fwdata> [--json] OR motif jobs show <jobId> --project <fwdata> [--json] OR " +
    "motif jobs assessments <jobId> --project <fwdata> [--json] OR motif jobs list [--all] [--limit <n>] [--cursor <c>] [--json] OR " +
    "motif jobs cancel <jobId> --project <fwdata> [--json] OR motif jobs requeue <jobId> --project <fwdata> " +
    "[--json] OR " + JobsMoveUsage();

static T WaitWithConsoleCancellation<T>(bool waitForTerminal, Func<CancellationToken, T> wait) =>
    waitForTerminal ? RunWithConsoleCancellation(wait) : wait(CancellationToken.None);

static T RunWithConsoleCancellation<T>(Func<CancellationToken, T> run)
{
    using var cancellation = new CancellationTokenSource();
    var signals = 0;
    // The first signal cancels; a second kills the parser children and exits.
    void OnSignal(int exitCode)
    {
        if (Interlocked.Increment(ref signals) == 1) { cancellation.Cancel(); return; }
        SIL.Motif.Host.PanGloss.PanGlossChildren.KillAll();
        Environment.Exit(exitCode);
    }
    ConsoleCancelEventHandler handler = (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        OnSignal(130);
    };
    Console.CancelKeyPress += handler;
    // SIGTERM cancels as Ctrl-C does, so the parser children die with the command.
    using var terminate = RegisterTerminate(() => OnSignal(143));
    try
    {
        return run(cancellation.Token);
    }
    finally
    {
        Console.CancelKeyPress -= handler;
    }
}

static IDisposable? RegisterTerminate(Action onSignal)
{
    try
    {
        return System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            onSignal();
        });
    }
    catch (PlatformNotSupportedException) { return null; }
}

static string JobsMoveUsage() => UsageLineFor("jobs move");

static bool TryReadCheckCeiling(string? text, ulong fallback, out ulong value)
{
    value = fallback;
    return text is null || ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
}

/// <summary>The printed usage line <see cref="CommandCatalog"/> holds for a command name.</summary>
static string UsageLineFor(string commandName, int index = 0)
{
    if (CommandCatalog.Find(commandName)?.Cli is { UsageLines.Count: > 0 } cli)
        return cli.UsageLines[index < cli.UsageLines.Count ? index : 0];
    throw new InvalidOperationException($"No usage line catalogued for '{commandName}'.");
}

static CliCommandSyntax SyntaxFor(string commandName)
{
    if (CommandCatalog.Find(commandName)?.Cli?.Syntax is { } syntax)
        return syntax;
    throw new InvalidOperationException($"No typed syntax catalogued for '{commandName}'.");
}

static int RefuseUnavailableCommand(
    string commandName, bool asJson, TextWriter error, CommandDescriptor command)
{
    var facts = CommandAvailabilityFacts.For(command);
    var message = CommandAvailabilityText.Render(facts);
    if (asJson)
    {
        error.WriteLine(ProjectionJson.Serialize(
            CliNext.Envelope(FailureReason.Refused, message, facts.RefusalFacts(), facts.RefusalCode)));
    }
    else
    {
        error.WriteLine("error: " + message);
    }
    return FailureEnvelope.ExitCodeFor(FailureReason.Refused);
}



static bool TryParseReadOccurrences(string? value, Guid textId,
    out IReadOnlyList<OccurrenceAnchor>? occurrences)
{
    occurrences = null;
    if (value is null) return true;

    var parsed = new List<OccurrenceAnchor>();
    foreach (var item in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        var parts = item.Split('/');
        if (parts.Length != 3 || !Guid.TryParse(parts[0], out var paragraphId) ||
            !Guid.TryParse(parts[1], out var segmentId) ||
            !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var wordIndex) ||
            wordIndex < 0)
            return false;
        parsed.Add(new OccurrenceAnchor(textId, paragraphId, segmentId, wordIndex));
    }

    if (parsed.Count == 0) return false;
    occurrences = parsed;
    return true;
}

static bool TryParseExpectedContext(string? value, out ExpectedContext? expectedContext)
{
    expectedContext = null;
    if (value is null) return true;
    try
    {
        expectedContext = System.Text.Json.JsonSerializer.Deserialize<ExpectedContext>(value,
            MotifJson.CreateOptions());
        return expectedContext?.Baseline is not null;
    }
    catch (System.Text.Json.JsonException)
    {
        return false;
    }
}

// The words of --<name> (a comma list) or of --<name>-file. A flag that names nothing is refused, not skipped.
static CommandOutcome<IReadOnlyList<string>> CheckWords(IReadOnlyDictionary<string, string> flags, string name,
    string? projectPath, SIL.Motif.Contract.Requests.Actor actor)
{
    CommandOutcome<IReadOnlyList<string>> Invalid(string message) => CommandOutcome<IReadOnlyList<string>>.Refused(
        new Refusal(RefusalCodes.CheckWordsInvalid, FailureReason.InvalidArgument, message));

    var listed = flags.TryGetValue(name, out var inline);
    var filed = flags.TryGetValue(name + "-file", out var file);
    // A flag given without a value reads as "true".
    if (inline == "true" || file == "true" || filed && string.IsNullOrWhiteSpace(file))
        return Invalid($"--{name}{(filed ? "-file" : "")} needs a value; to check the word 'true', put it in a --{name}-file.");
    if (listed && filed) return Invalid($"Give --{name} or --{name}-file, not both.");
    if (filed)
    {
        if (ReadFileGuard.Check(file, projectPath, actor, argument: name + "-file") is { } confined)
            return CommandOutcome<IReadOnlyList<string>>.Refused(confined);
        return WordListFile.Resolve(null, file);
    }
    if (!listed) return CommandOutcome<IReadOnlyList<string>>.Success([]);
    var words = inline!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    if (words.Length == 0) return Invalid($"--{name} names no word.");
    if (File.Exists(inline) || inline.IndexOfAny(['/', '\\']) >= 0 || inline.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
        return Invalid($"'{inline}' looks like a file; give it with --{name}-file.");
    return WordListFile.Resolve(words, null);
}



// The version this CLI negotiates with; the worker decides compatibility from the protocol range, not this.
static string CliProductVersion() => MotifProductVersion.CurrentText;

static IReadOnlyList<string> CleanRepeatedValues(IReadOnlyList<string> values) =>
    values.SelectMany(value => value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToArray();

// Checked before the run, so a file that cannot be written is refused without measuring anything.
static Refusal? ParsimonyOutRefusal(string? path, bool force, string project, Actor actor) =>
    path is not null ? OutFileGuard.Check(path, force, project, actor) : null;

static string ParsimonyWholeReportStep(IReadOnlyDictionary<string, string> flags) =>
    "To write every finding to a file, which runs the measures again: " + PagingFlags.OutCommand("parsimony", flags);

// The command's words without --cursor, --out and --force, so a next-page step starts from the same query.
static IEnumerable<string> WithoutPageFlags(IReadOnlyList<string> words)
{
    for (var i = 0; i < words.Count; i++)
    {
        if (words[i] == "--force") continue;
        if (words[i] is "--cursor" or "--out")
        {
            i++;
            continue;
        }
        yield return words[i];
    }
}

static string ReadBoundedUtf8File(string path, int maximumBytes)
{
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (stream.Length > maximumBytes)
        throw new InvalidDataException($"The file exceeds the {maximumBytes} byte limit.");
    var buffer = new byte[maximumBytes + 1];
    var total = 0;
    while (total < buffer.Length)
    {
        var read = stream.Read(buffer, total, buffer.Length - total);
        if (read == 0) break;
        total += read;
    }
    if (total > maximumBytes)
        throw new InvalidDataException($"The file exceeds the {maximumBytes} byte limit.");
    return new UTF8Encoding(false, true).GetString(buffer, 0, total);
}

static ApplyAttribution ApplyAttributionFromFlags(Dictionary<string, string> flags) =>
    new(flags.GetValueOrDefault("message"), flags.TryGetValue("note", out var note) && IsTruthyFlag(note));



/// <summary>Upserts a named project into the machine store's <c>KnownProjects</c>.</summary>
static Exception? RecordKnownProject(string fwDataPath, string root)
{
    try
    {
        var fullPath = MachineScope.FullPath(fwDataPath);
        if (!File.Exists(fullPath)) return null;

        var project = new ProjectLocator(fullPath, Path.GetFileNameWithoutExtension(fullPath));
        var failure = KnownProjectRecorder.TryRecord(root, project);
        if (failure is not null)
            Warn("warning: this project could not be recorded for background work (" +
                failure.Message + "). Queued jobs will not run until it is.");
        return failure;
    }
    catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
    {
        // Reported, not thrown: an unregistered project is never swept, so silence would hide lost work.
        Warn("warning: this project could not be recorded for background work (" +
            exception.Message + "). Queued jobs will not run until it is.");
        return exception;
    }
}

static bool QueuesJobs(string verb, IReadOnlyList<string> positionals) => verb switch
{
    "dry-run" or "trial" or "parsimony" => true,
    "phonology-examples" => positionals.Count > 0 && positionals[0] == "check",
    "jobs" => positionals.Count > 0 && positionals[0] == "requeue",
    _ => false,
};

static int RefuseProjectTag(ProjectTagException failure, bool asJson, TextWriter error)
{
    var code = failure.Problem == ProjectTagProblem.Taken ? RefusalCodes.ProjectTagTaken
        : failure.Problem == ProjectTagProblem.Invalid ? RefusalCodes.ProjectTagInvalid
        : RefusalCodes.ProjectTagUnavailable;
    var facts = new Dictionary<string, string>(StringComparer.Ordinal);
    if (failure.Tag.Length > 0) facts["tag"] = failure.Tag;
    if (failure.CollidingProjectPath is not null) facts["collidingProject"] = failure.CollidingProjectPath;
    var message = failure.Message + " Nothing was queued.";
    if (asJson)
        error.WriteLine(ProjectionJson.Serialize(CliNext.Envelope(FailureReason.Refused, message, facts, code)));
    else
        error.WriteLine("error: " + message);
    return FailureEnvelope.ExitCodeFor(FailureReason.Refused);
}
}
}
