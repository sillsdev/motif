using System.Text.Json;
using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Platform;
using SIL.TextEditing.Markdown.Records;
using SIL.TextEditing.Project;

namespace SIL.Motif.Commands.Records;

/// <summary>
/// The <c>import --file</c> command: plans an edited record file against the saved project, lowers the plan to
/// operations, and either reports what it found (a dry run, which writes nothing) or stages the operations in a new
/// Draft. It never applies: nothing touches the live project until Apply. The CLI and the MCP tool both call this and return
/// its <see cref="RecordImportResponse"/>.
/// </summary>
public static partial class RecordImportCommand
{
    private const string DryRun = "dryRun";
    private const string DraftMode = "draft";

    /// <summary>The shipped overlays in the order a file's kind is looked for; each yields its own schema.</summary>
    internal static readonly Func<string>[] Overlays =
    [
        () => ProjectRecordSchema.LexiconEntryOverlay,
        () => ProjectRecordSchema.NotebookRecordOverlay,
        () => ProjectRecordSchema.ListItemOverlay,
        () => ProjectRecordSchema.PhonologicalRuleOverlay,
    ];

    /// <summary>Runs the import described by <paramref name="request"/>.</summary>
    public static CommandOutcome<RecordImportResponse> Run(RecordImportRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if ((request.FilePath is null) == (request.DirPath is null))
            return Refused(RefusalCodes.RecordImportFileOrDir, FailureReason.InvalidArgument, "Give --file or --dir, not both.");
        if (request.DraftName is not null &&
            ProposalCommands.PersonOnlyComposersRefusal(ProposalCommands.RecordImportComposers, actor.IsAgent || request.Autonomous) is { } personOnly)
            return CommandOutcome<RecordImportResponse>.Refused(personOnly);
        if (actor.IsAgent && RefuseOutsideAgentRoots(request.ProjectPath, (request.FilePath ?? request.DirPath)!, MachineScope.CurrentDirectory) is { } outside)
            return CommandOutcome<RecordImportResponse>.Refused(outside);
        if (request.DirPath is not null) return SplitDirResponse(RunDir(request, actor), request);
        if (PagingRefusal(request, RecordImportPaging.PageSize) is { } paging) return CommandOutcome<RecordImportResponse>.Refused(paging);
        if (request.Strict && request.DraftName is null)
            return Refused(RefusalCodes.RecordImportStrictNeedsDraft, FailureReason.InvalidArgument,
                "Strict applies to staging, so it needs a Draft name.");
        if (request.Append && request.DraftName is null)
            return Refused(RefusalCodes.RecordImportAppendNeedsDraft, FailureReason.InvalidArgument,
                "Append adds to an existing Draft, so it needs a Draft name.");
        string text;
        try
        {
            text = File.ReadAllText(request.FilePath!);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return Refused(RefusalCodes.RecordImportFileUnreadable, FailureReason.InvalidArgument,
                "The record file could not be read: " + exception.GetType().Name + ".",
                ("file", Path.GetFileName(request.FilePath!)));
        }
        var located = ProjectStoreCommand.LocateProject(request.ProjectPath);
        if (!located.Succeeded) return CommandOutcome<RecordImportResponse>.Refused(located.Refusal!);

        var read = ProjectStoreCommand.RunOperation(request.ProjectPath, () =>
            ProjectReadCache.ReadSaved(located.Value!, (_, cache) =>
            {
                Planned? planned;
                try
                {
                    planned = Plan(cache, text, validate: true);
                }
                catch (RecordImportScratchException exception)
                {
                    return CommandOutcome<Planned>.Refused(new Refusal(RefusalCodes.RecordImportPlanRefused, FailureReason.Refused,
                        exception.Message, new Dictionary<string, string> { ["refusalKind"] = "scratch-failed" }));
                }
                return planned is not null ? CommandOutcome<Planned>.Success(planned)
                    : CommandOutcome<Planned>.Refused(new Refusal(RefusalCodes.RecordImportPlanRefused, FailureReason.Refused,
                        "The file names no known record kind in its record: line, so it was not planned.",
                        new Dictionary<string, string> { ["refusalKind"] = "unknown-record-kind" }));
            }));
        if (!read.Succeeded) return CommandOutcome<RecordImportResponse>.Refused(read.Refusal!);
        var found = read.Value!;

        if (found.Plan.ChangeSet.IsRefusedWhole && AlreadyApplied(request.ProjectPath, text, found.Plan))
            return request.DraftName is null
                ? CommandOutcome<RecordImportResponse>.Success(new RecordImportResponse(DryRun, found.Plan.Kind,
                    CanonicalId.FromGuid(found.Plan.RecordGuid!.Value).Value, "unchanged", 0, 0, 0, [], [], AlreadyApplied: true))
                : Refused(RefusalCodes.RecordImportNothingToStage, FailureReason.Refused,
                    "The file was already applied: a Proposal made from this same file left the record as it is, so no Draft was made.",
                    ("alreadyApplied", "true"));

        if (found.Plan.ChangeSet.IsRefusedWhole)
            return CommandOutcome<RecordImportResponse>.Refused(WholeFileRefusal(found));

        if (found.Lowering.WholeFile is { } shape)
            return CommandOutcome<RecordImportResponse>.Refused(WholeCreateRefusal(found, shape));

        if (request.DraftName is null)
            return CommandOutcome<RecordImportResponse>.Success(Summarize(found, found.Lowering, DryRun, request, null, null));

        if (found.Plan.BaseVerdict == ProjectRecordBaseVerdict.New)
        {
            var creating = StageCreate(request, found);
            if (creating is not null) return creating;
        }

        if (request.Strict && Refusals(found, found.Lowering).Count > 0)
            return Refused(RefusalCodes.RecordImportStrictRefused, FailureReason.Refused,
                "Strict mode: the file has changes that were refused, so no Draft was made. Run it without a Draft name to list them.",
                ("refusals", Refusals(found, found.Lowering).Count.ToString()));

        if (found.Lowering.Operations.Count == 0)
            return Refused(RefusalCodes.RecordImportNothingToStage, FailureReason.Refused,
                "The file lowers to no operation, so no Draft was made.",
                ("changes", found.Plan.ChangeSet.Changes.Count.ToString()),
                ("refusals", Refusals(found, found.Lowering).Count.ToString()));

        string? proposalId = null;
        if (!request.Append)
        {
            var created = ProposalCommands.New(new(request.ProjectPath, MotifProductVersion.CurrentText, request.DraftName, "Record import"), actor);
            if (!created.Succeeded) return CommandOutcome<RecordImportResponse>.Refused(created.Refusal!);
            proposalId = created.Value!.ProposalId;
        }
        BeforeStage.Value?.Invoke();
        // The stage plans the file again against the project it reads and stages only if that is what was previewed.
        var staged = ProposalCommands.StageRecordImport(request.ProjectPath, request.DraftName,
            found.Plan.Export?.Base ?? "", cache =>
            {
                if (Plan(cache, text, validate: false) is not { } again || again.Digest != found.Digest)
                    throw new RecordImportChangedException();
                return found.Lowering;
            }, found.Plan.Kind == RecordImportProvenance.LexiconKind, actor, RecordedEntry(Path.GetFileName(request.FilePath!), text, found), request.Autonomous);
        if (!staged.Succeeded)
        {
            if (request.Append) return CommandOutcome<RecordImportResponse>.Refused(staged.Refusal!);
            // A Draft this command made and could not fill is not left behind.
            var discarded = ProposalCommands.DiscardNamedDraft(
                new(request.ProjectPath, MotifProductVersion.CurrentText, request.DraftName, null), actor);
            if (discarded.Succeeded) return CommandOutcome<RecordImportResponse>.Refused(staged.Refusal!);
            var facts = new Dictionary<string, string>(staged.Refusal!.Facts)
            {
                ["draftNotDiscarded"] = request.DraftName,
                ["discardRefusal"] = discarded.Refusal!.Code,
            };
            return CommandOutcome<RecordImportResponse>.Refused(new Refusal(staged.Refusal.Code, staged.Refusal.Reason,
                staged.Refusal.Message + " The empty Draft '" + request.DraftName + "' could not be discarded; discard it with discard-draft.",
                facts));
        }
        return CommandOutcome<RecordImportResponse>.Success(Summarize(found, staged.Value!.Lowering, DraftMode, request,
            staged.Value.Composed.DraftName, proposalId ?? staged.Value.ProposalId));
    }

