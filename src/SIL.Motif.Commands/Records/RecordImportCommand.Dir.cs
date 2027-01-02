using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Runner.Operations;
using SIL.TextEditing.Markdown.Records;
using SIL.TextEditing.Project;

namespace SIL.Motif.Commands.Records;

/// <summary>The folder holds more files or operations than one Proposal takes.</summary>
internal sealed class RecordImportBatchTooLargeException(int files, int operations) : Exception("The folder is too large.")
{
    public int Files { get; } = files;
    public int Operations { get; } = operations;
}

/// <summary>Files the scratch pass showed must be refused with a file already refused; the folder is planned again on a clean copy without them.</summary>
internal sealed class RecordImportCascadeException(IReadOnlyDictionary<string, Refusal> refused) : Exception("The folder needs another pass.")
{
    public IReadOnlyDictionary<string, Refusal> Refused { get; } = refused;
}

public static partial class RecordImportCommand
{
    private const string CreatedStatus = "created";
    private const string UpdatedStatus = "updated";
    private const string UnchangedStatus = "unchanged";
    private const string RefusedStatus = "refused";

    /// <summary>Tests lower the caps to try them at the limit and one over without making thousands of files, for their own async flow only.</summary>
    internal static readonly TestHook<ImportCaps> CapsOverride = new();

    /// <summary>The file and operation caps a test puts in place of the shipped ones.</summary>
    internal sealed record ImportCaps(int Files, int Operations);

    private static int MaxFiles => CapsOverride.Value?.Files ?? RecordImportPaging.MaxFiles;
    private static int MaxOperations => CapsOverride.Value?.Operations ?? RecordImportPaging.MaxOperations;

    /// <summary>One file of the folder as it was read.</summary>
    private sealed record DirInput(string Path, string FullPath, string? Text, string? Sha, string? ReadError);

    /// <summary>One file's row, with what the plan made of it.</summary>
    private sealed class DirFile(DirInput input)
    {
        public DirInput Input { get; } = input;
        public Planned? Planned { get; set; }
        public RecordLowering? Lowering { get; set; }
        public string Status { get; set; } = UnchangedStatus;
        public string Verdict { get; set; } = "not-checked";
        public string? Kind { get; set; }
        public Guid? Record { get; set; }
        public string? Base { get; set; }
        public string? Code { get; set; }
        public string? Reason { get; set; }
        public int Changes { get; set; }
        public int RefusedChanges { get; set; }
        /// <summary>The batch objects this file's new records and owned objects are.</summary>
        public IReadOnlyCollection<Guid> Owns { get; set; } = [];
        /// <summary>Paths of the other files of the folder this file refers to or depends on.</summary>
        public SortedSet<string> DependsOn { get; } = new(StringComparer.Ordinal);
        public int Operations => Status is CreatedStatus or UpdatedStatus ? Lowering?.Operations.Count ?? 0 : 0;

        public void Refuse(Refusal refusal) => Refuse(refusal.Code, refusal.Message);

        public void Refuse(string code, string reason)
        {
            Status = RefusedStatus;
            Code = code;
            Reason = Clip(reason, 300);
        }
    }

    /// <summary>The plan of a whole folder: each file's row and the digest a stage compares.</summary>
    private sealed record BatchPlan(IReadOnlyList<DirFile> Files, string Digest)
    {
        /// <summary>The saved project files the plan was made against; a stage that finds them byte for byte the same need not plan again.</summary>
        public string? ProjectFingerprint { get; init; }

        /// <summary>The existing entries the new ones renumber or point at; null for a plan that was not tried on a scratch copy or creates no entry.</summary>
        public RecordImportReview? Review { get; init; }

        public IEnumerable<DirFile> Staged => Files.Where(file => file.Status is CreatedStatus or UpdatedStatus);

        public RecordLowering Lowering => new(Staged.SelectMany(file => file.Lowering!.Operations).ToList(),
            Staged.SelectMany(file => file.Lowering!.Refusals).ToList(),
            Staged.SelectMany(file => file.Lowering!.PlanRefusals).ToList());

        public int Count(string status) => Files.Count(file => file.Status == status);
        public int RefusedChanges => Staged.Sum(file => file.RefusedChanges);
    }

    private sealed record DirListing(IReadOnlyList<(string Relative, string Full)> Files, int Ignored);

