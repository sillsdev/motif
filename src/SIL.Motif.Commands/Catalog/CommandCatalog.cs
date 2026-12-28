using System;
using System.Collections.Generic;
using System.Linq;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.HandAnalyses;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Review;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Catalog;

/// <summary>
/// The sole enumeration of Motif's command handlers (ADR 0018 decision 2): one entry per public
/// handler in <see cref="ProposalCommands"/>, <see cref="PendingChanges"/>,
/// <see cref="CorpusCommands"/>, <see cref="ConfigCommands"/>,
/// <see cref="ReportCommands"/>, <see cref="ReviewNumbersCommand"/>,
/// <see cref="BaselineCaptureCommand"/>, <see cref="FindComposerCommand"/>,
/// <see cref="Assess.AssessCommand"/>, <see cref="SelectionCommands"/>,
/// <see cref="ProjectSetupCommands"/>, <see cref="Queries.TextInventoryQuery"/>, <see cref="OverviewCommand"/>,
/// <see cref="Queries.GrammarCheckQuery"/>,
/// <see cref="JobCommands"/>, <see cref="PendingChangesWorkflow"/>, <see cref="ReadStateCommands"/>,
/// <see cref="PhonologyExampleCommands"/>,
/// <see cref="Queries.WordContextQuery"/>, <see cref="Queries.WordTraceQuery"/>, <see cref="Queries.ObjectUsesQuery"/>,
/// and <see cref="Queries.InspectQuery"/>.
/// The project setup group reaches <see cref="ProjectCreateCommand"/> and <see cref="ProjectInitializationCommand"/>.
/// The person-only project tag commands reach <see cref="ProjectTagCommands"/>.
/// </summary>
/// <remarks>
/// The report list reaches <see cref="ReportCommands.ListKinds"/>, waited Dry Runs reach
/// <see cref="JobCommands.WaitForDryRun"/>, waited Trials reach <see cref="JobCommands.WaitForJob"/>,
/// every Apply verb reaches the one Apply path
/// in <see cref="PendingChangesWorkflow"/>, and a saved trace reaches <see cref="Queries.WordTraceQuery.Load"/>.
/// Each has its own entry. Every other name is the literal CLI
/// verb (or its complete space-separated nested form, such as <c>"jobs show"</c>) that reaches its one named
/// handler, carrying its CLI presentation and routing metadata unless another command routes to it.
/// </remarks>
public static class CommandCatalog
{
    private static readonly string[] NoUsage = Array.Empty<string>();

    public static IReadOnlyList<CommandDescriptor> All { get; } = AddCitationOptions(
        HandWritten().Concat(ComposerIndex.All.Select(composer =>
            new CommandDescriptor(composer.Verb, typeof(ComposeIntentRequest), typeof(ComposedOperationsResponse),
                composer.Surface, composer.Agent)
            {
                ExposeAsAgentTool = composer.AgentTool,
                Cli = composer.CliVerb
                    ? new CliCommandMetadata("Commands", composer.Verb, new[] { ComposerUsage(composer.Verb) })
                    : null,
            })).ToArray());

    /// <summary>Catalogued commands that have their own CLI verb (excludes routed composers).</summary>
    public static IReadOnlyList<CommandDescriptor> CliCommands { get; } =
        All.Where(command => command.Cli is not null).ToArray();

    private static readonly IReadOnlyDictionary<string, CommandDescriptor> ByName =
        All.ToDictionary(command => command.Name, StringComparer.Ordinal);

    /// <summary>Finds a catalogued command by its exact name, or <see langword="null"/> when absent.</summary>
    public static CommandDescriptor? Find(string name) => ByName.GetValueOrDefault(name);

    /// <summary>The usage text every typed composer verb shares, before the citation options.</summary>
    public static string ComposerUsage(string verb) =>
        ComposerIndex.ByVerb.TryGetValue(verb, out var composer) && composer.CliUsage is { } usage
        ? usage
        : verb == "compose-set-entry-attribution"
        ? verb + " --draft <name> --project <fwdata> --intent '<closed intent JSON>', or --entries-file <file> --tag '<source>@<revision> <licence>' [--analysis-ws <tag>] in place of --intent [--json]"
        : verb == "compose-edit-text-notes"
        ? verb + " --draft <name> --project <fwdata> --intent '<closed intent JSON>', or --notes-tsv <file> [--analysis-ws <tag>] in place of --intent [--json]"
        : verb + " --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]";

    private static IReadOnlyList<CommandDescriptor> AddCitationOptions(
        IReadOnlyList<CommandDescriptor> descriptors) => descriptors.Select(descriptor =>
    {
        if (descriptor.Cli is not { } cli) return descriptor;
        var supportsCitation = cli.Verb.StartsWith("compose-", StringComparison.Ordinal) &&
                               cli.Verb != "compose-batch" ||
                               cli.Verb.StartsWith("retire-", StringComparison.Ordinal) ||
                               cli.Verb is "add-set-gloss" or "add-delete-lexeme-form" or "promote-gloss" or
                                   "order-allomorphs";
        var guideSuffix = ComposerCatalog.CitesGuideSections(cli.Verb) &&
                          !cli.UsageLines.Any(line => line.Contains("--guide", StringComparison.Ordinal))
            ? " [--guide <section-id>[,<section-id>...]]" : "";
        var citeSuffix = supportsCitation && !cli.UsageLines.Any(line => line.Contains("--cite-source", StringComparison.Ordinal))
            ? " [--cite-source <text> [--cite-locator <text>]]" : "";
        var syntax = cli.Syntax;
        if (syntax is not null && (guideSuffix != "" || citeSuffix != ""))
        {
            var items = syntax.Items.ToList();
            var names = syntax.Options.Select(option => option.Name).ToHashSet(StringComparer.Ordinal);
            if (guideSuffix != "" && !names.Contains("guide"))
                items.Add(CliCommandSyntax.Opt("guide", "<section-id>[,<section-id>...]"));
            if (citeSuffix != "")
            {
                var citeOptions = new List<CliOptionSpec>(2);
                if (!names.Contains("cite-source"))
                    citeOptions.Add(new CliOptionSpec("cite-source", CliOptionKind.Value, Placeholder: "<text>"));
                if (!names.Contains("cite-locator"))
                    citeOptions.Add(new CliOptionSpec("cite-locator", CliOptionKind.Value, Placeholder: "<text>"));
                if (citeOptions.Count > 0)
                    items.Add(citeOptions.Count == 2
                        ? CliCommandSyntax.Nested(false, citeOptions[0], citeOptions[1])
                        : new CliSyntaxItem.Option(citeOptions[0]));
            }
            syntax = syntax with { Items = items };
        }
        return guideSuffix + citeSuffix == "" ? descriptor : descriptor with
        {
            Cli = cli with
            {
                UsageLines = cli.UsageLines.Select(line => line + guideSuffix + citeSuffix).ToArray(),
                Syntax = syntax,
            },
        };
    }).ToArray();

