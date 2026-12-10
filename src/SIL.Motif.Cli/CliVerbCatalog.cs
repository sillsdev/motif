using System;
using System.Collections.Generic;
using System.Linq;
using SIL.Motif.Contract.Query.Subjects;

namespace SIL.Motif.Cli;

/// <summary>
/// One CLI invocation path: the section <c>PrintUsage</c> groups it under, the verb it dispatches on,
/// the single command it reaches (matched by name against
/// <see cref="SIL.Motif.Commands.Catalog.CommandCatalog.All"/>), and the usage line(s) printed for it.
/// A verb whose flag selects between two different handlers — <c>report</c>, <c>dry-run</c>,
/// <c>trial</c> — contributes descriptors that share a <see cref="Section"/> and <see cref="Verb"/>
/// while naming distinct <see cref="CommandName"/> values and their invocation paths.
/// </summary>
public sealed record CliVerbDescriptor(
    string Section, string Verb, string CommandName, IReadOnlyList<string> UsageLines);

/// <summary>
/// The sole enumeration of Motif's CLI invocation paths (ADR 0018 decision 2): one entry per
/// <c>CommandCatalog</c> command, naming the CLI verb that reaches it. <c>PrintUsage</c> iterates this
/// rather than repeating its own list of verbs and usage text.
/// </summary>
public static class CliVerbCatalog
{
    private static readonly string[] NoUsage = Array.Empty<string>();