    private static CommandOutcome<RecordImportResponse> RunDir(RecordImportRequest request, Actor actor)
    {
        if (PagingRefusal(request, RecordImportPaging.PageSize) is { } paging) return CommandOutcome<RecordImportResponse>.Refused(paging);
        if (request.Strict && request.DraftName is null)
            return Refused(RefusalCodes.RecordImportStrictNeedsDraft, FailureReason.InvalidArgument,
                "Strict applies to staging, so it needs a Draft name.");
        if (request.Append && request.DraftName is null)
            return Refused(RefusalCodes.RecordImportAppendNeedsDraft, FailureReason.InvalidArgument,
                "Append adds to an existing Draft, so it needs a Draft name.");
        foreach (var (name, value) in new[] { ("source", request.Source), ("revision", request.Revision), ("licence", request.Licence) })
            if (value is not null && (value.Length > RecordImportPaging.MaxOptionLength || value.Any(char.IsControl)))
                return Refused(RefusalCodes.RecordImportOptionInvalid, FailureReason.InvalidArgument,
                    "--" + name + " must be text of at most " + RecordImportPaging.MaxOptionLength + " characters with no control characters.",
                    ("option", name));
        var listed = ListDir(request.DirPath!);
        if (!listed.Succeeded) return CommandOutcome<RecordImportResponse>.Refused(listed.Refusal!);
        var located = ProjectStoreCommand.LocateProject(request.ProjectPath);
        if (!located.Succeeded) return CommandOutcome<RecordImportResponse>.Refused(located.Refusal!);
        if (request.ReportPath is { } report && (File.Exists(report) || Directory.Exists(report) ||
            !Directory.Exists(Path.GetDirectoryName(MachineScope.FullPath(report)))))
            return Refused(RefusalCodes.RecordExportOutputUnwritable, FailureReason.InvalidArgument,
                "The report file cannot be written at the path given, or a file is already there.",
                ("file", Path.GetFileName(report)));

        var inputs = listed.Value!.Files.Select(item => ReadInput(item.Relative, item.Full)).ToList();
        var excluded = new Dictionary<string, Refusal>(StringComparer.Ordinal);
        CommandOutcome<BatchPlan> read;
        RecordImportCascadeException? cascade;
        // A file whose operations fail unexpectedly is left out and the folder is planned again on a clean copy.
        while (true)
        {
            cascade = null;
            read = ProjectStoreCommand.RunOperation(request.ProjectPath, () =>
            ProjectReadCache.ReadSaved(located.Value!, (_, cache) =>
            {
                try
                {
                    var fingerprint = FingerprintOf(cache);
                    return CommandOutcome<BatchPlan>.Success(
                        PlanBatch(cache, inputs, validate: true, excluded) with { ProjectFingerprint = fingerprint });
                }
                catch (RecordImportScratchFileException exception)
                {
                    return CommandOutcome<BatchPlan>.Refused(new Refusal(RefusalCodes.RecordImportPlanRefused, FailureReason.Refused,
                        exception.Message, new Dictionary<string, string> { ["refusalKind"] = "scratch-failed", ["file"] = exception.Path }));
                }
                catch (RecordImportScratchException exception)
                {
                    return CommandOutcome<BatchPlan>.Refused(new Refusal(RefusalCodes.RecordImportPlanRefused, FailureReason.Refused,
                        exception.Message, new Dictionary<string, string> { ["refusalKind"] = "scratch-failed" }));
                }
                catch (RecordImportBatchTooLargeException exception)
                {
                    return CommandOutcome<BatchPlan>.Refused(TooLarge(exception.Files, exception.Operations));
                }
                catch (RecordImportCascadeException exception)
                {
                    cascade = exception;
                    return CommandOutcome<BatchPlan>.Refused(new Refusal(RefusalCodes.RecordImportPlanRefused, FailureReason.Refused,
                        "The folder needs another pass."));
                }
            }));
            if (cascade is not null)
            {
                foreach (var (path, why) in cascade.Refused) excluded.TryAdd(path, why);
                continue;
            }
            if (!read.Succeeded && read.Refusal!.Facts.TryGetValue("file", out var culprit) &&
                excluded.TryAdd(culprit, new Refusal(RefusalCodes.RecordImportPlanRefused, FailureReason.Refused,
                    "The operations of this file failed unexpectedly on a scratch copy, so it was left out and the rest of the folder went on.")))
                continue;
            break;
        }
        if (!read.Succeeded) return CommandOutcome<RecordImportResponse>.Refused(read.Refusal!);
        var found = read.Value!;
        MarkAlreadyApplied(request.ProjectPath, found);
        var ignored = listed.Value.Ignored;

        CommandOutcome<RecordImportResponse> outcome;
        if (request.DraftName is null)
            outcome = CommandOutcome<RecordImportResponse>.Success(Summarize(request, found, ignored, DryRun, null, null));
        else
        {
            var staged = StageDir(request, found, inputs, ignored, actor);
            if (staged.Succeeded && request.ReportPath is not null) return Reported(found, staged);
            return staged;
        }
        return request.ReportPath is not null ? Reported(found, outcome) : outcome;
    }

