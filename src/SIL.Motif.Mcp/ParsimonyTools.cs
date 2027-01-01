using System.Text.Json.Nodes;
using System.Text.Json;
using SIL.Motif.Contract.Query;
using SIL.Motif.Commands.Queries;
using ModelContextProtocol.Protocol;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Parsimony;

namespace SIL.Motif.Mcp;

internal static class ParsimonyTools
{
    internal const string MeasuresResourceUri = "motif://parsimony/measures";

    private static SIL.Motif.Commands.Catalog.CommandDescriptor MeasuresCommand =>
        SIL.Motif.Commands.Catalog.CommandCatalog.All.Single(command => command.RequestType == typeof(ListParsimonyMeasuresRequest));

    private static (string, JsonObject, bool)[] MeasuresArguments()
    {
        var wire = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        return [.. new[] { ("Limit", "limit"), ("Cursor", "cursor"), ("Out", "out"), ("Force", "force") }
            .Select(field => CatalogTools.RequestArgument<ListParsimonyMeasuresRequest>(field.Item1, field.Item2, wire))];
    }

    internal static IReadOnlyList<AgentTool> All { get; } =
    [
        new("motif_query", "Reads and groups forms, stems, uses or objects from available Trial evidence, reads forms at the Baseline or a Proposal, or reads the " + SIL.Motif.Contract.Query.Subjects.ReadSubjects.NameList() + " of a grammar state or Trial one LibLCM object per row; from readings with format manifests writes a Trial's four manifest files.", AgentClass.Read,
            SubjectQueryTool.Extend(Schema.Object(
                ("query", new JsonObject
                {
                    ["type"] = "object",
                    ["description"] = "A motif.query.v2 document: version \"motif.query.v2\", from, where (and/or/not over {field, op, value} " +
                        "predicates; ops eq ne in nin lt gt has regex contains exists; regex is anchored, contains is not), at, vs, " +
                        "sort, limit, group and the options below. Replaces every other query argument. The full JSON Schema is " +
                        "returned by motif_query with schema true and printed by motif query --schema. phon {\"phon\":\"Stop V Stop V\"} and env {\"env\":\"[Stop] / # _ V\"} match phonological patterns through PanGloss (syntax in the schema; class names from motif_query with from objects); morph, seq and realizes are reserved and refused as not yet available. "+
                        "Examples, one per source (all with \"version\":\"motif.query.v2\"): forms {\"from\":\"forms\",\"where\":{\"field\":\"kind\",\"op\":\"eq\",\"value\":\"suffix\"},\"group\":[\"morph-type\"]}; "+
                        "The grammar state goes in at (baseline, a Proposal id or trial:<jobId>) and vs is baseline only with a Proposal at and no group; group takes the columns of the from source.",
                }, false),
                ("from", Schema.String("Query source or subject (forms, wordforms, " + SIL.Motif.Contract.Query.Subjects.ReadSubjects.NameList() + "); required unless query is given.", [QuerySources.Forms, QuerySources.Wordforms, .. SubjectQueryTool.Names]), false),
                ("where", SubjectQueryTool.WhereSchema(Schema.Array("ANDed selectors.", Schema.Object(
                    ("col", Schema.String("Column name."), true),
                    ("op", Schema.String("Selector operator.", "is", "in", "not", "~", "has", "<", ">"), true),
                    ("value", Schema.String("Selector value."), true)))), false),
                ("group", Schema.StringArray("Columns to group by; required unless query is given."), false),
                ("distinct", Schema.String("A column of which a group needs two different values."), false),
                ("fold", Schema.String("Fold set of the fold column: comma-separated nfc, case, iy~y, o~u, e~i, c~k, from>to or project; default nfc,case."), false),
                ("min_count", Schema.Integer("Minimum group count.", 1, int.MaxValue), false),
                ("examples", Schema.Integer("Maximum examples per group.", 0, 1000), false),
                ("ids", Schema.Boolean("Include canonical ids."), false),
                ("raw_letters", Schema.Boolean("Use characters instead of graphemes."), false),
                ("segment_test", Schema.String("How phon and env test a segment: engine (the default) is rule application's test, a literal matches every segment with its feature bundle and a [class] the union of its members' features, and the spans are a superset of what a rule rewrites; identity is exact members only. Every phon and env result reports the mode it used.", "engine", "identity"), false),
                ("at", Schema.String("The grammar state to read: baseline, a Proposal id (its Trial copy when current, else a scratch build, labelled in the answer), trial:<jobId>, file:<fwdata> or retire:<ids>; rows carry the state's own parse. Leave out for the latest Trial's evidence."), false),
                ("vs", Schema.String("The state to compare with at (baseline, a Proposal id, trial:<jobId> or file:<fwdata>); a vs.<column> selector or sort reads this state. For words, approved:<file.jsonl> compares the parse with approved readings and export:<file> compares it with a words export a build wrote with format export."), false),
                ("sort", Schema.String("Order of an at run's rows: [vs.]column[:desc], with column form, base, kind, entry, id, morph-type, variant-type, environments, category, tokens, parse.state, parse.tokens, readings or signature; vs. reads the vs state."), false))
            ), true, true, false, true,
            (c, a, ct) =>
            {
                try
                {
                    if (SubjectQueryTool.Handles(a.Optional("from"))) return Task.FromResult(SubjectQueryTool.Run(c, a, ct));
                    var input = a.Copy();
                    input.Remove("project");
                    var cursor = a.Optional("cursor");
                    var outFile = a.Optional("out");
                    var force = a.Flag("force");
                    foreach (var paging in new[] { "cursor", "out", "force" }) input.Remove(paging);
                    if (input["query"] is { } queryNode)
                    {
                        if (queryNode is not JsonObject queryObject || input.Any(pair => pair.Key != "query"))
                            throw new ToolArgumentException("tool.invalid-argument", "query is one motif.query.v2 object and replaces every other argument; put the grammar state in query.at (baseline or a Proposal id) and the row order in query.sort.");
                        try
                        {
                            return Task.FromResult(ToolOutcome.From(!QueryDocument.TryParse(queryObject, out var document, out var documentRefusal)
                                ? CommandOutcome<FormsQueryResponse>.Refused(documentRefusal)
                                : FormsQueryCommand.Run(new FormsQueryRequest(c.ProjectPath, c.ProductVersion, document.ToRecord(), cursor, outFile, force), c.Actor, c.QueryCache,
                                    c.JobParserPath)));
                        }
                        catch (QueryRefusalException refused)
                        {
                            return Task.FromResult(ToolOutcome.From(CommandOutcome<FormsQueryResponse>.Refused(refused.Refusal)));
                        }
                    }
                    if (input["from"] is null || input["where"] is null || input["group"] is null)
                        throw new ToolArgumentException("tool.invalid-argument", "from, where and group are required unless query is given.");
                    var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
                        { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };
                    var record = JsonSerializer.Deserialize<QueryRecord>(input, options);
                    if (record is null) throw new JsonException("A query is required.");
                    return Task.FromResult(ToolOutcome.From(FormsQueryCommand.Run(
                        new FormsQueryRequest(c.ProjectPath, c.ProductVersion, record, cursor, outFile, force), c.Actor, c.QueryCache, c.JobParserPath)));
                }
                catch (JsonException error)
                {
                    throw new ToolArgumentException("tool.invalid-argument", error.Message);
                }
            }) { Requests = [typeof(FormsQueryRequest), typeof(SubjectQueryRequest)], FieldNames = new Dictionary<string, string?> { ["Query"] = null, ["Subject"] = "from", ["At"] = "at", ["Where"] = "where", ["Select"] = "select", ["Group"] = "group", ["Having"] = "having", ["Examples"] = "examples", ["Sort"] = "sort", ["Limit"] = "limit", ["Cursor"] = "cursor", ["Out"] = "out", ["Format"] = "format", ["Force"] = "force", ["FoldCase"] = "fold_case", ["In"] = "in", ["Vs"] = "vs", ["Twin"] = "twin", ["NoWait"] = "no_wait", ["NoParse"] = "no_parse", ["Sample"] = "sample", ["Signature"] = "signature", ["Pair"] = "pair", ["X"] = "x", ["With"] = "with", ["MaxX"] = "max_x", ["Segments"] = "segments", ["SplitHyphens"] = "split_hyphens", ["Affected"] = "affected", ["BudgetMs"] = "budget_ms", ["ExpectLoss"] = "expect_loss", ["ExpectChanged"] = "expect_changed", ["ExpectGoldDoubled"] = "expect_gold_doubled", ["Scope"] = "scope", ["MaxWords"] = "max_words" } },
        new("motif_parsimony_measures",
            string.Empty,
            AgentClass.Read,
            Schema.Object(MeasuresArguments()),
            true,
            true,
            false,
            false,
            (c, a, ct) => CatalogTools.Invoke(MeasuresCommand, c, a, ct)) { Requests = [typeof(ListParsimonyMeasuresRequest)] },

        new("motif_run_parsimony_measure",
            string.Empty,
            AgentClass.Evaluate,
            Schema.Object(
                ("measure_id", Schema.String("Exact registered measure id, or 'all' to run every supported measure " +
                    "in one job and read one Report per measure. A Grammar-group measure, or 'all', captures a " +
                    "Baseline first when none is current.", MeasureCatalog.All
                    .Where(measure => MeasureRunner.Supports(measure.Id)).Select(measure => measure.Id)
                    .Append(ParsimonyAdmission.AllMeasures).ToArray()), false),
                ("group", Schema.String("Run a whole group, or the one measure_id inside it: the Grammar group " +
                    "reads the grammar alone and captures a Baseline when none is current; the Text group reads " +
                    "the saved Parsimony Selection; 'all' runs both, and the Text group only when a Parsimony " +
                    "Selection is saved. With a group, evidence_scope is not used.",
                    ParsimonyGroupRequests.Names.ToArray()), false),
                ("evidence_scope", Schema.String("Which approved-word evidence to use.",
                    "default-selection", "project-approved"), false),
                ("job", Schema.String("Job id from a previous running result; omit to start a new measure."), false),
                ("wait_seconds", Schema.Integer("How long to wait for a result. Default 40.", 1, 300), false),
                ("out", Schema.String("A file to write every finding to. Without it an answer over the 8 KB read budget lists only the findings that fit."), false),
                ("force", Schema.Boolean("Whether out may replace an existing file."), false)),
            false,
            false,
            false,
            false,
            RunMeasure) { Requests = [typeof(EnqueueParsimonyReportRequest), typeof(WaitForParsimonyReportRequest),
            typeof(WaitForParsimonyReportSetRequest), typeof(EnqueueParsimonyGroupRequest)] },

        new("motif_parsimony_status",
            string.Empty,
            AgentClass.Read,
            Schema.Object(("proposal", Schema.String("The Proposal id."), true)),
            true,
            true,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ProposalParsimonyStatusCommand.Read(
                new ReadProposalParsimonyStatusRequest(c.ProjectPath, c.ProductVersion, a.Required("proposal")),
                c.JobParserPath)))) { Requests = [typeof(ReadProposalParsimonyStatusRequest)] },

        new("motif_retirement_review",
            "Reads the review state for one staged rule-based allomorph retirement Draft. It returns its latest " +
            "matching Dry Run and names evidence that is not available yet; it never invents a finding or parser result.",
            AgentClass.Read, Schema.Object(("draft_id", Schema.String("Exact staged Draft Proposal id."), true)),
            true, true, false, true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ParsimonyCommands.ReadRetirementReview(
                new ReadRetirementReviewRequest(c.ProjectPath, c.ProductVersion, a.Required("draft_id")))))) { Requests = [typeof(ReadRetirementReviewRequest)] },

        new("motif_revise_parsimony_disposition",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(
                ("draft", Schema.String("Draft name from motif_start_proposal."), true),
                ("record_id", Schema.String("Notebook record id of a current ruling head."), true),
                ("expected_heads", Schema.Array("Every current head with its exact content digest.",
                    Schema.Object(("revisionId", Schema.String("Portable id of the current revision."), true),
                        ("contentDigest", Schema.String("Canonical sha256 digest read with the revision."), true))), true),
                ("disposition", Schema.String("The revised choice.", "fix", "keep", "ask", "defer"), true),
                ("reason", Schema.String("Replacement reason; omit to preserve the current reason."), false),
                ("clear_reason", Schema.Boolean("Clear the current optional reason."), false),
                ("question", Schema.String("Required when disposition is ask."), false)),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ParsimonyCommands.ReviseDisposition(
                new ReviseParsimonyDispositionRequest(c.ProjectPath, c.ProductVersion, a.Required("draft"),
                    a.IntentJson("recordId", "expectedHeads", "disposition", "reason", "clearReason", "question")), c.Actor),
                r => $"Draft now has {r.OperationCount} operations. Saved to the Draft; nothing touches the live project until Apply."))) { Requests = [typeof(ReviseParsimonyDispositionRequest)] },

        new("motif_retract_parsimony_disposition",
            string.Empty,
            AgentClass.Draft,
            Schema.Object(
                ("draft", Schema.String("Draft name from motif_start_proposal."), true),
                ("record_id", Schema.String("Notebook record id of a current ruling head."), true),
                ("expected_heads", Schema.Array("Every current head with its exact content digest.",
                    Schema.Object(("revisionId", Schema.String("Portable id of the current revision."), true),
                        ("contentDigest", Schema.String("Canonical sha256 digest read with the revision."), true))), true)),
            false,
            false,
            false,
            true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(ParsimonyCommands.RetractDisposition(
                new RetractParsimonyDispositionRequest(c.ProjectPath, c.ProductVersion, a.Required("draft"),
                    a.IntentJson("recordId", "expectedHeads")), c.Actor),
                r => $"Draft now has {r.OperationCount} operations. Saved to the Draft; nothing touches the live project until Apply."))) { Requests = [typeof(RetractParsimonyDispositionRequest)] },
    ];

    internal static ListResourcesResult ListResources(bool includeMeasures) => new()
    {
        Resources = includeMeasures
            ? new[] { new Resource
                {
                    Uri = MeasuresResourceUri,
                    Name = "parsimony-measures",
                    Title = "Parsimony measures",
                    Description = "The fixed measure catalog available to this MCP profile.",
                    MimeType = "application/json",
                } }
                .Concat(EncodingGuides.Resources).ToList()
            : EncodingGuides.ListResources().Resources,
    };

    internal static ReadResourceResult ReadMeasuresResource(string projectPath, string productVersion)
    {
        var catalog = new ParsimonyMeasureCatalogResponse(MeasureCatalog.MeasureSetVersion, MeasureCatalog.All);
        return new ReadResourceResult
        {
            Contents =
            [
                new TextResourceContents
                {
                    Uri = MeasuresResourceUri,
                    MimeType = "application/json",
                    Text = ProjectionJson.Serialize(catalog),
                },
            ],
        };
    }

    private static async Task<ToolOutcome> RunMeasure(ServerContext context, ToolArgs args,
        CancellationToken cancellation)
    {
        var group = args.Optional("group");
        var measureId = group is null ? args.Required("measure_id") : args.Optional("measure_id");
        if (group is not null && args.Optional("evidence_scope") is not null)
            throw new ToolArgumentException("tool.invalid-argument",
                "evidence_scope is not used with a group; the group names its own evidence.");
        var evidenceScope = args.Optional("evidence_scope") switch
        {
            null or "default-selection" => ParsimonyEvidenceScopeKind.DefaultSelection,
            "project-approved" => ParsimonyEvidenceScopeKind.ProjectApproved,
            _ => throw new ToolArgumentException("tool.invalid-argument",
                "evidence_scope must be 'default-selection' or 'project-approved'."),
        };
        var outPath = args.Optional("out");
        var force = args.Flag("force");
        if (outPath is not null && OutFileGuard.Check(outPath, force, context.ProjectPath, context.Actor) is { } outRefusal)
            return ToolOutcome.Refused(outRefusal);
        var jobId = args.Optional("job");
        if (jobId is null)
        {
            var queued = group is null
                ? ParsimonyCommands.Enqueue(new EnqueueParsimonyReportRequest(
                    context.ProjectPath, context.ProductVersion, measureId!, evidenceScope), context.JobParserPath)
                : ParsimonyCommands.EnqueueGroup(new EnqueueParsimonyGroupRequest(
                    context.ProjectPath, context.ProductVersion, group, measureId), context.JobParserPath);
            if (!queued.Succeeded) return ToolOutcome.Refused(queued.Refusal!);
            jobId = queued.Value!.JobId;
        }
        context.StartRunner();

        var timeout = TimeSpan.FromSeconds(Math.Clamp(args.Int("wait_seconds", 40), 1, 300));
        // The wait polls without blocking, and a cancelled call cancels the job it started.
        measureId ??= group!;
        if (group is not null || measureId == ParsimonyAdmission.AllMeasures)
        {
            var all = await ParsimonyCommands.WaitAllAsync(new WaitForParsimonyReportSetRequest(
                context.ProjectPath, context.ProductVersion, jobId, timeout), cancellation, context.StartRunner)
                .ConfigureAwait(false);
            return all.Succeeded ? ToolOutcome.From(ParsimonyReportBudget.Deliver(all, outPath, force, context.ProjectPath,
                context.Actor, WholeReportStep(jobId))) : StillRunningOrRefused(context, all.Refusal!, jobId, measureId);
        }
        var waited = await ParsimonyCommands.WaitAsync(new WaitForParsimonyReportRequest(
            context.ProjectPath, context.ProductVersion, jobId, timeout), cancellation, context.StartRunner)
                .ConfigureAwait(false);
        return waited.Succeeded ? ToolOutcome.From(ParsimonyReportBudget.Deliver(waited, outPath, force, context.ProjectPath,
            context.Actor, WholeReportStep(jobId))) : StillRunningOrRefused(context, waited.Refusal!, jobId, measureId);
    }

    private static string WholeReportStep(string jobId) =>
        $"To write every finding to a file without a new run, call motif_run_parsimony_measure again with job '{jobId}', " +
        "the same measure_id or group, and out.";

    private static ToolOutcome StillRunningOrRefused(ServerContext context, Refusal refusal, string jobId,
        string measureId)
    {
        if (refusal.Code != "job.wait-timeout") return ToolOutcome.Refused(refusal);
        var running = new JsonObject
        {
            ["status"] = "running",
            ["jobId"] = jobId,
            ["measureId"] = measureId,
        };
        if (context.RunnerWarning is { } warning) running["runnerWarning"] = warning;
        return ToolOutcome.Ok(running, context.RunnerWarning is null
            ? "Repeat this tool with the same measure_id and the returned job id to read the Report."
            : "No runner could start, so this job will not progress: fix the runnerWarning, then repeat this tool with the same measure_id and job id.", jobId);
    }
}
