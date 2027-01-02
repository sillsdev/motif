using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;

namespace SIL.Motif.Commands.Queries.Subjects;

/// <summary>Streams <c>query words --out</c> directly to disk row by row, avoiding per-row <see cref="JsonNode"/> trees and file-sized string buffers.</summary>
internal static class WordsOutStream
{
    private static readonly JsonWriterOptions LineWriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = false,
    };

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>One top-level output column.</summary>
    private sealed class ColumnSlot(string key, string? singleColumn)
    {
        public string Key { get; } = key;
        public string? SingleColumn { get; } = singleColumn;
        public List<(string Property, string Column)>? Nested { get; set; }
    }

    /// <summary>Writes the matched words in the requested format and returns the receipt answer without materializing all rows.</summary>
    internal static CommandOutcome<JsonObject> Write(
        CorpusFormsResponse outcome,
        SubjectQueryRequest request,
        SubjectOut output,
        int offset,
        string source,
        bool needsTexts,
        bool examples,
        QueryTexts? textSet,
        JsonObject? examplesHeader,
        IReadOnlyList<string> group,
        bool withParse,
        bool presets,
        IReadOnlyList<string> chosenPresets,
        string? plainSelect,
        DeclaredReadingChanges? declaredChanges,
        WordsStore store,
        Actor actor,
        CancellationToken cancellationToken = default)
    {
        var answer = BuildHeader(outcome, request, source, needsTexts, examples, textSet, examplesHeader, group, withParse);
        var selected = (presets || withParse) && string.IsNullOrWhiteSpace(plainSelect)
            ? string.Join(',', ReadSubjects.Words.DefaultSelect)
            : plainSelect;
        var needsShape = group.Count == 0 && (WordsAnswer.Names(selected, "shape") || WordsAnswer.Names(selected, "syllables"));
        IReadOnlyDictionary<char, string[]>? shapeIndex = null;
        SegmentClasses? segmentClasses = null;
        IReadOnlyList<string>? shapeGraphemes = null;
        if (needsShape)
        {
            shapeGraphemes = string.IsNullOrWhiteSpace(request.ProjectPath) ? [] : store.Graphemes(request.ProjectPath);
            segmentClasses = string.IsNullOrWhiteSpace(request.ProjectPath) ? SegmentClasses.Empty : store.SegmentClasses(request.ProjectPath);
            shapeIndex = FormShape.Index(shapeGraphemes);
            if (shapeGraphemes.Count == 0) WordsSubject.AddWarning(answer, FormSegmentation.CodePointWarning(["the words"]));
        }
        if (WordsSubject.MissingAtWarning(request, selected, group, outcome) is { } missingAt)
            WordsSubject.AddWarning(answer, missingAt);

        if (outcome.WhatIfDraft is not null || outcome.Approved is not null)
        {
            if (needsShape) WordsAnswer.AddShape(answer, shapeGraphemes ?? [], segmentClasses);
            if (declaredChanges is not null) answer["expectations"] = declaredChanges.Judge(WordsSubject.ChangedRows(answer),
                WordsSubject.LostReadings(declaredChanges, outcome.Rows));
            var arranged = WordsAnswer.Arrange(answer, group, selected, request.Sort, request.Having, withParse);
            if (!arranged.Succeeded) return arranged;
            answer = arranged.Value!;
            if (presets)
            {
                var joined = WordsSubject.JoinAnalyses(answer, request.ProjectPath!, store, chosenPresets, offset, request.Limit ?? int.MaxValue, paged: false);
                if (!joined.Succeeded) return joined;
            }
            return WritePrebuiltJsonRows(answer, request, output, offset, actor, cancellationToken);
        }

        answer.Remove("rows");
        if (declaredChanges is not null) answer["expectations"] = declaredChanges.Judge(ChangedRows(outcome.Rows, cancellationToken),
            WordsSubject.LostReadings(declaredChanges, outcome.Rows));

        var sortOutcome = WordsAnswer.ResolveSort(group, request.Sort);
        if (!sortOutcome.Succeeded) return CommandOutcome<JsonObject>.Refused(sortOutcome.Refusal!);
        var selectOutcome = WordsAnswer.ResolveSelect(group.Count > 0, selected);
        if (!selectOutcome.Succeeded) return CommandOutcome<JsonObject>.Refused(selectOutcome.Refusal!);
        if (SubjectFiles.Guard(output.Path, output.Force, request.ProjectPath, actor) is { } confined)
            return CommandOutcome<JsonObject>.Refused(confined);

        var rows = outcome.Rows;
        var matched = rows.Count;
        var whatIfByWord = outcome.WhatIf?.Words.ToDictionary(word => word.Word, StringComparer.Ordinal);
        var indices = SliceIndices(rows, whatIfByWord, sortOutcome.Value, offset, output.Limit ?? int.MaxValue, cancellationToken);

        if (output.Format == WordsExportFormat.FormatName)
            return WriteExport(answer, rows, indices, matched, offset, outcome.Export!, request, output, source, actor);

        WordsStoredAnalyses? storedAnalyses = null;
        var limit = output.Limit ?? int.MaxValue;
        if (presets)
        {
            var forms = SliceForms(rows, indices, matched, offset, limit).Distinct(StringComparer.Ordinal).ToList();
            var asksPositions = chosenPresets.Contains(WordsAnswer.PositionsPreset);
            var read = forms.Count == 0
                ? CommandOutcome<WordsStoredAnalyses>.Success(new(new Dictionary<string, JsonArray>(), null))
                : store.Analyses(request.ProjectPath!, forms, new WordsAnalysesAsk(asksPositions, int.MaxValue));
            if (!read.Succeeded) return CommandOutcome<JsonObject>.Refused(read.Refusal!);
            storedAnalyses = read.Value!;
            if (storedAnalyses.Note is { } note) answer["analysesNote"] = note;
            if (storedAnalyses.Source is { } baselineSource) answer["baseline"] = baselineSource.DeepClone();
            if (storedAnalyses.IsStale is { } stale) answer["isStale"] = stale;
        }

        var chosenColumns = selectOutcome.Value;
        var glossWs = withParse ? outcome.ParseInfo?.GlossWritingSystems : null;
        var pickedColumns = chosenColumns is null ? null
            : withParse ? [.. chosenColumns, WordsAnswer.ParsePreset] : chosenColumns;
        var slots = pickedColumns is null ? null : BuildSlots(pickedColumns, chosenPresets, storedAnalyses, rows, indices, matched, offset, limit);
        var writtenCount = indices?.Length ?? CountSlice(matched, offset, limit);

        if (!SubjectFiles.TryWriteStream(output.Path, output.Force, request.ProjectPath, actor, stream =>
            {
                if (slots is not null)
                    StreamSelected(stream, answer, rows, indices, matched, offset, limit, output.Format, slots, glossWs, shapeIndex, segmentClasses, whatIfByWord, storedAnalyses, chosenPresets, cancellationToken);
                else
                    StreamUnselected(stream, answer, rows, indices, matched, offset, limit, output.Format, request.Select, glossWs, shapeIndex, segmentClasses, whatIfByWord, cancellationToken);
            }, out var digest, out var error))
            return SubjectEngine.Refuse<JsonObject>(ReadSubjects.Words, error, "out", [], ReadSubjects.Words.Example);

        answer["out"] = SubjectFiles.Receipt(output.Path, output.Format, writtenCount, digest);
        if (offset + writtenCount < matched) answer["nextCursor"] = ResultPaging.Cursor(offset + writtenCount);
        return CommandOutcome<JsonObject>.Success(answer);
    }

    private static JsonObject BuildHeader(CorpusFormsResponse outcome, SubjectQueryRequest request, string source,
        bool needsTexts, bool examples, QueryTexts? textSet, JsonObject? examplesHeader, IReadOnlyList<string> group, bool withParse)
    {
        var responseHeader = ProjectionJson.ToNode(outcome with { Rows = [] })!.AsObject();
        if (needsTexts && responseHeader["corpus"] is JsonObject corpus) corpus["source"] = examples ? "examples" : "texts";
        var header = new JsonObject { ["subject"] = ReadSubjects.Words.Name, ["in"] = source };
        if (textSet is not null) header["texts"] = textSet.Header();
        if (examplesHeader is not null) header["examples"] = examplesHeader;
        if (request.At is not null) header["at"] = request.At;
        if (request.Vs is not null) header["vs"] = request.Vs;
        if (outcome.VsExport is { } vsExport) header["vsExport"] = JsonSerializer.SerializeToNode(vsExport, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (request.Signature is not null) header["signature"] = request.Signature;
        if (withParse && outcome.ParseInfo is { } parseHeader) header["parseInfo"] = parseHeader.ToJson();
        if (outcome.ParseLimits is { } parseLimits) header["parseLimits"] = ProjectionJson.ToNode(parseLimits);
        if (outcome.MaxWords is { } maxWordsInfo) header["maxWords"] = ProjectionJson.ToNode(maxWordsInfo);
        return WordsAnswer.Reshape(responseHeader, group, header);
    }

    private static IEnumerable<(string Form, long Tokens, string Kind)> ChangedRows(IReadOnlyList<CorpusFormRow> rows, CancellationToken cancellationToken)
    {
        var selection = rows as CorpusFormSelection;
        for (var i = 0; i < rows.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = selection is not null ? selection.RowWithoutParse(i) : rows[i];
            if (row.Vs?.ChangeKind is { } kind) yield return (row.Form, row.Tokens, kind);
        }
    }

    private static int CountSlice(int matched, int offset, int limit)
    {
        var start = Math.Min(Math.Max(offset, 0), matched);
        return (int)Math.Min((long)(matched - start), limit);
    }

    private static int[]? SliceIndices(
        IReadOnlyList<CorpusFormRow> rows,
        Dictionary<string, WhatIfWord>? whatIfByWord,
        WordsAnswer.SortOrder? sort,
        int offset,
        int limit,
        CancellationToken cancellationToken)
    {
        if (sort is null && whatIfByWord is null) return null;
        var count = rows.Count;
        var keys = new ((int, double, string) Primary, string Form, int Index)[count];
        var selection = rows as CorpusFormSelection;
        for (var i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var form = selection is not null ? selection.FormAt(i) : rows[i].Form;
            var nfcForm = OutputText.Nfc(form);
            if (sort is { } resolved)
            {
                var primary = SortKeyOf(rows, selection, whatIfByWord, i, resolved.Property, nfcForm);
                keys[i] = (primary, nfcForm, i);
            }
            else
            {
                var tokens = selection is not null ? selection.TokensAt(i) : rows[i].Tokens;
                var outcome = RetireOutcome(rows, selection, whatIfByWord!, i, form);
                keys[i] = ((WordsAnswer.OutcomeOrder(outcome), -tokens, nfcForm), nfcForm, i);
            }
        }
        if (sort is { Descending: true })
            Array.Sort(keys, static (a, b) =>
            {
                var cmp = Comparer<(int, double, string)>.Default.Compare(b.Primary, a.Primary);
                if (cmp != 0) return cmp;
                cmp = StringComparer.Ordinal.Compare(a.Form, b.Form);
                return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
            });
        else
            Array.Sort(keys, static (a, b) =>
            {
                var cmp = Comparer<(int, double, string)>.Default.Compare(a.Primary, b.Primary);
                if (cmp != 0) return cmp;
                cmp = StringComparer.Ordinal.Compare(a.Form, b.Form);
                return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
            });
        var start = Math.Min(Math.Max(offset, 0), count);
        var take = (int)Math.Min((long)(count - start), limit);
        var slice = new int[take];
        for (var i = 0; i < take; i++) slice[i] = keys[start + i].Index;
        return slice;
    }

    private static string? RetireOutcome(IReadOnlyList<CorpusFormRow> rows, CorpusFormSelection? selection,
        Dictionary<string, WhatIfWord> whatIfByWord, int index, string form)
    {
        if (whatIfByWord.TryGetValue(form, out var estimate))
            return estimate.Lost ? "lost" : estimate.Reduced ? "reduced" : estimate.MayHaveMore ? "capped" : null;
        var row = selection is not null ? selection.RowWithoutParse(index) : rows[index];
        return WordsAnswer.FallbackOutcome(row.ParseState);
    }

    private static (int, double, string) SortKeyOf(IReadOnlyList<CorpusFormRow> rows, CorpusFormSelection? selection,
        Dictionary<string, WhatIfWord>? whatIfByWord, int index, string property, string nfcForm)
    {
        switch (property)
        {
            case "form":
                return WordsAnswer.SortKey(nfcForm);
            case "tokens":
                return WordsAnswer.SortKey(selection is not null ? selection.TokensAt(index) : rows[index].Tokens);
            case "outcome":
                return whatIfByWord is null
                    ? WordsAnswer.SortKey((string?)null)
                    : WordsAnswer.SortKey(RetireOutcome(rows, selection, whatIfByWord, index, selection is not null ? selection.FormAt(index) : rows[index].Form));
            default:
                var row = selection is not null ? selection.RowWithoutParse(index) : rows[index];
                return property switch
                {
                    "parseState" => WordsAnswer.SortKey(row.ParseState is null ? null : OutputText.Nfc(row.ParseState)),
                    "readings" => WordsAnswer.SortKey((long?)row.Readings),
                    "changeKind" => WordsAnswer.SortKey(row.Vs?.ChangeKind is null ? null : OutputText.Nfc(row.Vs.ChangeKind)),
                    _ => WordsAnswer.SortKey((string?)null),
                };
        }
    }

    private static IEnumerable<string> SliceForms(IReadOnlyList<CorpusFormRow> rows, int[]? indices, int matched, int offset, int limit)
    {
        var selection = rows as CorpusFormSelection;
        foreach (var index in EnumerateSlice(matched, indices, offset, limit))
            yield return OutputText.Nfc(selection is not null ? selection.FormAt(index) : rows[index].Form);
    }

    private static CommandOutcome<JsonObject> WriteExport(JsonObject answer, IReadOnlyList<CorpusFormRow> rows, int[]? indices,
        int matched, int offset, WordsExportBody export, SubjectQueryRequest request, SubjectOut output, string source, Actor actor)
    {
        var selection = rows as CorpusFormSelection;
        var kept = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<string>();
        foreach (var index in EnumerateSlice(matched, indices, offset, output.Limit ?? int.MaxValue))
        {
            var form = OutputText.Nfc(selection is not null ? selection.FormAt(index) : rows[index].Form);
            kept.Add(form);
            ordered.Add(form);
        }
        var held = export.Words.Where(word => kept.Contains(word.Form)).ToDictionary(word => word.Form, StringComparer.Ordinal);
        var listed = ordered.Select(form => held[form]).ToList();
        var projectGuid = string.IsNullOrWhiteSpace(request.ProjectPath) ? null : FwDataProjectGuid.TryRead(request.ProjectPath);
        var header = WordsExportFile.HeaderOf(export.GrammarDigest, request.At!, source, request.Where, request.Sample, listed.Count, projectGuid);
        if (!SubjectFiles.TryWriteStream(output.Path, output.Force, request.ProjectPath, actor, writer => WordsExportFile.Write(writer, header, listed), out var digest, out var failure))
            return SubjectEngine.Refuse<JsonObject>(ReadSubjects.Words, failure, "out", [], ReadSubjects.Words.Example);
        answer["out"] = SubjectFiles.Receipt(output.Path, output.Format, listed.Count, digest);
        if (offset + listed.Count < matched) answer["nextCursor"] = ResultPaging.Cursor(offset + listed.Count);
        return CommandOutcome<JsonObject>.Success(answer);
    }

    private static IEnumerable<int> EnumerateSlice(int matched, int[]? indices, int offset, int limit)
    {
        if (indices is not null)
        {
            foreach (var index in indices) yield return index;
            yield break;
        }
        var start = Math.Min(Math.Max(offset, 0), matched);
        var end = (int)Math.Min((long)matched, (long)start + limit);
        for (var i = start; i < end; i++) yield return i;
    }

    private static ColumnSlot[] BuildSlots(string[] pickedColumns, IReadOnlyList<string> chosenPresets, WordsStoredAnalyses? storedAnalyses,
        IReadOnlyList<CorpusFormRow> rows, int[]? indices, int matched, int offset, int limit)
    {
        var slots = new List<ColumnSlot>();
        var byKey = new Dictionary<string, ColumnSlot>(StringComparer.Ordinal);
        foreach (var column in pickedColumns)
        {
            var (container, name) = SubjectNaming.Path(column);
            if (container is null)
            {
                if (!byKey.ContainsKey(name))
                {
                    var slot = new ColumnSlot(name, column);
                    byKey[name] = slot;
                    slots.Add(slot);
                }
            }
            else
            {
                if (!byKey.TryGetValue(container, out var slot))
                {
                    slot = new ColumnSlot(container, null) { Nested = [] };
                    byKey[container] = slot;
                    slots.Add(slot);
                }
                if (!slot.Nested!.Any(entry => entry.Property == name))
                    slot.Nested!.Add((name, column));
            }
        }
        if (storedAnalyses is not null)
        {
            if (chosenPresets.Contains(WordsAnswer.AnalysesPreset))
            {
                AddSlot(slots, byKey, WordsAnswer.AnalysesPreset);
                if (storedAnalyses.Standing.Count > 0)
                {
                    var firstForm = FirstForm(rows, indices, matched, offset, limit);
                    if (firstForm is not null && storedAnalyses.Standing.ContainsKey(firstForm))
                    {
                        AddSlot(slots, byKey, "inFieldWorks");
                        AddSlot(slots, byKey, "wordLink");
                        AddSlot(slots, byKey, "scriptSpelling");
                    }
                }
            }
            if (chosenPresets.Contains(WordsAnswer.PositionsPreset))
                AddSlot(slots, byKey, WordsAnswer.PositionsPreset);
        }
        return [.. slots];

        static void AddSlot(List<ColumnSlot> list, Dictionary<string, ColumnSlot> map, string key)
        {
            if (map.ContainsKey(key)) return;
            var slot = new ColumnSlot(key, key);
            map[key] = slot;
            list.Add(slot);
        }

        static string? FirstForm(IReadOnlyList<CorpusFormRow> all, int[]? slice, int total, int startOffset, int maxRows)
        {
            foreach (var index in EnumerateSlice(total, slice, startOffset, maxRows))
                return OutputText.Nfc(all is CorpusFormSelection sel ? sel.FormAt(index) : all[index].Form);
            return null;
        }
    }

    private static void StreamSelected(
        Stream stream,
        JsonObject answer,
        IReadOnlyList<CorpusFormRow> rows,
        int[]? indices,
        int matched,
        int offset,
        int limit,
        string format,
        ColumnSlot[] slots,
        IReadOnlyList<string>? glossWs,
        IReadOnlyDictionary<char, string[]>? shapeIndex,
        SegmentClasses? segmentClasses,
        Dictionary<string, WhatIfWord>? whatIfByWord,
        WordsStoredAnalyses? storedAnalyses,
        IReadOnlyList<string> chosenPresets,
        CancellationToken cancellationToken)
    {
        var buffer = new ArrayBufferWriter<byte>(8192);
        var nestedBuffer = new ArrayBufferWriter<byte>(256);
        using var json = new Utf8JsonWriter(buffer, LineWriterOptions);
        var isJsonl = format == "jsonl";
        var isTsv = format == "tsv";
        var listSep = format == "words" ? ',' : ';';

        if (isJsonl)
            WriteJsonlHeader(stream, answer);
        else if (isTsv)
        {
            WriteUtf8(stream, string.Join('\t', slots.Select(slot => slot.Key)));
            stream.WriteByte((byte)'\n');
        }

        foreach (var index in EnumerateSlice(matched, indices, offset, limit))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = rows[index];
            WhatIfWord? estimate = null;
            whatIfByWord?.TryGetValue(row.Form, out estimate);
            buffer.Clear();
            if (isJsonl)
            {
                json.Reset(buffer);
                json.WriteStartObject();
                json.WriteString("type", "row");
                foreach (var slot in slots)
                {
                    json.WritePropertyName(slot.Key);
                    if (slot.Nested is { } nested)
                    {
                        json.WriteStartObject();
                        foreach (var (propName, col) in nested)
                        {
                            json.WritePropertyName(propName);
                            WriteJsonColumn(json, row, col, glossWs, shapeIndex, segmentClasses, estimate, storedAnalyses, chosenPresets);
                        }
                        json.WriteEndObject();
                    }
                    else
                    {
                        WriteJsonColumn(json, row, slot.SingleColumn!, glossWs, shapeIndex, segmentClasses, estimate, storedAnalyses, chosenPresets);
                    }
                }
                json.WriteEndObject();
                json.Flush();
            }
            else
            {
                for (var s = 0; s < slots.Length; s++)
                {
                    if (s > 0) WriteByte(buffer, (byte)'\t');
                    var slot = slots[s];
                    if (slot.SingleColumn == WordsAnswer.ParsePreset)
                    {
                        if (row.Parse is { } parse && glossWs is not null)
                        {
                            json.Reset(buffer);
                            ParseJson.Write(json, parse, glossWs);
                            json.Flush();
                        }
                    }
                    else if (slot.Nested is { } nested)
                    {
                        WriteTsvNested(buffer, nestedBuffer, json, row, nested, listSep, glossWs, shapeIndex, segmentClasses, estimate, storedAnalyses, chosenPresets);
                    }
                    else
                    {
                        WriteTsvColumn(buffer, row, slot.SingleColumn!, listSep, shapeIndex, segmentClasses, estimate, storedAnalyses);
                    }
                }
            }
            WriteByte(buffer, (byte)'\n');
            stream.Write(buffer.WrittenSpan);
        }
    }

    private static void StreamUnselected(
        Stream stream,
        JsonObject answer,
        IReadOnlyList<CorpusFormRow> rows,
        int[]? indices,
        int matched,
        int offset,
        int limit,
        string format,
        string? rawSelect,
        IReadOnlyList<string>? glossWs,
        IReadOnlyDictionary<char, string[]>? shapeIndex,
        SegmentClasses? segmentClasses,
        Dictionary<string, WhatIfWord>? whatIfByWord,
        CancellationToken cancellationToken)
    {
        var isJsonl = format == "jsonl";
        var isTsv = format == "tsv";
        var listSep = format == "words" ? ',' : ';';
        List<string>? columns = null;
        if (isJsonl) WriteJsonlHeader(stream, answer);

        foreach (var index in EnumerateSlice(matched, indices, offset, limit))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sourceRow = rows[index];
            var mapped = BuildSingleReshapedRow(sourceRow, glossWs, shapeIndex, segmentClasses, whatIfByWord);
            if (isJsonl)
            {
                var typed = new JsonObject { ["type"] = "row" };
                foreach (var pair in mapped) typed[pair.Key] = pair.Value?.DeepClone();
                WriteUtf8(stream, SubjectRunner.RawJson(typed));
                stream.WriteByte((byte)'\n');
            }
            else
            {
                if (columns is null)
                {
                    columns = [.. mapped.Select(pair => pair.Key)];
                    if (isTsv)
                    {
                        WriteUtf8(stream, string.Join('\t', columns));
                        stream.WriteByte((byte)'\n');
                    }
                }
                WriteUtf8(stream, string.Join('\t', columns.Select(column =>
                    column == WordsAnswer.ParsePreset && mapped[column] is { } parses
                        ? SubjectRunner.RawJson(parses)
                        : SubjectRunner.Cell(mapped[column], listSep))));
                stream.WriteByte((byte)'\n');
            }
        }
        if (isTsv && columns is null)
        {
            var fallback = SubjectEngine.SplitList(rawSelect) is { Count: > 0 } chosen
                ? chosen.Select(SubjectNaming.CamelCase)
                : ReadSubjects.Words.DefaultSelect.Select(SubjectNaming.CamelCase);
            WriteUtf8(stream, string.Join('\t', fallback));
            stream.WriteByte((byte)'\n');
        }
    }

    private static JsonObject BuildSingleReshapedRow(CorpusFormRow row, IReadOnlyList<string>? glossWs,
        IReadOnlyDictionary<char, string[]>? shapeIndex, SegmentClasses? segmentClasses, Dictionary<string, WhatIfWord>? whatIfByWord)
    {
        var raw = ProjectionJson.ToNode(row)!.AsObject();
        if (glossWs is not null)
            raw[WordsAnswer.ParsePreset] = row.Parse is { } parse ? ParseJson.Of(parse, glossWs) : null;
        if (row.Cause is not null) raw["cause"] = row.Cause;
        if (row.CauseDetail is not null) raw["causeDetail"] = row.CauseDetail;
        if (row.Ambiguity is not null) raw["ambiguity"] = row.Ambiguity;
        if (row.AmbiguityIds is not null) raw["ambiguityIds"] = JsonSerializer.SerializeToNode(row.AmbiguityIds);
        if (row.MorphSeq is not null) raw["morphSeq"] = JsonSerializer.SerializeToNode(row.MorphSeq);
        if (row.Built is not null) raw["built"] = row.Built;
        if (row.PartsGloss is not null) raw["partsGloss"] = JsonSerializer.SerializeToNode(row.PartsGloss);
        if (row.WholeEntry is not null) raw["wholeEntry"] = row.WholeEntry;
        if (row.DictionaryMeaning is not null) raw["dictionaryMeaning"] = row.DictionaryMeaning;
        if (row.Pattern is not null) raw[WordsSubject.PatternColumn] = new JsonArray([.. GuidePatternRules.Cell(row.Pattern).Select(id => (JsonNode)id)]);
        var mapped = WordsAnswer.ReshapeRow(raw);
        if (shapeIndex is not null)
        {
            mapped["shape"] = FormShape.Get(row.Form, shapeIndex, "shape", segmentClasses);
            mapped["syllables"] = long.Parse(FormShape.Get(row.Form, shapeIndex, "syllables", segmentClasses), CultureInfo.InvariantCulture);
        }
        if (whatIfByWord is not null)
        {
            if (whatIfByWord.TryGetValue(row.Form, out var estimate))
            {
                mapped["readingsVia"] = estimate.ReadingsVia;
                mapped["readingsOther"] = estimate.ReadingsOther;
                if (estimate.Alternative is { } alt) mapped["alternative"] = new JsonArray([.. alt.Select(item => (JsonNode)item)]);
                mapped["outcome"] = estimate.Lost ? "lost" : estimate.Reduced ? "reduced" : estimate.MayHaveMore ? "capped" : null;
            }
            else
            {
                mapped["outcome"] = WordsAnswer.FallbackOutcome(row.ParseState);
            }
        }
        return mapped;
    }

    private static CommandOutcome<JsonObject> WritePrebuiltJsonRows(JsonObject answer, SubjectQueryRequest request, SubjectOut output, int offset, Actor actor, CancellationToken cancellationToken)
    {
        if (SubjectFiles.Guard(output.Path, output.Force, request.ProjectPath, actor) is { } confined)
            return CommandOutcome<JsonObject>.Refused(confined);
        var allRows = (JsonArray)answer["rows"]!;
        var matched = allRows.Count;
        var rows = allRows.Skip(offset).Take(output.Limit ?? int.MaxValue).Select(row => row!.AsObject()).ToList();
        var columns = rows.Count > 0 ? rows[0].Select(pair => pair.Key).ToList()
            : [.. (SubjectEngine.SplitList(request.Select) is { Count: > 0 } chosen ? chosen.Select(SubjectNaming.CamelCase) : ReadSubjects.Words.DefaultSelect.Select(SubjectNaming.CamelCase))];

        if (!SubjectFiles.TryWriteStream(output.Path, output.Force, request.ProjectPath, actor, writer =>
            {
                if (output.Format == "jsonl")
                {
                    var header = new JsonObject { ["type"] = "header" };
                    foreach (var pair in answer.Where(pair => pair.Key != "rows")) header[pair.Key] = pair.Value?.DeepClone();
                    writer.Write(SubjectRunner.RawJson(header));
                    writer.Write('\n');
                }
                else if (output.Format == "tsv")
                {
                    writer.Write(string.Join('\t', columns));
                    writer.Write('\n');
                }
                foreach (var row in rows)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (output.Format == "jsonl")
                    {
                        var typed = new JsonObject { ["type"] = "row" };
                        foreach (var pair in row) typed[pair.Key] = pair.Value?.DeepClone();
                        writer.Write(SubjectRunner.RawJson(typed));
                    }
                    else
                    {
                        writer.Write(string.Join('\t', columns.Select(column =>
                            column == WordsAnswer.ParsePreset && row[column] is { } parses
                                ? SubjectRunner.RawJson(parses)
                                : SubjectRunner.Cell(row[column], output.Format == "words" ? ',' : ';'))));
                    }
                    writer.Write('\n');
                }
            }, out var digest, out var error))
            return SubjectEngine.Refuse<JsonObject>(ReadSubjects.Words, error, "out", [], ReadSubjects.Words.Example);

        answer.Remove("rows");
        answer["out"] = SubjectFiles.Receipt(output.Path, output.Format, rows.Count, digest);
        if (offset + rows.Count < matched) answer["nextCursor"] = ResultPaging.Cursor(offset + rows.Count);
        return CommandOutcome<JsonObject>.Success(answer);
    }

    private static void WriteJsonlHeader(Stream stream, JsonObject answer)
    {
        var header = new JsonObject { ["type"] = "header" };
        foreach (var pair in answer.Where(pair => pair.Key != "rows")) header[pair.Key] = pair.Value?.DeepClone();
        WriteUtf8(stream, SubjectRunner.RawJson(header));
        stream.WriteByte((byte)'\n');
    }

    private static void WriteJsonColumn(Utf8JsonWriter writer, CorpusFormRow row, string column,
        IReadOnlyList<string>? glossWs, IReadOnlyDictionary<char, string[]>? shapeIndex, SegmentClasses? segmentClasses, WhatIfWord? estimate,
        WordsStoredAnalyses? storedAnalyses, IReadOnlyList<string> chosenPresets)
    {
        switch (column)
        {
            case "form": writer.WriteStringValue(OutputText.Nfc(row.Form)); return;
            case "tokens": writer.WriteNumberValue(row.Tokens); return;
            case "shape": writer.WriteStringValue(FormShape.Get(row.Form, shapeIndex!, "shape", segmentClasses)); return;
            case "syllables": writer.WriteNumberValue(long.Parse(FormShape.Get(row.Form, shapeIndex!, "syllables", segmentClasses), CultureInfo.InvariantCulture)); return;
            case "parse.state": WriteOptionalNfc(writer, row.ParseState); return;
            case "readings": WriteOptionalInt(writer, row.Readings); return;
            case "cause": WriteOptionalString(writer, row.Cause); return;
            case "cause.detail": WriteOptionalString(writer, row.CauseDetail); return;
            case "ambiguity": WriteOptionalString(writer, row.Ambiguity); return;
            case "ambiguity.ids": WriteStringList(writer, row.AmbiguityIds); return;
            case "morph-seq": WriteStringList(writer, row.MorphSeq); return;
            case "built": WriteOptionalString(writer, row.Built); return;
            case "parts-gloss": WriteStringList(writer, row.PartsGloss); return;
            case "whole-entry": WriteOptionalString(writer, row.WholeEntry); return;
            case "dictionary-meaning": WriteOptionalString(writer, row.DictionaryMeaning); return;
            case WordsSubject.PatternColumn: WriteStringList(writer, GuidePatternRules.Cell(row.Pattern ?? [])); return;
            case "change.kind": WriteOptionalNfc(writer, row.Vs?.ChangeKind); return;
            case "vs.parse.state": WriteOptionalNfc(writer, row.Vs?.ParseState); return;
            case "vs.readings": WriteOptionalInt(writer, row.Vs?.Readings); return;
            case "disposition": WriteOptionalNfc(writer, row.Disposition); return;
            case "at-form": WriteOptionalNfc(writer, row.AtForm); return;
            case "outcome":
                var outcomeText = estimate is not null
                    ? (estimate.Lost ? "lost" : estimate.Reduced ? "reduced" : estimate.MayHaveMore ? "capped" : null)
                    : WordsAnswer.FallbackOutcome(row.ParseState);
                WriteOptionalString(writer, outcomeText);
                return;
            case "readings-via": WriteOptionalInt(writer, estimate?.ReadingsVia); return;
            case "readings-other": WriteOptionalInt(writer, estimate?.ReadingsOther); return;
            case "alternative": WriteStringList(writer, estimate?.Alternative); return;
            case WordsAnswer.ParsePreset:
                if (row.Parse is { } parse && glossWs is not null) ParseJson.Write(writer, parse, glossWs);
                else writer.WriteNullValue();
                return;
            case "guide":
                if (row.Guide is null) { writer.WriteNullValue(); return; }
                writer.WriteStartArray();
                foreach (var item in row.Guide)
                {
                    writer.WriteStartObject();
                    writer.WriteString("id", OutputText.Nfc(item.Id));
                    writer.WriteString("name", OutputText.Nfc(item.Name));
                    writer.WriteString("title", OutputText.Nfc(item.Title));
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                return;
            case "matches":
                if (row.Matches is null) { writer.WriteNullValue(); return; }
                ProjectionJson.ToNode(row.Matches)!.WriteTo(writer);
                return;
            case "realizes":
                if (row.Realizes is null) { writer.WriteNullValue(); return; }
                ProjectionJson.ToNode(row.Realizes)!.WriteTo(writer);
                return;
            case WordsAnswer.AnalysesPreset:
                var form = OutputText.Nfc(row.Form);
                if (storedAnalyses!.ByForm.TryGetValue(form, out var found)) found.WriteTo(writer);
                else if (storedAnalyses.Note is null) { writer.WriteStartArray(); writer.WriteEndArray(); }
                else writer.WriteNullValue();
                return;
            case "inFieldWorks":
                var standingForm = OutputText.Nfc(row.Form);
                if (storedAnalyses!.Standing.TryGetValue(standingForm, out var s0)) writer.WriteBooleanValue(s0.InFieldWorks);
                else writer.WriteNullValue();
                return;
            case "wordLink":
                var linkForm = OutputText.Nfc(row.Form);
                if (storedAnalyses!.Standing.TryGetValue(linkForm, out var s1)) WriteOptionalString(writer, s1.WordLink);
                else writer.WriteNullValue();
                return;
            case "scriptSpelling":
                var scriptForm = OutputText.Nfc(row.Form);
                if (storedAnalyses!.Standing.TryGetValue(scriptForm, out var s2)) WriteOptionalString(writer, s2.ScriptSpelling);
                else writer.WriteNullValue();
                return;
            case WordsAnswer.PositionsPreset:
                var posForm = OutputText.Nfc(row.Form);
                if (storedAnalyses!.Positions.TryGetValue(posForm, out var spots)) spots.WriteTo(writer);
                else if (storedAnalyses.Note is null) { writer.WriteStartArray(); writer.WriteEndArray(); }
                else writer.WriteNullValue();
                return;
            default:
                if (TryTwinValue(row, column, out var twinCell, out var propName))
                {
                    if (twinCell is null) { writer.WriteNullValue(); return; }
                    switch (propName)
                    {
                        case "form": writer.WriteStringValue(OutputText.Nfc(twinCell.Form)); return;
                        case "tokens": writer.WriteNumberValue(twinCell.Tokens); return;
                        case "inCorpus": writer.WriteBooleanValue(twinCell.InCorpus); return;
                        case "parseState": WriteOptionalNfc(writer, twinCell.ParseState); return;
                        case "readings": WriteOptionalInt(writer, twinCell.Readings); return;
                    }
                }
                writer.WriteNullValue();
                return;
        }
    }

    private static void WriteTsvNested(ArrayBufferWriter<byte> buffer, ArrayBufferWriter<byte> temp, Utf8JsonWriter json, CorpusFormRow row,
        List<(string Property, string Column)> nested, char listSep, IReadOnlyList<string>? glossWs,
        IReadOnlyDictionary<char, string[]>? shapeIndex, SegmentClasses? segmentClasses, WhatIfWord? estimate, WordsStoredAnalyses? storedAnalyses, IReadOnlyList<string> chosenPresets)
    {
        temp.Clear();
        json.Reset(temp);
        json.WriteStartObject();
        foreach (var (propName, col) in nested)
        {
            json.WritePropertyName(propName);
            WriteJsonColumn(json, row, col, glossWs, shapeIndex, segmentClasses, estimate, storedAnalyses, chosenPresets);
        }
        json.WriteEndObject();
        json.Flush();
        WriteSanitizedUtf8(buffer, temp.WrittenSpan);
    }

    private static void WriteTsvColumn(ArrayBufferWriter<byte> buffer, CorpusFormRow row, string column, char listSep,
        IReadOnlyDictionary<char, string[]>? shapeIndex, SegmentClasses? segmentClasses, WhatIfWord? estimate, WordsStoredAnalyses? storedAnalyses)
    {
        switch (column)
        {
            case "form": WriteSanitized(buffer, OutputText.Nfc(row.Form)); return;
            case "tokens": WriteLong(buffer, row.Tokens); return;
            case "shape": WriteSanitized(buffer, FormShape.Get(row.Form, shapeIndex!, "shape", segmentClasses)); return;
            case "syllables": WriteSanitized(buffer, FormShape.Get(row.Form, shapeIndex!, "syllables", segmentClasses)); return;
            case "parse.state": if (row.ParseState is not null) WriteSanitized(buffer, OutputText.Nfc(row.ParseState)); return;
            case "readings": if (row.Readings is { } r) WriteLong(buffer, r); return;
            case "cause": if (row.Cause is not null) WriteSanitized(buffer, row.Cause); return;
            case "cause.detail": if (row.CauseDetail is not null) WriteSanitized(buffer, row.CauseDetail); return;
            case "ambiguity": if (row.Ambiguity is not null) WriteSanitized(buffer, row.Ambiguity); return;
            case "ambiguity.ids": WriteSanitizedList(buffer, row.AmbiguityIds, listSep); return;
            case "morph-seq": WriteSanitizedList(buffer, row.MorphSeq, listSep); return;
            case "built": if (row.Built is not null) WriteSanitized(buffer, row.Built); return;
            case "parts-gloss": WriteSanitizedList(buffer, row.PartsGloss, listSep); return;
            case "whole-entry": if (row.WholeEntry is not null) WriteSanitized(buffer, row.WholeEntry); return;
            case "dictionary-meaning": if (row.DictionaryMeaning is not null) WriteSanitized(buffer, row.DictionaryMeaning); return;
            case WordsSubject.PatternColumn: WriteSanitizedList(buffer, GuidePatternRules.Cell(row.Pattern ?? []), listSep); return;
            case "change.kind": if (row.Vs?.ChangeKind is not null) WriteSanitized(buffer, OutputText.Nfc(row.Vs.ChangeKind)); return;
            case "disposition": if (row.Disposition is not null) WriteSanitized(buffer, OutputText.Nfc(row.Disposition)); return;
            case "at-form": if (row.AtForm is not null) WriteSanitized(buffer, OutputText.Nfc(row.AtForm)); return;
            case "outcome":
                var outcomeText = estimate is not null
                    ? (estimate.Lost ? "lost" : estimate.Reduced ? "reduced" : estimate.MayHaveMore ? "capped" : null)
                    : WordsAnswer.FallbackOutcome(row.ParseState);
                if (outcomeText is not null) WriteSanitized(buffer, outcomeText);
                return;
            case "readings-via": if (estimate is not null) WriteLong(buffer, estimate.ReadingsVia); return;
            case "readings-other": if (estimate is not null) WriteLong(buffer, estimate.ReadingsOther); return;
            case "alternative": WriteSanitizedList(buffer, estimate?.Alternative, listSep); return;
            case "guide":
                if (row.Guide is { Count: > 0 } guide)
                    WriteSanitizedList(buffer, guide.Select(item => OutputText.Nfc(item.Name)), listSep);
                return;
            case "matches":
                if (row.Matches is not null) WriteSanitized(buffer, SubjectRunner.Cell(ProjectionJson.ToNode(row.Matches), listSep));
                return;
            case "realizes":
                if (row.Realizes is not null) WriteSanitized(buffer, SubjectRunner.Cell(ProjectionJson.ToNode(row.Realizes), listSep));
                return;
            case WordsAnswer.AnalysesPreset:
                var aForm = OutputText.Nfc(row.Form);
                if (storedAnalyses!.ByForm.TryGetValue(aForm, out var analyses)) WriteSanitized(buffer, SubjectRunner.Cell(analyses, listSep));
                return;
            case "inFieldWorks":
                if (storedAnalyses!.Standing.TryGetValue(OutputText.Nfc(row.Form), out var st0)) WriteSanitized(buffer, st0.InFieldWorks ? "true" : "false");
                return;
            case "wordLink":
                if (storedAnalyses!.Standing.TryGetValue(OutputText.Nfc(row.Form), out var st1) && st1.WordLink is { } wl) WriteSanitized(buffer, wl);
                return;
            case "scriptSpelling":
                if (storedAnalyses!.Standing.TryGetValue(OutputText.Nfc(row.Form), out var st2) && st2.ScriptSpelling is { } ss) WriteSanitized(buffer, ss);
                return;
            case WordsAnswer.PositionsPreset:
                if (storedAnalyses!.Positions.TryGetValue(OutputText.Nfc(row.Form), out var pos)) WriteSanitized(buffer, SubjectRunner.Cell(pos, listSep));
                return;
        }
    }

    private static bool TryTwinValue(CorpusFormRow row, string column, out TwinCell? cell, out string property)
    {
        var (container, name) = SubjectNaming.Path(column);
        if (container is not null && container.StartsWith("twin", StringComparison.Ordinal))
        {
            cell = row.Twins?.FirstOrDefault(item => item.Label == container);
            property = name;
            return true;
        }
        cell = null;
        property = "";
        return false;
    }

    private static void WriteOptionalNfc(Utf8JsonWriter writer, string? value)
    {
        if (value is null) writer.WriteNullValue();
        else writer.WriteStringValue(OutputText.Nfc(value));
    }

    private static void WriteOptionalString(Utf8JsonWriter writer, string? value)
    {
        if (value is null) writer.WriteNullValue();
        else writer.WriteStringValue(value);
    }

    private static void WriteOptionalInt(Utf8JsonWriter writer, int? value)
    {
        if (value is null) writer.WriteNullValue();
        else writer.WriteNumberValue(value.Value);
    }

    private static void WriteStringList(Utf8JsonWriter writer, IReadOnlyList<string>? items)
    {
        if (items is null) { writer.WriteNullValue(); return; }
        writer.WriteStartArray();
        foreach (var item in items) writer.WriteStringValue(item);
        writer.WriteEndArray();
    }

    private static void WriteUtf8(Stream stream, string text)
    {
        var max = Utf8NoBom.GetMaxByteCount(text.Length);
        var rented = max <= 4096 ? null : ArrayPool<byte>.Shared.Rent(max);
        Span<byte> span = rented is null ? stackalloc byte[max] : rented;
        try
        {
            var count = Utf8NoBom.GetBytes(text, span);
            stream.Write(span[..count]);
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static void WriteByte(ArrayBufferWriter<byte> buffer, byte value)
    {
        var span = buffer.GetSpan(1);
        span[0] = value;
        buffer.Advance(1);
    }

    private static void WriteLong(ArrayBufferWriter<byte> buffer, long value)
    {
        Span<byte> scratch = stackalloc byte[32];
        if (value.TryFormat(scratch, out var written, default, CultureInfo.InvariantCulture))
        {
            var dest = buffer.GetSpan(written);
            scratch[..written].CopyTo(dest);
            buffer.Advance(written);
        }
    }

    private static void WriteSanitized(ArrayBufferWriter<byte> buffer, string text)
    {
        if (text.Length == 0) return;
        var span = buffer.GetSpan(Utf8NoBom.GetMaxByteCount(text.Length));
        var count = Utf8NoBom.GetBytes(text, span);
        for (var i = 0; i < count; i++)
            if (span[i] is (byte)'\t' or (byte)'\n' or (byte)'\r') span[i] = (byte)' ';
        buffer.Advance(count);
    }

    private static void WriteSanitizedUtf8(ArrayBufferWriter<byte> buffer, ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length == 0) return;
        var span = buffer.GetSpan(utf8.Length);
        utf8.CopyTo(span);
        for (var i = 0; i < utf8.Length; i++)
            if (span[i] is (byte)'\t' or (byte)'\n' or (byte)'\r') span[i] = (byte)' ';
        buffer.Advance(utf8.Length);
    }

    private static void WriteSanitizedList(ArrayBufferWriter<byte> buffer, IEnumerable<string>? items, char listSep)
    {
        if (items is null) return;
        var first = true;
        foreach (var item in items)
        {
            if (!first) WriteByte(buffer, (byte)listSep);
            first = false;
            WriteSanitized(buffer, item);
        }
    }
}