    private static CommandOutcome<RecordImportResponse> StageDir(RecordImportRequest request, BatchPlan found,
        IReadOnlyList<DirInput> inputs, int ignored, Actor actor)
    {
        var draftName = request.DraftName!;
        var creates = found.Files.Where(file => file.Status == CreatedStatus && file.Record is not null).ToList();
        var pendingRefused = 0;
        string? firstPendingCode = null;
        if (creates.Count > 0)
        {
            var scan = ScanPendingMany(request.ProjectPath, creates.Select(file => file.Record!.Value).ToList());
            if (!scan.Succeeded)
                return Refused(RefusalCodes.RecordImportGuidPendingUnchecked, FailureReason.Refused,
                    "Other Drafts and Proposals could not be read to see whether one already creates a record of this folder, so nothing was staged. Try again.",
                    ("storeRefusal", scan.Refusal!.Code));
            if (scan.Value!.Unreadable is { } unreadable)
                return Refused(RefusalCodes.RecordImportGuidPendingUnchecked, FailureReason.Refused,
                    UncheckedDraftMessage(unreadable), ("draftProposal", unreadable));
            foreach (var file in creates)
            {
                if (!scan.Value!.Found.TryGetValue(file.Record!.Value, out var pending)) continue;
                file.Refuse(RefusalCodes.RecordImportGuidPending,
                    "Proposal " + pending + " already creates " + file.Record.Value.ToString("D") + ". Apply or discard it first, or use another GUID.");
                pendingRefused++;
                firstPendingCode ??= RefusalCodes.RecordImportGuidPending;
            }
        }
        var refusedFiles = found.Count(RefusedStatus);
        if (request.Strict && (refusedFiles > 0 || found.RefusedChanges > 0))
            return Refused(RefusalCodes.RecordImportStrictRefused, FailureReason.Refused,
                "Strict mode: the folder has files or changes that were refused, so no Draft was made. Run it without a Draft name to list them.",
                ("refusedFiles", refusedFiles.ToString()), ("refusedChanges", found.RefusedChanges.ToString()));
        var lowering = found.Lowering;
        if (lowering.Operations.Count == 0)
        {
            if (firstPendingCode is not null && pendingRefused == found.Files.Count(file => file.Status == RefusedStatus && file.Code == firstPendingCode))
                return Refused(RefusalCodes.RecordImportGuidPending, FailureReason.Refused,
                    pendingRefused + " new record(s) of the folder are already created by an open Draft or Proposal. Apply or discard it first, or use other GUIDs.",
                    ("refusedFiles", refusedFiles.ToString()), ("pendingFiles", pendingRefused.ToString()));
            return Refused(RefusalCodes.RecordImportNothingToStage, FailureReason.Refused,
                "The folder lowers to no operation, so no Draft was made.",
                ("files", found.Files.Count.ToString()), ("refusedFiles", refusedFiles.ToString()),
                ("unchanged", found.Count(UnchangedStatus).ToString()));
        }

        string? proposalId = null;
        if (!request.Append)
        {
            var created = ProposalCommands.New(new(request.ProjectPath, MotifProductVersion.CurrentText, draftName, "Record import"), actor);
            if (!created.Succeeded) return CommandOutcome<RecordImportResponse>.Refused(created.Refusal!);
            proposalId = created.Value!.ProposalId;
        }
        BeforeStage.Value?.Invoke();
        var written = found.Files.Where(file => file.Status is CreatedStatus or UpdatedStatus).ToList();
        var lexicon = written.Count > 0 && written.All(file => file.Kind == RecordImportProvenance.LexiconKind);
        var summary = ManifestJson(request, found);
        var authored = JsonSerializer.SerializeToElement(new JsonObject { ["recordImport"] = JsonNode.Parse(summary.GetRawText()) });
        var outcome = ProposalCommands.StageRecordImport(request.ProjectPath, draftName, authored, (cache, untouched) =>
        {
            // Same inputs on the same saved files plan to the same digest, so plan again only when they differ.
            var same = untouched && found.ProjectFingerprint is { } preview && FingerprintOf(cache) == preview;
            if (!same)
            {
                if (DigestReplans.Value is { } replans) Interlocked.Increment(ref replans[0]);
                if (PlanBatch(cache, inputs, validate: false).Digest != found.Digest)
                    throw new RecordImportChangedException();
            }
            return lowering;
        }, _ => JsonSerializer.SerializeToElement(new JsonObject
        {
            ["recordImport"] = JsonNode.Parse(summary.GetRawText()),
            ["refusedChanges"] = found.RefusedChanges + found.Count(RefusedStatus),
            ["lexicon"] = lexicon,
        }), actor, request.Autonomous);
        if (!outcome.Succeeded)
        {
            if (request.Append) return CommandOutcome<RecordImportResponse>.Refused(outcome.Refusal!);
            var discarded = ProposalCommands.DiscardNamedDraft(
                new(request.ProjectPath, MotifProductVersion.CurrentText, draftName, null), actor);
            if (discarded.Succeeded) return CommandOutcome<RecordImportResponse>.Refused(outcome.Refusal!);
            var facts = new Dictionary<string, string>(outcome.Refusal!.Facts)
            {
                ["draftNotDiscarded"] = draftName,
                ["discardRefusal"] = discarded.Refusal!.Code,
            };
            return CommandOutcome<RecordImportResponse>.Refused(new Refusal(outcome.Refusal.Code, outcome.Refusal.Reason,
                outcome.Refusal.Message + " The empty Draft '" + draftName + "' could not be discarded; discard it with discard-draft.",
                facts));
        }
        return CommandOutcome<RecordImportResponse>.Success(Summarize(request, found, ignored, DraftMode,
            outcome.Value!.Composed.DraftName, proposalId ?? outcome.Value.ProposalId));
    }

    /// <summary>What a Proposal keeps of the folder: counts, manifest digest and staged file texts.</summary>
    private static JsonElement ManifestJson(RecordImportRequest request, BatchPlan plan)
    {
        var entries = new JsonArray();
        foreach (var file in plan.Files)
        {
            var entry = new JsonObject
            {
                ["path"] = file.Input.Path, ["sha256"] = file.Input.Sha, ["status"] = file.Status,
            };
            if (file.Kind is not null) entry["kind"] = file.Kind;
            if (file.Record is { } record) entry["record"] = CanonicalId.FromGuid(record).Value;
            if (file.Base is not null) entry["base"] = file.Base;
            if (file.Code is not null) entry["code"] = file.Code;
            if (file.RefusedChanges > 0 && file.Status is CreatedStatus or UpdatedStatus) entry["refusedChanges"] = file.RefusedChanges;
            if (file.DependsOn.Count > 0) entry["dependsOn"] = new JsonArray(file.DependsOn.Select(path => (JsonNode?)JsonValue.Create(path)).ToArray());
            if (file.Status is CreatedStatus or UpdatedStatus)
            {
                entry["text"] = file.Input.Text;
                entry["operations"] = file.Operations;
            }
            entries.Add(entry);
        }
        var node = new JsonObject
        {
            ["files"] = plan.Files.Count, ["created"] = plan.Count(CreatedStatus), ["updated"] = plan.Count(UpdatedStatus),
            ["unchanged"] = plan.Count(UnchangedStatus), ["refused"] = plan.Count(RefusedStatus),
            ["manifest"] = Manifest(plan), ["entries"] = entries,
        };
        if (request.Source is not null) node["source"] = request.Source;
        if (request.Revision is not null) node["revision"] = request.Revision;
        if (request.Licence is not null) node["licence"] = request.Licence;
        return JsonSerializer.SerializeToElement(node);
    }