    private static CommandDescriptor[] HandWritten() => new[]
    {
        new CommandDescriptor("query forms", typeof(FormsQueryRequest), typeof(FormsQueryResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = new CliCommandMetadata("Project", "query", new[] { "query forms (--project <fwdata> | --at file:<fwdata> [--vs file:<fwdata>]) [--where <selector>] [--group <columns>] [--min-count <n>] [--distinct <column>] [--fold <set>] [--examples <n>] [--ids] [--raw-letters] [--segment-test engine|identity] [--limit <n>] [--at baseline|<proposalId>|trial:<jobId>|file:<fwdata>|retire:<ids> [--vs baseline|<proposalId>|trial:<jobId>|file:<fwdata>] [--sort [vs.]<column>[:desc]]] [--cursor <cursor>] [--out <file> [--force]] [--json] OR motif query --project <fwdata> --query-json <file|-> [--cursor <cursor>] [--out <file> [--force]] [--json] OR motif query --schema [--json]" })
            {
                Syntax = new CliCommandSyntax("query forms",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>"),
                    CliCommandSyntax.Opt("at", "baseline|<proposalId>|trial:<jobId>|file:<fwdata>|retire:<ids>"),
                    CliCommandSyntax.Opt("vs", "baseline|<proposalId>|trial:<jobId>|file:<fwdata>"),
                    CliCommandSyntax.Repeatable("where", "<selector>"),
                    CliCommandSyntax.Opt("group", "<columns>"),
                    CliCommandSyntax.Opt("min-count", "<n>"),
                    CliCommandSyntax.Opt("distinct", "<column>"),
                    CliCommandSyntax.Opt("fold", "<set>"),
                    CliCommandSyntax.Opt("examples", "<n>"),
                    CliCommandSyntax.Flag("ids"),
                    CliCommandSyntax.Flag("raw-letters"),
                    CliCommandSyntax.Opt("segment-test", "engine|identity"),
                    CliCommandSyntax.Opt("limit", "<n>"),
                    CliCommandSyntax.Opt("sort", "[vs.]<column>[:desc]"),
                    CliCommandSyntax.Opt("cursor", "<cursor>"),
                    CliCommandSyntax.Nested(false,
                        new CliOptionSpec("out", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("force", CliOptionKind.Flag, AcceptsExplicitBool: true)),
                    CliCommandSyntax.Opt("query-json", "<file|->"),
                    CliCommandSyntax.Flag("schema"),
                ]),
            },
        },
        new CommandDescriptor("query subject", typeof(SubjectQueryRequest), typeof(System.Text.Json.Nodes.JsonObject), CommandSurface.Released, AgentClass.Read)
        {
            Cli = new CliCommandMetadata("Project", "query", new[]
            {
                "query <subject> (--project <fwdata> | --at file:<fwdata>) [--at baseline|<proposalId>|file:<fwdata>] [--where <expression>] " +
                "[--select <columns>[,+preset]] [--group <columns>] [--having <expression>] [--examples <n>] [--fold-case] [--sort <column>[:desc]] " +
                "[--limit <1-200>] [--cursor <c>] [--out <file> [--format tsv|jsonl|words] [--force]] [--json]",
                "query <subject> --project <fwdata> --batch <file|-> [--at baseline|<proposalId>|file:<fwdata>]",
                "<subject> is " + ReadSubjects.NameList() + "; --schema lists a subject's columns and presets.",
                "query affected --project <fwdata> --at <proposalId> [--scope auto|affected|all] [--budget-ms <ms>] [--where <expression>] [--select <columns>] [--limit <1-200>] [--cursor <c>] [--out <file> [--format tsv|jsonl|words] [--force]] [--json]",
                "query guide --project <fwdata> --at <proposalId> --affected [--vs baseline] [--where <expression>] [--select <columns>] [--limit <1-200>] [--cursor <c>] [--out <file> [--format tsv|jsonl|words] [--force]] [--json]",
                "query <subject> --project <fwdata> --in trial:<jobId> --at trial:<jobId> --vs baseline [--where <expression>] [--group <columns>] [--out <dir> --format manifests[:keep-case]]",
                "query words --in corpus:<paths>|file:<words>|texts|examples [--project <fwdata>] [--at baseline|<proposalId>|draft:<name>|trial:<jobId>|file:<fwdata>|retire:<ids>] [--vs baseline|<proposalId>|trial:<jobId>|file:<fwdata>|approved:<file.jsonl>|export:<file>] [--signature allomorphs|morphs] [--expect-loss <file>] [--expect-changed <file>] [--expect-gold-doubled <file>] [--where <expression>] [--group <columns>] [--twin <template>] [--sample <n>[:<seed>]] [--max-words <n|all>] [--pair suffix|prefix [--x <regex>] [--with <x1,x2>] [--max-x <1-12>] [--segments <file>] [--split-hyphens] [--examples <n>]] [--fold-case] [--no-wait] [--out <file> --format tsv|jsonl|words|export [--force]] [--json]",
                "A batch file holds one JSON object per line, keyed by the flag names (\"where\", \"select\", \"group\", \"limit\"...); the state is opened once and each line answers as one JSON line.",
            })
            {
                Syntax = new CliCommandSyntax("query",
                [
                    CliCommandSyntax.Pos("<subject>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>"),
                    CliCommandSyntax.Opt("at", "baseline|<proposalId>|draft:<name>|trial:<jobId>|file:<fwdata>|retire:<ids>"),
                    CliCommandSyntax.Opt("vs", "baseline|<proposalId>|trial:<jobId>|file:<fwdata>|approved:<file.jsonl>|export:<file>"),
                    CliCommandSyntax.Opt("in", "corpus:<paths>|file:<words>|texts|examples|trial:<jobId>"),
                    CliCommandSyntax.Opt("where", "<expression>"),
                    CliCommandSyntax.Opt("select", "<columns>[,+preset]"),
                    CliCommandSyntax.Opt("group", "<columns>"),
                    CliCommandSyntax.Opt("having", "<expression>"),
                    CliCommandSyntax.Opt("examples", "<n>"),
                    CliCommandSyntax.Flag("fold-case"),
                    CliCommandSyntax.Opt("sort", "<column>[:desc]"),
                    CliCommandSyntax.Opt("limit", "<1-200>"),
                    CliCommandSyntax.Opt("cursor", "<c>"),
                    CliCommandSyntax.Opt("out", "<file>"),
                    CliCommandSyntax.Opt("format", "tsv|jsonl|words|export|manifests[:keep-case]"),
                    CliCommandSyntax.Flag("force", acceptsExplicitBool: true),
                    CliCommandSyntax.Opt("batch", "<file|->"),
                    CliCommandSyntax.Opt("scope", "auto|affected|all"),
                    CliCommandSyntax.Opt("budget-ms", "<ms>"),
                    CliCommandSyntax.Flag("affected"),
                    CliCommandSyntax.Opt("signature", "allomorphs|morphs"),
                    CliCommandSyntax.Opt("expect-loss", "<file>"),
                    CliCommandSyntax.Opt("expect-changed", "<file>"),
                    CliCommandSyntax.Opt("expect-gold-doubled", "<file>"),
                    CliCommandSyntax.Repeatable("twin", "<template>"),
                    CliCommandSyntax.Opt("sample", "<n>[:<seed>]"),
                    CliCommandSyntax.Opt("max-words", "<n|all>"),
                    CliCommandSyntax.Opt("pair", "suffix|prefix"),
                    CliCommandSyntax.Opt("x", "<regex>"),
                    CliCommandSyntax.Opt("with", "<x1,x2>"),
                    CliCommandSyntax.Opt("max-x", "<1-12>"),
                    CliCommandSyntax.Opt("segments", "<file>"),
                    CliCommandSyntax.Flag("split-hyphens"),
                    CliCommandSyntax.Flag("no-wait"),
                    CliCommandSyntax.Flag("schema"),
                ]),
            },
        },
        // ProposalCommands
        new CommandDescriptor("open", typeof(OpenRequest), typeof(ProjectSummaryProjection), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "open", new CliCommandSyntax(
                "open", [CliCommandSyntax.Pos("<fwdata>", required: true)]), positionalArgument: "path"),
        },
        new CommandDescriptor("hand-analysis check", typeof(HandAnalysisCheckRequest), typeof(HandAnalysisCheckResponse),
            CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "hand-analysis", new CliCommandSyntax(
                "hand-analysis check",
                [CliCommandSyntax.Opt("project", "<project>", required: true), CliCommandSyntax.Opt("input", "<file.json>", required: true)])),
        },
        new CommandDescriptor("progress", typeof(ProgressRequest), typeof(ProgressResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "progress", new CliCommandSyntax(
                "progress",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.OneOf(required: false,
                        new CliOptionSpec("texts", CliOptionKind.Value, Placeholder: "<guid,guid>"),
                        new CliOptionSpec("source", CliOptionKind.Value, Placeholder: "<id>")),
                    CliCommandSyntax.Opt("detail", "summary|passages"),
                    CliCommandSyntax.Opt("limit", "<n>"),
                    CliCommandSyntax.Opt("cursor", "<cursor>"),
                    CliCommandSyntax.Opt("since-revision", "<revision>"),
                ])),
        },
        new CommandDescriptor("new", typeof(NewDraftRequest), typeof(DraftCreatedResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "new", new CliCommandSyntax(
                "new",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("draft", "<name>", required: true),
                    CliCommandSyntax.Opt("label", "<text>"),
                    CliCommandSyntax.Opt("request", "<requestId>"),
                ])),
        },
        new CommandDescriptor("import", typeof(RecordImportRequest), typeof(RecordImportResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = new CliCommandMetadata("Commands", "import", new[]
            {
                "import --project <fwdata> --file <path> [--draft <name> [--strict]] [--cursor <c>] [--limit <n>] [--json]",
                "import --project <fwdata> --dir <folder> [--draft <name> [--strict]] [--rows [--cursor <c>] [--limit <n>] [--refused-only]] " +
                "[--report <file.jsonl>] [--source <text>] [--revision <text>] [--licence <text>] [--json]",
            })
            {
                Syntax = new CliCommandSyntax("import",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.OneOf(required: true,
                        new CliOptionSpec("file", CliOptionKind.Value, Placeholder: "<path>"),
                        new CliOptionSpec("dir", CliOptionKind.Value, Placeholder: "<folder>")),
                    CliCommandSyntax.Opt("draft", "<name>"),
                    CliCommandSyntax.Flag("strict"),
                    CliCommandSyntax.Opt("cursor", "<c>"),
                    CliCommandSyntax.Opt("limit", "<n>"),
                    CliCommandSyntax.Flag("rows"),
                    CliCommandSyntax.Flag("refused-only"),
                    CliCommandSyntax.Opt("report", "<file.jsonl>"),
                    CliCommandSyntax.Opt("source", "<text>"),
                    CliCommandSyntax.Opt("revision", "<text>"),
                    CliCommandSyntax.Opt("licence", "<text>"),
                ]),
            },
        },
        new CommandDescriptor("import lexicon-document", typeof(LexiconDocumentImportRequest), typeof(LexiconDocumentImportResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = new CliCommandMetadata("Commands", "import lexicon-document", new[] { "import lexicon-document --project <fwdata> --file <path> [--draft <name>] [--cursor <c>] [--limit <n>] [--json]" })
            {
                Syntax = new CliCommandSyntax("import lexicon-document",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("file", "<path>", required: true),
                    CliCommandSyntax.Opt("draft", "<name>"),
                    CliCommandSyntax.Opt("cursor", "<c>"),
                    CliCommandSyntax.Opt("limit", "<n>"),
                ]),
            },
        },
        new CommandDescriptor("record export", typeof(RecordExportRequest), typeof(RecordExportResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "record export", new CliCommandSyntax(
                "record export",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("out", "<path>", required: true),
                    CliCommandSyntax.OneOf(required: true,
                        new CliOptionSpec("record", CliOptionKind.Value, Placeholder: "<guid>"),
                        new CliOptionSpec("all", CliOptionKind.Flag)),
                    CliCommandSyntax.Opt("kind", "<kind>"),
                    CliCommandSyntax.Flag("force"),
                ])),
        },
        new CommandDescriptor("pending-changes", typeof(PendingChangesRequest),
            typeof(PendingChangesSnapshot), CommandSurface.Developer, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "pending-changes", new CliCommandSyntax(
                "pending-changes", [CliCommandSyntax.Opt("project", "<fwdata>", required: true)])),
        },
        new CommandDescriptor("remove-analysis", typeof(RemoveAnalysisRequest),
            typeof(PendingChangesSnapshot), CommandSurface.Developer, AgentClass.HumanOnly)
        {
            Cli = new CliCommandMetadata("Commands", "remove-analysis", new[]
            {
                "remove-analysis --project <fwdata> --expected-revision <revision> " +
                "(--analysis-id <id> --change-id <id> --wordform-id <id> --word <word> " +
                "| --analysis-ids <id,id,...> | --text-id <guid>) [--json]",
            })
            {
                Syntax = new CliCommandSyntax("remove-analysis",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("expected-revision", "<revision>", required: true),
                    CliCommandSyntax.Opt("analysis-id", "<id>"),
                    CliCommandSyntax.Opt("change-id", "<id>"),
                    CliCommandSyntax.Opt("wordform-id", "<id>"),
                    CliCommandSyntax.Opt("word", "<word>"),
                    CliCommandSyntax.Opt("analysis-ids", "<id,id,...>"),
                    CliCommandSyntax.Opt("text-id", "<guid>"),
                ]),
            },
        },
        new CommandDescriptor("remove-pending-change", typeof(RemovePendingChangeRequest),
            typeof(PendingChangesSnapshot), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "remove-pending-change", new CliCommandSyntax(
                "remove-pending-change",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("expected-revision", "<revision>", required: true),
                    CliCommandSyntax.OneOf(required: true,
                        new CliOptionSpec("change-id", CliOptionKind.Value, Placeholder: "<id>"),
                        new CliOptionSpec("change-ids", CliOptionKind.Value, Placeholder: "<id,id,...>"),
                        new CliOptionSpec("all-agent-staged", CliOptionKind.Flag)),
                ])),
        },
        new CommandDescriptor("apply --all-pending", typeof(ApplyPendingRequest),
            typeof(ApplyPendingResult), CommandSurface.Released, AgentClass.HumanOnly)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "apply", new CliCommandSyntax(
                "apply",
                [
                    CliCommandSyntax.Flag("all-pending", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("revision", "<r>"),
                    CliCommandSyntax.Flag("autonomous", acceptsExplicitBool: true),
                    CliCommandSyntax.Opt("message", "<text>"),
                    CliCommandSyntax.Flag("note", acceptsExplicitBool: true),
                    CliCommandSyntax.Opt("lock-wait-timeout-ms", "<ms>"),
                    CliCommandSyntax.Flag("no-background"),
                    CliCommandSyntax.Flag("effects"),
                ])),
        },
        new CommandDescriptor("find-composer", typeof(FindComposerRequest), typeof(FindComposerResponse),
            CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "find-composer", new CliCommandSyntax(
                "find-composer",
                [
                    CliCommandSyntax.OneOf(required: true,
                        new CliOptionSpec("goal", CliOptionKind.Value, Placeholder: "<text>"),
                        new CliOptionSpec("subject", CliOptionKind.Value, Placeholder: "<id>")),
                    CliCommandSyntax.Opt("detail", "concise|detailed"),
                ])),
        },
        new CommandDescriptor("add-set-gloss", typeof(AddSetGlossRequest), typeof(SetGlossAddedResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "add-set-gloss", new CliCommandSyntax(
                "add-set-gloss",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("draft", "<name>", required: true),
                    CliCommandSyntax.Opt("target", "<canonicalId>", required: true),
                    CliCommandSyntax.Opt("ws", "<wsTag>", required: true),
                    CliCommandSyntax.Opt("text", "<text>", required: true),
                    CliCommandSyntax.Opt("depends-on", "<opId>[,<opId>...]"),
                    CliCommandSyntax.Nested(false,
                        new CliOptionSpec("cite-source", CliOptionKind.Value, Placeholder: "<text>"),
                        new CliOptionSpec("cite-locator", CliOptionKind.Value, Placeholder: "<text>")),
                ])),
        },
        new CommandDescriptor(
            "add-delete-lexeme-form", typeof(AddDeleteLexemeFormRequest), typeof(DeleteLexemeFormAddedResponse), CommandSurface.Autonomous, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "add-delete-lexeme-form", new CliCommandSyntax(
                "add-delete-lexeme-form",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("draft", "<name>", required: true),
                    CliCommandSyntax.Opt("target", "<canonicalId>", required: true),
                ])),
        },
        new CommandDescriptor("compose-batch", typeof(ComposeBatchRequest),
            typeof(ComposedBatchResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "compose-batch", new CliCommandSyntax(
                "compose-batch",
                [
                    CliCommandSyntax.Opt("draft", "<name>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("intents", "<file.json>", required: true),
                    CliCommandSyntax.Flag("validate"),
                ])),
        },
        new CommandDescriptor("compose", typeof(ComposeRequest),
            typeof(ComposedBatchResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "compose", new CliCommandSyntax(
                "compose",
                [
                    CliCommandSyntax.Opt("draft", "<name>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("steps", "'<json array>'", required: true),
                    CliCommandSyntax.Opt("remove", "<id>[,<id>...]"),
                ])),
        },
        new CommandDescriptor("promote-gloss", typeof(PromoteGlossRequest), typeof(PromoteGlossAddedResponse), CommandSurface.Autonomous, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "promote-gloss", new CliCommandSyntax(
                "promote-gloss",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("draft", "<name>", required: true),
                    CliCommandSyntax.Opt("target", "<canonicalId>", required: true),
                    CliCommandSyntax.Opt("ws", "<wsTag>", required: true),
                    CliCommandSyntax.Opt("text", "<text>", required: true),
                    CliCommandSyntax.Opt("corpus", "<corpusId>", required: true),
                    CliCommandSyntax.Opt("document", "<docId>"),
                ])),
        },
        new CommandDescriptor("label", typeof(LabelRequest), typeof(DraftFieldChangedResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "label", new CliCommandSyntax(
                "label",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("draft", "<name>", required: true),
                    CliCommandSyntax.Pos("<text>", required: true),
                ])),
        },
        new CommandDescriptor("finalize", typeof(FinalizeRequest), typeof(ProposalFinalizedResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "finalize", new CliCommandSyntax(
                "finalize", [CliCommandSyntax.Opt("project", "<fwdata>", required: true), CliCommandSyntax.Opt("draft", "<name>", required: true)])),
        },
        new CommandDescriptor("discard-draft", typeof(DiscardDraftRequest), typeof(DraftDiscardedResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "discard-draft", new CliCommandSyntax(
                "discard-draft",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("draft", "<name>", required: true),
                    CliCommandSyntax.Opt("revision", "<r>"),
                ])),
        },
        new CommandDescriptor(
            "remove-operations", typeof(RemoveOperationsRequest), typeof(OperationsRemovedResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "remove-operations", new CliCommandSyntax(
                "remove-operations",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("draft", "<name>", required: true),
                    CliCommandSyntax.Pos("<operationId>", required: true),
                    CliCommandSyntax.Pos("<operationId>...", required: false, variadic: true),
                    CliCommandSyntax.Flag("force", acceptsExplicitBool: true),
                ])),
        },
        new CommandDescriptor("defer", typeof(DeferRequest), typeof(ProposalStatusChangedResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "defer", new CliCommandSyntax(
                "defer", [CliCommandSyntax.Opt("project", "<fwdata>", required: true), CliCommandSyntax.Pos("<proposalId>", required: true)])),
        },
        new CommandDescriptor("undefer", typeof(UndeferRequest), typeof(ProposalStatusChangedResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "undefer", new CliCommandSyntax(
                "undefer", [CliCommandSyntax.Opt("project", "<fwdata>", required: true), CliCommandSyntax.Pos("<proposalId>", required: true)])),
        },
        new CommandDescriptor("supersede", typeof(SupersedeRequest), typeof(ProposalStatusChangedResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "supersede", new CliCommandSyntax(
                "supersede",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<proposalId>", required: true),
                    CliCommandSyntax.Pos("<supersededByProposalId>", required: true),
                ])),
        },
        new CommandDescriptor("show", typeof(ShowProposalRequest), typeof(ProposalDetailProjection), CommandSurface.Released, AgentClass.Read)
        {
            Cli = new CliCommandMetadata("Commands", "show", new[] { "show --project <fwdata> <proposalId|draftName> [--current | --records [--sort path|kind|batch-edges] [--refused]] [--limit <1-200>] [--cursor <c>] [--json]", "show --project <fwdata> <proposalId|draftName> [--current] --out <file> [--force] [--json]", "show --project <fwdata> <proposalId|draftName> --select intents [--out <file> [--force]] [--json]" })
            {
                Syntax = new CliCommandSyntax("show",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<proposalId|draftName>", required: true),
                    CliCommandSyntax.Flag("current"),
                    CliCommandSyntax.Flag("records"),
                    CliCommandSyntax.Opt("sort", "path|kind|batch-edges"),
                    CliCommandSyntax.Flag("refused"),
                    CliCommandSyntax.Opt("limit", "<1-200>"),
                    CliCommandSyntax.Opt("cursor", "<c>"),
                    CliCommandSyntax.Opt("select", "intents"),
                    CliCommandSyntax.Nested(false,
                        new CliOptionSpec("out", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("force", CliOptionKind.Flag, AcceptsExplicitBool: true)),
                ]),
            },
        },
        new CommandDescriptor("check", typeof(CheckRequest), typeof(CheckResponse), CommandSurface.Released, AgentClass.Evaluate)
        {
            NeverRecapturesBaseline = true,
            ExposeAsAgentTool = false,
            Cli = new CliCommandMetadata("Commands", "check", new[] { "check <draft|proposalId> --project <fwdata> (--words <word,word> | --words-file <path>) [--never <word,word> | --never-file <path>] [--json]" })
            {
                Syntax = new CliCommandSyntax("check",
                [
                    CliCommandSyntax.Pos("<draft|proposalId>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.OneOf(required: true,
                        new CliOptionSpec("words", CliOptionKind.Value, Placeholder: "<word,word>"),
                        new CliOptionSpec("words-file", CliOptionKind.Value, Placeholder: "<path>")),
                    CliCommandSyntax.OneOf(required: false,
                        new CliOptionSpec("never", CliOptionKind.Value, Placeholder: "<word,word>"),
                        new CliOptionSpec("never-file", CliOptionKind.Value, Placeholder: "<path>")),
                ]),
            },
        },
        new CommandDescriptor("log", typeof(LogRequest), typeof(AppliedLogProjection), CommandSurface.Developer, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "log", new CliCommandSyntax(
                "log",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("limit", "<n>"),
                    CliCommandSyntax.Opt("cursor", "<cursor>"),
                    CliCommandSyntax.Nested(required: false,
                        new CliOptionSpec("out", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("force", CliOptionKind.Flag)),
                ])),
        },
        new CommandDescriptor("evidence show", typeof(EvidenceShowRequest), typeof(DecisionEvidenceShowResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "evidence show", new CliCommandSyntax(
                "evidence show",
                [
                    CliCommandSyntax.Pos("<subject>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("limit", "<n>"),
                    CliCommandSyntax.Opt("cursor", "<c>"),
                ])),
        },
        new CommandDescriptor("evidence list", typeof(EvidenceListRequest), typeof(DecisionEvidenceListResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "evidence list", new CliCommandSyntax(
                "evidence list",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("tier", "<tier>"),
                    CliCommandSyntax.Opt("cursor", "<c>"),
                    CliCommandSyntax.Opt("limit", "<n>"),
                ])),
        },
        new CommandDescriptor("evidence export", typeof(EvidenceExportRequest), typeof(DecisionEvidenceExportResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "evidence export", new CliCommandSyntax(
                "evidence export",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("out", "<path.json>"),
                    CliCommandSyntax.Opt("tier", "<tier>"),
                    CliCommandSyntax.Opt("limit", "<1-500>"),
                ])),
        },


        // ConfigCommands
        new CommandDescriptor("config show", typeof(ShowConfigRequest), typeof(ProjectConfigurationProjection), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Configuration", "config", new CliCommandSyntax(
                "config show",
                [CliCommandSyntax.Opt("project", "<fwdata>", required: true)],
                UsagePrefix: "Usage: motif ")),
        },

        // IdConvertCommand
        new CommandDescriptor("id convert", typeof(IdConvertRequest), typeof(IdConvertResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "id", new CliCommandSyntax(
                "id convert", [CliCommandSyntax.Pos("<id>...", required: true, variadic: true)])),
        },

        // ReportCommands — one verb, two handlers (see remarks)
        new CommandDescriptor("report", typeof(ProduceReportRequest), typeof(ReportResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = new CliCommandMetadata("Reports", "report", new[]
            {
                "Usage: motif report --project <fwdata> --assessment <assessmentId> --kind <kind> " +
                "[--word <w>] [--text <t>] [--out <file> [--force]] [--json] OR motif report --list-kinds [--json]",
            })
            {
                Syntax = new CliCommandSyntax("report",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("assessment", "<assessmentId>", required: true),
                    CliCommandSyntax.Opt("kind", "<kind>", required: true),
                    CliCommandSyntax.Opt("word", "<w>"),
                    CliCommandSyntax.Opt("text", "<t>"),
                    CliCommandSyntax.Nested(false,
                        new CliOptionSpec("out", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("force", CliOptionKind.Flag, AcceptsExplicitBool: true)),
                ]),
            },
        },
        new CommandDescriptor("report --list-kinds", typeof(ListReportKindsRequest), typeof(ReportKindListResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = new CliCommandMetadata("Reports", "report", NoUsage)
            {
                Syntax = new CliCommandSyntax("report", [CliCommandSyntax.Flag("list-kinds", required: true)]),
            },
        },
        new CommandDescriptor("parsimony", typeof(EnqueueParsimonyReportRequest), typeof(JobEnqueuedResponse), CommandSurface.Released, AgentClass.Evaluate)
        {
            Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony --project <fwdata> [--measure <measure-id>|all] [--group grammar|text|all] " +
                "[--evidence-scope default-selection|project-approved] [--assessment <Coverage-id> ...] [--json]" })
            {
                Syntax = new CliCommandSyntax("parsimony",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("measure", "<measure-id>|all"),
                    CliCommandSyntax.Opt("group", "grammar|text|all"),
                    CliCommandSyntax.Opt("evidence-scope", "default-selection|project-approved"),
                    CliCommandSyntax.Repeatable("assessment", "<Coverage-id>"),
                ]),
            },
        },
        new CommandDescriptor("parsimony --wait", typeof(WaitForParsimonyReportRequest), typeof(ParsimonyReportResponse), CommandSurface.Released, AgentClass.Evaluate)
        {
            NeverRecapturesBaseline = true,
            Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony --project <fwdata> [--measure <measure-id>] --wait " +
                "[--evidence-scope default-selection|project-approved] [--assessment <Coverage-id> ...] " +
                "[--wait-timeout-ms <ms>] [--out <file> [--force]] [--json]" })
            {
                Syntax = new CliCommandSyntax("parsimony",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("measure", "<measure-id>"),
                    CliCommandSyntax.Flag("wait", required: true),
                    CliCommandSyntax.Opt("evidence-scope", "default-selection|project-approved"),
                    CliCommandSyntax.Repeatable("assessment", "<Coverage-id>"),
                    CliCommandSyntax.Opt("wait-timeout-ms", "<ms>"),
                    CliCommandSyntax.Nested(false,
                        new CliOptionSpec("out", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("force", CliOptionKind.Flag, AcceptsExplicitBool: true)),
                ]),
            },
        },
        new CommandDescriptor("parsimony --measure all --wait", typeof(WaitForParsimonyReportSetRequest), typeof(ParsimonyReportSetResponse), CommandSurface.Released, AgentClass.Evaluate)
        {
            NeverRecapturesBaseline = true,
            Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony --project <fwdata> --measure all --wait " +
                "[--evidence-scope default-selection|project-approved] [--assessment <Coverage-id> ...] " +
                "[--wait-timeout-ms <ms>] [--trend <tsv>] [--out <file> [--force]] [--json]" })
            {
                Syntax = new CliCommandSyntax("parsimony",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("measure", "all", required: true),
                    CliCommandSyntax.Flag("wait", required: true),
                    CliCommandSyntax.Opt("evidence-scope", "default-selection|project-approved"),
                    CliCommandSyntax.Repeatable("assessment", "<Coverage-id>"),
                    CliCommandSyntax.Opt("wait-timeout-ms", "<ms>"),
                    CliCommandSyntax.Opt("trend", "<tsv>"),
                    CliCommandSyntax.Nested(false,
                        new CliOptionSpec("out", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("force", CliOptionKind.Flag, AcceptsExplicitBool: true)),
                ]),
            },
        },
        new CommandDescriptor("parsimony --rule-attempts", typeof(CheckRuleAttemptsRequest), typeof(SIL.Motif.Contract.Review.RuleAttemptSummary), CommandSurface.Released, AgentClass.Read)
        {
            Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony --project <fwdata> --rule-attempts --plan <intents.json> [--json]" })
            {
                Syntax = new CliCommandSyntax("parsimony",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Flag("rule-attempts", required: true),
                    CliCommandSyntax.Opt("plan", "<intents.json>", required: true),
                ]),
            },
        },
        new CommandDescriptor("parsimony --group", typeof(EnqueueParsimonyGroupRequest), typeof(ParsimonyReportSetResponse), CommandSurface.Released, AgentClass.Evaluate)
        {
            Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony --project <fwdata> --group grammar|text|all [--measure <measure-id>] " +
                "[--assessment <Coverage-id> ...] [--wait-timeout-ms <ms>] [--out <file> [--force]] [--json]" })
            {
                Syntax = new CliCommandSyntax("parsimony",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("group", "grammar|text|all", required: true),
                    CliCommandSyntax.Opt("measure", "<measure-id>"),
                    CliCommandSyntax.Repeatable("assessment", "<Coverage-id>"),
                    CliCommandSyntax.Opt("wait-timeout-ms", "<ms>"),
                    CliCommandSyntax.Nested(false,
                        new CliOptionSpec("out", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("force", CliOptionKind.Flag, AcceptsExplicitBool: true)),
                ]),
            },
        },
        new CommandDescriptor("parsimony --dry-run", typeof(EnqueueParsimonyCandidateRequest), typeof(JobEnqueuedResponse), CommandSurface.Released, AgentClass.Evaluate)
        {
            NeverRecapturesBaseline = true,
            Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony --project <fwdata> --dry-run <job-id> [--measure <measure-id>] " +
                "[--evidence-scope project-approved|default-selection] [--assessment <Coverage-id> ...] [--json]" })
            {
                Syntax = new CliCommandSyntax("parsimony",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("dry-run", "<job-id>", required: true),
                    CliCommandSyntax.Opt("measure", "<measure-id>"),
                    CliCommandSyntax.Opt("evidence-scope", "project-approved|default-selection"),
                    CliCommandSyntax.Repeatable("assessment", "<Coverage-id>"),
                ]),
            },
        },
        new CommandDescriptor("parsimony --dry-run --wait", typeof(WaitForParsimonyCandidateRequest), typeof(ParsimonyCandidateEvidenceResponse), CommandSurface.Released, AgentClass.Evaluate)
        {
            NeverRecapturesBaseline = true,
            Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony --project <fwdata> --dry-run <job-id> --wait [--measure <measure-id>] " +
                "[--evidence-scope project-approved|default-selection] [--assessment <Coverage-id> ...] " +
                "[--wait-timeout-ms <ms>] [--json]" })
            {
                Syntax = new CliCommandSyntax("parsimony",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("dry-run", "<job-id>", required: true),
                    CliCommandSyntax.Flag("wait", required: true),
                    CliCommandSyntax.Opt("measure", "<measure-id>"),
                    CliCommandSyntax.Opt("evidence-scope", "project-approved|default-selection"),
                    CliCommandSyntax.Repeatable("assessment", "<Coverage-id>"),
                    CliCommandSyntax.Opt("wait-timeout-ms", "<ms>"),
                ]),
            },
        },
        new CommandDescriptor("parsimony status", typeof(ReadProposalParsimonyStatusRequest), typeof(ProposalParsimonyStatus), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Reports", "parsimony", new CliCommandSyntax(
                "parsimony status",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("proposal", "<id>", required: true),
                ])),
        },
        new CommandDescriptor("parsimony retirement-review", typeof(ReadRetirementReviewRequest),
            typeof(RetirementReviewQueryResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Reports", "parsimony", new CliCommandSyntax(
                "parsimony retirement-review",
                [
                    CliCommandSyntax.Pos("<draft-id>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                ])),
        },
        new CommandDescriptor("parsimony measures", typeof(ListParsimonyMeasuresRequest), typeof(ParsimonyMeasureCatalogResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Reports", "parsimony", new CliCommandSyntax(
                "parsimony measures",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("limit", "<n>"),
                    CliCommandSyntax.Opt("cursor", "<cursor>"),
                    CliCommandSyntax.Nested(false,
                        new CliOptionSpec("out", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("force", CliOptionKind.Flag, AcceptsExplicitBool: true)),
                ])),
        },
        new CommandDescriptor("parsimony expectations", typeof(ReadParsimonyExpectationsRequest), typeof(ParsimonyExpectationProjection), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Reports", "parsimony", new CliCommandSyntax(
                "parsimony expectations",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("limit", "<n>"),
                    CliCommandSyntax.Opt("cursor", "<cursor>"),
                    CliCommandSyntax.Nested(false,
                        new CliOptionSpec("out", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("force", CliOptionKind.Flag, AcceptsExplicitBool: true)),
                ])),
        },
        new CommandDescriptor("parsimony record-types", typeof(ListNotebookRecordTypesRequest),
            typeof(NotebookRecordTypesResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Reports", "parsimony", new CliCommandSyntax(
                "parsimony record-types",
                [CliCommandSyntax.Opt("project", "<fwdata>", required: true)])),
        },
        new CommandDescriptor("parsimony dispose", typeof(RecordParsimonyDispositionFromFindingRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Reports", "parsimony", new CliCommandSyntax(
                "parsimony dispose",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("report", "<reportId>", required: true),
                    CliCommandSyntax.Opt("finding", "<findingId>", required: true),
                    CliCommandSyntax.Opt("disposition", "keep|fix|ask|defer", required: true),
                    CliCommandSyntax.Opt("record-type", "<portableId>", required: true),
                    CliCommandSyntax.Opt("draft", "<name>", required: true),
                    CliCommandSyntax.Opt("reason", "<text>"),
                    CliCommandSyntax.Opt("question", "<text>"),
                ])),
        },
        new CommandDescriptor("parsimony revise", typeof(ReviseParsimonyDispositionRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Reports", "parsimony", new CliCommandSyntax(
                "parsimony revise",
                [
                    CliCommandSyntax.Pos("<recordId>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("draft", "<name>", required: true),
                    CliCommandSyntax.Opt("expected-heads", "'<revisionId and contentDigest JSON array>'", required: true),
                    CliCommandSyntax.Opt("disposition", "keep|fix|ask|defer", required: true),
                    CliCommandSyntax.OneOf(required: false,
                        new CliOptionSpec("reason", CliOptionKind.Value, Placeholder: "<text>"),
                        new CliOptionSpec("clear-reason", CliOptionKind.Flag)),
                    CliCommandSyntax.Opt("question", "<text>"),
                ])),
        },
        new CommandDescriptor("parsimony retract", typeof(RetractParsimonyDispositionRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Reports", "parsimony", new CliCommandSyntax(
                "parsimony retract",
                [
                    CliCommandSyntax.Pos("<recordId>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("draft", "<name>", required: true),
                    CliCommandSyntax.Opt("expected-heads", "'<revisionId and contentDigest JSON array>'", required: true),
                ])),
        },
        new CommandDescriptor("parsimony negative confirm", typeof(ConfirmReviewedNegativeRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.HumanOnly)
        {
            Cli = CliCommandMetadata.FromSyntax("Reports", "parsimony", new CliCommandSyntax(
                "parsimony negative confirm",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("draft", "<name>", required: true),
                    CliCommandSyntax.Opt("intent", "'<closed intent JSON>'", required: true),
                    CliCommandSyntax.Opt("confirm", "\"I confirm this form or reading is forbidden in the stated context.\"", required: true),
                ])),
        },
        new CommandDescriptor("parsimony negative retract", typeof(RetractReviewedNegativeRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.HumanOnly)
        {
            Cli = CliCommandMetadata.FromSyntax("Reports", "parsimony", new CliCommandSyntax(
                "parsimony negative retract",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("draft", "<name>", required: true),
                    CliCommandSyntax.Opt("intent", "'<closed retraction JSON>'", required: true),
                    CliCommandSyntax.Opt("confirm", "\"I confirm this reviewed negative should be withdrawn.\"", required: true),
                ])),
        },

        // BaselineCaptureCommand
        new CommandDescriptor("baseline capture", typeof(BaselineCaptureRequest), typeof(BaselineCaptureResponse), CommandSurface.Released, AgentClass.Evaluate)
        {
            Cli = CliCommandMetadata.FromSyntax("Baseline", "baseline", new CliCommandSyntax(
                "baseline capture",
                [CliCommandSyntax.Opt("project", "<fwdata>", required: true), CliCommandSyntax.Flag("no-background")])),
        },

        // AssessCommand
        new CommandDescriptor("assess", typeof(AssessRequest), typeof(AssessCommandResponse), CommandSurface.Released, AgentClass.Evaluate)
        {
            Cli = new CliCommandMetadata("Assess", "assess", new[]
            {
                "assess <project> [--texts <guid,guid>] [--all-wordforms] [--words <file>] " +
                "[--retry-failed] [--retry-work-over <parser-work>] [--retry-source-assessment <id>] " +
                "[--replaces <assessment-id>] " +
                "[--collect <name>[,<name>...]] [--time-limit-ms <ms>] [--parser-work-limit <work|unbounded>] [--max-words <n|all>] [--max-seconds <seconds>] [--summary [--cursor <c>] [--limit <n>]] [--no-background] [--json]",
                "The default per-word limit is 20,000,000 parser work.",
                "--all-wordforms measures the project's wordform inventory, every wordform with a vernacular spelling, whether or not a Text uses it. A Trial measures its Affected Set plus a canary, or every word of the Texts and the corpus (with --scope all, or when finding the set would not pay), so its count can differ from the inventory. Both report their population (name, count, source); a long inventory run is bounded by --max-seconds.",
                "--collect names the collectors for this run and wins over the project's .motif.toml collect, which wins over the built-in default; Coverage is always collected.",
                "Reaching the parser work limit is a stop at the work limit, the same on every computer. --time-limit-ms is the per-word limit (per-word-limit-ms in .motif.toml, perWordLimitMs in stored selections), only a safety net, in milliseconds on this computer; --max-seconds is the whole run's time budget.",
            })
            {
                Syntax = new CliCommandSyntax("assess",
                [
                    CliCommandSyntax.Pos("<project>", required: true),
                    CliCommandSyntax.Opt("texts", "<guid,guid>"),
                    CliCommandSyntax.Flag("all-wordforms"),
                    CliCommandSyntax.Opt("words", "<file>"),
                    CliCommandSyntax.Flag("retry-failed"),
                    CliCommandSyntax.Opt("retry-work-over", "<parser-work>"),
                    CliCommandSyntax.Opt("retry-source-assessment", "<id>"),
                    CliCommandSyntax.Opt("replaces", "<assessment-id>"),
                    CliCommandSyntax.Opt("collect", "<name>[,<name>...]"),
                    CliCommandSyntax.Opt("time-limit-ms", "<ms>"),
                    CliCommandSyntax.Opt("parser-work-limit", "<work|unbounded>"),
                    CliCommandSyntax.Opt("max-words", "<n|all>"),
                    CliCommandSyntax.Opt("max-seconds", "<seconds>"),
                    CliCommandSyntax.Nested(false,
                        new CliOptionSpec("summary", CliOptionKind.Flag),
                        new CliOptionSpec("cursor", CliOptionKind.Value, Placeholder: "<c>"),
                        new CliOptionSpec("limit", CliOptionKind.Value, Placeholder: "<n>")),
                    CliCommandSyntax.Flag("no-background"),
                ]),
            },
        },

        // Saved default Selection
        new CommandDescriptor("project create", typeof(ProjectCreateRequest),
            typeof(ProjectCreatedResponse), CommandSurface.Autonomous, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "project create", new CliCommandSyntax(
                "project create",
                [
                    CliCommandSyntax.Opt("into", "<folder>", required: true),
                    CliCommandSyntax.Opt("name", "<ProjectName>", required: true),
                    CliCommandSyntax.Opt("vernacular", "<bcp47>", required: true),
                    CliCommandSyntax.Opt("vernacular-name", "<text>"),
                    CliCommandSyntax.Opt("word-forming", "<characters>"),
                    CliCommandSyntax.Opt("analysis", "<bcp47>"),
                ])),
        },
        new CommandDescriptor("store backup", typeof(StoreBackupRequest),
            typeof(StoreBackupResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "store", new CliCommandSyntax(
                "store backup",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("to", "<dir>"),
                ])),
        },
        new CommandDescriptor("store restore", typeof(StoreRestoreRequest),
            typeof(StoreRestoreResponse), CommandSurface.Released, AgentClass.HumanOnly)
        {
            ExposeAsAgentTool = false,
            Cli = CliCommandMetadata.FromSyntax("Project", "store", new CliCommandSyntax(
                "store restore",
                [
                    CliCommandSyntax.Pos("<backup-dir>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Flag("force", acceptsExplicitBool: true),
                ])),
        },
        new CommandDescriptor("store restore-point", typeof(StoreRestorePointRequest),
            typeof(StoreRestorePointResponse), CommandSurface.Released, AgentClass.HumanOnly)
        {
            ExposeAsAgentTool = false,
            Cli = CliCommandMetadata.FromSyntax("Project", "store", new CliCommandSyntax(
                "store restore-point",
                [CliCommandSyntax.Opt("project", "<fwdata>", required: true)])),
        },
        new CommandDescriptor("project word-forming", typeof(ProjectWordFormingRequest),
            typeof(ProjectWordFormingResponse), CommandSurface.Developer, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "project word-forming", new CliCommandSyntax(
                "project word-forming",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("add", "<characters>", required: true),
                ])),
        },
        new CommandDescriptor("project tag", typeof(ReadProjectTagRequest),
            typeof(ProjectTagResponse), CommandSurface.Released, AgentClass.Read)
        {
            ExposeAsAgentTool = false,
            Cli = CliCommandMetadata.FromSyntax("Project", "project tag", new CliCommandSyntax(
                "project tag",
                [CliCommandSyntax.Opt("project", "<fwdata>", required: true)])),
        },
        new CommandDescriptor("project tag --set", typeof(SetProjectTagRequest),
            typeof(ProjectTagResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "project tag", new CliCommandSyntax(
                "project tag",
                [
                    CliCommandSyntax.Opt("set", "<new-tag>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                ])),
        },
        new CommandDescriptor("project copy", typeof(ProjectCopyRequest),
            typeof(ProjectCopiedResponse), CommandSurface.Released, AgentClass.Draft)
        {
            ExposeAsAgentTool = false,
            Cli = CliCommandMetadata.FromSyntax("Project", "project copy", new CliCommandSyntax(
                "project copy",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("to", "<new-fwdata>", required: true),
                    CliCommandSyntax.Flag("with-store"),
                ])),
        },
        new CommandDescriptor("project export", typeof(ProjectExportRequest),
            typeof(ProjectExportedResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "project export", new CliCommandSyntax(
                "project export",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("out", "<file.fwbackup|folder>", required: true),
                    CliCommandSyntax.Opt("comment", "<text>"),
                    CliCommandSyntax.Flag("include-configuration"),
                    CliCommandSyntax.Flag("include-linked-files"),
                    CliCommandSyntax.Flag("include-supporting-files"),
                    CliCommandSyntax.Flag("include-spell-check"),
                    CliCommandSyntax.Flag("include-send-receive"),
                    CliCommandSyntax.Flag("force"),
                ])),
        },
        new CommandDescriptor("project initialize", typeof(ProjectInitializationRequest),
            typeof(ProjectInitializationResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "project initialize", new CliCommandSyntax(
                "project initialize",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("confirm", "\"" + ProjectInitializationCommand.ConfirmationPhrase + "\"", required: true),
                ])),
        },
        new CommandDescriptor("selection show", typeof(ReadDefaultSelectionRequest), typeof(DefaultSelectionResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "selection", new CliCommandSyntax(
                "selection show", [CliCommandSyntax.Opt("project", "<fwdata>", required: true)])),
        },
        new CommandDescriptor("selection set-default", typeof(SetDefaultSelectionRequest), typeof(DefaultSelectionResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "selection", new CliCommandSyntax(
                "selection set-default",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("name", "<name>", required: true),
                    CliCommandSyntax.Opt("texts", "<guid,guid>"),
                    CliCommandSyntax.Opt("exclude-texts", "<guid,guid>"),
                    CliCommandSyntax.OneOf(required: false,
                        new CliOptionSpec("add-words", CliOptionKind.Value, Placeholder: "<word,word>"),
                        new CliOptionSpec("words-file", CliOptionKind.Value, Placeholder: "<path>")),
                    CliCommandSyntax.Opt("time-mode", "estimated|explicit"),
                    CliCommandSyntax.Opt("time-limit-ms", "<ms>"),
                    CliCommandSyntax.Opt("parser-work-limit", "<work|none>"),
                    CliCommandSyntax.Opt("expected-revision", "<revision>"),
                ])),
        },
        new CommandDescriptor("selection set-parsimony", typeof(SetParsimonySelectionRequest), typeof(DefaultSelectionResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = new CliCommandMetadata("Project", "selection", new[]
            {
                "selection set-parsimony --project <fwdata> --name <name> [--texts <guid,guid>] [--json]",
                "Without --texts the name must already be a saved Selection. The Default Selection is not changed.",
            })
            {
                Syntax = new CliCommandSyntax("selection set-parsimony",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("name", "<name>", required: true),
                    CliCommandSyntax.Opt("texts", "<guid,guid>"),
                ]),
            },
        },
        new CommandDescriptor("selection set-limits", typeof(SetSelectionLimitsRequest), typeof(NamedSelectionProjection), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "selection", new CliCommandSyntax(
                "selection set-limits",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("name", "<name>", required: true),
                    CliCommandSyntax.Opt("expected-revision", "<revision>", required: true),
                    CliCommandSyntax.Opt("time-mode", "estimated|explicit"),
                    CliCommandSyntax.Opt("time-limit-ms", "<ms>"),
                    CliCommandSyntax.Opt("parser-work-limit", "<work|none>"),
                ])),
        },
        new CommandDescriptor("setup skip", typeof(SkipSetupRequest), typeof(ProjectSetupResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "setup", new CliCommandSyntax(
                "setup skip", [CliCommandSyntax.Opt("project", "<fwdata>", required: true)])),
        },
        new CommandDescriptor("store relocate", typeof(StoreRelocateRequest), typeof(StoreRelocateResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "store", new CliCommandSyntax(
                "store relocate",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("confirm", "\"" + StoreRelocateCommand.ConfirmationPhrase + "\"", required: true),
                    CliCommandSyntax.Flag("match-by-name"),
                ])),
        },
        new CommandDescriptor("store prune", typeof(StorePruneRequest), typeof(StorePruneResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "store", new CliCommandSyntax(
                "store prune",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.OptValue("forget-missing", "<fwdata>"),
                    CliCommandSyntax.Group(required: false, allOrNone: true,
                        new CliOptionSpec("apply", CliOptionKind.Flag),
                        new CliOptionSpec("plan", CliOptionKind.Value, Placeholder: "<planId>")),
                ])),
        },
        new CommandDescriptor("texts list", typeof(TextInventoryRequest), typeof(TextInventoryResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "texts", new CliCommandSyntax(
                "texts list",
                [CliCommandSyntax.Opt("project", "<fwdata>", required: true), CliCommandSyntax.Opt("limit", "<n>"), CliCommandSyntax.Opt("cursor", "<c>")])),
        },
        new CommandDescriptor("word read-state", typeof(WordReadStateRequest), typeof(WordReadStateResponse), CommandSurface.Developer, AgentClass.Draft)
        {
            Cli = new CliCommandMetadata("Project", "word", new[]
            {
                "word read-state --project <fwdata> --text <textId> [--read | --unread] " +
                "[--occurrences <paragraphId>/<segmentId>/<wordIndex>[,...]] " +
                "[--expected-context <json>] [--json]",
                "With no action flag, it reads state; without occurrence anchors, an action applies to every word in the Text.",
            })
            {
                Syntax = new CliCommandSyntax("word read-state",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("text", "<textId>", required: true),
                    CliCommandSyntax.OneOf(required: false,
                        new CliOptionSpec("read", CliOptionKind.Flag),
                        new CliOptionSpec("unread", CliOptionKind.Flag)),
                    CliCommandSyntax.Opt("occurrences", "<paragraphId>/<segmentId>/<wordIndex>[,...]"),
                    CliCommandSyntax.Opt("expected-context", "<json>"),
                ]),
            },
        },

        new CommandDescriptor("phonology-examples save", typeof(SavePhonologyExamplesRequest),
            typeof(PhonologyExamplesSavedResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "phonology-examples", new CliCommandSyntax(
                "phonology-examples save",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("file", "<examples.json>", required: true),
                ])),
        },
        new CommandDescriptor("phonology-examples list", typeof(ListPhonologyExamplesRequest),
            typeof(PhonologyExamplesListResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = new CliCommandMetadata("Project", "phonology-examples", new[] { "phonology-examples list --project <fwdata> [--limit <1-100>] " +
                "[--cursor <c>] [--limit <rows>] [--json]" })
            {
                Syntax = new CliCommandSyntax("phonology-examples list",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("limit", "<1-100>"),
                    CliCommandSyntax.Opt("cursor", "<c>"),
                ]),
            },
        },
        new CommandDescriptor("phonology-examples show", typeof(ShowPhonologyExamplesRequest),
            typeof(PhonologyExamplesPageResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "phonology-examples", new CliCommandSyntax(
                "phonology-examples show",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<revisionId>", required: true),
                    CliCommandSyntax.Opt("limit", "<1-100>"),
                    CliCommandSyntax.Opt("cursor", "<c>"),
                ])),
        },
        new CommandDescriptor("phonology-examples check", typeof(PhonologyCheckRequest),
            typeof(JobEnqueuedResponse), CommandSurface.Released, AgentClass.Evaluate)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "phonology-examples", new CliCommandSyntax(
                "phonology-examples check",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<revisionId>", required: true),
                    CliCommandSyntax.Opt("work-cap", "<n>"),
                    CliCommandSyntax.Opt("timeout-ms", "<ms>"),
                    CliCommandSyntax.Flag("wait"),
                    CliCommandSyntax.Opt("wait-timeout-ms", "<ms>"),
                ])),
        },
        new CommandDescriptor("phonology-examples results", typeof(PhonologyResultsRequest),
            typeof(PhonologyResultsResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = new CliCommandMetadata("Project", "phonology-examples", new[] { "phonology-examples results --project <fwdata> <assessmentId> [--limit <1-100>] " +
                "[--cursor <c>] [--json]",
                "phonology-examples results --project <fwdata> <assessmentId> --example <exampleId> " +
                "[--out <path.json>] [--json]" })
            {
                Syntax = new CliCommandSyntax("phonology-examples results",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<assessmentId>", required: true),
                    CliCommandSyntax.Opt("limit", "<1-100>"),
                    CliCommandSyntax.Opt("cursor", "<c>"),
                    CliCommandSyntax.Opt("example", "<exampleId>"),
                    CliCommandSyntax.Opt("out", "<path.json>"),
                ]),
            },
        },

        new CommandDescriptor("writing-systems", typeof(WritingSystemsRequest),
            typeof(WritingSystemsResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "writing-systems", new CliCommandSyntax(
                "writing-systems", [CliCommandSyntax.Opt("project", "<fwdata>", required: true)])),
        },

        // GdrQuery: the Grammar Guide from the current Baseline.
        new CommandDescriptor("guide list", typeof(GdrListRequest), typeof(GdrListResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "guide", new CliCommandSyntax(
                "guide list",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("limit", "<n>"),
                    CliCommandSyntax.Opt("cursor", "<cursor>"),
                    CliCommandSyntax.Nested(false,
                        new CliOptionSpec("out", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("force", CliOptionKind.Flag)),
                ])),
        },
        new CommandDescriptor("guide show", typeof(GdrShowRequest), typeof(GdrShowResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = new CliCommandMetadata("Project", "guide", new[] { "guide show --project <fwdata> <section-id> [--as-of <draft-or-proposal>] [--limit <n>] [--cursor <cursor>] [--out <file> [--force]] [--json | --format fw-md]" })
            {
                Syntax = new CliCommandSyntax("guide show",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<section-id>", required: true),
                    CliCommandSyntax.Opt("as-of", "<draft-or-proposal>"),
                    CliCommandSyntax.Opt("limit", "<n>"),
                    CliCommandSyntax.Opt("cursor", "<cursor>"),
                    CliCommandSyntax.Nested(false,
                        new CliOptionSpec("out", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("force", CliOptionKind.Flag, AcceptsExplicitBool: true)),
                    CliCommandSyntax.Opt("format", "fw-md"),
                ]),
            },
        },
        new CommandDescriptor("guide check", typeof(GdrCheckRequest), typeof(GdrCheckResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = new CliCommandMetadata("Project", "guide", new[] { "guide check --project <fwdata> [--no-run | --build] [--claims [--approved <file.jsonl>] [--at <baseline|proposal-id>] [--limit <n>] [--cursor <cursor>] [--out <file> [--force]]] [--timeout <seconds>] [--json]",
                "guide check --project <fwdata> --wording [--file <markdown file>] [--allow <term,...>] [--json]" })
            {
                Syntax = new CliCommandSyntax("guide check",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.OneOf(required: false,
                        new CliOptionSpec("no-run", CliOptionKind.Flag),
                        new CliOptionSpec("build", CliOptionKind.Flag)),
                    CliCommandSyntax.Nested(false,
                        new CliOptionSpec("claims", CliOptionKind.Flag),
                        new CliOptionSpec("approved", CliOptionKind.Value, Placeholder: "<file.jsonl>"),
                        new CliOptionSpec("at", CliOptionKind.Value, Placeholder: "<baseline|proposal-id>"),
                        new CliOptionSpec("limit", CliOptionKind.Value, Placeholder: "<n>"),
                        new CliOptionSpec("cursor", CliOptionKind.Value, Placeholder: "<cursor>"),
                        new CliOptionSpec("out", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("force", CliOptionKind.Flag, AcceptsExplicitBool: true)),
                    CliCommandSyntax.Opt("timeout", "<seconds>"),
                    CliCommandSyntax.Flag("wording"),
                    CliCommandSyntax.Opt("file", "<markdown file>"),
                    CliCommandSyntax.Opt("allow", "<term,...>"),
                    CliCommandSyntax.Opt("format", "fw-md"),
                ]),
            },
        },
        new CommandDescriptor("guide edit", typeof(GdrEditRequest), typeof(GdrEditResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "guide", new CliCommandSyntax(
                "guide edit",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<section-id>", required: true),
                    CliCommandSyntax.Opt("from-file", "<file.md | ->", required: true),
                    CliCommandSyntax.Opt("draft", "<name>"),
                ])),
        },
        new CommandDescriptor("guide add", typeof(GdrAddRequest), typeof(GdrAddResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "guide", new CliCommandSyntax(
                "guide add",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("title", "<text>", required: true),
                    CliCommandSyntax.Opt("parent", "<section-id>"),
                    CliCommandSyntax.Opt("after", "<section-id>"),
                    CliCommandSyntax.Opt("from-file", "<file.md | ->"),
                    CliCommandSyntax.Opt("ws", "<tag>"),
                    CliCommandSyntax.Opt("draft", "<name>"),
                ])),
        },
        new CommandDescriptor("guide move", typeof(GdrMoveRequest), typeof(GdrMoveResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "guide", new CliCommandSyntax(
                "guide move",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<section-id>", required: true),
                    CliCommandSyntax.Opt("parent", "<section-id>"),
                    CliCommandSyntax.OneOf(required: false,
                        new CliOptionSpec("after", CliOptionKind.Value, Placeholder: "<section-id>"),
                        new CliOptionSpec("before", CliOptionKind.Value, Placeholder: "<section-id>")),
                    CliCommandSyntax.Opt("draft", "<name>"),
                ])),
        },
        new CommandDescriptor("guide refresh-tables", typeof(GdrRefreshTablesRequest), typeof(GdrRefreshTablesResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "guide", new CliCommandSyntax(
                "guide refresh-tables",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<section-id>", required: false),
                    CliCommandSyntax.Opt("query", "<id>"),
                    CliCommandSyntax.Opt("draft", "<name>"),
                ])),
        },
        new CommandDescriptor("guide source add", typeof(GuideSourceAddRequest), typeof(GuideSourceAddResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "guide", new CliCommandSyntax(
                "guide source add",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("kind", "<grammar|dictionary|corpus|analyser|article|person>", required: true),
                    CliCommandSyntax.Opt("title", "<text>", required: true),
                    CliCommandSyntax.Opt("citation", "<text>"),
                    CliCommandSyntax.Opt("url", "<url>"),
                    CliCommandSyntax.Opt("repo", "<url>"),
                    CliCommandSyntax.Opt("revision", "<rev>"),
                    CliCommandSyntax.Opt("author", "<text>"),
                    CliCommandSyntax.Opt("edition", "<text>"),
                    CliCommandSyntax.Opt("license", "<text>"),
                    CliCommandSyntax.Opt("draft", "<name>"),
                ])),
        },
        new CommandDescriptor("guide source link", typeof(GuideSourceLinkRequest), typeof(GuideSourceLinkResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "guide", new CliCommandSyntax(
                "guide source link",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<section-id>", required: true),
                    CliCommandSyntax.Pos("<source-id-or-title>", required: true),
                    CliCommandSyntax.Opt("at", "<locator>"),
                    CliCommandSyntax.Opt("draft", "<name>"),
                ])),
        },
        new CommandDescriptor("guide source list", typeof(GuideSourceListRequest), typeof(GuideSourceListResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "guide", new CliCommandSyntax(
                "guide source list",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("kind", "<kind>"),
                    CliCommandSyntax.Opt("section", "<section-id>"),
                    CliCommandSyntax.Opt("source", "<id-or-title>"),
                    CliCommandSyntax.Opt("limit", "<n>"),
                    CliCommandSyntax.Opt("cursor", "<c>"),
                ])),
        },
        new CommandDescriptor("guide pattern add", typeof(GuidePatternAddRequest), typeof(GuidePatternAddResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "guide", new CliCommandSyntax(
                "guide pattern add",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<section-id>", required: true),
                    CliCommandSyntax.Pos("<form>", required: true),
                    CliCommandSyntax.Pos("<form>", required: true),
                    CliCommandSyntax.Pos("<form>...", required: false, variadic: true),
                    CliCommandSyntax.Opt("pos", "<id>"),
                    CliCommandSyntax.Opt("infl-class", "<id>"),
                    CliCommandSyntax.Opt("slot", "<id>"),
                    CliCommandSyntax.Opt("draft", "<name>"),
                ])),
        },
        new CommandDescriptor("guide pattern retire", typeof(GuidePatternRetireRequest), typeof(GuidePatternRetireResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "guide", new CliCommandSyntax(
                "guide pattern retire",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<pattern-id>", required: true),
                    CliCommandSyntax.Opt("draft", "<name>"),
                ]), positionalArgument: "pattern"),
        },
        new CommandDescriptor("guide pattern approve", typeof(GuidePatternApproveRequest), typeof(GuidePatternApproveResponse), CommandSurface.Released, AgentClass.HumanOnly)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "guide", new CliCommandSyntax(
                "guide pattern approve",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<pattern-id>", required: true),
                    CliCommandSyntax.Opt("draft", "<name>"),
                ]), positionalArgument: "pattern"),
        },
        new CommandDescriptor("guide reaffirm", typeof(GuideReaffirmRequest), typeof(GuideReaffirmResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "guide", new CliCommandSyntax(
                "guide reaffirm",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("reason", "<one line>", required: true),
                    CliCommandSyntax.Opt("section", "<section-id>"),
                    CliCommandSyntax.Opt("draft", "<name>"),
                ])),
        },
        new CommandDescriptor("guide decide", typeof(GdrDecideRequest), typeof(GdrEditResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = new CliCommandMetadata("Project", "guide", new[] { "guide decide --project <fwdata> <section-id> --choosing <A> --over <B> --because <reason> [--dry-run] [--draft <name>] [--json]",
                "guide decide --project <fwdata> --from <file.jsonl|-> [--dry-run] [--draft <name>] [--json]" })
            {
                Syntax = new CliCommandSyntax("guide decide",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<section-id>", required: false),
                    CliCommandSyntax.Opt("choosing", "<A>"),
                    CliCommandSyntax.Opt("over", "<B>"),
                    CliCommandSyntax.Opt("because", "<reason>"),
                    CliCommandSyntax.Opt("from", "<file.jsonl|->"),
                    CliCommandSyntax.Flag("dry-run"),
                    CliCommandSyntax.Opt("draft", "<name>"),
                ]),
            },
        },

        // SourceQuery: Motif Sources from the current Baseline and the local file, behind the developer gate
        new CommandDescriptor("source list", typeof(SourceListRequest), typeof(SourceListResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "source", new CliCommandSyntax(
                "source list",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Flag("all"),
                    CliCommandSyntax.Opt("limit", "<n>"),
                    CliCommandSyntax.Opt("cursor", "<c>"),
                ])),
        },
        new CommandDescriptor("source show", typeof(SourceShowRequest), typeof(SourceShowResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "source", new CliCommandSyntax(
                "source show",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<id>", required: true),
                    CliCommandSyntax.Opt("limit", "<n>"),
                    CliCommandSyntax.Opt("cursor", "<c>"),
                ])),
        },
        new CommandDescriptor("source passage", typeof(SourcePassageRequest), typeof(SourcePassageResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "source", new CliCommandSyntax(
                "source passage",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("source", "<id>", required: true),
                    CliCommandSyntax.Opt("ref", "<chapter>", required: true),
                    CliCommandSyntax.Opt("limit", "100"),
                    CliCommandSyntax.Opt("cursor", "<opaque>"),
                ])),
        },
        new CommandDescriptor("source where", typeof(SourceWhereRequest), typeof(SourceWhereResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "source", new CliCommandSyntax(
                "source where",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<ref>", required: true),
                    CliCommandSyntax.Opt("source", "<id>"),
                    CliCommandSyntax.Opt("limit", "<n>"),
                    CliCommandSyntax.Opt("cursor", "<c>"),
                ])),
        },
        new CommandDescriptor("current get", typeof(CurrentGetRequest), typeof(CurrentGetResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "current", new CliCommandSyntax(
                "current get", [CliCommandSyntax.Opt("project", "<fwdata>", required: true), CliCommandSyntax.Opt("source", "<id>")])),
        },
        new CommandDescriptor("source set-folder", typeof(SourceSetFolderRequest), typeof(SourceLocalResponse), CommandSurface.Developer, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "source", new CliCommandSyntax(
                "source set-folder",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<id>", required: true),
                    CliCommandSyntax.Pos("<path>", required: true),
                ])),
        },
        new CommandDescriptor("source clear-folder", typeof(SourceClearFolderRequest), typeof(SourceLocalResponse), CommandSurface.Developer, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "source", new CliCommandSyntax(
                "source clear-folder",
                [CliCommandSyntax.Opt("project", "<fwdata>", required: true), CliCommandSyntax.Pos("<id>", required: true)])),
        },
        new CommandDescriptor("source add", typeof(SourceAddRequest), typeof(SourceStageResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = new CliCommandMetadata("Project", "source", new[]
            {
                "source add --project <fwdata> <id> --name <text> --versification <name> --context <ranges> [--kind paratext] [--folder <path>] [--apply [--message <text>] [--note] [--effects]] [--json]",
                "source add --project <fwdata> <id> --name <text> --kind corpus|word-list|non-word --path <folder|file> [--origin <text>] [--licence <text>] [--filter <text>] [--bundle <bundle.json>] [--uri <url>] [--tokeniser <name> --tokeniser-version <v>] [--tokeniser-notes <text>] [--may-derive true|false] [--may-redistribute true|false] [--may-use-commercially true|false] [--requires-attribution true|false] [--licence-basis <text>] [--apply [--message <text>] [--note] [--effects]] [--json]",
            })
            {
                Syntax = new CliCommandSyntax("source add",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<id>", required: true),
                    CliCommandSyntax.Opt("name", "<text>", required: true),
                    CliCommandSyntax.Opt("versification", "<name>"),
                    CliCommandSyntax.Opt("context", "<ranges>"),
                    CliCommandSyntax.Opt("kind", "paratext|corpus|word-list|non-word"),
                    CliCommandSyntax.Opt("folder", "<path>"),
                    CliCommandSyntax.Opt("path", "<folder|file>"),
                    CliCommandSyntax.Opt("origin", "<text>"),
                    CliCommandSyntax.Opt("licence", "<text>"),
                    CliCommandSyntax.Opt("filter", "<text>"),
                    CliCommandSyntax.Opt("bundle", "<bundle.json>"),
                    CliCommandSyntax.Opt("uri", "<url>"),
                    CliCommandSyntax.Opt("tokeniser", "<name>"),
                    CliCommandSyntax.Opt("tokeniser-version", "<v>"),
                    CliCommandSyntax.Opt("tokeniser-notes", "<text>"),
                    CliCommandSyntax.Opt("may-derive", "true|false"),
                    CliCommandSyntax.Opt("may-redistribute", "true|false"),
                    CliCommandSyntax.Opt("may-use-commercially", "true|false"),
                    CliCommandSyntax.Opt("requires-attribution", "true|false"),
                    CliCommandSyntax.Opt("licence-basis", "<text>"),
                    CliCommandSyntax.Nested(false,
                        new CliOptionSpec("apply", CliOptionKind.Flag),
                        new CliOptionSpec("message", CliOptionKind.Value, Placeholder: "<text>"),
                        new CliOptionSpec("note", CliOptionKind.Flag),
                        new CliOptionSpec("effects", CliOptionKind.Flag)),
                ]),
            },
        },
        new CommandDescriptor("source approve", typeof(SourceApproveRequest), typeof(SourceApprovalStageResponse), CommandSurface.Developer, AgentClass.HumanOnly)
        {
            Cli = new CliCommandMetadata("Project", "source", new[] { "source approve --project <fwdata> <id> <anchor> (--analysis <id> | --wordform <id> --reading <json>) [--bulk] [--apply [--message <text>] [--note] [--effects]] [--json]" })
            {
                Syntax = new CliCommandSyntax("source approve",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<id>", required: true),
                    CliCommandSyntax.Pos("<anchor>", required: true),
                    CliCommandSyntax.Opt("analysis", "<id>"),
                    CliCommandSyntax.Opt("wordform", "<id>"),
                    CliCommandSyntax.Opt("reading", "<json>"),
                    CliCommandSyntax.Flag("bulk"),
                    CliCommandSyntax.Nested(false,
                        new CliOptionSpec("apply", CliOptionKind.Flag),
                        new CliOptionSpec("message", CliOptionKind.Value, Placeholder: "<text>"),
                        new CliOptionSpec("note", CliOptionKind.Flag),
                        new CliOptionSpec("effects", CliOptionKind.Flag)),
                ]),
            },
        },
        new CommandDescriptor("source clear", typeof(SourceClearApprovalRequest), typeof(SourceApprovalStageResponse), CommandSurface.Developer, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "source", new CliCommandSyntax(
                "source clear",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<id>", required: true),
                    CliCommandSyntax.Pos("<anchor>", required: true),
                    CliCommandSyntax.Nested(required: false,
                        new CliOptionSpec("apply", CliOptionKind.Flag),
                        new CliOptionSpec("message", CliOptionKind.Value, Placeholder: "<text>"),
                        new CliOptionSpec("note", CliOptionKind.Flag),
                        new CliOptionSpec("effects", CliOptionKind.Flag)),
                ])),
        },
        new CommandDescriptor("current set", typeof(CurrentSetRequest), typeof(SourceLocalResponse), CommandSurface.Developer, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "current", new CliCommandSyntax(
                "current set", [CliCommandSyntax.Opt("project", "<fwdata>", required: true), CliCommandSyntax.Pos("<id>", required: true), CliCommandSyntax.Pos("<ref>", required: true)])),
        },
        new CommandDescriptor("current set --clear", typeof(CurrentClearRequest), typeof(SourceLocalResponse), CommandSurface.Developer, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "current", new CliCommandSyntax(
                "current set", [CliCommandSyntax.Opt("project", "<fwdata>", required: true), CliCommandSyntax.Pos("<id>", required: true), CliCommandSyntax.Flag("clear", required: true)])),
        },

        // Overview and Timing
        new CommandDescriptor("overview", typeof(OverviewRequest), typeof(OverviewResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "overview", new CliCommandSyntax(
                "overview", [CliCommandSyntax.Opt("project", "<fwdata>", required: true), CliCommandSyntax.Opt("proposal", "<id>")])),
        },
        new CommandDescriptor("difference produce", typeof(ProposalDifferenceProduceRequest), typeof(ProposalDifferenceProduceResponse), CommandSurface.Released, AgentClass.Evaluate)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "difference", new CliCommandSyntax(
                "difference produce",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("proposal", "<id>", required: true),
                    CliCommandSyntax.Opt("text", "<guid>", required: true),
                    CliCommandSyntax.Opt("job", "<id>"),
                    CliCommandSyntax.Opt("reference", "human|source-validated"),
                    CliCommandSyntax.Opt("limit", "<n>"),
                    CliCommandSyntax.Opt("cursor", "<cursor>"),
                    CliCommandSyntax.OneOf(required: false,
                        new CliOptionSpec("word", CliOptionKind.Value, Placeholder: "<word>"),
                        new CliOptionSpec("saved", CliOptionKind.Flag)),
                ])),
        },
        new CommandDescriptor("group", typeof(GroupRequest), typeof(GroupResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "group", new CliCommandSyntax(
                "group",
                [
                    CliCommandSyntax.Pos("<suffix|prefix>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.OneOf(required: true,
                        new CliOptionSpec("ending", CliOptionKind.Value, Placeholder: "<text>"),
                        new CliOptionSpec("start", CliOptionKind.Value, Placeholder: "<text>"),
                        new CliOptionSpec("pattern", CliOptionKind.Value, Placeholder: "<regex>")),
                    CliCommandSyntax.Opt("parse-state", "parsed|unparsed|approved|all"),
                    CliCommandSyntax.Opt("limit", "<1-200>"),
                    CliCommandSyntax.Opt("cursor", "<c>"),
                    CliCommandSyntax.Opt("min-stem", "<N>"),
                    CliCommandSyntax.Opt("fold", "<set>"),
                    CliCommandSyntax.Opt("as-of", "baseline|<proposalId>"),
                    CliCommandSyntax.Opt("format", "table|json"),
                ])),
        },
        new CommandDescriptor("workset build", typeof(WorksetBuildRequest), typeof(WorksetBuildResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "workset", new CliCommandSyntax(
                "workset build",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("hypothesis", "<H-n>", required: true),
                    CliCommandSyntax.Opt("max", "<1-5000>"),
                    CliCommandSyntax.Opt("sanity", "<0-1000>"),
                    CliCommandSyntax.Opt("seed", "<n>"),
                    CliCommandSyntax.Opt("out", "<words.tsv>"),
                ])),
        },
        new CommandDescriptor("proposal trial", typeof(ProposalTrialRequest), typeof(ProposalTrialAnswer), CommandSurface.Released, AgentClass.Evaluate)
        {
            Cli = new CliCommandMetadata("Commands", "proposal trial", new[] { "proposal trial --project <fwdata> <proposalId> [--job <id>|--report <id>] [--limit <1-200>] [--json]",
                "proposal trial --project <fwdata> <proposalId> --latest [--json]",
                "proposal trial --project <fwdata> <proposalId> [--job <id>|--report <id>] --out <file.jsonl> [--force] [--select <report|rows|stopped,...|open>] [--expect-retired <file>] [--expect-added <file>] [--max-doubled <n>] [--max-doubled-frac <0-1>] [--expect-gold-doubled <file>] [--keep-case] [--write-receipt <file>] [--json]",
                "proposal trial --project <fwdata> <proposalId> [--job <id>|--report <id>] (--expect-retired <file> | --expect-added <file> | --max-doubled <n> | --max-doubled-frac <0-1> | --expect-gold-doubled <file>)... [--keep-case] [--write-receipt <file>] [--json]",
                "proposal trial --project <fwdata> <proposalId> [--job <id>|--report <id>] --refresh-report [--expect-loss <file>] [--expect-gold-doubled <file>] [--expect-capped <file>] [--expect-open <file>] [--expect-work <reason>] [--expect-declared-sets <digest>] [--out <file.jsonl> [--select <report|rows|stopped,...|open>]] [--json]" })
            {
                Syntax = new CliCommandSyntax("proposal trial",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<proposalId>", required: true),
                    CliCommandSyntax.OneOf(required: false,
                        new CliOptionSpec("job", CliOptionKind.Value, Placeholder: "<id>"),
                        new CliOptionSpec("report", CliOptionKind.Value, Placeholder: "<id>")),
                    CliCommandSyntax.Flag("latest"),
                    CliCommandSyntax.Opt("limit", "<1-200>"),
                    CliCommandSyntax.Opt("out", "<file.jsonl>"),
                    CliCommandSyntax.Flag("force", acceptsExplicitBool: true),
                    CliCommandSyntax.Opt("select", "<report|rows|stopped,...|open>"),
                    CliCommandSyntax.Flag("refresh-report"),
                    CliCommandSyntax.Opt("expect-loss", "<file>"),
                    CliCommandSyntax.Opt("expect-declared-sets", "<digest>"),
                    CliCommandSyntax.Opt("expect-capped", "<file>"),
                    CliCommandSyntax.Opt("expect-open", "<file>"),
                    CliCommandSyntax.Opt("expect-work", "<reason>"),
                    CliCommandSyntax.Opt("expect-retired", "<file>"),
                    CliCommandSyntax.Opt("expect-added", "<file>"),
                    CliCommandSyntax.Opt("max-doubled", "<n>"),
                    CliCommandSyntax.Opt("max-doubled-frac", "<0-1>"),
                    CliCommandSyntax.Opt("expect-gold-doubled", "<file>"),
                    CliCommandSyntax.Flag("keep-case"),
                    CliCommandSyntax.Opt("write-receipt", "<file>"),
                ]),
            },
        },
        new CommandDescriptor("warnings", typeof(WarningsRequest), typeof(WarningsResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "warnings", new CliCommandSyntax(
                "warnings",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("proposal", "<id>"),
                    CliCommandSyntax.Opt("kind", "<code>"),
                    CliCommandSyntax.Flag("left-out"),
                    CliCommandSyntax.Opt("limit", "<1-200>"),
                    CliCommandSyntax.Opt("cursor", "<c>"),
                    CliCommandSyntax.Nested(required: false,
                        new CliOptionSpec("out", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("force", CliOptionKind.Flag)),
                ])),
        },
        new CommandDescriptor("grammar check", typeof(GrammarCheckRequest), typeof(GrammarCheckResponse), CommandSurface.Released, AgentClass.Evaluate)
        {
            NeverRecapturesBaseline = true,
            Cli = CliCommandMetadata.FromSyntax("Project", "grammar", new CliCommandSyntax(
                "grammar check",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("stored-analyses", "budget|all|off"),
                    CliCommandSyntax.Opt("limit", "<1-200>"),
                    CliCommandSyntax.Opt("cursor", "<c>"),
                    CliCommandSyntax.Nested(required: false,
                        new CliOptionSpec("out", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("force", CliOptionKind.Flag)),
                ])),
        },
        new CommandDescriptor("grammar progress", typeof(GrammarProgressRequest), typeof(GrammarProgressResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "grammar", new CliCommandSyntax(
                "grammar progress",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("limit", "<n>"),
                    CliCommandSyntax.Opt("cursor", "<cursor>"),
                    CliCommandSyntax.Nested(required: false,
                        new CliOptionSpec("out", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("force", CliOptionKind.Flag)),
                ])),
        },
        new CommandDescriptor("grammar duplication", typeof(GrammarDuplicationRequest), typeof(GrammarDuplicationResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "grammar", new CliCommandSyntax(
                "grammar duplication",
                [CliCommandSyntax.Opt("project", "<fwdata>", required: true), CliCommandSyntax.Opt("limit", "<n>"), CliCommandSyntax.Opt("cursor", "<cursor>")])),
        },
        new CommandDescriptor("activity", typeof(ActivityRequest), typeof(ActivitySummary), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Project", "activity", new CliCommandSyntax(
                "activity",
                [CliCommandSyntax.Opt("log", "<file.jsonl|folder>", required: true), CliCommandSyntax.Opt("limit", "<n>"), CliCommandSyntax.Opt("cursor", "<c>")])),
        },


        // ExplainQuery: why the parser did what it did for one word or morpheme, in any grammar state
        new CommandDescriptor("explain", typeof(ExplainRequest), typeof(System.Text.Json.Nodes.JsonObject), CommandSurface.Released, AgentClass.Evaluate)
        {
            NeverRecapturesBaseline = true,
            Cli = new CliCommandMetadata("Trace", "explain", new[]
            {
                "explain --word <word> --project <fwdata> [--at <baseline|proposal-id>] [--max-paths <1-64>] [--show paths|steps|forms] [--out <file> [--force]] [--cursor <c> [--limit <n>]] [--json|--format md]",
                "explain --word <word> --expect <morphs> [--expect <morphs> ...] --project <fwdata> [--at <baseline|proposal-id>] [--json]",
                "explain --word <word> --at <proposal-id> --vs baseline --project <fwdata> [--max-paths <1-64>] [--json]",
                "explain --morpheme <root> [--with <morpheme> ...] --project <fwdata> [--at <baseline|proposal-id>] [--timeout-ms <n>] [--max-work <n>] [--json|--format md]",
                "explain --batch <rows.jsonl> --project <fwdata> --out <rows-out.jsonl> [--at <baseline|proposal-id>] [--timeout-ms <n>] [--max-work <n>] [--force] [--json]",
                "explain --load <trace.json> [--json]",
                "Why the parser did what it did for one word or one morpheme. --word alone shows where each candidate path stopped (paths),",
                "its full trace of attempts (--show steps) or the forms generated from each analysis (--show forms); with --expect it asks why the",
                "word did not parse as those morphs; with --at <proposal> --vs baseline it says why the Proposal lost Readings. --morpheme generates every",
                "form for a root, alone or with --with morphemes; --batch does so for many rows into --out; --load reads a saved trace.",
                "JSON answers stop at 8 KB with counts whole and a nextCursor for the rest; --out writes everything. A project whose parser is busy",
                "makes the call wait its turn, then refuse parse.already-running with the call to repeat.",
            })
            {
                Syntax = new CliCommandSyntax("explain",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>"),
                    CliCommandSyntax.Opt("word", "<word>"),
                    CliCommandSyntax.Opt("morpheme", "<root>"),
                    CliCommandSyntax.Repeatable("with", "<morpheme>"),
                    CliCommandSyntax.Repeatable("expect", "<morphs>"),
                    CliCommandSyntax.Opt("batch", "<rows.jsonl>"),
                    CliCommandSyntax.Opt("load", "<trace.json>"),
                    CliCommandSyntax.Opt("at", "<baseline|proposal-id>"),
                    CliCommandSyntax.Opt("vs", "baseline"),
                    CliCommandSyntax.Opt("show", "paths|steps|forms"),
                    CliCommandSyntax.Opt("max-paths", "<1-64>"),
                    CliCommandSyntax.Opt("max-work", "<n>"),
                    CliCommandSyntax.Opt("timeout-ms", "<n>"),
                    CliCommandSyntax.Nested(false,
                        new CliOptionSpec("out", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("force", CliOptionKind.Flag, AcceptsExplicitBool: true)),
                    CliCommandSyntax.Nested(false,
                        new CliOptionSpec("cursor", CliOptionKind.Value, Placeholder: "<c>"),
                        new CliOptionSpec("limit", CliOptionKind.Value, Placeholder: "<n>")),
                    CliCommandSyntax.Opt("format", "md"),
                ]),
            },
        },
        new CommandDescriptor("forms transduce", typeof(FormsTransduceRequest), typeof(FormsTransduceResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = new CliCommandMetadata("Trace", "forms", new[]
            {
                "forms transduce --from <ws> --to <ws> (--converter <icu-id> | --converter-rules <file>) [--kinds lexeme,allomorph,phoneme-code,wordform] --project <fwdata> [--overwrite] [--write --draft <name> [--guide <section-id>[,<section-id>...]]] [--json]",
                "Fills the --to writing system's forms from the --from forms with an ICU transliterator such as Tamil-Latin, once, as FieldWorks' Bulk Edit,",
                "Transduce does (--converter-rules takes a file of custom ICU transform rules; --kinds limits which kinds convert, so phoneme codes can take their own rules in a second pass): lexeme forms, allomorphs, phoneme codes and wordforms. Without --write it only counts what it would fill, skip (the target already",
                "holds text, kept unless --overwrite, or already equals the result) and fail (the converter gave nothing). --write stages the writes in the Draft; a person Applies.",
                "Alone, `--print-example tamil-words` (or `tamil-codes`) prints that shipped example rules file to stdout and reads no project.",
            })
            {
                Syntax = new CliCommandSyntax("forms transduce",
                [
                    CliCommandSyntax.Opt("from", "<ws>"),
                    CliCommandSyntax.Opt("to", "<ws>"),
                    CliCommandSyntax.OneOf(required: false,
                        new CliOptionSpec("converter", CliOptionKind.Value, Placeholder: "<icu-id>"),
                        new CliOptionSpec("converter-rules", CliOptionKind.Value, Placeholder: "<file>")),
                    CliCommandSyntax.Opt("kinds", "lexeme,allomorph,phoneme-code,wordform"),
                    CliCommandSyntax.Opt("project", "<fwdata>"),
                    CliCommandSyntax.Flag("overwrite"),
                    CliCommandSyntax.Nested(false,
                        new CliOptionSpec("write", CliOptionKind.Flag),
                        new CliOptionSpec("draft", CliOptionKind.Value, Placeholder: "<name>")),
                    CliCommandSyntax.Opt("guide", "<section-id>[,<section-id>...]"),
                    CliCommandSyntax.Opt("print-example", "<name>"),
                ]),
            },
        },


        // JobCommands
        new CommandDescriptor("dry-run", typeof(EnqueueDryRunRequest), typeof(JobEnqueuedResponse), CommandSurface.Released, AgentClass.Evaluate)
        {
            NeverRecapturesBaseline = true,
            Cli = CliCommandMetadata.FromSyntax("Commands", "dry-run", new CliCommandSyntax(
                "dry-run",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<proposalId>", required: true),
                    CliCommandSyntax.Flag("wait"),
                ])),
        },
        new CommandDescriptor("dry-run --wait", typeof(WaitForDryRunRequest), typeof(DryRunProjection), CommandSurface.Released, AgentClass.Evaluate)
        {
            NeverRecapturesBaseline = true,
            Cli = CliCommandMetadata.FromSyntax("Commands", "dry-run", new CliCommandSyntax(
                "dry-run",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<proposalId>", required: true),
                    CliCommandSyntax.Flag("wait", required: true),
                    CliCommandSyntax.Flag("wait-terminal"),
                    CliCommandSyntax.Opt("wait-timeout-ms", "<ms>"),
                    CliCommandSyntax.Flag("no-background"),
                    CliCommandSyntax.Flag("effects"),
                ])),
        },
        new CommandDescriptor("trial", typeof(EnqueueTrialRequest), typeof(JobEnqueuedResponse), CommandSurface.Released, AgentClass.Evaluate)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "trial", new CliCommandSyntax(
                "trial",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<proposalId>", required: true),
                    CliCommandSyntax.Opt("scope", "auto|affected|all"),
                    CliCommandSyntax.Opt("max-words", "<N|all>"),
                    CliCommandSyntax.Opt("max-seconds", "<seconds>"),
                    CliCommandSyntax.Nested(false,
                        new CliOptionSpec("wait", CliOptionKind.Flag),
                        new CliOptionSpec("wait-terminal", CliOptionKind.Flag),
                        new CliOptionSpec("wait-timeout-ms", CliOptionKind.Value, Placeholder: "<ms>"),
                        new CliOptionSpec("no-background", CliOptionKind.Flag),
                        new CliOptionSpec("expect-loss", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("expect-gold-doubled", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("expect-capped", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("expect-gain", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("expect-open", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("expect-work", CliOptionKind.Value, Placeholder: "<reason>"),
                        new CliOptionSpec("cost-top", CliOptionKind.Value, Placeholder: "<n>"),
                        new CliOptionSpec("verbose", CliOptionKind.Flag)),
                ])),
        },
        new CommandDescriptor("trial --wait", typeof(WaitForJobRequest), typeof(JobStatusResponse), CommandSurface.Released, AgentClass.Evaluate)
        {
            NeverRecapturesBaseline = true,
            Cli = CliCommandMetadata.FromSyntax("Commands", "trial", new CliCommandSyntax(
                "trial",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Pos("<proposalId>", required: true),
                    CliCommandSyntax.Opt("scope", "auto|affected|all"),
                    CliCommandSyntax.Opt("max-words", "<N|all>"),
                    CliCommandSyntax.Opt("max-seconds", "<seconds>"),
                    CliCommandSyntax.Flag("wait", required: true),
                    CliCommandSyntax.Flag("wait-terminal"),
                    CliCommandSyntax.Opt("wait-timeout-ms", "<ms>"),
                    CliCommandSyntax.Flag("no-background"),
                    CliCommandSyntax.Opt("expect-loss", "<file>"),
                    CliCommandSyntax.Opt("expect-gold-doubled", "<file>"),
                    CliCommandSyntax.Opt("expect-capped", "<file>"),
                    CliCommandSyntax.Opt("expect-gain", "<file>"),
                    CliCommandSyntax.Opt("expect-open", "<file>"),
                    CliCommandSyntax.Opt("expect-work", "<reason>"),
                    CliCommandSyntax.Opt("cost-top", "<n>"),
                    CliCommandSyntax.Flag("verbose"),
                ])),
        },
        new CommandDescriptor("jobs wait", typeof(JobsWaitRequest), typeof(JobStatusResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Jobs", "jobs", new CliCommandSyntax(
                "jobs wait",
                [
                    CliCommandSyntax.Pos("<jobId>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Flag("wait-terminal"),
                    CliCommandSyntax.Opt("wait-timeout-ms", "<ms>"),
                ]), positionalArgument: "job_id"),
        },
        new CommandDescriptor("jobs show", typeof(ShowJobRequest), typeof(JobStatusResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Jobs", "jobs", new CliCommandSyntax(
                "jobs show",
                [
                    CliCommandSyntax.Pos("<jobId>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Nested(required: false,
                        new CliOptionSpec("invocations", CliOptionKind.Flag),
                        new CliOptionSpec("limit", CliOptionKind.Value, Placeholder: "<n>"),
                        new CliOptionSpec("cursor", CliOptionKind.Value, Placeholder: "<c>")),
                ])),
        },
        new CommandDescriptor("jobs assessments", typeof(JobAssessmentsRequest), typeof(JobAssessmentsResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Jobs", "jobs", new CliCommandSyntax(
                "jobs assessments",
                [
                    CliCommandSyntax.Pos("<jobId>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                ])),
        },
        new CommandDescriptor("jobs list", typeof(ListActiveJobsRequest), typeof(JobQueueListResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Jobs", "jobs", new CliCommandSyntax(
                "jobs list",
                [
                    CliCommandSyntax.Flag("all"),
                    CliCommandSyntax.Opt("limit", "<n>"),
                    CliCommandSyntax.Opt("cursor", "<c>"),
                ])),
        },
        new CommandDescriptor("worker stop", typeof(WorkerStopRequest), typeof(WorkerStopResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Jobs", "worker", new CliCommandSyntax(
                "worker stop",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>"),
                    CliCommandSyntax.Opt("root", "<dir>"),
                ])),
        },
        new CommandDescriptor("jobs cancel", typeof(CancelJobRequest), typeof(JobStatusResponse), CommandSurface.Released, AgentClass.Evaluate)
        {
            NeverRecapturesBaseline = true,
            Cli = CliCommandMetadata.FromSyntax("Jobs", "jobs", new CliCommandSyntax(
                "jobs cancel",
                [
                    CliCommandSyntax.Pos("<jobId>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                ])),
        },
        new CommandDescriptor("jobs requeue", typeof(RequeueJobRequest), typeof(JobStatusResponse), CommandSurface.Released, AgentClass.Evaluate)
        {
            NeverRecapturesBaseline = true,
            Cli = CliCommandMetadata.FromSyntax("Jobs", "jobs", new CliCommandSyntax(
                "jobs requeue",
                [
                    CliCommandSyntax.Pos("<jobId>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                ])),
        },
        new CommandDescriptor("jobs move", typeof(MoveJobRequest), typeof(JobStatusResponse), CommandSurface.Released, AgentClass.Evaluate)
        {
            NeverRecapturesBaseline = true,
            Cli = CliCommandMetadata.FromSyntax("Jobs", "jobs", new CliCommandSyntax(
                "jobs move",
                [
                    CliCommandSyntax.Pos("<jobId>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.OneOf(required: true,
                        new CliOptionSpec("before", CliOptionKind.Value, Placeholder: "<jobId>"),
                        new CliOptionSpec("to-top", CliOptionKind.Flag),
                        new CliOptionSpec("to-bottom", CliOptionKind.Flag)),
                ], UsagePrefix: "motif ")),
        },

        // ProposalStandingsCommand
        new CommandDescriptor("proposals", typeof(ProposalStandingsRequest), typeof(ProposalStandings), CommandSurface.Released, AgentClass.Read)
        {
            Cli = new CliCommandMetadata("Commands", "proposals", new[]
            {
                "proposals --project <fwdata> [--include-set-aside | --status <status> | --applied [--composer <verb>]] [--label <label>] [--limit <1-200>] [--cursor <c>] [--out <file> [--force]] [--json]",
            })
            {
                Syntax = new CliCommandSyntax("proposals",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.OneOf(required: false,
                        new CliOptionSpec("include-set-aside", CliOptionKind.Flag),
                        new CliOptionSpec("status", CliOptionKind.Value, Placeholder: "<status>"),
                        // Use the lifecycle wire name so ProposalLifecycleSourceTests keeps guarding this file.
                        new CliOptionSpec(ProposalLifecycle.ToWire(ProposalStatus.Applied), CliOptionKind.Flag)),
                    CliCommandSyntax.Opt("composer", "<verb>"),
                    CliCommandSyntax.Opt("label", "<label>"),
                    CliCommandSyntax.Opt("limit", "<1-200>"),
                    CliCommandSyntax.Opt("cursor", "<c>"),
                    CliCommandSyntax.Nested(false,
                        new CliOptionSpec("out", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("force", CliOptionKind.Flag, AcceptsExplicitBool: true)),
                ]),
            },
        },

        // ProposalLifecycleCommand
        new CommandDescriptor("delete --proposal", typeof(DeleteProposalRequest), typeof(ProposalDeletedResponse),
            CommandSurface.Released, AgentClass.HumanOnly)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "delete", new CliCommandSyntax(
                "delete", [CliCommandSyntax.Opt("proposal", "<id>", required: true), CliCommandSyntax.Opt("project", "<fwdata>", required: true)])),
        },
        new CommandDescriptor("reject --proposal", typeof(DeclineProposalRequest),
            typeof(ProposalStatusChangedResponse), CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "reject", new CliCommandSyntax(
                "reject", [CliCommandSyntax.Opt("proposal", "<id>", required: true), CliCommandSyntax.Opt("project", "<fwdata>", required: true)])),
        },
        new CommandDescriptor("reopen --proposal", typeof(ReopenProposalRequest), typeof(ReopenedResponse),
            CommandSurface.Autonomous, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "reopen", new CliCommandSyntax(
                "reopen",
                [
                    CliCommandSyntax.Opt("proposal", "<id>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("draft", "<name>"),
                ])),
        },
        new CommandDescriptor("withdraw", typeof(WithdrawProposalRequest), typeof(ProposalStatusChangedResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "withdraw", new CliCommandSyntax(
                "withdraw", [CliCommandSyntax.Opt("proposal", "<id>", required: true), CliCommandSyntax.Opt("project", "<fwdata>", required: true)])),
        },
        new CommandDescriptor("proposal review", typeof(ProposalReviewRequest), typeof(ProposalReviewResponse),
            CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "proposal", new CliCommandSyntax(
                "proposal review", [CliCommandSyntax.Opt("project", "<fwdata>", required: true), CliCommandSyntax.Opt("proposal", "<id>")])),
        },
        new CommandDescriptor("proposal rationale", typeof(SetRationaleRequest), typeof(ProposalTextChangedResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = new CliCommandMetadata("Commands", "proposal", new[]
            {
                "proposal rationale <proposalId> --project <fwdata> (--text <markdown> | --file <path|->) [--author <label>] [--person <name>] [--json]",
                "proposal rationale --check (--text <markdown> | --file <path|->) [--project <fwdata>] [--json]",
            })
            {
                Syntax = new CliCommandSyntax("proposal rationale",
                [
                    CliCommandSyntax.Pos("<proposalId>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.OneOf(required: true,
                        new CliOptionSpec("text", CliOptionKind.Value, Placeholder: "<markdown>"),
                        new CliOptionSpec("file", CliOptionKind.Value, Placeholder: "<path|->")),
                    CliCommandSyntax.Opt("author", "<label>"),
                    CliCommandSyntax.Opt("person", "<name>"),
                    new CliSyntaxItem.Option(new CliOptionSpec("check", CliOptionKind.Flag, OmitFromUsage: true)),
                ]),
            },
        },
        new CommandDescriptor("proposal comment add", typeof(AddCommentRequest), typeof(ProposalCommentChangedResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "proposal", new CliCommandSyntax(
                "proposal comment add",
                [
                    CliCommandSyntax.Pos("<proposalId>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.OneOf(required: true,
                        new CliOptionSpec("text", CliOptionKind.Value, Placeholder: "<markdown>"),
                        new CliOptionSpec("file", CliOptionKind.Value, Placeholder: "<path>")),
                    CliCommandSyntax.Opt("author", "<label>"),
                    CliCommandSyntax.Opt("person", "<name>"),
                ])),
        },
        new CommandDescriptor("proposal comment edit", typeof(EditCommentRequest), typeof(ProposalCommentChangedResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "proposal", new CliCommandSyntax(
                "proposal comment edit",
                [
                    CliCommandSyntax.Pos("<proposalId>", required: true),
                    CliCommandSyntax.Pos("<commentId>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.OneOf(required: true,
                        new CliOptionSpec("text", CliOptionKind.Value, Placeholder: "<markdown>"),
                        new CliOptionSpec("file", CliOptionKind.Value, Placeholder: "<path>")),
                ])),
        },
        new CommandDescriptor("proposal comment delete", typeof(DeleteCommentRequest), typeof(ProposalCommentChangedResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "proposal", new CliCommandSyntax(
                "proposal comment delete",
                [
                    CliCommandSyntax.Pos("<proposalId>", required: true),
                    CliCommandSyntax.Pos("<commentId>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                ])),
        },
        new CommandDescriptor("proposal picture add", typeof(AddPictureRequest), typeof(ProposalPictureChangedResponse),
            CommandSurface.Developer, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "proposal", new CliCommandSyntax(
                "proposal picture add",
                [
                    CliCommandSyntax.Pos("<proposalId>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("file", "<webp-png-jpeg-gif-or-bmp>", required: true),
                    CliCommandSyntax.Opt("comment", "<commentId>"),
                    CliCommandSyntax.Opt("caption", "<text>"),
                ])),
        },
        new CommandDescriptor("proposal picture remove", typeof(RemovePictureRequest), typeof(ProposalPictureChangedResponse),
            CommandSurface.Developer, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "proposal", new CliCommandSyntax(
                "proposal picture remove",
                [
                    CliCommandSyntax.Pos("<proposalId>", required: true),
                    CliCommandSyntax.Pos("<pictureId>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                ])),
        },
        new CommandDescriptor("proposal picture show", typeof(ShowPicturesRequest), typeof(ProposalPicturesResponse),
            CommandSurface.Developer, AgentClass.Draft)
        {
            Cli = new CliCommandMetadata("Commands", "proposal", new[]
            {
                "proposal picture show <proposalId> [<pictureId> --out <path>] --project <fwdata> [--json]",
            })
            {
                Syntax = new CliCommandSyntax("proposal picture show",
                [
                    CliCommandSyntax.Pos("<proposalId>", required: true),
                    CliCommandSyntax.Pos("<pictureId>", required: false),
                    CliCommandSyntax.Opt("out", "<path>"),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                ]),
            },
        },
        new CommandDescriptor("proposal looked-at", typeof(ReviewMarkRequest), typeof(ReviewMarkResponse),
            CommandSurface.Developer, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "proposal", new CliCommandSyntax(
                "proposal looked-at",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("proposal", "<id>", required: true),
                    CliCommandSyntax.Opt("entry", "<key>", required: true),
                    CliCommandSyntax.Group(required: false, allOrNone: true,
                        new CliOptionSpec("content-digest", CliOptionKind.Value, Placeholder: "<digest>"),
                        new CliOptionSpec("evidence-digest", CliOptionKind.Value, Placeholder: "<digest>")),
                    CliCommandSyntax.Flag("clear"),
                ])),
        },
        // Labels and links on Proposals themselves: the Backlog's shared tables (ADR 0047).
        new CommandDescriptor("proposal label add", typeof(AddProposalLabelRequest), typeof(ProposalMetaResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "proposal", new CliCommandSyntax(
                "proposal label add",
                [
                    CliCommandSyntax.Pos("<proposalId|draftName>", required: true),
                    CliCommandSyntax.Pos("<label>[,<label>...]", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                ])),
        },
        new CommandDescriptor("proposal label remove", typeof(RemoveProposalLabelRequest), typeof(ProposalMetaResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "proposal", new CliCommandSyntax(
                "proposal label remove",
                [
                    CliCommandSyntax.Pos("<proposalId|draftName>", required: true),
                    CliCommandSyntax.Pos("<label>[,<label>...]", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                ])),
        },
        new CommandDescriptor("proposal link", typeof(LinkProposalRequest), typeof(ProposalMetaResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = new CliCommandMetadata("Commands", "proposal", new[]
            {
                "proposal link <proposalId|draftName> --project <fwdata> (--resolves <BI-n> | --blocked-by <BI-n|ref> | --found-during <BI-n|proposal|ref> | --follow-up-of <BI-n> | --guide <section-id> | --needs-decision <role> --ask <question>) [--json]",
            })
            {
                Syntax = new CliCommandSyntax("proposal link",
                [
                    CliCommandSyntax.Pos("<proposalId|draftName>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("resolves", "<BI-n>"),
                    CliCommandSyntax.Opt("blocked-by", "<BI-n|ref>"),
                    CliCommandSyntax.Opt("found-during", "<BI-n|proposal|ref>"),
                    CliCommandSyntax.Opt("follow-up-of", "<BI-n>"),
                    CliCommandSyntax.Opt("guide", "<section-id>"),
                    CliCommandSyntax.Opt("needs-decision", "<role>"),
                    CliCommandSyntax.Opt("ask", "<question>"),
                ]),
            },
        },
        new CommandDescriptor("proposal unlink", typeof(UnlinkProposalRequest), typeof(ProposalMetaResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = new CliCommandMetadata("Commands", "proposal", new[]
            {
                "proposal unlink <proposalId|draftName> --project <fwdata> (--resolves <BI-n> | --blocked-by <ref> | --found-during <ref> | --follow-up-of <BI-n> | --guide <section-id> | --needs-decision [<role>] [--answer <text>]) [--json]",
            })
            {
                Syntax = new CliCommandSyntax("proposal unlink",
                [
                    CliCommandSyntax.Pos("<proposalId|draftName>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("resolves", "<BI-n>"),
                    CliCommandSyntax.Opt("blocked-by", "<ref>"),
                    CliCommandSyntax.Opt("found-during", "<ref>"),
                    CliCommandSyntax.Opt("follow-up-of", "<BI-n>"),
                    CliCommandSyntax.Opt("guide", "<section-id>"),
                    CliCommandSyntax.OptValue("needs-decision", "<role>"),
                    CliCommandSyntax.Opt("answer", "<text>"),
                ]),
            },
        },
        new CommandDescriptor("proposal black", typeof(SetBlackRecordRequest), typeof(BlackRecordResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = new CliCommandMetadata("Commands", "proposal", new[]
            {
                "proposal black <proposalId|draftName> --project <fwdata> (--rung <1-6> --section <Black section> [--tried <rung>:<why it failed>]... | --not-applicable <bug-fix|cleanup|lexicon|senses|glosses|guide> --reason <line> [--corrects <appliedProposalId>]) [--json]",
            })
            {
                Syntax = new CliCommandSyntax("proposal black",
                [
                    CliCommandSyntax.Pos("<proposalId|draftName>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("rung", "<1-6>"),
                    CliCommandSyntax.Opt("section", "<Black section>"),
                    CliCommandSyntax.Repeatable("tried", "<rung>:<why it failed>"),
                    CliCommandSyntax.Opt("not-applicable", "bug-fix|cleanup|lexicon|senses|glosses|guide"),
                    CliCommandSyntax.Opt("reason", "<line>"),
                    CliCommandSyntax.Opt("corrects", "<appliedProposalId>"),
                ]),
            },
        },
        // RequestCommands
        new CommandDescriptor("list requests", typeof(ListRequestsRequest), typeof(RequestListResponse),
            CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "list", new CliCommandSyntax(
                "list requests",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("status", "open|answered"),
                    CliCommandSyntax.Opt("cursor", "<c>"),
                    CliCommandSyntax.Opt("limit", "<n>"),
                ])),
        },
        new CommandDescriptor("request create", typeof(CreateRequestRequest), typeof(RequestCreatedResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "request", new CliCommandSyntax(
                "request create",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("kind", "word|warning|matrix-cell", required: true),
                    CliCommandSyntax.Opt("target", "<id>", required: true),
                    CliCommandSyntax.Opt("label", "<text>", required: true),
                    CliCommandSyntax.Opt("note", "<text>"),
                ])),
        },
        new CommandDescriptor("request withdraw", typeof(WithdrawRequestRequest), typeof(RequestWithdrawnResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "request", new CliCommandSyntax(
                "request withdraw", [CliCommandSyntax.Pos("<requestId>", required: true), CliCommandSyntax.Opt("project", "<fwdata>", required: true)])),
        },
        new CommandDescriptor("request ask-again", typeof(AskAgainRequest), typeof(RequestCreatedResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "request", new CliCommandSyntax(
                "request ask-again", [CliCommandSyntax.Pos("<proposalId>", required: true), CliCommandSyntax.Opt("project", "<fwdata>", required: true)])),
        },
        // HypothesisCommands: the ledger is CLI-only (ADR 0011); nothing here is an MCP tool.
        new CommandDescriptor("hypothesis add", typeof(AddHypothesisRequest), typeof(HypothesisResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "hypothesis", new CliCommandSyntax(
                "hypothesis add",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("file", "<hypothesis.json>", required: true),
                ])),
        },
        new CommandDescriptor("hypothesis test", typeof(RecordHypothesisTestRequest), typeof(HypothesisResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = new CliCommandMetadata("Commands", "hypothesis", new[]
            {
                "hypothesis test <H-n> --project <fwdata> --file <control.json|scorer.json> [--command <text>] [--json]",
                "hypothesis test <H-n> --project <fwdata> --non-words letter-swap[:N] [--file <trial.json>] [--command <text>] [--json]",
            })
            {
                Syntax = new CliCommandSyntax("hypothesis test",
                [
                    CliCommandSyntax.Pos("<H-n>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("file", "<control.json|scorer.json>"),
                    CliCommandSyntax.Opt("non-words", "letter-swap[:N]"),
                    CliCommandSyntax.Opt("command", "<text>"),
                ]),
            },
        },
        new CommandDescriptor("hypothesis decide", typeof(DecideHypothesisRequest), typeof(HypothesisResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "hypothesis", new CliCommandSyntax(
                "hypothesis decide",
                [
                    CliCommandSyntax.Pos("<H-n>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("status", "passed|failed|superseded", required: true),
                    CliCommandSyntax.Opt("decision", "<text>", required: true),
                    CliCommandSyntax.Opt("superseded-by", "<H-n>"),
                    CliCommandSyntax.Opt("supersedes", "<H-n,...>"),
                ])),
        },
        new CommandDescriptor("hypothesis link", typeof(LinkHypothesisRequest), typeof(HypothesisResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = new CliCommandMetadata("Commands", "hypothesis", new[]
            {
                "hypothesis link <H-n> --project <fwdata> [--proposal <id,...>] [--guide <section-id> --guide-section <text> | --guide-none <reason>] [--json]",
            })
            {
                Syntax = new CliCommandSyntax("hypothesis link",
                [
                    CliCommandSyntax.Pos("<H-n>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("proposal", "<id,...>"),
                    CliCommandSyntax.Opt("guide", "<section-id>"),
                    CliCommandSyntax.Opt("guide-section", "<text>"),
                    CliCommandSyntax.Opt("guide-none", "<reason>"),
                ]),
            },
        },
        new CommandDescriptor("hypothesis grade", typeof(GradeHypothesisRequest), typeof(HypothesisResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "hypothesis", new CliCommandSyntax(
                "hypothesis grade",
                [
                    CliCommandSyntax.Pos("<H-n>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("sealed-verdict", "match|mismatch"),
                    CliCommandSyntax.Opt("verdict-source", "<text>"),
                    CliCommandSyntax.Opt("word-questions", "<n>"),
                    CliCommandSyntax.Opt("objects-before", "<n>"),
                    CliCommandSyntax.Opt("types-before", "<n>"),
                    CliCommandSyntax.Opt("objects-after", "<n>"),
                    CliCommandSyntax.Opt("types-after", "<n>"),
                    CliCommandSyntax.Opt("agent-hours", "<x>"),
                    CliCommandSyntax.Opt("alternative-hours", "<x>"),
                ])),
        },
        new CommandDescriptor("hypothesis answer", typeof(AnswerHypothesisQuestionRequest), typeof(HypothesisResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "hypothesis", new CliCommandSyntax(
                "hypothesis answer",
                [
                    CliCommandSyntax.Pos("<H-n>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("question", "<n>", required: true),
                    CliCommandSyntax.Opt("answer", "<text>", required: true),
                ])),
        },
        new CommandDescriptor("hypothesis neighbours", typeof(HypothesisNeighboursRequest),
            typeof(HypothesisNeighboursResponse), CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "hypothesis", new CliCommandSyntax(
                "hypothesis neighbours",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("change", "<x>:<y>", required: true),
                    CliCommandSyntax.Opt("environment", "<text>"),
                    CliCommandSyntax.Opt("host-class", "<text>"),
                    CliCommandSyntax.Opt("slot", "<text>"),
                    CliCommandSyntax.Opt("limit", "<n>"),
                    CliCommandSyntax.Opt("cursor", "<cursor>"),
                    CliCommandSyntax.Nested(false,
                        new CliOptionSpec("out", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("force", CliOptionKind.Flag, AcceptsExplicitBool: true)),
                ])),
        },
        new CommandDescriptor("hypothesis report", typeof(HypothesisReportRequest), typeof(HypothesisReportResponse),
            CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "hypothesis", new CliCommandSyntax(
                "hypothesis report",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("kind", "decisions|questions", required: true),
                    CliCommandSyntax.Nested(false,
                        new CliOptionSpec("out", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("force", CliOptionKind.Flag, AcceptsExplicitBool: true)),
                ])),
        },
        new CommandDescriptor("list hypotheses", typeof(ListHypothesesRequest), typeof(HypothesisListResponse),
            CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "list", new CliCommandSyntax(
                "list hypotheses",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.OneOf(required: false,
                        new CliOptionSpec("id", CliOptionKind.Value, Placeholder: "<H-n>"),
                        new CliOptionSpec("status", CliOptionKind.Value, Placeholder: "proposed|passed|failed|superseded")),
                    CliCommandSyntax.Opt("cursor", "<c>"),
                    CliCommandSyntax.Opt("limit", "<n>"),
                ])),
        },
        // BacklogCommands: planned changes and questions in the project's store, never the FieldWorks project.
        new CommandDescriptor("backlog add", typeof(AddBacklogItemRequest), typeof(BacklogItemResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "backlog", new CliCommandSyntax(
                "backlog add",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("title", "<text>", required: true),
                    CliCommandSyntax.Opt("intent", "<text>"),
                    CliCommandSyntax.Nested(false,
                        new CliOptionSpec("parent", CliOptionKind.Value, Placeholder: "<BI-n>"),
                        new CliOptionSpec("at", CliOptionKind.Value, Placeholder: "<n>")),
                    CliCommandSyntax.Opt("scope", "<text>"),
                    CliCommandSyntax.Opt("word-set", "<id>"),
                    CliCommandSyntax.Opt("words", "<w,...>"),
                    CliCommandSyntax.Opt("effect", "gain|change|lose"),
                    CliCommandSyntax.Opt("rung", "<n>"),
                    CliCommandSyntax.Opt("rung-tried", "<n>[,<n>...]"),
                    CliCommandSyntax.Opt("guide", "<section-id>"),
                    CliCommandSyntax.Opt("label", "<l,...>"),
                    CliCommandSyntax.Opt("blocked-by", "<BI-n|ref,...>"),
                    CliCommandSyntax.Opt("cite", "<text>"),
                    CliCommandSyntax.Flag("question"),
                ])),
        },
        new CommandDescriptor("backlog list", typeof(ListBacklogRequest), typeof(BacklogListResponse),
            CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "backlog", new CliCommandSyntax(
                "backlog list",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.OneOf(required: false,
                        new CliOptionSpec("open", CliOptionKind.Flag),
                        new CliOptionSpec("closed", CliOptionKind.Flag)),
                    CliCommandSyntax.Opt("outcome", "done|answered|dropped"),
                    CliCommandSyntax.Flag("question"),
                    CliCommandSyntax.OptValue("needs-decision", "<role>"),
                    CliCommandSyntax.Opt("stage", "draft|proposed"),
                    CliCommandSyntax.Opt("label", "<l>"),
                    CliCommandSyntax.Opt("group-by", "<prefix>"),
                    CliCommandSyntax.Opt("parent", "<BI-n>"),
                    CliCommandSyntax.Flag("blocked"),
                    CliCommandSyntax.Opt("blocked-by", "<BI-n|ref>"),
                    CliCommandSyntax.Opt("found-during", "<BI-n|proposal>"),
                    CliCommandSyntax.Opt("cursor", "<c>"),
                    CliCommandSyntax.Opt("limit", "<n>"),
                ])),
        },
        new CommandDescriptor("backlog show", typeof(ShowBacklogItemRequest), typeof(BacklogItemResponse),
            CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "backlog", new CliCommandSyntax(
                "backlog show",
                [
                    CliCommandSyntax.Pos("<BI-n>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                ])),
        },
        new CommandDescriptor("backlog edit", typeof(EditBacklogItemRequest), typeof(BacklogItemResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "backlog", new CliCommandSyntax(
                "backlog edit",
                [
                    CliCommandSyntax.Pos("<BI-n>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("title", "<text>"),
                    CliCommandSyntax.Opt("intent", "<text>"),
                    CliCommandSyntax.Opt("scope", "<text>"),
                    CliCommandSyntax.OneOf(required: false,
                        new CliOptionSpec("parent", CliOptionKind.Value, Placeholder: "<BI-n>"),
                        new CliOptionSpec("no-parent", CliOptionKind.Flag)),
                    CliCommandSyntax.Opt("at", "<n>"),
                    CliCommandSyntax.Opt("rung", "<n>"),
                    CliCommandSyntax.Opt("rung-tried", "<n>[,<n>...]"),
                    CliCommandSyntax.Opt("guide", "<section-id>"),
                ])),
        },
        new CommandDescriptor("backlog close", typeof(CloseBacklogItemRequest), typeof(BacklogItemResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = new CliCommandMetadata("Commands", "backlog", new[]
            {
                "backlog close <BI-n> --project <fwdata> (--done | --answer <text> [--guide <section-id>] | --drop <reason> [--superseded-by <BI-n> | --merged-into <BI-n>] [--cascade]) [--json]",
            })
            {
                Syntax = new CliCommandSyntax("backlog close",
                [
                    CliCommandSyntax.Pos("<BI-n>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Flag("done", acceptsExplicitBool: true),
                    CliCommandSyntax.Opt("answer", "<text>"),
                    CliCommandSyntax.Opt("guide", "<section-id>"),
                    CliCommandSyntax.Opt("drop", "<reason>"),
                    CliCommandSyntax.Opt("superseded-by", "<BI-n>"),
                    CliCommandSyntax.Opt("merged-into", "<BI-n>"),
                    CliCommandSyntax.Flag("cascade", acceptsExplicitBool: true),
                ]),
            },
        },
        new CommandDescriptor("backlog label add", typeof(AddBacklogLabelRequest), typeof(BacklogItemResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "backlog", new CliCommandSyntax(
                "backlog label add",
                [
                    CliCommandSyntax.Pos("<BI-n>", required: true),
                    CliCommandSyntax.Pos("<label>[,<label>...]", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                ])),
        },
        new CommandDescriptor("backlog label remove", typeof(RemoveBacklogLabelRequest), typeof(BacklogItemResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "backlog", new CliCommandSyntax(
                "backlog label remove",
                [
                    CliCommandSyntax.Pos("<BI-n>", required: true),
                    CliCommandSyntax.Pos("<label>[,<label>...]", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                ])),
        },
        new CommandDescriptor("backlog label define", typeof(DefineBacklogLabelRequest), typeof(BacklogLabelsResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "backlog", new CliCommandSyntax(
                "backlog label define",
                [
                    CliCommandSyntax.Pos("<label>", required: true),
                    CliCommandSyntax.Opt("description", "<text>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                ])),
        },
        new CommandDescriptor("backlog label list", typeof(ListBacklogLabelsRequest), typeof(BacklogLabelsResponse),
            CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "backlog", new CliCommandSyntax(
                "backlog label list",
                [CliCommandSyntax.Opt("project", "<fwdata>", required: true)])),
        },
        new CommandDescriptor("backlog link", typeof(LinkBacklogItemRequest), typeof(BacklogItemResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = new CliCommandMetadata("Commands", "backlog", new[]
            {
                "backlog link <BI-n> --project <fwdata> (--blocked-by <BI-n|ref> | --found-during <BI-n|proposal|ref> | --follow-up-of <BI-n> | --resolved-by <proposal> | --guide <section-id> | --needs-decision <role> --ask <question>) [--json]",
            })
            {
                Syntax = new CliCommandSyntax("backlog link",
                [
                    CliCommandSyntax.Pos("<BI-n>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("blocked-by", "<BI-n|ref>"),
                    CliCommandSyntax.Opt("found-during", "<BI-n|proposal|ref>"),
                    CliCommandSyntax.Opt("follow-up-of", "<BI-n>"),
                    CliCommandSyntax.Opt("resolved-by", "<proposal>"),
                    CliCommandSyntax.Opt("guide", "<section-id>"),
                    CliCommandSyntax.Opt("needs-decision", "<role>"),
                    CliCommandSyntax.Opt("ask", "<question>"),
                ]),
            },
        },
        new CommandDescriptor("backlog unlink", typeof(UnlinkBacklogItemRequest), typeof(BacklogItemResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = new CliCommandMetadata("Commands", "backlog", new[]
            {
                "backlog unlink <BI-n> --project <fwdata> (--blocked-by <ref> | --found-during <ref> | --follow-up-of <BI-n> | --resolved-by <proposal> | --guide <section-id> | --needs-decision [<role>] [--answer <text>]) [--json]",
            })
            {
                Syntax = new CliCommandSyntax("backlog unlink",
                [
                    CliCommandSyntax.Pos("<BI-n>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("blocked-by", "<ref>"),
                    CliCommandSyntax.Opt("found-during", "<ref>"),
                    CliCommandSyntax.Opt("follow-up-of", "<BI-n>"),
                    CliCommandSyntax.Opt("resolved-by", "<proposal>"),
                    CliCommandSyntax.Opt("guide", "<section-id>"),
                    CliCommandSyntax.OptValue("needs-decision", "<role>"),
                    CliCommandSyntax.Opt("answer", "<text>"),
                ]),
            },
        },
        new CommandDescriptor("backlog export", typeof(ExportBacklogRequest), typeof(BacklogExportResponse),
            CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "backlog", new CliCommandSyntax(
                "backlog export",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Nested(false,
                        new CliOptionSpec("out", CliOptionKind.Value, Placeholder: "<items.jsonl>"),
                        new CliOptionSpec("force", CliOptionKind.Flag, AcceptsExplicitBool: true)),
                ])),
        },
        new CommandDescriptor("backlog import", typeof(ImportBacklogRequest), typeof(BacklogImportResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "backlog", new CliCommandSyntax(
                "backlog import",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("file", "<items.jsonl>", required: true),
                ])),
        },
        // WordTypeDispositionCommands: the three writes are agent-callable.
        new CommandDescriptor("wordform dispose", typeof(DisposeWordFormsRequest), typeof(DisposeFormsResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "wordform", new CliCommandSyntax(
                "wordform dispose",
                [
                    CliCommandSyntax.Pos("<form>...", required: true, variadic: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("as", "name|loan|other-language|abbreviation|numeral|non-word|misspelling", required: true),
                    CliCommandSyntax.Opt("evidence", "<text>", required: true),
                    CliCommandSyntax.Opt("intended", "<form>"),
                    CliCommandSyntax.Flag("replace"),
                    CliCommandSyntax.Opt("by", "<name>"),
                ])),
        },
        new CommandDescriptor("wordform dispose --from-file", typeof(DisposeFromFileRequest), typeof(DisposeFromFileResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "wordform", new CliCommandSyntax(
                "wordform dispose",
                [
                    CliCommandSyntax.Opt("from-file", "<path>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("format", "tsv|jsonl|ledger|json"),
                    CliCommandSyntax.Flag("replace"),
                    CliCommandSyntax.Flag("dry-run"),
                    CliCommandSyntax.Opt("by", "<name>"),
                ])),
        },
        new CommandDescriptor("wordform undispose", typeof(UndisposeWordFormsRequest), typeof(UndisposeFormsResponse),
            CommandSurface.Released, AgentClass.Draft)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "wordform", new CliCommandSyntax(
                "wordform undispose",
                [
                    CliCommandSyntax.Pos("<form>...", required: true, variadic: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("reason", "<text>"),
                    CliCommandSyntax.Opt("by", "<name>"),
                ])),
        },
        new CommandDescriptor("disposition show", typeof(ShowDispositionRequest), typeof(ShowDispositionResponse),
            CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "disposition", new CliCommandSyntax(
                "disposition show", [CliCommandSyntax.Pos("<form>", required: true), CliCommandSyntax.Opt("project", "<fwdata>", required: true)])),
        },
        new CommandDescriptor("disposition list", typeof(ListDispositionsRequest), typeof(ListDispositionsResponse),
            CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "disposition", new CliCommandSyntax(
                "disposition list",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("as", "<category>"),
                    CliCommandSyntax.Opt("limit", "<1-200>"),
                    CliCommandSyntax.Opt("cursor", "<c>"),
                    CliCommandSyntax.Opt("format", "table|json"),
                ])),
        },
        new CommandDescriptor("coverage", typeof(CoverageRequest), typeof(CoverageResponse),
            CommandSurface.Released, AgentClass.Read)
        {
            Cli = CliCommandMetadata.FromSyntax("Reports", "coverage", new CliCommandSyntax(
                "coverage",
                [
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("ledger", "<tsv>", required: true),
                    CliCommandSyntax.Opt("sidecar", "<json>", required: true),
                    CliCommandSyntax.Opt("frequency", "<file>", required: true),
                    CliCommandSyntax.Opt("frequency-format", "tsv|tsv-header|json"),
                    CliCommandSyntax.Opt("audit-dir", "<dir>"),
                    CliCommandSyntax.Opt("protected", "<file>"),
                    CliCommandSyntax.Opt("limit", "<1-200>"),
                    CliCommandSyntax.Flag("tokens"),
                    CliCommandSyntax.Nested(required: false,
                        new CliOptionSpec("out", CliOptionKind.Value, Placeholder: "<file>"),
                        new CliOptionSpec("force", CliOptionKind.Flag)),
                ])),
        },
        new CommandDescriptor("apply --proposal", typeof(ApplyProposalRequest), typeof(ApplyPendingResult),
            CommandSurface.Released, AgentClass.HumanOnly)
        {
            Cli = CliCommandMetadata.FromSyntax("Commands", "apply", new CliCommandSyntax(
                "apply",
                [
                    CliCommandSyntax.Opt("proposal", "<id>", required: true),
                    CliCommandSyntax.Opt("project", "<fwdata>", required: true),
                    CliCommandSyntax.Opt("revision", "<r>"),
                    CliCommandSyntax.OneOf(required: false,
                        new CliOptionSpec("force", CliOptionKind.Flag, AcceptsExplicitBool: true),
                        new CliOptionSpec("no-trial", CliOptionKind.Flag)),
                    CliCommandSyntax.Opt("receipt", "<file>"),
                    CliCommandSyntax.Flag("autonomous", acceptsExplicitBool: true),
                    CliCommandSyntax.Opt("message", "<text>"),
                    CliCommandSyntax.Flag("note", acceptsExplicitBool: true),
                    CliCommandSyntax.Opt("lock-wait-timeout-ms", "<ms>"),
                    CliCommandSyntax.Flag("no-background"),
                    CliCommandSyntax.Flag("effects"),
                ])),
        },
    };
}