    /// <summary>A folder's summary lists no rows; a row page holds fewer rows, not shorter ones, to fit.</summary>
    private static CommandOutcome<RecordImportResponse> SplitDirResponse(CommandOutcome<RecordImportResponse> outcome, RecordImportRequest request)
    {
        if (!outcome.Succeeded || outcome.Value!.Dir is null) return outcome;
        var response = outcome.Value;
        if (response.Files is { } rows)
        {
            var start = request.CursorOffset();
            var listed = rows.Count;
            while (listed > 1 && ProjectionJson.ToUtf8Bytes(response with { Files = rows.Take(listed).ToList() }).Length > RecordImportPaging.PageBytes)
                listed--;
            if (listed < rows.Count)
                response = response with { Files = rows.Take(listed).ToList(), NextCursor = ResultPaging.Cursor(start + listed) };
        }
        return CommandOutcome<RecordImportResponse>.Success(response);
    }

    /// <summary>A planned file, what would be staged, and a digest taken before any refusal.</summary>
    private sealed record Planned(ProjectRecordSchemaResult Schema, ProjectRecordPlan Plan, RecordLowering Lowering, string Digest);

    private static Planned? Plan(LcmCache cache, string text, bool validate, SchemaSet? schemas = null, RecordBatch? batch = null,
        IReadOnlyDictionary<Guid, string>? batchClasses = null, Parsed? parsed = null)
    {
        var name = KindName(text);
        if (name is null) return null;
        if ((schemas ?? new SchemaSet(cache)).For(name) is not { } resolved) return null;
        resolved.Importer.Batch = batch;
        resolved.Lowerer.BatchClasses = batchClasses;
        using var composing = new ComposingScratch(cache.ProjectId.Path);
        resolved.Lowerer.Composing = composing;
        try
        {
            var plan = resolved.Importer.Plan(parsed?.Read ?? ReadFile(resolved.Importer, text), resolved.Catalog);
            var full = resolved.Lowerer.Lower(cache, plan);
            return new(resolved.Schema, plan, validate ? ValidateOnScratch(cache, plan, full) : full, Digest(full.Operations));
        }
        finally
        {
            resolved.Lowerer.Composing = null;
        }
    }

