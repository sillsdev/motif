using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Records;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HumanJudgments;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Mcp;

/// <summary>
/// Every tool the server can offer, each built over the catalogued commands named in
/// the command catalog. A profile lists the ones it exposes and may rename them.
/// Nothing here reaches a <see cref="AgentClass.HumanOnly"/> command.
/// </summary>
internal static class AgentTools
{
    /// <summary>What the source-validated produce tool calls; a test replaces it to see the reference passed.</summary>
    internal static Func<ProposalDifferenceProduceRequest, string, CommandOutcome<ProposalDifferenceResponse>>
        ProduceDifference { get; set; } = ProposalDifferenceCommands.Produce;

    private static readonly (string, JsonObject, bool)[] NoArguments = [];
    private static readonly string[] BatchComposerVerbs =
    [
        "compose-author-lexeme-form",
        "compose-author-feature-structure",
        "compose-author-phoneme",
        "compose-author-natural-class",
        "compose-edit-natural-class",
        "compose-relink-natural-class",
        "compose-author-environment",
        "compose-author-phonological-rule",
        "compose-author-metathesis-rule",
        "compose-author-part-of-speech",
        "compose-author-inflection-feature",
        "compose-author-inflection-class",
        "compose-author-stem-name",
        "compose-author-lexical-entry",
        "compose-author-alternate-form",
        "compose-author-affix-slot",
        "compose-author-affix-template",
        "compose-edit-adhoc-prohibition",
        "compose-edit-affix-slot",
        "compose-edit-affix-template",
        "compose-edit-inflectional-affix",
        "compose-edit-allomorph-condition",
        "order-allomorphs",
        "compose-author-text",
        "compose-edit-analysis-decision",
    ];

    public static IReadOnlyList<AgentTool> All { get; } = BuildAll();

    private static IReadOnlyList<AgentTool> BuildAll()
    {
        var tools = CatalogTools.Build(BuildAdapters()).Concat(ComposerTools.Build()).ToArray();
        var batchSchema = ComposeBatchSchema(tools);
        var composeSchema = ComposeSchema(tools);
        return tools.Select(tool => tool.Name == "motif_compose_batch"
                ? tool with { InputSchema = batchSchema }
                : tool.Name == "motif_compose" ? tool with { InputSchema = composeSchema } : tool)
            .Select(tool => tool.Name == FindComposerTool ? FindComposerSchema(tool) : tool)
            .Select(tool => Exposure.ToolRoutes.Derive(tool, [.. BatchComposerVerbs.Concat(ComposerTools.BatchVerbs).Distinct()]))
            .ToArray();
    }

    private const string FindComposerTool = "motif_find_composer";

    // Composer search offers a detail argument the generic builder does not derive.
    private static AgentTool FindComposerSchema(AgentTool tool)
    {
        var schema = tool.InputSchema.DeepClone().AsObject();
        schema["properties"]!.AsObject()["detail"] = Schema.String(
            "concise (default) or detailed, which adds a worked example and the Subject page.", "concise", "detailed");
        return tool with { InputSchema = schema };
    }

