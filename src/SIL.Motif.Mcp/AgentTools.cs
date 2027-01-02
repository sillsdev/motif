using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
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
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Mcp;

/// <summary>
/// Every tool the server can offer, each built over the catalogued commands named in
/// the command catalog. A profile lists the ones it exposes and may rename them.
/// Nothing here reaches a <see cref="AgentClass.HumanOnly"/> command.
/// </summary>
internal static class AgentTools
{
    private static readonly (string, JsonObject, bool)[] NoArguments = [];

    /// <summary>The one list of verbs a compose step or batch entry may name: every typed composer an agent may use.</summary>
    internal static IReadOnlySet<string> StepVerbs { get; } =
        ComposerTools.StepVerbs.ToHashSet(StringComparer.Ordinal);

    public static IReadOnlyList<AgentTool> All { get; } = BuildAll();

    private static IReadOnlyList<AgentTool> BuildAll()
    {
        var tools = CatalogTools.Build(BuildAdapters()).Concat(ComposerTools.Build()).ToArray();
        var batchSchema = ComposeBatchSchema();
        var composeSchema = ComposeSchema();
        return tools.Select(tool => tool.Name == "motif_compose_batch"
                ? tool with { InputSchema = batchSchema }
                : tool.Name == "motif_compose" ? tool with { InputSchema = composeSchema } : tool)
            .Select(tool => tool.Name == FindComposerTool ? FindComposerSchema(tool) : tool)
            .Select(GuideArgument.Add)
            .Select(tool => Exposure.ToolRoutes.Derive(tool, [.. StepVerbs]))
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
                _ => "Read the grammar behind a failing word with motif_query objects, or look at one word with motif_query from words."))) { Requests = [typeof(OverviewRequest)] },

        new("motif_status",
            string.Empty,
            AgentClass.Read,
            Schema.Object(),
            true,
            true,
            true,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(StatusCommand.Read(new StatusRequest(c.ProjectPath)),
                _ => "Check flexOpen and externalChangeDetected before starting new work."))) { Requests = [typeof(StatusRequest)] },

        new("motif_report_problem",
            string.Empty,
            AgentClass.Read,
            Schema.Object(("project", Schema.String("Optional known project name or recorded .fwdata path."), false)),
            true,
            true,
            true,
            false,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(
                ReportProblemCommand.BuildPreview(new ReportProblemRequest(string.IsNullOrWhiteSpace(c.ProjectPath) ? null : c.ProjectPath, Preview: true)),
                _ => "Inspect the local redacted bundle. Nothing was sent.")))
            {
                Requests = [typeof(ReportProblemRequest)],
                NeedsProject = false,
                FieldNames = new Dictionary<string, string?> { ["Preview"] = null },
            },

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
                    _ = BaselineSummaryPrebuild.QueueAfterCapture(c.ProjectPath, c.JobParserPath);
                    if (BaselineSummaryPrebuild.NeedsRunner(c.ProjectPath, captured.Value!)) c.StartRunner();
                }
                return Task.FromResult(ToolOutcome.From(captured,
                    _ => "Now read with motif_query or motif_overview."));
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
                .Map(warnings => a.FitPage(warnings.Window))))) { Requests = [typeof(WarningsRequest)] },

        new("motif_check_grammar",
            string.Empty,
            AgentClass.Evaluate,
            Schema.Object([..Schema.Paging(), ..Schema.Verbosity()]),
            false,
            true,
            true,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(GrammarCheckQuery.Query(new GrammarCheckRequest(c.ProjectPath), ct)
                .Map(check => a.FitPage(check.Window))))) { Requests = [typeof(GrammarCheckRequest)] },

        // Read
        ..SourceTools.All,

        new("motif_progress", string.Empty, AgentClass.Read,
            Schema.Object(("scope", Schema.Object(
                    ("kind", Schema.String("The population kind.", "texts", "source"), true),
                    ("texts", ProgressTextIds(), false),
                    ("source", Schema.String("Source identifier for Source progress."), false)), true),
                ("detail", Schema.String("Return the summary or a page of Passages.", "summary", "passages"), false),
                ("limit", Schema.Integer("Maximum Passage rows in a page. Leave it out and the page fills the 8 KB read budget and names the total.", 1, 200), false),
                ("cursor", Schema.String("Continuation from the same Progress revision and scope."), false),
                ("since_revision", Schema.String("Optional changed-reading checkpoint."), false)),
            true, true, false, true,
            (c, a, ct) => Task.FromResult(ReadProgress(c.ProjectPath, a)))
            { Requests = [typeof(ProgressRequest)], OutputSchema = ProgressToolSchema.Output },

        new("motif_texts",
            string.Empty,
            AgentClass.Read,
            Schema.Object(("detail", Schema.String("'concise' (default) drops empty fields; 'detailed' returns everything.", "concise", "detailed"), false),
                ("limit", Schema.Integer("Texts in a page. Leave it out and the page fills the 8 KB read budget and names the total.", 1, 200), false),
                ("cursor", Schema.String("Opaque cursor from a previous response's nextCursor; omit for the first page."), false)),
            true,
            true,
            true,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(TextInventoryQuery.Query(new TextInventoryRequest(c.ProjectPath, a.OptionalInt("limit"), a.Optional("cursor"))))))
            { Requests = [typeof(TextInventoryRequest)], BudgetPaged = true },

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
                ("draft", Schema.String("A new Draft name to stage the operations in, or an existing open Draft when append is true. Leave it out for a dry run that writes nothing."), false),
                ("append", Schema.Boolean("Needs a draft name: add the staged operations to an existing open Draft instead of creating a new one, with the usual conflict checks. Default false."), false),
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
                ["RefusedOnly"] = "refused_only", ["Source"] = "source", ["Revision"] = "revision", ["Licence"] = "licence", ["ReportPath"] = null, ["Append"] = "append",
            },
        },

        new("motif_record_export",
            string.Empty,
            AgentClass.Read,
            Schema.Object([("out", Schema.String("Where to write: the file for one record, or the folder for all of them. Under the worker root or the motif-out folder of the system temp folder; an existing file is not replaced unless force is set."), true),
                ("record_id", Schema.String("The GUID of the one record to export. Leave it out with all."), false),
                ("kind", Schema.String("The record kind. Default lexicon/entry.", "lexicon/entry", "notebook/record", "lists/item"), false),
                ("all", Schema.Boolean("Export every root record of the kind, one file each."), false),
                ("force", Schema.Boolean("Replace an existing file that Motif wrote and that is unchanged. With all, every target is checked first: if one cannot be replaced nothing is written and the refusal names the blocked files."), false)]),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ExportRecord(c, a)))
        {
            Requests = [typeof(RecordExportRequest)],
            FieldNames = new Dictionary<string, string?>
            {
                ["OutPath"] = "out", ["RecordId"] = "record_id", ["Kind"] = "kind", ["All"] = "all", ["Force"] = "force",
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

        GuideShowOrList(),

        ..ComposerTools.Placed(0, 100),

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
                new(c.ProjectPath, c.ProductVersion, a.Required("draft"), "retire-allomorph", a.Required("intent_json")), c.Actor),
                r => $"Draft now has {r.OperationCount} operations. Run motif_dry_run and motif_trial, revise, then Finalize."))) { CitesGuide = true },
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
                new(c.ProjectPath, c.ProductVersion, a.Required("draft"), "retire-redundant-zero-affix", a.Required("intent_json")), c.Actor),
                r => $"Draft now has {r.OperationCount} operations. Run motif_dry_run and motif_trial, revise, then Finalize for a person to Apply."))) { CitesGuide = true },
        ..ComposerTools.Placed(100, int.MaxValue),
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
                    a.Optional("reason"), a.Optional("question")), c.Actor),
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
                a.Required("text")), c.Actor)))) { Requests = [typeof(AddSetGlossRequest)] },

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
                c.ProjectPath, c.ProductVersion, a.Required("draft"), a.RequiredList("operation_ids"), Force: false), c.Actor)))) { Requests = [typeof(RemoveOperationsRequest)] },

        // Evaluate
        new("motif_dry_run",
            string.Empty,
            AgentClass.Evaluate,
            Schema.Object([("proposal", Schema.String("The proposal id."), true),
                ("job", Schema.String("The job id of an earlier Dry Run, to read its result without running it again."), false),
                ("effects", Schema.Boolean("Include the complete operation and effects lists in the result."), false),
                ..Schema.Verbosity()]),
            false,
            false,
            true,
            false,
            DryRun) { Requests = [typeof(EnqueueDryRunRequest)],
                FieldNames = new Dictionary<string, string?> { ["ProposalId"] = "proposal", ["NoBackground"] = null } },

        new("motif_trial",
            string.Empty,
            AgentClass.Evaluate,
            Schema.Object([("proposal", Schema.String("The full Proposal id, as motif_start_proposal or motif_proposals returned it."), true),
                ("job", Schema.String("The job id of an earlier Trial, to read its report without running it again; no other input applies."), false),
                ("scope", Schema.String("What to parse: 'auto' (default) is the words the Proposal can change, which Motif computes and freezes, plus a seeded canary from outside it, only if this project's last screen took under half a full parse, or on a first try of a long parse; otherwise every word; 'affected' always finds them; 'all' is every word of the Texts and the corpus. Not with job.", "auto", "affected", "all"), false),
                ("audit_affected_set", Schema.Boolean("With scope='all', also compute the Affected Set as 'affected' would and record its size, screen time (or why no screen ran), and any changed words outside it in affected.audit without holding the Trial. Not with job."), false),
                ("max_words", Schema.String("Cap full parses for this Trial to a positive whole number, or 'all' to parse every selected word. A limited Trial is never green and cannot pass the gate. Not with job."), false),
                ("negative_words", Schema.StringArray("Attested counterexamples that should not parse."), false),
                ("expect_loss", Schema.StringArray("Words the change intends to lose, frozen when the Trial is queued. They are reported in the saved gate and do not make it a loss; any other lost word does. Not with job."), false),
                ("expect_gold_doubled", Schema.StringArray("Words allowed to gain a Reading, each as the word, a tab and the reason, frozen when the Trial is queued. They are reported and do not hold the report. Not with job."), false),
                ("expect_open", Schema.StringArray("Approved or gold words meant to stay without a reading, each as the word, a tab and the reason, frozen when the Trial is queued. They are reported and do not hold the report; a lost reading, a stopped parse or an unmeasured word is never excused. Not with job."), false),
                ("expect_work", Schema.String("Why the change is meant to raise parser work above 1.5 times what it was, frozen when the Trial is queued. It is reported and the rise then does not hold the report. Not with job."), false),
                ("expect_split_listed", Schema.String("Why new second readings that split a listed word are accepted on this Trial, frozen when the Trial is queued. Every word stays visible in splitListedWords, and other new second readings remain held. Not with job."), false),
                ("expect_lost_reading", Schema.StringArray("Lost gold-word readings meant to happen, each a word, or a cause (@allomorph:, @msa:, @entry: or @inflection-type: and an id), a tab and the reason, frozen when the Trial is queued. A lost reading containing none of them still holds; the hold gives each line to copy. Not with job."), false),
                ("expect_capped", Schema.StringArray("Words expected to stop on a parser budget, frozen when the Trial is queued. A declared word stopped at either budget (the work limit or the memory limit), or at the compound depth, which no limit changes, is excused. Each is always measured; one that stops on a budget is reported as expected-capped with the limit it hit (work-limit, memory-limit or compound-depth; a word stopped for several reasons shows them joined, such as memory-limit+work-limit) and does not fail the gate, one that parses within the budgets is reported as declared-capped-but-parsed, and any other word that stops on a budget still fails. Not with job."), false),
                ("expect_gain", Schema.StringArray("Words the change is meant to gain, frozen when the Trial is queued. Each is always measured, whatever the sample, and reported in gainTargets as gained, not gained or already parsed, by the same rule as the Reading delta's gained class (no Reading before, one after). They are reported only and never hold the report. Not with job."), false),
                ]),
            false,
            false,
            false,
            false,
            Trial) { Requests = [typeof(EnqueueTrialRequest)],
                FieldNames = new Dictionary<string, string?>
                {
                    ["ProposalId"] = "proposal",
                    ["Scope"] = "scope", ["AuditAffectedSet"] = "audit_affected_set", ["MaxWords"] = "max_words", ["MaxWordsSeed"] = null, ["NegativeWords"] = "negative_words",
                    ["Words"] = null, ["AllWords"] = null,
                    ["ExpectedDraftRevision"] = null, ["Limits"] = null, ["BaselineAssessmentIds"] = null,
                    ["BudgetSeconds"] = null,
                    ["ExpectedLosses"] = "expect_loss", ["ExpectedGoldDoubled"] = "expect_gold_doubled", ["ExpectedCapped"] = "expect_capped", ["ExpectedGain"] = "expect_gain", ["ExpectedOpen"] = "expect_open", ["ExpectedWork"] = "expect_work", ["ExpectedSplitListed"] = "expect_split_listed", ["ExpectedLostReadings"] = "expect_lost_reading", ["NoBackground"] = null,
                    ["ProjectKey"] = null, ["EffectiveDetail"] = null, ["EffectiveSide"] = null,
                } },

        new("motif_explain",
            string.Empty,
            AgentClass.Evaluate,
            Schema.Object([("word", Schema.String("The word to explain. Give exactly one of word, morpheme, batch or load."), false),
                ("morpheme", Schema.String("The root: an entry guid or Motif id, 'entryGuid:msaGuid', or a form in the lexicon."), false),
                ("with", Schema.StringArray("Morphemes to generate with the root, in order, each named like the root. Only with morpheme."), false),
                ("expect", Schema.StringArray("With word: one to 16 expected morph sequences, asking why the word did not parse as them. Write each as morph ids in surface order, ',' between " +
                    "positions and '|' between choices at a position, such as 'kib,ak|ik,ek'. Name an entry by FieldWorks identity as " +
                    "'entryGuid:msaGuid' (a GUID or a Motif id), check an id's identity with 'id=entryGuid:msaGuid', and pin an " +
                    "allomorph with 'id@allomorphId'. One call reads candidates by id or by guid alone, not both."), false),
                ("batch", Schema.String("A JSONL file of morpheme rows to generate in one run; needs out."), false),
                ("load", Schema.String("A saved trace file to read back."), false),
                ("at", Schema.String("'baseline' (default) for the current Baseline, or a proposal id for the grammar after a Proposal (its Trial copy when current, otherwise a scratch build)."), false),
                ("vs", Schema.String("'baseline', with word and a proposal id in at: why that Proposal lost Readings the Baseline had."), false),
                ("show", Schema.String("With word: 'paths' (default) where each candidate path stopped, 'steps' the full trace of attempts, 'forms' the forms generated from each analysis, or 'work' the grammar objects that spent the word's parser work."), false),
                ("max_paths", Schema.Integer("Most terminal paths to read; default 16 for paths, 64 for the comparison.", 1, 64), false),
                ("max_work", Schema.Integer("Lowers PanGloss's generation work cap for each request; morpheme, batch and show=forms only.", 1, int.MaxValue), false),
                ("timeout_ms", Schema.Integer("Deadline for each generate request in milliseconds, 1 to 240000; default 30000. Morpheme, batch and show=forms only.", 1, 240000), false),
                ("out", Schema.String("A file for the whole answer: its JSON for a word or morpheme, one JSON row per line for a batch. The reply stops at 8 KB and carries the file's path, size and sha256."), false),
                ("force", Schema.Boolean("Overwrite the out file when it exists."), false),
                ("cursor", Schema.String("Opaque cursor from a previous reply's truncated.nextCursor; omit for the first page."), false),
                ("limit", Schema.Integer("The most rows each list shows on a page; the reply still stops at 8 KB.", 1, int.MaxValue), false)]),
            false,
            true,
            true,
            true,
            (c, a, ct) => Task.FromResult(Explain(c, a, ct)))
            {
                Requests = [typeof(ExplainRequest)],
                FieldNames = new Dictionary<string, string?>
                {
                    ["Word"] = "word", ["Morpheme"] = "morpheme", ["With"] = "with", ["Expect"] = "expect", ["Batch"] = "batch",
                    ["Load"] = "load", ["At"] = "at", ["Vs"] = "vs", ["Show"] = "show", ["MaxPaths"] = "max_paths",
                    ["MaxWork"] = "max_work", ["TimeoutMs"] = "timeout_ms", ["Out"] = "out", ["Force"] = "force",
                    ["Cursor"] = "cursor", ["Limit"] = "limit", ["ProjectPath"] = null,
                },
            },

        new("motif_job",
            string.Empty,
            AgentClass.Read,
            Schema.Object([("job", Schema.String("The job id. With invocations, 'unscoped' reads the pangloss runs made outside any job."), true),
                ("invocations", Schema.Boolean("Add a page of the pangloss runs the job made: argv, working directory, input files with digest and size, version, wall time, exit status and stop reason."), false),
                ("limit", Schema.Integer("With invocations, the most records on the page.", 1, int.MaxValue), false),
                ("cursor", Schema.String("With invocations, the nextCursor of the previous page; omit for the first page."), false)]),
            true,
            true,
            false,
            false,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(JobCommands.Show(
                new ShowJobRequest(c.ProjectPath, a.Required("job"), c.ProductVersion,
                    a.Flag("invocations"), a.OptionalInt("limit"), a.Optional("cursor")))))) {
            Requests = [typeof(ShowJobRequest)],
            FieldNames = new Dictionary<string, string?>
            {
                ["JobId"] = "job", ["Invocations"] = "invocations", ["Limit"] = "limit", ["Cursor"] = "cursor",
                ["FwDataPath"] = null, ["ProductVersion"] = null,
            },
        },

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
                c.ProjectPath, c.ProductVersion, a.Required("draft"), a.Optional("expected_revision")), c.Actor),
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
                new WithdrawProposalRequest(c.ProjectPath, a.Required("proposal")), c.Actor),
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
                ("applied", Schema.Boolean("List only applied Proposals, each with the composers that made its changes and the object ids each changed."), false),
                ("composer", Schema.String("List only applied Proposals this verb (such as compose-author-phoneme or import) made changes in, with the object ids it changed; unknown names changes no verb is recorded for. Implies applied."), false),
                ("current", Schema.Boolean("With proposal: also read the value each change's field holds in the saved project now, before any Trial."), false),
                ("records", Schema.Boolean("With proposal: list a record import's files, one row each (path, record, kind, create or update, operations, batch edges), instead of its operations."), false),
                ("sort", Schema.String("With records: order the rows by path (the default), kind or batch-edges."), false),
                ("refused", Schema.Boolean("With records: list only the files the import refused."), false),
                ("select", Schema.String("With proposal: intents returns the Proposal's intents as the document motif_compose_batch reads, to replay it on a backup.", "intents"), false),
                ("out", Schema.String("A file for the whole answer: with select the intents, otherwise the Proposal with every operation and its full extensions (rows = operationTotal). The answer is the header and a receipt (path, format, rows, sha256). Written under the worker root or the `motif-out` folder of the system temp folder; force replaces only a file Motif wrote."), false),
                ("force", Schema.Boolean("With out: replace an existing file."), false),
                ..Schema.Paging(), ..Schema.Verbosity()]),
            true,
            true,
            true,
            true,
            (c, a, ct) => Task.FromResult(a.Optional("proposal") is { } id
                ? ShowProposal(c, a, id)
                : ToolOutcome.From(ProposalStandingsCommand.Read(
                    new ProposalStandingsRequest(c.ProjectPath, a.Flag("include_set_aside"), a.Optional("status"),
                        a.Flag("applied"), a.Optional("composer")), c.JobParserPath,
                    standings => CommandOutcome<ProposalStandings>.Success(a.FitPage(standings.Window,
                        SIL.Motif.Contract.Responses.ResultPaging.DefaultLimit, costlyRows: true)))))) { Requests = [typeof(ProposalStandingsRequest), typeof(ShowProposalRequest)] },

        new("motif_activity",
            string.Empty,
            AgentClass.Read,
            Schema.Object(("log", Schema.String("A call-log file, or the folder of them, to summarize instead of this session."), false),
                ("limit", Schema.Integer("With log: rows (the tables, then repeats, then the never-called lists) in a page. Leave it out and the page fills the 8 KB read budget and names the total.", 1, 200), false),
                ("cursor", Schema.String("With log: opaque cursor from a previous response's nextCursor; omit for the first page."), false)),
            true,
            true,
            false,
            false,
            (c, a, ct) => Task.FromResult(a.Optional("log") is { } log
                ? ToolOutcome.From(ActivityQuery.Read(new ActivityRequest(log, a.OptionalInt("limit"), a.Optional("cursor")), ToolProfile.Builtin.Tools.Select(selection => selection.Tool), c.Actor, c.ProjectPath))
                : Activity(c)))
            { Requests = [typeof(ActivityRequest)], FieldNames = new Dictionary<string, string?> { ["LogPath"] = "log", ["Limit"] = "limit", ["Cursor"] = "cursor" } },
        new("motif_open", string.Empty, AgentClass.Draft,
            Schema.Object(("path", Schema.String("Path to an existing FieldWorks .fwdata project."), true),
                ("delete_saved_results", Schema.Boolean("True lets an upgrade of an older Motif store delete its saved Jobs, Assessments, word results and review reports. Send it only when the person agreed."), false)),
            false, true, false, true,
            (c, a, ct) => Task.Run(() => OpenProject(c, a), ct))
            { Requests = [typeof(OpenRequest)], NeedsProject = false,
                FieldNames = new Dictionary<string, string?> { ["FwDataPath"] = "path", ["DeleteSavedResults"] = "delete_saved_results" } },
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
                ("no_store", Schema.Boolean("True measures the saved project directly without opening or writing its Motif store, taking no store write lock, and writing no Baseline bundle or run files under MOTIF_WORKER_ROOT. Requires words or words_file and reports projectRevision."), false),
                ("max_words", Schema.String("Maximum number of words to parse (positive whole number or 'all'); overrides [parser] max-words, defaulting to 1000."), false),
                ("detail", Schema.String("'concise' (default) gives each word's outcome; 'detailed' adds its readings.", "concise", "detailed"), false),
                ("limit", Schema.Integer("Words in a page. Leave it out and the page fills the 8 KB read budget and names the total.", 1, 200), false),
                ("out", Schema.String("With assessment: a file for every word from the cursor on (limit caps it), in the page's shape; the answer carries the file's path, size and sha256."), false),
                ("force", Schema.Boolean("With out: replace an existing file."), false)]), false, false, true, true,
            (c, a, ct) => Task.Run(() => AssessWords(c, a, ct), ct))
            { Requests = [typeof(AssessRequest)], BudgetPaged = true,
                FieldNames = new Dictionary<string, string?>
                {
                    ["Selection"] = null, ["PerWordLimitMs"] = null, ["PerWordParserWorkLimit"] = null,
                    ["ReplaceAssessmentId"] = null, ["BudgetSeconds"] = null,
                    ["Collect"] = null, ["NoBackground"] = "no_background", ["MaxWords"] = "max_words",
                    ["Seed"] = null, ["NoStore"] = "no_store",
                } },
        new("motif_decision_evidence", string.Empty, AgentClass.Read,
            Schema.Object(("subject", Schema.String(
                    "Wordform or analysis id to read the evidence for; omit to list records, counted by tier first."), false),
                ("tier", Schema.String("When listing, only records of this tier.",
                    SIL.Motif.Contract.Model.DecisionEvidence.Tiers.ToArray()), false),
                ("cursor", Schema.String("Opaque cursor from a previous response's nextCursor; omit for the first page."), false),
                ("limit", Schema.Integer("Page size, maximum 500 when listing and 200 for one subject. Leave it out and the page fills the 8 KB read budget and names the total.", 1, 500), false)), true, true, true, false,
            (c, a, ct) => Task.FromResult(a.Optional("subject") is { } subject
                ? ToolOutcome.From(ProposalCommands.EvidenceShow(new EvidenceShowRequest(c.ProjectPath, c.ProductVersion, subject, a.OptionalInt("limit"), a.Optional("cursor"))))
                : ToolOutcome.From(ProposalCommands.EvidenceList(new EvidenceListRequest(c.ProjectPath, c.ProductVersion,
                    a.Optional("tier"), a.Optional("cursor"), a.OptionalInt("limit"))))))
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
                arguments.OptionalInt("limit"), arguments.Optional("cursor")));
        return ToolOutcome.From(ProgressQuery.Query(new ProgressRequest(project, scope,
            arguments.Optional("detail") ?? "summary", arguments.OptionalInt("limit"), arguments.Optional("cursor"),
            arguments.Optional("since_revision"))));
    }


    private static (string Verb, JsonObject Schema)[] StepIntentSchemas() =>
        ProposalCommands.ComposerDescriptors
            .Where(composer => composer.InSteps)
            .Select(ComposerTools.BatchIntentSchema)
            .ToArray();

    // Repeating one change over many stems is the commonest padding, so the schema says what it usually means.
    private static JsonObject ForEachSchema()
    {
        var schema = Schema.Object(("targets", Schema.Array("Ids or forms; the entry becomes one intent per target, " +
            "with {target}, {target.id} and {target.form} replaced in its strings.", Schema.String("An id or a form.")), true));
        schema["description"] = "Use only if each target is a listed exception; otherwise one change on many stems " +
            "belongs in an inflection class, phonological rule, natural class or stem name.";
        return schema;
    }

    private static JsonObject ComposeBatchSchema()
    {
        var supportedIntents = StepIntentSchemas();
        var citation = Schema.Object(
            ("source", Schema.String("Where this change came from."), true),
            ("locator", Schema.String("Optional page, section or other source location."), false));
        var itemBranches = new JsonArray(supportedIntents.Select(pair => (JsonNode)Schema.Object(
            ("verb", Schema.String("Composing verb for this intent.", pair.Verb), true),
            ("intent", pair.Schema.DeepClone().AsObject(), true),
            ("citation", citation.DeepClone().AsObject(), false),
            ("guides", Schema.StringArray(GuideArgument.RowDescription), false),
            ("as", Schema.String("Optional label, 1 to 21 characters matching [A-Za-z][A-Za-z0-9_-]*, that a later intent in this batch " +
                "writes as @label (or @label:kind) as a whole value in place of the id this intent creates, for example " +
                "{\"verb\":\"compose-author-environment\",\"as\":\"env\",...} then \"environments\":[\"@env\"]. Not with forEach."), false),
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

    // A step offers the same verbs a batch entry does: every composer an agent may use.
    private static JsonObject ComposeSchema()
    {
        var citation = Schema.Object(
            ("source", Schema.String("Where this change came from."), true),
            ("locator", Schema.String("Optional page, section or other source location."), false));
        var branches = new JsonArray(StepIntentSchemas().Select(pair => (JsonNode)Schema.Object(
            ("verb", Schema.String("Composing verb for this step.", pair.Verb), true),
            ("intent", pair.Schema.DeepClone().AsObject(), true),
            ("as", Schema.String("Optional label that a later step writes as @label (or @label:kind) as a whole value in " +
                "place of the id this step creates, such as a rule's placement."), false),
            ("cite", citation.DeepClone().AsObject(), false),
            ("guides", Schema.StringArray(GuideArgument.RowDescription), false))).ToArray());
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
            else if (!StepVerbs.Contains(verb))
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
                arguments.Required("draft"), parsed, arguments.List("remove"), Autonomous: true), context.Actor),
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

            if (!StepVerbs.Contains(verb))
                refusals.Add($"Intent {index} uses unsupported batch verb '{verb}'.");
        }

        if (refusals.Count > 0)
            throw new ToolArgumentException("tool.invalid-argument",
                "Every batch entry must use one of the ordinary grammar composer verbs. " + string.Join(" ", refusals));

        foreach (var intent in intents)
            if (SourceAiGuard.Check(arguments.Required("draft"), intent!["verb"]!.GetValue<string>()) is { } needsProposal)
                return ToolOutcome.Refused(needsProposal);
        return ToolOutcome.From(ProposalCommands.ComposeBatch(new(context.ProjectPath, context.ProductVersion,
                arguments.Required("draft"), arguments.IntentJson("intents"), null, arguments.Flag("validate"), Autonomous: true), context.Actor),
            result => result.Validated == true
                ? $"Validated {result.IntentTotal ?? result.Intents.Count} intents: all compose " +
                (result.Advisories is { Count: > 0 } ? "but with advisories" : "cleanly") + " and nothing was saved. " + AdvisoryNote(result) +
                "Run again without validate to stage them."
                : $"Draft now has {result.OperationCount} changes from {result.IntentTotal ?? result.Intents.Count} intents; " +
                "every operation is listed. " + AdvisoryNote(result) +
                "Dry Run the Draft, then Finalize for a person to Apply.");
    }

    private static ToolOutcome ShowProposal(ServerContext context, ToolArgs args, string id)
    {
        var outPath = args.Optional("out");
        if ((args.Optional("select") is not null || outPath is not null) && args.HasPaging)
            return ToolOutcome.Refused(new Refusal(RefusalCodes.ProposalSelectInvalid, FailureReason.InvalidArgument,
                "select and out cannot be combined with cursor or limit.", new Dictionary<string, string>()));
        return ToolOutcome.From(ProposalCommands.Show(new ShowProposalRequest(context.ProjectPath, context.ProductVersion, id,
                args.Flag("current"),
                args.Flag("records") || args.Optional("sort") is not null || args.Flag("refused")
                    ? new ShowRecordGrouping(args.Optional("sort") ?? "path", args.Flag("refused")) : null,
                args.Optional("select"), outPath, args.Flag("force")), context.Actor)
            .Map(detail => detail.Out is not null || detail.Intents is not null ? detail
                : args.FitPage(detail.Window)));
    }

    private static ToolOutcome ExportRecord(ServerContext context, ToolArgs args)
    {
        var path = args.Required("out");
        return ToolOutcome.From(RecordExportCommand.Run(new RecordExportRequest(
            context.ProjectPath, path, args.Optional("record_id"), args.Optional("kind"), args.OptionalBoolean("all") ?? false, args.Flag("force")), context.Actor));
    }

    private static ToolOutcome ImportRecord(ServerContext context, ToolArgs args)
    {
        var file = args.Optional("file");
        var dir = args.Optional("dir");
        if ((file is null) == (dir is null))
            return ToolOutcome.Refused(new Refusal(RefusalCodes.RecordImportFileOrDir, FailureReason.InvalidArgument,
                "Give --file or --dir, not both.", new Dictionary<string, string>()));
        // One absolute path is checked and then read, so the check cannot approve a file the import never opens.
        file = file is null ? null : MachineScope.FullPath(file);
        dir = dir is null ? null : MachineScope.FullPath(dir);
        if (RecordImportCommand.RefuseOutsideAgentRoots(context.ProjectPath, (file ?? dir)!, MachineScope.CurrentDirectory) is { } refusal)
            return ToolOutcome.Refused(refusal);
        return ToolOutcome.From(RecordImportCommand.Run(new RecordImportRequest(
            context.ProjectPath, file, args.Optional("draft"), args.Optional("cursor"),
            args.OptionalBoolean("strict") ?? false, dir, dir is not null && (args.Has("cursor") || args.OptionalBoolean("rows") == true) ? true : null,
            args.OptionalBoolean("refused_only") == true ? true : null, null, args.Optional("source"),
            args.Optional("revision"), args.Optional("licence"), args.OptionalInt("limit"), Autonomous: true,
            Append: args.OptionalBoolean("append") ?? false), context.Actor));
    }

    private static ToolOutcome StartProposal(ServerContext context, ToolArgs args)
    {
        var draft = args.Required("draft");
        var created = ProposalCommands.New(new NewDraftRequest(
            context.ProjectPath, context.ProductVersion, draft, args.Required("label"), args.Optional("request_id")), context.Actor);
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

    private static ToolOutcome OpenProject(ServerContext c, ToolArgs args)
    {
        var fwDataPath = args.Required("path");
        var delete = args.Has("delete_saved_results") && args.RequiredBoolean("delete_saved_results");
        return ToolOutcome.From(ProposalCommands.Open(new OpenRequest(fwDataPath, c.ProductVersion, delete)));
    }

    // One read tool for the Grammar Guide: a section when given its id, else the list of sections.
    private static AgentTool GuideShowOrList()
    {
        var show = CommandCatalog.All.Single(command => command.Name == "guide show");
        var list = CommandCatalog.All.Single(command => command.Name == "guide list");
        var shown = CatalogTools.Create(show);
        var schema = shown.InputSchema.DeepClone().AsObject();
        var required = schema["required"]!.AsArray();
        required.Remove(required.Single(node => node!.GetValue<string>() == "id"));
        schema["properties"]!["id"]!["description"] = "The section number or canonical id; leave out to list every section.";
        return shown with
        {
            InputSchema = schema,
            Requests = [typeof(GdrShowRequest), typeof(GdrListRequest)],
            Run = (context, args, cancellation) =>
            {
                if (args.Optional("id") is not null) return CatalogTools.Invoke(show, context, args, cancellation);
                if (args.Has("as_of") || args.Has("format"))
                    throw new ToolArgumentException("tool.invalid-argument",
                        "as_of and format read one section; give its id, or leave them out to list the sections.");
                var withoutId = args.Copy();
                withoutId.Remove("id");
                return CatalogTools.Invoke(list, context, new ToolArgs(withoutId, withoutId.Select(pair => pair.Key)), cancellation);
            },
        };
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

    private static ToolOutcome Explain(ServerContext c, ToolArgs a, CancellationToken ct)
    {
        var load = a.Optional("load");
        var request = new ExplainRequest(load is null ? c.ProjectPath : null, a.Optional("word"), a.Optional("morpheme"), a.List("with"),
            a.List("expect"), a.Optional("batch"), load, a.Optional("at"), a.Optional("vs"), a.Optional("show"),
            a.OptionalInt("max_paths"), a.OptionalInt("max_work"), a.OptionalInt("timeout_ms"), a.Optional("out"),
            a.Flag("force"), a.Optional("cursor"), a.OptionalInt("limit"));
        // This host lives across calls, so a first word starts the resident parser (read-only).
        TryWordSessions.Enable();
        var answered = ExplainQuery.Run(request, c.Actor, c.ParserPath, ct);
        if (!answered.Succeeded) return ToolOutcome.Refused(answered.Refusal!);
        var shaped = ExplainOutput.Shape(request, answered.Value!, c.Actor);
        return shaped.Succeeded ? ToolOutcome.Ok(shaped.Value!, ExplainNext(answered.Value!, shaped.Value!)) : ToolOutcome.Refused(shaped.Refusal!);
    }

    private static string? ExplainNext(object answer, JsonObject shaped)
    {
        if (shaped["truncated"]?["nextCursor"] is not null)
            return "The reply stopped at 8 KB with counts whole. Call motif_explain again with the same arguments and cursor=truncated.nextCursor, or add out=<file> to write everything.";
        return answer switch
        {
            RejectionTraceResponse => "A path with attribution 'unknown' has no recorded stop; do not guess one. Fix the first named stop, then check the word with motif_explain show=steps.",
            WhyNotResponse => "A rejected candidate names the first failing constraint and the grammar object it is about; an unknown one says why PanGloss could not tell, so do not guess a cause. Fix the first named failure, then explain the word again.",
            WhyLostResponse => "A cause marked 'not-recorded' means PanGloss recorded no stop for that Reading; do not guess one. A recorded cause names the form that was blocked, the form that blocked it and the Proposal operations that overlap it, which is not a cause.",
            FormsExplainResponse => "complete:false means PanGloss stopped at stopReason, so a missing form is not an impossible one; do not claim a form cannot occur from an incomplete result.",
            _ => null,
        };
    }

    private static async Task<ToolOutcome> DryRun(ServerContext context, ToolArgs args, CancellationToken cancellation)
    {
        var proposal = args.Required("proposal");
        // The job has ended when this call ran it; an earlier one that has not is reported, never waited for.
        var job = args.Optional("job");
        if (job is null)
        {
            var ran = await Task.Run(() => InCommandJobs.DryRun(
                new EnqueueDryRunRequest(context.ProjectPath, context.ProductVersion, proposal),
                new InCommandRun(context.WorkerRoot, context.JobParserPath), cancellation));
            if (!ran.Succeeded) return ToolOutcome.Refused(ran.Refusal!);
            job = ran.Value!.JobId;
        }
        if (StillRunning(context, "motif_dry_run", JobCommands.DryRunKind, proposal, job) is { } unfinished) return unfinished;
        // The job has ended, so this wait only waits out a store another process is writing.
        var waited = await Task.Run(() => JobCommands.WaitForDryRun(new WaitForDryRunRequest(
            context.ProjectPath, context.ProductVersion, proposal, job, JobCommands.DefaultWaitTimeout), cancellation));
        if (!waited.Succeeded) return ToolOutcome.Refused(waited.Refusal!);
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

    // The answer for a job another command or runner has not finished, or null once there is a result to read.
    private static ToolOutcome? StillRunning(ServerContext context, string tool, string kind, string proposal,
        string job)
    {
        var shown = JobCommands.ShowForProposal(
            new ShowJobRequest(context.ProjectPath, job, context.ProductVersion), kind, proposal);
        if (!shown.Succeeded) return ToolOutcome.Refused(shown.Refusal!);
        if (shown.Value!.Status is not { } status || JobStateMachine.IsTerminal(status)) return null;
        return ToolOutcome.Ok(new JsonObject { ["job"] = job, ["status"] = JobStatusJson.ToWire(status) },
            $"The job has not finished, so there is no result yet. Run `motif jobs show {job} --project <fwdata>`, " +
            "which starts a runner if the job is still queued. " +
            $"Call {tool} again with proposal={proposal} and job={job} once the job has ended.", job);
    }

    private static ToolOutcome AssessWords(ServerContext context, ToolArgs args, CancellationToken cancellation)
    {
        var detailed = args.Optional("detail") == "detailed";
        var offset = args.Offset();
        var limit = args.OptionalInt("limit");
        var stored = args.Optional("assessment");
        var wordsFile = args.Optional("words_file");
        var outPath = args.Optional("out");
        var noStore = args.Flag("no_store");
        if (stored is null && (outPath is not null || args.Flag("force")))
            throw new ToolArgumentException("tool.invalid-argument",
                "out writes a stored Assessment's words; name it with assessment.");
        if (outPath is null && args.Flag("force"))
            throw new ToolArgumentException("tool.invalid-argument", "force replaces the file out names; give out too.");
        if (stored is not null && noStore)
            return ToolOutcome.Refused(new Refusal(
                RefusalCodes.AssessNoStoreIncompatible, FailureReason.InvalidArgument,
                "Give either an assessment id to page or no_store to measure without a store, not both."));
        if (wordsFile is not null && ReadFileGuard.Check(wordsFile, context.ProjectPath, context.Actor, argument: "words_file") is { } wordsRefused)
            return ToolOutcome.Refused(wordsRefused);
        var named = WordListFile.Resolve(args.List("words"), wordsFile, args.WordsFileContent);
        if (!named.Succeeded) return ToolOutcome.Refused(named.Refusal!);
        if (stored is not null)
        {
            if (named.Value!.Count > 0)
                throw new ToolArgumentException("tool.invalid-argument",
                    "Give either an assessment id to page or words to measure, not both.");
            return ToolOutcome.From(StoredAssessmentRead.Read(context.ProjectPath, stored, offset, limit, detailed,
                outPath, args.Flag("force"), outPath is null ? null : context.Actor), outPath is null ? AssessNext(stored) : null);
        }
        var outcome = TrialResults.Assess(context, named.Value!, cancellation, args.Flag("no_background"),
            args.Optional("max_words"), noStore: noStore);
        if (!outcome.Succeeded) return ToolOutcome.Refused(outcome.Refusal!);
        SIL.Motif.Host.TestPoints.AssessParsed.Value?.Invoke();
        if (outcome.Value!.InvocationId.Length == 0 && outcome.Value.AssessmentIds.FirstOrDefault() is { } reused)
        {
            return ToolOutcome.From(StoredAssessmentRead.Read(context.ProjectPath, reused, offset, limit, detailed,
                outPath: null, force: false, actor: null), AssessNext(reused));
        }
        // A run cut by max_words saves no Assessment, and its pages are read by repeating the call.
        using var boundPage = outcome.Value!.AssessmentIds.FirstOrDefault() is { } saved
            ? PageCursorBinding.Also(StoredAssessmentRead.CursorKey(saved))
            : null;
        var page = AssessSummary.Page(outcome.Value!, offset, limit, detailed);
        return ToolOutcome.Ok(page, AssessNext(page["assessment"]?.GetValue<string>()));
    }

    private static string AssessNext(string? assessment) => assessment is null
        ? "No Assessment was saved: for more words, repeat this call with the same arguments and the nextCursor as cursor."
        : $"Read more words with motif_assess assessment={assessment} and the nextCursor of this page as cursor; " +
          "detail=detailed adds each word's readings for that page.";

    private static async Task<ToolOutcome> Trial(ServerContext context, ToolArgs args, CancellationToken cancellation)
    {
        var proposal = args.Required("proposal");
        var job = args.Optional("job");
        string? affectedNote = null;
        string? parserWarning = null;
        string? openWordsNotice = null;
        if (job is not null && (args.Has("scope") || args.Has("audit_affected_set") || args.Has("max_words") || args.Has("negative_words") || args.Has("expect_loss") || args.Has("expect_gold_doubled") || args.Has("expect_capped") || args.Has("expect_gain") || args.Has("expect_open") || args.Has("expect_work") || args.Has("expect_split_listed") || args.Has("expect_lost_reading")))
            return ToolOutcome.Refused("tool.invalid-argument", FailureReason.InvalidArgument, "An earlier Trial's inputs cannot change.");
        long? waitedMs = null;
        if (job is null)
        {
            var negatives = args.List("negative_words");
            var goldDoubled = args.List("expect_gold_doubled");
            if (goldDoubled.Count > 0 && SIL.Motif.Contract.Review.CompetingParse.ParseWaivers(goldDoubled).Error is { } waiverProblem)
                return ToolOutcome.Refused("tool.invalid-argument", FailureReason.InvalidArgument, waiverProblem);
            var stayOpen = args.List("expect_open");
            if (stayOpen.Count > 0 && SIL.Motif.Contract.Review.CompetingParse.ParseWaivers(stayOpen, "--expect-open").Error is { } openProblem)
                return ToolOutcome.Refused("tool.invalid-argument", FailureReason.InvalidArgument, openProblem);
            var lostReadings = args.List("expect_lost_reading");
            var meantWork = args.Optional("expect_work");
            if (args.Has("expect_work") &&
                TrialGateEvaluation.WorkReasonProblem(meantWork ?? "", "expect_work") is { } workProblem)
                return ToolOutcome.Refused("tool.invalid-argument", FailureReason.InvalidArgument, workProblem);
            var splitListedReason = args.Optional("expect_split_listed");
            if (args.Has("expect_split_listed") &&
                TrialGateEvaluation.WorkReasonProblem(splitListedReason ?? "", "expect_split_listed") is { } splitListedProblem)
                return ToolOutcome.Refused("tool.invalid-argument", FailureReason.InvalidArgument, splitListedProblem);
            var request = new EnqueueTrialRequest(context.ProjectPath, context.ProductVersion, proposal,
                Scope: args.Optional("scope"), NegativeWords: negatives)
                { AuditAffectedSet = args.Flag("audit_affected_set"), MaxWords = args.Optional("max_words"), ExpectedLosses = args.List("expect_loss"),
                    ExpectedGoldDoubled = goldDoubled.Count == 0 ? null : goldDoubled, ExpectedCapped = args.Has("expect_capped") ? args.List("expect_capped") : null,
                    ExpectedGain = args.Has("expect_gain") ? args.List("expect_gain") : null,
                    ExpectedOpen = stayOpen.Count == 0 ? null : stayOpen, ExpectedWork = meantWork,
                    ExpectedSplitListed = splitListedReason,
                    ExpectedLostReadings = lostReadings.Count == 0 ? null : lostReadings };
            using var parseStatus = context.OnParseStatus is { } say ? ParseRunStatus.Begin(say) : null;
            var queued = await Task.Run(() => InCommandJobs.Trial(request,
                new InCommandRun(context.WorkerRoot, context.JobParserPath), cancellation,
                onProgress: line => context.OnParseStatus?.Invoke(new ParseStatusLine(line, "notice", 0, 0, false))));
            if (!queued.Succeeded) return ToolOutcome.Refused(queued.Refusal!);
            job = queued.Value!.Job.JobId;
            waitedMs = queued.Value.Job.WaitedMs;
            affectedNote = queued.Value.AffectedNote;
            parserWarning = queued.Value.ParserWarning;
            openWordsNotice = queued.Value.OpenWordsNotice;
        }
        if (StillRunning(context, "motif_trial", JobCommands.TrialKind, proposal, job) is { } unfinished)
        {
            if (openWordsNotice is not null && unfinished.Value is JsonObject pending) pending["openWords"] = openWordsNotice;
            return unfinished.Refusal?.Code == "job.not-found" &&
                ProposalTrialReads.AppliedRefusal(context.ProjectPath, proposal) is { } applied
                    ? ToolOutcome.Refused(applied) : unfinished;
        }
        var waited = await Task.Run(() => JobCommands.WaitForJob(
            new WaitForJobRequest(context.ProjectPath, job, context.ProductVersion, JobCommands.DefaultWaitTimeout),
            cancellationToken: cancellation, trialProposal: proposal));
        if (!waited.Succeeded) return ToolOutcome.Refused(waited.Refusal!);
        var answer = await Task.Run(() => TrialReviewTools.ReadJob(context, proposal, job, JobCommands.DefaultWaitTimeout, cancellation));
        var withNote = affectedNote is null || answer.Refusal is not null ? answer
            : answer with { Next = affectedNote + (answer.Next is null ? "" : " " + answer.Next) };
        // A Trial that queued behind another parse says how long, beside the report.
        if (waitedMs is { } waitedFor && withNote.Value is JsonObject reportObject) reportObject["waitedMs"] = waitedFor;
        if (parserWarning is not null && withNote.Value is JsonObject warned) warned["parserWarning"] = parserWarning;
        if (openWordsNotice is not null && withNote.Value is JsonObject noticed) noticed["openWords"] = openWordsNotice;
        return withNote;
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