    /// <summary>A test sets a one-element array here to count the record files its own call read; per call, so parallel collections do not mix counts.</summary>
    internal static readonly TestHook<int[]> FileReads = new();

    private static RecordFileRead ReadFile(ProjectRecordImporter importer, string text, bool guessOwn = false)
    {
        if (FileReads.Value is { } reads) Interlocked.Increment(ref reads[0]);
        return importer.Read(text, guessOwn);
    }

    /// <summary>A folder file as first read; read again if a link missed the batch.</summary>
    private sealed record Parsed(RecordFileRead Read, bool Complete);

    /// <summary>What one record kind needs to plan and lower a file.</summary>
    private sealed record KindTools(ProjectRecordSchemaResult Schema, ProjectRecordImporter Importer,
        CatalogWritableFields Catalog, RecordChangeSetLowerer Lowerer);

    /// <summary>The overlays' schemas, generated on first need and shared by a batch.</summary>
    private sealed class SchemaSet(LcmCache cache)
    {
        private readonly List<KindTools> _generated = [];

        public KindTools? For(string kindName)
        {
            foreach (var tools in _generated)
                if (tools.Schema.Schema.Kind(kindName) is not null) return tools;
            while (_generated.Count < Overlays.Length)
            {
                var schema = ProjectRecordSchema.Generate(cache, Overlays[_generated.Count]());
                var tools = new KindTools(schema, new ProjectRecordImporter(new ProjectRecordExporter(cache, schema)),
                    new CatalogWritableFields(schema), new RecordChangeSetLowerer(schema, new RecordWritableFields(schema)));
                _generated.Add(tools);
                if (schema.Schema.Kind(kindName) is not null) return tools;
            }
            return null;
        }
    }

