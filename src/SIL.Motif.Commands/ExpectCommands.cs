using System.Globalization;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands;

/// <summary>
/// Expected-ambiguity evidence (#1274): which words a Guide section says legitimately have more than one Reading. The rows
/// live in FieldWorks as evidence sub-items of the Guide section (<see cref="GuideEvidenceBlock"/>); staging writes them as
/// Proposal operations, so a person applies them like any other change. This is evidence, not approval: it records what a
/// section says, and approves nothing.
/// </summary>
public static class ExpectCommands
{
    /// <summary>The longest form, in characters.</summary>
    public const int MaxFormLength = 256;

    /// <summary>The page size when none is given.</summary>
    public const int DefaultLimit = 25;

    /// <summary>The most rows on a page.</summary>
    public const int MaxLimit = 100;

    private const long MaxFileBytes = 8 * 1024 * 1024;

    private sealed record Entry(int Row, string Form, IReadOnlyList<string> Guides, string? Note);

    /// <summary>Stages evidence for the forms: every form or none, and a refusal names the first problem.</summary>
    public static CommandOutcome<ExpectResponse> Stage(ExpectStageRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Forms is not { Count: > 0 })
            return Refuse<ExpectResponse>(RefusalCodes.EvidenceFormInvalid, FailureReason.InvalidArgument, "Name at least one word form.");
        var entries = request.Forms.Select((form, index) => new Entry(index + 1, form ?? "", request.Guides ?? [], request.Note)).ToList();
        return Execute(request.ProjectPath, entries, request.DryRun, request.Draft, strict: true, request.FromTrial, request.Out, request.Force);
    }

    /// <summary>Stages evidence for the rows of a file. A row that cannot be staged is reported and the others are staged.</summary>
    public static CommandOutcome<ExpectResponse> StageFromFile(ExpectFromFileRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.FilePath) || !File.Exists(request.FilePath))
            return Refuse<ExpectResponse>(RefusalCodes.EvidenceFileInvalid, FailureReason.InvalidArgument, "Name an existing file with --from-file <path>.");
        if (new FileInfo(request.FilePath).Length > MaxFileBytes)
            return Refuse<ExpectResponse>(RefusalCodes.EvidenceFileInvalid, FailureReason.InvalidArgument, "The file is larger than 8 MB; split it.");
        var entries = new List<Entry>();
        var row = 0;
        foreach (var raw in File.ReadLines(request.FilePath, Encoding.UTF8))
        {
            row++;
            var line = raw.TrimEnd('\r');
            if (line.Trim().Length == 0 || line.StartsWith('#')) continue;
            try
            {
                if (line.TrimStart().StartsWith('{'))
                {
                    using var document = JsonDocument.Parse(line);
                    var root = document.RootElement;
                    var guides = root.TryGetProperty("guides", out var g) && g.ValueKind == JsonValueKind.Array
                        ? g.EnumerateArray().Select(item => item.GetString() ?? "").ToList() : [];
                    entries.Add(new Entry(row, root.TryGetProperty("form", out var f) ? f.GetString() ?? "" : "", guides,
                        root.TryGetProperty("note", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null));
                }
                else
                {
                    var cells = line.Split('\t');
                    if (row == 1 && cells[0].Trim() == "form") continue;
                    entries.Add(new Entry(row, cells[0].Trim(), cells.Length > 1
                        ? cells[1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [],
                        cells.Length > 2 && cells[2].Trim().Length > 0 ? cells[2].Trim() : null));
                }
            }
            catch (JsonException)
            {
                return Refuse<ExpectResponse>(RefusalCodes.EvidenceFileInvalid, FailureReason.InvalidArgument, $"Line {row} is not valid JSON.");
            }
        }
        if (entries.Count == 0)
            return Refuse<ExpectResponse>(RefusalCodes.EvidenceFileInvalid, FailureReason.InvalidArgument, "The file holds no rows.");
        return Execute(request.ProjectPath, entries, request.DryRun, request.Draft, strict: false, request.FromTrial, request.Out, request.Force);
    }

    private sealed record Plan(IReadOnlyList<ExpectRowResult> Results, IReadOnlyList<EvidenceBatchToCreate> Batches);

    private static CommandOutcome<ExpectResponse> Execute(string projectPath, List<Entry> entries, bool dryRun, string? draft, bool strict, string? fromTrial,
        string? outPath = null, bool force = false)
    {
        if (outPath is { Length: 0 } or "true")
            return Refuse<ExpectResponse>(RefusalCodes.EvidenceOutUnwritable, FailureReason.InvalidArgument, "--out needs a file path.");
        if (outPath is not null && File.Exists(outPath) && !force)
            return Refuse<ExpectResponse>(RefusalCodes.EvidenceOutUnwritable, FailureReason.InvalidArgument, $"{outPath} exists; add --force to replace it.");
        if (outPath is not null && OutFileGuard.Check(outPath, force, projectPath) is { } confined) return CommandOutcome<ExpectResponse>.Refused(confined);
        var guard = Guard<ExpectResponse>(projectPath, "stage evidence");
        if (guard is not null) return guard;
        IReadOnlyDictionary<string, IReadOnlyList<ReadingSignature>>? trial = null;
        if (!string.IsNullOrWhiteSpace(fromTrial))
        {
            var read = TrialReadings(projectPath, fromTrial.Trim());
            if (!read.Succeeded) return CommandOutcome<ExpectResponse>.Refused(read.Refusal!);
            trial = read.Value;
        }
        var plan = ReadBaseline(projectPath, (cache, projectName) => Planned(cache, entries, strict, trial), out var refused);
        if (refused is not null) return CommandOutcome<ExpectResponse>.Refused(refused);
        var results = plan!.Results;
        if (strict && results.FirstOrDefault(r => r.Result == "refused") is { } first)
            return Refuse<ExpectResponse>(first.Code!, first.Code == RefusalCodes.EvidenceGuideUnresolved ? FailureReason.NotFound : FailureReason.InvalidArgument, first.Reason!);
        var refusals = results.Where(r => r.Result == "refused").ToArray();
        var staged = results.Count(r => r.Result == "staged");
        var batches = plan.Batches.Select(b => new ExpectBatchStaged(b.Item.Value, CanonicalId.FromGuid(b.Section).Value, b.Block.Rows.Count)).ToArray();
        ExpectOut? outFile = null;
        if (outPath is not null)
        {
            if (!Queries.Subjects.SubjectFiles.TryWriteStream(outPath, force, projectPath, writer =>
                {
                    foreach (var row in results) writer.Write(RowJson(row) + "\n");
                }, out var digest, out var error))
                return Refuse<ExpectResponse>(RefusalCodes.EvidenceOutUnwritable, FailureReason.InvalidArgument, error);
            outFile = new ExpectOut(Path.GetFullPath(outPath), results.Count, digest);
        }
        string? draftName = null;
        var operations = 0;
        if (!dryRun && plan.Batches.Count > 0)
        {
            var named = string.IsNullOrWhiteSpace(draft) ? null : draft.Trim();
            var written = ProposalCommands.StageEvidence(projectPath, plan.Batches.Select(b => new EvidenceWrite(b)).ToArray(), named);
            if (!written.Succeeded) return CommandOutcome<ExpectResponse>.Refused(written.Refusal!);
            (draftName, operations) = (written.Value!.DraftName, written.Value.Operations);
        }
        ExpectResponse Cut(int rows) => new(GuideEvidenceBlock.Expected, dryRun, entries.Count, staged,
            results.Count(r => r.Result == "unchanged"), refusals.Length, batches, refusals,
            [.. results.Take(rows)], draftName, operations) { ResultsOmitted = results.Count - Math.Min(rows, results.Count), Out = outFile };
        return CommandOutcome<ExpectResponse>.Success(ReadBudget.Fit(Math.Max(1, results.Count), Cut));
    }

    private static string RowJson(ExpectRowResult row) => System.Text.Json.JsonSerializer.Serialize(new
    {
        row.Row, row.Form, row.Key, row.Result, row.Code, row.Reason,
        Readings = row.Readings?.Select(reading => new { reading.Id, reading.Text }),
    }, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    /// <summary>The Trial's after-side Readings by word type; a word with none is absent.</summary>
    private static CommandOutcome<IReadOnlyDictionary<string, IReadOnlyList<ReadingSignature>>> TrialReadings(string projectPath, string proposalId)
    {
        if (!CanonicalId.TryParse(proposalId, out _))
            return Refuse<IReadOnlyDictionary<string, IReadOnlyList<ReadingSignature>>>(RefusalCodes.EvidenceTrialUnavailable, FailureReason.NotFound,
                $"--from-trial takes a Proposal id; '{proposalId}' is not one.");
        return ProjectStoreCommand.ReadExisting(projectPath,
            Refuse<IReadOnlyDictionary<string, IReadOnlyList<ReadingSignature>>>(RefusalCodes.EvidenceTrialUnavailable, FailureReason.NotFound,
                "The project has no Motif store, so no Trial to read."),
            (database, project) =>
            {
                var (forms, stale) = Review.TrialReadingDelta.NewestTrialFormsChecked(database, project, proposalId);
                if (forms is not null && stale is not null)
                    return Refuse<IReadOnlyDictionary<string, IReadOnlyList<ReadingSignature>>>(RefusalCodes.EvidenceTrialStale, FailureReason.Refused,
                        $"{stale} Evidence is not staged from an old Trial: re-run the Proposal's Trial ('motif trial --project {projectPath} {proposalId} --wait'), then repeat the call.");
                if (forms is null)
                    return Refuse<IReadOnlyDictionary<string, IReadOnlyList<ReadingSignature>>>(RefusalCodes.EvidenceTrialUnavailable, FailureReason.NotFound,
                        $"Proposal {proposalId} has no completed Trial with retained evidence in this project. Run 'motif trial --project {projectPath} {proposalId} --wait', then repeat the call.");
                var byKey = new Dictionary<string, List<ReadingSignature>>(StringComparer.Ordinal);
                foreach (var form in forms)
                {
                    if (form.AfterReadings.Count == 0) continue;
                    if (!byKey.TryGetValue(WordTypeKey.Of(form.Word), out var list)) byKey[WordTypeKey.Of(form.Word)] = list = [];
                    foreach (var reading in form.AfterReadings)
                        if (!list.Contains(reading)) list.Add(reading);
                }
                return CommandOutcome<IReadOnlyDictionary<string, IReadOnlyList<ReadingSignature>>>.Success(
                    byKey.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<ReadingSignature>)pair.Value, StringComparer.Ordinal));
            });
    }

    private static Plan Planned(LcmCache cache, List<Entry> entries, bool strict, IReadOnlyDictionary<string, IReadOnlyList<ReadingSignature>>? trial)
    {
        var scan = GdrEvidenceReader.Scan(cache);
        var active = Active(scan);
        var results = new List<ExpectRowResult>();
        var sections = new Dictionary<string, (Guid? Id, string? Code, string? Reason)>(StringComparer.Ordinal);
        var seen = new Dictionary<string, (string Guides, string? Note)>(StringComparer.Ordinal);
        var groups = new Dictionary<string, (List<Guid> Guides, string? Note, List<GuideEvidenceRow> Rows)>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var key = WordTypeKey.Of(entry.Form);
            ExpectRowResult Refused(string code, string reason) => new(entry.Row, entry.Form, key, "refused", code, reason);
            if (Problem(entry.Form) is { } formProblem) { results.Add(Refused(RefusalCodes.EvidenceFormInvalid, formProblem)); continue; }
            if (entry.Note is { Length: > GuideEvidenceBlock.MaxNote } || entry.Note?.Contains('\n') == true)
            { results.Add(Refused(RefusalCodes.EvidenceFormInvalid, $"The note must be one line of at most {GuideEvidenceBlock.MaxNote} characters.")); continue; }
            if (entry.Guides.Count == 0)
            { results.Add(Refused(RefusalCodes.EvidenceGuideMissing, "Cite at least one Guide section with --guide <GDR-n>.")); continue; }
            var guides = new List<Guid>();
            string? code = null, reason = null;
            foreach (var cited in entry.Guides)
            {
                if (!sections.TryGetValue(cited, out var resolved))
                {
                    var section = GdrEvidenceReader.FindSection(cache, cited);
                    resolved = section is null
                        ? (null, RefusalCodes.EvidenceGuideUnresolved, $"No Grammar Guide section is named '{cited}'.")
                        : !GdrEvidenceReader.HasTypedSource(cache, section)
                            ? (section.Guid, RefusalCodes.EvidenceSourceMissing,
                                $"{cited} has no typed source, so it cannot justify evidence. Stage one with 'guide source add' and cite it with 'guide source link {cited} <source>' (or link the section to a 'Guide Sources' item in FieldWorks), apply, and capture a new Baseline.")
                            : (section.Guid, null, null);
                    sections[cited] = resolved;
                }
                if (resolved.Code is not null) { code = resolved.Code; reason = resolved.Reason; break; }
                if (!guides.Contains(resolved.Id!.Value)) guides.Add(resolved.Id.Value);
            }
            if (code is not null) { results.Add(Refused(code, reason!)); continue; }
            var recorded = new List<ExpectReadingView>();
            if (trial is not null)
            {
                if (!trial.TryGetValue(key, out var parsed))
                {
                    results.Add(Refused(RefusalCodes.EvidenceTrialReadingMissing,
                        $"The Trial did not measure {entry.Form}, or it parsed no Reading in it, so there are no Readings to record."));
                    continue;
                }
                recorded = [.. parsed.Select(reading => ExpectReadingText.Describe(cache, reading)).OrderBy(view => view.Id, StringComparer.Ordinal)];
            }
            var recordedIds = recorded.Select(view => view.Id).ToArray();
            var signature = string.Join(",", guides.Select(guide => guide.ToString("D")));
            if (seen.TryGetValue(key, out var earlier))
            {
                results.Add(earlier.Guides == signature && earlier.Note == entry.Note
                    ? new ExpectRowResult(entry.Row, entry.Form, key, "unchanged", null, "An earlier row of this call names the same word and sections.")
                    : Refused(RefusalCodes.EvidenceFormInvalid, $"{entry.Form} appears again with other sections or another note."));
                continue;
            }
            seen[key] = (signature, entry.Note);
            if (active.TryGetValue(key, out var standing) && standing.Block.Guides.Select(guide => guide.ToString("D")).SequenceEqual(guides.Select(guide => guide.ToString("D"))) &&
                standing.Block.Note == entry.Note &&
                (trial is null || standing.Row.Readings.Order(StringComparer.Ordinal).SequenceEqual(recordedIds)))
            { results.Add(new ExpectRowResult(entry.Row, entry.Form, key, "unchanged", null, "The Guide already holds this evidence.", trial is null ? null : recorded)); continue; }
            var groupKey = signature + "|" + entry.Note;
            if (!groups.TryGetValue(groupKey, out var group)) groups[groupKey] = group = (guides, entry.Note, []);
            var wordId = FieldWorksLinks.WordformTargetFor(cache, entry.Form)?.ObjectId;
            group.Rows.Add(new GuideEvidenceRow(entry.Form.Normalize(NormalizationForm.FormC), wordId, recordedIds));
            results.Add(new ExpectRowResult(entry.Row, entry.Form, key, "staged", Readings: trial is null ? null : recorded));
        }
        var now = DateTimeOffset.UtcNow;
        var by = CallerIdentity.Creator;
        var kind = CallerIdentity.IsAgent ? GuideEvidenceBlock.AgentClass : GuideEvidenceBlock.PersonClass;
        var batches = groups.Values.Select(group => new EvidenceBatchToCreate(CanonicalId.Mint(), group.Guides[0],
            new GuideEvidenceBlock(GuideEvidenceBlock.Expected, by, kind, new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, TimeSpan.Zero),
                group.Guides, group.Note, group.Rows))).ToArray();
        return new Plan(results, batches);
    }

    private static string? Problem(string form)
    {
        if (string.IsNullOrWhiteSpace(form)) return "A word form is empty.";
        if (form.Length > MaxFormLength) return $"A word form can be at most {MaxFormLength} characters.";
        if (form.Contains('\n') || form.Contains('\r') || form.Contains('|') || form.Contains('\t'))
            return $"'{form}' holds a line break, tab or '|', which the evidence block cannot carry.";
        return null;
    }

    /// <summary>The newest batch's row for each word type: the evidence that is in force.</summary>
    private static Dictionary<string, (GuideEvidenceBlock Block, GuideEvidenceRow Row, Guid Item)> Active(IReadOnlyList<GdrEvidenceBatch> scan)
    {
        var active = new Dictionary<string, (GuideEvidenceBlock, GuideEvidenceRow, Guid)>(StringComparer.Ordinal);
        foreach (var batch in scan.Where(b => b.Block is { Role: GuideEvidenceBlock.Expected }).OrderBy(b => b.Block!.At).ThenBy(b => b.Item))
            foreach (var row in batch.Block!.Rows)
                active[row.Key] = (batch.Block, row, batch.Item);
        return active;
    }

    /// <summary>Lists the rows that are in force, by word type; a word two batches name shows its newest.</summary>
    public static CommandOutcome<ExpectListResponse> List(ExpectListRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var limit = Math.Clamp(request.Limit ?? DefaultLimit, 1, MaxLimit);
        var offset = 0;
        if (!ResultPaging.TryOffset(request.Cursor, out offset))
            return Refuse<ExpectListResponse>(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument, "The cursor is not one this command returned; use the nextCursor of the previous page.");
        var absent = CommandOutcome<ExpectListResponse>.Success(new(false, [], 0, limit, []));
        var read = ReadBaseline(request.ProjectPath, (cache, _) =>
        {
            var scan = GdrEvidenceReader.Scan(cache);
            var views = Active(scan).Select(pair => View(cache, pair.Value.Block, pair.Value.Row, pair.Value.Item)).OrderBy(v => v.Key, StringComparer.Ordinal).ToList();
            if (request.Guide is { Length: > 0 } guide)
            {
                var wanted = GdrEvidenceReader.FindSection(cache, guide)?.Guid;
                if (wanted is null) return ((ExpectListResponse?)null, (string?)guide);
                var id = CanonicalId.FromGuid(wanted.Value).Value;
                views = views.Where(v => v.Guides.Any(g => g.Id == id)).ToList();
            }
            var listWarnings = GdrReader.ListWarnings(cache);
            var unreadable = scan.Where(b => b.Block is null).Select(b => $"{CanonicalId.FromGuid(b.Item).Value}: {b.Problem}").ToArray();
            ExpectListResponse Cut(int rows)
            {
                var page = views.Skip(offset).Take(rows).ToArray();
                return new ExpectListResponse(true, page, views.Count, rows, unreadable,
                    ResultPaging.NextCursor(offset, page.Length, views.Count)) { Warnings = listWarnings };
            }
            // With no --limit the page holds as many rows as fit the 8 KB read budget; a limit given is exact.
            return (request.Limit is null ? ReadBudget.Fit(limit, Cut) : Cut(limit), (string?)null);
        }, out var refused, absentWhenNoBaseline: true);
        if (refused is not null) return CommandOutcome<ExpectListResponse>.Refused(refused);
        if (read.Item1 is null && read.Item2 is null) return absent;
        if (read.Item2 is { } missing)
            return Refuse<ExpectListResponse>(RefusalCodes.EvidenceGuideUnresolved, FailureReason.NotFound, $"No Grammar Guide section is named '{missing}'.");
        return CommandOutcome<ExpectListResponse>.Success(read.Item1!);
    }

    private static ExpectedRowView View(LcmCache cache, GuideEvidenceBlock block, GuideEvidenceRow row, Guid item) => new(
        row.Form, row.Key, block.Role, row.WordId is { } word ? CanonicalId.FromGuid(word).Value : null, row.Readings,
        block.Guides.Select(guide => new ExpectGuideRef(CanonicalId.FromGuid(guide).Value,
            cache.ServiceLocator.ObjectRepository.TryGetObject(guide, out var found) && found is ICmPossibility possibility
                ? GdrSectionSupport.NumberOf(cache, possibility) : "")).ToArray(),
        block.Note, block.By, block.Class, block.At.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        CanonicalId.FromGuid(item).Value);

    /// <summary>Shows the current row and the superseded rows of one word.</summary>
    public static CommandOutcome<ExpectShowResponse> Show(ExpectShowRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Problem(request.Form ?? "") is { } problem)
            return Refuse<ExpectShowResponse>(RefusalCodes.EvidenceFormInvalid, FailureReason.InvalidArgument, problem);
        var key = WordTypeKey.Of(request.Form!);
        var offset = 0;
        if (!ResultPaging.TryOffset(request.Cursor, out offset))
            return Refuse<ExpectShowResponse>(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument, "The cursor is not one this command returned; use the nextCursor of the previous page.");
        var read = ReadBaseline(request.ProjectPath, (cache, _) =>
        {
            var rows = GdrEvidenceReader.Scan(cache).Where(b => b.Block is { Role: GuideEvidenceBlock.Expected })
                .SelectMany(b => b.Block!.Rows.Where(r => r.Key == key).Select(r => (b, r)))
                .OrderByDescending(pair => pair.b.Block!.At).ThenByDescending(pair => pair.b.Item)
                .Select(pair => View(cache, pair.b.Block!, pair.r, pair.b.Item)).ToArray();
            var older = rows.Skip(1).Select(row => row with { SupersededBy = rows[0].Item }).ToArray();
            ExpectShowResponse Cut(int count)
            {
                var page = older.Skip(offset).Take(count).ToArray();
                return new ExpectShowResponse(request.Form!, key, rows.FirstOrDefault(), page, older.Length,
                    ResultPaging.NextCursor(offset, page.Length, older.Length));
            }
            return request.Limit is null ? ReadBudget.Fit(MaxLimit, Cut) : Cut(Math.Clamp(request.Limit.Value, 1, MaxLimit));
        }, out var refused);
        return refused is not null ? CommandOutcome<ExpectShowResponse>.Refused(refused) : CommandOutcome<ExpectShowResponse>.Success(read!);
    }

    /// <summary>
    /// Stages the removal of every row of the forms. An agent may remove only rows it staged itself; a person may remove any.
    /// The batch that holds a row is edited in place to drop that word's line, keeping its GUID, so Send/Receive cannot bring
    /// the word back and the other words of the batch keep their evidence. A batch left with no words stays as an item every
    /// read ignores; Motif never deletes one.
    /// </summary>
    public static CommandOutcome<ExpectClearResponse> Clear(ExpectClearRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Forms is not { Count: > 0 })
            return Refuse<ExpectClearResponse>(RefusalCodes.EvidenceFormInvalid, FailureReason.InvalidArgument, "Name at least one word form.");
        foreach (var form in request.Forms)
            if (Problem(form ?? "") is { } problem)
                return Refuse<ExpectClearResponse>(RefusalCodes.EvidenceFormInvalid, FailureReason.InvalidArgument, problem);
        var guard = Guard<ExpectClearResponse>(request.ProjectPath, "clear evidence");
        if (guard is not null) return guard;
        var keys = request.Forms.Select(WordTypeKey.Of).Distinct(StringComparer.Ordinal).ToArray();
        var first = request.Forms.GroupBy(WordTypeKey.Of, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var self = CallerIdentity.Creator;
        Refusal? notYours = null;
        var cleared = new HashSet<string>(StringComparer.Ordinal);
        var read = ReadBaseline(request.ProjectPath, (cache, _) =>
        {
            var writes = new List<EvidenceWrite>();
            foreach (var batch in GdrEvidenceReader.Scan(cache))
            {
                if (batch.Block is not { } block) continue;
                var hit = block.Rows.Where(row => keys.Contains(row.Key)).ToArray();
                if (hit.Length == 0) continue;
                if (CallerIdentity.IsAgent && (block.Class != GuideEvidenceBlock.AgentClass || block.By != self))
                {
                    notYours = new Refusal(RefusalCodes.EvidenceNotYours, FailureReason.Refused,
                        $"The evidence for {hit[0].Form} was staged by {block.By} ({block.Class}), not by this caller. An agent may clear only its own rows; ask the person to clear it.");
                    return writes;
                }
                foreach (var row in hit) cleared.Add(row.Key);
                writes.AddRange(hit.Select(row => new EvidenceWrite(null, batch.Item, row.Key)));
            }
            return writes;
        }, out var refused);
        if (refused is not null) return CommandOutcome<ExpectClearResponse>.Refused(refused);
        if (notYours is not null) return CommandOutcome<ExpectClearResponse>.Refused(notYours);
        var results = keys.Select(key => new ExpectClearResult(first[key], key, cleared.Contains(key) ? "cleared" : "not-found")).ToArray();
        string? draftName = null;
        var operations = 0;
        if (read!.Count > 0)
        {
            var written = ProposalCommands.StageEvidence(request.ProjectPath, read, string.IsNullOrWhiteSpace(request.Draft) ? null : request.Draft.Trim());
            if (!written.Succeeded) return CommandOutcome<ExpectClearResponse>.Refused(written.Refusal!);
            (draftName, operations) = (written.Value!.DraftName, written.Value.Operations);
        }
        return CommandOutcome<ExpectClearResponse>.Success(new ExpectClearResponse(results, results.Count(r => r.Result == "cleared"),
            results.Count(r => r.Result == "not-found"), draftName, operations));
    }

    internal static CommandOutcome<T>? Guard<T>(string projectPath, string what) where T : class
    {
        var list = Queries.GdrQuery.ListWhole(new GdrListRequest(projectPath));
        if (!list.Succeeded) return CommandOutcome<T>.Refused(list.Refusal!);
        if (!list.Value!.HasBaseline)
            return CommandOutcome<T>.Refused(new Refusal(RefusalCodes.GdrNoBaseline, FailureReason.NotFound,
                Queries.BaselineAdvice.Missing($"This project has no Baseline yet, so it cannot {what}.", projectPath)));
        if (list.Value.UsesOldListName)
            return CommandOutcome<T>.Refused(new Refusal(RefusalCodes.GdrListNotWritable, FailureReason.Refused,
                "The Guide list is still named 'Grammar Design Records', which Motif reads but does not change. Rename it 'Grammar Guide' in FieldWorks first."));
        return null;
    }

    private static CommandOutcome<T> Refuse<T>(string code, FailureReason reason, string message) where T : class =>
        CommandOutcome<T>.Refused(new Refusal(code, reason, message));

    /// <summary>Runs <paramref name="read"/> on the Baseline copy.</summary>
    internal static T? ReadBaseline<T>(string projectPath, Func<LcmCache, string, T> read, out Refusal? refused, bool absentWhenNoBaseline = false)
    {
        Refusal? problem = null;
        var value = default(T);
        var outcome = ProjectStoreCommand.ReadExisting(projectPath,
            CommandOutcome<string>.Success(""), (database, project) =>
            {
                var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project));
                if (baseline is null)
                {
                    if (!absentWhenNoBaseline)
                        problem = new Refusal(RefusalCodes.GdrNoBaseline, FailureReason.NotFound,
                            Queries.BaselineAdvice.Missing("This project has no Baseline yet.", projectPath));
                    return CommandOutcome<string>.Success("");
                }
                if (!File.Exists(baseline.FwDataPath))
                {
                    problem = new Refusal(RefusalCodes.GdrBaselineUnavailable, FailureReason.StoreInconsistent,
                        "The exact Baseline file is unavailable. Capture a new Baseline to read its Grammar Guide.");
                    return CommandOutcome<string>.Success("");
                }
                using var reader = BaselineReadCache.Open(baseline.FwDataPath);
                try { value = read(reader.Cache, Path.GetFileNameWithoutExtension(projectPath)); }
                catch (GdrRefusalException exception) { problem = exception.Refusal; }
                catch (GdrSectionAmbiguousException exception) { problem = new Refusal(exception.Code, exception.Reason, exception.Message); }
                return CommandOutcome<string>.Success("");
            });
        refused = outcome.Succeeded ? problem : outcome.Refusal;
        return value;
    }
}