    public static IReadOnlyList<CliVerbDescriptor> All { get; } = AddCitationOptions(new[]
    {
        new CliVerbDescriptor("Project", "query", "query subject", new[]
        {
            "query <subject> (--project <fwdata> | --at file:<fwdata>) [--at baseline|<proposalId>|file:<fwdata>] [--where <expression>] " +
            "[--select <columns>[,+preset]] [--group <columns>] [--having <expression>] [--examples <n>] [--fold-case] [--sort <column>[:desc]] " +
            "[--limit <1-200>] [--cursor <c>] [--out <file> [--format tsv|jsonl|words] [--force]] [--json]",
            "query <subject> --project <fwdata> --batch <file|-> [--at baseline|<proposalId>|file:<fwdata>]",
            "<subject> is " + ReadSubjects.NameList() + "; --schema lists a subject's columns and presets.",
            "query affected --project <fwdata> --at <proposalId> [--budget-ms <ms>] [--where <expression>] [--select <columns>] [--limit <1-200>] [--cursor <c>] [--out <file> [--format tsv|jsonl|words] [--force]] [--json]",
            "query guide --project <fwdata> --at <proposalId> --affected [--vs baseline] [--where <expression>] [--select <columns>] [--limit <1-200>] [--cursor <c>] [--out <file> [--format tsv|jsonl|words] [--force]] [--json]",
            "query <subject> --project <fwdata> --in trial:<jobId> --at trial:<jobId> --vs baseline [--where <expression>] [--group <columns>] [--out <dir> --format manifests[:keep-case]]",
            "query words --in corpus:<paths>|file:<words>|texts|examples [--project <fwdata>] [--at baseline|<proposalId>|draft:<name>|trial:<jobId>|file:<fwdata>|retire:<ids>] [--vs baseline|<proposalId>|trial:<jobId>|file:<fwdata>|approved:<file.jsonl>|export:<file>] [--signature allomorphs|morphs] [--where <expression>] [--group <columns>] [--twin <template>] [--sample <n>[:<seed>]] [--pair suffix|prefix [--x <regex>] [--with <x1,x2>] [--max-x <1-12>] [--segments <file>] [--split-hyphens] [--examples <n>]] [--fold-case] [--no-wait] [--out <file> --format tsv|jsonl|words|export [--force]] [--json]",
            "A batch file holds one JSON object per line, keyed by the flag names (\"where\", \"select\", \"group\", \"limit\"...); the state is opened once and each line answers as one JSON line.",
        }),
        new CliVerbDescriptor("Project", "query", "query forms", new[] { "query forms (--project <fwdata> | --at file:<fwdata> [--vs file:<fwdata>]) [--where <selector>] [--group <columns>] [--min-count <n>] [--distinct <column>] [--fold <set>] [--examples <n>] [--ids] [--raw-letters] [--segment-test engine|identity] [--limit <n>] [--at baseline|<proposalId>|trial:<jobId>|file:<fwdata>|retire:<ids> [--vs baseline|<proposalId>|trial:<jobId>|file:<fwdata>] [--sort [vs.]<column>[:desc]]] [--cursor <cursor>] [--out <file> [--force]] [--json] OR motif query --project <fwdata> --query-json <file|-> [--cursor <cursor>] [--out <file> [--force]] [--json] OR motif query --schema [--json]" }),
        new CliVerbDescriptor("Commands", "open", "open", new[] { "open <fwdata> [--json]" }),
        new CliVerbDescriptor("Project", "hand-analysis", "hand-analysis check",
            new[] { "hand-analysis check --project <project> --input <file.json> [--json]" }),
        new CliVerbDescriptor("Project", "grammar", "grammar progress",
            new[] { "grammar progress --project <fwdata> [--limit <n>] [--cursor <cursor>] [--out <file> [--force]] [--json]" }),
        new CliVerbDescriptor("Project", "progress", "progress",
            new[] { "progress --project <fwdata> [--texts <guid,guid> | --source <id>] [--detail summary|passages] [--limit <n>] [--cursor <cursor>] [--since-revision <revision>] [--json]" }),
        new CliVerbDescriptor("Project", "writing-systems", "writing-systems",
            new[] { "writing-systems --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Project", "guide", "guide list",
            new[] { "guide list --project <fwdata> [--limit <n>] [--cursor <cursor>] [--out <file> [--force]] [--json]" }),
        new CliVerbDescriptor("Project", "guide", "guide show",
            new[] { "guide show --project <fwdata> <GDR-n> [--as-of <draft-or-proposal>] [--limit <n>] [--cursor <cursor>] [--out <file> [--force]] [--json | --format fw-md]" }),
        new CliVerbDescriptor("Project", "guide", "guide edit",
            new[] { "guide edit --project <fwdata> <GDR-n> --from-file <file.md | -> [--draft <name>] [--json]" }),
        new CliVerbDescriptor("Project", "guide", "guide add",
            new[] { "guide add --project <fwdata> --title <text> [--parent <GDR-n>] [--after <GDR-n>] [--from-file <file.md | ->] [--ws <tag>] [--draft <name>] [--json]" }),
        new CliVerbDescriptor("Project", "guide", "guide source add",
            new[] { "guide source add --project <fwdata> --kind <grammar|dictionary|corpus|analyser|article|person> --title <text> [--citation <text>] [--url <url>] [--repo <url>] [--revision <rev>] [--author <text>] [--edition <text>] [--license <text>] [--draft <name>] [--json]" }),
        new CliVerbDescriptor("Project", "guide", "guide source link",
            new[] { "guide source link --project <fwdata> <GDR-n> <source-id-or-title> [--at <locator>] [--draft <name>] [--json]" }),
        new CliVerbDescriptor("Project", "guide", "guide source list",
            new[] { "guide source list --project <fwdata> [--kind <kind>] [--section <GDR-n>] [--source <id-or-title>] [--limit <n>] [--cursor <c>] [--json]" }),
        new CliVerbDescriptor("Project", "guide", "guide pattern add",
            new[] { "guide pattern add --project <fwdata> <GDR-n> <form> <form> [<form>...] [--pos <id>] [--infl-class <id>] [--slot <id>] [--draft <name>] [--json]" }),
        new CliVerbDescriptor("Project", "guide", "guide pattern retire",
            new[] { "guide pattern retire --project <fwdata> <pattern-id> [--draft <name>] [--json]" }),
        new CliVerbDescriptor("Project", "guide", "guide move",
            new[] { "guide move --project <fwdata> <GDR-n> [--parent <GDR-n>] [--after <GDR-n> | --before <GDR-n>] [--draft <name>] [--json]" }),
        new CliVerbDescriptor("Project", "guide", "guide refresh-tables",
            new[] { "guide refresh-tables --project <fwdata> [<GDR-n>] [--query <id>] [--draft <name>] [--json]" }),
        new CliVerbDescriptor("Project", "guide", "guide decide",
            new[] { "guide decide --project <fwdata> <GDR-n> --choosing <A> --over <B> --because <reason> [--dry-run] [--draft <name>] [--json]",
                "guide decide --project <fwdata> --from <file.jsonl|-> [--dry-run] [--draft <name>] [--json]" }),
        new CliVerbDescriptor("Project", "guide", "guide check",
            new[] { "guide check --project <fwdata> [--no-run | --build] [--claims [--approved <file.jsonl>] [--at <baseline|proposal-id>] [--limit <n>] [--cursor <cursor>] [--out <file> [--force]]] [--timeout <seconds>] [--json]" }),
        new CliVerbDescriptor("Project", "source", "source list",
            new[] { "source list --project <fwdata> [--all] [--json]" }),
        new CliVerbDescriptor("Project", "source", "source show",
            new[] { "source show --project <fwdata> <id> [--json]" }),
        new CliVerbDescriptor("Project", "source", "source passage",
            new[] { "source passage --project <fwdata> --source <id> --ref <chapter> [--limit 100] [--cursor <opaque>] [--json]" }),
        new CliVerbDescriptor("Project", "source", "source where",
            new[] { "source where --project <fwdata> <ref> [--source <id>] [--json]" }),
        new CliVerbDescriptor("Project", "current", "current get",
            new[] { "current get --project <fwdata> [--source <id>] [--json]" }),
        new CliVerbDescriptor("Project", "source", "source set-folder",
            new[] { "source set-folder --project <fwdata> <id> <path> [--json]" }),
        new CliVerbDescriptor("Project", "source", "source clear-folder",
            new[] { "source clear-folder --project <fwdata> <id> [--json]" }),
        new CliVerbDescriptor("Project", "source", "source add",
            new[]
            {
                "source add --project <fwdata> <id> --name <text> --versification <name> --context <ranges> [--kind paratext] [--folder <path>] [--apply [--message <text>] [--note] [--effects]] [--json]",
                "source add --project <fwdata> <id> --name <text> --kind corpus|word-list|non-word --path <folder|file> [--origin <text>] [--licence <text>] [--filter <text>] [--bundle <bundle.json>] [--uri <url>] [--tokeniser <name> --tokeniser-version <v>] [--tokeniser-notes <text>] [--may-derive true|false] [--may-redistribute true|false] [--may-use-commercially true|false] [--requires-attribution true|false] [--licence-basis <text>] [--apply [--message <text>] [--note] [--effects]] [--json]",
            }),
        new CliVerbDescriptor("Project", "source", "source set-name",
            new[] { "source set-name --project <fwdata> <id> <name> [--apply [--message <text>] [--note] [--effects]] [--json]" }),
        new CliVerbDescriptor("Project", "source", "source set-context",
            new[] { "source set-context --project <fwdata> <id> <ranges> [--apply [--message <text>] [--note] [--effects]] [--json]" }),
        new CliVerbDescriptor("Project", "source", "source set-versification",
            new[] { "source set-versification --project <fwdata> <id> <name> [--apply [--message <text>] [--note] [--effects]] [--json]" }),
        new CliVerbDescriptor("Project", "source", "source remove",
            new[] { "source remove --project <fwdata> <id> [--apply [--message <text>] [--note] [--effects]] [--json]" }),
        new CliVerbDescriptor("Project", "source", "source restore",
            new[] { "source restore --project <fwdata> <id> [--apply [--message <text>] [--note] [--effects]] [--json]" }),
        new CliVerbDescriptor("Project", "source", "source approve",
            new[] { "source approve --project <fwdata> <id> <anchor> (--analysis <id> | --wordform <id> --reading <json>) [--bulk] [--apply [--message <text>] [--note] [--effects]] [--json]" }),
        new CliVerbDescriptor("Project", "source", "source clear",
            new[] { "source clear --project <fwdata> <id> <anchor> [--apply [--message <text>] [--note] [--effects]] [--json]" }),
        new CliVerbDescriptor("Project", "current", "current set",
            new[] { "current set --project <fwdata> <id> <ref> [--json]" }),
        new CliVerbDescriptor("Project", "current", "current set --clear",
            new[] { "current set --project <fwdata> <id> --clear [--json]" }),
        new CliVerbDescriptor("Project", "project create", "project create",
            new[]
            {
                "project create --into <folder> --name <ProjectName> --vernacular <bcp47> [--vernacular-name <text>] " +
                "[--word-forming <characters>] [--analysis <bcp47>] [--json]",
            }),
        new CliVerbDescriptor("Project", "store", "store backup",
            new[] { "store backup --project <fwdata> [--to <dir>] [--json]" }),
        new CliVerbDescriptor("Project", "store", "store restore",
            new[] { "store restore <backup-dir> --project <fwdata> [--force] [--json]" }),
        new CliVerbDescriptor("Project", "project word-forming", "project word-forming",
            new[] { "project word-forming --project <fwdata> --add <characters> [--json]" }),
        new CliVerbDescriptor("Project", "project tag", "project tag",
            new[] { "project tag --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Project", "project tag", "project tag --set",
            new[] { "project tag --set <new-tag> --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Project", "project copy", "project copy",
            new[] { "project copy --project <fwdata> --to <new-fwdata> [--json]" }),
        new CliVerbDescriptor("Project", "project export", "project export",
            new[]
            {
                "project export --project <fwdata> --out <file.fwbackup|folder> [--comment <text>] [--include-configuration] " +
                "[--include-linked-files] [--include-supporting-files] [--include-spell-check] [--include-send-receive] [--force] [--json]",
            }),
        new CliVerbDescriptor("Project", "project initialize", "project initialize",
            new[]
            {
                "project initialize --project <fwdata> --confirm \"Initialize this project to work with Motif Proposals?\" [--json]",
            }),
        new CliVerbDescriptor("Project", "phonology-examples", "phonology-examples save",
            new[] { "phonology-examples save --project <fwdata> --file <examples.json> [--json]" }),
        new CliVerbDescriptor("Project", "phonology-examples", "phonology-examples list",
            new[] { "phonology-examples list --project <fwdata> [--limit <1-100>] " +
                "[--cursor <c>] [--limit <rows>] [--json]" }),
        new CliVerbDescriptor("Project", "phonology-examples", "phonology-examples show",
            new[] { "phonology-examples show --project <fwdata> <revisionId> [--limit <1-100>] " +
                "[--cursor <c>] [--json]" }),
        new CliVerbDescriptor("Project", "phonology-examples", "phonology-examples check",
            new[] { "phonology-examples check --project <fwdata> <revisionId> [--work-cap <n>] " +
                "[--timeout-ms <ms>] [--wait] [--wait-timeout-ms <ms>] [--json]" }),
        new CliVerbDescriptor("Project", "phonology-examples", "phonology-examples results",
            new[] { "phonology-examples results --project <fwdata> <assessmentId> [--limit <1-100>] " +
                "[--cursor <c>] [--json]",
                "phonology-examples results --project <fwdata> <assessmentId> --example <exampleId> " +
                "[--out <path.json>] [--json]" }),
        new CliVerbDescriptor(
            "Commands", "new", "new",
            new[] { "new --project <fwdata> --draft <name> [--label <text>] [--request <requestId>] [--json]" }),
        new CliVerbDescriptor("Commands", "import", "import",
            new[]
            {
                "import --project <fwdata> --file <path> [--draft <name> [--strict]] [--cursor <c>] [--limit <n>] [--json]",
                "import --project <fwdata> --dir <folder> [--draft <name> [--strict]] [--rows [--cursor <c>] [--limit <n>] [--refused-only]] " +
                "[--report <file.jsonl>] [--source <text>] [--revision <text>] [--licence <text>] [--json]",
            }),
        new CliVerbDescriptor("Commands", "record export", "record export",
            new[] { "record export --project <fwdata> --out <path> (--record <guid> | --all) [--kind <kind>] [--force] [--json]" }),
        new CliVerbDescriptor("Commands", "pending-changes", "pending-changes",
            new[] { "pending-changes --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Commands", "put-pending-change", "put-pending-change",
            new[] { "put-pending-change --project <fwdata> --expected-revision <revision> " +
                "--change-id <id> --kind <kind> --word <word> [--wordform-id <id>] " +
                "[--assessment <id> --reading-index <zero-based> --reading-json <json>] " +
                "[--stored-analysis-id <id>] [--display-reading <text>] [--occurrence-text-id <guid> " +
                "--occurrence-paragraph-id <guid> --occurrence-segment-id <guid> " +
                "--occurrence-index <zero-based>] [--expected-context <json>] [--json]" }),
        new CliVerbDescriptor("Commands", "remove-analysis", "remove-analysis",
            new[] { "remove-analysis --project <fwdata> --expected-revision <revision> " +
                "(--analysis-id <id> --change-id <id> --wordform-id <id> --word <word> " +
                "| --analysis-ids <id,id,...> | --text-id <guid>) [--json]" }),
        new CliVerbDescriptor("Commands", "accept-new-set", "accept-new-set",
            new[] { "accept-new-set --project <fwdata> --expected-revision <revision> " +
                "--assessment <id> (--wordform-id <id> | --text-id <guid> | --selection) [--json]" }),
        new CliVerbDescriptor("Commands", "remove-pending-change", "remove-pending-change",
            new[] { "remove-pending-change --project <fwdata> --expected-revision <revision> " +
                "--change-id <id> [--json]" }),
        new CliVerbDescriptor("Commands", "recheck-pending-changes", "recheck-pending-changes",
            new[] { "recheck-pending-changes --project <fwdata> --expected-revision <revision> [--json]" }),
        new CliVerbDescriptor("Commands", "reconfirm-pending-change", "reconfirm-pending-change",
            new[] { "reconfirm-pending-change --project <fwdata> --expected-revision <revision> " +
                "--change-id <id> [--json]" }),
        new CliVerbDescriptor("Commands", "find-composer", "find-composer",
            new[] { "find-composer (--goal <text> | --subject <id>) [--detail concise|detailed] [--json]" }),
        new CliVerbDescriptor("Commands", "review-numbers", "review-numbers",
            new[] { "review-numbers --project <fwdata> [--from <assessmentId>] " +
                "--to <assessmentId> --touched-words <count> [--json]" }),
        new CliVerbDescriptor(
            "Commands", "add-set-gloss", "add-set-gloss",
            new[]
            {
                "add-set-gloss --project <fwdata> --draft <name> --target <canonicalId> --ws <wsTag> " +
                "--text <text> [--depends-on <opId>[,<opId>...]] [--cite-source <text> [--cite-locator <text>]] [--json]",
            }),
        new CliVerbDescriptor(
            "Commands", "add-delete-lexeme-form", "add-delete-lexeme-form",
            new[] { "add-delete-lexeme-form --project <fwdata> --draft <name> --target <canonicalId> [--json]" }),
        new CliVerbDescriptor(
            "Commands", "compose-author-lexeme-form", "compose-author-lexeme-form",
            new[]
            {
                "compose-author-lexeme-form --draft <name> --project <fwdata> --intent " +
                "'{\"entry\":...,\"morphType\":...,\"ws\":...,\"text\":...}' [--json]",
            }),
        new CliVerbDescriptor(
            "Commands", "compose-author-feature-structure", "compose-author-feature-structure",
            new[]
            {
                "compose-author-feature-structure --draft <name> --project <fwdata> --intent '{\"msa\":...}' [--json]",
            }),
        new CliVerbDescriptor("Commands", "compose-author-phoneme", "compose-author-phoneme",
            new[] { "compose-author-phoneme --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }),
        new CliVerbDescriptor("Commands", "compose-author-natural-class", "compose-author-natural-class",
            new[] { "compose-author-natural-class --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }),
        new CliVerbDescriptor("Commands", "compose-author-environment", "compose-author-environment",
            new[] { "compose-author-environment --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }),
        new CliVerbDescriptor("Commands", "compose-author-phonological-rule", "compose-author-phonological-rule",
            new[] { "compose-author-phonological-rule --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }),
        new CliVerbDescriptor("Commands", "compose-author-metathesis-rule", "compose-author-metathesis-rule",
            new[] { "compose-author-metathesis-rule --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }),
        new CliVerbDescriptor("Commands", "compose-author-part-of-speech", "compose-author-part-of-speech",
            new[] { "compose-author-part-of-speech --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }),
        new CliVerbDescriptor("Commands", "compose-author-inflection-feature", "compose-author-inflection-feature",
            new[] { "compose-author-inflection-feature --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }),
        new CliVerbDescriptor("Commands", "compose-author-inflection-class", "compose-author-inflection-class",
            new[] { "compose-author-inflection-class --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }),
        new CliVerbDescriptor("Commands", "compose-author-stem-name", "compose-author-stem-name",
            new[] { "compose-author-stem-name --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }),
        new CliVerbDescriptor("Commands", "compose-author-lexical-entry", "compose-author-lexical-entry",
            new[] { "compose-author-lexical-entry --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }),
        new CliVerbDescriptor("Commands", "compose-author-alternate-form", "compose-author-alternate-form",
            new[] { "compose-author-alternate-form --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }),
        new CliVerbDescriptor("Commands", "compose-author-affix-slot", "compose-author-affix-slot",
            new[] { "compose-author-affix-slot --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }),
        new CliVerbDescriptor("Commands", "compose-author-affix-template", "compose-author-affix-template",
            new[] { "compose-author-affix-template --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }),
        new CliVerbDescriptor("Commands", "compose-edit-adhoc-prohibition", "compose-edit-adhoc-prohibition",
            new[] { "compose-edit-adhoc-prohibition --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }),
        new CliVerbDescriptor("Commands", "compose-edit-affix-slot", "compose-edit-affix-slot",
            new[] { "compose-edit-affix-slot --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }),
        new CliVerbDescriptor("Commands", "compose-edit-affix-template", "compose-edit-affix-template",
            new[] { "compose-edit-affix-template --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }),
        new CliVerbDescriptor("Commands", "compose-edit-inflectional-affix", "compose-edit-inflectional-affix",
            new[] { "compose-edit-inflectional-affix --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }),
        new CliVerbDescriptor("Commands", "compose-edit-allomorph-condition", "compose-edit-allomorph-condition",
            new[] { "compose-edit-allomorph-condition --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }),
        new CliVerbDescriptor("Commands", "compose-edit-natural-class", "compose-edit-natural-class",
            new[] { "compose-edit-natural-class --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }),
        new CliVerbDescriptor("Commands", "compose-relink-natural-class", "compose-relink-natural-class",
            new[] { "compose-relink-natural-class --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }),
        new CliVerbDescriptor("Commands", "compose-author-text", "compose-author-text",
            new[] { "compose-author-text --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }),
        new CliVerbDescriptor("Commands", "compose-edit-analysis-decision", "compose-edit-analysis-decision",
            new[] { "compose-edit-analysis-decision --draft <name> --project <fwdata> (--intent '<closed intent JSON>' | --changes-tsv <file>) [--json]" }),
        new CliVerbDescriptor("Commands", "order-allomorphs", "order-allomorphs",
            new[] { "order-allomorphs --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]" }),
        new CliVerbDescriptor("Commands", "compose-batch", "compose-batch",
            new[] { "compose-batch --draft <name> --project <fwdata> --intents <file.json> [--validate] [--json]" }),
        new CliVerbDescriptor("Commands", "compose", "compose",
            new[] { "compose --draft <name> --project <fwdata> --steps '<json array>' [--remove <id>[,<id>...]] [--json]" }),
        new CliVerbDescriptor(
            "Commands", "promote-gloss", "promote-gloss",
            new[]
            {
                "promote-gloss --project <fwdata> --draft <name> --target <canonicalId> --ws <wsTag> " +
                "--text <text> --corpus <corpusId> [--document <docId>] [--json]",
            }),
        new CliVerbDescriptor(
            "Commands", "label", "label", new[] { "label --project <fwdata> --draft <name> <text> [--json]" }),
        new CliVerbDescriptor(
            "Commands", "finalize", "finalize", new[] { "finalize --project <fwdata> --draft <name> [--json]" }),
        new CliVerbDescriptor(
            "Commands", "discard-draft", "discard-draft",
            new[] { "discard-draft --project <fwdata> --draft <name> [--revision <r>] [--json]" }),
        new CliVerbDescriptor(
            "Commands", "discard-empty-drafts", "discard-empty-drafts",
            new[] { "discard-empty-drafts --project <fwdata> [--prefix <text>] [--json]" }),
        new CliVerbDescriptor(
            "Commands", "duplicate", "duplicate",
            new[] { "duplicate --project <fwdata> --draft <newName> <proposalId> [--json]" }),
        new CliVerbDescriptor(
            "Commands", "remove-operations", "remove-operations",
            new[]
            {
                "remove-operations --project <fwdata> --draft <name> <operationId> [<operationId>...] " +
                "[--force] [--json]",
            }),
        new CliVerbDescriptor(
            "Commands", "split", "split",
            new[]
            {
                "split --project <fwdata> <proposalId> <draftName>=<opId>[,<opId>...] " +
                "[<draftName>=<opId>[,<opId>...] ...] [--force] [--json]",
            }),
        new CliVerbDescriptor(
            "Commands", "defer", "defer", new[] { "defer --project <fwdata> <proposalId> [--json]" }),
        new CliVerbDescriptor(
            "Commands", "undefer", "undefer", new[] { "undefer --project <fwdata> <proposalId> [--json]" }),
        new CliVerbDescriptor(
            "Commands", "supersede", "supersede",
            new[] { "supersede --project <fwdata> <proposalId> <supersededByProposalId> [--json]" }),
        new CliVerbDescriptor(
            "Commands", "show", "show", new[] { "show --project <fwdata> <proposalId|draftName> [--current | --records [--sort path|kind|batch-edges] [--refused]] [--limit <1-200>] [--cursor <c>] [--json]", "show --project <fwdata> <proposalId|draftName> [--current] --out <file> [--force] [--json]", "show --project <fwdata> <proposalId|draftName> --select intents [--out <file> [--force]] [--json]" }),
        new CliVerbDescriptor(
            "Commands", "preflight", "preflight",
            new[] { "preflight --project <fwdata> <proposalId> [--json]" }),
        new CliVerbDescriptor(
            "Commands", "dry-run", "dry-run",
            new[] { "dry-run --project <fwdata> <proposalId> [--wait] [--json]" }),
        new CliVerbDescriptor(
            "Commands", "dry-run", "dry-run --wait",
            new[] { "dry-run --project <fwdata> <proposalId> --wait [--wait-terminal] [--wait-timeout-ms <ms>] [--no-background] [--effects] [--json]" }),
        new CliVerbDescriptor(
            "Commands", "trial", "trial",
            new[] { "trial --project <fwdata> <proposalId> [--scope <name>] [--words <file>|--all-words] [--touched|--no-touched] [--siblings [--corpus-types <file>] [--siblings-max <n>] [--siblings-pattern <regex>]|--no-siblings] [--no-base-sample] [--review-set <ids>|none] [--wait [--wait-terminal] [--wait-timeout-ms <ms>] [--no-background] [--expect-loss <file>] [--expect-gold-doubled <file>] [--expect-capped <file>] [--expect-gain <file>] [--cost-top <n>] [--verbose]] [--json]" }),
        new CliVerbDescriptor(
            "Commands", "trial", "trial --wait",
            new[]
            {
                "trial --project <fwdata> <proposalId> [--scope <name>] [--words <file>|--all-words] [--touched|--no-touched] [--siblings [--corpus-types <file>] [--siblings-max <n>] [--siblings-pattern <regex>]|--no-siblings] [--no-base-sample] --wait " +
                "[--wait-terminal] [--wait-timeout-ms <ms>] [--no-background] [--expect-loss <file>] [--expect-gold-doubled <file>] [--expect-capped <file>] [--expect-gain <file>] [--cost-top <n>] [--verbose] [--json]",
            }),
        new CliVerbDescriptor(
            "Commands", "trial", "trial --pending",
            new[]
            {
                "trial --pending --project <fwdata> [--draft <id>] [--revision <r>] --words <w,…> " +
                "--wait [--wait-terminal] [--wait-timeout-ms <ms>] [--before-correctness <assessmentId>] [--json]",
            }),
        new CliVerbDescriptor(
            "Commands", "apply", "apply --all-pending",
            new[] { "apply --all-pending --project <fwdata> [--revision <r>] [--autonomous] [--message <text>] [--note] [--lock-wait-timeout-ms <ms>] [--no-background] [--effects] [--json]" }),
        new CliVerbDescriptor("Commands", "log", "log", new[] { "log --project <fwdata> [--limit <n>] [--cursor <cursor>] [--out <file> [--force]] [--json]" }),
        new CliVerbDescriptor("Commands", "citations", "citations",
            new[] { "citations --project <fwdata> [--uncited] [--limit <n>] [--cursor <cursor>] [--out <file> [--force]] [--json]" }),
        new CliVerbDescriptor("Commands", "evidence show", "evidence show",
            new[] { "evidence show <subject> --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Commands", "evidence list", "evidence list",
            new[] { "evidence list --project <fwdata> [--tier <tier>] [--cursor <c>] [--limit <n>] [--json]" }),
        new CliVerbDescriptor("Commands", "evidence export", "evidence export",
            new[] { "evidence export --project <fwdata> [--out <path.json>] [--tier <tier>] [--limit <1-500>] [--json]" }),

        new CliVerbDescriptor(
            "Commands", "id", "id convert",
            new[] { "id convert <id>... [--json]" }),

        new CliVerbDescriptor(
            "Configuration", "config", "config show",
            new[] { "Usage: motif config show --project <fwdata> [--json]" }),

        new CliVerbDescriptor(
            "Reports", "report", "report",
            new[]
            {
                "Usage: motif report --project <fwdata> --assessment <assessmentId> --kind <kind> " +
                "[--word <w>] [--text <t>] [--out <file> [--force]] [--json] OR motif report --list-kinds [--json]",
            }),
        new CliVerbDescriptor("Reports", "report", "report --list-kinds", NoUsage),
        new CliVerbDescriptor("Reports", "coverage", "coverage",
            new[] { "coverage --project <fwdata> --ledger <tsv> --sidecar <json> --frequency <file> [--frequency-format tsv|tsv-header|json] " +
                "[--audit-dir <dir>] [--protected <file>] [--limit <1-200>] [--tokens] [--out <file> [--force]] [--json]" }),
        new CliVerbDescriptor("Reports", "parsimony", "parsimony",
            new[] { "parsimony --project <fwdata> [--measure <measure-id>|all] [--group grammar|text|all] " +
                "[--evidence-scope default-selection|project-approved] [--assessment <ParseTime-id> ...] [--json]" }),
        new CliVerbDescriptor("Reports", "parsimony", "parsimony --wait",
            new[] { "parsimony --project <fwdata> [--measure <measure-id>] --wait " +
                "[--evidence-scope default-selection|project-approved] [--assessment <ParseTime-id> ...] " +
                "[--wait-timeout-ms <ms>] [--json]" }),
        new CliVerbDescriptor("Reports", "parsimony", "parsimony --measure all --wait",
            new[] { "parsimony --project <fwdata> --measure all --wait " +
                "[--evidence-scope default-selection|project-approved] [--assessment <ParseTime-id> ...] " +
                "[--wait-timeout-ms <ms>] [--trend <tsv>] [--json]" }),
        new CliVerbDescriptor("Reports", "parsimony", "parsimony --rule-attempts",
            new[] { "parsimony --project <fwdata> --rule-attempts --plan <intents.json> [--json]" }),
        new CliVerbDescriptor("Reports", "parsimony", "parsimony --group",
            new[] { "parsimony --project <fwdata> --group grammar|text|all [--measure <measure-id>] " +
                "[--assessment <ParseTime-id> ...] [--wait-timeout-ms <ms>] [--json]" }),
        new CliVerbDescriptor("Reports", "parsimony", "parsimony --dry-run",
            new[] { "parsimony --project <fwdata> --dry-run <job-id> [--measure <measure-id>] " +
                "[--evidence-scope project-approved|default-selection] [--assessment <ParseTime-id> ...] [--json]" }),
        new CliVerbDescriptor("Reports", "parsimony", "parsimony --dry-run --wait",
            new[] { "parsimony --project <fwdata> --dry-run <job-id> --wait [--measure <measure-id>] " +
                "[--evidence-scope project-approved|default-selection] [--assessment <ParseTime-id> ...] " +
                "[--wait-timeout-ms <ms>] [--json]" }),
        new CliVerbDescriptor("Reports", "parsimony", "parsimony status",
            new[] { "parsimony status --project <fwdata> --proposal <id> [--json]" }),
        new CliVerbDescriptor("Reports", "parsimony", "parsimony show",
            new[] { "parsimony show --project <fwdata> <reportId> [--out <file> [--force]] [--json]" }),
        new CliVerbDescriptor("Reports", "parsimony", "parsimony latest",
            new[] { "parsimony latest --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Reports", "parsimony", "parsimony measures",
            new[] { "parsimony measures --project <fwdata> [--limit <n>] [--cursor <cursor>] [--out <file> [--force]] [--json]" }),
        new CliVerbDescriptor("Reports", "parsimony", "parsimony expectations",
            new[] { "parsimony expectations --project <fwdata> [--limit <n>] [--cursor <cursor>] [--out <file> [--force]] [--json]" }),
        new CliVerbDescriptor("Reports", "parsimony", "parsimony record-types",
            new[] { "parsimony record-types --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Reports", "parsimony", "parsimony dispose",
            new[] { "parsimony dispose --project <fwdata> --report <reportId> --finding <findingId> " +
                "--disposition keep|fix|ask|defer --record-type <portableId> --draft <name> " +
                "[--reason <text>] [--question <text>] [--json]" }),
        new CliVerbDescriptor("Reports", "parsimony", "parsimony revise",
            new[] { "parsimony revise <recordId> --project <fwdata> --draft <name> " +
                "--expected-heads '<revisionId and contentDigest JSON array>' --disposition keep|fix|ask|defer " +
                "[--reason <text> | --clear-reason] [--question <text>] [--json]" }),
        new CliVerbDescriptor("Reports", "parsimony", "parsimony retract",
            new[] { "parsimony retract <recordId> --project <fwdata> --draft <name> " +
                "--expected-heads '<revisionId and contentDigest JSON array>' [--json]" }),
        new CliVerbDescriptor("Reports", "parsimony", "parsimony negative confirm",
            new[] { "parsimony negative confirm --project <fwdata> --draft <name> --intent '<closed intent JSON>' " +
                "--confirm \"I confirm this form or reading is forbidden in the stated context.\" [--json]" }),
        new CliVerbDescriptor("Reports", "parsimony", "parsimony negative retract",
            new[] { "parsimony negative retract --project <fwdata> --draft <name> --intent '<closed retraction JSON>' " +
                "--confirm \"I confirm this reviewed negative should be withdrawn.\" [--json]" }),
        new CliVerbDescriptor("Reports", "parsimony", "parsimony view",
            new[] { "parsimony view <view-code> --project <fwdata> --bundle <id> " +
                "[--object-id <guid> | --category-id <guid> | --statement-kind environment|natural-class] " +
                "[--scope project-approved|default-selection] [--case-key <key>] [--report <id>] " +
                "[--measure-id <id>] [--disposition keep|defer|fix|ask] [--state <state>] [--search <text>] " +
                "[--subject-key <key>] [--cursor <cursor>] [--limit <n>] [--json]" }),
        new CliVerbDescriptor("Reports", "parsimony", "parsimony retirement-review",
            new[] { "parsimony retirement-review <draft-id> --project <fwdata> [--json]" }),

        new CliVerbDescriptor(
            "Comparison", "compare", "compare",
            new[] { "Usage: motif compare --project <fwdata> --from <assessmentId> --to <assessmentId> [--json]" }),

        new CliVerbDescriptor(
            "Baseline", "baseline", "baseline capture",
            new[] { "baseline capture --project <fwdata> [--no-background] [--json]" }),

        new CliVerbDescriptor(
            "Assess", "assess", "assess",
            new[]
            {
                "assess <project> [--texts <guid,guid>] [--all-wordforms] [--words <file>] " +
                "[--retry-failed] [--retry-work-over <parser-work>] [--retry-source-assessment <id>] " +
                "[--replaces <assessment-id>] [--full-object-timing] " +
                "[--collect <name>[,<name>...]] [--time-limit-ms <ms>] [--parser-work-limit <work|unbounded>] [--max-seconds <seconds>] [--summary [--cursor <c>] [--limit <n>]] [--no-background] [--json]",
                "The default per-word limit is 20,000,000 parser work.",
                "--all-wordforms measures the project's wordform inventory, the same words trial --all-words measures: every wordform with a vernacular spelling, whether or not a Text uses it. A Trial without --all-words measures its listed words plus the configured review word sets, so its count can differ from the inventory. Both report their population (name, count, source); a long inventory run is bounded by --max-seconds.",
                "--collect names the collectors for this run and wins over the project's .motif.toml collect, which wins over the built-in default; ParseTime is always collected.",
                "Reaching the parser work limit is a stop at the work limit, the same on every computer. --time-limit-ms is the per-word limit (per-word-limit-ms in .motif.toml, perWordLimitMs in stored selections), only a safety net, in milliseconds on this computer; --max-seconds is the whole run's time budget.",
            }),

        new CliVerbDescriptor(
            "Assess", "stats", "stats",
            new[] { "stats <project> [--assessment <id>] [--proposal <id>] [--json] [-- <pangloss stats options>]" }),

        new CliVerbDescriptor(
            "Project", "selection", "selection show",
            new[] { "selection show --project <fwdata> [--json]" }),
        new CliVerbDescriptor(
            "Project", "selection", "selection regression show",
            new[] { "selection regression show --project <fwdata> [--state active|dormant] [--history [<word>]] [--objects] [--json]" }),
        new CliVerbDescriptor(
            "Project", "selection", "selection regression add",
            new[] { "selection regression add <word>... --project <fwdata> --reason <why> [--raise-limit <n>] [--set-aside <word>,<word>...] [--by <name>] [--json]" }),
        new CliVerbDescriptor(
            "Project", "selection", "selection regression set-aside",
            new[] { "selection regression set-aside <word>... --project <fwdata> --reason <why> [--by <name>] [--json]" }),
        new CliVerbDescriptor(
            "Project", "selection", "selection regression restore",
            new[] { "selection regression restore <word>... --project <fwdata> [--raise-limit <n>] [--set-aside <word>,<word>...] [--by <name>] [--json]" }),
        new CliVerbDescriptor(
            "Project", "selection", "selection regression remove",
            new[] { "selection regression remove <word>... --project <fwdata> --reason <why> [--by <name>] [--json]" }),
        new CliVerbDescriptor(
            "Project", "selection", "selection regression limit",
            new[] { "selection regression limit --project <fwdata> [--set <n> --reason <why>] [--by <name>] [--json]" }),
        new CliVerbDescriptor(
            "Project", "selection", "selection set-default",
            new[]
            {
                "selection set-default --project <fwdata> --name <name> [--texts <guid,guid>] [--exclude-texts <guid,guid>] " +
                "[--add-words <word,word> | --words-file <path>] [--time-mode estimated|explicit] [--time-limit-ms <ms>] " +
                "[--parser-work-limit <work|none>] [--expected-revision <revision>] [--json]",
            }),
        new CliVerbDescriptor(
            "Project", "selection", "selection set-parsimony",
            new[]
            {
                "selection set-parsimony --project <fwdata> --name <name> [--texts <guid,guid>] [--json]",
                "Without --texts the name must already be a saved Selection. The Default Selection is not changed.",
            }),
        new CliVerbDescriptor(
            "Project", "selection", "selection set-limits",
            new[]
            {
                "selection set-limits --project <fwdata> --name <name> --expected-revision <revision> " +
                "[--time-mode estimated|explicit] [--time-limit-ms <ms>] [--parser-work-limit <work|none>] [--json]",
            }),
        new CliVerbDescriptor(
            "Project", "texts", "texts list",
            new[] { "texts list --project <fwdata> [--json]" }),
        new CliVerbDescriptor(
            "Project", "setup", "setup skip",
            new[] { "setup skip --project <fwdata> [--json]" }),
        new CliVerbDescriptor(
            "Project", "store", "store relocate",
            new[] { "store relocate --project <fwdata> --confirm \"" + SIL.Motif.Commands.StoreRelocateCommand.ConfirmationPhrase + "\" [--match-by-name] [--json]" }),
        new CliVerbDescriptor(
            "Project", "store", "store prune",
            new[] { "store prune --project <fwdata> [--json]" }),
        new CliVerbDescriptor(
            "Project", "store", "store artifacts",
            new[] { "store artifacts --root <worker-root> --stores <stores.json> --json" }),
        new CliVerbDescriptor(
            "Project", "word", "word read-state",
            new[]
            {
                "word read-state --project <fwdata> --text <textId> [--read | --unread] " +
                "[--occurrences <paragraphId>/<segmentId>/<wordIndex>[,...]] " +
                "[--expected-context <json>] [--json]",
                "With no action flag, it reads state; without occurrence anchors, an action applies to every word in the Text.",
            }),
        new CliVerbDescriptor(
            "Project", "overview", "overview",
            new[] { "overview --project <fwdata> [--proposal <id>] [--json]" }),
        new CliVerbDescriptor("Commands", "group", "group",
            new[] { "group <suffix|prefix> --project <fwdata> (--ending <text> | --start <text> | --pattern <regex>) [--parse-state parsed|unparsed|approved|all] [--limit <1-200>] [--cursor <c>] [--min-stem <N>] [--fold <set>] [--as-of baseline|<proposalId>] [--format table|json] [--json]" }),
        new CliVerbDescriptor("Commands", "workset", "workset build",
            new[] { "workset build --project <fwdata> --hypothesis <H-n> [--max <1-5000>] [--sanity <0-1000>] [--seed <n>] [--out <words.tsv>] [--json]" }),
        new CliVerbDescriptor("Commands", "proposal trial", "proposal trial",
            new[] { "proposal trial --project <fwdata> <proposalId> [--job <id>|--report <id>] [--limit <1-200>] [--json]",
                "proposal trial --project <fwdata> <proposalId> --latest [--json]",
                "proposal trial --project <fwdata> <proposalId> [--job <id>|--report <id>] --out <file.jsonl> [--force] [--select report|rows|report,rows] [--expect-retired <file>] [--expect-added <file>] [--max-doubled <n>] [--max-doubled-frac <0-1>] [--expect-gold-doubled <file>] [--keep-case] [--write-receipt <file>] [--json]",
                "proposal trial --project <fwdata> <proposalId> [--job <id>|--report <id>] (--expect-retired <file> | --expect-added <file> | --max-doubled <n> | --max-doubled-frac <0-1> | --expect-gold-doubled <file>)... [--keep-case] [--write-receipt <file>] [--json]",
                "proposal trial --project <fwdata> <proposalId> [--job <id>|--report <id>] --refresh-report [--expect-loss <file>] [--expect-declared-sets <digest>] [--out <file.jsonl> [--select report|rows|report,rows]] [--json]" }),
        new CliVerbDescriptor(
            "Project", "warnings", "warnings",
            new[] { "warnings --project <fwdata> [--proposal <id>] [--kind <code>] [--left-out] [--limit <1-200>] [--cursor <c>] [--out <file> [--force]] [--json]" }),
        new CliVerbDescriptor(
            "Project", "difference", "difference produce",
            new[] { "difference produce --project <fwdata> --proposal <id> --text <guid> [--job <id>] [--reference human|source-validated] [--limit <n>] [--cursor <cursor>] [--word <word> | --saved] [--json]" }),
        new CliVerbDescriptor(
            "Project", "grammar", "grammar check",
            new[] { "grammar check --project <fwdata> [--stored-analyses budget|all|off] [--limit <1-200>] [--cursor <c>] [--out <file> [--force]] [--json]" }),
        new CliVerbDescriptor(
            "Project", "query", "query timing",
            new[]
            {
                "query timing --project <fwdata> [--assessment <id>] [--proposal <id>] [--words <set>] [--word <word,word>] " +
                "[--by kind|rule] [--rule <kind>:<key>] [--structural | --local --scope <scope>] [--top N] [--out <file> [--force]] [--json]",
            }),
        new CliVerbDescriptor(
            "Project", "activity", "activity",
            new[] { "activity --log <file.jsonl|folder> [--json]" }),

        new CliVerbDescriptor(
            "Trace", "explain", "explain",
            new[]
            {
                "explain --word <word> --project <fwdata> [--at <baseline|proposal-id>] [--max-paths <1-64>] [--show paths|steps|forms|work] [--out <file> [--force]] [--cursor <c> [--limit <n>]] [--json|--format md]",
                "explain --word <word> --expect <morphs> [--expect <morphs> ...] --project <fwdata> [--at <baseline|proposal-id>] [--json]",
                "explain --word <word> --at <proposal-id> --vs baseline --project <fwdata> [--max-paths <1-64>] [--json]",
                "explain --morpheme <root> [--with <morpheme> ...] --project <fwdata> [--at <baseline|proposal-id>] [--timeout-ms <n>] [--max-work <n>] [--json|--format md]",
                "explain --batch <rows.jsonl> --project <fwdata> --out <rows-out.jsonl> [--at <baseline|proposal-id>] [--timeout-ms <n>] [--max-work <n>] [--force] [--json]",
                "explain --load <trace.json> [--json]",
                "Why the parser did what it did for one word or one morpheme. --word alone shows where each candidate path stopped (paths),",
                "its full trace of attempts (--show steps), the forms generated from each analysis (--show forms) or the grammar objects that spent its parser work (--show work); with --expect it asks why the",
                "word did not parse as those morphs; with --at <proposal> --vs baseline it says why the Proposal lost Readings. --morpheme generates every",
                "form for a root, alone or with --with morphemes; --batch does so for many rows into --out; --load reads a saved trace.",
                "JSON answers stop at 8 KB with counts whole and a nextCursor for the rest; --out writes everything. A project whose parser is busy",
                "makes the call wait its turn, then refuse parse.already-running with the call to repeat.",
            }),

        new CliVerbDescriptor(
            "Trace", "forms", "forms transduce",
            new[]
            {
                "forms transduce --from <ws> --to <ws> (--converter <icu-id> | --converter-rules <file>) [--kinds lexeme,allomorph,phoneme-code,wordform] --project <fwdata> [--overwrite] [--write --draft <name> [--guide <GDR-n>[,<GDR-n>...]]] [--json]",
                "Fills the --to writing system's forms from the --from forms with an ICU transliterator such as Tamil-Latin, once, as FieldWorks' Bulk Edit,",
                "Transduce does (--converter-rules takes a file of custom ICU transform rules; --kinds limits which kinds convert, so phoneme codes can take their own rules in a second pass): lexeme forms, allomorphs, phoneme codes and wordforms. Without --write it only counts what it would fill, skip (the target already",
                "holds text, kept unless --overwrite, or already equals the result) and fail (the converter gave nothing). --write stages the writes in the Draft; a person Applies.",
                "Alone, `--print-example tamil-words` (or `tamil-codes`) prints that shipped example rules file to stdout and reads no project.",
            }),


        new CliVerbDescriptor(
            "Corpus", "add-document", "add-document",
            new[]
            {
                "add-document --project <fwdata> --corpus <id> --doc <id> --source <file-or-url> " +
                "[--title <text>] [--licence <text>] [--may-derive true|false] [--may-redistribute true|false] [--may-use-commercially true|false] [--requires-attribution true|false] [--licence-basis <text>] [--json]",
            }),
        new CliVerbDescriptor("Corpus", "corpus-paste", "corpus-paste",
            new[] { "corpus-paste --project <fwdata> --corpus <id> --doc <id> --title <title> --text <text> [--licence <text>] [--may-derive true|false] [--may-redistribute true|false] [--may-use-commercially true|false] [--requires-attribution true|false] [--licence-basis <text>] [--json]" }),
        new CliVerbDescriptor("Corpus", "corpus-reindex", "corpus-reindex",
            new[] { "corpus-reindex --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Corpus", "corpus-open", "corpus-open",
            new[] { "corpus-open --project <fwdata> --corpus <id> --doc <id> [--json]" }),
        new CliVerbDescriptor("Corpus", "corpus-range", "corpus-range",
            new[] { "corpus-range --project <fwdata> --corpus <id> --doc <id> --sha256 <hash> --offset <bytes> --length <bytes> [--json]" }),

        new CliVerbDescriptor(
            "Jobs", "jobs", "jobs wait", new[] { "jobs wait <jobId> --project <fwdata> [--wait-terminal] [--wait-timeout-ms <ms>] [--json]" }),
        new CliVerbDescriptor(
            "Jobs", "jobs", "jobs show", new[] { "jobs show <jobId> --project <fwdata> [--json]" }),
        new CliVerbDescriptor(
            "Jobs", "jobs", "jobs assessments",
            new[] { "jobs assessments <jobId> --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Jobs", "jobs", "jobs list", new[] { "jobs list [--all] [--json]" }),
        new CliVerbDescriptor(
            "Jobs", "worker", "worker stop", new[] { "worker stop [--project <fwdata>] [--json]" }),
        new CliVerbDescriptor(
            "Jobs", "jobs", "jobs cancel", new[] { "jobs cancel <jobId> --project <fwdata> [--json]" }),
        new CliVerbDescriptor(
            "Jobs", "jobs", "jobs requeue", new[] { "jobs requeue <jobId> --project <fwdata> [--json]" }),
        new CliVerbDescriptor(
            "Jobs", "jobs", "jobs move",
            new[]
            {
                "motif jobs move <jobId> --project <fwdata> (--before <jobId> | --to-top | --to-bottom) " +
                "[--json]",
            }),
        new CliVerbDescriptor(
            "Commands", "proposals", "proposals",
            new[] { "proposals --project <fwdata> [--include-set-aside | --status <status> | --applied [--composer <verb>]] [--label <label>] [--limit <1-200>] [--cursor <c>] [--out <file> [--force]] [--json]" }),
        new CliVerbDescriptor("Commands", "delete", "delete --proposal",
            new[] { "delete --proposal <id> --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Commands", "reject", "reject --proposal",
            new[] { "reject --proposal <id> --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Commands", "reopen", "reopen --proposal",
            new[] { "reopen --proposal <id> --project <fwdata> [--draft <name>] [--json]" }),
        new CliVerbDescriptor("Commands", "withdraw", "withdraw",
            new[] { "withdraw --proposal <id> --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Commands", "proposal", "proposal review",
            new[] { "proposal review --project <fwdata> [--proposal <id>] [--json]" }),
        new CliVerbDescriptor("Commands", "proposal", "proposal rationale",
            new[] { "proposal rationale <proposalId> --project <fwdata> (--text <markdown> | --file <path>) [--author <label>] [--person <name>] [--json]" }),
        new CliVerbDescriptor("Commands", "proposal", "proposal comment add",
            new[]
            {
                "proposal comment add <proposalId> --project <fwdata> (--text <markdown> | --file <path>) " +
                "[--author <label>] [--person <name>] [--json]",
            }),
        new CliVerbDescriptor("Commands", "proposal", "proposal comment edit",
            new[]
            {
                "proposal comment edit <proposalId> <commentId> --project <fwdata> (--text <markdown> | --file <path>) [--json]",
            }),
        new CliVerbDescriptor("Commands", "proposal", "proposal comment delete",
            new[] { "proposal comment delete <proposalId> <commentId> --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Commands", "proposal", "proposal picture add",
            new[] { "proposal picture add <proposalId> --project <fwdata> --file <webp-png-jpeg-gif-or-bmp> [--comment <commentId>] [--caption <text>] [--json]" }),
        new CliVerbDescriptor("Commands", "proposal", "proposal picture remove",
            new[] { "proposal picture remove <proposalId> <pictureId> --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Commands", "proposal", "proposal picture show",
            new[] { "proposal picture show <proposalId> [<pictureId> --out <path>] --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Commands", "list", "list requests",
            new[] { "list requests --project <fwdata> [--status open|answered] [--cursor <c>] [--limit <n>] [--json]" }),
        new CliVerbDescriptor("Commands", "backlog", "backlog add",
            new[] {
                "backlog add --project <fwdata> --title <text> [--intent <text>] [--parent <BI-n> [--at <n>]] [--scope <text>] [--word-set <id>] [--words <w,...>] [--effect gain|change|lose] [--rung <n>] [--guide <GDR-n>] [--label <l,...>] [--blocked-by <BI-n|ref,...>] [--cite <text>] [--question] [--json]" }),
        new CliVerbDescriptor("Commands", "backlog", "backlog list",
            new[] {
                "backlog list --project <fwdata> [--open | --closed] [--outcome done|answered|dropped] [--question] [--needs-decision [<role>]] [--stage draft|proposed] [--label <l>] [--parent <BI-n>] [--blocked] [--blocked-by <BI-n|ref>] [--found-during <BI-n|proposal>] [--cursor <c>] [--limit <n>] [--json]" }),
        new CliVerbDescriptor("Commands", "backlog", "backlog show",
            new[] {
                "backlog show <BI-n> --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Commands", "backlog", "backlog edit",
            new[] {
                "backlog edit <BI-n> --project <fwdata> [--title <text>] [--intent <text>] [--scope <text>] [--parent <BI-n> | --no-parent] [--at <n>] [--rung <n>] [--guide <GDR-n>] [--json]" }),
        new CliVerbDescriptor("Commands", "backlog", "backlog close",
            new[] {
                "backlog close <BI-n> --project <fwdata> (--done | --answer <text> [--guide <GDR-n>] | --drop <reason> [--superseded-by <BI-n> | --merged-into <BI-n>] [--cascade]) [--json]" }),
        new CliVerbDescriptor("Commands", "backlog", "backlog label add",
            new[] {
                "backlog label add <BI-n> <label>[,<label>...] --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Commands", "backlog", "backlog label remove",
            new[] {
                "backlog label remove <BI-n> <label>[,<label>...] --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Commands", "backlog", "backlog label define",
            new[] {
                "backlog label define <label> --description <text> --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Commands", "backlog", "backlog label list",
            new[] {
                "backlog label list --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Commands", "backlog", "backlog link",
            new[] {
                "backlog link <BI-n> --project <fwdata> (--blocked-by <BI-n|ref> | --found-during <BI-n|proposal|ref> | --follow-up-of <BI-n> | --resolved-by <proposal> | --guide <GDR-n> | --needs-decision <role> --ask <question>) [--json]" }),
        new CliVerbDescriptor("Commands", "backlog", "backlog unlink",
            new[] {
                "backlog unlink <BI-n> --project <fwdata> (--blocked-by <ref> | --found-during <ref> | --follow-up-of <BI-n> | --resolved-by <proposal> | --guide <GDR-n> | --needs-decision [<role>] [--answer <text>]) [--json]" }),
        new CliVerbDescriptor("Commands", "backlog", "backlog export",
            new[] {
                "backlog export --project <fwdata> [--out <items.jsonl> [--force]] [--json]" }),
        new CliVerbDescriptor("Commands", "backlog", "backlog import",
            new[] {
                "backlog import --project <fwdata> --file <items.jsonl> [--json]" }),
        new CliVerbDescriptor("Commands", "hypothesis", "hypothesis add",
            new[] { "hypothesis add --project <fwdata> --file <hypothesis.json> [--json]" }),
        new CliVerbDescriptor("Commands", "hypothesis", "hypothesis test",
            new[]
            {
                "hypothesis test <H-n> --project <fwdata> --file <control.json|scorer.json> [--command <text>] [--json]",
                "hypothesis test <H-n> --project <fwdata> --non-words letter-swap[:N] [--file <trial.json>] [--command <text>] [--json]",
            }),
        new CliVerbDescriptor("Commands", "hypothesis", "hypothesis decide",
            new[]
            {
                "hypothesis decide <H-n> --project <fwdata> --status passed|failed|superseded --decision <text> " +
                "[--superseded-by <H-n>] [--supersedes <H-n,...>] [--json]",
            }),
        new CliVerbDescriptor("Commands", "hypothesis", "hypothesis link",
            new[]
            {
                "hypothesis link <H-n> --project <fwdata> [--proposal <id,...>] [--guide <GDR-n> --guide-section <text> | --guide-none <reason>] [--json]",
            }),
        new CliVerbDescriptor("Commands", "hypothesis", "hypothesis grade",
            new[]
            {
                "hypothesis grade <H-n> --project <fwdata> [--sealed-verdict match|mismatch] [--verdict-source <text>] " +
                "[--word-questions <n>] [--objects-before <n>] [--types-before <n>] [--objects-after <n>] [--types-after <n>] " +
                "[--agent-hours <x>] [--alternative-hours <x>] [--json]",
            }),
        new CliVerbDescriptor("Commands", "hypothesis", "hypothesis answer",
            new[] { "hypothesis answer <H-n> --project <fwdata> --question <n> --answer <text> [--json]" }),
        new CliVerbDescriptor("Commands", "hypothesis", "hypothesis neighbours",
            new[] { "hypothesis neighbours --project <fwdata> --change <x>:<y> [--environment <text>] [--host-class <text>] [--slot <text>] [--limit <n>] [--cursor <cursor>] [--out <file> [--force]] [--json]" }),
        new CliVerbDescriptor("Commands", "hypothesis", "hypothesis report",
            new[] { "hypothesis report --project <fwdata> --kind decisions|questions [--out <file> [--force]] [--json]" }),
        new CliVerbDescriptor("Commands", "list", "list hypotheses",
            new[] { "list hypotheses --project <fwdata> [--id <H-n> | --status proposed|passed|failed|superseded] [--cursor <c>] [--limit <n>] [--json]" }),
        new CliVerbDescriptor("Commands", "wordform", "wordform dispose",
            new[] { "wordform dispose <form>... --project <fwdata> --as name|loan|other-language|abbreviation|numeral|non-word|misspelling " +
                "--evidence <text> [--intended <form>] [--replace] [--by <name>] [--json]" }),
        new CliVerbDescriptor("Commands", "wordform", "wordform dispose --from-file",
            new[] { "wordform dispose --from-file <path> --project <fwdata> [--format tsv|jsonl|ledger|json] [--replace] [--dry-run] " +
                "[--by <name>] [--json]" }),
        new CliVerbDescriptor("Commands", "wordform", "wordform expect stage",
            new[] { "wordform expect stage <form>... --guide <GDR-n>[,<GDR-n>...] --project <fwdata> [--note <text>] [--from-trial <proposalId>] [--out <file> [--force]] [--dry-run] [--draft <name>] [--json]" }),
        new CliVerbDescriptor("Commands", "wordform", "wordform expect stage --from-file",
            new[] { "wordform expect stage --from-file <path> --project <fwdata> [--from-trial <proposalId>] [--out <file> [--force]] [--dry-run] [--draft <name>] [--json]" }),
        new CliVerbDescriptor("Commands", "wordform", "wordform expect list",
            new[] { "wordform expect list --project <fwdata> [--guide <GDR-n>] [--limit <n>] [--cursor <c>] [--json]" }),
        new CliVerbDescriptor("Commands", "wordform", "wordform expect show",
            new[] { "wordform expect show <form> --project <fwdata> [--limit <n>] [--cursor <c>] [--json]" }),
        new CliVerbDescriptor("Commands", "wordform", "wordform expect clear",
            new[] { "wordform expect clear <form>... --project <fwdata> [--draft <name>] [--json]" }),
        new CliVerbDescriptor("Commands", "wordform", "wordform undispose",
            new[] { "wordform undispose <form>... --project <fwdata> [--reason <text>] [--by <name>] [--json]" }),
        new CliVerbDescriptor("Commands", "disposition", "disposition show",
            new[] { "disposition show <form> --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Commands", "disposition", "disposition list",
            new[] { "disposition list --project <fwdata> [--as <category>] [--limit <1-200>] [--cursor <c>] [--format table|json] [--json]" }),
        new CliVerbDescriptor("Commands", "request", "request create",
            new[]
            {
                "request create --project <fwdata> --kind word|warning|matrix-cell --target <id> --label <text> " +
                "[--note <text>] [--json]",
            }),
        new CliVerbDescriptor("Commands", "request", "request withdraw",
            new[] { "request withdraw <requestId> --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Commands", "request", "request ask-again",
            new[] { "request ask-again <proposalId> --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Commands", "proposal", "proposal label add",
            new[] { "proposal label add <proposalId|draftName> <label>[,<label>...] --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Commands", "proposal", "proposal label remove",
            new[] { "proposal label remove <proposalId|draftName> <label>[,<label>...] --project <fwdata> [--json]" }),
        new CliVerbDescriptor("Commands", "proposal", "proposal link",
            new[] { "proposal link <proposalId|draftName> --project <fwdata> (--resolves <BI-n> | --blocked-by <BI-n|ref> | --found-during <BI-n|proposal|ref> | --follow-up-of <BI-n> | --guide <GDR-n> | --needs-decision <role> --ask <question>) [--json]" }),
        new CliVerbDescriptor("Commands", "proposal", "proposal unlink",
            new[] { "proposal unlink <proposalId|draftName> --project <fwdata> (--resolves <BI-n> | --blocked-by <ref> | --found-during <ref> | --follow-up-of <BI-n> | --guide <GDR-n> | --needs-decision [<role>] [--answer <text>]) [--json]" }),
        new CliVerbDescriptor("Commands", "proposal", "proposal regression",
            new[]
            {
                "proposal regression <proposalId> --project <fwdata> [--add <word>,<word>...] [--set-aside <word>,<word>...] " +
                "[--remove <word>,<word>...] [--measure <word>,<word>...] [--drop <word>,<word>...] [--reason <why>] [--by <name>] [--json]",
            }),
        new CliVerbDescriptor("Commands", "proposal", "proposal looked-at",
            new[]
            {
                "proposal looked-at --project <fwdata> --proposal <id> --entry <key> [--content-digest <digest> " +
                "--evidence-digest <digest>] [--clear] [--json]",
            }),
        new CliVerbDescriptor("Commands", "apply", "apply --proposal",
            new[] { "apply --proposal <id> --project <fwdata> [--revision <r>] [--force | --no-trial] [--receipt <file>] [--autonomous] [--message <text>] [--note] [--raise-limit <n>] [--set-aside <word>,<word>...] [--lock-wait-timeout-ms <ms>] [--no-background] [--effects] [--json]" }),
    }.Concat(SIL.Motif.Commands.ProposalCommands.ComposerDescriptors.Where(composer => composer.CliVerb).Select(composer =>
        new CliVerbDescriptor("Commands", composer.Verb, composer.Verb, new[] { ComposerUsage(composer.Verb) })))
        .ToArray());

    /// <summary>The usage text every typed composer verb shares, before the citation options.</summary>
    internal static string ComposerUsage(string verb) => verb == "compose-set-entry-attribution"
        ? verb + " --draft <name> --project <fwdata> --intent '<closed intent JSON>', or --entries-file <file> --tag '<source>@<revision> <licence>' [--analysis-ws <tag>] in place of --intent [--json]"
        : verb == "compose-edit-text-notes"
        ? verb + " --draft <name> --project <fwdata> --intent '<closed intent JSON>', or --notes-tsv <file> [--analysis-ws <tag>] in place of --intent [--json]"
        : verb + " --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]";

    private static IReadOnlyList<CliVerbDescriptor> AddCitationOptions(
        IReadOnlyList<CliVerbDescriptor> descriptors) => descriptors.Select(descriptor =>
    {
        var supportsCitation = descriptor.Verb.StartsWith("compose-", StringComparison.Ordinal) &&
                               descriptor.Verb != "compose-batch" ||
                               descriptor.Verb.StartsWith("retire-", StringComparison.Ordinal) ||
                               descriptor.Verb is "add-set-gloss" or "add-delete-lexeme-form" or "promote-gloss" or
                                   "order-allomorphs";
        var guideSuffix = SIL.Motif.Commands.ProposalCommands.CitesGuideSections(descriptor.Verb) &&
                          !descriptor.UsageLines.Any(line => line.Contains("--guide", StringComparison.Ordinal))
            ? " [--guide <GDR-n>[,<GDR-n>...]]" : "";
        var citeSuffix = supportsCitation && !descriptor.UsageLines.Any(line => line.Contains("--cite-source", StringComparison.Ordinal))
            ? " [--cite-source <text> [--cite-locator <text>]]" : "";
        return guideSuffix + citeSuffix == "" ? descriptor : descriptor with
        {
            UsageLines = descriptor.UsageLines.Select(line => line + guideSuffix + citeSuffix).ToArray(),
        };
    }).ToArray();
}