    /// <summary>The whole unquoted value of the front matter's record: line.</summary>
    private static string? KindName(string text)
    {
        using var reader = new StringReader(text);
        if (reader.ReadLine()?.TrimEnd() != "---") return null;
        while (reader.ReadLine() is { } line && line.TrimEnd() != "---")
        {
            if (!line.StartsWith("record:", StringComparison.Ordinal)) continue;
            var value = line["record:".Length..].Trim();
            if (value.Length >= 2 && value[0] is '"' or '\'' && value[^1] == value[0]) value = value[1..^1];
            return value;
        }
        return null;
    }

    private static CommandOutcome<RecordImportResponse>? StageCreate(RecordImportRequest request, Planned found)
    {
        var guid = found.Plan.RecordGuid!.Value;
        var scan = ScanPending(request.ProjectPath, guid);
        if (!scan.Succeeded)
            return Refused(RefusalCodes.RecordImportGuidPendingUnchecked, FailureReason.Refused,
                "Other Drafts and Proposals could not be read to see whether one already creates " + guid.ToString("D") + ", so nothing was staged. Try again.",
                ("guid", CanonicalId.FromGuid(guid).Value), ("storeRefusal", scan.Refusal!.Code));
        if (scan.Value!.Unreadable is { } unreadable)
            return Refused(RefusalCodes.RecordImportGuidPendingUnchecked, FailureReason.Refused,
                UncheckedDraftMessage(unreadable), ("guid", CanonicalId.FromGuid(guid).Value), ("draftProposal", unreadable));
        if (scan.Value!.Name is { } pending)
            return Refused(RefusalCodes.RecordImportGuidPending, FailureReason.Refused,
                "Proposal " + pending + " already creates " + guid.ToString("D") + ". Apply or discard it first, or use another GUID.",
                ("guid", CanonicalId.FromGuid(guid).Value), ("proposal", pending));
        if (found.Lowering.Operations.Count > 0) return null;
        return Refused(RefusalCodes.RecordImportCreateKindNotCreatable, FailureReason.Refused,
            CreateNotLowered, ("reason", "not-yet-lowered"), ("recordKind", found.Plan.Kind ?? ""),
            ("guid", CanonicalId.FromGuid(guid).Value));
    }

    private static Refusal WholeCreateRefusal(Planned found, RecordLoweringRefusal shape)
    {
        var refusal = shape.ToRefusal();
        var facts = new Dictionary<string, string>(refusal.Facts) { ["baseVerdict"] = found.Plan.BaseVerdict.ToString().ToLowerInvariant() };
        if (found.Plan.Kind is { } kind) facts["recordKind"] = kind;
        return new Refusal(refusal.Code, refusal.Reason, Clip(refusal.Message, 600)!, facts);
    }

    internal const string CreateNotLowered =
        "The file plans a new record of a kind whose creation is not yet lowered to operations, so nothing was staged. Use the dry run to check the file.";

    /// <summary>The first open Draft or Proposal that names the entity id.</summary>
    private static CommandOutcome<PendingScan> ScanPending(string projectPath, Guid guid)
    {
        var id = CanonicalId.FromGuid(guid).Value;
        return ProjectStoreCommand.ReadExisting(projectPath, CommandOutcome<PendingScan>.Success(new(null)), (database, _) =>
        {
            var repository = new SIL.Motif.Worker.Store.ProposalRepository(database);
            foreach (var record in repository.ListDrafts())
            {
                if (!ParsesAsJson(record.ProposalJson)) return CommandOutcome<PendingScan>.Success(new(null, record.ProposalId.Value));
                if (record.ProposalJson!.Contains(id, StringComparison.Ordinal))
                    return CommandOutcome<PendingScan>.Success(new(record.DraftName ?? record.ProposalId.Value));
            }
            foreach (var record in repository.List(new(null, false)).Where(record => record.DraftName is null))
                if (record.ProposalJson?.Contains(id, StringComparison.Ordinal) == true)
                    return CommandOutcome<PendingScan>.Success(new(record.ProposalId.Value));
            return CommandOutcome<PendingScan>.Success(new(null));
        });
    }

