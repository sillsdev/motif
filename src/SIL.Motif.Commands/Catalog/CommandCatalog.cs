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
/// pending Trials reach <see cref="PendingChangesWorkflow.Measure"/>, every Apply verb reaches the one Apply path
/// in <see cref="PendingChangesWorkflow"/>, and a saved trace reaches <see cref="Queries.WordTraceQuery.Load"/>.
/// Each has its own entry. Every other name is the literal CLI
/// verb (or its complete space-separated nested form, such as <c>"jobs show"</c>) that reaches its one named
/// handler, carrying its CLI presentation and routing metadata unless another command routes to it.
/// </remarks>
public static class CommandCatalog
{
    private static readonly string[] NoUsage = Array.Empty<string>();

    public static IReadOnlyList<CommandDescriptor> All { get; } = AddCitationOptions(
        HandWritten().Concat(ProposalCommands.ComposerDescriptors.Select(composer =>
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
    public static string ComposerUsage(string verb) => verb == "compose-set-entry-attribution"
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
        var guideSuffix = ProposalCommands.CitesGuideSections(cli.Verb) &&
                          !cli.UsageLines.Any(line => line.Contains("--guide", StringComparison.Ordinal))
            ? " [--guide <section-id>[,<section-id>...]]" : "";
        var citeSuffix = supportsCitation && !cli.UsageLines.Any(line => line.Contains("--cite-source", StringComparison.Ordinal))
            ? " [--cite-source <text> [--cite-locator <text>]]" : "";
        return guideSuffix + citeSuffix == "" ? descriptor : descriptor with
        {
            Cli = cli with
            {
                UsageLines = cli.UsageLines.Select(line => line + guideSuffix + citeSuffix).ToArray(),
            },
        };
    }).ToArray();

    private static CommandDescriptor[] HandWritten() => new[]
    {
        new CommandDescriptor("query forms", typeof(FormsQueryRequest), typeof(FormsQueryResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Project", "query", new[] { "query forms (--project <fwdata> | --at file:<fwdata> [--vs file:<fwdata>]) [--where <selector>] [--group <columns>] [--min-count <n>] [--distinct <column>] [--fold <set>] [--examples <n>] [--ids] [--raw-letters] [--segment-test engine|identity] [--limit <n>] [--at baseline|<proposalId>|trial:<jobId>|file:<fwdata>|retire:<ids> [--vs baseline|<proposalId>|trial:<jobId>|file:<fwdata>] [--sort [vs.]<column>[:desc]]] [--cursor <cursor>] [--out <file> [--force]] [--json] OR motif query --project <fwdata> --query-json <file|-> [--cursor <cursor>] [--out <file> [--force]] [--json] OR motif query --schema [--json]" }) },
        new CommandDescriptor("query subject", typeof(SubjectQueryRequest), typeof(System.Text.Json.Nodes.JsonObject), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Project", "query", new[]
        {
            "query <subject> (--project <fwdata> | --at file:<fwdata>) [--at baseline|<proposalId>|file:<fwdata>] [--where <expression>] " +
            "[--select <columns>[,+preset]] [--group <columns>] [--having <expression>] [--examples <n>] [--fold-case] [--sort <column>[:desc]] " +
            "[--limit <1-200>] [--cursor <c>] [--out <file> [--format tsv|jsonl|words] [--force]] [--json]",
            "query <subject> --project <fwdata> --batch <file|-> [--at baseline|<proposalId>|file:<fwdata>]",
            "<subject> is " + ReadSubjects.NameList() + "; --schema lists a subject's columns and presets.",
            "query affected --project <fwdata> --at <proposalId> [--scope auto|affected|all] [--budget-ms <ms>] [--where <expression>] [--select <columns>] [--limit <1-200>] [--cursor <c>] [--out <file> [--format tsv|jsonl|words] [--force]] [--json]",
            "query guide --project <fwdata> --at <proposalId> --affected [--vs baseline] [--where <expression>] [--select <columns>] [--limit <1-200>] [--cursor <c>] [--out <file> [--format tsv|jsonl|words] [--force]] [--json]",
            "query <subject> --project <fwdata> --in trial:<jobId> --at trial:<jobId> --vs baseline [--where <expression>] [--group <columns>] [--out <dir> --format manifests[:keep-case]]",
            "query words --in corpus:<paths>|file:<words>|texts|examples [--project <fwdata>] [--at baseline|<proposalId>|draft:<name>|trial:<jobId>|file:<fwdata>|retire:<ids>] [--vs baseline|<proposalId>|trial:<jobId>|file:<fwdata>|approved:<file.jsonl>|export:<file>] [--signature allomorphs|morphs] [--expect-loss <file>] [--expect-changed <file>] [--expect-gold-doubled <file>] [--where <expression>] [--group <columns>] [--twin <template>] [--sample <n>[:<seed>]] [--pair suffix|prefix [--x <regex>] [--with <x1,x2>] [--max-x <1-12>] [--segments <file>] [--split-hyphens] [--examples <n>]] [--fold-case] [--no-wait] [--out <file> --format tsv|jsonl|words|export [--force]] [--json]",
            "A batch file holds one JSON object per line, keyed by the flag names (\"where\", \"select\", \"group\", \"limit\"...); the state is opened once and each line answers as one JSON line.",
        }) },
        // ProposalCommands
        new CommandDescriptor("open", typeof(OpenRequest), typeof(ProjectSummaryProjection), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "open", new[] { "open <fwdata> [--json]" }, "path") },
        new CommandDescriptor("hand-analysis check", typeof(HandAnalysisCheckRequest), typeof(HandAnalysisCheckResponse),
            CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Project", "hand-analysis", new[] { "hand-analysis check --project <project> --input <file.json> [--json]" }) },
        new CommandDescriptor("progress", typeof(ProgressRequest), typeof(ProgressResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Project", "progress", new[] { "progress --project <fwdata> [--texts <guid,guid> | --source <id>] [--detail summary|passages] [--limit <n>] [--cursor <cursor>] [--since-revision <revision>] [--json]" }) },
        new CommandDescriptor("new", typeof(NewDraftRequest), typeof(DraftCreatedResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "new", new[] { "new --project <fwdata> --draft <name> [--label <text>] [--request <requestId>] [--json]" }) },
        new CommandDescriptor("import", typeof(RecordImportRequest), typeof(RecordImportResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "import", new[]
            {
                "import --project <fwdata> --file <path> [--draft <name> [--strict]] [--cursor <c>] [--limit <n>] [--json]",
                "import --project <fwdata> --dir <folder> [--draft <name> [--strict]] [--rows [--cursor <c>] [--limit <n>] [--refused-only]] " +
                "[--report <file.jsonl>] [--source <text>] [--revision <text>] [--licence <text>] [--json]",
            }) },
        new CommandDescriptor("import lexicon-document", typeof(LexiconDocumentImportRequest), typeof(LexiconDocumentImportResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "import lexicon-document", new[] { "import lexicon-document --project <fwdata> --file <path> [--draft <name>] [--cursor <c>] [--limit <n>] [--json]" }) },
        new CommandDescriptor("record export", typeof(RecordExportRequest), typeof(RecordExportResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "record export", new[] { "record export --project <fwdata> --out <path> (--record <guid> | --all) [--kind <kind>] [--force] [--json]" }) },
        new CommandDescriptor("pending-changes", typeof(PendingChangesRequest),
            typeof(PendingChangesSnapshot), CommandSurface.Developer, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "pending-changes", new[] { "pending-changes --project <fwdata> [--json]" }) },
        new CommandDescriptor("put-pending-change", typeof(PutPendingChangeRequest),
            typeof(PendingChangesSnapshot), CommandSurface.Developer, AgentClass.HumanOnly) { Cli = new CliCommandMetadata("Commands", "put-pending-change", new[] { "put-pending-change --project <fwdata> --expected-revision <revision> " +
                "--change-id <id> --kind <kind> --word <word> [--wordform-id <id>] " +
                "[--assessment <id> --reading-index <zero-based> --reading-json <json>] " +
                "[--stored-analysis-id <id>] [--display-reading <text>] [--occurrence-text-id <guid> " +
                "--occurrence-paragraph-id <guid> --occurrence-segment-id <guid> " +
                "--occurrence-index <zero-based>] [--expected-context <json>] [--json]" }) },
        new CommandDescriptor("remove-analysis", typeof(RemoveAnalysisRequest),
            typeof(PendingChangesSnapshot), CommandSurface.Developer, AgentClass.HumanOnly) { Cli = new CliCommandMetadata("Commands", "remove-analysis", new[] { "remove-analysis --project <fwdata> --expected-revision <revision> " +
                "(--analysis-id <id> --change-id <id> --wordform-id <id> --word <word> " +
                "| --analysis-ids <id,id,...> | --text-id <guid>) [--json]" }) },
        new CommandDescriptor("accept-new-set", typeof(AcceptNewSetRequest),
            typeof(PendingChangesSnapshot), CommandSurface.Developer, AgentClass.HumanOnly) { Cli = new CliCommandMetadata("Commands", "accept-new-set", new[] { "accept-new-set --project <fwdata> --expected-revision <revision> " +
                "--assessment <id> (--wordform-id <id> | --text-id <guid> | --selection) [--json]" }) },
        new CommandDescriptor("remove-pending-change", typeof(RemovePendingChangeRequest),
            typeof(PendingChangesSnapshot), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "remove-pending-change", new[] { "remove-pending-change --project <fwdata> --expected-revision <revision> " +
                "(--change-id <id> | --change-ids <id,id,...> | --all-agent-staged) [--json]" }) },
        new CommandDescriptor("recheck-pending-changes", typeof(RecheckPendingChangesRequest),
            typeof(PendingChangesSnapshot), CommandSurface.Developer, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "recheck-pending-changes", new[] { "recheck-pending-changes --project <fwdata> --expected-revision <revision> [--json]" }) },
        new CommandDescriptor("reconfirm-pending-change", typeof(ReconfirmPendingChangeRequest),
            typeof(PendingChangesSnapshot), CommandSurface.Developer, AgentClass.HumanOnly) { Cli = new CliCommandMetadata("Commands", "reconfirm-pending-change", new[] { "reconfirm-pending-change --project <fwdata> --expected-revision <revision> " +
                "--change-id <id> [--json]" }) },
        new CommandDescriptor("apply --all-pending", typeof(ApplyPendingRequest),
            typeof(ApplyPendingResult), CommandSurface.Released, AgentClass.HumanOnly) { Cli = new CliCommandMetadata("Commands", "apply", new[] { "apply --all-pending --project <fwdata> [--revision <r>] [--autonomous] [--message <text>] [--note] [--lock-wait-timeout-ms <ms>] [--no-background] [--effects] [--json]" }) },
        new CommandDescriptor("find-composer", typeof(FindComposerRequest), typeof(FindComposerResponse),
            CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "find-composer", new[] { "find-composer (--goal <text> | --subject <id>) [--detail concise|detailed] [--json]" }) },
        new CommandDescriptor("review-numbers", typeof(ReviewNumbersCommand.Request),
            typeof(ReviewNumbersResponse), CommandSurface.Developer, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "review-numbers", new[] { "review-numbers --project <fwdata> [--from <assessmentId>] " +
                "--to <assessmentId> --touched-words <count> [--json]" }) },
        new CommandDescriptor("add-set-gloss", typeof(AddSetGlossRequest), typeof(SetGlossAddedResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "add-set-gloss", new[]
            {
                "add-set-gloss --project <fwdata> --draft <name> --target <canonicalId> --ws <wsTag> " +
                "--text <text> [--depends-on <opId>[,<opId>...]] [--cite-source <text> [--cite-locator <text>]] [--json]",
            }) },
        new CommandDescriptor(
            "add-delete-lexeme-form", typeof(AddDeleteLexemeFormRequest), typeof(DeleteLexemeFormAddedResponse), CommandSurface.Autonomous, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "add-delete-lexeme-form", new[] { "add-delete-lexeme-form --project <fwdata> --draft <name> --target <canonicalId> [--json]" }) },
        new CommandDescriptor(
            "compose-author-lexeme-form", typeof(ComposeAuthorLexemeFormRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-author-lexeme-form", new[]
            {
                "compose-author-lexeme-form --draft <name> --project <fwdata> --intent " +
                "'{\"entry\":...,\"morphType\":...,\"ws\":...,\"text\":...}' [--json]",
            }) },
        new CommandDescriptor(
            "compose-author-feature-structure", typeof(ComposeAuthorFeatureStructureRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-author-feature-structure", new[]
            {
                "compose-author-feature-structure --draft <name> --project <fwdata> --intent '{\"msa\":...}' [--json]",
            }) },
        new CommandDescriptor("compose-author-phoneme", typeof(ComposeAuthorPhonemeRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-author-phoneme", new[] { "compose-author-phoneme --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }) },
        new CommandDescriptor("compose-author-natural-class", typeof(ComposeAuthorNaturalClassRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-author-natural-class", new[] { "compose-author-natural-class --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }) },
        new CommandDescriptor("compose-edit-natural-class", typeof(ComposeEditNaturalClassRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-edit-natural-class", new[] { "compose-edit-natural-class --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }) },
        new CommandDescriptor("compose-relink-natural-class", typeof(ComposeRelinkNaturalClassRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-relink-natural-class", new[] { "compose-relink-natural-class --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }) },
        new CommandDescriptor("compose-author-environment", typeof(ComposeAuthorEnvironmentRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-author-environment", new[] { "compose-author-environment --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }) },
        new CommandDescriptor("compose-author-phonological-rule", typeof(ComposeAuthorPhonologicalRuleRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-author-phonological-rule", new[] { "compose-author-phonological-rule --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }) },
        new CommandDescriptor("compose-author-metathesis-rule", typeof(ComposeAuthorMetathesisRuleRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-author-metathesis-rule", new[] { "compose-author-metathesis-rule --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }) },
        new CommandDescriptor("compose-author-part-of-speech", typeof(ComposeAuthorPartOfSpeechRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-author-part-of-speech", new[] { "compose-author-part-of-speech --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }) },
        new CommandDescriptor("compose-author-inflection-feature", typeof(ComposeAuthorInflectionFeatureRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-author-inflection-feature", new[] { "compose-author-inflection-feature --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }) },
        new CommandDescriptor("compose-author-inflection-class", typeof(ComposeAuthorInflectionClassRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-author-inflection-class", new[] { "compose-author-inflection-class --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }) },
        new CommandDescriptor("compose-author-stem-name", typeof(ComposeAuthorStemNameRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-author-stem-name", new[] { "compose-author-stem-name --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }) },
        new CommandDescriptor("compose-author-lexical-entry", typeof(ComposeAuthorLexicalEntryRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-author-lexical-entry", new[] { "compose-author-lexical-entry --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }) },
        new CommandDescriptor("compose-author-alternate-form", typeof(ComposeAuthorAlternateFormRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-author-alternate-form", new[] { "compose-author-alternate-form --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }) },
        new CommandDescriptor("compose-author-affix-slot", typeof(ComposeAuthorAffixSlotRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-author-affix-slot", new[] { "compose-author-affix-slot --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }) },
        new CommandDescriptor("compose-author-affix-template", typeof(ComposeAuthorAffixTemplateRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-author-affix-template", new[] { "compose-author-affix-template --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }) },
        new CommandDescriptor("compose-edit-adhoc-prohibition", typeof(ComposeEditAdhocProhibitionRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-edit-adhoc-prohibition", new[] { "compose-edit-adhoc-prohibition --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }) },
        new CommandDescriptor("compose-edit-affix-slot", typeof(ComposeEditAffixSlotRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-edit-affix-slot", new[] { "compose-edit-affix-slot --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }) },
        new CommandDescriptor("compose-edit-affix-template", typeof(ComposeEditAffixTemplateRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-edit-affix-template", new[] { "compose-edit-affix-template --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }) },
        new CommandDescriptor("compose-edit-inflectional-affix", typeof(ComposeEditInflectionalAffixRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-edit-inflectional-affix", new[] { "compose-edit-inflectional-affix --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }) },
        new CommandDescriptor("compose-edit-allomorph-condition", typeof(ComposeEditAllomorphConditionRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-edit-allomorph-condition", new[] { "compose-edit-allomorph-condition --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }) },
        new CommandDescriptor("order-allomorphs", typeof(ComposeOrderAllomorphsRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "order-allomorphs", new[] { "order-allomorphs --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }) },
        new CommandDescriptor("compose-author-text", typeof(ComposeAuthorTextRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-author-text", new[] { "compose-author-text --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }) },
        new CommandDescriptor("compose-edit-analysis-decision", typeof(ComposeEditAnalysisDecisionRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-edit-analysis-decision", new[] { "compose-edit-analysis-decision --draft <name> --project <fwdata> (--intent '<closed intent JSON>' | --changes-tsv <file>) [--json]" }) },
        new CommandDescriptor("compose-batch", typeof(ComposeBatchRequest),
            typeof(ComposedBatchResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose-batch", new[] { "compose-batch --draft <name> --project <fwdata> --intents <file.json> [--validate] [--json]" }) },
        new CommandDescriptor("compose", typeof(ComposeRequest),
            typeof(ComposedBatchResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "compose", new[] { "compose --draft <name> --project <fwdata> --steps '<json array>' [--remove <id>[,<id>...]] [--json]" }) },
        new CommandDescriptor("promote-gloss", typeof(PromoteGlossRequest), typeof(PromoteGlossAddedResponse), CommandSurface.Autonomous, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "promote-gloss", new[]
            {
                "promote-gloss --project <fwdata> --draft <name> --target <canonicalId> --ws <wsTag> " +
                "--text <text> --corpus <corpusId> [--document <docId>] [--json]",
            }) },
        new CommandDescriptor("label", typeof(LabelRequest), typeof(DraftFieldChangedResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "label", new[] { "label --project <fwdata> --draft <name> <text> [--json]" }) },
        new CommandDescriptor("finalize", typeof(FinalizeRequest), typeof(ProposalFinalizedResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "finalize", new[] { "finalize --project <fwdata> --draft <name> [--json]" }) },
        new CommandDescriptor("discard-draft", typeof(DiscardDraftRequest), typeof(DraftDiscardedResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "discard-draft", new[] { "discard-draft --project <fwdata> --draft <name> [--revision <r>] [--json]" }) },
        new CommandDescriptor("discard-empty-drafts", typeof(DiscardEmptyDraftsRequest), typeof(EmptyDraftsDiscardedResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "discard-empty-drafts", new[] { "discard-empty-drafts --project <fwdata> [--prefix <text>] [--json]" }) },
        new CommandDescriptor("duplicate", typeof(DuplicateRequest), typeof(DuplicatedResponse), CommandSurface.Autonomous, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "duplicate", new[] { "duplicate --project <fwdata> --draft <newName> <proposalId> [--json]" }) },
        new CommandDescriptor(
            "remove-operations", typeof(RemoveOperationsRequest), typeof(OperationsRemovedResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "remove-operations", new[]
            {
                "remove-operations --project <fwdata> --draft <name> <operationId> [<operationId>...] " +
                "[--force] [--json]",
            }) },
        new CommandDescriptor("split", typeof(SplitRequest), typeof(ProposalSplitResponse), CommandSurface.Autonomous, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "split", new[]
            {
                "split --project <fwdata> <proposalId> <draftName>=<opId>[,<opId>...] " +
                "[<draftName>=<opId>[,<opId>...] ...] [--force] [--json]",
            }) },
        new CommandDescriptor("defer", typeof(DeferRequest), typeof(ProposalStatusChangedResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "defer", new[] { "defer --project <fwdata> <proposalId> [--json]" }) },
        new CommandDescriptor("undefer", typeof(UndeferRequest), typeof(ProposalStatusChangedResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "undefer", new[] { "undefer --project <fwdata> <proposalId> [--json]" }) },
        new CommandDescriptor("supersede", typeof(SupersedeRequest), typeof(ProposalStatusChangedResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "supersede", new[] { "supersede --project <fwdata> <proposalId> <supersededByProposalId> [--json]" }) },
        new CommandDescriptor("show", typeof(ShowProposalRequest), typeof(ProposalDetailProjection), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "show", new[] { "show --project <fwdata> <proposalId|draftName> [--current | --records [--sort path|kind|batch-edges] [--refused]] [--limit <1-200>] [--cursor <c>] [--json]", "show --project <fwdata> <proposalId|draftName> [--current] --out <file> [--force] [--json]", "show --project <fwdata> <proposalId|draftName> --select intents [--out <file> [--force]] [--json]" }) },
        new CommandDescriptor("check", typeof(CheckRequest), typeof(CheckResponse), CommandSurface.Released, AgentClass.Evaluate) { NeverRecapturesBaseline = true, ExposeAsAgentTool = false, Cli = new CliCommandMetadata("Commands", "check", new[] { "check <draft|proposalId> --project <fwdata> (--words <word,word> | --words-file <path>) [--never <word,word> | --never-file <path>] [--json]" }) },
        new CommandDescriptor("preflight", typeof(PreflightRequest), typeof(PreflightResponse), CommandSurface.Autonomous, AgentClass.Evaluate) { Cli = new CliCommandMetadata("Commands", "preflight", new[] { "preflight --project <fwdata> <proposalId> [--json]" }) },
        new CommandDescriptor("log", typeof(LogRequest), typeof(AppliedLogProjection), CommandSurface.Developer, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "log", new[] { "log --project <fwdata> [--limit <n>] [--cursor <cursor>] [--out <file> [--force]] [--json]" }) },
        new CommandDescriptor("citations", typeof(CitationsRequest), typeof(CitationTraceResponse), CommandSurface.Developer, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "citations", new[] { "citations --project <fwdata> [--uncited] [--limit <n>] [--cursor <cursor>] [--out <file> [--force]] [--json]" }) },
        new CommandDescriptor("evidence show", typeof(EvidenceShowRequest), typeof(DecisionEvidenceShowResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "evidence show", new[] { "evidence show <subject> --project <fwdata> [--limit <n>] [--cursor <c>] [--json]" }) },
        new CommandDescriptor("evidence list", typeof(EvidenceListRequest), typeof(DecisionEvidenceListResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "evidence list", new[] { "evidence list --project <fwdata> [--tier <tier>] [--cursor <c>] [--limit <n>] [--json]" }) },
        new CommandDescriptor("evidence export", typeof(EvidenceExportRequest), typeof(DecisionEvidenceExportResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "evidence export", new[] { "evidence export --project <fwdata> [--out <path.json>] [--tier <tier>] [--limit <1-500>] [--json]" }) },

        // CorpusCommands
        new CommandDescriptor("add-document", typeof(AddDocumentRequest), typeof(CorpusDocumentAddedResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Corpus", "add-document", new[]
            {
                "add-document --project <fwdata> --corpus <id> --doc <id> --source <file-or-url> " +
                "[--title <text>] [--licence <text>] [--may-derive true|false] [--may-redistribute true|false] [--may-use-commercially true|false] [--requires-attribution true|false] [--licence-basis <text>] [--json]",
            }) },
        new CommandDescriptor("corpus-paste", typeof(PasteCorpusDocumentRequest), typeof(CorpusDocumentAddedResponse), CommandSurface.Developer, AgentClass.Draft) { Cli = new CliCommandMetadata("Corpus", "corpus-paste", new[] { "corpus-paste --project <fwdata> --corpus <id> --doc <id> --title <title> --text <text> [--licence <text>] [--may-derive true|false] [--may-redistribute true|false] [--may-use-commercially true|false] [--requires-attribution true|false] [--licence-basis <text>] [--json]" }) },
        new CommandDescriptor("corpus-reindex", typeof(RebuildCorpusIndexRequest), typeof(RebuildCorpusIndexResponse), CommandSurface.Developer, AgentClass.Draft) { Cli = new CliCommandMetadata("Corpus", "corpus-reindex", new[] { "corpus-reindex --project <fwdata> [--json]" }) },
        new CommandDescriptor("corpus-open", typeof(OpenCorpusDocumentRequest), typeof(CorpusViewerDocument), CommandSurface.Developer, AgentClass.Draft) { Cli = new CliCommandMetadata("Corpus", "corpus-open", new[] { "corpus-open --project <fwdata> --corpus <id> --doc <id> [--json]" }) },
        new CommandDescriptor("corpus-range", typeof(CorpusRangeRequest), typeof(CorpusRangeResponse), CommandSurface.Developer, AgentClass.Read) { Cli = new CliCommandMetadata("Corpus", "corpus-range", new[] { "corpus-range --project <fwdata> --corpus <id> --doc <id> --sha256 <hash> --offset <bytes> --length <bytes> [--json]" }) },

        // ConfigCommands
        new CommandDescriptor("config show", typeof(ShowConfigRequest), typeof(ProjectConfigurationProjection), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Configuration", "config", new[] { "Usage: motif config show --project <fwdata> [--json]" }) },

        // IdConvertCommand
        new CommandDescriptor("id convert", typeof(IdConvertRequest), typeof(IdConvertResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "id", new[] { "id convert <id>... [--json]" }) },

        // ReportCommands — one verb, two handlers (see remarks)
        new CommandDescriptor("report", typeof(ProduceReportRequest), typeof(ReportResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Reports", "report", new[]
            {
                "Usage: motif report --project <fwdata> --assessment <assessmentId> --kind <kind> " +
                "[--word <w>] [--text <t>] [--out <file> [--force]] [--json] OR motif report --list-kinds [--json]",
            }) },
        new CommandDescriptor("report --list-kinds", typeof(ListReportKindsRequest), typeof(ReportKindListResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Reports", "report", NoUsage) },
        new CommandDescriptor("parsimony", typeof(EnqueueParsimonyReportRequest), typeof(JobEnqueuedResponse), CommandSurface.Released, AgentClass.Evaluate) { Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony --project <fwdata> [--measure <measure-id>|all] [--group grammar|text|all] " +
                "[--evidence-scope default-selection|project-approved] [--assessment <Coverage-id> ...] [--json]" }) },
        new CommandDescriptor("parsimony --wait", typeof(WaitForParsimonyReportRequest), typeof(ParsimonyReportResponse), CommandSurface.Released, AgentClass.Evaluate) { NeverRecapturesBaseline = true, Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony --project <fwdata> [--measure <measure-id>] --wait " +
                "[--evidence-scope default-selection|project-approved] [--assessment <Coverage-id> ...] " +
                "[--wait-timeout-ms <ms>] [--json]" }) },
        new CommandDescriptor("parsimony --measure all --wait", typeof(WaitForParsimonyReportSetRequest), typeof(ParsimonyReportSetResponse), CommandSurface.Released, AgentClass.Evaluate) { NeverRecapturesBaseline = true, Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony --project <fwdata> --measure all --wait " +
                "[--evidence-scope default-selection|project-approved] [--assessment <Coverage-id> ...] " +
                "[--wait-timeout-ms <ms>] [--trend <tsv>] [--json]" }) },
        new CommandDescriptor("parsimony --rule-attempts", typeof(CheckRuleAttemptsRequest), typeof(SIL.Motif.Contract.Review.RuleAttemptSummary), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony --project <fwdata> --rule-attempts --plan <intents.json> [--json]" }) },
        new CommandDescriptor("parsimony --group", typeof(EnqueueParsimonyGroupRequest), typeof(ParsimonyReportSetResponse), CommandSurface.Released, AgentClass.Evaluate) { Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony --project <fwdata> --group grammar|text|all [--measure <measure-id>] " +
                "[--assessment <Coverage-id> ...] [--wait-timeout-ms <ms>] [--json]" }) },
        new CommandDescriptor("parsimony --dry-run", typeof(EnqueueParsimonyCandidateRequest), typeof(JobEnqueuedResponse), CommandSurface.Released, AgentClass.Evaluate) { NeverRecapturesBaseline = true, Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony --project <fwdata> --dry-run <job-id> [--measure <measure-id>] " +
                "[--evidence-scope project-approved|default-selection] [--assessment <Coverage-id> ...] [--json]" }) },
        new CommandDescriptor("parsimony --dry-run --wait", typeof(WaitForParsimonyCandidateRequest), typeof(ParsimonyCandidateEvidenceResponse), CommandSurface.Released, AgentClass.Evaluate) { NeverRecapturesBaseline = true, Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony --project <fwdata> --dry-run <job-id> --wait [--measure <measure-id>] " +
                "[--evidence-scope project-approved|default-selection] [--assessment <Coverage-id> ...] " +
                "[--wait-timeout-ms <ms>] [--json]" }) },
        new CommandDescriptor("parsimony status", typeof(ReadProposalParsimonyStatusRequest), typeof(ProposalParsimonyStatus), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony status --project <fwdata> --proposal <id> [--json]" }) },
        new CommandDescriptor("parsimony show", typeof(ShowParsimonyReportRequest), typeof(ParsimonyReportResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony show --project <fwdata> <reportId> [--out <file> [--force]] [--json]" }) },
        new CommandDescriptor("parsimony latest", typeof(ReadLatestParsimonyReportRequest), typeof(ParsimonyLatestReportResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony latest --project <fwdata> [--json]" }) },
        new CommandDescriptor("parsimony retirement-review", typeof(ReadRetirementReviewRequest),
            typeof(RetirementReviewQueryResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony retirement-review <draft-id> --project <fwdata> [--json]" }) },
        new CommandDescriptor("parsimony measures", typeof(ListParsimonyMeasuresRequest), typeof(ParsimonyMeasureCatalogResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony measures --project <fwdata> [--limit <n>] [--cursor <cursor>] [--out <file> [--force]] [--json]" }) },
        new CommandDescriptor("parsimony expectations", typeof(ReadParsimonyExpectationsRequest), typeof(ParsimonyExpectationProjection), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony expectations --project <fwdata> [--limit <n>] [--cursor <cursor>] [--out <file> [--force]] [--json]" }) },
        new CommandDescriptor("parsimony view", typeof(ReadParsimonyViewRequest), typeof(ParsimonyNamedViewResponse), CommandSurface.Released, AgentClass.Evaluate) { NeverRecapturesBaseline = true, Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony view <view-code> --project <fwdata> --bundle <id> " +
                "[--object-id <guid> | --category-id <guid> | --statement-kind environment|natural-class] " +
                "[--scope project-approved|default-selection] [--case-key <key>] [--report <id>] " +
                "[--measure-id <id>] [--disposition keep|defer|fix|ask] [--state <state>] [--search <text>] " +
                "[--subject-key <key>] [--cursor <cursor>] [--limit <n>] [--json]" }) },
        new CommandDescriptor("parsimony record-types", typeof(ListNotebookRecordTypesRequest),
            typeof(NotebookRecordTypesResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony record-types --project <fwdata> [--json]" }) },
        new CommandDescriptor("parsimony dispose", typeof(RecordParsimonyDispositionFromFindingRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony dispose --project <fwdata> --report <reportId> --finding <findingId> " +
                "--disposition keep|fix|ask|defer --record-type <portableId> --draft <name> " +
                "[--reason <text>] [--question <text>] [--json]" }) },
        new CommandDescriptor("parsimony revise", typeof(ReviseParsimonyDispositionRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony revise <recordId> --project <fwdata> --draft <name> " +
                "--expected-heads '<revisionId and contentDigest JSON array>' --disposition keep|fix|ask|defer " +
                "[--reason <text> | --clear-reason] [--question <text>] [--json]" }) },
        new CommandDescriptor("parsimony retract", typeof(RetractParsimonyDispositionRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony retract <recordId> --project <fwdata> --draft <name> " +
                "--expected-heads '<revisionId and contentDigest JSON array>' [--json]" }) },
        new CommandDescriptor("parsimony negative confirm", typeof(ConfirmReviewedNegativeRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.HumanOnly) { Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony negative confirm --project <fwdata> --draft <name> --intent '<closed intent JSON>' " +
                "--confirm \"I confirm this form or reading is forbidden in the stated context.\" [--json]" }) },
        new CommandDescriptor("parsimony negative retract", typeof(RetractReviewedNegativeRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.HumanOnly) { Cli = new CliCommandMetadata("Reports", "parsimony", new[] { "parsimony negative retract --project <fwdata> --draft <name> --intent '<closed retraction JSON>' " +
                "--confirm \"I confirm this reviewed negative should be withdrawn.\" [--json]" }) },

        // BaselineCaptureCommand
        new CommandDescriptor("baseline capture", typeof(BaselineCaptureRequest), typeof(BaselineCaptureResponse), CommandSurface.Released, AgentClass.Evaluate) { Cli = new CliCommandMetadata("Baseline", "baseline", new[] { "baseline capture --project <fwdata> [--no-background] [--json]" }) },

        // AssessCommand
        new CommandDescriptor("assess", typeof(AssessRequest), typeof(AssessCommandResponse), CommandSurface.Released, AgentClass.Evaluate) { Cli = new CliCommandMetadata("Assess", "assess", new[]
            {
                "assess <project> [--texts <guid,guid>] [--all-wordforms] [--words <file>] " +
                "[--retry-failed] [--retry-work-over <parser-work>] [--retry-source-assessment <id>] " +
                "[--replaces <assessment-id>] " +
                "[--collect <name>[,<name>...]] [--time-limit-ms <ms>] [--parser-work-limit <work|unbounded>] [--max-seconds <seconds>] [--summary [--cursor <c>] [--limit <n>]] [--no-background] [--json]",
                "The default per-word limit is 20,000,000 parser work.",
                "--all-wordforms measures the project's wordform inventory, every wordform with a vernacular spelling, whether or not a Text uses it. A Trial measures its Affected Set plus a canary, or every word of the Texts and the corpus (with --scope all, or when finding the set would not pay), so its count can differ from the inventory. Both report their population (name, count, source); a long inventory run is bounded by --max-seconds.",
                "--collect names the collectors for this run and wins over the project's .motif.toml collect, which wins over the built-in default; Coverage is always collected.",
                "Reaching the parser work limit is a stop at the work limit, the same on every computer. --time-limit-ms is the per-word limit (per-word-limit-ms in .motif.toml, perWordLimitMs in stored selections), only a safety net, in milliseconds on this computer; --max-seconds is the whole run's time budget.",
            }) },

        // Saved default Selection
        new CommandDescriptor("project create", typeof(ProjectCreateRequest),
            typeof(ProjectCreatedResponse), CommandSurface.Autonomous, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "project create", new[]
            {
                "project create --into <folder> --name <ProjectName> --vernacular <bcp47> [--vernacular-name <text>] " +
                "[--word-forming <characters>] [--analysis <bcp47>] [--json]",
            }) },
        new CommandDescriptor("store backup", typeof(StoreBackupRequest),
            typeof(StoreBackupResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "store", new[] { "store backup --project <fwdata> [--to <dir>] [--json]" }) },
        new CommandDescriptor("store restore", typeof(StoreRestoreRequest),
            typeof(StoreRestoreResponse), CommandSurface.Released, AgentClass.HumanOnly) { ExposeAsAgentTool = false, Cli = new CliCommandMetadata("Project", "store", new[] { "store restore <backup-dir> --project <fwdata> [--force] [--json]" }) },
        new CommandDescriptor("store restore-point", typeof(StoreRestorePointRequest),
            typeof(StoreRestorePointResponse), CommandSurface.Released, AgentClass.HumanOnly) { ExposeAsAgentTool = false, Cli = new CliCommandMetadata("Project", "store", new[] { "store restore-point --project <fwdata> [--json]" }) },
        new CommandDescriptor("project word-forming", typeof(ProjectWordFormingRequest),
            typeof(ProjectWordFormingResponse), CommandSurface.Developer, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "project word-forming", new[] { "project word-forming --project <fwdata> --add <characters> [--json]" }) },
        new CommandDescriptor("project tag", typeof(ReadProjectTagRequest),
            typeof(ProjectTagResponse), CommandSurface.Released, AgentClass.Read)
            { ExposeAsAgentTool = false, Cli = new CliCommandMetadata("Project", "project tag", new[] { "project tag --project <fwdata> [--json]" }) },
        new CommandDescriptor("project tag --set", typeof(SetProjectTagRequest),
            typeof(ProjectTagResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "project tag", new[] { "project tag --set <new-tag> --project <fwdata> [--json]" }) },
        new CommandDescriptor("project copy", typeof(ProjectCopyRequest),
            typeof(ProjectCopiedResponse), CommandSurface.Released, AgentClass.Draft) { ExposeAsAgentTool = false, Cli = new CliCommandMetadata("Project", "project copy", new[] { "project copy --project <fwdata> --to <new-fwdata> [--with-store] [--json]" }) },
        new CommandDescriptor("project export", typeof(ProjectExportRequest),
            typeof(ProjectExportedResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "project export", new[]
            {
                "project export --project <fwdata> --out <file.fwbackup|folder> [--comment <text>] [--include-configuration] " +
                "[--include-linked-files] [--include-supporting-files] [--include-spell-check] [--include-send-receive] [--force] [--json]",
            }) },
        new CommandDescriptor("project initialize", typeof(ProjectInitializationRequest),
            typeof(ProjectInitializationResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "project initialize", new[]
            {
                "project initialize --project <fwdata> --confirm \"Initialize this project to work with Motif Proposals?\" [--json]",
            }) },
        new CommandDescriptor("selection show", typeof(ReadDefaultSelectionRequest), typeof(DefaultSelectionResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Project", "selection", new[] { "selection show --project <fwdata> [--json]" }) },
        new CommandDescriptor("selection set-default", typeof(SetDefaultSelectionRequest), typeof(DefaultSelectionResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "selection", new[]
            {
                "selection set-default --project <fwdata> --name <name> [--texts <guid,guid>] [--exclude-texts <guid,guid>] " +
                "[--add-words <word,word> | --words-file <path>] [--time-mode estimated|explicit] [--time-limit-ms <ms>] " +
                "[--parser-work-limit <work|none>] [--expected-revision <revision>] [--json]",
            }) },
        new CommandDescriptor("selection set-parsimony", typeof(SetParsimonySelectionRequest), typeof(DefaultSelectionResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "selection", new[]
            {
                "selection set-parsimony --project <fwdata> --name <name> [--texts <guid,guid>] [--json]",
                "Without --texts the name must already be a saved Selection. The Default Selection is not changed.",
            }) },
        new CommandDescriptor("selection set-limits", typeof(SetSelectionLimitsRequest), typeof(NamedSelectionProjection), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "selection", new[]
            {
                "selection set-limits --project <fwdata> --name <name> --expected-revision <revision> " +
                "[--time-mode estimated|explicit] [--time-limit-ms <ms>] [--parser-work-limit <work|none>] [--json]",
            }) },
        new CommandDescriptor("setup skip", typeof(SkipSetupRequest), typeof(ProjectSetupResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "setup", new[] { "setup skip --project <fwdata> [--json]" }) },
        new CommandDescriptor("store relocate", typeof(StoreRelocateRequest), typeof(StoreRelocateResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "store", new[] { "store relocate --project <fwdata> --confirm \"" + StoreRelocateCommand.ConfirmationPhrase + "\" [--match-by-name] [--json]" }) },
        new CommandDescriptor("store prune", typeof(StorePruneRequest), typeof(StorePruneResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "store", new[] { "store prune --project <fwdata> [--forget-missing [<fwdata>]] [--apply --plan <planId>] [--json]" }) },
        new CommandDescriptor("texts list", typeof(TextInventoryRequest), typeof(TextInventoryResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Project", "texts", new[] { "texts list --project <fwdata> [--limit <n>] [--cursor <c>] [--json]" }) },
        new CommandDescriptor("word read-state", typeof(WordReadStateRequest), typeof(WordReadStateResponse), CommandSurface.Developer, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "word", new[]
            {
                "word read-state --project <fwdata> --text <textId> [--read | --unread] " +
                "[--occurrences <paragraphId>/<segmentId>/<wordIndex>[,...]] " +
                "[--expected-context <json>] [--json]",
                "With no action flag, it reads state; without occurrence anchors, an action applies to every word in the Text.",
            }) },

        new CommandDescriptor("phonology-examples save", typeof(SavePhonologyExamplesRequest),
            typeof(PhonologyExamplesSavedResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "phonology-examples", new[] { "phonology-examples save --project <fwdata> --file <examples.json> [--json]" }) },
        new CommandDescriptor("phonology-examples list", typeof(ListPhonologyExamplesRequest),
            typeof(PhonologyExamplesListResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Project", "phonology-examples", new[] { "phonology-examples list --project <fwdata> [--limit <1-100>] " +
                "[--cursor <c>] [--limit <rows>] [--json]" }) },
        new CommandDescriptor("phonology-examples show", typeof(ShowPhonologyExamplesRequest),
            typeof(PhonologyExamplesPageResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Project", "phonology-examples", new[] { "phonology-examples show --project <fwdata> <revisionId> [--limit <1-100>] " +
                "[--cursor <c>] [--json]" }) },
        new CommandDescriptor("phonology-examples check", typeof(PhonologyCheckRequest),
            typeof(JobEnqueuedResponse), CommandSurface.Released, AgentClass.Evaluate) { Cli = new CliCommandMetadata("Project", "phonology-examples", new[] { "phonology-examples check --project <fwdata> <revisionId> [--work-cap <n>] " +
                "[--timeout-ms <ms>] [--wait] [--wait-timeout-ms <ms>] [--json]" }) },
        new CommandDescriptor("phonology-examples results", typeof(PhonologyResultsRequest),
            typeof(PhonologyResultsResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Project", "phonology-examples", new[] { "phonology-examples results --project <fwdata> <assessmentId> [--limit <1-100>] " +
                "[--cursor <c>] [--json]",
                "phonology-examples results --project <fwdata> <assessmentId> --example <exampleId> " +
                "[--out <path.json>] [--json]" }) },

        new CommandDescriptor("writing-systems", typeof(WritingSystemsRequest),
            typeof(WritingSystemsResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Project", "writing-systems", new[] { "writing-systems --project <fwdata> [--json]" }) },

        // GdrQuery: the Grammar Guide from the current Baseline.
        new CommandDescriptor("guide list", typeof(GdrListRequest), typeof(GdrListResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Project", "guide", new[] { "guide list --project <fwdata> [--limit <n>] [--cursor <cursor>] [--out <file> [--force]] [--json]" }) },
        new CommandDescriptor("guide show", typeof(GdrShowRequest), typeof(GdrShowResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Project", "guide", new[] { "guide show --project <fwdata> <section-id> [--as-of <draft-or-proposal>] [--limit <n>] [--cursor <cursor>] [--out <file> [--force]] [--json | --format fw-md]" }) },
        new CommandDescriptor("guide check", typeof(GdrCheckRequest), typeof(GdrCheckResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Project", "guide", new[] { "guide check --project <fwdata> [--no-run | --build] [--claims [--approved <file.jsonl>] [--at <baseline|proposal-id>] [--limit <n>] [--cursor <cursor>] [--out <file> [--force]]] [--timeout <seconds>] [--json]",
                "guide check --project <fwdata> --wording [--file <markdown file>] [--allow <term,...>] [--json]" }) },
        new CommandDescriptor("guide edit", typeof(GdrEditRequest), typeof(GdrEditResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "guide", new[] { "guide edit --project <fwdata> <section-id> --from-file <file.md | -> [--draft <name>] [--json]" }) },
        new CommandDescriptor("guide add", typeof(GdrAddRequest), typeof(GdrAddResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "guide", new[] { "guide add --project <fwdata> --title <text> [--parent <section-id>] [--after <section-id>] [--from-file <file.md | ->] [--ws <tag>] [--draft <name>] [--json]" }) },
        new CommandDescriptor("guide move", typeof(GdrMoveRequest), typeof(GdrMoveResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "guide", new[] { "guide move --project <fwdata> <section-id> [--parent <section-id>] [--after <section-id> | --before <section-id>] [--draft <name>] [--json]" }) },
        new CommandDescriptor("guide refresh-tables", typeof(GdrRefreshTablesRequest), typeof(GdrRefreshTablesResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "guide", new[] { "guide refresh-tables --project <fwdata> [<section-id>] [--query <id>] [--draft <name>] [--json]" }) },
        new CommandDescriptor("guide source add", typeof(GuideSourceAddRequest), typeof(GuideSourceAddResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "guide", new[] { "guide source add --project <fwdata> --kind <grammar|dictionary|corpus|analyser|article|person> --title <text> [--citation <text>] [--url <url>] [--repo <url>] [--revision <rev>] [--author <text>] [--edition <text>] [--license <text>] [--draft <name>] [--json]" }) },
        new CommandDescriptor("guide source link", typeof(GuideSourceLinkRequest), typeof(GuideSourceLinkResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "guide", new[] { "guide source link --project <fwdata> <section-id> <source-id-or-title> [--at <locator>] [--draft <name>] [--json]" }) },
        new CommandDescriptor("guide source list", typeof(GuideSourceListRequest), typeof(GuideSourceListResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Project", "guide", new[] { "guide source list --project <fwdata> [--kind <kind>] [--section <section-id>] [--source <id-or-title>] [--limit <n>] [--cursor <c>] [--json]" }) },
        new CommandDescriptor("guide pattern add", typeof(GuidePatternAddRequest), typeof(GuidePatternAddResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "guide", new[] { "guide pattern add --project <fwdata> <section-id> <form> <form> [<form>...] [--pos <id>] [--infl-class <id>] [--slot <id>] [--draft <name>] [--json]" }) },
        new CommandDescriptor("guide pattern retire", typeof(GuidePatternRetireRequest), typeof(GuidePatternRetireResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "guide", new[] { "guide pattern retire --project <fwdata> <pattern-id> [--draft <name>] [--json]" }, "pattern") },
        new CommandDescriptor("guide pattern approve", typeof(GuidePatternApproveRequest), typeof(GuidePatternApproveResponse), CommandSurface.Released, AgentClass.HumanOnly) { Cli = new CliCommandMetadata("Project", "guide", new[] { "guide pattern approve --project <fwdata> <pattern-id> [--draft <name>] [--json]" }, "pattern") },
        new CommandDescriptor("guide reaffirm", typeof(GuideReaffirmRequest), typeof(GuideReaffirmResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "guide", new[] { "guide reaffirm --project <fwdata> --reason <one line> [--section <section-id>] [--draft <name>] [--json]" }) },
        new CommandDescriptor("guide decide", typeof(GdrDecideRequest), typeof(GdrEditResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "guide", new[] { "guide decide --project <fwdata> <section-id> --choosing <A> --over <B> --because <reason> [--dry-run] [--draft <name>] [--json]",
                "guide decide --project <fwdata> --from <file.jsonl|-> [--dry-run] [--draft <name>] [--json]" }) },

        // SourceQuery: Motif Sources from the current Baseline and the local file, behind the developer gate
        new CommandDescriptor("source list", typeof(SourceListRequest), typeof(SourceListResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Project", "source", new[] { "source list --project <fwdata> [--all] [--limit <n>] [--cursor <c>] [--json]" }) },
        new CommandDescriptor("source show", typeof(SourceShowRequest), typeof(SourceShowResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Project", "source", new[] { "source show --project <fwdata> <id> [--limit <n>] [--cursor <c>] [--json]" }) },
        new CommandDescriptor("source passage", typeof(SourcePassageRequest), typeof(SourcePassageResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Project", "source", new[] { "source passage --project <fwdata> --source <id> --ref <chapter> [--limit 100] [--cursor <opaque>] [--json]" }) },
        new CommandDescriptor("source where", typeof(SourceWhereRequest), typeof(SourceWhereResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Project", "source", new[] { "source where --project <fwdata> <ref> [--source <id>] [--limit <n>] [--cursor <c>] [--json]" }) },
        new CommandDescriptor("current get", typeof(CurrentGetRequest), typeof(CurrentGetResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Project", "current", new[] { "current get --project <fwdata> [--source <id>] [--json]" }) },
        new CommandDescriptor("source set-folder", typeof(SourceSetFolderRequest), typeof(SourceLocalResponse), CommandSurface.Developer, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "source", new[] { "source set-folder --project <fwdata> <id> <path> [--json]" }) },
        new CommandDescriptor("source clear-folder", typeof(SourceClearFolderRequest), typeof(SourceLocalResponse), CommandSurface.Developer, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "source", new[] { "source clear-folder --project <fwdata> <id> [--json]" }) },
        new CommandDescriptor("source add", typeof(SourceAddRequest), typeof(SourceStageResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "source", new[]
            {
                "source add --project <fwdata> <id> --name <text> --versification <name> --context <ranges> [--kind paratext] [--folder <path>] [--apply [--message <text>] [--note] [--effects]] [--json]",
                "source add --project <fwdata> <id> --name <text> --kind corpus|word-list|non-word --path <folder|file> [--origin <text>] [--licence <text>] [--filter <text>] [--bundle <bundle.json>] [--uri <url>] [--tokeniser <name> --tokeniser-version <v>] [--tokeniser-notes <text>] [--may-derive true|false] [--may-redistribute true|false] [--may-use-commercially true|false] [--requires-attribution true|false] [--licence-basis <text>] [--apply [--message <text>] [--note] [--effects]] [--json]",
            }) },
        new CommandDescriptor("source set-name", typeof(SourceSetNameRequest), typeof(SourceStageResponse), CommandSurface.Developer, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "source", new[] { "source set-name --project <fwdata> <id> <name> [--apply [--message <text>] [--note] [--effects]] [--json]" }) },
        new CommandDescriptor("source set-context", typeof(SourceSetContextRequest), typeof(SourceStageResponse), CommandSurface.Developer, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "source", new[] { "source set-context --project <fwdata> <id> <ranges> [--apply [--message <text>] [--note] [--effects]] [--json]" }) },
        new CommandDescriptor("source set-versification", typeof(SourceSetVersificationRequest), typeof(SourceStageResponse), CommandSurface.Developer, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "source", new[] { "source set-versification --project <fwdata> <id> <name> [--apply [--message <text>] [--note] [--effects]] [--json]" }) },
        new CommandDescriptor("source remove", typeof(SourceRemoveRequest), typeof(SourceStageResponse), CommandSurface.Developer, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "source", new[] { "source remove --project <fwdata> <id> [--apply [--message <text>] [--note] [--effects]] [--json]" }) },
        new CommandDescriptor("source restore", typeof(SourceRestoreRequest), typeof(SourceStageResponse), CommandSurface.Developer, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "source", new[] { "source restore --project <fwdata> <id> [--apply [--message <text>] [--note] [--effects]] [--json]" }) },
        new CommandDescriptor("source approve", typeof(SourceApproveRequest), typeof(SourceApprovalStageResponse), CommandSurface.Developer, AgentClass.HumanOnly) { Cli = new CliCommandMetadata("Project", "source", new[] { "source approve --project <fwdata> <id> <anchor> (--analysis <id> | --wordform <id> --reading <json>) [--bulk] [--apply [--message <text>] [--note] [--effects]] [--json]" }) },
        new CommandDescriptor("source clear", typeof(SourceClearApprovalRequest), typeof(SourceApprovalStageResponse), CommandSurface.Developer, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "source", new[] { "source clear --project <fwdata> <id> <anchor> [--apply [--message <text>] [--note] [--effects]] [--json]" }) },
        new CommandDescriptor("current set", typeof(CurrentSetRequest), typeof(SourceLocalResponse), CommandSurface.Developer, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "current", new[] { "current set --project <fwdata> <id> <ref> [--json]" }) },
        new CommandDescriptor("current set --clear", typeof(CurrentClearRequest), typeof(SourceLocalResponse), CommandSurface.Developer, AgentClass.Draft) { Cli = new CliCommandMetadata("Project", "current", new[] { "current set --project <fwdata> <id> --clear [--json]" }) },

        // Overview and Timing
        new CommandDescriptor("overview", typeof(OverviewRequest), typeof(OverviewResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Project", "overview", new[] { "overview --project <fwdata> [--proposal <id>] [--json]" }) },
        new CommandDescriptor("difference produce", typeof(ProposalDifferenceProduceRequest), typeof(ProposalDifferenceProduceResponse), CommandSurface.Released, AgentClass.Evaluate) { Cli = new CliCommandMetadata("Project", "difference", new[] { "difference produce --project <fwdata> --proposal <id> --text <guid> [--job <id>] [--reference human|source-validated] [--limit <n>] [--cursor <cursor>] [--word <word> | --saved] [--json]" }) },
        new CommandDescriptor("group", typeof(GroupRequest), typeof(GroupResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "group", new[] { "group <suffix|prefix> --project <fwdata> (--ending <text> | --start <text> | --pattern <regex>) [--parse-state parsed|unparsed|approved|all] [--limit <1-200>] [--cursor <c>] [--min-stem <N>] [--fold <set>] [--as-of baseline|<proposalId>] [--format table|json] [--json]" }) },
        new CommandDescriptor("workset build", typeof(WorksetBuildRequest), typeof(WorksetBuildResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "workset", new[] { "workset build --project <fwdata> --hypothesis <H-n> [--max <1-5000>] [--sanity <0-1000>] [--seed <n>] [--out <words.tsv>] [--json]" }) },
        new CommandDescriptor("proposal trial", typeof(ProposalTrialRequest), typeof(ProposalTrialAnswer), CommandSurface.Released, AgentClass.Evaluate) { Cli = new CliCommandMetadata("Commands", "proposal trial", new[] { "proposal trial --project <fwdata> <proposalId> [--job <id>|--report <id>] [--limit <1-200>] [--json]",
                "proposal trial --project <fwdata> <proposalId> --latest [--json]",
                "proposal trial --project <fwdata> <proposalId> [--job <id>|--report <id>] --out <file.jsonl> [--force] [--select <report|rows|stopped,...>] [--expect-retired <file>] [--expect-added <file>] [--max-doubled <n>] [--max-doubled-frac <0-1>] [--expect-gold-doubled <file>] [--keep-case] [--write-receipt <file>] [--json]",
                "proposal trial --project <fwdata> <proposalId> [--job <id>|--report <id>] (--expect-retired <file> | --expect-added <file> | --max-doubled <n> | --max-doubled-frac <0-1> | --expect-gold-doubled <file>)... [--keep-case] [--write-receipt <file>] [--json]",
                "proposal trial --project <fwdata> <proposalId> [--job <id>|--report <id>] --refresh-report [--expect-loss <file>] [--expect-gold-doubled <file>] [--expect-capped <file>] [--expect-declared-sets <digest>] [--out <file.jsonl> [--select <report|rows|stopped,...>]] [--json]" }) },
        new CommandDescriptor("warnings", typeof(WarningsRequest), typeof(WarningsResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Project", "warnings", new[] { "warnings --project <fwdata> [--proposal <id>] [--kind <code>] [--left-out] [--limit <1-200>] [--cursor <c>] [--out <file> [--force]] [--json]" }) },
        new CommandDescriptor("grammar check", typeof(GrammarCheckRequest), typeof(GrammarCheckResponse), CommandSurface.Released, AgentClass.Evaluate) { NeverRecapturesBaseline = true, Cli = new CliCommandMetadata("Project", "grammar", new[] { "grammar check --project <fwdata> [--stored-analyses budget|all|off] [--limit <1-200>] [--cursor <c>] [--out <file> [--force]] [--json]" }) },
        new CommandDescriptor("grammar progress", typeof(GrammarProgressRequest), typeof(GrammarProgressResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Project", "grammar", new[] { "grammar progress --project <fwdata> [--limit <n>] [--cursor <cursor>] [--out <file> [--force]] [--json]" }) },
        new CommandDescriptor("grammar duplication", typeof(GrammarDuplicationRequest), typeof(GrammarDuplicationResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Project", "grammar", new[] { "grammar duplication --project <fwdata> [--limit <n>] [--cursor <cursor>] [--json]" }) },
        new CommandDescriptor("activity", typeof(ActivityRequest), typeof(ActivitySummary), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Project", "activity", new[] { "activity --log <file.jsonl|folder> [--limit <n>] [--cursor <c>] [--json]" }) },


        // ExplainQuery: why the parser did what it did for one word or morpheme, in any grammar state
        new CommandDescriptor("explain", typeof(ExplainRequest), typeof(System.Text.Json.Nodes.JsonObject), CommandSurface.Released, AgentClass.Evaluate) { NeverRecapturesBaseline = true, Cli = new CliCommandMetadata("Trace", "explain", new[]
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
            }) },
        new CommandDescriptor("forms transduce", typeof(FormsTransduceRequest), typeof(FormsTransduceResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Trace", "forms", new[]
            {
                "forms transduce --from <ws> --to <ws> (--converter <icu-id> | --converter-rules <file>) [--kinds lexeme,allomorph,phoneme-code,wordform] --project <fwdata> [--overwrite] [--write --draft <name> [--guide <section-id>[,<section-id>...]]] [--json]",
                "Fills the --to writing system's forms from the --from forms with an ICU transliterator such as Tamil-Latin, once, as FieldWorks' Bulk Edit,",
                "Transduce does (--converter-rules takes a file of custom ICU transform rules; --kinds limits which kinds convert, so phoneme codes can take their own rules in a second pass): lexeme forms, allomorphs, phoneme codes and wordforms. Without --write it only counts what it would fill, skip (the target already",
                "holds text, kept unless --overwrite, or already equals the result) and fail (the converter gave nothing). --write stages the writes in the Draft; a person Applies.",
                "Alone, `--print-example tamil-words` (or `tamil-codes`) prints that shipped example rules file to stdout and reads no project.",
            }) },


        // JobCommands
        new CommandDescriptor("dry-run", typeof(EnqueueDryRunRequest), typeof(JobEnqueuedResponse), CommandSurface.Released, AgentClass.Evaluate) { NeverRecapturesBaseline = true, Cli = new CliCommandMetadata("Commands", "dry-run", new[] { "dry-run --project <fwdata> <proposalId> [--wait] [--json]" }) },
        new CommandDescriptor("dry-run --wait", typeof(WaitForDryRunRequest), typeof(DryRunProjection), CommandSurface.Released, AgentClass.Evaluate) { NeverRecapturesBaseline = true, Cli = new CliCommandMetadata("Commands", "dry-run", new[] { "dry-run --project <fwdata> <proposalId> --wait [--wait-terminal] [--wait-timeout-ms <ms>] [--no-background] [--effects] [--json]" }) },
        new CommandDescriptor("trial", typeof(EnqueueTrialRequest), typeof(JobEnqueuedResponse), CommandSurface.Released, AgentClass.Evaluate) { Cli = new CliCommandMetadata("Commands", "trial", new[] { "trial --project <fwdata> <proposalId> [--scope auto|affected|all] [--max-seconds <seconds>] [--wait [--wait-terminal] [--wait-timeout-ms <ms>] [--no-background] [--expect-loss <file>] [--expect-gold-doubled <file>] [--expect-capped <file>] [--expect-gain <file>] [--cost-top <n>] [--verbose]] [--json]" }) },
        new CommandDescriptor("trial --wait", typeof(WaitForJobRequest), typeof(JobStatusResponse), CommandSurface.Released, AgentClass.Evaluate) { NeverRecapturesBaseline = true, Cli = new CliCommandMetadata("Commands", "trial", new[]
            {
                "trial --project <fwdata> <proposalId> [--scope auto|affected|all] [--max-seconds <seconds>] --wait " +
                "[--wait-terminal] [--wait-timeout-ms <ms>] [--no-background] [--expect-loss <file>] [--expect-gold-doubled <file>] [--expect-capped <file>] [--expect-gain <file>] [--cost-top <n>] [--verbose] [--json]",
            }) },
        new CommandDescriptor("trial --pending", typeof(MeasurePendingRequest),
            typeof(MeasurePendingResult), CommandSurface.Developer, AgentClass.Evaluate) { Cli = new CliCommandMetadata("Commands", "trial", new[]
            {
                "trial --pending --project <fwdata> [--draft <id>] [--revision <r>] --words <w,…> " +
                "--wait [--wait-terminal] [--wait-timeout-ms <ms>] [--before-correctness <assessmentId>] [--json]",
            }) },
        new CommandDescriptor("jobs wait", typeof(JobsWaitRequest), typeof(JobStatusResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Jobs", "jobs", new[] { "jobs wait <jobId> --project <fwdata> [--wait-terminal] [--wait-timeout-ms <ms>] [--json]" }) },
        new CommandDescriptor("jobs show", typeof(ShowJobRequest), typeof(JobStatusResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Jobs", "jobs", new[] { "jobs show <jobId> --project <fwdata> [--invocations [--limit <n>] [--cursor <c>]] [--json]" }) },
        new CommandDescriptor("jobs assessments", typeof(JobAssessmentsRequest), typeof(JobAssessmentsResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Jobs", "jobs", new[] { "jobs assessments <jobId> --project <fwdata> [--json]" }) },
        new CommandDescriptor("jobs list", typeof(ListActiveJobsRequest), typeof(JobQueueListResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Jobs", "jobs", new[] { "jobs list [--all] [--limit <n>] [--cursor <c>] [--json]" }) },
        new CommandDescriptor("worker stop", typeof(WorkerStopRequest), typeof(WorkerStopResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Jobs", "worker", new[] { "worker stop [--project <fwdata>] [--json]" }) },
        new CommandDescriptor("jobs cancel", typeof(CancelJobRequest), typeof(JobStatusResponse), CommandSurface.Released, AgentClass.Evaluate) { NeverRecapturesBaseline = true, Cli = new CliCommandMetadata("Jobs", "jobs", new[] { "jobs cancel <jobId> --project <fwdata> [--json]" }) },
        new CommandDescriptor("jobs requeue", typeof(RequeueJobRequest), typeof(JobStatusResponse), CommandSurface.Released, AgentClass.Evaluate) { NeverRecapturesBaseline = true, Cli = new CliCommandMetadata("Jobs", "jobs", new[] { "jobs requeue <jobId> --project <fwdata> [--json]" }) },
        new CommandDescriptor("jobs move", typeof(MoveJobRequest), typeof(JobStatusResponse), CommandSurface.Released, AgentClass.Evaluate) { NeverRecapturesBaseline = true, Cli = new CliCommandMetadata("Jobs", "jobs", new[]
            {
                "motif jobs move <jobId> --project <fwdata> (--before <jobId> | --to-top | --to-bottom) " +
                "[--json]",
            }) },

        // ProposalStandingsCommand
        new CommandDescriptor("proposals", typeof(ProposalStandingsRequest), typeof(ProposalStandings), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "proposals", new[] { "proposals --project <fwdata> [--include-set-aside | --status <status> | --applied [--composer <verb>]] [--label <label>] [--limit <1-200>] [--cursor <c>] [--out <file> [--force]] [--json]" }) },

        // ProposalLifecycleCommand
        new CommandDescriptor("delete --proposal", typeof(DeleteProposalRequest), typeof(ProposalDeletedResponse),
            CommandSurface.Released, AgentClass.HumanOnly) { Cli = new CliCommandMetadata("Commands", "delete", new[] { "delete --proposal <id> --project <fwdata> [--json]" }) },
        new CommandDescriptor("reject --proposal", typeof(DeclineProposalRequest),
            typeof(ProposalStatusChangedResponse), CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "reject", new[] { "reject --proposal <id> --project <fwdata> [--json]" }) },
        new CommandDescriptor("reopen --proposal", typeof(ReopenProposalRequest), typeof(ReopenedResponse),
            CommandSurface.Autonomous, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "reopen", new[] { "reopen --proposal <id> --project <fwdata> [--draft <name>] [--json]" }) },
        new CommandDescriptor("withdraw", typeof(WithdrawProposalRequest), typeof(ProposalStatusChangedResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "withdraw", new[] { "withdraw --proposal <id> --project <fwdata> [--json]" }) },
        new CommandDescriptor("proposal review", typeof(ProposalReviewRequest), typeof(ProposalReviewResponse),
            CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "proposal", new[] { "proposal review --project <fwdata> [--proposal <id>] [--json]" }) },
        new CommandDescriptor("proposal rationale", typeof(SetRationaleRequest), typeof(ProposalTextChangedResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "proposal", new[] { "proposal rationale <proposalId> --project <fwdata> (--text <markdown> | --file <path>) [--author <label>] [--person <name>] [--json]" }) },
        new CommandDescriptor("proposal comment add", typeof(AddCommentRequest), typeof(ProposalCommentChangedResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "proposal", new[]
            {
                "proposal comment add <proposalId> --project <fwdata> (--text <markdown> | --file <path>) " +
                "[--author <label>] [--person <name>] [--json]",
            }) },
        new CommandDescriptor("proposal comment edit", typeof(EditCommentRequest), typeof(ProposalCommentChangedResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "proposal", new[]
            {
                "proposal comment edit <proposalId> <commentId> --project <fwdata> (--text <markdown> | --file <path>) [--json]",
            }) },
        new CommandDescriptor("proposal comment delete", typeof(DeleteCommentRequest), typeof(ProposalCommentChangedResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "proposal", new[] { "proposal comment delete <proposalId> <commentId> --project <fwdata> [--json]" }) },
        new CommandDescriptor("proposal picture add", typeof(AddPictureRequest), typeof(ProposalPictureChangedResponse),
            CommandSurface.Developer, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "proposal", new[] { "proposal picture add <proposalId> --project <fwdata> --file <webp-png-jpeg-gif-or-bmp> [--comment <commentId>] [--caption <text>] [--json]" }) },
        new CommandDescriptor("proposal picture remove", typeof(RemovePictureRequest), typeof(ProposalPictureChangedResponse),
            CommandSurface.Developer, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "proposal", new[] { "proposal picture remove <proposalId> <pictureId> --project <fwdata> [--json]" }) },
        new CommandDescriptor("proposal picture show", typeof(ShowPicturesRequest), typeof(ProposalPicturesResponse),
            CommandSurface.Developer, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "proposal", new[] { "proposal picture show <proposalId> [<pictureId> --out <path>] --project <fwdata> [--json]" }) },
        new CommandDescriptor("proposal looked-at", typeof(ReviewMarkRequest), typeof(ReviewMarkResponse),
            CommandSurface.Developer, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "proposal", new[]
            {
                "proposal looked-at --project <fwdata> --proposal <id> --entry <key> [--content-digest <digest> " +
                "--evidence-digest <digest>] [--clear] [--json]",
            }) },
        // Labels and links on Proposals themselves: the Backlog's shared tables (ADR 0047).
        new CommandDescriptor("proposal label add", typeof(AddProposalLabelRequest), typeof(ProposalMetaResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "proposal", new[] { "proposal label add <proposalId|draftName> <label>[,<label>...] --project <fwdata> [--json]" }) },
        new CommandDescriptor("proposal label remove", typeof(RemoveProposalLabelRequest), typeof(ProposalMetaResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "proposal", new[] { "proposal label remove <proposalId|draftName> <label>[,<label>...] --project <fwdata> [--json]" }) },
        new CommandDescriptor("proposal link", typeof(LinkProposalRequest), typeof(ProposalMetaResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "proposal", new[] { "proposal link <proposalId|draftName> --project <fwdata> (--resolves <BI-n> | --blocked-by <BI-n|ref> | --found-during <BI-n|proposal|ref> | --follow-up-of <BI-n> | --guide <section-id> | --needs-decision <role> --ask <question>) [--json]" }) },
        new CommandDescriptor("proposal unlink", typeof(UnlinkProposalRequest), typeof(ProposalMetaResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "proposal", new[] { "proposal unlink <proposalId|draftName> --project <fwdata> (--resolves <BI-n> | --blocked-by <ref> | --found-during <ref> | --follow-up-of <BI-n> | --guide <section-id> | --needs-decision [<role>] [--answer <text>]) [--json]" }) },
        new CommandDescriptor("proposal black", typeof(SetBlackRecordRequest), typeof(BlackRecordResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "proposal", new[] { "proposal black <proposalId|draftName> --project <fwdata> (--rung <1-6> --section <Black section> [--tried <rung>:<why it failed>]... | --not-applicable <bug-fix|cleanup|lexicon|senses|glosses|guide> --reason <line> [--corrects <appliedProposalId>]) [--json]" }) },
        // RequestCommands
        new CommandDescriptor("list requests", typeof(ListRequestsRequest), typeof(RequestListResponse),
            CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "list", new[] { "list requests --project <fwdata> [--status open|answered] [--cursor <c>] [--limit <n>] [--json]" }) },
        new CommandDescriptor("request create", typeof(CreateRequestRequest), typeof(RequestCreatedResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "request", new[]
            {
                "request create --project <fwdata> --kind word|warning|matrix-cell --target <id> --label <text> " +
                "[--note <text>] [--json]",
            }) },
        new CommandDescriptor("request withdraw", typeof(WithdrawRequestRequest), typeof(RequestWithdrawnResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "request", new[] { "request withdraw <requestId> --project <fwdata> [--json]" }) },
        new CommandDescriptor("request ask-again", typeof(AskAgainRequest), typeof(RequestCreatedResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "request", new[] { "request ask-again <proposalId> --project <fwdata> [--json]" }) },
        // HypothesisCommands: the ledger is CLI-only (ADR 0011); nothing here is an MCP tool.
        new CommandDescriptor("hypothesis add", typeof(AddHypothesisRequest), typeof(HypothesisResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "hypothesis", new[] { "hypothesis add --project <fwdata> --file <hypothesis.json> [--json]" }) },
        new CommandDescriptor("hypothesis test", typeof(RecordHypothesisTestRequest), typeof(HypothesisResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "hypothesis", new[]
            {
                "hypothesis test <H-n> --project <fwdata> --file <control.json|scorer.json> [--command <text>] [--json]",
                "hypothesis test <H-n> --project <fwdata> --non-words letter-swap[:N] [--file <trial.json>] [--command <text>] [--json]",
            }) },
        new CommandDescriptor("hypothesis decide", typeof(DecideHypothesisRequest), typeof(HypothesisResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "hypothesis", new[]
            {
                "hypothesis decide <H-n> --project <fwdata> --status passed|failed|superseded --decision <text> " +
                "[--superseded-by <H-n>] [--supersedes <H-n,...>] [--json]",
            }) },
        new CommandDescriptor("hypothesis link", typeof(LinkHypothesisRequest), typeof(HypothesisResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "hypothesis", new[]
            {
                "hypothesis link <H-n> --project <fwdata> [--proposal <id,...>] [--guide <section-id> --guide-section <text> | --guide-none <reason>] [--json]",
            }) },
        new CommandDescriptor("hypothesis grade", typeof(GradeHypothesisRequest), typeof(HypothesisResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "hypothesis", new[]
            {
                "hypothesis grade <H-n> --project <fwdata> [--sealed-verdict match|mismatch] [--verdict-source <text>] " +
                "[--word-questions <n>] [--objects-before <n>] [--types-before <n>] [--objects-after <n>] [--types-after <n>] " +
                "[--agent-hours <x>] [--alternative-hours <x>] [--json]",
            }) },
        new CommandDescriptor("hypothesis answer", typeof(AnswerHypothesisQuestionRequest), typeof(HypothesisResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "hypothesis", new[] { "hypothesis answer <H-n> --project <fwdata> --question <n> --answer <text> [--json]" }) },
        new CommandDescriptor("hypothesis neighbours", typeof(HypothesisNeighboursRequest),
            typeof(HypothesisNeighboursResponse), CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "hypothesis", new[] { "hypothesis neighbours --project <fwdata> --change <x>:<y> [--environment <text>] [--host-class <text>] [--slot <text>] [--limit <n>] [--cursor <cursor>] [--out <file> [--force]] [--json]" }) },
        new CommandDescriptor("hypothesis report", typeof(HypothesisReportRequest), typeof(HypothesisReportResponse),
            CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "hypothesis", new[] { "hypothesis report --project <fwdata> --kind decisions|questions [--out <file> [--force]] [--json]" }) },
        new CommandDescriptor("list hypotheses", typeof(ListHypothesesRequest), typeof(HypothesisListResponse),
            CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "list", new[] { "list hypotheses --project <fwdata> [--id <H-n> | --status proposed|passed|failed|superseded] [--cursor <c>] [--limit <n>] [--json]" }) },
        // BacklogCommands: planned changes and questions in the project's store, never the FieldWorks project.
        new CommandDescriptor("backlog add", typeof(AddBacklogItemRequest), typeof(BacklogItemResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "backlog", new[] {
                "backlog add --project <fwdata> --title <text> [--intent <text>] [--parent <BI-n> [--at <n>]] [--scope <text>] [--word-set <id>] [--words <w,...>] [--effect gain|change|lose] [--rung <n>] [--guide <section-id>] [--label <l,...>] [--blocked-by <BI-n|ref,...>] [--cite <text>] [--question] [--json]" }) },
        new CommandDescriptor("backlog list", typeof(ListBacklogRequest), typeof(BacklogListResponse),
            CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "backlog", new[] {
                "backlog list --project <fwdata> [--open | --closed] [--outcome done|answered|dropped] [--question] [--needs-decision [<role>]] [--stage draft|proposed] [--label <l>] [--parent <BI-n>] [--blocked] [--blocked-by <BI-n|ref>] [--found-during <BI-n|proposal>] [--cursor <c>] [--limit <n>] [--json]" }) },
        new CommandDescriptor("backlog show", typeof(ShowBacklogItemRequest), typeof(BacklogItemResponse),
            CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "backlog", new[] {
                "backlog show <BI-n> --project <fwdata> [--json]" }) },
        new CommandDescriptor("backlog edit", typeof(EditBacklogItemRequest), typeof(BacklogItemResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "backlog", new[] {
                "backlog edit <BI-n> --project <fwdata> [--title <text>] [--intent <text>] [--scope <text>] [--parent <BI-n> | --no-parent] [--at <n>] [--rung <n>] [--guide <section-id>] [--json]" }) },
        new CommandDescriptor("backlog close", typeof(CloseBacklogItemRequest), typeof(BacklogItemResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "backlog", new[] {
                "backlog close <BI-n> --project <fwdata> (--done | --answer <text> [--guide <section-id>] | --drop <reason> [--superseded-by <BI-n> | --merged-into <BI-n>] [--cascade]) [--json]" }) },
        new CommandDescriptor("backlog label add", typeof(AddBacklogLabelRequest), typeof(BacklogItemResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "backlog", new[] {
                "backlog label add <BI-n> <label>[,<label>...] --project <fwdata> [--json]" }) },
        new CommandDescriptor("backlog label remove", typeof(RemoveBacklogLabelRequest), typeof(BacklogItemResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "backlog", new[] {
                "backlog label remove <BI-n> <label>[,<label>...] --project <fwdata> [--json]" }) },
        new CommandDescriptor("backlog label define", typeof(DefineBacklogLabelRequest), typeof(BacklogLabelsResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "backlog", new[] {
                "backlog label define <label> --description <text> --project <fwdata> [--json]" }) },
        new CommandDescriptor("backlog label list", typeof(ListBacklogLabelsRequest), typeof(BacklogLabelsResponse),
            CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "backlog", new[] {
                "backlog label list --project <fwdata> [--json]" }) },
        new CommandDescriptor("backlog link", typeof(LinkBacklogItemRequest), typeof(BacklogItemResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "backlog", new[] {
                "backlog link <BI-n> --project <fwdata> (--blocked-by <BI-n|ref> | --found-during <BI-n|proposal|ref> | --follow-up-of <BI-n> | --resolved-by <proposal> | --guide <section-id> | --needs-decision <role> --ask <question>) [--json]" }) },
        new CommandDescriptor("backlog unlink", typeof(UnlinkBacklogItemRequest), typeof(BacklogItemResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "backlog", new[] {
                "backlog unlink <BI-n> --project <fwdata> (--blocked-by <ref> | --found-during <ref> | --follow-up-of <BI-n> | --resolved-by <proposal> | --guide <section-id> | --needs-decision [<role>] [--answer <text>]) [--json]" }) },
        new CommandDescriptor("backlog export", typeof(ExportBacklogRequest), typeof(BacklogExportResponse),
            CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "backlog", new[] {
                "backlog export --project <fwdata> [--out <items.jsonl> [--force]] [--json]" }) },
        new CommandDescriptor("backlog import", typeof(ImportBacklogRequest), typeof(BacklogImportResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "backlog", new[] {
                "backlog import --project <fwdata> --file <items.jsonl> [--json]" }) },
        // WordTypeDispositionCommands: the three writes are agent-callable.
        new CommandDescriptor("wordform dispose", typeof(DisposeWordFormsRequest), typeof(DisposeFormsResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "wordform", new[] { "wordform dispose <form>... --project <fwdata> --as name|loan|other-language|abbreviation|numeral|non-word|misspelling " +
                "--evidence <text> [--intended <form>] [--replace] [--by <name>] [--json]" }) },
        new CommandDescriptor("wordform dispose --from-file", typeof(DisposeFromFileRequest), typeof(DisposeFromFileResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "wordform", new[] { "wordform dispose --from-file <path> --project <fwdata> [--format tsv|jsonl|ledger|json] [--replace] [--dry-run] " +
                "[--by <name>] [--json]" }) },
        new CommandDescriptor("wordform undispose", typeof(UndisposeWordFormsRequest), typeof(UndisposeFormsResponse),
            CommandSurface.Released, AgentClass.Draft) { Cli = new CliCommandMetadata("Commands", "wordform", new[] { "wordform undispose <form>... --project <fwdata> [--reason <text>] [--by <name>] [--json]" }) },
        new CommandDescriptor("disposition show", typeof(ShowDispositionRequest), typeof(ShowDispositionResponse),
            CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "disposition", new[] { "disposition show <form> --project <fwdata> [--json]" }) },
        new CommandDescriptor("disposition list", typeof(ListDispositionsRequest), typeof(ListDispositionsResponse),
            CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Commands", "disposition", new[] { "disposition list --project <fwdata> [--as <category>] [--limit <1-200>] [--cursor <c>] [--format table|json] [--json]" }) },
        new CommandDescriptor("coverage", typeof(CoverageRequest), typeof(CoverageResponse),
            CommandSurface.Released, AgentClass.Read) { Cli = new CliCommandMetadata("Reports", "coverage", new[] { "coverage --project <fwdata> --ledger <tsv> --sidecar <json> --frequency <file> [--frequency-format tsv|tsv-header|json] " +
                "[--audit-dir <dir>] [--protected <file>] [--limit <1-200>] [--tokens] [--out <file> [--force]] [--json]" }) },
        new CommandDescriptor("apply --proposal", typeof(ApplyProposalRequest), typeof(ApplyPendingResult),
            CommandSurface.Released, AgentClass.HumanOnly) { Cli = new CliCommandMetadata("Commands", "apply", new[] { "apply --proposal <id> --project <fwdata> [--revision <r>] [--force | --no-trial] [--receipt <file>] [--autonomous] [--message <text>] [--note] [--lock-wait-timeout-ms <ms>] [--no-background] [--effects] [--json]" }) },
    };
}