    /// <summary>Every tool name, which a profile may select.</summary>
    public static IReadOnlySet<string> Names { get; } = All.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);

    private static IReadOnlyList<AgentTool> BuildAdapters() =>
    [
        // Orient
        new("motif_overview",
            string.Empty,
            AgentClass.Read,
            Schema.Object(Schema.Verbosity()),
            true,
            true,
            true,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(OverviewCommand.Overview(new OverviewRequest(c.ProjectPath)),
                _ => "Read the grammar behind a failing word with motif_grammar, or look at one word with motif_word."))) { Requests = [typeof(OverviewRequest)] },

        new("motif_capture_baseline",
            string.Empty,
            AgentClass.Evaluate,
            Schema.Object([("no_background", Schema.Boolean(
                "True captures in the foreground only: no Source index or Parsimony job is queued and no runner is woken, so nothing commits after the command returns."), false)]),
            false,
            true,
            false,
            true,
            (c, a, ct) =>
            {
                var noBackground = a.Flag("no_background");
                var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(c.ProjectPath, noBackground));
                if (captured.Succeeded && !noBackground)
                {
                    _ = BaselineBundlePrebuild.QueueAfterCapture(c.ProjectPath, c.JobParserPath);
                    c.StartRunner();
                }
                return Task.FromResult(ToolOutcome.From(captured,
                    _ => "Now read with motif_grammar, motif_lexicon or motif_overview."));
            }) { Requests = [typeof(BaselineCaptureRequest)],
                FieldNames = new Dictionary<string, string?> { ["NoBackground"] = "no_background" } },

        new("motif_findings",
            string.Empty,
            AgentClass.Read,
            Schema.Object([("kind", Schema.String("Only findings with this code."), false),
                ("left_out", Schema.Boolean("Only findings that explain words left out of the analysis."), false),
                ..Schema.Paging(), ..Schema.Verbosity()]),
            true,
            true,
            true,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(WarningsCommand.Warnings(
                new WarningsRequest(c.ProjectPath, a.Optional("kind"), a.Flag("left_out")))
                .Map(warnings => a.Page(warnings.Window))))) { Requests = [typeof(WarningsRequest)] },

        new("motif_check_grammar",
            string.Empty,
            AgentClass.Evaluate,
            Schema.Object([..Schema.Paging(), ..Schema.Verbosity()]),
            false,
            true,
            true,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(GrammarCheckQuery.Query(new GrammarCheckRequest(c.ProjectPath), ct)
                .Map(check => a.Page(check.Window))))) { Requests = [typeof(GrammarCheckRequest)] },

        // Read
        new("motif_grammar",
            string.Empty,
            AgentClass.Read,
            Schema.Object([("kind", Schema.String("What to list. Omit for counts of every kind. Detailed natural classes " +
                    "include members as {id,symbol}; reuse each member id unchanged in membership edits.",
                    GrammarReader.Kinds.ToArray()), false),
                ("query", Schema.String("Only objects whose name or abbreviation contains this text."), false),
                ("exact", Schema.String("Only objects whose name or abbreviation equals this text, ignoring case."), false),
                ("id", Schema.String("Only the object with this canonical id."), false),
                ("cursor", Schema.String("Opaque cursor from a previous response's nextCursor; omit for the first page."), false),
                ("at", Schema.String("What to read: 'baseline' (default) for the current Baseline, or a Proposal id for the grammar its latest Trial ran against, with the Proposal's edits applied. " +
                    "The result returns at, and for a Proposal also atLabel: the Trial's copy of the grammar, not the Baseline."), false),
                ..Schema.Verbosity()]),
            true,
            true,
            true,
            true,
            (c, a, ct) => Task.FromResult(ReadGrammar(c, a))),

        new("motif_lexicon",
            string.Empty,
            AgentClass.Read,
            Schema.Object([("query", Schema.String("Text the headword, a gloss or a form contains."), false),
                ("exact", Schema.String("Only entries whose headword or a form equals this text, ignoring case; " +
                    "a bare 'zi' also finds the affix 'zi-' and exactNote says so, while 'zi-' finds only that prefix."), false),
                ("morph_type", Schema.StringArray("Only entries of these morph types, such as 'stem', 'root', 'prefix' or 'suffix'."), false),
                ("affix", Schema.Boolean("True keeps affix entries (prefix, suffix, infix, circumfix and the like); false keeps the rest."), false),
                ("category", Schema.String("Only entries with an analysis in this category, by exact name or id."), false),
                ("headword", Schema.String("Only entries whose headword starts with this text."), false),
                ("headword_contains", Schema.String("Only entries whose headword contains this text."), false),
                ("has_gloss", Schema.Boolean("True keeps entries with a gloss; false keeps those without one."), false),
                ("class_restricted", Schema.Boolean("True keeps entries with an affix form restricted to an inflection class; false keeps entries with an affix form that has none. An entry matches if ANY affix form qualifies, so a mixed entry appears under both true and false; stem entries match neither."), false),
                ("cursor", Schema.String("Opaque cursor from a previous response's nextCursor; omit for the first page."), false),
                ("at", Schema.String("What to read: 'baseline' (default) for the current Baseline, or a Proposal id for the grammar its latest Trial ran against, with the Proposal's edits applied. " +
                    "The result returns at, and for a Proposal also atLabel: the Trial's copy of the grammar, not the Baseline."), false),
                ..Schema.Verbosity()]),
            true,
            true,
            true,
            true,
            (c, a, ct) => Task.FromResult(ReadLexicon(c, a))),

        new("motif_entry",
            string.Empty,
            AgentClass.Read,
            Schema.Object([("ids", Schema.StringArray("Ids of lexical entries or senses, such as a change's target. A sense id reads its entry."), true),
                ..Schema.Verbosity()]),
            true,
            true,
            true,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(LexicalEntryQuery.Query(
                new LexicalEntryRequest(c.ProjectPath, a.RequiredList("ids")))))) { Requests = [typeof(LexicalEntryRequest)] },

        new("motif_word",
            string.Empty,
            AgentClass.Read,
            Schema.Object([("word", Schema.String("The word, exactly as written in the project."), true),
                ..Schema.Verbosity()]),
            true,
            true,
            true,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(WordContextQuery.Query(
                new WordContextRequest(c.ProjectPath, a.Required("word"))),
                _ => "To see why the parser does or does not analyze it, call motif_try_word."))) { Requests = [typeof(WordContextRequest)] },

        ..SourceTools.All,

        new("motif_progress", string.Empty, AgentClass.Read,
            Schema.Object(("scope", Schema.Object(
                    ("kind", Schema.String("The population kind.", "texts", "source"), true),
                    ("texts", ProgressTextIds(), false),
                    ("source", Schema.String("Source identifier for Source progress."), false)), true),
                ("detail", Schema.String("Return the summary or a page of Passages.", "summary", "passages"), false),
                ("limit", Schema.Integer("Maximum Passage rows in a page; default 50.", 1, 200), false),
                ("cursor", Schema.String("Continuation from the same Progress revision and scope."), false),
                ("since_revision", Schema.String("Optional changed-reading checkpoint."), false)),
            true, true, false, true,
            (c, a, ct) => Task.FromResult(ReadProgress(c.ProjectPath, a)))
            { Requests = [typeof(ProgressRequest)], OutputSchema = ProgressToolSchema.Output },

        new("motif_texts",
            string.Empty,
            AgentClass.Read,
            Schema.Object(Schema.Verbosity()),
            true,
            true,
            true,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(TextInventoryQuery.Query(new TextInventoryRequest(c.ProjectPath))))) { Requests = [typeof(TextInventoryRequest)] },

        new("motif_writing_systems",
            string.Empty,
            AgentClass.Read,
            Schema.Object(),
            true,
            true,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(WritingSystemsQuery.Query(new WritingSystemsRequest(c.ProjectPath))))) { Requests = [typeof(WritingSystemsRequest)] },

        // Draft
        new("motif_start_proposal",
            string.Empty,
            AgentClass.Draft,
            Schema.Object([("draft", Schema.String("Short draft name, for example 'plural-s'."), true),
                ("label", Schema.String("A one-line description a reviewer reads in Motif's window."), true),
                ("rationale", Schema.String("What this Proposal changes and why, in FieldWorks Markdown: the evidence, in a few sentences. Write a word or morpheme of the language as [form]{.v}, or [form]{ws=code} for another writing system, so it links to its writing system; backticks are plain text. Finalize needs it free of findings."), true),
                ("request_id", Schema.String("The request_id from motif_list_requests of the open Request this Proposal answers. The Request is answered when the Proposal is finalized."), false)]),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(StartProposal(c, a)))
        {
            Requests = [typeof(NewDraftRequest)],
        },

        new("motif_import_record",
            string.Empty,
            AgentClass.Draft,
            Schema.Object([("file", Schema.String("Path of the edited record file, exported from this project. Give this or dir."), false),
                ("dir", Schema.String("A folder of *.fw.md record files, imported as one Proposal. Give this or file."), false),
                ("draft", Schema.String("A new Draft name to stage the operations in. Leave it out for a dry run that writes nothing."), false),
                ("cursor", Schema.String("The nextCursor of the previous response. The first response is a counts-only summary whose nextCursor starts the first page of changes, operations and refusals. For dir, it lists the file rows from that page."), false),
                ("limit", Schema.Integer("Asks for a page instead of the summary: how many changes, operations and refusals to return (default 25), or with dir and rows or cursor, how many file rows (default 25). Maximum 200; a page holds fewer when it would pass 32 KB.", 1, 200), false),
                ("rows", Schema.Boolean("With dir: list the file rows, the first page, instead of only the summary."), false),
                ("refused_only", Schema.Boolean("With dir and rows or cursor: list only the refused files."), false),
                ("source", Schema.String("With dir: where the records came from, kept with the Proposal."), false),
                ("revision", Schema.String("With dir: the revision of the source."), false),
                ("licence", Schema.String("With dir: the licence of the source."), false),
                ("strict", Schema.Boolean("Needs a draft name: refuse to stage when any change (for dir, any file) is refused. Default false."), false)]),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ImportRecord(c, a)))
        {
            Requests = [typeof(RecordImportRequest)],
            OutputSchema = RecordImportToolSchema.Output,
            FieldNames = new Dictionary<string, string?>
            {
                ["FilePath"] = "file", ["DirPath"] = "dir", ["DraftName"] = "draft", ["Cursor"] = "cursor", ["Limit"] = "limit", ["Rows"] = "rows", ["Strict"] = "strict",
                ["RefusedOnly"] = "refused_only", ["Source"] = "source", ["Revision"] = "revision", ["Licence"] = "licence", ["ReportPath"] = null,
            },
        },

        new("motif_record_export",
            string.Empty,
            AgentClass.Read,
            Schema.Object([("out", Schema.String("Where to write: the file for one record, or the folder for all of them. Under the project's folder or the working directory; an existing file is not replaced."), true),
                ("record_id", Schema.String("The GUID of the one record to export. Leave it out with all."), false),
                ("kind", Schema.String("The record kind. Default lexicon/entry.", "lexicon/entry", "notebook/record", "lists/item"), false),
                ("all", Schema.Boolean("Export every root record of the kind, one file each."), false)]),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ExportRecord(c, a)))
        {
            Requests = [typeof(RecordExportRequest)],
            FieldNames = new Dictionary<string, string?>
            {
                ["OutPath"] = "out", ["RecordId"] = "record_id", ["Kind"] = "kind", ["All"] = "all",
            },
        },

        new("motif_guide",
            string.Empty,
            AgentClass.Read,
            Schema.Object([("topic", Schema.String("The guide topic to read.", EncodingGuides.Topics.ToArray()), true)]),
            true,
            true,
            false,
            false,
            (c, a, ct) => Task.FromResult(ReadGuide(a))),

        new("motif_add_lexeme_form",
            string.Empty,
            AgentClass.Draft,
            Schema.Object([("draft", Schema.String("The draft name from motif_start_proposal."), true),
                ("entry", Schema.String("Id of the existing entry."), true),
                ("morph_type", Schema.String("Id of the morph type of the new form."), true),
                ("ws", Schema.String("Writing system tag the form is written in."), true),
                ("text", Schema.String("The form's written text."), true),
                ("environments", Schema.StringArray("Optional environment ids restricting the new form."), false),
                ("is_abstract", Schema.Boolean("True for a root-and-pattern form with no fixed segments."), false),
                ("sense", Schema.String("Id of an existing sense of the entry to gloss. Needs gloss_ws and gloss_text."), false),
                ("gloss_ws", Schema.String("Writing system tag of the gloss."), false),
                ("gloss_text", Schema.String("The gloss text."), false)]),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeAuthorLexemeForm(
                new ComposeAuthorLexemeFormRequest(c.ProjectPath, c.ProductVersion, a.Required("draft"),
                    LexemeFormIntent(a))),
                r => $"Draft now has {r.OperationCount} changes. Check them with motif_dry_run before Finalize."))) { Requests = [typeof(ComposeAuthorLexemeFormRequest)] },

        new("motif_add_feature_structure",
            string.Empty,
            AgentClass.Draft,
            Schema.Object([("draft", Schema.String("The draft name from motif_start_proposal."), true),
                ("msa", Schema.String("Id of a stem, inflectional affix or derivational affix MSA with no existing feature structure in the slot."), true),
                ("side", Schema.String("Derivational affix only: \"from\" (a requirement unified with the stem's features: a stem with another value is refused, one with none passes) or \"to\" (carried by the derived stem, replacing the stem's value of that feature)."), false)]),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(
                ProposalCommands.ComposeAuthorFeatureStructure(new ComposeAuthorFeatureStructureRequest(
                    c.ProjectPath, c.ProductVersion, a.Required("draft"),
                    FeatureStructureIntent(a))),
                r => $"Draft now has {r.OperationCount} changes. Read motif_guide(topic=feature-conditioned-slots) before adding any feature values."))) { Requests = [typeof(ComposeAuthorFeatureStructureRequest)] },

        new("motif_add_phoneme",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(("draft", Schema.String("Draft name."), true),
                ("name", Schema.String("Phoneme name."), true),
                ("representations", Schema.StringArray("Explicit grapheme codes, such as ['a'] or ['sh', 'š']."), true),
                ("features", Schema.FeatureValues(), false)),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeAuthorPhoneme(
                new(c.ProjectPath, c.ProductVersion, a.Required("draft"), a.IntentJson("name", "representations", "features"))),
                r => "Use a createdObjects[].id from this response in motif_add_natural_class or motif_add_environment."))) { Requests = [typeof(ComposeAuthorPhonemeRequest)] },

        new("motif_add_natural_class",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(("draft", Schema.String("Draft name."), true),
                ("name", Schema.String("Natural class name."), true), ("abbreviation", Schema.String("Unique environment abbreviation, such as V."), true),
                ("members", Schema.StringArray("Phoneme ids in the first set."), false), ("features", Schema.FeatureValues(), false)),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeAuthorNaturalClass(
                new(c.ProjectPath, c.ProductVersion, a.Required("draft"), a.IntentJson("name", "abbreviation", "members", "features"))),
                r => "Use a createdObjects[].id from this response in motif_add_environment."))) { Requests = [typeof(ComposeAuthorNaturalClassRequest)] },

        new("motif_edit_natural_class",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(
                ("draft", Schema.String("Draft name from motif_start_proposal."), true),
                ("target", Schema.String("Canonical id, exact natural class name or abbreviation; names use NFD and ordinal case-insensitive equality, without trimming."), true),
                ("expected_members", Schema.StringArray("Exact current phoneme ids in the class; copy all members[].id " +
                    "from a detailed motif_grammar natural_classes listing."), true),
                ("members", Schema.StringArray("Requested distinct phoneme ids; the class must remain nonempty."), true)),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeEditNaturalClass(new(
                c.ProjectPath, c.ProductVersion, a.Required("draft"),
                a.IntentJson("target", "expectedMembers", "members"))),
                r => $"Draft now has {r.OperationCount} member changes. Review RelatedObjects before Finalize; only a person can Apply."))) { Requests = [typeof(ComposeEditNaturalClassRequest)] },

        new("motif_relink_natural_class",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(
                ("draft", Schema.String("Draft name from motif_start_proposal."), true),
                ("source", Schema.String("Canonical id, exact name or abbreviation of the class users currently reference; names use NFD and ordinal case-insensitive equality, without trimming."), true),
                ("replacement", Schema.String("Canonical id, exact name or abbreviation of the replacement class; names use NFD and ordinal case-insensitive equality, without trimming."), true),
                ("replacement_creation_operation", Schema.String("Operation id returned by the class create earlier in this Draft."), true),
                ("environments", Schema.Array("Explicit environment users and their exact current typed contexts.",
                    Schema.Object(("target", Schema.String("Environment id or unique exact name; names use NFD and ordinal case-insensitive equality, without trimming."), true),
                        ("expectedLeft", NaturalClassRelinkContexts(), true),
                        ("expectedRight", NaturalClassRelinkContexts(), true))), true),
                ("rule_contexts", Schema.StringArray("Explicit rewrite-rule context object ids using the source class."), true)),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeRelinkNaturalClass(new(
                c.ProjectPath, c.ProductVersion, a.Required("draft"),
                a.IntentJson("source", "replacement", "replacementCreationOperation", "environments", "ruleContexts"))),
                r => $"Draft now has {r.OperationCount} relinks. Review RelatedObjects against the declared scope; only a person can Apply."))) { Requests = [typeof(ComposeRelinkNaturalClassRequest)] },

        new("motif_add_environment",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(("draft", Schema.String("Draft name."), true),
                ("name", Schema.String("Environment name."), true), ("left", NaturalClassContexts(), true), ("right", NaturalClassContexts(), true)),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeAuthorEnvironment(
                new(c.ProjectPath, c.ProductVersion, a.Required("draft"), a.IntentJson("name", "left", "right"))),
                r => "Run motif_dry_run and motif_trial on positive and negative words, revise, then Finalize."))) { Requests = [typeof(ComposeAuthorEnvironmentRequest)] },

        new("motif_add_phonological_rule",
            string.Empty,
            AgentClass.Draft,
            RuleComposerSchema(),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeAuthorPhonologicalRule(
                new(c.ProjectPath, c.ProductVersion, a.Required("draft"), a.IntentJson("name", "direction", "input",
                    "output", "left", "right", "placement", "rightHandSides", "inputCategories"))),
                r => $"Draft now has {r.OperationCount} operations. Run motif_dry_run and motif_trial, revise, then Finalize."))) { Requests = [typeof(ComposeAuthorPhonologicalRuleRequest)] },

        new("motif_add_metathesis_rule",
            string.Empty,
            AgentClass.Draft,
            MetathesisRuleSchema(),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeAuthorMetathesisRule(
                new(c.ProjectPath, c.ProductVersion, a.Required("draft"), a.IntentJson("name", "direction", "left",
                    "leftSwitch", "middle", "middleWith", "rightSwitch", "right", "placement"))),
                r => $"Draft now has {r.OperationCount} operations. Run motif_dry_run and motif_trial, revise, then Finalize."))) { Requests = [typeof(ComposeAuthorMetathesisRuleRequest)] },

        new("motif_add_affix_slot",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(
                ("draft", Schema.String("The draft name from motif_start_proposal."), true),
                ("category", Schema.String("Canonical id of the existing category that owns the new slot."), true),
                ("name", Schema.String("Slot name in the project's writing system."), true),
                ("ws", Schema.String("Writing system tag for the slot name."), true),
                ("optional", Schema.Boolean("Whether forms may omit this slot."), true),
                ("assignments", Schema.StringArray("Optional canonical ids of existing inflectional affix MSAs to assign."), false)),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeAuthorAffixSlot(new(
                c.ProjectPath, c.ProductVersion, a.Required("draft"),
                a.IntentJson("category", "name", "ws", "optional", "assignments"))),
                r => $"Draft now has {r.OperationCount} changes. Run motif_dry_run and a bounded motif_trial, revise, then Finalize; only a person can Apply."))) { Requests = [typeof(ComposeAuthorAffixSlotRequest)] },

        new("motif_add_inflection_feature",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(
                ("draft", Schema.String("The Draft name from motif_start_proposal."), true),
                ("name", Schema.String("Name of the closed morphosyntactic feature."), true),
                ("ws", Schema.String("Writing system tag for the feature and value names."), true),
                ("abbreviation", Schema.String("Optional short feature label."), false),
                ("values", Schema.Array("Nonempty named choices for this feature.", Schema.Object(
                    ("name", Schema.String("Value name; distinct within this feature."), true),
                    ("abbreviation", Schema.String("Optional short value label."), false))), true)),
            false, false, false, true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeAuthorInflectionFeature(new(
                c.ProjectPath, c.ProductVersion, a.Required("draft"), a.IntentJson("name", "ws", "abbreviation", "values"))),
                r => "Use the feature and value createdObjects[].id values in later composer calls; Dry Run and Trial before Finalize.")))
            { Requests = [typeof(ComposeAuthorInflectionFeatureRequest)] },

        new("motif_add_inflection_class",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(
                ("draft", Schema.String("The Draft name from motif_start_proposal."), true),
                ("category", Schema.String("Canonical id of the category owning this class tree."), true),
                ("name", Schema.String("Inflection class name, such as a noun class."), true),
                ("ws", Schema.String("Writing system tag for the name and abbreviation."), true),
                ("abbreviation", Schema.String("Optional short class label."), false),
                ("parent", Schema.String("Optional existing parent class in the declared category."), false)),
            false, false, false, true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeAuthorInflectionClass(new(
                c.ProjectPath, c.ProductVersion, a.Required("draft"), a.IntentJson("category", "name", "ws", "abbreviation", "parent"))),
                r => "Use a createdObjects[].id from this response when authoring a stem; Dry Run and Trial before Finalize.")))
            { Requests = [typeof(ComposeAuthorInflectionClassRequest)] },

        new("motif_add_stem_name",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(
                ("draft", Schema.String("The Draft name from motif_start_proposal."), true),
                ("category", Schema.String("Canonical id of the category owning this stem name."), true),
                ("name", Schema.String("Stem name label."), true),
                ("ws", Schema.String("Writing system tag for the name and abbreviation."), true),
                ("abbreviation", Schema.String("Optional short stem name label."), false),
                ("regions", Schema.Array("Nonempty feature regions permitting the named stem.",
                    Schema.Array("Nonempty choices; one value for each feature.", Schema.Object(
                        ("feature", Schema.String("Closed feature id in the morphosyntactic system."), true),
                        ("value", Schema.String("Value id belonging to that feature."), true)))), true)),
            false, false, false, true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeAuthorStemName(new(
                c.ProjectPath, c.ProductVersion, a.Required("draft"), a.IntentJson("category", "name", "ws", "abbreviation", "regions"))),
                r => "Attaching the created stem name to an allomorph is separate; Dry Run and Trial before Finalize.")))
            { Requests = [typeof(ComposeAuthorStemNameRequest)] },

        new("motif_add_lexical_entry",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(
                ("draft", Schema.String("The draft name from motif_start_proposal."), true),
                ("form", Schema.String("The lexeme form, without affix hyphens."), true),
                ("form_ws", Schema.String("Vernacular writing system tag of the form."), true),
                ("morph_type", Schema.String("Canonical id of the morph type, such as stem, root, prefix or suffix."), true),
                ("gloss", Schema.String("The sense's gloss."), true),
                ("analysis_ws", Schema.String("Analysis writing system tag of the gloss and definition."), true),
                ("definition", Schema.String("Optional definition of the sense."), false),
                ("inflection_classes", Schema.StringArray("Affix only: canonical ids of the inflection classes of the stems this form attaches to; omit for no restriction."), false),
                ("environments", Schema.StringArray("Canonical ids of the phonological environments this form occurs in; omit for any."), false),
                ("msa", Schema.Object(
                    ("kind", Schema.String("Grammatical info (MSA) kind; must match the morph type.",
                        "stem", "inflectional", "derivational", "unclassified"), true),
                    ("category", Schema.String("Canonical id of the part of speech; for a derivational affix, the one it attaches to."), true),
                    ("toCategory", Schema.String("Derivational only: canonical id of the part of speech it makes."), false),
                    ("slots", Schema.StringArray("Inflectional only: canonical ids of existing slots the affix fills."), false),
                    ("inflectionClass", Schema.String("Stem only: canonical id of its inflection class, such as a noun class."), false),
                    ("exceptionFeatures", Schema.StringArray("Stem only: canonical ids of existing exception features the analysis carries."), false)), true)),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeAuthorLexicalEntry(new(
                c.ProjectPath, c.ProductVersion, a.Required("draft"),
                a.IntentJson("form", "formWs", "morphType", "gloss", "analysisWs", "definition", "msa", "inflectionClasses",
                    "environments"))),
                r => $"Draft now has {r.OperationCount} changes. Dry Run, try the new word with motif_try_word, then Finalize; only a person can Apply."))) { Requests = [typeof(ComposeAuthorLexicalEntryRequest)] },

        new("motif_add_alternate_form",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(
                ("draft", Schema.String("The draft name from motif_start_proposal."), true),
                ("entry", Schema.String("Canonical id of an existing entry, or one added earlier in this Draft."), true),
                ("form", Schema.String("The alternate form, without affix hyphens."), true),
                ("form_ws", Schema.String("Vernacular writing system tag of the form."), true),
                ("morph_type", Schema.String("Canonical id of the morph type; stem-like for a stem entry, affix-like for an affix entry."), true),
                ("environments", Schema.StringArray("Canonical ids of the phonological environments this form occurs in; omit for any."), false),
                ("inflection_classes", Schema.StringArray("Affix entries only: canonical ids of the inflection classes of the stems this form attaches to; omit for no restriction."), false),
                ("placement", Schema.Object(
                    ("after", Schema.String("Existing alternate form before the insertion gap."), false),
                    ("before", Schema.String("Existing alternate form after the insertion gap."), false)), false)),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeAuthorAlternateForm(new(
                c.ProjectPath, c.ProductVersion, a.Required("draft"),
                a.IntentJson("entry", "form", "formWs", "morphType", "environments", "inflectionClasses", "placement"))),
                r => $"Draft now has {r.OperationCount} changes. Dry Run, try the affected words with motif_try_word, then Finalize; only a person can Apply."))) { Requests = [typeof(ComposeAuthorAlternateFormRequest)] },

        new("motif_add_part_of_speech",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(
                ("draft", Schema.String("The draft name from motif_start_proposal."), true),
                ("name", Schema.String("Category name, such as noun; unique among the project's categories."), true),
                ("ws", Schema.String("Writing system tag for the name and abbreviation."), true),
                ("abbreviation", Schema.String("Optional short label, such as n."), false),
                ("parent", Schema.String("Optional canonical id of an existing category to place this one under."), false)),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeAuthorPartOfSpeech(new(
                c.ProjectPath, c.ProductVersion, a.Required("draft"),
                a.IntentJson("name", "ws", "abbreviation", "parent"))),
                r => $"Draft now has {r.OperationCount} changes. Use a createdObjects[].id as the category of new entries, slots and affixes; Dry Run, then Finalize; only a person can Apply."))) { Requests = [typeof(ComposeAuthorPartOfSpeechRequest)] },

        new("motif_add_affix_template",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(
                ("draft", Schema.String("The draft name from motif_start_proposal."), true),
                ("category", Schema.String("Canonical id of the existing category that owns the template."), true),
                ("name", Schema.String("Template name in the project's writing system."), true),
                ("ws", Schema.String("Writing system tag for the template name."), true),
                ("prefix_slots", Schema.StringArray("Ordered canonical ids of prefix slots."), true),
                ("suffix_slots", Schema.StringArray("Ordered canonical ids of suffix slots."), true),
                ("final", Schema.Boolean("Whether a word can end after this template; true for a word-final template, false only when a derivation continues from it."), true)),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeAuthorAffixTemplate(new(
                c.ProjectPath, c.ProductVersion, a.Required("draft"), AuthorAffixTemplateIntent(a))),
                r => $"Draft now has {r.OperationCount} operations. Run motif_dry_run and a bounded motif_trial, revise, then Finalize; only a person can Apply."))) { Requests = [typeof(ComposeAuthorAffixTemplateRequest)] },

        new("motif_compose_batch",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ComposeBatch(c, a)))
            { Requests = [typeof(ComposeBatchRequest)], VerbSelector = Exposure.ToolRoutes.BatchSelector },

        new("motif_compose",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(Compose(c, a)))
            { Requests = [typeof(ComposeRequest)], VerbSelector = Exposure.ToolRoutes.ComposeSelector },

        new("motif_retire_allomorph",
            ComposerTools.Describe("retire-allomorph"),
            AgentClass.Draft,
            Schema.Object(("draft", Schema.String("Draft name from motif_start_proposal."), true),
                ("intent_json", Schema.String("Closed motif-retire-allomorph/v1 JSON with exact source, destination and reference identities."), true)),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeIntent(
                new(c.ProjectPath, c.ProductVersion, a.Required("draft"), "retire-allomorph", a.Required("intent_json"))),
                r => $"Draft now has {r.OperationCount} operations. Run motif_dry_run and motif_trial, revise, then Finalize."))),
        new("motif_retire_redundant_zero_affix",
            ComposerTools.Describe("retire-redundant-zero-affix"),
            AgentClass.Draft,
            Schema.Object(
                ("draft", Schema.String("Draft name from motif_start_proposal."), true),
                ("intent_json", Schema.String("Closed motif-retire-redundant-zero-affix/v1 JSON naming one canonical entry id."), true)),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeIntent(
                new(c.ProjectPath, c.ProductVersion, a.Required("draft"), "retire-redundant-zero-affix", a.Required("intent_json"))),
                r => $"Draft now has {r.OperationCount} operations. Run motif_dry_run and motif_trial, revise, then Finalize for a person to Apply."))),
        new("motif_edit_adhoc_prohibition",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(
                ("draft", Schema.String("The draft name from motif_start_proposal."), true),
                ("target", Schema.String("Canonical id of one flat allomorph or morpheme prohibition."), true),
                ("expected_disabled", Schema.Boolean("The value the target must currently have."), true),
                ("disabled", Schema.Boolean("The explicit Disabled value to write."), true)),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(
                ProposalCommands.ComposeEditAdhocProhibition(new(c.ProjectPath, c.ProductVersion,
                    a.Required("draft"), EditAdhocProhibitionIntent(a))),
                r => $"Draft now has {r.OperationCount} changes. Run motif_dry_run and a bounded motif_trial, revise, then Finalize; only a person can Apply."))) { Requests = [typeof(ComposeEditAdhocProhibitionRequest)] },

        new("motif_edit_affix_slot",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(
                ("draft", Schema.String("The draft name from motif_start_proposal."), true),
                ("target", Schema.String("Canonical id of the existing affix slot."), true),
                ("expected_optional", Schema.Boolean("The optionality the project must currently have. Give with optional."), false),
                ("optional", Schema.Boolean("The requested optionality. Give with expected_optional."), false),
                ("writing_system", Schema.String("Writing system of the slot name. Give with expected_name and name to rename."), false),
                ("expected_name", Schema.String("The slot name the project must currently have."), false),
                ("name", Schema.String("The requested slot name."), false)),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeEditAffixSlot(new(
                c.ProjectPath, c.ProductVersion, a.Required("draft"), EditAffixSlotIntent(a))),
                r => $"Draft now has {r.OperationCount} changes. Run motif_dry_run and a bounded motif_trial, revise, then Finalize; only a person can Apply."))) { Requests = [typeof(ComposeEditAffixSlotRequest)] },
        new("motif_edit_affix_template",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(
                ("draft", Schema.String("The draft name from motif_start_proposal."), true),
                ("target", Schema.String("Canonical id of the existing affix template."), true),
                ("expected_prefix_slots", Schema.StringArray("Current prefix slot ids in project order."), true),
                ("prefix_slots", Schema.StringArray("Requested prefix slot ids in explicit order."), true),
                ("expected_suffix_slots", Schema.StringArray("Current suffix slot ids in project order."), true),
                ("suffix_slots", Schema.StringArray("Requested suffix slot ids in explicit order."), true)),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeEditAffixTemplate(new(
                c.ProjectPath, c.ProductVersion, a.Required("draft"), EditAffixTemplateIntent(a))),
                r => $"Draft now has {r.OperationCount} changes. Run motif_dry_run and a bounded motif_trial, revise, then Finalize; only a person can Apply."))) { Requests = [typeof(ComposeEditAffixTemplateRequest)] },
        new("motif_edit_inflectional_affix",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(
                ("draft", Schema.String("The draft name from motif_start_proposal."), true),
                ("target", Schema.String("Canonical id of the existing inflectional affix MSA."), true),
                ("expected_slots", Schema.StringArray("Current slot ids assigned to the MSA."), true),
                ("slots", Schema.StringArray("Requested slot ids; order has no meaning."), true)),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeEditInflectionalAffix(new(
                c.ProjectPath, c.ProductVersion, a.Required("draft"), EditInflectionalAffixIntent(a))),
                r => $"Draft now has {r.OperationCount} changes. Run motif_dry_run and a bounded motif_trial, revise, then Finalize; only a person can Apply."))) { Requests = [typeof(ComposeEditInflectionalAffixRequest)] },
        new("motif_edit_allomorph_condition",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(
                ("draft", Schema.String("The draft name from motif_start_proposal."), true),
                ("target", Schema.String("Canonical id of the existing stem or affix allomorph."), true),
                ("field", Schema.String("LibLCM condition field.", "phoneEnv", "position"), true),
                ("expected_environments", Schema.StringArray("Current environment ids; order matters only for position."), true),
                ("environments", Schema.StringArray("Requested environment ids; order matters only for position."), true)),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeEditAllomorphCondition(new(
                c.ProjectPath, c.ProductVersion, a.Required("draft"),
                a.IntentJson("target", "field", "expectedEnvironments", "environments"))),
                r => $"Draft now has {r.OperationCount} changes. Run motif_dry_run and a bounded motif_trial, revise, then Finalize; only a person can Apply."))) { Requests = [typeof(ComposeEditAllomorphConditionRequest)] },
        new("motif_order_allomorphs",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(
                ("draft", Schema.String("The draft name from motif_start_proposal."), true),
                ("target", Schema.String("Canonical id of the owning lexical entry."), true),
                ("expected_alternates", Schema.StringArray("Current alternate-form ids in project order."), true),
                ("alternates", Schema.StringArray("Requested order of those same alternate forms."), true)),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeOrderAllomorphs(new(
                c.ProjectPath, c.ProductVersion, a.Required("draft"),
                a.IntentJson("target", "expectedAlternates", "alternates"))),
                r => $"Draft now has {r.OperationCount} moves. Run motif_dry_run and motif_trial, revise, then Finalize; only a person can Apply."))) { Requests = [typeof(ComposeOrderAllomorphsRequest)] },
        new("motif_add_text",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(
                ("draft", Schema.String("The draft name from motif_start_proposal."), true),
                ("title", Schema.String("The Text's title, in NFD."), true),
                ("ws", Schema.String("Writing system tag of the title, the paragraphs and every wordform form."), true),
                ("analysis_ws", Schema.String("Analysis writing system for Free Translation, Literal Translation and Notes; omitted uses the project's default."), false),
                ("paragraphs", Schema.Array("Paragraphs in order; LibLCM determines segment and word boundaries from their text.",
                    Schema.Object(("segments", Schema.Array("Baseline pieces in reading order. Annotated pieces must each be exactly one FieldWorks segment.",
                        TextSegmentSchema()), true))), true)),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeAuthorText(new(
                c.ProjectPath, c.ProductVersion, a.Required("draft"), a.IntentJson("title", "ws", "analysisWs", "paragraphs"))),
                r => $"Draft now has {r.OperationCount} changes. Created ids are listed in createdObjects. Run motif_dry_run, revise, then Finalize; only a person can Apply."))) { Requests = [typeof(ComposeAuthorTextRequest)] },
        new("motif_decide_analysis",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(
                ("draft", Schema.String("The draft name from motif_start_proposal."), true),
                ("decision", Schema.String("The decision to record.", "approve", "disapprove", "unknown", "misspelled", "clear-misspelled", "add-reading"), true),
                ("analysis", Schema.String("Id of a stored analysis; required for approve, disapprove and unknown."), false),
                ("wordform", Schema.String("Id of a wordform; required for misspelled, clear-misspelled and add-reading."), false),
                ("intended_form", Schema.Object(
                    ("form", Schema.String("The intended spelling."), true),
                    ("writingSystem", Schema.String("BCP 47 tag of the writing system the form is in."), true)), false),
                ("note", Schema.String("Evidence note for misspelled and clear-misspelled."), false),
                ("morphs", Schema.Array("Ordered morphs of the parser reading to store as unknown; required for add-reading.",
                    Schema.Object(
                        ("form", Schema.String("Id of the allomorph."), false),
                        ("msa", Schema.String("Id of the morphosyntactic analysis."), false),
                        ("inflType", Schema.String("Id of the inflectional type."), false),
                        ("guessedString", Schema.String("Surface text of a guessed morph with no allomorph."), false))), false)),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.ComposeEditAnalysisDecision(new(
                c.ProjectPath, c.ProductVersion, a.Required("draft"), a.IntentJson("decision", "analysis", "wordform", "morphs", "intendedForm", "note"))),
                r => $"Draft now has {r.OperationCount} changes. Run motif_dry_run, revise, then Finalize; only a person can Apply."))) { Requests = [typeof(ComposeEditAnalysisDecisionRequest)] },
        new("motif_parsimony_record_types",
            string.Empty,
            AgentClass.Read,
            Schema.Object(),
            true,
            true,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ParsimonyCommands.ListNotebookRecordTypes(
                new(c.ProjectPath, c.ProductVersion))))) { Requests = [typeof(ListNotebookRecordTypesRequest)] },

        new("motif_dispose_parsimony_finding",
            string.Empty,
            AgentClass.Draft,
            Schema.Object([
                ("report_id", Schema.String("Id of a stored Parsimony Report from this project."), true),
                ("finding_id", Schema.String("Exact finding id returned by that Report."), true),
                ("disposition", Schema.String("The proposed decision.", "fix", "keep", "ask", "defer"), true),
                ("record_type_id", Schema.String("Portable id from motif_parsimony_record_types."), true),
                ("draft", Schema.String("Draft name from motif_start_proposal."), true),
                ("reason", Schema.String("Optional explanation, stored with the readable record."), false),
                ("question", Schema.String("Required only when disposition is ask."), false),
            ]),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ParsimonyCommands.RecordDisposition(
                new(c.ProjectPath, c.ProductVersion, a.Required("report_id"), a.Required("finding_id"),
                    a.Required("disposition"), a.Required("record_type_id"), a.Required("draft"),
                    a.Optional("reason"), a.Optional("question"))),
                r => $"Draft now has {r.OperationCount} operations. Run motif_dry_run on the Draft, revise, then Finalize."))) { Requests = [typeof(RecordParsimonyDispositionFromFindingRequest)] },

        new("motif_set_gloss",
            string.Empty,
            AgentClass.Draft,
            Schema.Object([("draft", Schema.String("The draft name from motif_start_proposal."), true),
                ("sense", Schema.String("Id of the sense."), true),
                ("ws", Schema.String("Writing system tag of the gloss."), true),
                ("text", Schema.String("The new gloss."), true)]),
            false,
            true,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.AddSetGloss(new AddSetGlossRequest(
                c.ProjectPath, c.ProductVersion, a.Required("draft"), a.Required("sense"), a.Required("ws"),
                a.Required("text")))))) { Requests = [typeof(AddSetGlossRequest)] },

        new("motif_remove_operations",
            string.Empty,
            AgentClass.Draft,
            Schema.Object([("draft", Schema.String("The draft name."), true),
                ("operation_ids", Schema.StringArray("Operation ids to remove."), true)]),
            false,
            true,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.RemoveOperations(new RemoveOperationsRequest(
                c.ProjectPath, c.ProductVersion, a.Required("draft"), a.RequiredList("operation_ids"), Force: false))))) { Requests = [typeof(RemoveOperationsRequest)] },

        // Evaluate
        new("motif_dry_run",
            string.Empty,
            AgentClass.Evaluate,
            Schema.Object([("proposal", Schema.String("The proposal id."), true),
                ("job", Schema.String("A job id from an earlier 'running' result, to keep waiting for it."), false),
                ("wait_seconds", Schema.Integer("How long to wait for the result. Default 40.", 1, 300), false),
                ("wait_terminal", Schema.Boolean("Cancel the job on timeout and wait for its execution to end."), false),
                ("effects", Schema.Boolean("Include the complete operation and effects lists in the result."), false),
                ("no_background", Schema.Boolean("True queues no Parsimony Baseline bundle job when the Dry Run runs, so nothing commits after the tool returns."), false),
                ..Schema.Verbosity()]),
            false,
            false,
            true,
            false,
            DryRun) { Requests = [typeof(EnqueueDryRunRequest), typeof(WaitForDryRunRequest)],
                FieldNames = new Dictionary<string, string?>
                {
                    ["ProposalId"] = "proposal", ["JobId"] = "job", ["Timeout"] = "wait_seconds",
                    ["WaitForTerminal"] = "wait_terminal",
                    ["NoBackground"] = "no_background",
                } },

        new("motif_trial",
            string.Empty,
            AgentClass.Evaluate,
            Schema.Object([("action", Schema.String("Run, read or explicitly refresh a report.", "run", "read", "refresh-report"), false),
                ("words", Schema.StringArray("Words to parse."), false),
                ("words_file", Schema.String("Path to a UTF-8 word list."), false),
                ("negative_words", Schema.StringArray("Attested counterexamples that should not parse."), false),
                ("review_sets", Schema.StringArray("Named review sets to include."), false),
                ("expect_loss", Schema.StringArray("Words the change intends to lose, frozen when the Trial is queued. They are reported in the saved gate and do not make it a loss; any other lost word does. A resumed Trial cannot change them."), false),
                ("expect_gold_doubled", Schema.StringArray("Gold words allowed to gain a Reading, each as the word, a tab and the reason, frozen when the Trial is queued. They are reported and do not hold the report. A resumed Trial cannot change them."), false),
                ("expect_capped", Schema.StringArray("Words expected to stop at the parser work limit, frozen when the Trial is queued. Each is always measured; one that stops at the limit is reported as expected-capped and does not fail the gate, one that parses within it is reported as declared-capped-but-parsed, and any other word that stops at the limit still fails. A resumed Trial cannot change them."), false),
                ("expect_declared_sets", Schema.String("With action refresh-report: the declared-sets digest the Trial must have gated (the digest in its report's declaredGate.declaredSets and the receipt); a different one is refused with trial.declared-sets-mismatch and nothing is produced."), false),
                ("touched", Schema.Boolean("True makes finding the words the edited objects touch required; a Trial with words adds them (100, or 500 when asked) unless no_touched. Not with job."), false),
                ("no_touched", Schema.Boolean("True measures exactly the words given. Not with job."), false),
                ("no_base_sample", Schema.Boolean("True measures exactly the words given in words or wordsFile and adds no review word set: a working-set Trial for a development loop, recorded as sample working-set. It is never a gate and is compared only with another working-set Trial over the same list. Needs words; not with negative_words, review_sets or job."), false),
                ("no_background", Schema.Boolean("True keeps the Trial foreground only: any Baseline recapture runs inline and no Parsimony job is queued after the Trial commits, so nothing commits after the tool returns. Not with job."), false),
                ("wait_seconds", Schema.Integer("How long to wait. Default 40.", 1, 300), false),
                ("wait_terminal", Schema.Boolean("Cancel the job on timeout and wait for its execution to end."), false),
                ..TrialReviewTools.ReadArgumentSchema()]),
            false,
            false,
            false,
            false,
            Trial) { Requests = [typeof(EnqueueTrialRequest), typeof(WaitForJobRequest), typeof(ReviewReadRequest)], OutputSchema = TrialReviewTools.OutputSchema,
                FieldNames = new Dictionary<string, string?>(TrialReviewTools.ReadFieldNames)
                {
                    ["Words"] = "words", ["NegativeWords"] = "negative_words",
                    ["Timeout"] = "wait_seconds", ["WaitForTerminal"] = "wait_terminal",
                    ["Scope"] = null, ["AllWords"] = null,
                    ["ExpectedDraftRevision"] = null, ["Limits"] = null, ["BaselineAssessmentIds"] = null,
                    ["ReviewSetIds"] = null, ["ExpectedLosses"] = "expect_loss", ["ExpectedGoldDoubled"] = "expect_gold_doubled", ["ExpectedCapped"] = "expect_capped", ["NoBackground"] = "no_background",
                    ["NoBaseSample"] = "no_base_sample", ["Touched"] = "touched", ["NoTouched"] = "no_touched", ["Siblings"] = null,
                    ["ProjectKey"] = null, ["EffectiveDetail"] = null, ["EffectiveSide"] = null,
                } },

        new("motif_try_word",
            string.Empty,
            AgentClass.Evaluate,
            Schema.Object([("word", Schema.String("The word to parse."), true),
                ("proposal", Schema.String("A proposal id: parse the word with that Draft or Proposal's changes, in the copy of its latest motif_trial. Omit to parse against the current Baseline."), false),
                ..Schema.Verbosity()]),
            false,
            true,
            true,
            true,
            (c, a, ct) => Task.FromResult(TryWord(c.ProjectPath, a.Required("word"), a.Optional("proposal"),
                a.Optional("detail") == "detailed", ct, c.ParserPath)))
            { Requests = [typeof(WordTraceRequest)] },

        new("motif_explain_parse",
            string.Empty,
            AgentClass.Evaluate,
            Schema.Object([("word", Schema.String("The word to explain."), true),
                ("at", Schema.String("'baseline' (default) for the current Baseline, or a proposal id for that Draft or Proposal's latest Trial copy."), false),
                ("max_paths", Schema.Integer("Most terminal paths to show; default 16.", 1, 64), false)]),
            false,
            true,
            true,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(
                RejectionTraceQuery.Parse(new ParseTraceRequest(c.ProjectPath, a.Required("word"), a.Optional("at"),
                    a.OptionalInt("max_paths")), c.ParserPath, ct),
                _ => "A path with attribution 'unknown' has no recorded stop; do not guess one. Fix the first named stop, then call motif_try_word.")))
            { Requests = [typeof(ParseTraceRequest)], FieldNames = new Dictionary<string, string?> { ["Word"] = "word", ["At"] = "at", ["TimeoutMs"] = "timeout_ms", ["MaxWork"] = "max_work", ["MaxPaths"] = "max_paths", ["ProjectPath"] = null } },

        new("motif_why_not",
            string.Empty,
            AgentClass.Evaluate,
            Schema.Object([("word", Schema.String("The word that did not parse as expected."), true),
                ("expect", Schema.StringArray("One to 16 expected morph sequences. Write each as morph ids in surface order, ',' between " +
                    "positions and '|' between choices at a position, such as 'kib,ak|ik,ek'. Name an entry by FieldWorks identity as " +
                    "'entryGuid:msaGuid' (a GUID or a Motif id), check an id's identity with 'id=entryGuid:msaGuid', and pin an " +
                    "allomorph with 'id@allomorphId'. One call reads candidates by id or by guid alone, not both."), true),
                ("at", Schema.String("'baseline' (default) for the current Baseline, or a proposal id for that Draft or Proposal's latest Trial copy."), false)]),
            false,
            true,
            true,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(
                WhyNotQuery.Explain(new WhyNotRequest(c.ProjectPath, a.Required("word"), a.RequiredList("expect"), a.Optional("at")),
                    c.ParserPath, ct),
                _ => "A rejected candidate names the first failing constraint and the grammar object it is about; an unknown one says why PanGloss " +
                    "could not tell, so do not guess a cause. Fix the first named failure, then call motif_try_word.")))
            { Requests = [typeof(WhyNotRequest)], FieldNames = new Dictionary<string, string?> { ["Word"] = "word", ["Expect"] = "expect", ["At"] = "at", ["ProjectPath"] = null } },

        new("motif_forms_explain",
            string.Empty,
            AgentClass.Evaluate,
            Schema.Object([("morpheme", Schema.String("The root: an entry guid or Motif id, 'entryGuid:msaGuid', or a form in the lexicon. Give this or word."), false),
                ("with", Schema.StringArray("Morphemes to generate with the root, in order, each named like the root. Only with morpheme."), false),
                ("word", Schema.String("A word to parse; each of its analyses is generated from its own morphemes. Give this or morpheme."), false),
                ("at", Schema.String("'baseline' (default) for the current Baseline, or a proposal id for that Draft or Proposal's latest Trial copy."), false),
                ("timeout_ms", Schema.Integer("Deadline for each generate request in milliseconds, 1 to 240000; default 30000. Past it the result is incomplete with stopReason 'deadline'.", 1, 240000), false),
                ("max_work", Schema.Integer("Lowers PanGloss's generation work cap for each request; omitted leaves PanGloss's own cap. Past it the result is incomplete with stopReason 'work_limit'.", 1, int.MaxValue), false)]),
            true,
            true,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(
                FormsExplainQuery.Explain(new FormsExplainRequest(c.ProjectPath, a.Optional("morpheme"), a.List("with"),
                    a.Optional("word"), a.Optional("at"), a.OptionalInt("timeout_ms"), a.OptionalInt("max_work")), c.ParserPath, ct),
                _ => "complete:false means PanGloss stopped at stopReason, so a missing form is not an impossible one; " +
                    "do not claim a form cannot occur from an incomplete result.")))
            { Requests = [typeof(FormsExplainRequest)], FieldNames = new Dictionary<string, string?> { ["Morpheme"] = "morpheme", ["With"] = "with", ["Word"] = "word", ["At"] = "at", ["TimeoutMs"] = "timeout_ms", ["MaxWork"] = "max_work", ["ProjectPath"] = null } },

        new("motif_why_lost",
            string.Empty,
            AgentClass.Evaluate,
            Schema.Object([("word", Schema.String("The word that lost a Reading in the Trial."), true),
                ("proposal", Schema.String("The proposal id whose latest Trial copy to compare with the Baseline."), true),
                ("max_paths", Schema.Integer("Most terminal paths to read per side; default 64.", 1, 64), false)]),
            false,
            true,
            true,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(
                WhyLostQuery.Compare(new WhyLostRequest(c.ProjectPath, a.Required("word"), a.Required("proposal"),
                    a.OptionalInt("max_paths")), c.ParserPath, ct),
                _ => "A cause marked 'not-recorded' means PanGloss recorded no stop for that Reading; do not guess one. " +
                    "A recorded cause names the form that was blocked, the form that blocked it and the Proposal operations that overlap it, which is not a cause.")))
            { Requests = [typeof(WhyLostRequest)], FieldNames = new Dictionary<string, string?> { ["Word"] = "word", ["ProposalId"] = "proposal", ["MaxPaths"] = "max_paths", ["ProjectPath"] = null } },

        new("motif_job",
            string.Empty,
            AgentClass.Read,
            Schema.Object([("job", Schema.String("The job id."), true)]),
            true,
            true,
            false,
            false,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(JobCommands.Show(
                new ShowJobRequest(c.ProjectPath, a.Required("job"), c.ProductVersion))))) { Requests = [typeof(ShowJobRequest)] },

        // Finalize
        new("motif_finalize_proposal",
            string.Empty,
            AgentClass.Draft,
            Schema.Object([("draft", Schema.String("The draft name."), true),
                ("expected_revision", Schema.String("The revision you last read, to refuse if the draft changed."), false)]),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalCommands.Finalize(new FinalizeRequest(
                c.ProjectPath, c.ProductVersion, a.Required("draft"), a.Optional("expected_revision"))),
                r => $"Proposal {r.ProposalId} is ready for the linguist to review in Motif. Tell them its label."))) { Requests = [typeof(FinalizeRequest)] },

        new("motif_withdraw_proposal",
            string.Empty,
            AgentClass.Draft,
            Schema.Object([("proposal", Schema.String("The id of the Proposal you started and now take back."), true)]),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalLifecycleCommand.Withdraw(
                new WithdrawProposalRequest(c.ProjectPath, a.Required("proposal"))),
                r => $"Proposal {r.ProposalId} is withdrawn. The linguist sees it as withdrawn and may reopen it."))) { Requests = [typeof(WithdrawProposalRequest)] },

        new("motif_set_rationale",
            string.Empty,
            AgentClass.Draft,
            Schema.Object([("proposal", Schema.String("The full Proposal id, as motif_start_proposal or motif_proposals returned it."), true),
                ("rationale", Schema.String("What this Proposal changes and why, in FieldWorks Markdown. Write a word or morpheme of the language as [form]{.v}, or [form]{ws=code} for another writing system, so it links to its writing system; backticks are plain text. Replaces the earlier text and returns its findings; a Draft with findings cannot be finalized, and a Ready Proposal refuses them and keeps its last clean Rationale."), true),
                ("author", Schema.String("What you call yourself, such as 'Claude (Opus 5.5)'. Shown beside the text as a label only."), false)]),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalTexts.SetRationale(new SetRationaleRequest(
                c.ProjectPath, c.ProductVersion, a.Required("proposal"), a.Required("rationale"),
                a.Optional("author"), a.Optional("author") is null ? null : Environment.UserName)),
                r => r.Findings.Count == 0
                    ? "Finalize or keep composing; the person reads this text beside the changes."
                    : "Saved, but Finalize is refused until these are fixed with motif_set_rationale: " + Listed(r.Findings)))) {
            Requests = [typeof(SetRationaleRequest)],
        },

        new("motif_add_comment",
            string.Empty,
            AgentClass.Draft,
            Schema.Object([("proposal", Schema.String("The full Proposal id, as motif_start_proposal or motif_proposals returned it."), true),
                ("comment", Schema.String("Your Comment in FieldWorks Markdown, such as an answer to the person. Write a word or morpheme of the language as [form]{.v}, or [form]{ws=code} for another writing system, so it links to its writing system; backticks are plain text. Its findings come back but never block."), true),
                ("author", Schema.String("What you call yourself, such as 'Claude (Opus 5.5)'. Shown beside the Comment as a label only, never checked."), true)]),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalComments.Add(new AddCommentRequest(
                c.ProjectPath, c.ProductVersion, a.Required("proposal"), a.Required("comment"), Environment.UserName,
                a.Required("author"))),
                r => "The Comment is on the Proposal. You cannot edit or delete it; add another to correct it." +
                    (r.Findings.Count == 0 ? "" : " A reader would see these as wrong: " + Listed(r.Findings))))) {
            Requests = [typeof(AddCommentRequest)],
            FieldNames = new Dictionary<string, string?>
            {
                ["ProposalId"] = "proposal", ["Text"] = "comment", ["AuthorLabel"] = "author", ["PersonName"] = null,
            },
        },

        new("motif_proposals",
            string.Empty,
            AgentClass.Read,
            Schema.Object([("proposal", Schema.String("A Draft name or Proposal id to show in full. Omit to list."), false),
                ("include_set_aside", Schema.Boolean("Also list applied, rejected, superseded and deferred."), false),
                ("status", Schema.String("List only Proposals in this status, open or closed.", ProposalStandingsCommand.Statuses.ToArray()), false),
                ("current", Schema.Boolean("With proposal: also read the value each change's field holds in the saved project now, before any Trial."), false),
                ("records", Schema.Boolean("With proposal: list a record import's files, one row each (path, record, kind, create or update, operations, batch edges), instead of its operations."), false),
                ("sort", Schema.String("With records: order the rows by path (the default), kind or batch-edges."), false),
                ("refused", Schema.Boolean("With records: list only the files the import refused."), false),
                ..Schema.Paging(), ..Schema.Verbosity()]),
            true,
            true,
            true,
            true,
            (c, a, ct) => Task.FromResult(a.Optional("proposal") is { } id
                ? ToolOutcome.From(ProposalCommands.Show(new ShowProposalRequest(c.ProjectPath, c.ProductVersion, id, a.Flag("current"),
                    a.Flag("records") || a.Optional("sort") is not null || a.Flag("refused")
                        ? new ShowRecordGrouping(a.Optional("sort") ?? "path", a.Flag("refused")) : null))
                    .Map(detail => a.HasPaging ? a.Page(detail.Window) : detail.WithTotal()))
                : ToolOutcome.From(ProposalStandingsCommand.Read(
                    new ProposalStandingsRequest(c.ProjectPath, a.Flag("include_set_aside"), a.Optional("status")), c.JobParserPath)
                    .Map(standings => a.Page(standings.Window, SIL.Motif.Contract.Responses.ResultPaging.DefaultLimit))))) { Requests = [typeof(ProposalStandingsRequest), typeof(ShowProposalRequest)] },

        new("motif_activity",
            string.Empty,
            AgentClass.Read,
            Schema.Object(),
            true,
            true,
            false,
            false,
            (c, a, ct) => Task.FromResult(Activity(c))),
        new("motif_open", string.Empty, AgentClass.Draft,
            Schema.Object(("path", Schema.String("Path to an existing FieldWorks .fwdata project."), true)),
            false, true, false, true,
            (c, a, ct) => Task.Run(() => OpenProject(a), ct))
            { Requests = [typeof(OpenRequest)], NeedsProject = false },
        new("motif_list_projects", string.Empty, AgentClass.Read, Schema.Object(), true, true, false, false,
            (c, a, ct) => Task.FromResult(ToolOutcome.Ok(System.Text.Json.JsonSerializer.SerializeToNode(
                KnownProjectsQuery.List(), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!)))
            { NeedsProject = false },
        new("motif_assess", string.Empty, AgentClass.Evaluate,
            Schema.Object([("words", Schema.StringArray("Words to assess; omit for the Default Selection."), false),
                ("words_file", Schema.String("Path to a UTF-8 file with one word per line, or word, a tab, then a count, instead of words; counts are used only when the file is saved with the Selection."), false),
                ("assessment", Schema.String(
                    "A stored Assessment id from an earlier result: page its words instead of measuring again."), false),
                ("cursor", Schema.String("Opaque cursor from a previous response's nextCursor; omit for the first page."), false),
                ("no_background", Schema.Boolean("True runs any Baseline recapture in the foreground only: no Source index or Parsimony job is queued and no runner is woken, so nothing commits after the tool returns."), false),
                ..Schema.Verbosity()]), false, false, true, true,
            (c, a, ct) => Task.Run(() => AssessWords(c, a, ct), ct))
            { Requests = [typeof(AssessRequest)],
                FieldNames = new Dictionary<string, string?>
                {
                    ["Selection"] = null, ["PerWordLimitMs"] = null, ["PerWordParserWorkLimit"] = null,
                    ["ReplaceAssessmentId"] = null, ["FullObjectTimingDetail"] = null, ["BudgetSeconds"] = null,
                    ["Collect"] = null, ["NoBackground"] = "no_background",
                } },
        new("motif_difference", string.Empty, AgentClass.Read,
            Schema.Object(("proposal", Schema.String("Proposal for the report."), false),
                ("report", Schema.String("Exact Trial report id."), false),
                ("detail", Schema.String("Report disclosure level.", "summary", "failures", "full"), false),
                ("section", Schema.String("Report section."), false),
                ("set", Schema.String("Review set."), false),
                ("outcome", Schema.String("Outcome selector."), false),
                ("flag", Schema.String("Flag selector."), false),
                ("filter", Schema.String("Case filter."), false),
                ("word", Schema.String("Exact word selector."), false),
                ("case", Schema.String("Exact case selector."), false),
                ("side", Schema.String("Trace side.", "before", "after"), false),
                ("cursor", Schema.String("Report page continuation."), false),
                ("limit", Schema.Integer("Page size, maximum 200.", 1, 200), false)), true, true, false, true,
            (c, a, ct) => Task.FromResult(TrialReviewTools.Difference(c, a))) { OutputSchema = TrialReviewTools.OutputSchema },
        new("motif_proposal_difference", string.Empty, AgentClass.Read,
            Schema.Object(("proposal", Schema.String("Proposal whose newest saved Difference to read; the response lists every " +
                    "Difference the Proposal has saved with its Text and reference."), false),
                ("difference", Schema.String("Saved Difference id; takes precedence over proposal."), false),
                ("text", Schema.String("With a proposal, read its Difference for this Text GUID."), false),
                ("reference", Schema.String("With a proposal, read its Difference against these decisions.",
                    [SIL.Motif.Contract.Requests.ProposalDifferenceReferences.Human,
                     SIL.Motif.Contract.Requests.ProposalDifferenceReferences.SourceValidated]), false),
                ("could_be_bad", Schema.Boolean("List only words filed under a could-be-bad category."), false),
                ("bucket", Schema.String("Category code that listed words must have.",
                    Enum.GetValues<SIL.Motif.Contract.Responses.ProposalDifferenceBucket>()
                        .Select(SIL.Motif.Worker.Store.ProposalDifferenceRepository.BucketName).ToArray()), false),
                ("limitation", Schema.String("Limitation code that either side of a listed word must carry.",
                    Enum.GetValues<SIL.Motif.Contract.Responses.HumanAgreementLimitation>()
                        .Select(SIL.Motif.Worker.Store.ProposalDifferenceRepository.LimitationName).ToArray()), false),
                ("word", Schema.String("One exact word to list; cursor and limit then page its places in the Text."), false),
                ("before_state", Schema.String("Approval state a listed word had before the Proposal.", ApprovalStates), false),
                ("after_state", Schema.String("Approval state a listed word has after the Proposal.", ApprovalStates), false),
                ("cursor", Schema.String("Opaque cursor from a previous response's nextCursor; omit for the first page."), false),
                ("limit", Schema.Integer("Page size, maximum 200.", 1, 200), false)), true, true, false, true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalDifferenceCommands.Show(new ProposalDifferenceShowRequest(
                c.ProjectPath, a.Optional("proposal"), a.Optional("difference"), a.Flag("could_be_bad"), a.Optional("bucket"),
                a.Optional("before_state"), a.Optional("after_state"), a.Optional("cursor"), a.Int("limit", 25),
                a.Optional("limitation"), a.Optional("word"),
                a.Optional("text"), a.Optional("reference"))))))
            { Requests = [typeof(ProposalDifferenceShowRequest)] },
        new("motif_difference_produce", string.Empty, AgentClass.Evaluate,
            Schema.Object(("proposal", Schema.String("Proposal whose completed Trial is compared."), true),
                ("text", Schema.String("GUID of the Text whose recorded decisions are compared."), true),
                ("job", Schema.String("Completed Trial job id; omit for the newest completed Trial."), false),
                ("reference", Schema.String("Decisions to compare against: human (default) or those a program staged from cited sources.",
                    [SIL.Motif.Contract.Requests.ProposalDifferenceReferences.Human,
                     SIL.Motif.Contract.Requests.ProposalDifferenceReferences.SourceValidated]), false)),
            false, false, false, true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProduceDifference(
                new ProposalDifferenceProduceRequest(c.ProjectPath, a.Required("proposal"), a.Required("text"),
                    a.Optional("job")),
                a.Optional("reference") ?? SIL.Motif.Contract.Requests.ProposalDifferenceReferences.Human))))
            { Requests = [typeof(ProposalDifferenceProduceRequest)] },
        new("motif_decision_evidence", string.Empty, AgentClass.Read,
            Schema.Object(("subject", Schema.String(
                    "Wordform or analysis id to read the evidence for; omit to list records, counted by tier first."), false),
                ("tier", Schema.String("When listing, only records of this tier.",
                    SIL.Motif.Contract.Model.DecisionEvidence.Tiers.ToArray()), false),
                ("cursor", Schema.String("Opaque cursor from a previous response's nextCursor; omit for the first page."), false),
                ("limit", Schema.Integer("Page size when listing, maximum 500.", 1, 500), false)), true, true, true, false,
            (c, a, ct) => Task.FromResult(a.Optional("subject") is { } subject
                ? ToolOutcome.From(ProposalCommands.EvidenceShow(new EvidenceShowRequest(c.ProjectPath, c.ProductVersion, subject)))
                : ToolOutcome.From(ProposalCommands.EvidenceList(new EvidenceListRequest(c.ProjectPath, c.ProductVersion,
                    a.Optional("tier"), a.Optional("cursor"), a.Int("limit", 50))))))
            { Requests = [typeof(EvidenceShowRequest), typeof(EvidenceListRequest)] },
        ..ParsimonyTools.All,
    ];

    private static JsonObject ProgressTextIds() => new()
    {
        ["type"] = "array", ["maxItems"] = 200,
        ["items"] = new JsonObject { ["type"] = "string", ["format"] = "uuid" },
        ["description"] = "Text GUIDs; omit or leave empty to select every Text.",
    };

    private static ToolOutcome ReadProgress(string project, ToolArgs arguments)
    {
        ProgressScope? scope;
        try
        {
            scope = JsonSerializer.Deserialize<ProgressScope>(arguments.RequiredObject("scope").ToJsonString(),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
        catch (JsonException)
        {
            throw new ToolArgumentException("tool.invalid-argument", "Scope must contain valid fields and no unknown fields.");
        }
        if (scope is null) throw new ToolArgumentException("tool.invalid-argument", "A Progress scope is required.");
        if (scope.Kind == "source" && scope.Source is not null && scope.Texts is null && arguments.Optional("since_revision") is null)
            return ToolOutcome.From(SourceProgressQuery.Query(project, scope.Source, arguments.Optional("detail") ?? "summary",
                arguments.Int("limit", 50), arguments.Optional("cursor")));
        return ToolOutcome.From(ProgressQuery.Query(new ProgressRequest(project, scope,
            arguments.Optional("detail") ?? "summary", arguments.Int("limit", 50), arguments.Optional("cursor"),
            arguments.Optional("since_revision"))));
    }

    private static string FeatureStructureIntent(ToolArgs a)
    {
        var intent = new JsonObject { ["msa"] = a.Required("msa") };
        if (a.Optional("side") is { } side) intent["side"] = side;
        return intent.ToJsonString();
    }

    private static string[] ApprovalStates =>
    [
        .. Enum.GetValues<SIL.Motif.Contract.Responses.HumanAgreementApprovalState>()
            .Select(SIL.Motif.Worker.Store.ProposalDifferenceRepository.ApprovalStateName)
            .Append("unavailable").Distinct(StringComparer.Ordinal),
    ];

    private static JsonObject MetathesisRuleSchema()
    {
        JsonObject Switch(string description)
        {
            var item = Schema.Object(
                ("phoneme", Schema.String("Phoneme id in the first phoneme set."), false),
                ("naturalClass", Schema.String("Natural class id owned by this project's phonological data."), false));
            item["description"] = description;
            return item;
        }
        var contexts = NaturalClassContexts();
        contexts["maxItems"] = 8;
        var placement = Schema.Object(("after", Schema.String("Adjacent existing rule before the insertion gap."), false),
            ("before", Schema.String("Adjacent existing rule after the insertion gap."), false));
        return Schema.Object(("draft", Schema.String("Draft name."), true),
            ("name", Schema.String("Rule name."), true),
            ("direction", Schema.String("Rule scan direction or application mode.",
                "left-to-right", "right-to-left", "simultaneous"), true),
            ("left", contexts.DeepClone().AsObject(), false),
            ("left_switch", Switch("The phoneme or natural class that moves to the right switch position."), true),
            ("middle", Switch("The optional context between the switches, which stays in place."), false),
            ("middle_with", Schema.String("Whether the middle belongs to the left or right switch; defaults to left.", "left", "right"), false),
            ("right_switch", Switch("The phoneme or natural class that moves to the left switch position."), true),
            ("right", contexts.DeepClone().AsObject(), false),
            ("placement", placement, false));
    }

    private static JsonObject RuleComposerSchema()
    {
        var item = Schema.Object(("phoneme", Schema.String("Phoneme id in the first phoneme set."), false),
            ("naturalClass", Schema.String("Natural class id owned by this project's phonological data."), false));
        var variables = Schema.Array("Alpha references; use one variable name for one feature throughout the rule.",
            Schema.Object(("variable", Schema.String("Variable name; reads return the stored constraint identity."), true),
                ("feature", Schema.String("Closed phonological feature id."), true),
                ("polarity", Schema.String("Agreement (+) or disagreement (-); defaults to +.", "+", "-"), false)));
        item["properties"]!["variables"] = variables.DeepClone();
        var changedItems = Schema.Array("Up to eight ordered phoneme or natural-class items; empty means insertion or deletion.", item);
        changedItems["maxItems"] = 8;
        var outputItems = changedItems.DeepClone().AsObject();
        outputItems["items"]!["properties"]!["change"] = Schema.Array("Feature values to set on the matched segment, preserving its other features; Output only.",
            Schema.Object(("feature", Schema.String("Closed phonological feature id."), true),
                ("value", Schema.String("Value id belonging to that feature."), true)));
        var contexts = NaturalClassContexts();
        contexts["maxItems"] = 8;
        var contextProperties = contexts["items"]!.AsObject()["properties"]!.AsObject();
        contextProperties["variables"] = variables.DeepClone();
        contextProperties["optional"] = new JsonObject
        {
            ["type"] = "boolean",
            ["description"] = "A phoneme or natural class that may be absent (zero or one time). Use instead of minimum and maximum.",
        };
        contextProperties["minimum"] = Schema.Integer("Fewest repeats of a phoneme or natural class; with maximum.", 0, 100);
        contextProperties["maximum"] = Schema.Integer("Most repeats of a phoneme or natural class, or -1 for no limit.", -1, 100);
        var outcomes = Schema.Array("One or more ordered outcomes, each with its own Output, contexts and applicability. Use instead of output/left/right.",
            Schema.Object(("output", outputItems.DeepClone().AsObject(), true),
                ("left", contexts.DeepClone().AsObject(), false), ("right", contexts.DeepClone().AsObject(), false),
                ("requiredFeatures", Schema.Array("Exception feature or inflection class ids all required for this outcome.", Schema.String("Feature id.")), false),
                ("excludedFeatures", Schema.Array("Exception feature or inflection class ids none of which may occur for this outcome.", Schema.String("Feature id.")), false),
                ("inputCategories", Schema.Array("Input category ids; an empty list admits every category.", Schema.String("Category id.")), false)));
        outcomes["minItems"] = 1;
        var schema = Schema.Object(("draft", Schema.String("Draft name."), true),
            ("name", Schema.String("Rule name."), true),
            ("direction", Schema.String("Rule scan direction or application mode.",
                "left-to-right", "right-to-left", "simultaneous"), true),
            ("input", changedItems.DeepClone().AsObject(), true),
            ("output", outputItems, false),
            ("right_hand_sides", outcomes, false),
            ("left", contexts.DeepClone().AsObject(), false),
            ("right", contexts.DeepClone().AsObject(), false),
            ("input_categories", Schema.Array("Single-outcome shorthand only: part-of-speech ids (with their subcategories) the rule applies to, Black 6.1.2.2.1; FieldWorks stores required categories only. Use inputCategories inside rightHandSides for several outcomes.", Schema.String("Category id.")), false),
            ("placement", Schema.Object(("after", Schema.String("Adjacent existing rule before the insertion gap."), false),
                ("before", Schema.String("Adjacent existing rule after the insertion gap."), false)), false));
        schema["oneOf"] = new JsonArray(
            new JsonObject { ["required"] = new JsonArray("output"), ["not"] = new JsonObject { ["required"] = new JsonArray("right_hand_sides") } },
            new JsonObject { ["required"] = new JsonArray("right_hand_sides"), ["not"] = new JsonObject
                { ["anyOf"] = new JsonArray(new JsonObject { ["required"] = new JsonArray("output") },
                    new JsonObject { ["required"] = new JsonArray("left") }, new JsonObject { ["required"] = new JsonArray("right") }, new JsonObject { ["required"] = new JsonArray("input_categories") }) } });
        return schema;
    }

    private static (string Verb, JsonObject Schema)[] StepIntentSchemas(IReadOnlyList<AgentTool> tools, bool forCompose)
    {
        var typedIntents = ProposalCommands.ComposerDescriptors
            .Where(composer => forCompose ? composer.InCompose : composer.InBatch)
            .Select(ComposerTools.BatchIntentSchema);
        var supportedIntents = BatchComposerVerbs
            .Select(verb =>
            {
                var command = CommandCatalog.All.SingleOrDefault(candidate => candidate.Name == verb)
                    ?? throw new InvalidOperationException($"Batch composer '{verb}' is missing from the command catalog.");
                if (command.ResponseType != typeof(ComposedOperationsResponse))
                    throw new InvalidOperationException($"Batch composer '{verb}' does not return composed operations.");
                var tool = tools.SingleOrDefault(candidate => candidate.Requests.Contains(command.RequestType))
                    ?? throw new InvalidOperationException($"Batch composer '{verb}' has no MCP adapter.");
                return BatchIntentSchema(verb, tool.InputSchema)
                    ?? throw new InvalidOperationException($"Batch composer '{verb}' has no structured MCP intent schema.");
            })
            .Concat(typedIntents)
            .ToArray();
        return supportedIntents;
    }

    // Repeating one change over many stems is the commonest padding, so the schema says what it usually means.
    private static JsonObject ForEachSchema()
    {
        var schema = Schema.Object(("targets", Schema.Array("Ids or forms; the entry becomes one intent per target, " +
            "with {target}, {target.id} and {target.form} replaced in its strings.", Schema.String("An id or a form.")), true));
        schema["description"] = "Use only if each target is a listed exception; otherwise one change on many stems " +
            "belongs in an inflection class, phonological rule, natural class or stem name.";
        return schema;
    }

    private static JsonObject ComposeBatchSchema(IReadOnlyList<AgentTool> tools)
    {
        var supportedIntents = StepIntentSchemas(tools, forCompose: false);
        var citation = Schema.Object(
            ("source", Schema.String("Where this change came from."), true),
            ("locator", Schema.String("Optional page, section or other source location."), false));
        var itemBranches = new JsonArray(supportedIntents.Select(pair => (JsonNode)Schema.Object(
            ("verb", Schema.String("Composing verb for this intent.", pair.Verb), true),
            ("intent", pair.Schema.DeepClone().AsObject(), true),
            ("citation", citation.DeepClone().AsObject(), false),
            ("forEach", ForEachSchema(), false))).ToArray());
        var item = new JsonObject
        {
            ["type"] = "object",
            ["description"] = "One structured semantic intent. Its verb selects the matching intent fields.",
            ["oneOf"] = itemBranches,
        };
        return Schema.Object(
            ("draft", Schema.String("Draft name from motif_start_proposal."), true),
            ("intents", Schema.Array("Semantic composer intents for one Draft. Referenced entity ids must come from earlier completed calls or batches; declare operation ordering and dependencies in the intents.",
                item), true),
            ("validate", Schema.Boolean("Use only to check a batch before staging it: set validate: true to compose every intent and list every refusal in facts.items without saving anything; otherwise omit it and the batch is staged."), false),
            ("project", Schema.String("Known project name or recorded .fwdata path."), true));
    }

    // A step offers every batch verb, and the composers the retiring batch leaves out.
    private static JsonObject ComposeSchema(IReadOnlyList<AgentTool> tools)
    {
        var citation = Schema.Object(
            ("source", Schema.String("Where this change came from."), true),
            ("locator", Schema.String("Optional page, section or other source location."), false));
        var branches = new JsonArray(StepIntentSchemas(tools, forCompose: true).Select(pair => (JsonNode)Schema.Object(
            ("verb", Schema.String("Composing verb for this step.", pair.Verb), true),
            ("intent", pair.Schema.DeepClone().AsObject(), true),
            ("as", Schema.String("Optional label, for compose-author-phonological-rule only, that a later step's " +
                "placement may name as @label."), false),
            ("cite", citation.DeepClone().AsObject(), false))).ToArray());
        var step = new JsonObject
        {
            ["type"] = "object",
            ["description"] = "One composer's verb and its structured intent. The verb selects the matching intent fields.",
            ["oneOf"] = branches,
        };
        return Schema.Object(
            ("draft", Schema.String("Name of the Draft from motif_start_proposal."), true),
            ("steps", Schema.Array("Composing steps, applied in order; each sees the project as the earlier ones left it. " +
                "One step and many are the same call.", step), true),
            ("remove", Schema.Array("Operation ids to remove from the Draft first, in the same all-or-nothing save.",
                Schema.String("Operation id.")), false),
            ("project", Schema.String("Known project name or recorded .fwdata path."), true));
    }

    private static ToolOutcome Compose(ServerContext context, ToolArgs arguments)
    {
        if (arguments.Copy()["steps"] is not JsonArray steps)
            throw new ToolArgumentException("tool.missing-argument", "Argument 'steps' is required and must be an array.");
        var refusals = new List<string>();
        for (var index = 0; index < steps.Count; index++)
        {
            if (steps[index] is not JsonObject step || step["verb"] is not JsonValue verbValue ||
                !verbValue.TryGetValue<string>(out var verb) || string.IsNullOrWhiteSpace(verb))
                refusals.Add($"Step {index} must have a string 'verb'.");
            else if (!BatchComposerVerbs.Contains(verb, StringComparer.Ordinal) && !ComposerTools.ComposeVerbs.Contains(verb))
                refusals.Add($"Step {index} uses unsupported verb '{verb}'.");
        }
        if (refusals.Count > 0)
            throw new ToolArgumentException("tool.invalid-argument",
                "Every step must use one of the ordinary grammar composer verbs. " + string.Join(" ", refusals));
        foreach (var step in steps)
            if (SourceAiGuard.Check(arguments.Required("draft"), step!["verb"]!.GetValue<string>()) is { } needsProposal)
                return ToolOutcome.Refused(needsProposal);
        IReadOnlyList<ComposeStepRequest> parsed;
        try
        {
            parsed = ComposeStepRequest.ParseList(steps.ToJsonString());
        }
        catch (InvalidOperationException exception)
        {
            throw new ToolArgumentException("tool.invalid-argument", exception.Message);
        }
        return ToolOutcome.From(ProposalCommands.Compose(new(context.ProjectPath, context.ProductVersion,
                arguments.Required("draft"), parsed, arguments.List("remove"))),
            result => $"Draft now has {result.OperationCount} changes from {result.Intents.Count} steps. " +
                AdvisoryNote(result) + "Dry Run the Draft, then Finalize for a person to Apply.");
    }

    // Advisories never refuse, so the summary names them for an agent that reads only the summary.
    private static string AdvisoryNote(ComposedBatchResponse result) => result.Advisories is { Count: > 0 } advisories
        ? $"{advisories.Count} advisories ({string.Join(", ", advisories.Select(advisory => advisory.Code).Distinct())}) " +
            "suggest a different model; read them before going on. "
        : "";

    private static ToolOutcome ComposeBatch(ServerContext context, ToolArgs arguments)
    {
        var input = arguments.Copy();
        if (!input.TryGetPropertyValue("intents", out var intentsNode))
            throw new ToolArgumentException("tool.missing-argument", "Argument 'intents' is required.");
        if (intentsNode is not JsonArray intents)
            throw new ToolArgumentException("tool.invalid-argument", "Argument 'intents' must be an array.");

        var refusals = new List<string>();
        for (var index = 0; index < intents.Count; index++)
        {
            if (intents[index] is not JsonObject intent ||
                !intent.TryGetPropertyValue("verb", out var verbNode) ||
                verbNode is not JsonValue verbValue ||
                !verbValue.TryGetValue<string>(out var verb) ||
                string.IsNullOrWhiteSpace(verb))
            {
                refusals.Add($"Intent {index} must have a string 'verb'.");
                continue;
            }

            if (!BatchComposerVerbs.Contains(verb, StringComparer.Ordinal) && !ComposerTools.BatchVerbs.Contains(verb))
                refusals.Add($"Intent {index} uses unsupported batch verb '{verb}'.");
        }

        if (refusals.Count > 0)
            throw new ToolArgumentException("tool.invalid-argument",
                "Every batch entry must use one of the ordinary grammar composer verbs. " + string.Join(" ", refusals));

        foreach (var intent in intents)
            if (SourceAiGuard.Check(arguments.Required("draft"), intent!["verb"]!.GetValue<string>()) is { } needsProposal)
                return ToolOutcome.Refused(needsProposal);
        return ToolOutcome.From(ProposalCommands.ComposeBatch(new(context.ProjectPath, context.ProductVersion,
                arguments.Required("draft"), arguments.IntentJson("intents"), null, arguments.Flag("validate"))),
            result => result.Validated == true
                ? $"Validated {result.IntentTotal ?? result.Intents.Count} intents: all compose cleanly and nothing was saved. Run again without validate to stage them."
                : $"Draft now has {result.OperationCount} changes from {result.IntentTotal ?? result.Intents.Count} intents; " +
                "every operation is listed. " + AdvisoryNote(result) +
                "Dry Run the Draft, then Finalize for a person to Apply.");
    }

    private static (string Verb, JsonObject Schema)? BatchIntentSchema(string verb, JsonObject toolSchema)
    {
        var sourceProperties = toolSchema["properties"]?.AsObject();
        if (sourceProperties is null || sourceProperties.ContainsKey("intent_json") || sourceProperties.ContainsKey("intentJson"))
            return null;
        var canonicalToolSchema = CanonicalizeSchema(toolSchema);
        sourceProperties = canonicalToolSchema["properties"]!.AsObject();
        var properties = new JsonObject();
        foreach (var (name, schema) in sourceProperties)
            if (name is not ("draft" or "project"))
                properties[name] = schema?.DeepClone();
        if (properties.Count == 0) return null;

        var required = new JsonArray();
        if (canonicalToolSchema["required"] is JsonArray requiredProperties)
            foreach (var name in requiredProperties.Select(value => value?.GetValue<string>())
                         .Where(name => name is not null and not ("draft" or "project")))
                required.Add(name);
        var intent = new JsonObject
        {
            ["type"] = "object",
            ["description"] = $"Structured intent for {verb}.",
            ["properties"] = properties,
            ["additionalProperties"] = false,
        };
        if (required.Count > 0) intent["required"] = required;
        foreach (var keyword in new[] { "allOf", "oneOf", "anyOf", "not" })
            if (canonicalToolSchema[keyword] is { } constraint) intent[keyword] = constraint.DeepClone();
        return (verb, intent);
    }

    private static JsonObject CanonicalizeSchema(JsonObject schema)
    {
        var canonical = schema.DeepClone().AsObject();
        if (canonical["properties"] is JsonObject sourceProperties)
        {
            var properties = new JsonObject();
            foreach (var (name, value) in sourceProperties)
                properties[CanonicalIntentName(name)] = value is JsonObject propertySchema
                    ? CanonicalizeSchema(propertySchema)
                    : value?.DeepClone();
            canonical["properties"] = properties;
        }
        if (canonical["required"] is JsonArray required)
            canonical["required"] = new JsonArray(required.Select(value =>
                (JsonNode?)JsonValue.Create(CanonicalIntentName(value!.GetValue<string>()))).ToArray());
        if (canonical["items"] is JsonObject items) canonical["items"] = CanonicalizeSchema(items);
        foreach (var keyword in new[] { "oneOf", "anyOf", "allOf" })
            if (canonical[keyword] is JsonArray branches)
                canonical[keyword] = new JsonArray(branches.Select(value =>
                    (JsonNode?)CanonicalizeSchema(value!.AsObject())).ToArray());
        if (canonical["not"] is JsonObject not) canonical["not"] = CanonicalizeSchema(not);
        if (canonical["dependentRequired"] is JsonObject dependent)
        {
            var renamed = new JsonObject();
            foreach (var (name, others) in dependent)
                renamed[CanonicalIntentName(name)] = new JsonArray(others!.AsArray()
                    .Select(other => (JsonNode)CanonicalIntentName(other!.GetValue<string>())).ToArray());
            canonical["dependentRequired"] = renamed;
        }
        return canonical;
    }

    private static string CanonicalIntentName(string name)
    {
        var parts = name.Split('_', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length < 2
            ? name
            : parts[0] + string.Concat(parts.Skip(1).Select(part => char.ToUpperInvariant(part[0]) + part[1..]));
    }

    private static JsonObject NaturalClassRelinkContexts()
    {
        var contexts = NaturalClassContexts();
        var properties = contexts["items"]!.AsObject()["properties"]!.AsObject();
        properties["boundaryMarker"] = Schema.String("Declared morpheme-boundary marker id.");
        return contexts;
    }

    private static JsonObject NaturalClassContexts()
    {
        var contexts = Schema.Contexts();
        contexts["items"]!.AsObject()["properties"]!.AsObject()["naturalClass"] =
            Schema.String("Natural class id, exact name or abbreviation; names must resolve uniquely using NFD and ordinal case-insensitive equality, without trimming. The class must have a unique abbreviation.");
        return contexts;
    }

    private static ToolOutcome ExportRecord(ServerContext context, ToolArgs args)
    {
        var path = args.Required("out");
        if (RecordImportCommand.RefuseOutsideAgentRoots(context.ProjectPath, path, Directory.GetCurrentDirectory(), forWrite: true) is { } refusal)
            return ToolOutcome.Refused(refusal);
        return ToolOutcome.From(RecordExportCommand.Run(new RecordExportRequest(
            context.ProjectPath, path, args.Optional("record_id"), args.Optional("kind"), args.OptionalBoolean("all") ?? false)));
    }

    private static ToolOutcome ImportRecord(ServerContext context, ToolArgs args)
    {
        var file = args.Optional("file");
        var dir = args.Optional("dir");
        if ((file is null) == (dir is null))
            return ToolOutcome.Refused(new Refusal(RefusalCodes.RecordImportFileOrDir, FailureReason.InvalidArgument,
                "Give --file or --dir, not both.", new Dictionary<string, string>()));
        if (RecordImportCommand.RefuseOutsideAgentRoots(context.ProjectPath, (file ?? dir)!, Directory.GetCurrentDirectory()) is { } refusal)
            return ToolOutcome.Refused(refusal);
        return ToolOutcome.From(RecordImportCommand.Run(new RecordImportRequest(
            context.ProjectPath, file, args.Optional("draft"), args.Optional("cursor"),
            args.OptionalBoolean("strict") ?? false, dir, dir is not null && (args.Has("cursor") || args.OptionalBoolean("rows") == true) ? true : null,
            args.OptionalBoolean("refused_only") == true ? true : null, null, args.Optional("source"),
            args.Optional("revision"), args.Optional("licence"), args.OptionalInt("limit"))));
    }

    private static ToolOutcome StartProposal(ServerContext context, ToolArgs args)
    {
        var draft = args.Required("draft");
        var created = ProposalCommands.New(new NewDraftRequest(
            context.ProjectPath, context.ProductVersion, draft, args.Required("label"), args.Optional("request_id")));
        if (!created.Succeeded) return ToolOutcome.Refused(created.Refusal!);
        var written = ProposalTexts.SetRationale(new SetRationaleRequest(
            context.ProjectPath, context.ProductVersion, created.Value!.ProposalId, args.Required("rationale")));
        if (!written.Succeeded) return ToolOutcome.Refused(written.Refusal!);
        var findings = written.Value!.Findings;
        return ToolOutcome.From(created, r =>
            $"Add one related change to draft '{r.DraftName}'. Read motif_guide(topic=workflow) for the inspect-to-Trial steps." +
            (findings.Count == 0 ? "" : " Fix the Rationale with motif_set_rationale before Finalize; a reader would see these as wrong: " +
                Listed(findings)));
    }

    private static string Listed(IReadOnlyList<TextFinding> findings) =>
        string.Join("; ", findings.Select(finding => $"{finding.Line}:{finding.Column} {finding.Id} {finding.Message}"));

    private static ToolOutcome OpenProject(ToolArgs args)
    {
        var fwDataPath = args.Required("path");
        var opened = ProposalCommands.Open(new OpenRequest(fwDataPath));
        if (!opened.Succeeded) return ToolOutcome.From(opened);

        var fullPath = Path.GetFullPath(fwDataPath);
        var project = new ProjectLocator(fullPath, Path.GetFileNameWithoutExtension(fullPath));
        var managedRoot = RunnerOptions.ResolveRoot();
        var workerRoot = managedRoot;
        var machineStorePath = Path.Combine(managedRoot, "motif.db");
        Exception? registrationFailure;
        try
        {
            workerRoot = Path.GetFullPath(managedRoot);
            machineStorePath = Path.Combine(workerRoot, "motif.db");
            registrationFailure = KnownProjectRecorder.TryRecord(managedRoot, project);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or
            UnauthorizedAccessException or InvalidDataException or NotSupportedException or
            Microsoft.Data.Sqlite.SqliteException)
        {
            registrationFailure = exception;
        }

        if (registrationFailure is not null)
            return ToolOutcome.Refused("project.registration-failed", FailureReason.Refused,
                "Motif opened a disposable copy of the project but could not register it as Known: " +
                registrationFailure.Message,
                new Dictionary<string, string>
                {
                    ["workerRoot"] = workerRoot,
                    ["machineStorePath"] = machineStorePath,
                    ["cause"] = registrationFailure.Message,
                });

        return ToolOutcome.From(opened);
    }

    private static ToolOutcome ReadGuide(ToolArgs args)
    {
        var topic = args.Required("topic");
        if (!EncodingGuides.Topics.Contains(topic, StringComparer.Ordinal))
            return ToolOutcome.Refused("guide.unknown-topic", FailureReason.InvalidArgument,
                $"There is no guide topic '{topic}'. Topics are: {string.Join(", ", EncodingGuides.Topics)}.");
        return ToolOutcome.Ok(new JsonObject
        {
            ["topic"] = topic,
            ["uri"] = EncodingGuides.UriPrefix + topic,
            ["guide"] = EncodingGuides.ReadTopic(topic),
        }, "Follow the guide's Trial check and ask the linguist if its evidence leaves a choice open.");
    }

    // Concise skips the slow FieldWorks project copy that only the detailed trace's links and tables need.
    private static ToolOutcome TryWord(string projectPath, string word, string? proposal, bool detailed, CancellationToken ct,
        string? parserPath)
    {
        var request = new WordTraceRequest(projectPath, word, proposal);
        // This host lives across calls, so a first word starts the resident parser (read-only).
        TryWordSessions.Enable();
        var outcome = detailed ? WordTraceQuery.Query(request, parserPath, ct) : WordTraceQuery.QueryAnswerOnly(request, ct, parserPath);
        if (!outcome.Succeeded && proposal is not null && outcome.Refusal is { Code: "trial.none" } none)
            return ToolOutcome.Refused(none.Code, none.Reason,
                $"No Trial is recorded for '{proposal}'. Run motif_trial on it first; motif_try_word parses against the copy that Trial made.");
        if (!outcome.Succeeded) return ToolOutcome.Refused(outcome.Refusal!);
        var summary = detailed
            ? (JsonObject)JsonNode.Parse(ProjectionJson.Serialize(StandaloneTraceProjection.From(outcome.Value!)))!
            : TryWordSummary.Concise(TryWordRuleNames.Named(projectPath, outcome.Value!, proposal));
        summary["tracedAgainst"] = proposal is null ? "baseline" : "proposal " + proposal + " (its latest Trial copy)";
        return ToolOutcome.From(CommandOutcome<JsonObject>.Success(summary));
    }

    private static ToolOutcome ReadGrammar(ServerContext context, ToolArgs args)
    {
        var kind = args.Optional("kind");
        if (kind is not null && !GrammarReader.Kinds.Contains(kind))
            return ToolOutcome.Refused("grammar.unknown-kind", FailureReason.InvalidArgument,
                $"'{kind}' is not a grammar kind. Kinds are: {string.Join(", ", GrammarReader.Kinds)}.");
        if (args.Optional("exact") is not null && args.Optional("query") is not null)
            return ToolOutcome.Refused("grammar-read.invalid-request", FailureReason.InvalidArgument,
                "Choose either an exact form or a name query, not both.");
        if (args.Optional("id") is not null && (args.Optional("exact") is not null || args.Optional("query") is not null))
            return ToolOutcome.Refused("grammar-read.invalid-request", FailureReason.InvalidArgument,
                "An id is read on its own; drop the exact form and name query.");
        var detailed = args.Optional("detail") == "detailed";
        var offset = args.Offset();
        var limit = args.Int("limit", 25);
        var outcome = BaselineReads.ReadAt(context.ProjectPath, args.Optional("at"), cache => kind is null
            ? GrammarReader.Summary(cache) : GrammarReader.Page(GrammarReader.Read(cache, kind, args.Optional("query"),
                detailed, args.Optional("exact"), args.Optional("id")), offset, limit));
        return ToolOutcome.From(outcome, kind is null
            ? "Pick a kind and call motif_grammar again to list it, or motif_lexicon for stems and affixes."
            : "Use these ids in changes. For detailed natural classes, pass each members[].id unchanged as " +
                "expectedMembers when editing. Page on with cursor=nextCursor while a result has one.");
    }

    private static ToolOutcome ReadLexicon(ServerContext context, ToolArgs args)
    {
        var detailed = args.Optional("detail") == "detailed";
        var filter = new LexiconFilter(args.Optional("query"), args.List("morph_type"), args.OptionalBoolean("affix"),
            args.Optional("category"), args.Optional("headword"), args.Optional("headword_contains"),
            args.OptionalBoolean("has_gloss"), args.Optional("exact"), ClassRestricted: args.OptionalBoolean("class_restricted"));
        var outcome = BaselineReads.ReadLexicon(context.ProjectPath, filter, args.Int("limit", 25), args.Offset(), detailed,
            args.Optional("at"));
        return ToolOutcome.From(outcome, "Narrow with morphType, affix, category or headword, or page on with cursor. " +
            "Concise entries carry the entry and sense ids changes need; detail=detailed adds allomorphs and grammatical info.");
    }

    private static string LexemeFormIntent(ToolArgs args)
    {
        var intent = new JsonObject
        {
            ["entry"] = args.Required("entry"),
            ["morphType"] = args.Required("morph_type"),
            ["ws"] = args.Required("ws"),
            ["text"] = args.Required("text"),
        };
        if (args.List("environments").Count > 0) intent["environments"] = new JsonArray(args.List("environments").Select(e => (JsonNode)e).ToArray());
        if (args.Flag("is_abstract")) intent["isAbstract"] = true;
        if (args.Optional("sense") is { } sense)
        {
            intent["sense"] = sense;
            intent["glossWs"] = args.Optional("gloss_ws");
            intent["glossText"] = args.Optional("gloss_text");
        }
        return intent.ToJsonString();
    }

    private static string EditAdhocProhibitionIntent(ToolArgs args) => new JsonObject
    {
        ["target"] = args.Required("target"),
        ["expectedDisabled"] = args.RequiredBoolean("expected_disabled"),
        ["disabled"] = args.RequiredBoolean("disabled"),
    }.ToJsonString();

    private static string EditAffixSlotIntent(ToolArgs args)
    {
        var intent = new JsonObject { ["target"] = args.Required("target") };
        if (args.OptionalBoolean("expected_optional") is { } expectedOptional) intent["expectedOptional"] = expectedOptional;
        if (args.OptionalBoolean("optional") is { } optional) intent["optional"] = optional;
        foreach (var field in new[] { "writingSystem", "expectedName", "name" })
            if (args.Optional(Schema.Snake(field)) is { } text) intent[field] = text;
        return intent.ToJsonString();
    }

    private static string EditAffixTemplateIntent(ToolArgs args) => new JsonObject
    {
        ["target"] = args.Required("target"),
        ["expectedPrefixSlots"] = new JsonArray(args.RequiredList("expected_prefix_slots").Select(value => (JsonNode)value).ToArray()),
        ["prefixSlots"] = new JsonArray(args.RequiredList("prefix_slots").Select(value => (JsonNode)value).ToArray()),
        ["expectedSuffixSlots"] = new JsonArray(args.RequiredList("expected_suffix_slots").Select(value => (JsonNode)value).ToArray()),
        ["suffixSlots"] = new JsonArray(args.RequiredList("suffix_slots").Select(value => (JsonNode)value).ToArray()),
    }.ToJsonString();

    private static string AuthorAffixTemplateIntent(ToolArgs args) => new JsonObject
    {
        ["category"] = args.Required("category"),
        ["name"] = args.Required("name"),
        ["ws"] = args.Required("ws"),
        ["prefixSlots"] = new JsonArray(args.RequiredList("prefix_slots").Select(value => (JsonNode)value).ToArray()),
        ["suffixSlots"] = new JsonArray(args.RequiredList("suffix_slots").Select(value => (JsonNode)value).ToArray()),
        ["final"] = args.RequiredBoolean("final"),
    }.ToJsonString();

    private static string EditInflectionalAffixIntent(ToolArgs args) => new JsonObject
    {
        ["target"] = args.Required("target"),
        ["expectedSlots"] = new JsonArray(args.RequiredList("expected_slots").Select(value => (JsonNode)value).ToArray()),
        ["slots"] = new JsonArray(args.RequiredList("slots").Select(value => (JsonNode)value).ToArray()),
    }.ToJsonString();

    private static async Task<ToolOutcome> DryRun(ServerContext context, ToolArgs args, CancellationToken cancellation)
    {
        var proposal = args.Required("proposal");
        var waitForTerminal = args.Flag("wait_terminal");
        var wait = TimeSpan.FromSeconds(Math.Clamp(args.Int("wait_seconds", 40), 1, 300));
        var job = args.Optional("job");
        if (job is null)
        {
            var queued = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(context.ProjectPath, context.ProductVersion, proposal,
                args.Flag("no_background")));
            if (!queued.Succeeded) return ToolOutcome.Refused(queued.Refusal!);
            job = queued.Value!.JobId;
        }
        var waited = await Task.Run(() => JobCommands.WaitForDryRun(new WaitForDryRunRequest(
            context.ProjectPath, context.ProductVersion, proposal, job, wait, waitForTerminal), cancellation,
            wakeRunner: context.StartRunner, wakeImmediately: true));
        if (!waited.Succeeded)
            return (waitForTerminal ? null : StillRunning(context, waited.Refusal!, job)) ?? ToolOutcome.Refused(waited.Refusal!);
        var projection = waited.Value!;
        try
        {
            var effectsFile = EffectsArtifactWriter.WriteDryRun(context.WorkerRoot, context.ProjectPath, job,
                projection);
            projection = projection with { EffectsFile = effectsFile };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            projection = projection with
            {
                Warnings = projection.Warnings.Append("The full effects file could not be written.").ToArray(),
            };
        }
        var result = JsonNode.Parse(ProjectionJson.Serialize(projection))!.AsObject();
        if (args.OptionalBoolean("effects") != true)
        {
            result.Remove("operations");
            result.Remove("effects");
        }
        result["job"] = job;
        return ToolOutcome.Ok(result, "If the changes fit, run motif_trial on sample words; if not, fix the draft first.", job);
    }

    private static ToolOutcome AssessWords(ServerContext context, ToolArgs args, CancellationToken cancellation)
    {
        var detailed = args.Optional("detail") == "detailed";
        var offset = args.Offset();
        var limit = args.Int("limit", 25);
        var stored = args.Optional("assessment");
        var named = WordListFile.Resolve(args.List("words"), args.Optional("words_file"));
        if (!named.Succeeded) return ToolOutcome.Refused(named.Refusal!);
        if (stored is not null)
        {
            if (named.Value!.Count > 0)
                throw new ToolArgumentException("tool.invalid-argument",
                    "Give either an assessment id to page or words to measure, not both.");
            var absent = CommandOutcome<JsonObject>.Refused(new Refusal("tool.not-found", FailureReason.NotFound,
                $"There is no Assessment '{stored}'. Use an id motif_assess returned."));
            return ToolOutcome.From(ProjectStoreCommand.ReadExisting(context.ProjectPath, absent, (database, _) =>
            {
                AssessmentRecord record;
                try { record = new AssessmentRepository(database).Get(stored); }
                catch (KeyNotFoundException)
                {
                    throw new ToolArgumentException("tool.not-found",
                        $"There is no Assessment '{stored}'. Use an id motif_assess returned.", FailureReason.NotFound);
                }
                if (record.Words is null)
                    throw new ToolArgumentException("tool.invalid-argument", $"'{stored}' holds no word results.");
                return CommandOutcome<JsonObject>.Success(
                    AssessSummary.PageStored(stored, record.Words, offset, limit, detailed));
            }), AssessNext(stored, offset, limit));
        }
        var outcome = TrialResults.Assess(context, named.Value!, cancellation, args.Flag("no_background"));
        if (!outcome.Succeeded) return ToolOutcome.Refused(outcome.Refusal!);
        if (outcome.Value!.InvocationId.Length == 0 && outcome.Value.AssessmentIds.FirstOrDefault() is { } reused)
        {
            var absent = CommandOutcome<JsonObject>.Refused(new Refusal("tool.not-found", FailureReason.NotFound,
                $"There is no Assessment '{reused}'. Use an id motif_assess returned."));
            return ToolOutcome.From(ProjectStoreCommand.ReadExisting(context.ProjectPath, absent, (database, _) =>
            {
                var record = new AssessmentRepository(database).Get(reused);
                var reusedPage = AssessSummary.PageStored(reused, record.Words ?? [], offset, limit, detailed);
                if (record.Invocation is { } invocation) reusedPage["invocation"] = invocation.InvocationId;
                return CommandOutcome<JsonObject>.Success(reusedPage);
            }), AssessNext(reused, offset, limit));
        }
        var page = AssessSummary.Page(outcome.Value!, offset, limit, detailed);
        return ToolOutcome.Ok(page, AssessNext(page["assessment"]?.GetValue<string>(), offset, limit));
    }

    private static string AssessNext(string? assessment, int offset, int limit) => assessment is null
        ? "Read the counts first; narrow the word list to see the rest."
        : $"Read more words with motif_assess assessment={assessment} cursor={SIL.Motif.Contract.Responses.ResultPaging.Cursor(offset + limit)} limit={limit}; " +
          "detail=detailed adds each word's readings for that page.";

    private static async Task<ToolOutcome> Trial(ServerContext context, ToolArgs args, CancellationToken cancellation)
    {
        var proposal = args.Required("proposal");
        var action = args.Optional("action") ?? "run";
        if (action == "read") return TrialReviewTools.Read(context, proposal, args);
        if (action == "refresh-report") return TrialReviewTools.Refresh(context, proposal, args);
        if (action != "run") return ToolOutcome.Refused("tool.invalid-argument", FailureReason.InvalidArgument, "Unknown Trial action.");
        if (args.Has("report") || TrialReviewTools.HasReadSelectors(args))
            return ToolOutcome.Refused("tool.invalid-argument", FailureReason.InvalidArgument, "Run cannot use report selectors.");
        var waitForTerminal = args.Flag("wait_terminal");
        var wait = TimeSpan.FromSeconds(Math.Clamp(args.Int("wait_seconds", 40), 1, 300));
        var job = args.Optional("job");
        if (job is not null && (args.Has("words") || args.Has("words_file") || args.Has("negative_words") || args.Has("review_sets") || args.Has("expect_loss") || args.Has("expect_gold_doubled") || args.Has("expect_capped") || args.Has("no_background") || args.Has("no_base_sample") || args.Has("touched") || args.Has("no_touched")))
            return ToolOutcome.Refused("tool.invalid-argument", FailureReason.InvalidArgument, "A resumed Trial cannot change its inputs.");
        TouchedWords? touched = null;
        string? touchedSkipped = null;
        if (job is null)
        {
            var negatives = args.List("negative_words");
            var named = WordListFile.Resolve(args.List("words"), args.Optional("words_file"));
            if (!named.Succeeded) return ToolOutcome.Refused(named.Refusal!);
            var noBaseSample = args.Flag("no_base_sample");
            if (noBaseSample && negatives.Count > 0)
                return ToolOutcome.Refused("tool.invalid-argument", FailureReason.InvalidArgument,
                    "no_base_sample measures exactly the words given, so it cannot also take negative_words.");
            var words = named.Value!.Concat(negatives).Distinct(StringComparer.Ordinal).ToArray();
            var goldDoubled = args.List("expect_gold_doubled");
            if (goldDoubled.Count > 0 && SIL.Motif.Contract.Review.CompetingParse.ParseWaivers(goldDoubled).Error is { } waiverProblem)
                return ToolOutcome.Refused("tool.invalid-argument", FailureReason.InvalidArgument, waiverProblem);
            var request = new EnqueueTrialRequest(context.ProjectPath, context.ProductVersion, proposal,
                Words: words.Length == 0 ? null : words, NegativeWords: negatives, NoBackground: args.Flag("no_background"),
                NoBaseSample: noBaseSample)
                { ReviewSetIds = args.Has("review_sets") ? args.List("review_sets") : null, ExpectedLosses = args.List("expect_loss"),
                    ExpectedGoldDoubled = goldDoubled.Count == 0 ? null : goldDoubled, ExpectedCapped = args.Has("expect_capped") ? args.List("expect_capped") : null,
                    Touched = args.Flag("touched"), NoTouched = args.Flag("no_touched") };
            var queued = await Task.Run(() => TrialWorkflow.Enqueue(request,
                RunnerOptions.ResolveRoot(), context.JobParserPath, BaselineMode.Required, cancellation), cancellation);
            if (!queued.Succeeded) return ToolOutcome.Refused(queued.Refusal!);
            job = queued.Value!.Job.JobId;
            touched = queued.Value.Touched;
            touchedSkipped = queued.Value.TouchedSkipped;
        }
        var waited = await Task.Run(() => JobCommands.WaitForJob(
            new WaitForJobRequest(context.ProjectPath, job, context.ProductVersion, wait, waitForTerminal), context.StartRunner,
            cancellationToken: cancellation, trialProposal: proposal,
            wakeImmediately: true));
        if (!waited.Succeeded && (waitForTerminal || waited.Refusal!.Code is not ("job.wait-timeout" or "job.wait-cancelled")))
            return ToolOutcome.Refused(waited.Refusal!);
        return WithTouched(TrialReviewTools.ReadJob(context, proposal, job), touched, touchedSkipped);
    }

    /// <summary>The touched counts and any targets the match could not follow ride in the next step, beside the report.</summary>
    internal static ToolOutcome WithTouched(ToolOutcome read, TouchedWords? touched, string? skipped = null)
    {
        if (read.Refusal is not null) return read;
        if (touched is null) return skipped is null ? read : read with { Next = skipped + (read.Next is null ? "" : " " + read.Next) };
        // The per-object section rides in the report beside the counts.
        if (read.Value is JsonObject report)
            report["touched"] = JsonNode.Parse(ProjectionJson.Serialize(touched.Report()));
        return read with { Next = touched.Describe() + (read.Next is null ? "" : " " + read.Next) };
    }

    // A wait that ran out is progress, not a failure: say where the job is and how to keep waiting.
    private static ToolOutcome? StillRunning(ServerContext context, Refusal refusal, string job)
    {
        if (refusal.Code != "job.wait-timeout" || RefusalCatalog.WaitOutcomeHelp(refusal) is not null) return null;
        var running = new JsonObject
        {
            ["status"] = "running",
            ["job"] = job,
            ["detail"] = refusal.Message,
        };
        if (context.RunnerWarning is { } warning) running["runnerWarning"] = warning;
        return ToolOutcome.Ok(running, context.RunnerWarning is null
            ? "Call this tool again with job set to " + job + " to keep waiting."
            : "No runner could start, so this job will not progress: fix the runnerWarning, then call this tool again with job set to " + job + ".", job);
    }

    private static ToolOutcome Activity(ServerContext context)
    {
        var entries = context.Activity.Entries;
        var proposals = ProposalCommands.List(new ListProposalsRequest(context.ProjectPath, context.ProductVersion));
        var jobs = new JsonArray();
        foreach (var jobId in entries.Select(entry => entry.JobId).Where(id => id is not null).Distinct().TakeLast(5))
        {
            var shown = JobCommands.Show(new ShowJobRequest(context.ProjectPath, jobId!, context.ProductVersion));
            jobs.Add(shown.Succeeded
                ? new JsonObject { ["job"] = jobId, ["kind"] = shown.Value!.Kind, ["status"] = shown.Value.Status?.ToString() }
                : new JsonObject { ["job"] = jobId, ["status"] = "unreadable" });
        }
        return ToolOutcome.Ok(new JsonObject
        {
            ["profile"] = context.Profile.Name,
            ["calls"] = JsonNode.Parse(ProjectionJson.Serialize(ActivityQuery.Summarize(
                entries.Select(entry => new ActivityCall(entry.Tool, entry.IsError, entry.Code, entry.FollowedNext,
                    Lane: context.Activity.Lane, Session: context.Activity.Session, Profile: context.Profile.Name))))),
            ["recent"] = new JsonArray(entries.TakeLast(10).Select(entry => (JsonNode)new JsonObject
            {
                ["tool"] = entry.Tool,
                ["isError"] = entry.IsError,
                ["code"] = entry.Code,
            }).ToArray()),
            ["proposals"] = proposals.Succeeded ? JsonNode.Parse(ProjectionJson.Serialize(proposals.Value!)) : null,
            ["jobs"] = jobs,
        }, "Continue from the Proposals above, or start a new one with motif_start_proposal.");
    }

    private static JsonObject TextSegmentSchema() => new()
    {
        ["oneOf"] = new JsonArray(
            Schema.StringArray("Legacy whitespace tokens in NFD; punctuation is retained in the baseline and parsed by LibLCM."),
            Schema.Object(
                ("text", Schema.String("Baseline text in NFD, including punctuation."), true),
                ("freeTranslation", Schema.String("Free Translation in analysisWs, in NFD."), false),
                ("literalTranslation", Schema.String("Literal Translation in analysisWs, in NFD."), false),
                ("notes", Schema.StringArray("Notes in analysisWs, in NFD, in reading order."), false))),
    };

    private static JsonObject JudgmentSubject() => new()
    {
        ["description"] = "One closed project, object, relationship or computed-group identity.",
        ["oneOf"] = new JsonArray
        {
            Schema.Object(("kind", Schema.String("Subject discriminator.", "object"), true),
                ("object", JudgmentObject(), true)),
            Schema.Object(("kind", Schema.String("Subject discriminator.", "project"), true),
                ("id", Schema.String("Project identity."), true)),
            Schema.Object(("kind", Schema.String("Subject discriminator.", "edge"), true),
                ("role", Schema.String("Directed relationship role.", ClosedJudgmentEnumConverter<JudgmentEdgeRole>.Names.ToArray()), true),
                ("owner", JudgmentObject(), true), ("from", JudgmentObject(), true), ("to", JudgmentObject(), true)),
            Schema.Object(("kind", Schema.String("Subject discriminator.", "computed-group"), true),
                ("measureId", Schema.String("Measure defining the group."), true),
                ("role", Schema.String("Computed group role.", ClosedJudgmentEnumConverter<JudgmentGroupRole>.Names.ToArray()), true),
                ("members", Schema.Array("Exact typed group members.", JudgmentObject()), true)),
        },
    };

    private static JsonObject JudgmentObject() => Schema.Object(
        ("class", Schema.String("Exact FieldWorks model class."), true),
        ("id", Schema.String("Portable identity of the model object."), true),
        ("owningEntryId", Schema.String("Owning entry identity, required for an MSA."), false));
}