    internal sealed record PendingScan(string? Name, string? Unreadable = null);

    /// <summary>Whether a Draft's stored text reads as JSON; one that does not cannot be checked.</summary>
    private static bool ParsesAsJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string UncheckedDraftMessage(string proposalId) =>
        $"Draft {proposalId} could not be read to see whether it already creates this record, so nothing was staged. Repair or discard that Draft, then try again.";

    private static Refusal WholeFileRefusal(Planned found)
    {
        var whole = found.Plan.ChangeSet.Refusals.First(item => item.WholeFile);
        var facts = new Dictionary<string, string>
        {
            ["refusalKind"] = whole.Kind.ToString(),
            ["baseVerdict"] = found.Plan.BaseVerdict.ToString().ToLowerInvariant(),
        };
        if (found.Plan.Kind is { } kind) facts["recordKind"] = kind;
        if (whole.Field.Length > 0) facts["field"] = whole.Field;
        var message = "The record file was refused whole (" + whole.Kind + "): " + Clip(whole.Reason, 300);
        return whole.Kind switch
        {
            RecordRefusalKind.CreateKindNotCreatable => new Refusal(RefusalCodes.RecordImportCreateKindNotCreatable, FailureReason.Refused, message, facts),
            RecordRefusalKind.CreatePartial => new Refusal(RefusalCodes.RecordImportCreatePartial, FailureReason.Refused, message, facts),
            RecordRefusalKind.RecordGone => new Refusal(RefusalCodes.RecordImportRecordGone, FailureReason.Refused, message, facts),
            RecordRefusalKind.GuidInvalid => new Refusal(RefusalCodes.RecordImportGuidInvalid, FailureReason.Refused, message, facts),
            RecordRefusalKind.GuidRetired => new Refusal(RefusalCodes.RecordImportGuidRetired, FailureReason.Refused, message, facts),
            RecordRefusalKind.CreateComputedField => new Refusal(RefusalCodes.RecordImportCreateComputedField, FailureReason.Refused, message, facts),
            RecordRefusalKind.CreateReservedField => new Refusal(RefusalCodes.RecordImportCreateReservedField, FailureReason.Refused, message, facts),
            RecordRefusalKind.ReferenceToDeleted => new Refusal(RefusalCodes.RecordImportReferenceToDeleted, FailureReason.Refused, message, facts),
            _ => new Refusal(RefusalCodes.RecordImportPlanRefused, FailureReason.Refused, message, facts),
        };
    }

    private static List<RecordImportRefusal> Refusals(Planned found, RecordLowering lowering, int length = int.MaxValue)
    {
        var rows = new List<RecordImportRefusal>();
        foreach (var refusal in found.Plan.ChangeSet.Refusals)
            rows.Add(new(refusal.Kind == RecordRefusalKind.ReferenceToDeleted ? RefusalCodes.RecordImportReferenceToDeleted : RefusalCodes.RecordImportChangeRefused, null, refusal.Field,
                refusal.ObjectGuid is { } guid ? CanonicalId.FromGuid(guid).Value : null,
                refusal.Kind + ": " + refusal.Reason));
        foreach (var refusal in lowering.Refusals)
            rows.Add(new(refusal.Code, refusal.Class, refusal.Field,
                refusal.ObjectGuid is { } guid ? CanonicalId.FromGuid(guid).Value : null, refusal.Reason));
        return rows;
    }

    /// <summary>The refusal for a bad cursor or limit, or null.</summary>
    private static Refusal? PagingRefusal(RecordImportRequest request, int defaultLimit)
    {
        var limit = request.Limit ?? defaultLimit;
        if (request.DirPath is not null && request.Limit is not null && request.Rows != true && request.Cursor is null)
            return new Refusal(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument, "A folder import lists file rows only with rows, so give rows with limit.");
        if (request.CursorOffset() < 0)
            return new Refusal(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument, "The cursor must be the nextCursor a previous page returned.");
        if (!ResultPaging.IsValid(0, limit))
            return new Refusal(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument, $"Use a limit from 1 to {ResultPaging.MaxLimit}.");
        return null;
    }

