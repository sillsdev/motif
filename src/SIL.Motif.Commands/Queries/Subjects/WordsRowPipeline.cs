using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Gdr;

namespace SIL.Motif.Commands.Queries.Subjects;

/// <summary>Shared header assembly, row enrichment, warnings, and stored-analysis joining for <see cref="WordsSubject"/> and <see cref="WordsOutStream"/>.</summary>
internal static class WordsRowPipeline
{
    internal const string PatternColumn = "pattern";

    // Cap positions per analysis on paged reads so one frequent word stays within budget; --out lists all.
    private const int PagePositionCap = 12;

    private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

    internal sealed record ShapeContext(IReadOnlyList<string> Graphemes, IReadOnlyDictionary<char, string[]> Index, SegmentClasses Classes);

    internal static string? SelectedColumns(bool presets, bool withParse, string? plainSelect) =>
        (presets || withParse) && string.IsNullOrWhiteSpace(plainSelect)
            ? string.Join(',', ReadSubjects.Words.DefaultSelect)
            : plainSelect;

    internal static JsonObject BuildAnswer(
        CorpusFormsResponse outcome,
        SubjectQueryRequest request,
        string source,
        bool needsTexts,
        bool examples,
        QueryTexts? textSet,
        JsonObject? examplesHeader,
        IReadOnlyList<string> group,
        bool withParse,
        IReadOnlyList<string>? glossWritingSystems = null,
        bool includeReadingFields = false,
        bool includePattern = false,
        bool includeRows = false)
    {
        var response = ProjectionJson.ToNode(includeRows ? outcome : outcome with { Rows = [] })!.AsObject();
        if (includeRows && response["rows"] is JsonArray engineRows)
            EnrichRows(engineRows, outcome.Rows, glossWritingSystems, includeReadingFields, includePattern);
        if (needsTexts && response["corpus"] is JsonObject corpus)
            corpus["source"] = examples ? "examples" : "texts";
        var header = new JsonObject { ["subject"] = ReadSubjects.Words.Name, ["in"] = source };
        if (textSet is not null) header["texts"] = textSet.Header();
        if (examplesHeader is not null) header["examples"] = examplesHeader;
        if (request.At is not null) header["at"] = request.At;
        if (request.Vs is not null) header["vs"] = request.Vs;
        if (outcome.VsExport is { } vsExport) header["vsExport"] = JsonSerializer.SerializeToNode(vsExport, WebJsonOptions);
        if (request.Signature is not null) header["signature"] = request.Signature;
        if (withParse && outcome.ParseInfo is { } parseHeader) header["parseInfo"] = parseHeader.ToJson();
        if (outcome.ParseLimits is { } parseLimits) header["parseLimits"] = ProjectionJson.ToNode(parseLimits);
        if (outcome.MaxWords is { } maxWordsInfo) header["maxWords"] = ProjectionJson.ToNode(maxWordsInfo);
        var reshaped = WordsAnswer.Reshape(response, group, header);
        if (outcome.SplittingWarnings is { Count: > 0 } splittingWarnings)
            foreach (var warning in splittingWarnings) AddWarning(reshaped, warning);
        else if (outcome.Corpus.Splitting is { } splitting)
            AddWarning(reshaped, splitting);
        return reshaped;
    }

    internal static void EnrichRows(
        JsonArray jsonRows,
        IReadOnlyList<CorpusFormRow> sourceRows,
        IReadOnlyList<string>? glossWritingSystems,
        bool includeReadingFields,
        bool includePattern)
    {
        if (jsonRows.Count != sourceRows.Count) return;
        if (glossWritingSystems is null && !includeReadingFields && !includePattern) return;
        for (var index = 0; index < jsonRows.Count; index++)
            EnrichRow(jsonRows[index]!.AsObject(), sourceRows[index], glossWritingSystems, includeReadingFields, includePattern);
    }

