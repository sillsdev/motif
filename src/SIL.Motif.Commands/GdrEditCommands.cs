using System.Text.Json;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.RichText;
using SIL.TextEditing;
using SIL.TextEditing.Markdown;

namespace SIL.Motif.Commands;

/// <summary>
/// Stages Grammar Guide edits in a Draft through the same operations the window stages, so Apply, Drift and the
/// Dry Run treat an agent's edit and a person's alike (ADR 0005 decision 5).
/// </summary>
public static class GdrEditCommands
{
    private const string DecisionsHeading = "### Decisions";

    /// <summary>
    /// Reads the Markdown against the Baseline's section, or the section the Draft adds, and stages every field it changes in one Draft save. When the Draft
    /// already holds staged edits of the section, the Markdown must come from the previewed text, so no staged work is lost.
    /// </summary>
    public static CommandOutcome<GdrEditResponse> Edit(GdrEditRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        var resolved = Resolve(request.ProjectPath, request.Id, request.Draft);
        if (!resolved.Succeeded) return CommandOutcome<GdrEditResponse>.Refused(resolved.Refusal!);
        var existing = new GdrMarkdownView(resolved.Value!.Current ?? resolved.Value.Base, Path.GetFileNameWithoutExtension(request.ProjectPath)).Text;
        var wordingHits = GuideWording.Added(request.Markdown, existing, GuideWording.GlossaryAllowlist(request.ProjectPath));
        if (GuideWordingRefusal.For(wordingHits) is { } wording)
            return CommandOutcome<GdrEditResponse>.Refused(wording);
        return WithWordingWarnings(Stage(request.ProjectPath, resolved.Value!.Base, request.Markdown, request.Draft, resolved.Value.Current, actor, wordingChecked: true, resolved.Value.Operations), wordingHits);
    }

    private static readonly string[] EditRowKeys = ["section", "text", "file"];