    private static RecordImportIncompleteRecord IncompleteRecord(string path, string? record, IReadOnlyList<RecordImportRefusal> refusals) =>
        new(path, record, refusals.Count, refusals.Select(refusal => refusal.Field.Length > 0 ? refusal.Field : refusal.Code)
            .Distinct(StringComparer.Ordinal).Take(RecordImportPaging.SummaryIncompleteRows).ToList());

    private static RecordImportIncomplete? Clipped(RecordImportIncomplete? incomplete, int length, bool keepMissing = true) =>
        incomplete is null ? null : incomplete with
        {
            First = incomplete.First.Select(item => item with
            {
                Path = Clip(item.Path, Math.Max(length, 40))!,
                Missing = keepMissing && item.Missing is { Count: > 0 } missing
                    ? missing.Select(name => Clip(name, Math.Max(length, 16))!).ToList()
                    : null,
            }).ToList(),
        };

    /// <summary>The counts-only summary, or with a cursor or limit a page of whole entries.</summary>
    private static RecordImportResponse Summarize(Planned found, RecordLowering lowering, string mode, RecordImportRequest request,
        string? draftName, string? proposalId)
    {
        var refusals = Refusals(found, lowering);
        var operations = lowering.Operations;
        var changes = found.Plan.ChangeSet.Changes;
        var record = found.Plan.RecordGuid is { } guid ? CanonicalId.FromGuid(guid).Value : null;
        var verdict = found.Plan.BaseVerdict.ToString().ToLowerInvariant();
        var longest = Math.Max(Math.Max(operations.Count, refusals.Count), changes.Count);
        var incomplete = found.Plan.BaseVerdict == ProjectRecordBaseVerdict.New && operations.Count > 0 && refusals.Count > 0
            ? new RecordImportIncomplete(1, [IncompleteRecord(Path.GetFileName(request.FilePath!), record, refusals)])
            : null;
        if (request.Cursor is null && request.Limit is null)
            return SummaryOf(mode, found.Plan.Kind, record, verdict, changes, operations, refusals, draftName, proposalId,
                longest > 0 ? ResultPaging.Cursor(0) : null, incomplete);

        var start = request.CursorOffset();
        var size = request.Limit ?? RecordImportPaging.PageSize;
        for (var count = Math.Min(size, Math.Max(1, longest - start)); ; count--)
        {
            var response = new RecordImportResponse(mode, found.Plan.Kind, record, verdict, changes.Count, operations.Count, refusals.Count,
                operations.Skip(start).Take(count).Select(operation => new RecordImportOperation(operation.OperationId.Value,
                    operation.Kind, operation.Target?.Value)).ToList(),
                refusals.Skip(start).Take(count).ToList(), draftName, proposalId,
                changes.Skip(start).Take(count).Select((change, offset) => ChangeRow(change,
                    lowering.RefusedChanges?.GetValueOrDefault(start + offset))).ToList(),
                null, null, null, ResultPaging.NextCursor(start, Math.Min(count, Math.Max(0, longest - start)), longest),
                Incomplete: Clipped(incomplete, RecordImportPaging.TextLength));
            if (count <= 1 || ProjectionJson.ToUtf8Bytes(response).Length <= RecordImportPaging.PageBytes) return response;
        }
    }