    internal static void EnrichRow(
        JsonObject target,
        CorpusFormRow row,
        IReadOnlyList<string>? glossWritingSystems,
        bool includeReadingFields,
        bool includePattern)
    {
        if (glossWritingSystems is not null)
            target[WordsAnswer.ParsePreset] = row.Parse is { } parse ? ParseJson.Of(parse, glossWritingSystems) : null;
        if (includeReadingFields)
        {
            if (row.Cause is not null) target["cause"] = row.Cause;
            if (row.CauseDetail is not null) target["causeDetail"] = row.CauseDetail;
            if (row.Ambiguity is not null) target["ambiguity"] = row.Ambiguity;
            if (row.AmbiguityIds is not null) target["ambiguityIds"] = JsonSerializer.SerializeToNode(row.AmbiguityIds);
            if (row.MorphSeq is not null) target["morphSeq"] = JsonSerializer.SerializeToNode(row.MorphSeq);
            if (row.Built is not null) target["built"] = row.Built;
            if (row.PartsGloss is not null) target["partsGloss"] = JsonSerializer.SerializeToNode(row.PartsGloss);
            if (row.StubOnly is not null) target["stubOnly"] = row.StubOnly;
            if (row.WholeEntry is not null) target["wholeEntry"] = row.WholeEntry;
            if (row.DictionaryMeaning is not null) target["dictionaryMeaning"] = row.DictionaryMeaning;
        }
        if (includePattern || row.Pattern is not null)
            target[PatternColumn] = new JsonArray([.. GuidePatternRules.Cell(row.Pattern ?? []).Select(id => (JsonNode)id)]);
    }

    internal static JsonObject BuildReshapedRow(
        CorpusFormRow row,
        IReadOnlyList<string>? glossWs,
        ShapeContext? shape,
        Dictionary<string, WhatIfWord>? whatIfByWord,
        bool includePattern)
    {
        var raw = ProjectionJson.ToNode(row)!.AsObject();
        EnrichRow(raw, row, glossWs, includeReadingFields: true, includePattern);
        var mapped = WordsAnswer.ReshapeRow(raw);
        if (shape is not null)
        {
            mapped["shape"] = FormShape.Get(row.Form, shape.Index, "shape", shape.Classes);
            mapped["syllables"] = long.Parse(FormShape.Get(row.Form, shape.Index, "syllables", shape.Classes), System.Globalization.CultureInfo.InvariantCulture);
        }
        if (whatIfByWord is not null)
        {
            if (whatIfByWord.TryGetValue(row.Form, out var estimate))
            {
                mapped["readingsVia"] = estimate.ReadingsVia;
                mapped["readingsOther"] = estimate.ReadingsOther;
                if (estimate.Alternative is { } alt) mapped["alternative"] = new JsonArray([.. alt.Select(item => (JsonNode)item)]);
                mapped["outcome"] = OutcomeOf(estimate, row.ParseState);
            }
            else
            {
                mapped["outcome"] = OutcomeOf(null, row.ParseState);
            }
        }
        return mapped;
    }

    internal static string? OutcomeOf(WhatIfWord? estimate, string? parseState) =>
        estimate is not null
            ? (estimate.Lost ? "lost" : estimate.Reduced ? "reduced" : estimate.MayHaveMore ? "capped" : null)
            : WordsAnswer.FallbackOutcome(parseState);

    internal static ShapeContext? PrepareShape(
        JsonObject answer,
        SubjectQueryRequest request,
        string? selected,
        IReadOnlyList<string> group,
        WordsStore store)
    {
        if (group.Count != 0 || !(WordsAnswer.Names(selected, "shape") || WordsAnswer.Names(selected, "syllables")))
            return null;
        var graphemes = string.IsNullOrWhiteSpace(request.ProjectPath) ? [] : store.Graphemes(request.ProjectPath);
        var classes = string.IsNullOrWhiteSpace(request.ProjectPath) ? SegmentClasses.Empty : store.SegmentClasses(request.ProjectPath);
        if (graphemes.Count == 0)
            AddWarning(answer, FormSegmentation.CodePointWarning(["the words"]));
        return new ShapeContext(graphemes, FormShape.Index(graphemes), classes);
    }

