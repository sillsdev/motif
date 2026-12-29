using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Decisions;
using SIL.Motif.Commands.Records;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.HandAnalysis;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Scripture;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>
/// Records and withdraws corpus word type dispositions as decision paragraphs in the FieldWorks project's Decisions
/// Text via a Draft and Apply, and reads them back from the saved project.
/// </summary>
public static class WordTypeDispositionCommands
{
    /// <summary>The longest form, in characters.</summary>
    public const int MaxFormLength = 256;

    /// <summary>The longest evidence or reason, in characters.</summary>
    public const int MaxTextLength = 2000;

    /// <summary>The most dispositions on a page.</summary>
    public const int MaxLimit = 200;

    /// <summary>The default Source name for decisions that belong to no Source (<c>Motif · Decisions · project</c>).</summary>
    public const string DefaultSource = "project";

    private const int ContradictionsNamed = 10;
    private const string WordWide = "word-wide";

    private sealed record PlannedEntry(int Row, string Form, string Key, DispositionCategory Category, string Wire,
        string? Intended, string Evidence);

    /// <summary>Stages each form's disposition into the named Draft. Every form is staged or none is.</summary>
    public static CommandOutcome<DisposeFormsResponse> Record(DisposeWordFormsRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (string.IsNullOrWhiteSpace(request.DraftName))
            return Invalid<DisposeFormsResponse>("Name the Draft with --draft <name>.");
        if (CleanForms(request.Forms, out var forms) is { } formProblem) return Invalid<DisposeFormsResponse>(formProblem);
        if (!DispositionCategories.TryParse(request.Category?.Trim(), out var category))
            return Invalid<DisposeFormsResponse>(
                $"The category must be one of: {string.Join(", ", DispositionCategories.Names)}.");
        var evidence = request.Evidence?.Trim();
        if (string.IsNullOrEmpty(evidence))
            return Invalid<DisposeFormsResponse>("A disposition needs evidence: say what you saw that makes this the disposition.");
        if (evidence.Length > MaxTextLength)
            return Invalid<DisposeFormsResponse>($"The evidence can be at most {MaxTextLength} characters.");
        var intended = request.Intended?.Trim();
        if (category == DispositionCategory.Misspelling)
        {
            if (string.IsNullOrEmpty(intended))
                return Invalid<DisposeFormsResponse>("A misspelling names the word it was meant to be: give --intended <form>.");
            if (CleanIntended(intended) is { } intendedProblem) return Invalid<DisposeFormsResponse>("The intended form: " + intendedProblem);
            if (forms.Any(form => WordTypeKey.Of(form) == WordTypeKey.Of(intended)))
                return Invalid<DisposeFormsResponse>("A misspelling cannot be its own intended form.");
        }
        else if (intended is { Length: > 0 })
            return Invalid<DisposeFormsResponse>("Only a misspelling names an intended form.");
        else intended = null;

        var wire = DispositionCategories.Wire(category);
        var entries = new List<PlannedEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var form in forms)
        {
            var key = WordTypeKey.Of(form);
            if (seen.Add(key)) entries.Add(new(entries.Count + 1, form, key, category, wire, intended, evidence));
        }
        var byAgent = IsAgent(request.RecordedBy, actor);
        var recordedBy = byAgent ? ProjectDispositions.AgentName : ProjectDispositions.PersonName;
        var source = NormalizeSource(request.Source);
        var when = DateTimeOffset.UtcNow;

        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            var applied = new AppliedParagraphs(AppliedParagraphs.ReadFrom(database));
            var results = new List<DisposeFormResult>();
            Refusal? refusal = null;
            var operations = 0;
            var staged = ComposeIntoDraft(database, project, request.DraftName, request.FwDataPath, source,
                actor, unsaved: false, (cache, scratch) =>
                {
                    if (SourceRefusal(cache, source) is { } badSource)
                    {
                        refusal = badSource;
                        return [];
                    }
                    var standing = ProjectDispositions.Read(cache);
                    var contradictions = new List<(string Form, ProjectDisposition Standing)>();
                    var personHeld = new List<(string Form, ProjectDisposition Standing)>();
                    var decisions = new List<MotifDecision>();
                    var pending = new List<DisposeFormResult>();
                    foreach (var entry in entries)
                    {
                        standing.TryGetValue(entry.Key, out var held);
                        if (held is not null && held.Category == entry.Wire && SameIntended(held.Intended, entry.Intended))
                        {
                            var merged = MergeEvidence(held.Evidence, entry.Evidence, out var added);
                            if (added && byAgent && !held.ByAgent)
                            {
                                personHeld.Add((entry.Form, held));
                                continue;
                            }
                            var shown = held.ToWire() with { Evidence = merged };
                            pending.Add(new(entry.Form, entry.Key, added ? "evidence-added" : "already-recorded", shown));
                            if (added)
                                decisions.Add(Decision(entry.Category, entry.Form, entry.Intended, merged, byAgent, when, source));
                            continue;
                        }
                        if (held is not null && byAgent && !held.ByAgent)
                        {
                            personHeld.Add((entry.Form, held));
                            continue;
                        }
                        if (held is not null && !request.Replace)
                        {
                            contradictions.Add((entry.Form, held));
                            continue;
                        }
                        var status = held is null ? "recorded" : "replaced";
                        var shownNew = new WordTypeDisposition(entry.Key, entry.Form, entry.Wire, entry.Evidence,
                            entry.Intended?.Normalize(System.Text.NormalizationForm.FormD), recordedBy,
                            DecisionStanding.Time(when));
                        pending.Add(new(entry.Form, entry.Key, status, shownNew));
                        decisions.Add(Decision(entry.Category, entry.Form, entry.Intended, entry.Evidence, byAgent, when, source));
                    }
                    if (personHeld.Count > 0)
                    {
                        refusal = PersonDecidedRefusal(personHeld, "change");
                        return [];
                    }
                    if (contradictions.Count > 0)
                    {
                        refusal = Contradicted(contradictions);
                        return [];
                    }
                    results.AddRange(pending);
                    if (decisions.Count == 0) return [];
                    var plan = MotifDecisionComposer.Build(cache, scratch, new MotifDecisionIntent(source,
                        DefaultVernWs(cache), decisions, WrittenBefore: applied.Written, NotesBefore: applied.Notes));
                    if (plan.OutsideGenre is { } outside)
                    {
                        refusal = OutsideGenreRefusal(outside);
                        return [];
                    }
                    operations = plan.Operations.Count;
                    return plan.Operations;
                });
            if (!staged.Succeeded || refusal is not null)
                return CommandOutcome<DisposeFormsResponse>.Refused(refusal ?? staged.Refusal!);
            return CommandOutcome<DisposeFormsResponse>.Success(new(results,
                results.Count(r => r.Result == "recorded"),
                results.Count(r => r.Result == "replaced"),
                results.Count(r => r.Result is "already-recorded" or "evidence-added"),
                operations > 0 ? request.DraftName : null, operations));
        });
    }

    /// <summary>
    /// Stages the word types in a file into the named Draft: a result for every row, and valid rows are staged even when
    /// others contradict or are invalid. A dry run reports the same results and stages nothing.
    /// </summary>
    public static CommandOutcome<DisposeFromFileResponse> RecordFromFile(DisposeFromFileRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (string.IsNullOrWhiteSpace(request.FilePath)) return Invalid<DisposeFromFileResponse>("Name the file with --from-file <path>.");
        if (ReadFileGuard.Check(request.FilePath, request.FwDataPath, actor, argument: "file_path") is { } confined)
            return CommandOutcome<DisposeFromFileResponse>.Refused(confined);
        if (!request.DryRun && string.IsNullOrWhiteSpace(request.DraftName))
            return Invalid<DisposeFromFileResponse>("Name the Draft with --draft <name>, or add --dry-run to report without staging.");
        var inputFormat = request.InputFormat?.Trim();
        if (inputFormat is { Length: > 0 } && !DispositionFileReader.Formats.Contains(inputFormat))
            return Invalid<DisposeFromFileResponse>($"The file format must be one of: {string.Join(", ", DispositionFileReader.Formats)}.");
        var (file, problem, tooLarge) = DispositionFileReader.Read(request.FilePath, string.IsNullOrEmpty(inputFormat) ? null : inputFormat);
        if (tooLarge)
            return CommandOutcome<DisposeFromFileResponse>.Refused(new Refusal(RefusalCodes.DispositionFileTooLarge, FailureReason.InvalidArgument, problem!));
        if (file is null) return Invalid<DisposeFromFileResponse>(problem!);
        if (file.Rows.Count == 0)
            return Invalid<DisposeFromFileResponse>($"The file holds no rows to record ({file.Skipped} {file.Format} rows were not dispositions).");

        var entries = new List<PlannedEntry>(file.Rows.Count);
        var parseRefusals = new List<DisposeRowRefusal>();
        foreach (var row in file.Rows)
        {
            var (entry, why) = CheckRow(row);
            if (entry is not null) entries.Add(entry);
            else parseRefusals.Add(new(row.Row, row.Form, RefusalCodes.DispositionInvalid, why!));
        }

        var byAgent = IsAgent(request.RecordedBy, actor);
        var source = NormalizeSource(request.Source);
        var when = DateTimeOffset.UtcNow;

        CommandOutcome<DisposeFromFileResponse> Run(MotifDatabase? database, ProjectLocator project)
        {
            var applied = database is null
                ? new AppliedParagraphs(new Dictionary<CanonicalId, AppliedParagraph>(CanonicalId.ByGuid))
                : new AppliedParagraphs(AppliedParagraphs.ReadFrom(database));
            var refusals = new List<DisposeRowRefusal>(parseRefusals);
            var results = new List<DisposeRowResult>();
            int added = 0, replaced = 0, unchanged = 0, extended = 0, operations = 0;
            Refusal? refusal = null;
            var draft = request.DryRun ? "" : request.DraftName!;
            var staged = ComposeIntoDraft(database, project, draft, request.FwDataPath, source, actor,
                request.DryRun, (cache, scratch) =>
                {
                    if (SourceRefusal(cache, source) is { } badSource)
                    {
                        refusal = badSource;
                        return [];
                    }
                    var standing = ProjectDispositions.Read(cache);
                    var seen = new Dictionary<string, (string Category, string? Intended)>(StringComparer.Ordinal);
                    var decisions = new List<MotifDecision>();
                    foreach (var entry in entries)
                    {
                        var intended = entry.Intended?.Normalize(System.Text.NormalizationForm.FormD);
                        if (seen.TryGetValue(entry.Key, out var first))
                        {
                            if (first.Category == entry.Wire && SameIntended(first.Intended, intended))
                            {
                                unchanged++;
                                results.Add(new(entry.Row, entry.Form, entry.Key, entry.Wire, intended, "unchanged", "already recorded"));
                            }
                            else
                            {
                                var message = $"{entry.Form} appears again with another category or intended form than an earlier row.";
                                refusals.Add(new(entry.Row, entry.Form, RefusalCodes.DispositionInvalid, message));
                                results.Add(new(entry.Row, entry.Form, entry.Key, entry.Wire, intended, "skipped", message));
                            }
                            continue;
                        }
                        seen[entry.Key] = (entry.Wire, intended);
                        standing.TryGetValue(entry.Key, out var held);
                        if (held is not null && held.Category == entry.Wire && SameIntended(held.Intended, intended))
                        {
                            var merged = MergeEvidence(held.Evidence, entry.Evidence, out var grew);
                            if (grew && byAgent && !held.ByAgent)
                            {
                                var message = $"{entry.Form} was decided by a person as {held.Category}; only a person may change it.";
                                refusals.Add(new(entry.Row, entry.Form, RefusalCodes.DispositionContradiction, message));
                                results.Add(new(entry.Row, entry.Form, entry.Key, entry.Wire, intended, "contradicts", message));
                                continue;
                            }
                            unchanged++;
                            if (grew)
                            {
                                extended++;
                                decisions.Add(Decision(entry.Category, entry.Form, entry.Intended, merged, byAgent, when, source));
                                results.Add(new(entry.Row, entry.Form, entry.Key, entry.Wire, intended, "unchanged",
                                    "already recorded; evidence added"));
                            }
                            else
                                results.Add(new(entry.Row, entry.Form, entry.Key, entry.Wire, intended, "unchanged",
                                    "already recorded"));
                            continue;
                        }
                        if (held is not null && byAgent && !held.ByAgent)
                        {
                            var message = $"{entry.Form} was decided by a person as {held.Category}; only a person may change it.";
                            refusals.Add(new(entry.Row, entry.Form, RefusalCodes.DispositionContradiction, message));
                            results.Add(new(entry.Row, entry.Form, entry.Key, entry.Wire, intended, "contradicts", message));
                            continue;
                        }
                        if (held is not null && !request.Replace)
                        {
                            var message = $"{entry.Form} is already {held.Category}" +
                                (held.Intended is null ? "" : $" (intended {held.Intended})") + "; add --replace to end it.";
                            refusals.Add(new(entry.Row, entry.Form, RefusalCodes.DispositionContradiction, message));
                            results.Add(new(entry.Row, entry.Form, entry.Key, entry.Wire, intended, "contradicts", message));
                            continue;
                        }
                        if (held is null) added++;
                        else replaced++;
                        decisions.Add(Decision(entry.Category, entry.Form, entry.Intended, entry.Evidence, byAgent, when, source));
                        results.Add(new(entry.Row, entry.Form, entry.Key, entry.Wire, intended, "recorded",
                            held is null ? null : $"replaced {held.Category}"));
                    }
                    if (decisions.Count == 0) return [];
                    var plan = MotifDecisionComposer.Build(cache, scratch, new MotifDecisionIntent(source,
                        DefaultVernWs(cache), decisions, WrittenBefore: applied.Written, NotesBefore: applied.Notes));
                    if (plan.OutsideGenre is { } outside)
                    {
                        refusal = OutsideGenreRefusal(outside);
                        return [];
                    }
                    operations = plan.Operations.Count;
                    return plan.Operations;
                });
            if (!staged.Succeeded || refusal is not null)
                return CommandOutcome<DisposeFromFileResponse>.Refused(refusal ?? staged.Refusal!);

            refusals.Sort((a, b) => a.Row.CompareTo(b.Row));
            if (request.AllRows)
            {
                foreach (var parsed in parseRefusals)
                    results.Add(new(parsed.Row, parsed.Form, WordTypeKey.Of(parsed.Form), "", null, "skipped", parsed.Message));
                results.Sort((a, b) => a.Row.CompareTo(b.Row));
            }
            var truncated = file.Rows.Count(row => row.Truncated);
            var written = operations > 0 && !request.DryRun;
            return CommandOutcome<DisposeFromFileResponse>.Success(new(file.Format, file.Rows.Count, added, replaced,
                unchanged, extended, refusals.Count, file.Skipped, truncated, request.DryRun, written, refusals,
                request.AllRows ? results : [], written ? request.DraftName : null, operations));
        }

        if (request.DryRun)
        {
            var sentinel = new DisposeFromFileResponse("", 0, 0, 0, 0, 0, 0, 0, 0, true, false, [], []);
            var read = ProjectStoreCommand.ReadExisting(request.FwDataPath,
                CommandOutcome<DisposeFromFileResponse>.Success(sentinel), Run);
            return read.Succeeded && ReferenceEquals(read.Value, sentinel)
                ? ProjectStoreCommand.RunOperation(request.FwDataPath,
                    () => Run(null, ProjectStoreCommand.Locate(request.FwDataPath)))
                : read;
        }
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, Run);
    }

    /// <summary>Stages word-level withdrawal paragraphs into the named Draft. Earlier rows stay in the type's history.</summary>
    public static CommandOutcome<UndisposeFormsResponse> Clear(UndisposeWordFormsRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (string.IsNullOrWhiteSpace(request.DraftName))
            return Invalid<UndisposeFormsResponse>("Name the Draft with --draft <name>.");
        if (CleanForms(request.Forms, out var forms) is { } formProblem) return Invalid<UndisposeFormsResponse>(formProblem);
        var reason = request.Reason?.Trim();
        if (reason is { Length: > MaxTextLength })
            return Invalid<UndisposeFormsResponse>($"The reason can be at most {MaxTextLength} characters.");
        var cleanReason = string.IsNullOrEmpty(reason) ? null : reason;
        var byAgent = IsAgent(request.RecordedBy, actor);
        var source = NormalizeSource(request.Source);
        var when = DateTimeOffset.UtcNow;

        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            var applied = new AppliedParagraphs(AppliedParagraphs.ReadFrom(database));
            var results = new List<UndisposeFormResult>();
            Refusal? refusal = null;
            var operations = 0;
            var staged = ComposeIntoDraft(database, project, request.DraftName, request.FwDataPath, source,
                actor, unsaved: false, (cache, scratch) =>
                {
                    if (SourceRefusal(cache, source) is { } badSource)
                    {
                        refusal = badSource;
                        return [];
                    }
                    var standing = ProjectDispositions.Read(cache);
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    var decisions = new List<MotifDecision>();
                    var personHeld = new List<(string Form, ProjectDisposition Standing)>();
                    foreach (var form in forms)
                    {
                        var key = WordTypeKey.Of(form);
                        if (!seen.Add(key)) continue;
                        if (standing.TryGetValue(key, out var held))
                        {
                            if (byAgent && !held.ByAgent)
                            {
                                personHeld.Add((form, held));
                                continue;
                            }
                            decisions.Add(new MotifDecision(DecisionKey(MotifTags.SlugOf(MotifTagKind.Withdrawn), form,
                                null, byAgent, when, cleanReason),
                                form, MotifTagKind.Withdrawn, byAgent, when, Reason: cleanReason, Source: source));
                            results.Add(new(form, key, "cleared", held.ToWire()));
                        }
                        else
                            results.Add(new(form, key, "not-recorded", null));
                    }
                    if (personHeld.Count > 0)
                    {
                        refusal = PersonDecidedRefusal(personHeld, "withdraw");
                        return [];
                    }
                    if (decisions.Count == 0) return [];
                    var plan = MotifDecisionComposer.Build(cache, scratch, new MotifDecisionIntent(source,
                        DefaultVernWs(cache), decisions, WrittenBefore: applied.Written, NotesBefore: applied.Notes));
                    if (plan.OutsideGenre is { } outside)
                    {
                        refusal = OutsideGenreRefusal(outside);
                        return [];
                    }
                    operations = plan.Operations.Count;
                    return plan.Operations;
                });
            if (!staged.Succeeded || refusal is not null)
                return CommandOutcome<UndisposeFormsResponse>.Refused(refusal ?? staged.Refusal!);
            return CommandOutcome<UndisposeFormsResponse>.Success(new(results,
                results.Count(r => r.Result == "cleared"), results.Count(r => r.Result == "not-recorded"),
                operations > 0 ? request.DraftName : null, operations));
        });
    }

    /// <summary>One word type's standing disposition and its history, read from the saved project.</summary>
    public static CommandOutcome<ShowDispositionResponse> Show(ShowDispositionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var form = request.Form?.Trim() ?? "";
        if (CleanForm(form) is { } problem) return Invalid<ShowDispositionResponse>(problem);
        var key = WordTypeKey.Of(form);
        var set = ReadSavedDispositions(request.FwDataPath, withHistory: true);
        var current = set.Standing.GetValueOrDefault(key)?.ToWire();
        var history = set.History.GetValueOrDefault(key) ?? [];
        return CommandOutcome<ShowDispositionResponse>.Success(new(form, key, current, history, WordWide));
    }

    /// <summary>A page of standing dispositions in word type key order, read from the saved project.</summary>
    public static CommandOutcome<ListDispositionsResponse> List(ListDispositionsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        string? wire = null;
        if (!string.IsNullOrWhiteSpace(request.Category))
        {
            if (!DispositionCategories.TryParse(request.Category.Trim(), out var parsed))
                return Invalid<ListDispositionsResponse>(
                    $"The category must be one of: {string.Join(", ", DispositionCategories.Names)}; leave it out for all.");
            wire = DispositionCategories.Wire(parsed);
        }
        if (request.Limit is < 1 or > MaxLimit)
            return Invalid<ListDispositionsResponse>($"The limit must be from 1 to {MaxLimit}.");
        var offset = request.CursorOffset();
        if (offset < 0)
            return CommandOutcome<ListDispositionsResponse>.Refused(new Refusal(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument,
                "The cursor must be the nextCursor a previous page returned."));

        var standing = ReadSavedDispositions(request.FwDataPath, withHistory: false).Standing;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in standing.Values)
            counts[item.Category] = counts.GetValueOrDefault(item.Category) + 1;
        var byCategory = DispositionCategories.All
            .Select(DispositionCategories.Wire)
            .Select(name => new DispositionCategoryCount(name, counts.GetValueOrDefault(name)))
            .ToArray();

        var ordered = (wire is null
            ? standing.Values.OrderBy(item => item.Key, StringComparer.Ordinal)
            : standing.Values.Where(item => item.Category == wire)
                .OrderBy(item => item.Category, StringComparer.Ordinal)
                .ThenBy(item => item.Key, StringComparer.Ordinal)).ToArray();
        var total = ordered.Length;
        var window = ordered.Skip(offset).Take(request.Limit ?? MaxLimit).Select(item => item.ToWire()).ToArray();
        ListDispositionsResponse Cut(int rows)
        {
            var page = window.Take(rows).ToArray();
            return new ListDispositionsResponse(page, total, wire, byCategory,
                ResultPaging.NextCursor(offset, page.Length, total));
        }
        return CommandOutcome<ListDispositionsResponse>.Success(request.Limit is { } rows ? Cut(rows) : ReadBudget.Fit(MaxLimit, Cut));
    }

    private static ProjectDispositionSet ReadSavedDispositions(string fwDataPath, bool withHistory)
    {
        var located = ProjectStoreCommand.Locate(fwDataPath);
        var baseline = ProjectStoreCommand.ReadExisting(fwDataPath, CommandOutcome<BaselineRecord?>.Success(null),
            (database, loc) => CommandOutcome<BaselineRecord?>.Success(
                new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(loc)))).Value;
        var liveTicks = File.Exists(located.FullFwDataPath) ? File.GetLastWriteTimeUtc(located.FullFwDataPath).Ticks : 0L;
        return ProjectReadCache.ReadCurrent(located, baseline, liveTicks,
            (cache, _) => withHistory ? ProjectDispositions.ReadWithHistory(cache)
                : new ProjectDispositionSet(ProjectDispositions.Read(cache),
                    new Dictionary<string, IReadOnlyList<EndedWordTypeDisposition>>()));
    }

    private static CommandOutcome<ComposedOperationsResponse[]> ComposeIntoDraft(MotifDatabase? database,
        ProjectLocator project, string draftName, string projectPath, string source, Actor actor, bool unsaved,
        Func<LcmCache, LcmCache, IReadOnlyList<OperationEnvelope>> build)
    {
        using var spare = new ComposingScratch(projectPath);
        var authored = JsonSerializer.SerializeToElement(new { source });
        ProposalCommands.ComposeStep[] steps =
        [
            new(null, ComposerVerbNames.WordDecisionComposer, (cache, _) =>
                (authored, spare.After([], scratch => build(cache, scratch))), Authored: authored),
            new(null, "Validate", (_, _) => (JsonSerializer.SerializeToElement(new { }), [])),
        ];
        return ProposalCommands.ComposeStepsIntoDraft(database, project, draftName, steps, actor, unsaved: unsaved);
    }

    private static Refusal? SourceRefusal(LcmCache cache, string source)
    {
        if (source == DefaultSource) return null;
        var listed = SourceList.Read(cache).Any(item => item.Id == source && item.Status != SourceStatus.Removed);
        return listed ? null : new Refusal(RefusalCodes.SourceNotFound, FailureReason.NotFound,
            $"'{source}' is not a Source in this project's list. Leave --source out to use '{DefaultSource}'.");
    }

    private static Refusal OutsideGenreRefusal(Contract.Ids.CanonicalId text) =>
        new(RefusalCodes.TextMotifGenreMissing, FailureReason.Refused,
            $"Decisions Text {text.Value} is no longer in the Genre \"{MotifGenre.Name}\", so nothing was staged. " +
            $"Restore it with the operation {LangProjectTextsGenreOperationKinds.Restore} on that Text, or in FieldWorks.");

    private static MotifDecision Decision(DispositionCategory category, string form, string? intended, string evidence,
        bool byAgent, DateTimeOffset when, string source)
    {
        var kind = TagOf(category);
        return new MotifDecision(DecisionKey(MotifTags.SlugOf(kind), form, intended, byAgent, when, evidence),
            form, kind, byAgent, when, IntendedForm: intended, Reason: evidence, Source: source);
    }

    private static MotifTagKind TagOf(DispositionCategory category) => category switch
    {
        DispositionCategory.OtherLanguage => MotifTagKind.ForeignWord,
        DispositionCategory.Abbreviation => MotifTagKind.Abbreviation,
        DispositionCategory.Numeral => MotifTagKind.Numeral,
        DispositionCategory.NonWord => MotifTagKind.NonWord,
        DispositionCategory.Misspelling => MotifTagKind.Misspelled,
        _ => throw new ArgumentOutOfRangeException(nameof(category)),
    };

    private static string DecisionKey(string slug, string form, string? intended, bool byAgent, DateTimeOffset when,
        string? evidence) =>
        "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[]
        {
            slug, WordTypeKey.Of(form), intended is null ? null : WordTypeKey.Of(intended),
            byAgent ? "agent" : "person", DecisionStanding.Time(when), evidence,
        })))).ToLowerInvariant();

    private static string MergeEvidence(string standing, string incoming, out bool added)
    {
        if (standing.Contains(incoming, StringComparison.Ordinal))
        {
            added = false;
            return standing;
        }
        added = true;
        var text = standing + " | " + incoming;
        return text.Length > MaxTextLength ? text[..(MaxTextLength - 3)] + "..." : text;
    }

    private static string DefaultVernWs(LcmCache cache) =>
        cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;

    private static string NormalizeSource(string? source) =>
        string.IsNullOrWhiteSpace(source) ? DefaultSource : source.Trim();

    private static bool IsAgent(string? recordedBy, Actor? actor) =>
        actor?.IsAgent == true ||
        string.Equals(recordedBy?.Trim(), CorpusWordOpinionAgents.Assistant, StringComparison.Ordinal) ||
        string.Equals(recordedBy?.Trim(), AnswerAuthors.Assistant, StringComparison.Ordinal);

    private static bool SameIntended(string? stored, string? incoming) =>
        string.Equals(stored is null ? null : WordTypeKey.Of(stored),
            incoming is null ? null : WordTypeKey.Of(incoming), StringComparison.Ordinal);

    private static (PlannedEntry? Entry, string? Why) CheckRow(RawDispositionRow row)
    {
        if (row.Problem is not null) return (null, row.Problem);
        var form = row.Form.Trim();
        if (CleanForm(form) is { } formProblem) return (null, formProblem);
        if (!DispositionCategories.TryParse(row.Category?.Trim(), out var category))
            return (null, $"The category '{row.Category?.Trim()}' must be one of: {string.Join(", ", DispositionCategories.Names)}.");
        var evidence = row.Evidence?.Trim();
        if (string.IsNullOrEmpty(evidence)) return (null, "A disposition needs evidence.");
        if (evidence.Length > MaxTextLength) return (null, $"The evidence can be at most {MaxTextLength} characters.");
        var key = WordTypeKey.Of(form);
        var intended = row.Intended?.Trim();
        if (category == DispositionCategory.Misspelling)
        {
            if (string.IsNullOrEmpty(intended)) return (null, "A misspelling needs the intended form.");
            if (CleanIntended(intended) is { } intendedProblem) return (null, "The intended form: " + intendedProblem);
            if (WordTypeKey.Of(intended) == key) return (null, "A misspelling cannot be its own intended form.");
        }
        else if (intended is { Length: > 0 }) return (null, "Only a misspelling names an intended form.");
        else intended = null;
        return (new(row.Row, form, key, category, DispositionCategories.Wire(category), intended, evidence), null);
    }

    private static string? CleanForms(IReadOnlyList<string>? given, out List<string> forms)
    {
        forms = [];
        if (given is null || given.Count == 0) return "Name at least one word form.";
        foreach (var raw in given)
        {
            var form = raw?.Trim() ?? "";
            if (CleanForm(form) is { } problem) return problem;
            forms.Add(form);
        }
        return null;
    }

    private static string? CleanForm(string form) =>
        form.Length == 0 ? "A word form cannot be empty."
        : form.Length > MaxFormLength ? $"A word form can be at most {MaxFormLength} characters: '{form[..20]}...'."
        : form.Any(char.IsWhiteSpace) ? $"A word form is one word with no spaces: '{form}'."
        : null;

    private static string? CleanIntended(string intended) =>
        intended.Length == 0 ? "An intended form cannot be empty."
        : intended.Length > MaxFormLength ? $"An intended form can be at most {MaxFormLength} characters: '{intended[..20]}...'."
        : intended.Contains(';') ? $"An intended form is one reading, not a list ('{intended}'): pick one candidate."
        : intended.Any(char.IsControl) ? $"An intended form has no tabs or line breaks: '{intended}'."
        : null;

    private static Refusal PersonDecidedRefusal(IReadOnlyList<(string Form, ProjectDisposition Standing)> held,
        string action)
    {
        var named = string.Join("; ", held.Take(ContradictionsNamed).Select(c =>
            $"{c.Form} is {c.Standing.Category}" + (c.Standing.Intended is null ? "" : $" (intended {c.Standing.Intended})")));
        var more = held.Count > ContradictionsNamed ? $"; and {held.Count - ContradictionsNamed} more" : "";
        return new Refusal(RefusalCodes.DispositionContradiction, FailureReason.Refused,
            $"{held.Count} word type(s) were decided by a person, so an agent cannot {action} them and nothing was staged: {named}{more}. " +
            "Ask a person to run this command without --autonomous.",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["contradictions"] = held.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
    }

    private static Refusal Contradicted(IReadOnlyList<(string Form, ProjectDisposition Standing)> contradictions)
    {
        var named = string.Join("; ", contradictions.Take(ContradictionsNamed).Select(c =>
            $"{c.Form} is already {c.Standing.Category}" + (c.Standing.Intended is null ? "" : $" (intended {c.Standing.Intended})")));
        var more = contradictions.Count > ContradictionsNamed ? $"; and {contradictions.Count - ContradictionsNamed} more" : "";
        return new Refusal(RefusalCodes.DispositionContradiction, FailureReason.Refused,
            $"{contradictions.Count} word type(s) already stand with another disposition, so nothing was staged: {named}{more}. " +
            "Add --replace to end those and record this one, or run undispose first.",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["contradictions"] = contradictions.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
    }

    private static CommandOutcome<T> Invalid<T>(string message) where T : class =>
        CommandOutcome<T>.Refused(new Refusal(RefusalCodes.DispositionInvalid, FailureReason.InvalidArgument, message));
}