    /// <summary>The summary, with the tallies, missing fields and paths cut until it fits 2 KB.</summary>
    internal static RecordImportResponse SummaryOf(string mode, string? kind, string? record, string verdict,
        IReadOnlyList<RecordChange> changes, IReadOnlyList<OperationEnvelope> operations, IReadOnlyList<RecordImportRefusal> refusals,
        string? draftName, string? proposalId, string? firstPage, RecordImportIncomplete? incomplete)
    {
        var byField = changes.GroupBy(change => change.Field, StringComparer.Ordinal).Select(group => (group.Key, group.Count())).ToList();
        var byKind = operations.GroupBy(operation => operation.Kind, StringComparer.Ordinal).Select(group => (group.Key, group.Count())).ToList();
        var byCode = refusals.GroupBy(refusal => refusal.Code, StringComparer.Ordinal).Select(group => (group.Key, group.Count())).ToList();
        for (var listed = 12; ; listed = listed > 1 ? listed / 2 : 0)
        {
            for (var length = RecordImportPaging.TextLength; length >= 1; length /= 3)
            {
                var response = new RecordImportResponse(mode, kind, record, verdict, changes.Count, operations.Count, refusals.Count,
                    [], [], Clip(draftName, length), proposalId, null, null, null, null, firstPage,
                    Tally(byField, listed, length), Tally(byKind, listed, length), Tally(byCode, listed, length),
                    Incomplete: Clipped(incomplete, length));
                if (ProjectionJson.ToUtf8Bytes(response).Length <= RecordImportPaging.SummaryBytes) return response;
            }
            if (listed == 0) break;
        }
        var withoutMissing = new RecordImportResponse(mode, kind, record, verdict, changes.Count, operations.Count, refusals.Count,
            [], [], Clip(draftName, 1), proposalId, null, null, null, null, firstPage,
            Tally(byField, 0, 1), Tally(byKind, 0, 1), Tally(byCode, 0, 1),
            Incomplete: Clipped(incomplete, 1, keepMissing: false));
        if (ProjectionJson.ToUtf8Bytes(withoutMissing).Length <= RecordImportPaging.SummaryBytes) return withoutMissing;
        return withoutMissing with { Incomplete = incomplete is null ? null : incomplete with { First = [] } };
    }

    private static RecordImportTally Tally(List<(string Name, int Count)> counts, int listed, int length) =>
        new(counts.OrderByDescending(item => item.Count).ThenBy(item => item.Name, StringComparer.Ordinal).Take(listed)
            .Select(item => new RecordImportCount(Clip(item.Name, length)!, item.Count)).ToList(),
            Math.Max(0, counts.Count - listed));

    private static RecordImportChange ChangeRow(RecordChange change, string? refusalCode) =>
        new(change.Kind.ToString(), change.ObjectType, change.Field,
            change.ObjectGuid is { } guid ? CanonicalId.FromGuid(guid).Value : null,
            change.WritingSystem, change.Old, change.New,
            refusalCode is null ? "staged" : "refused", refusalCode);

    /// <summary>
    /// Returns a refusal for an agent record file to read that leaves the allowed roots: the project's folder, the working directory and the
    /// folders an agent may write <c>--out</c> to (a record export lands in the last).
    /// </summary>
    /// <returns>The refusal, or <see langword="null"/> when the path may be read.</returns>
    public static Refusal? RefuseOutsideAgentRoots(string projectPath, string filePath, string workingDirectory) =>
        ReadFileGuard.IsInsideRoots(projectPath, filePath, workingDirectory) ? null : Unreadable(projectPath, filePath, workingDirectory);

    private static Refusal Unreadable(string projectPath, string filePath, string workingDirectory)
    {
        IReadOnlyList<string> roots;
        try { roots = ReadFileGuard.AllowedRoots(projectPath, workingDirectory); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            roots = [];
        }
        var rootsText = roots.Count == 0 ? "(none)" : string.Join(", ", roots);
        return new(
            RefusalCodes.RecordImportFileUnreadable,
            FailureReason.InvalidArgument,
            $"An agent may read a record file only under the project's folder, the working directory, the allowed --out folders, or MOTIF_ALLOWED_READ_ROOTS: {rootsText}. Move the file under one of them or add its folder to MOTIF_ALLOWED_READ_ROOTS.",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["file"] = SafeFileName(filePath),
                ["allowedRoots"] = string.Join(";", roots),
            });
    }

    private static string SafeFileName(string path)
    {
        try { return Path.GetFileName(path); }
        catch (ArgumentException) { return ""; }
    }

    private static string? Clip(string? text, int length)
    {
        if (text is null) return null;
        var line = text.ReplaceLineEndings(" ");
        return line.Length <= length ? line : line[..(length - 1)] + "\u2026";
    }

    private static CommandOutcome<RecordImportResponse> Refused(string code, FailureReason reason, string message,
        params (string Name, string Value)[] facts) =>
        CommandOutcome<RecordImportResponse>.Refused(new Refusal(code, reason, message,
            facts.ToDictionary(fact => fact.Name, fact => fact.Value)));
}