    internal static CommandOutcome<JsonObject> FinalizeMaterialized(
        JsonObject answer,
        CorpusFormsResponse outcome,
        SubjectQueryRequest request,
        IReadOnlyList<string> group,
        string? selected,
        bool withParse,
        bool presets,
        IReadOnlyList<string> chosenPresets,
        DeclaredReadingChanges? declaredChanges,
        WordsStore store,
        ShapeContext? shape,
        int offset,
        int count,
        bool paged)
    {
        if (shape is not null)
            WordsAnswer.AddShape(answer, shape.Graphemes, shape.Classes);
        if (declaredChanges is not null)
            answer["expectations"] = declaredChanges.Judge(ChangedRows(answer), LostReadings(declaredChanges, outcome.Rows));
        var arranged = WordsAnswer.Arrange(answer, group, selected, request.Sort, request.Having, withParse);
        if (!arranged.Succeeded) return arranged;
        if (!presets) return arranged;
        return JoinAnalyses(arranged.Value!, request.ProjectPath!, store, chosenPresets, offset, count, paged);
    }

    internal static IReadOnlyDictionary<string, IReadOnlyList<string>>? LostReadings(
        DeclaredReadingChanges declared,
        IReadOnlyList<CorpusFormRow> rows)
    {
        // Reading every row again is only worth it for a file that names ids.
        if (!declared.NamesIds) return null;
        var selection = rows as CorpusFormSelection;
        var lost = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = selection is not null ? selection.RowWithoutParse(i) : rows[i];
            if (row.Vs?.LostIdentities is { } ids) lost[row.Form] = ids;
        }
        return lost;
    }

    // Every word of the whole read with its change kind, before --select, --sort and the page cut any of it.
    internal static IEnumerable<(string Form, long Tokens, string Kind)> ChangedRows(JsonObject answer) =>
        (answer["rows"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(row => row["changeKind"] is not null && row["form"] is not null)
            .Select(row => (row["form"]!.GetValue<string>(), row["tokens"]?.GetValue<long>() ?? 0, row["changeKind"]!.GetValue<string>()));

    internal static IEnumerable<(string Form, long Tokens, string Kind)> ChangedRows(
        IReadOnlyList<CorpusFormRow> rows,
        CancellationToken cancellationToken = default)
    {
        var selection = rows as CorpusFormSelection;
        for (var i = 0; i < rows.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = selection is not null ? selection.RowWithoutParse(i) : rows[i];
            if (row.Vs?.ChangeKind is { } kind) yield return (row.Form, row.Tokens, kind);
        }
    }

    internal static CommandOutcome<WordsStoredAnalyses> ReadStoredAnalyses(
        string project,
        IReadOnlyList<string> forms,
        IReadOnlyList<string> wanted,
        bool paged,
        WordsStore store)
    {
        var distinct = forms.Distinct(StringComparer.Ordinal).ToList();
        var asksPositions = wanted.Contains(WordsAnswer.PositionsPreset);
        return distinct.Count == 0
            ? CommandOutcome<WordsStoredAnalyses>.Success(new(new Dictionary<string, JsonArray>(), null))
            : store.Analyses(project, distinct, new WordsAnalysesAsk(asksPositions, paged ? PagePositionCap : int.MaxValue));
    }

    internal static void ApplyStoredAnalysesHeader(JsonObject answer, WordsStoredAnalyses value)
    {
        if (value.Note is { } note) answer["analysesNote"] = note;
        if (value.Source is { } source) answer["baseline"] = source.DeepClone();
        if (value.IsStale is { } stale) answer["isStale"] = stale;
    }

    internal static CommandOutcome<JsonObject> JoinAnalyses(
        JsonObject answer,
        string project,
        WordsStore store,
        IReadOnlyList<string> wanted,
        int offset,
        int count,
        bool paged)
    {
        var rows = ((JsonArray)answer["rows"]!).Skip(offset).Take(count).Select(row => row!.AsObject()).ToList();
        var forms = rows.Select(row => row["form"]!.GetValue<string>()).ToList();
        var read = ReadStoredAnalyses(project, forms, wanted, paged, store);
        if (!read.Succeeded) return CommandOutcome<JsonObject>.Refused(read.Refusal!);
        var value = read.Value!;
        var asksAnalyses = wanted.Contains(WordsAnswer.AnalysesPreset);
        var asksPositions = wanted.Contains(WordsAnswer.PositionsPreset);
        foreach (var row in rows)
        {
            var form = row["form"]!.GetValue<string>();
            if (asksAnalyses)
            {
                row[WordsAnswer.AnalysesPreset] = value.ByForm.TryGetValue(form, out var found) ? found.DeepClone() : value.Note is null ? new JsonArray() : null;
                if (value.Standing.TryGetValue(form, out var standing))
                {
                    row["inFieldWorks"] = standing.InFieldWorks;
                    row["wordLink"] = standing.WordLink;
                    row["scriptSpelling"] = standing.ScriptSpelling;
                }
            }
            if (asksPositions)
                row[WordsAnswer.PositionsPreset] = value.Positions.TryGetValue(form, out var spots) ? spots.DeepClone() : value.Note is null ? new JsonArray() : null;
        }
        ApplyStoredAnalysesHeader(answer, value);
        return CommandOutcome<JsonObject>.Success(answer);
    }

    /// <summary>Appends a warning line to <paramref name="answer"/> without overwriting earlier warnings.</summary>
    internal static void AddWarning(JsonObject answer, string warning)
    {
        if (answer["warnings"] is JsonArray existing) existing.Add(warning);
        else answer["warnings"] = new JsonArray(warning);
    }

    /// <summary>Warns when parse columns are requested without <c>--at</c> (skipping <c>parse.state</c> when the source list already carries it).</summary>
    internal static string? MissingAtWarning(SubjectQueryRequest request, string? selected, IReadOnlyList<string> group, CorpusFormsResponse response)
    {
        if (request.At is not null) return null;
        var sort = request.Sort is null ? null : string.Join(',', SubjectEngine.SplitList(request.Sort)
            .Select(item => item.Replace(":desc", "", StringComparison.Ordinal).Replace(":asc", "", StringComparison.Ordinal)));
        var text = string.Join(',', new[] { selected, sort }.Where(part => !string.IsNullOrWhiteSpace(part)));
        var missing = new List<string>();
        if (WordsAnswer.Names(text, CorpusFormsQuery.ReadingsColumn))
            missing.Add(CorpusFormsQuery.ReadingsColumn);
        var wantsParseState = WordsAnswer.Names(text, CorpusFormsQuery.ParseStateColumn) || group.Contains(CorpusFormsQuery.ParseStateColumn);
        if (wantsParseState && !HasSourceParseState(response, group))
            missing.Add(CorpusFormsQuery.ParseStateColumn);
        foreach (var column in SubjectEngine.SplitList(text).Concat(group))
            if (TwinSet.NeedsParse(column) && !missing.Contains(column, StringComparer.Ordinal))
                missing.Add(column);
        if (missing.Count == 0) return null;
        var verb = missing.Count == 1 ? "needs" : "need";
        return $"{string.Join(", ", missing)} {verb} a grammar state: add --at baseline or --at <proposalId> (values are null without --at).";
    }

    private static bool HasSourceParseState(CorpusFormsResponse response, IReadOnlyList<string> group)
    {
        if (group.Count > 0)
        {
            var index = -1;
            for (var i = 0; i < group.Count; i++)
                if (group[i] == CorpusFormsQuery.ParseStateColumn) { index = i; break; }
            return index >= 0 && (response.Groups?.Groups.Any(item => item.Values[index] != CorpusFormsQuery.NoValue) ?? false);
        }
        return response.Rows is CorpusFormSelection selection
            ? selection.HasAnyParseState
            : response.Rows.Any(row => row.ParseState is not null);
    }
}