    /// <summary>
    /// Reads a JSONL file of section edits, one object per line with <c>section</c> and either <c>text</c> or
    /// <c>file</c>. Blank lines are skipped and each row keeps its line number. Unreadable JSON lines fail the whole
    /// file; per-row file read errors are attached to the row so the batch reports every row.
    /// </summary>
    public static CommandOutcome<IReadOnlyList<GdrEditBatchRowInput>> ParseEditBatch(
        string jsonl, Func<string, (string? Text, string? Error)>? readFile = null)
    {
        ArgumentNullException.ThrowIfNull(jsonl);
        var rows = new List<GdrEditBatchRowInput>();
        var lines = jsonl.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimStart('\uFEFF').Trim();
            if (line.Length == 0) continue;
            var row = i + 1;
            string? problem = null;
            string? section = null, text = null, file = null;
            try
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.ValueKind != JsonValueKind.Object) problem = "is not a JSON object";
                else
                {
                    foreach (var property in document.RootElement.EnumerateObject())
                    {
                        if (!EditRowKeys.Contains(property.Name))
                        {
                            problem = $"has the unknown key \"{property.Name}\"; the keys are {string.Join(", ", EditRowKeys)}";
                            break;
                        }
                        if (property.Value.ValueKind != JsonValueKind.String)
                        {
                            problem = $"has a \"{property.Name}\" that is not a string";
                            break;
                        }
                        var value = property.Value.GetString()!;
                        switch (property.Name)
                        {
                            case "section": section = value; break;
                            case "text": text = value; break;
                            case "file": file = value; break;
                        }
                    }
                    if (problem is null && string.IsNullOrWhiteSpace(section)) problem = "lacks a non-empty \"section\"";
                    if (problem is null && (text is not null) == (file is not null))
                        problem = "must give exactly one of \"text\" or \"file\"";
                    if (problem is null && file is not null && string.IsNullOrWhiteSpace(file))
                        problem = "has a blank \"file\" path";
                }
            }
            catch (JsonException exception) { problem = "is not valid JSON: " + exception.Message; }
            if (problem is not null)
                return CommandOutcome<IReadOnlyList<GdrEditBatchRowInput>>.Refused(new Refusal(
                    RefusalCodes.GdrMarkdownInvalid, FailureReason.InvalidArgument,
                    $"Line {row} {problem}. Nothing was staged.",
                    new Dictionary<string, string> { ["row"] = row.ToString(System.Globalization.CultureInfo.InvariantCulture) }));

            if (file is not null)
            {
                string? loaded = null, error = null;
                if (readFile is not null) (loaded, error) = readFile(file);
                else
                {
                    try { loaded = File.ReadAllText(file); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    {
                        error = $"The file '{file}' cannot be read: {exception.Message}";
                    }
                }
                rows.Add(new GdrEditBatchRowInput(row, section!.Trim(), loaded ?? string.Empty, file, error));
            }
            else
            {
                rows.Add(new GdrEditBatchRowInput(row, section!.Trim(), text!));
            }
        }
        return rows.Count == 0
            ? CommandOutcome<IReadOnlyList<GdrEditBatchRowInput>>.Refused(new Refusal(
                RefusalCodes.GdrMarkdownInvalid, FailureReason.InvalidArgument,
                "The file holds no section edits; give one JSON object per line with 'section' and 'text' or 'file'. Nothing was staged."))
            : CommandOutcome<IReadOnlyList<GdrEditBatchRowInput>>.Success(rows);
    }

    /// <summary>
    /// Stages many Grammar Guide section edits together in a single project load and Draft save.
    /// Pinned by <c>GdrEditBatchTests</c>.
    /// </summary>
    public static CommandOutcome<GdrEditBatchResponse> EditBatch(GdrEditBatchRequest request, Actor actor) =>
        EditBatch(request, actor, onProjectOpen: null);

    internal static CommandOutcome<GdrEditBatchResponse> EditBatch(
        GdrEditBatchRequest request, Actor actor, Action? onProjectOpen)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (request.Rows.Count == 0)
            return CommandOutcome<GdrEditBatchResponse>.Refused(new Refusal(
                RefusalCodes.GdrMarkdownInvalid, FailureReason.InvalidArgument,
                "The batch holds no section edits. Nothing was staged."));
        var named = string.IsNullOrWhiteSpace(request.Draft) ? null : request.Draft.Trim();
        var draftName = named ?? PendingChanges.DraftName;
        var project = Path.GetFileNameWithoutExtension(request.ProjectPath);
        var idsToLoad = request.Rows.Where(row => row.ReadError is null).Select(row => row.Section).ToArray();
        var loaded = idsToLoad.Length > 0
            ? GdrQuery.ResolveBatchSections(request.ProjectPath, idsToLoad, named, onProjectOpen)
            : CommandOutcome<GdrQuery.BatchSections>.Success(new GdrQuery.BatchSections(
                new Dictionary<string, ResolvedSection>(), new Dictionary<string, Refusal>()));
        if (!loaded.Succeeded) return CommandOutcome<GdrEditBatchResponse>.Refused(loaded.Refusal!);

        var allowlist = GuideWording.GlossaryAllowlist(request.ProjectPath);
        var results = new List<GdrEditBatchRow>(request.Rows.Count);
        var edits = new List<GdrMarkdownEdits>();
        var editedSections = new List<(GdrShowResponse Shown, GdrMarkdownEdits Edits)>();
        var warnings = new List<string>();
        var seenCanonical = new HashSet<string>(StringComparer.Ordinal);
        var refusedCount = 0;

        foreach (var row in request.Rows)
        {
            if (row.ReadError is not null)
            {
                results.Add(new GdrEditBatchRow(row.Row, row.Section, null, "refused", [], row.ReadError));
                refusedCount++;
                continue;
            }
            var lookupKey = row.Section.Trim();
            if (loaded.Value!.Refusals.TryGetValue(lookupKey, out var sectionRefusal))
            {
                results.Add(new GdrEditBatchRow(row.Row, row.Section, null, "refused", [], sectionRefusal.Message));
                refusedCount++;
                continue;
            }
            if (!loaded.Value.Found.TryGetValue(lookupKey, out var resolved))
            {
                results.Add(new GdrEditBatchRow(row.Row, row.Section, null, "refused", [],
                    $"Section '{row.Section}' was not found in the Baseline or this Draft."));
                refusedCount++;
                continue;
            }
            var canonicalId = resolved.Base.Record.Id;
            var abbreviation = resolved.Base.Record.Abbreviation;
            if (!seenCanonical.Add(canonicalId))
            {
                results.Add(new GdrEditBatchRow(row.Row, row.Section, abbreviation, "refused", [],
                    $"Section '{abbreviation}' appears more than once in this batch."));
                refusedCount++;
                continue;
            }
            var existing = new GdrMarkdownView(resolved.Current ?? resolved.Base, project).Text;
            var wordingHits = GuideWording.Added(row.Markdown, existing, allowlist)
                .Select(hit => hit with { Line = row.Row }).ToArray();
            if (GuideWordingRefusal.For(wordingHits, "of the batch (the line is the row's) ") is { } wording)
            {
                results.Add(new GdrEditBatchRow(row.Row, row.Section, abbreviation, "refused", [], wording.Message));
                refusedCount++;
                continue;
            }
            var read = GdrMarkdownImport.Read(resolved.Base, project, row.Markdown, resolved.Current);
            if (read.HasErrors)
            {
                var reason = string.Join(" ", read.Errors) +
                    (read.Errors.Any(error => error.Contains("code block", StringComparison.OrdinalIgnoreCase))
                        ? " Only motif-query, motif-claim and motif-show blocks may be fenced; other code blocks are not kept in a Guide."
                        : "");
                results.Add(new GdrEditBatchRow(row.Row, row.Section, abbreviation, "refused", [], reason));
                refusedCount++;
                continue;
            }
            warnings.AddRange(read.Warnings.Select(warning => $"{abbreviation}: {warning}"));
            warnings.AddRange(GuideWordingRefusal.WarningLines(wordingHits));
            if (read.ChangedFields.Count == 0)
            {
                results.Add(new GdrEditBatchRow(row.Row, row.Section, abbreviation, "unchanged", []));
                continue;
            }
            results.Add(new GdrEditBatchRow(row.Row, row.Section, abbreviation, "changed", read.ChangedFields));
            edits.Add(read.Edits!);
            editedSections.Add((resolved.Base, read.Edits!));
        }

        if (refusedCount > 0)
        {
            var lines = string.Join(" ", results.Select(item =>
                $"line {item.Row} {item.Abbreviation ?? item.Section}: {item.Status}" +
                (item.Reason is null ? "" : $" ({item.Reason})")));
            return CommandOutcome<GdrEditBatchResponse>.Refused(new Refusal(
                RefusalCodes.GdrMarkdownInvalid, FailureReason.InvalidArgument,
                $"{refusedCount} of {results.Count} section(s) were refused, so nothing was staged. {lines}",
                new Dictionary<string, string>
                {
                    ["refusedCount"] = refusedCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["rows"] = SerializeBatchRows(results),
                }));
        }
        if (edits.Count == 0)
            return CommandOutcome<GdrEditBatchResponse>.Success(
                new GdrEditBatchResponse(draftName, false, results, 0, [], warnings));

        var stylesCreated = new List<string>();
        var staged = ProposalCommands.StageGdrMarkdownBatch(request.ProjectPath, edits, actor, named, stylesCreated, wordingChecked: true);
        if (!staged.Succeeded)
            return CommandOutcome<GdrEditBatchResponse>.Refused(new Refusal(
                staged.Refusal!.Code, staged.Refusal.Reason,
                staged.Refusal.Message + " The batch is staged in one save, so nothing was staged.",
                new Dictionary<string, string>(staged.Refusal.Facts) { ["rows"] = SerializeBatchRows(results) }));
        var existingOperations = loaded.Value!.Found.Values.FirstOrDefault()?.Operations ?? [];
        try { warnings.AddRange(ProposalCommands.GuideLinkWarningsForEdits(request.ProjectPath, editedSections, existingOperations)); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            warnings.Add($"Grammar Guide links were not checked against the project: {exception.Message}");
        }
        return CommandOutcome<GdrEditBatchResponse>.Success(new GdrEditBatchResponse(
            staged.Value!.LastOrDefault()?.DraftName ?? draftName, true, results,
            staged.Value!.Sum(item => item.Operations.Count), stylesCreated.Distinct(StringComparer.Ordinal).ToArray(), warnings));
    }

    private static readonly JsonSerializerOptions BatchRowJson = new(JsonSerializerDefaults.Web);

    private static string SerializeBatchRows(IReadOnlyList<GdrEditBatchRow> rows) =>
        JsonSerializer.Serialize(rows, BatchRowJson);

    /// <summary>Appends "A or B, I am choosing A, because ..." under the section's Decisions heading and stages the result.</summary>
    public static CommandOutcome<GdrEditResponse> Decide(GdrDecideRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        request = Normalized(request);
        if (Entry(request) is not { } entry)
            return CommandOutcome<GdrEditResponse>.Refused(new Refusal(RefusalCodes.GdrDecisionInvalid, FailureReason.InvalidArgument,
                "Give the option chosen, the option set aside and the reason, each on one line."));
        var wordingHits = GuideWording.Scan(entry, GuideWording.GlossaryAllowlist(request.ProjectPath));
        if (GuideWordingRefusal.For(wordingHits) is { } wording)
            return CommandOutcome<GdrEditResponse>.Refused(wording);
        var resolved = Resolve(request.ProjectPath, request.Id, request.Draft);
        if (!resolved.Succeeded) return CommandOutcome<GdrEditResponse>.Refused(resolved.Refusal!);
        var shown = resolved.Value!.Base;
        if (BlockPart(request, shown, Path.GetFileNameWithoutExtension(request.ProjectPath)) is { } block)
            return CommandOutcome<GdrEditResponse>.Refused(new Refusal(RefusalCodes.GdrDecisionInvalid, FailureReason.InvalidArgument,
                block.Message + EscapeHint + " Nothing was staged.", block.Facts()));
        var section = resolved.Value.Current ?? shown;
        var body = new GdrMarkdownView(section, Path.GetFileNameWithoutExtension(request.ProjectPath)).Fields
            .Single(field => field.Name == "discussion").Body;
        var staged = WithWordingWarnings(Stage(request.ProjectPath, shown, WithDecision(body, entry), request.Draft, null, actor, wordingChecked: true, resolved.Value.Operations), wordingHits);
        if (!staged.Succeeded) return staged;
        var unlinked = GdrDecisionLinks.Unlinked(section, resolved.Value.Operations, guids => GdrQuery.LinkTargets(request.ProjectPath, guids));
        return CommandOutcome<GdrEditResponse>.Success(staged.Value! with
        {
            UnlinkedProposalObjects = unlinked.Take(GdrUnlinkedObjects.Shown).ToArray(), UnlinkedProposalObjectCount = unlinked.Count,
        });
    }

    private static readonly string[] RowKeys = ["section", "choosing", "over", "because", "rung", "tried"];

    /// <summary>
    /// Reads a JSONL file of judgement calls, one object per line with the string keys section, choosing, over and because, and optionally rung and tried (tried stands in for over or is appended to it as "(tried: X)", and rung is appended to because as "(rung: X)").
    /// Blank lines are skipped and each row keeps its line number. Any unreadable line fails the whole file, so nothing is partly read.
    /// </summary>
    public static CommandOutcome<IReadOnlyList<GdrDecisionRow>> ParseDecisions(string jsonl)
    {
        ArgumentNullException.ThrowIfNull(jsonl);
        var rows = new List<GdrDecisionRow>();
        var lines = jsonl.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimStart('\uFEFF').Trim();
            if (line.Length == 0) continue;
            var row = i + 1;
            string? problem = null;
            try
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.ValueKind != JsonValueKind.Object) problem = "is not a JSON object";
                else
                {
                    var values = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var property in document.RootElement.EnumerateObject())
                    {
                        if (!RowKeys.Contains(property.Name)) { problem = $"has the unknown key \"{property.Name}\"; the keys are {string.Join(", ", RowKeys)}"; break; }
                        if (property.Value.ValueKind != JsonValueKind.String) { problem = $"has a \"{property.Name}\" that is not a string"; break; }
                        values[property.Name] = property.Value.GetString()!;
                    }
                    var required = new[] { "section", "choosing", "because" }.Concat(values.ContainsKey("tried") ? [] : ["over"]);
                    if (problem is null && required.FirstOrDefault(key => !values.ContainsKey(key)) is { } missing) problem = $"lacks the key \"{missing}\"";
                    if (problem is null)
                    {
                        // The Guide template has no rung or tried field: tried names what was set aside, and the rung ends the reason.
                        var over = values.TryGetValue("tried", out var tried)
                            ? values.TryGetValue("over", out var named) ? $"{named} (tried: {tried})" : tried
                            : values["over"];
                        var because = values.TryGetValue("rung", out var rung) ? $"{values["because"]} (rung: {rung})" : values["because"];
                        rows.Add(new GdrDecisionRow(row, values["section"], values["choosing"], over, because));
                    }
                }
            }
            catch (JsonException exception) { problem = "is not valid JSON: " + exception.Message; }
            if (problem is not null) return CommandOutcome<IReadOnlyList<GdrDecisionRow>>.Refused(RowRefusal(row, $"Line {row} {problem}."));
        }
        return rows.Count == 0
            ? CommandOutcome<IReadOnlyList<GdrDecisionRow>>.Refused(RowRefusal(0, "The file holds no decisions; give one JSON object per line."))
            : CommandOutcome<IReadOnlyList<GdrDecisionRow>>.Success(rows);
    }

    /// <summary>
    /// Adds every row under its section's Decisions heading in one command. Each row is read the way the Guide reads it, with the
    /// rows before it in place, before anything is staged; a bad row fails the batch, names its line and stages nothing. A dry run
    /// stops after that check.
    /// </summary>
    public static CommandOutcome<GdrDecideBatchResponse> DecideBatch(GdrDecideBatchRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (request.Rows.Count == 0)
            return CommandOutcome<GdrDecideBatchResponse>.Refused(RowRefusal(0, "The batch holds no decisions."));
        var project = Path.GetFileNameWithoutExtension(request.ProjectPath);
        var named = string.IsNullOrWhiteSpace(request.Draft) ? null : request.Draft.Trim();
        var sections = new Dictionary<string, (GdrShowResponse Shown, string Body, List<(int Row, string Entry)> Added)>(StringComparer.Ordinal);
        var unlinkedBySection = new Dictionary<string, IReadOnlyList<GdrUnlinkedObject>>(StringComparer.Ordinal);
        var byGiven = new Dictionary<string, string>(StringComparer.Ordinal);
        var decided = new List<GdrDecidedRow>();
        var allowed = GuideWording.GlossaryAllowlist(request.ProjectPath);
        var worded = new List<GuideWordingHit>();
        foreach (var row in request.Rows)
        {
            var one = Normalized(new GdrDecideRequest(request.ProjectPath, row.Section, row.Choosing, row.Over, row.Because, request.Draft));
            if (Entry(one) is not { } entry)
                return CommandOutcome<GdrDecideBatchResponse>.Refused(RowRefusal(row.Row,
                    $"Line {row.Row}: give the option chosen, the option set aside and the reason, each on one line."));
            worded.AddRange(GuideWording.Scan(entry, allowed).Select(hit => hit with { Line = row.Row }));
            if (!byGiven.TryGetValue(row.Section, out var id))
            {
                var resolved = Resolve(request.ProjectPath, row.Section, request.Draft);
                if (!resolved.Succeeded) return CommandOutcome<GdrDecideBatchResponse>.Refused(WithRow(resolved.Refusal!, row.Row));
                id = resolved.Value!.Base.Record.Id;
                byGiven[row.Section] = id;
                if (!sections.ContainsKey(id))
                {
                    var section = resolved.Value.Current ?? resolved.Value.Base;
                    var body = new GdrMarkdownView(section, project).Fields.Single(field => field.Name == "discussion").Body;
                    sections[id] = (resolved.Value.Base, body, []);
                    unlinkedBySection[id] = GdrDecisionLinks.Unlinked(section, resolved.Value.Operations, guids => GdrQuery.LinkTargets(request.ProjectPath, guids));
                }
            }
            var (baseline, _, added) = sections[id];
            if (BlockPart(one, baseline, project) is { } block)
                return CommandOutcome<GdrDecideBatchResponse>.Refused(RowRefusal(row.Row, $"Line {row.Row}: {block.Message}{EscapeHint}", block.Facts()));
            added.Add((row.Row, entry));
            var unlinked = unlinkedBySection[id];
            decided.Add(new GdrDecidedRow(row.Row, baseline.Record.Abbreviation, entry)
            {
                UnlinkedProposalObjects = unlinked.Take(GdrUnlinkedObjects.Shown).ToArray(), UnlinkedProposalObjectCount = unlinked.Count,
            });
        }
        if (GuideWordingRefusal.For(worded, "of the batch (the line is the row's) ") is { } wording)
            return CommandOutcome<GdrDecideBatchResponse>.Refused(wording);
        // One read per section; a failure is halved to the first row that breaks it.
        var edits = new List<GdrMarkdownEdits>();
        foreach (var (baseline, body, added) in sections.Values)
        {
            GdrMarkdownImportResult ReadWith(int count) =>
                GdrMarkdownImport.Read(baseline, project, added.Take(count).Aggregate(body, (text, item) => WithDecision(text, item.Entry)));
            var read = ReadWith(added.Count);
            if (read.HasErrors)
            {
                int low = 1, high = added.Count;
                while (low < high)
                {
                    var middle = (low + high) / 2;
                    if (ReadWith(middle).HasErrors) high = middle; else low = middle + 1;
                }
                return CommandOutcome<GdrDecideBatchResponse>.Refused(RowRefusal(added[low - 1].Row,
                    $"Line {added[low - 1].Row}: the Guide cannot read this decision: {string.Join(" ", ReadWith(low).Errors)} Escape a literal @ [ * _ ` or \\ with a backslash."));
            }
            edits.Add(read.Edits!);
        }
        var draftName = named ?? PendingChanges.DraftName;
        if (request.DryRun)
            return CommandOutcome<GdrDecideBatchResponse>.Success(new GdrDecideBatchResponse(draftName, false, decided, 0, [], GuideWordingRefusal.WarningLines(worded)));
        var created = new List<string>();
        var result = ProposalCommands.StageGdrMarkdownBatch(request.ProjectPath, edits, actor, named, created, wordingChecked: true);
        if (!result.Succeeded)
            return CommandOutcome<GdrDecideBatchResponse>.Refused(new Refusal(result.Refusal!.Code, result.Refusal.Reason,
                result.Refusal.Message + " The batch is staged in one save, so nothing was staged.", result.Refusal.Facts));
        return CommandOutcome<GdrDecideBatchResponse>.Success(new GdrDecideBatchResponse(
            result.Value!.LastOrDefault()?.DraftName ?? draftName, true, decided, result.Value!.Sum(item => item.Operations.Count), created.Distinct().ToArray(), GuideWordingRefusal.WarningLines(worded)));
    }

    private static Refusal RowRefusal(int row, string message, IReadOnlyDictionary<string, string>? located = null) => new(RefusalCodes.GdrDecisionsInvalid, FailureReason.InvalidArgument,
        message + " Nothing was staged.", new Dictionary<string, string>(located ?? new Dictionary<string, string>())
        {
            ["row"] = row.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });

    private static Refusal WithRow(Refusal refusal, int row) => new(refusal.Code, refusal.Reason,
        $"Line {row}: {refusal.Message} Nothing was staged.",
        refusal.Facts.Concat([new KeyValuePair<string, string>("row", row.ToString(System.Globalization.CultureInfo.InvariantCulture))])
            .GroupBy(pair => pair.Key, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Last().Value));

    /// <summary>The request with each part read by the shared Markdown rule.</summary>
    private static GdrDecideRequest Normalized(GdrDecideRequest request) => request with
    {
        Choosing = ProposalTextChecker.Normalize(request.Choosing, inline: true),
        Over = ProposalTextChecker.Normalize(request.Over, inline: true),
        Because = ProposalTextChecker.Normalize(request.Because, inline: true),
    };

    /// <summary>The judgement call as one list item with its parts as given inline Markdown, or null when a part is blank or spans lines.</summary>
    internal static string? Entry(GdrDecideRequest request)
    {
        string[] parts = [request.Choosing, request.Over, request.Because];
        if (parts.Any(part => string.IsNullOrWhiteSpace(part) || part.Contains('\n') || part.Contains('\r'))) return null;
        var (chosen, over, because) = Pieces(request);
        return $"- {chosen} or {over}, I am choosing {chosen}, because {because}";
    }

    private static (string Chosen, string Over, string Because) Pieces(GdrDecideRequest request)
    {
        var because = request.Because.Trim();
        if (!because.EndsWith('.') && !because.EndsWith('!') && !because.EndsWith('?')) because += ".";
        return (request.Choosing.Trim(), request.Over.Trim(), because);
    }

    /// <summary>Names the parts whose markers pair across the joined line, else null.</summary>
    private static string? CrossPartPairing(FieldWorksMarkdownSourceForm form, GdrDecideRequest request)
    {
        var (chosen, over, because) = Pieces(request);
        if (Agrees(form, chosen, over, because)) return null;
        // Probe the others as plain words: name a part that fails alone, else the pair that fails together.
        var alone = new List<string>();
        if (!Agrees(form, chosen, "x", "x")) alone.Add("--choosing");
        if (!Agrees(form, "x", over, "x")) alone.Add("--over");
        if (!Agrees(form, "x", "x", because)) alone.Add("--because");
        if (alone.Count == 0)
        {
            if (!Agrees(form, chosen, over, "x")) alone.AddRange(["--choosing", "--over"]);
            else if (!Agrees(form, chosen, "x", because)) alone.AddRange(["--choosing", "--because"]);
            else alone.AddRange(["--over", "--because"]);
        }
        return $"{string.Join(" and ", alone)} has an unbalanced marker that would pair with another part of the Decisions line.";
    }

    private static bool Agrees(FieldWorksMarkdownSourceForm form, string chosen, string over, string because)
    {
        var read = form.Read($"{chosen} or {over}, I am choosing {chosen}, because {because}", true);
        if (read.Diagnostics.Any(item => item.Severity == DiagnosticSeverity.Error)) return false;
        var joined = read.Paragraphs[0];
        var literal = form.Read("x", true).Paragraphs[0].Runs[0];
        var expected = new Paragraph { DefaultWs = joined.DefaultWs };
        foreach (var (fragment, isPart) in new[] { (chosen, true), (" or ", false), (over, true), (", I am choosing ", false), (chosen, true), (", because ", false), (because, true) })
        {
            if (isPart) foreach (var run in form.Read(fragment, true).Paragraphs[0].Runs) expected.Runs.Add(run);
            else expected.Runs.Add(literal.CloneWithText(fragment));
        }
        return MarkdownConverter.AreEquivalent(expected, joined);
    }

    /// <summary>The first problem with a part as the import reads it, else null.</summary>
    private static DecisionProblem? BlockPart(GdrDecideRequest request, GdrShowResponse shown, string projectName)
    {
        var form = new FieldWorksMarkdownSourceForm(GdrMarkdownOptions.For(shown, projectName));
        foreach (var (name, part) in new[] { ("choosing", request.Choosing), ("over", request.Over), ("because", request.Because) })
        {
            var text = part.Trim();
            var read = form.Read(text, true);
            var error = read.Diagnostics.FirstOrDefault(item => item.Severity == DiagnosticSeverity.Error);
            if (error is not null) return Located(name, text, error);
            if (read.Paragraphs.Count != 1)
                return new DecisionProblem(name, null, null, $"--{name} must be inline Markdown with no block (heading, list, quote or fence).");
        }
        if (CrossPartPairing(form, request) is { } pairing) return new DecisionProblem(null, null, null, pairing);
        return InLine(form, request);
    }

    /// <summary>Reads the whole list item and places a refusal in the part it falls in.</summary>
    private static DecisionProblem? InLine(FieldWorksMarkdownSourceForm form, GdrDecideRequest request)
    {
        var (chosen, over, because) = Pieces(request);
        var entry = $"- {chosen} or {over}, I am choosing {chosen}, because {because}";
        var error = form.Read(entry, false).Diagnostics.FirstOrDefault(item => item.Severity == DiagnosticSeverity.Error);
        if (error is null) return null;
        var at = error.Range.Start.Character;
        var spans = new[]
        {
            ("choosing", 2, chosen), ("over", 2 + chosen.Length + 4, over),
            ("choosing", 2 + chosen.Length + 4 + over.Length + 16, chosen), ("because", 2 + chosen.Length + 4 + over.Length + 16 + chosen.Length + 10, because),
        };
        foreach (var (field, start, part) in spans)
            if (at >= start && at <= start + part.Length) return Located(field, part, ShiftedBy(error, start));
        return new DecisionProblem(null, at, null, $"The Decisions line is not readable: {error.Message}");
    }

    private static LanguageDiagnostic ShiftedBy(LanguageDiagnostic error, int start) => new(
        new LanguageRange(error.Range.Start.Character - start, error.Range.End.Line == error.Range.Start.Line ? error.Range.End.Character - start : error.Range.Start.Character - start),
        error.Severity, error.Message, error.Code, error.Source, error.Fix);

    private static DecisionProblem Located(string field, string text, LanguageDiagnostic error)
    {
        var start = Math.Clamp(error.Range.Start.Character, 0, text.Length);
        var end = error.Range.End.Line == error.Range.Start.Line ? Math.Clamp(error.Range.End.Character, start, text.Length) : start;
        var observed = text[start..end];
        var fix = error.Fix?.Edits.FirstOrDefault()?.NewText;
        return new DecisionProblem(field, start, observed,
            $"--{field} is not inline Markdown: {error.Message} At character {start}: \"{observed}\"" +
            (fix is null ? "." : $", written {fix} to keep it as text."));
    }

    /// <summary>A part the Guide cannot stage: its field, offset and text, and why.</summary>
    private sealed record DecisionProblem(string? Field, int? Offset, string? Text, string Message)
    {
        public IReadOnlyDictionary<string, string> Facts()
        {
            var facts = new Dictionary<string, string>(StringComparer.Ordinal);
            if (Field is not null) facts["field"] = Field;
            if (Offset is { } at) facts["offset"] = at.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (Text is not null) facts["text"] = Text;
            return facts;
        }
    }

    private const string EscapeHint = " Escape a literal @ [ * _ ` or \\ as \\@ \\[ \\* \\_ \\` or \\\\ .";

    /// <summary>
    /// The Discussion body with <paramref name="entry"/> last under the Decisions heading, which it adds when absent.
    /// Lines inside fenced blocks, such as motif-query and motif-show, are never read as headings and no blank line is changed.
    /// </summary>
    internal static string WithDecision(string body, string entry)
    {
        var lines = body.Split('\n').ToList();
        var fenced = FencedLines(lines);
        var heading = Enumerable.Range(0, lines.Count).FirstOrDefault(i => !fenced[i] && lines[i].Trim() == DecisionsHeading, -1);
        if (heading < 0)
            return (body.Trim().Length == 0 ? string.Empty : body.TrimEnd('\n') + "\n\n") + DecisionsHeading + "\n\n" + entry;
        var end = Enumerable.Range(heading + 1, lines.Count - heading - 1).FirstOrDefault(i => !fenced[i] && lines[i].StartsWith('#'), -1);
        if (end < 0) end = lines.Count;
        var last = end - 1;
        while (last > heading && lines[last].Trim().Length == 0) last--;
        if (last == heading) lines.InsertRange(last + 1, ["", entry]);
        else if (!fenced[last] && lines[last].StartsWith("- ", StringComparison.Ordinal)) lines.Insert(last + 1, entry);
        else lines.InsertRange(last + 1, ["", entry]);
        return string.Join("\n", lines);
    }

    // A line is fenced when it opens, sits inside or closes a ``` or ~~~ block.
    private static bool[] FencedLines(List<string> lines)
    {
        var fenced = new bool[lines.Count];
        char fence = '\0';
        var length = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var text = lines[i].TrimStart();
            var marker = text.Length > 0 && text[0] is '`' or '~' ? text[0] : '\0';
            var run = marker == '\0' ? 0 : text.TakeWhile(c => c == marker).Count();
            if (fence == '\0')
            {
                if (run >= 3) { fence = marker; length = run; fenced[i] = true; }
                continue;
            }
            fenced[i] = true;
            if (marker == fence && run >= length && text.Skip(run).All(char.IsWhiteSpace)) fence = '\0';
        }
        return fenced;
    }

    private static Refusal WithAddSectionHint(Refusal refusal) => refusal.Code != RefusalCodes.GdrNotFound ? refusal :
        new Refusal(refusal.Code, refusal.Reason, refusal.Message +
            " Only sections in the Baseline or added earlier in this Draft can be edited. Add a new section with guide add (give its body with --from-file) in the same Draft; a section added in another Draft can be edited only after that Draft is applied and a Baseline is captured with baseline capture.", refusal.Facts);

    // Base is what edits are made against: the Baseline section, or a Draft-added one as its add alone creates it.
    internal sealed record ResolvedSection(GdrShowResponse Base, GdrShowResponse? Current, IReadOnlyList<OperationEnvelope> Operations);

    // A section the target Draft adds is found first, then the Baseline.
    internal static CommandOutcome<ResolvedSection> Resolve(string projectPath, string id, string? draft)
    {
        var named = string.IsNullOrWhiteSpace(draft) ? null : draft.Trim();
        var current = GdrQuery.ShowWithOperations(new GdrShowRequest(projectPath, id, AsOf: named ?? PendingChanges.DraftName));
        if (current.Succeeded && current.Value!.StagedBase is { } added)
            return CommandOutcome<ResolvedSection>.Success(new ResolvedSection(added, current.Value.Section, current.Value.Operations));
        var shown = GdrQuery.ShowWhole(new GdrShowRequest(projectPath, id));
        if (!shown.Succeeded) return CommandOutcome<ResolvedSection>.Refused(WithAddSectionHint(shown.Refusal!));
        if (!current.Succeeded && (named is not null || current.Refusal!.Code != "draft.not-found"))
            return CommandOutcome<ResolvedSection>.Refused(current.Refusal!);
        return CommandOutcome<ResolvedSection>.Success(new ResolvedSection(shown.Value!,
            current.Succeeded ? current.Value!.Section : null, current.Succeeded ? current.Value!.Operations : []));
    }

    private static CommandOutcome<GdrEditResponse> WithWordingWarnings(CommandOutcome<GdrEditResponse> outcome, IReadOnlyList<GuideWordingHit> hits) =>
        outcome.Succeeded && GuideWordingRefusal.WarningLines(hits) is { Count: > 0 } lines
            ? CommandOutcome<GdrEditResponse>.Success(outcome.Value! with { Warnings = [.. outcome.Value.Warnings, .. lines] })
            : outcome;

    private static CommandOutcome<GdrEditResponse> Stage(string projectPath, GdrShowResponse shown, string markdown, string? draft,
        GdrShowResponse? staged, Actor actor, bool wordingChecked = false, IReadOnlyList<OperationEnvelope>? existingOperations = null)
    {
        var read = GdrMarkdownImport.Read(shown, Path.GetFileNameWithoutExtension(projectPath), markdown, staged);
        if (read.HasErrors)
            return CommandOutcome<GdrEditResponse>.Refused(new Refusal(RefusalCodes.GdrMarkdownInvalid, FailureReason.InvalidArgument,
                "The Markdown cannot be read, so nothing was staged: " + string.Join(" ", read.Errors) +
                (read.Errors.Any(error => error.Contains("code block", StringComparison.OrdinalIgnoreCase))
                    ? " Only motif-query, motif-claim and motif-show blocks may be fenced; other code blocks are not kept in a Guide."
                    : "")));
        var draftName = string.IsNullOrWhiteSpace(draft) ? null : draft.Trim();
        var stylesCreated = new List<string>();
        var result = ProposalCommands.StageGdrMarkdown(projectPath, read.Edits!, actor, draftName, stylesCreated, wordingChecked);
        if (!result.Succeeded) return CommandOutcome<GdrEditResponse>.Refused(result.Refusal!);
        var warnings = new List<string>(read.Warnings);
        try { warnings.AddRange(ProposalCommands.GuideLinkWarningsForEdits(projectPath, [(shown, read.Edits!)], existingOperations ?? [])); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            warnings.Add($"Grammar Guide links were not checked against the project: {exception.Message}");
        }
        var response = result.Value!.LastOrDefault();
        return CommandOutcome<GdrEditResponse>.Success(new GdrEditResponse(response?.DraftName ?? draftName ?? PendingChanges.DraftName,
            shown.Record.Id, shown.Record.Abbreviation, read.ChangedFields, result.Value!.Sum(item => item.Operations.Count), warnings) { StylesCreated = stylesCreated.ToArray() });
    }
}