    /// <summary>A test sets a one-element array here to count the stages of its own call that planned the folder again to compare its digest; an unchanged project does not. Per call, so parallel collections do not mix counts.</summary>
    internal static readonly TestHook<int[]> DigestReplans = new();

    /// <summary>A hash of the saved project files a plan reads: data, writing systems, shared settings.</summary>
    private static string FingerprintOf(LcmCache cache)
    {
        var data = cache.ProjectId.Path;
        var root = Path.GetDirectoryName(data)!;
        var files = new List<string> { data };
        foreach (var folder in new[] { "WritingSystemStore", "SharedSettings" })
            if (Directory.Exists(Path.Combine(root, folder)))
                files.AddRange(Directory.EnumerateFiles(Path.Combine(root, folder), "*", SearchOption.AllDirectories));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in files.OrderBy(item => Path.GetRelativePath(root, item), StringComparer.Ordinal))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(root, file) + "\n"));
            using var stream = LinkedFiles.OpenRead(file, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            var buffer = new byte[1 << 16];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) hash.AppendData(buffer, 0, read);
            hash.AppendData([0]);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static string Manifest(BatchPlan plan)
    {
        var text = new StringBuilder();
        foreach (var file in plan.Files)
            text.Append(file.Input.Path).Append('\t').Append(file.Input.Sha).Append('\t').Append(file.Base).Append('\t')
                .Append(file.Record?.ToString("D")).Append('\t').Append(file.Status).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant();
    }

    // ------------------------------------------------------------------ planning

    private static BatchPlan PlanBatch(LcmCache cache, IReadOnlyList<DirInput> inputs, bool validate,
        IReadOnlyDictionary<string, Refusal>? excluded = null)
    {
        var schemas = new SchemaSet(cache);
        var files = new List<DirFile>(inputs.Count);
        var digest = new StringBuilder();
        var operations = 0;

        // Each file is read once, in order; what it creates is known to every file read after it.
        var classes = new Dictionary<Guid, string>();
        var creators = new Dictionary<Guid, string>();
        var owned = new Dictionary<string, IReadOnlyDictionary<Guid, string>>(StringComparer.Ordinal);
        var parsed = new Parsed?[inputs.Count];
        var growing = new RecordBatch(classes, new Dictionary<Guid, string>());
        for (var index = 0; index < inputs.Count; index++)
        {
            var input = inputs[index];
            if (input.Text is null || KindName(input.Text) is not { } kind || schemas.For(kind) is not { } tools) continue;
            tools.Importer.Batch = growing;
            var read = ReadFile(tools.Importer, input.Text, guessOwn: true);
            var made = tools.Importer.NewObjects(read);
            parsed[index] = new Parsed(read, !read.MissedBatch && read.Holds(made));
            owned[input.Path] = made;
            foreach (var (guid, cls) in made)
                if (classes.TryAdd(guid, cls)) creators[guid] = input.Path;
        }

        var batch = new RecordBatch(classes, new Dictionary<Guid, string>());
        var planned = PlanFiles(cache, inputs, schemas, batch, classes, parsed);
        var removed = planned.SelectMany((item, index) => (item?.Plan.Removed ?? []).Select(guid => (guid, inputs[index].Path)))
            .GroupBy(item => item.guid).ToDictionary(group => group.Key, group => group.First().Path);
        if (removed.Count > 0)
        {
            batch = new RecordBatch(classes, removed);
            planned = PlanFiles(cache, inputs, schemas, batch, classes, parsed);
        }

        for (var index = 0; index < inputs.Count; index++)
        {
            var input = inputs[index];
            var file = new DirFile(input) { Owns = owned.TryGetValue(input.Path, out var mine) ? mine.Keys.ToList() : [] };
            files.Add(file);
            digest.Append(input.Path).Append('|').Append(input.Sha).Append('|');
            if (input.Text is null)
            {
                file.Refuse(RefusalCodes.RecordImportFileUnreadable, "The record file could not be read: " + input.ReadError + ".");
                digest.Append("unreadable\n");
                continue;
            }
            file.Planned = planned[index];
            file.Lowering = file.Planned?.Lowering;
            digest.Append(file.Planned?.Digest).Append('\n');
            operations += file.Planned?.Lowering.Operations.Count ?? 0;
            if (operations > MaxOperations)
                throw new RecordImportBatchTooLargeException(inputs.Count, operations);
        }
        var result = new BatchPlan(files, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(digest.ToString()))));
        if (!validate) return result;

        foreach (var file in files.Where(file => file.Input.Text is not null))
        {
            if (excluded is not null && excluded.TryGetValue(file.Input.Path, out var why)) file.Refuse(why);
            else Classify(file);
        }
        RefuseRecordTwice(files);
        RefuseDuplicateGuids(files);
        RefuseBatchCycles(files, creators);
        RefuseReferencesToRefused(files, creators);
        var units = result.Staged.Where(file => file.Lowering!.Operations.Count > 0).ToList();
        DependAcrossFiles(units);
        var review = new ReviewProbe(units.Where(file => file.Status == CreatedStatus && file.Record is not null)
            .Select(file => file.Record!.Value).ToList());
        RecordLowering[] validated;
        try { validated = ValidateOnScratch(cache, units.Select(file => (file.Planned!.Plan, file.Lowering!)).ToList(), review); }
        catch (RecordImportScratchException exception) when (exception.Unit >= 0)
        {
            throw new RecordImportScratchFileException(units[exception.Unit].Input.Path, exception);
        }
        for (var index = 0; index < units.Count; index++)
        {
            var file = units[index];
            file.Lowering = validated[index];
            if (validated[index].WholeFile is { } shape)
            {
                file.Refuse(shape.Code, shape.Reason);
                continue;
            }
            file.RefusedChanges = Refusals(file.Planned!, file.Lowering).Count;
            if (file.Lowering.Operations.Count == 0 && file.RefusedChanges > 0) RefuseWithFirst(file);
        }
        var more = new Dictionary<string, Refusal>(StringComparer.Ordinal);
        foreach (var file in files.Where(item => item.Status == RefusedStatus && item.Owns.Count > 0))
            foreach (var other in DependentsOf(file, files, creators).Where(item => item.Status is CreatedStatus or UpdatedStatus))
                more.TryAdd(other.Input.Path, RefusedBecause(file, other));
        if (more.Count > 0) throw new RecordImportCascadeException(more);
        RecordOperationEdges(files);
        var edges = result.Staged.Sum(file => NamedByFile(file, creators).Distinct().Count());
        return result with { Review = review.Summary(edges) };
    }

    private static Planned?[] PlanFiles(LcmCache cache, IReadOnlyList<DirInput> inputs, SchemaSet schemas, RecordBatch batch,
        IReadOnlyDictionary<Guid, string> classes, Parsed?[] parsed) =>
        inputs.Select((input, index) =>
        {
            if (input.Text is null) return null;
            var forFile = batch.For(input.Path);
            if (parsed[index] is { Complete: false } stale && KindName(input.Text) is { } kind && schemas.For(kind) is { } tools)
            {
                tools.Importer.Batch = forFile;
                parsed[index] = new Parsed(ReadFile(tools.Importer, input.Text), true);
            }
            return Plan(cache, input.Text, validate: false, schemas, forFile, classes, parsed[index]);
        }).ToArray();

    /// <summary>Each other file that names an object this file creates.</summary>
    private static IEnumerable<DirFile> DependentsOf(DirFile creator, IReadOnlyList<DirFile> files, IReadOnlyDictionary<Guid, string> creators) =>
        files.Where(file => file != creator && NamedByFile(file, creators).Any(target => creator.Owns.Contains(target)));

    /// <summary>The new objects of other files that a file's plan refers to.</summary>
    private static IEnumerable<Guid> NamedByFile(DirFile file, IReadOnlyDictionary<Guid, string> creators) =>
        (file.Planned?.Plan.BatchTargets ?? []).Where(guid => creators.TryGetValue(guid, out var by) && by != file.Input.Path);

    private static Refusal RefusedBecause(DirFile cause, DirFile file) => new(RefusalCodes.RecordImportReferenceToRefused, FailureReason.Refused,
        "This file refers to a new record of " + cause.Input.Path + ", which was refused (" + (cause.Code ?? "refused") +
        "), so a link to it would dangle. Fix " + cause.Input.Path + " and import again.");

    private static void RefuseReferencesToRefused(IReadOnlyList<DirFile> files, IReadOnlyDictionary<Guid, string> creators)
    {
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var cause in files.Where(file => file.Status == RefusedStatus && file.Owns.Count > 0).ToList())
                foreach (var file in DependentsOf(cause, files, creators).Where(item => item.Status is CreatedStatus or UpdatedStatus))
                {
                    file.Refuse(RefusedBecause(cause, file));
                    changed = true;
                }
        }
    }

    // One graph over both component kinds, as liblcm walks them (LexEntry.AllComponents).
    private static void RefuseBatchCycles(IReadOnlyList<DirFile> files, IReadOnlyDictionary<Guid, string> creators)
    {
        var byPath = files.Where(file => file.Status is CreatedStatus or UpdatedStatus).ToDictionary(file => file.Input.Path, StringComparer.Ordinal);
        var edges = byPath.ToDictionary(pair => pair.Key,
            pair => ComponentTargets(pair.Value, creators, VariantRefCreateOperationKinds.Create)
                .Concat(ComponentTargets(pair.Value, creators, ComplexFormRefCreateOperationKinds.Create)).Where(byPath.ContainsKey).Distinct().ToList(),
            StringComparer.Ordinal);
        foreach (var group in StronglyConnected(edges).Where(group => group.Count > 1 || edges[group[0]].Contains(group[0])))
            foreach (var path in group)
                byPath[path].Refuse(new Refusal(RefusalCodes.RecordImportBatchCycle, FailureReason.Refused,
                    "These files are variants or complex forms of each other in a loop (" + ListOf(group.Order(StringComparer.Ordinal)) +
                    "), which FieldWorks does not allow. Break the loop in one of them."));
    }

    /// <summary>The files whose new records a file's variant or complex-form links name as components.</summary>
    private static IEnumerable<string> ComponentTargets(DirFile file, IReadOnlyDictionary<Guid, string> creators, string kind)
    {
        foreach (var operation in file.Lowering!.Operations.Where(item => item.Kind == kind))
        {
            if (operation.After is not { ValueKind: JsonValueKind.Object } after) continue;
            var named = new List<string?>();
            if (after.TryGetProperty("component", out var one) && one.ValueKind == JsonValueKind.String) named.Add(one.GetString());
            if (after.TryGetProperty("components", out var many) && many.ValueKind == JsonValueKind.Array)
                named.AddRange(many.EnumerateArray().Select(item => item.GetString()));
            foreach (var text in named)
                if (CanonicalId.TryParse(text, out var id) && creators.TryGetValue(id.ToGuid(), out var path) && path != file.Input.Path)
                    yield return path;
        }
    }

    private static List<List<string>> StronglyConnected(IReadOnlyDictionary<string, List<string>> edges)
    {
        var index = 0;
        var numbers = new Dictionary<string, int>(StringComparer.Ordinal);
        var low = new Dictionary<string, int>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<List<string>>();
        void Visit(string node)
        {
            numbers[node] = low[node] = index++;
            stack.Push(node);
            onStack.Add(node);
            foreach (var next in edges[node])
            {
                if (!numbers.ContainsKey(next)) { Visit(next); low[node] = Math.Min(low[node], low[next]); }
                else if (onStack.Contains(next)) low[node] = Math.Min(low[node], numbers[next]);
            }
            if (low[node] != numbers[node]) return;
            var group = new List<string>();
            string top;
            do { top = stack.Pop(); onStack.Remove(top); group.Add(top); } while (top != node);
            result.Add(group);
        }
        foreach (var node in edges.Keys.Order(StringComparer.Ordinal))
            if (!numbers.ContainsKey(node)) Visit(node);
        return result;
    }

    /// <summary>Makes each operation wait for the create of an object another file of the folder makes.</summary>
    private static void DependAcrossFiles(IReadOnlyList<DirFile> units)
    {
        var creators = RecordChangeSetLowerer.Creators(units.SelectMany(file => file.Lowering!.Operations));
        foreach (var file in units)
            file.Lowering = file.Lowering! with { Operations = RecordChangeSetLowerer.AddDependencies(file.Lowering.Operations, creators) };
    }

    /// <summary>Notes each file whose operations wait on another file's operations.</summary>
    private static void RecordOperationEdges(IReadOnlyList<DirFile> files)
    {
        var owner = new Dictionary<CanonicalId, DirFile>();
        foreach (var file in files.Where(file => file.Status is CreatedStatus or UpdatedStatus && file.Lowering is not null))
            foreach (var operation in file.Lowering!.Operations) owner[operation.OperationId] = file;
        foreach (var file in files.Where(file => file.Status is CreatedStatus or UpdatedStatus && file.Lowering is not null))
            foreach (var dependency in file.Lowering!.Operations.SelectMany(operation => operation.DependsOn))
                if (owner.TryGetValue(dependency.OperationId, out var other) && other != file) file.DependsOn.Add(other.Input.Path);
    }

    private static void Classify(DirFile file)
    {
        var planned = file.Planned;
        if (planned is null)
        {
            file.Refuse(RefusalCodes.RecordImportPlanRefused, "The file names no known record kind in its record: line, so it was not planned.");
            return;
        }
        var plan = planned.Plan;
        file.Kind = plan.Kind;
        file.Record = plan.RecordGuid;
        file.Base = plan.Export?.Base;
        file.Verdict = plan.BaseVerdict == ProjectRecordBaseVerdict.NotChecked ? "not-checked" : plan.BaseVerdict.ToString().ToLowerInvariant();
        file.Changes = plan.ChangeSet.Changes.Count;
        if (plan.ChangeSet.IsRefusedWhole)
        {
            var refusal = WholeFileRefusal(planned);
            file.Refuse(refusal.Code, refusal.Message);
            return;
        }
        if (planned.Lowering.WholeFile is { } shape)
        {
            var refusal = WholeCreateRefusal(planned, shape);
            file.Refuse(refusal.Code, refusal.Message);
            return;
        }
        var operations = planned.Lowering.Operations.Count;
        var refused = Refusals(planned, planned.Lowering);
        file.RefusedChanges = refused.Count;
        if (plan.BaseVerdict == ProjectRecordBaseVerdict.Unchanged || operations == 0 && refused.Count == 0 &&
            plan.BaseVerdict != ProjectRecordBaseVerdict.New)
        {
            file.Status = UnchangedStatus;
            return;
        }
        if (operations == 0 && plan.BaseVerdict == ProjectRecordBaseVerdict.New)
        {
            file.Refuse(RefusalCodes.RecordImportCreateKindNotCreatable, CreateNotLowered);
            return;
        }
        file.Status = plan.BaseVerdict == ProjectRecordBaseVerdict.New ? CreatedStatus : UpdatedStatus;
        if (operations == 0) RefuseWithFirst(file);
        else if (refused.Count > 0)
        {
            file.Code = refused[0].Code;
            file.Reason = Clip(refused[0].Reason, 300);
        }
    }

    private static void RefuseWithFirst(DirFile file)
    {
        var first = Refusals(file.Planned!, file.Lowering ?? file.Planned!.Lowering)[0];
        file.Refuse(first.Code, first.Reason);
    }

    private static string ListOf(IEnumerable<string> paths)
    {
        var list = paths.Take(4).ToList();
        return string.Join(", ", list.Take(3)) + (list.Count > 3 ? ", ..." : "");
    }

    private static void RefuseRecordTwice(IReadOnlyList<DirFile> files)
    {
        var groups = files.Where(file => file.Status is CreatedStatus or UpdatedStatus && file.Record is not null)
            .GroupBy(file => file.Record!.Value).Where(group => group.Count() > 1).ToList();
        foreach (var group in groups)
            foreach (var file in group)
                file.Refuse(new Refusal(RefusalCodes.RecordImportRecordTwice, FailureReason.Refused,
                    ListOf(group.Select(item => item.Input.Path)) + " all edit record " + group.Key.ToString("D") +
                    ". Put the edits in one file."));
    }

    private static void RefuseDuplicateGuids(IReadOnlyList<DirFile> files)
    {
        var owners = new Dictionary<Guid, List<DirFile>>();
        foreach (var file in files.Where(file => file.Status is CreatedStatus or UpdatedStatus))
            foreach (var guid in file.Lowering!.Operations.Where(operation => operation.EntityId is not null)
                .Select(operation => operation.EntityId!.Value.ToGuid()).Distinct())
            {
                if (!owners.TryGetValue(guid, out var list)) owners[guid] = list = [];
                list.Add(file);
            }
        foreach (var (guid, list) in owners.Where(pair => pair.Value.Count > 1).OrderBy(pair => pair.Key))
            foreach (var file in list.Where(file => file.Status is CreatedStatus or UpdatedStatus))
                file.Refuse(new Refusal(RefusalCodes.RecordImportGuidDuplicateInBatch, FailureReason.Refused,
                    "GUID " + guid.ToString("D") + " is used by more than one new object (" + ListOf(list.Select(item => item.Input.Path)) +
                    "). Every new object needs its own GUID."));
    }

    // ------------------------------------------------------------------ the folder

    private static CommandOutcome<DirListing> ListDir(string dir)
    {
        var files = new List<(string Relative, string Full)>();
        var ignored = 0;
        var total = 0;
        try
        {
            if (!Directory.Exists(dir)) return DirUnreadable("The folder does not exist.");
            var pending = new Stack<(string Full, string Relative)>();
            pending.Push((MachineScope.FullPath(dir), ""));
            while (pending.Count > 0)
            {
                var (full, relative) = pending.Pop();
                foreach (var entry in new DirectoryInfo(full).EnumerateFileSystemInfos())
                {
                    if (entry.Name.StartsWith('.')) continue;
                    var isLink = entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0;
                    var name = relative.Length == 0 ? entry.Name : relative + "/" + entry.Name;
                    if ((entry.Attributes & FileAttributes.Directory) != 0)
                    {
                        if (!isLink) pending.Push((entry.FullName, name));
                        continue;
                    }
                    if (isLink || !entry.Name.EndsWith(".fw.md", StringComparison.OrdinalIgnoreCase)) { ignored++; continue; }
                    if (++total <= MaxFiles) files.Add((name, entry.FullName));
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return DirUnreadable(exception.GetType().Name);
        }
        if (total > MaxFiles) return CommandOutcome<DirListing>.Refused(TooLarge(total, 0));
        if (files.Count == 0)
            return CommandOutcome<DirListing>.Refused(new Refusal(RefusalCodes.RecordImportDirEmpty, FailureReason.InvalidArgument,
                "The folder has no *.fw.md file.", new Dictionary<string, string> { ["ignored"] = ignored.ToString() }));
        files.Sort((left, right) => string.CompareOrdinal(left.Relative, right.Relative));
        return CommandOutcome<DirListing>.Success(new(files, ignored));
    }

    private static CommandOutcome<DirListing> DirUnreadable(string error) =>
        CommandOutcome<DirListing>.Refused(new Refusal(RefusalCodes.RecordImportDirUnreadable, FailureReason.InvalidArgument,
            "The folder could not be read: " + error + ".", new Dictionary<string, string>()));

    private static Refusal TooLarge(int files, int operations) => new(RefusalCodes.RecordImportBatchTooLarge, FailureReason.Refused,
        $"The folder has {files} files and {(operations > 0 ? operations.ToString() : "an unchecked number of")} operations. One Proposal takes at most " +
        $"{MaxFiles} files and {MaxOperations} operations; split the folder.",
        new Dictionary<string, string>
        {
            ["files"] = files.ToString(), ["operations"] = operations.ToString(),
            ["maxFiles"] = MaxFiles.ToString(), ["maxOperations"] = MaxOperations.ToString(),
            ["cap"] = operations > 0 ? "operations" : "files",
        });

    private static DirInput ReadInput(string relative, string full)
    {
        try
        {
            var text = File.ReadAllText(full);
            return new(relative, full, text, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant(), null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return new(relative, full, null, "", exception.GetType().Name);
        }
    }

    // ------------------------------------------------------------------ pending drafts and proposals

    private static readonly Regex IdToken = new("(?<![A-Za-z0-9_-])[A-Za-z0-9_-]{22}(?![A-Za-z0-9_-])", RegexOptions.CultureInvariant);

    /// <summary>For each record, the first open Draft or Proposal naming it, in one store pass.</summary>
    private static CommandOutcome<PendingScanMany> ScanPendingMany(string projectPath, IReadOnlyList<Guid> guids)
    {
        var found = new Dictionary<Guid, string>();
        string? unreadable = null;
        var wanted = guids.ToDictionary(guid => CanonicalId.FromGuid(guid).Value, guid => guid, StringComparer.Ordinal);
        return ProjectStoreCommand.ReadExisting(projectPath, CommandOutcome<PendingScanMany>.Success(new(found, unreadable)), (database, _) =>
        {
            var repository = new SIL.Motif.Worker.Store.ProposalRepository(database);
            void Look(string? json, string name)
            {
                if (json is null) return;
                foreach (Match match in IdToken.Matches(json))
                    if (wanted.TryGetValue(match.Value, out var guid)) found.TryAdd(guid, name);
            }
            foreach (var record in repository.ListDrafts())
            {
                if (!ParsesAsJson(record.ProposalJson)) unreadable ??= record.ProposalId.Value;
                else Look(record.ProposalJson, record.DraftName ?? record.ProposalId.Value);
            }
            foreach (var record in repository.List(new(null, false)).Where(record => record.DraftName is null))
                Look(record.ProposalJson, record.ProposalId.Value);
            return CommandOutcome<PendingScanMany>.Success(new(found, unreadable));
        });
    }

    private sealed record PendingScanMany(Dictionary<Guid, string> Found, string? Unreadable);

    // ------------------------------------------------------------------ the response

    private static RecordImportFileRow Row(DirFile file, int length) => new(Clip(file.Input.Path, Math.Max(length, 40))!, file.Kind,
        file.Record is { } record ? CanonicalId.FromGuid(record).Value : null, file.Status, file.Verdict,
        file.Changes, file.Operations, file.RefusedChanges, file.Code, Clip(file.Reason, length));

    private static RecordImportResponse Summarize(RecordImportRequest request, BatchPlan plan, int ignored, string mode,
        string? draftName, string? proposalId)
    {
        var refusedOnly = request.RefusedOnly == true;
        var listRows = request.Rows == true || request.Cursor is not null;
        var start = request.CursorOffset();
        var size = request.Limit ?? RecordImportPaging.PageSize;
        var rowCount = refusedOnly ? plan.Count(RefusedStatus) : plan.Files.Count;
        var nextCursor = listRows ? ResultPaging.NextCursor(start, Math.Min(size, Math.Max(0, rowCount - start)), rowCount) : null;
        var counted = plan.Staged.Sum(file => file.Operations);
        var refusals = plan.Count(RefusedStatus) + plan.RefusedChanges;
        var manifest = Manifest(plan);
        var partial = plan.Files.Where(file => file.Status == CreatedStatus && file.RefusedChanges > 0).ToList();
        var incomplete = partial.Count == 0 ? null : Clipped(new RecordImportIncomplete(partial.Count,
            partial.Take(RecordImportPaging.SummaryIncompleteRows).Select(file => IncompleteRecord(file.Input.Path,
                file.Record is { } record ? CanonicalId.FromGuid(record).Value : null, Refusals(file.Planned!, file.Lowering!))).ToList()),
            RecordImportPaging.TextLength);
        RecordImportResponse Build(IReadOnlyList<RecordImportFileRow>? rows, RecordImportReview? review, RecordImportIncomplete? named) =>
            new(mode, null, null, "not-checked", plan.Staged.Sum(file => file.Changes), counted, refusals, [], [],
                Clip(draftName, RecordImportPaging.TextLength), proposalId, null,
                new RecordImportDirSummary(plan.Files.Count, plan.Count(CreatedStatus), plan.Count(UpdatedStatus),
                    plan.Count(UnchangedStatus), plan.Count(RefusedStatus), ignored, manifest, request.Source, request.Revision,
                    request.Licence, review), rows, null, nextCursor, Incomplete: named);
        if (listRows)
        {
            var source = refusedOnly ? plan.Files.Where(file => file.Status == RefusedStatus) : plan.Files;
            var rows = source.Skip(start).Take(size)
                .Select(file => Row(file, int.MaxValue)).ToList();
            return Build(rows, plan.Review, incomplete);
        }
        // The review rows, then what is missing, then the incomplete paths are cut until the summary fits.
        var counts = plan.Review is { } full ? full with { FirstHomographs = [], FirstBackReferences = [] } : null;
        var bare = incomplete is null ? null : incomplete with { First = incomplete.First.Select(item => item with { Missing = null }).ToList() };
        foreach (var (review, named) in new[] { (plan.Review, incomplete), (counts, incomplete), (counts, bare), (null, bare) })
        {
            var response = Build(null, review, named);
            if (ProjectionJson.ToUtf8Bytes(response).Length <= RecordImportPaging.SummaryBytes) return response;
        }
        return Build(null, null, incomplete is null ? null : incomplete with { First = [] });
    }

    private static CommandOutcome<RecordImportResponse> Reported(BatchPlan plan, CommandOutcome<RecordImportResponse> outcome) =>
        CommandOutcome<RecordImportResponse>.Success(outcome.Value! with
        {
            ReportRows = plan.Files.Select(file => Row(file, 300)).ToList(),
        });
}
