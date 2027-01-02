using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Parser;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Queries.Subjects;

/// <summary>The <c>readings</c> subject: one row per Reading a Trial retired, added or changed in sense resolution, or saved in a stored Assessment.</summary>
internal static class ReadingsSubject
{
    private const string AssessmentExample = "motif query readings --project <fwdata> --in assessment:<id> --where \"word is <word>\"";

    internal static CommandOutcome<JsonObject> Run(SubjectQueryRequest request, SubjectQuery query, SubjectOut? output, Actor actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var subject = ReadSubjects.Readings;
        var next = subject.Example;
        if (string.IsNullOrWhiteSpace(request.ProjectPath))
            return SubjectEngine.Refuse<JsonObject>(subject, "readings reads a Trial or Assessment of a known project: give --project.", "project", [], next);
        if (!QueryState.TryParse("in", request.In, [QueryStateKind.Trial, QueryStateKind.Assessment], next, out var source, out var refusal))
            return CommandOutcome<JsonObject>.Refused(refusal);
        if (source.Kind == QueryStateKind.Assessment)
            return RunAssessment(request, query, output, source, actor);
        if (request.At is not null &&
            (!QueryState.TryParse("at", request.At, [QueryStateKind.Trial], next, out var at, out refusal) || at.Value != source.Value))
            return refusal is not null ? CommandOutcome<JsonObject>.Refused(refusal)
                : SubjectEngine.Refuse<JsonObject>(subject, $"--at names {request.At} but --in names {source}; a readings read has one Trial.", "at", [source.ToString()], next);
        if (request.Vs is not null && !QueryState.TryParse("vs", request.Vs, [QueryStateKind.Baseline], next, out _, out refusal))
            return CommandOutcome<JsonObject>.Refused(refusal);

        if (query.Group?.Any(name => name == GuideSubject.Column) == true)
            return SubjectEngine.Refuse<JsonObject>(subject, "guide lists several sections for a Reading, so a group cannot count by it; group by another column, or read the rows with --where 'guide is <section>'.",
                "group", [], next + " --where 'guide exists'");
        if (ScriptSpellingLookup.NamesWhereWord(query.Where, "word"))
        {
            var scriptIndex = ScriptSpellingLookup.ReadIndex(request.ProjectPath);
            if (!scriptIndex.Succeeded) return CommandOutcome<JsonObject>.Refused(scriptIndex.Refusal!);
            var resolvedWhere = ScriptSpellingLookup.ResolveWhereWords(scriptIndex.Value!, query.Where, "word");
            if (!resolvedWhere.Succeeded) return CommandOutcome<JsonObject>.Refused(resolvedWhere.Refusal!);
            if (resolvedWhere.Value != query.Where) query = query with { Where = resolvedWhere.Value };
        }
        var plan = SubjectEngine.Plan(subject, query);
        if (!plan.Succeeded) return CommandOutcome<JsonObject>.Refused(plan.Refusal!);
        var needed = plan.Value!.Needed;
        // The Guide as the Trial's Proposal would leave it: the Trial's frozen copy.
        return needed.Contains(GuideSubject.Column) || needed.Contains(PatternColumn)
            ? GuideSubject.ReadAt<JsonObject>(request.ProjectPath, source.ToString(), subject.Name, (index, guideCache) =>
            {
                if (GuideSubject.Unknown(index, query.Where, GuideSubject.Column) is { } unknown) return CommandOutcome<JsonObject>.Refused(unknown);
                return Measured(request, query, output, source, plan.Value, (index, guideCache, SIL.Motif.Host.Gdr.GuidePatternMatcher.Build(guideCache, index)), actor);
            }, cancellationToken)
            : Measured(request, query, output, source, plan.Value, null, actor);
    }

    private static CommandOutcome<JsonObject> RunAssessment(SubjectQueryRequest request, SubjectQuery query, SubjectOut? output, QueryState source, Actor actor)
    {
        var subject = ReadSubjects.Readings;
        var next = AssessmentExample;
        var assessmentId = source.Value.Trim();
        if (assessmentId.Length == 0)
            return SubjectEngine.Refuse<JsonObject>(subject, "--in assessment:<id> requires a non-empty Assessment id.", "in", ["trial:<jobId>", "assessment:<id>"], next);
        if (request.At is not null &&
            (!QueryState.TryParse("at", request.At, [QueryStateKind.Assessment], next, out var at, out var atRefusal) || at.Value.Trim() != assessmentId))
            return atRefusal is not null ? CommandOutcome<JsonObject>.Refused(atRefusal)
                : SubjectEngine.Refuse<JsonObject>(subject, $"--at names {request.At} but --in names {source}; a readings read has one Assessment.", "at", [source.ToString()], next);
        if (request.Vs is not null)
            return SubjectEngine.Refuse<JsonObject>(subject,
                "--vs is not supported with --in assessment:<id>; an Assessment holds one saved set of readings. Use --in trial:<jobId> --vs baseline for a delta.",
                "vs", [], next);
        if (query.Group?.Any(name => name == GuideSubject.Column) == true)
            return SubjectEngine.Refuse<JsonObject>(subject, "guide lists several sections for a Reading, so a group cannot count by it; group by another column.",
                "group", [], next);
        if (ScriptSpellingLookup.NamesWhereWord(query.Where, "word"))
        {
            var scriptIndex = ScriptSpellingLookup.ReadIndex(request.ProjectPath);
            if (!scriptIndex.Succeeded) return CommandOutcome<JsonObject>.Refused(scriptIndex.Refusal!);
            var resolvedWhere = ScriptSpellingLookup.ResolveWhereWords(scriptIndex.Value!, query.Where, "word");
            if (!resolvedWhere.Succeeded) return CommandOutcome<JsonObject>.Refused(resolvedWhere.Refusal!);
            if (resolvedWhere.Value != query.Where) query = query with { Where = resolvedWhere.Value };
        }
        var planOutcome = SubjectEngine.Plan(subject, query);
        if (!planOutcome.Succeeded) return CommandOutcome<JsonObject>.Refused(planOutcome.Refusal!);
        var plan = planOutcome.Value!;
        var needed = plan.Needed;
        if (needed.Contains(GuideSubject.Column) || needed.Contains(PatternColumn))
            return SubjectEngine.Refuse<JsonObject>(subject,
                "guide and pattern are not available with --in assessment:<id> because an Assessment does not keep a frozen copy of the Guide; drop them or read them with --in trial:<jobId>.",
                needed.Contains(GuideSubject.Column) ? GuideSubject.Column : PatternColumn, [], next);
        if (needed.Contains("alert"))
            return SubjectEngine.Refuse<JsonObject>(subject,
                "alert is not available with --in assessment:<id> because Alerts are raised on Trial changes (retired, added or sense changes); drop alert or use --in trial:<jobId>.",
                "alert", [], next);

        var absent = CommandOutcome<JsonObject>.Refused(AssessmentNotFound(assessmentId));
        var needsCauses = needed.Contains("slot") || needed.Contains(FormClassColumn);
        return ProjectStoreCommand.ReadExisting(request.ProjectPath!, absent, (database, project) =>
        {
            var repository = new AssessmentRepository(database);
            AssessmentRecord? header;
            try
            {
                header = repository.GetHeader(assessmentId);
            }
            catch (Exception exception) when (exception is InvalidDataException or JsonException ||
                exception is Microsoft.Data.Sqlite.SqliteException sqlite &&
                sqlite.Message.Contains("malformed JSON", StringComparison.OrdinalIgnoreCase))
            {
                return CommandOutcome<JsonObject>.Refused(AssessmentEvidenceUnavailable(assessmentId, exception.Message));
            }
            if (header is null) return absent;

            using var causes = needsCauses ? BaselineCauseSource.Open(database, ProjectWorkspaceKey.Compute(project)) : null;
            if (causes is { CanNameSlots: false })
                return SubjectEngine.Refuse<JsonObject>(subject,
                    "Slots and form classes are read from the current Baseline's project copy, which could not be opened. Group by entry, or take a new Baseline.",
                    "group", [], next);

            var rows = new List<SubjectRow>();
            long totalWords = 0;
            long scannedWords = 0;
            long wordsWithReadings = 0;
            long totalReadings = 0;
            long withoutMorphology = 0;
            long incompleteSignatures = 0;

            try
            {
                var wordFilter = TryExtractWordFilter(query.Where, query.FoldCase);
                IReadOnlyList<string>? selectedForms = null;
                if (wordFilter is not null)
                {
                    var allForms = repository.ReadWordForms(assessmentId);
                    totalWords = allForms.Count;
                    selectedForms = allForms.Where(form => wordFilter.Contains(NormalizeWord(form, query.FoldCase))).ToArray();
                }

                if (selectedForms is not { Count: 0 })
                {
                    foreach (var batch in repository.ReadWordBatches(assessmentId, selectedForms))
                    {
                        foreach (var word in batch)
                        {
                            scannedWords++;
                            if (word.Morphology is not { } morphology)
                            {
                                withoutMorphology++;
                                continue;
                            }
                            if (morphology.Analyses.Count > 0) wordsWithReadings++;
                            var wordNfc = word.Word.Normalize(NormalizationForm.FormC);
                            var index = 0;
                            foreach (var analysis in morphology.Analyses)
                            {
                                totalReadings++;
                                var row = AssessmentRow(wordNfc, word.Word, analysis, ++index, causes, out var completeSignature);
                                if (!completeSignature) incompleteSignatures++;
                                rows.Add(row);
                            }
                        }
                    }
                }
                if (wordFilter is null) totalWords = scannedWords;
            }
            catch (Exception exception) when (exception is InvalidDataException or JsonException ||
                exception is Microsoft.Data.Sqlite.SqliteException sqlite &&
                sqlite.Message.Contains("malformed JSON", StringComparison.OrdinalIgnoreCase))
            {
                return CommandOutcome<JsonObject>.Refused(AssessmentEvidenceUnavailable(assessmentId, exception.Message));
            }

            var result = SubjectEngine.Run(plan, rows);
            if (!result.Succeeded) return CommandOutcome<JsonObject>.Refused(result.Refusal!);

            var counts = new JsonObject
            {
                ["words"] = totalWords,
                ["scannedWords"] = scannedWords,
                ["wordsWithReadings"] = wordsWithReadings,
                ["readings"] = totalReadings,
            };
            if (withoutMorphology > 0) counts["withoutMorphology"] = withoutMorphology;

            var limitations = new JsonArray();
            if (withoutMorphology > 0)
                limitations.Add($"{withoutMorphology} word(s) had no stored morphology evidence.");
            if (incompleteSignatures > 0)
                limitations.Add($"{incompleteSignatures} reading(s) lacked a complete canonical signature; entry, morph, slot and form-class may be empty for those rows.");

            var answerHeader = new JsonObject
            {
                ["in"] = source.ToString(),
                ["at"] = source.ToString(),
                ["assessmentId"] = assessmentId,
                ["assessmentKind"] = header.Kind,
                ["counts"] = counts,
                ["limitations"] = limitations,
            };
            return output is null
                ? CommandOutcome<JsonObject>.Success(SubjectEngine.Page(plan, result.Value!, answerHeader))
                : SubjectRunner.WriteOut(plan, result.Value!, output, actor, answerHeader);
        });
    }

    private static Refusal AssessmentNotFound(string assessmentId) => new(
        RefusalCodes.AssessAssessmentNotFound, FailureReason.NotFound,
        $"There is no Assessment of words '{assessmentId}' in this project. Use an id an assess run or motif overview returned.",
        new Dictionary<string, string>(StringComparer.Ordinal) { ["assessmentId"] = assessmentId });

    private static Refusal AssessmentEvidenceUnavailable(string assessmentId, string detail) => new(
        RefusalCodes.AssessmentInvalidEvidence, FailureReason.Refused,
        $"Saved readings for Assessment '{assessmentId}' cannot be read because stored evidence is missing or invalid ({detail}). Run motif assess again to capture a new Assessment.",
        new Dictionary<string, string>(StringComparer.Ordinal) { ["assessmentId"] = assessmentId });

    private static string NormalizeWord(string text, bool foldCase) =>
        foldCase ? text.Normalize(NormalizationForm.FormD).ToLowerInvariant() : text.Normalize(NormalizationForm.FormD);

    private static HashSet<string>? TryExtractWordFilter(string? where, bool foldCase)
    {
        if (string.IsNullOrWhiteSpace(where) || !QueryExprText.TryParse(where, out var expr, out _)) return null;
        return ExtractWords(expr, foldCase);
    }

    private static HashSet<string>? ExtractWords(QueryExpr expr, bool foldCase) => expr switch
    {
        QueryField field when field.Field == "word" && field.Op == QueryOps.Eq && field.Value is string text =>
            new HashSet<string>([NormalizeWord(text, foldCase)], StringComparer.Ordinal),
        QueryField field when field.Field == "word" && field.Op == QueryOps.In && field.Value is string[] list =>
            new HashSet<string>(list.Select(item => NormalizeWord(item, foldCase)), StringComparer.Ordinal),
        QueryAnd and => IntersectWordSets(and.Items.Select(item => ExtractWords(item, foldCase))),
        QueryOr or => UnionWordSets(or.Items.Select(item => ExtractWords(item, foldCase))),
        _ => null,
    };

    private static HashSet<string>? IntersectWordSets(IEnumerable<HashSet<string>?> branchSets)
    {
        HashSet<string>? result = null;
        foreach (var set in branchSets)
        {
            if (set is null) continue;
            if (result is null) result = new HashSet<string>(set, StringComparer.Ordinal);
            else result.IntersectWith(set);
        }
        return result;
    }

    private static HashSet<string>? UnionWordSets(IEnumerable<HashSet<string>?> branchSets)
    {
        HashSet<string>? result = null;
        foreach (var set in branchSets)
        {
            if (set is null) return null;
            if (result is null) result = new HashSet<string>(set, StringComparer.Ordinal);
            else result.UnionWith(set);
        }
        return result;
    }

    private static SubjectRow AssessmentRow(string wordNfc, string rawWord, ParseAnalysis analysis, int index,
        IReadingCauseSource? causes, out bool completeSignature)
    {
        var signatureNode = AssessmentSignatureNode(analysis, out completeSignature, out var entries, out var flatSignature);
        var repeats = AssessmentRepeats(analysis);
        var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
        {
            ["word"] = wordNfc, ["case"] = null, ["signature"] = signatureNode, ["count"] = 1L, ["side"] = null, ["bucket"] = null,
            ["change"] = new JsonArray(), ["mechanism"] = null, ["sense-before"] = null, ["sense-after"] = null,
            ["change-id"] = null, ["group"] = null, ["alert"] = null,
            ["morph"] = new JsonArray([.. entries.Select(item => (JsonNode)item)]),
            ["entry"] = new JsonArray([.. entries.Distinct(StringComparer.Ordinal).Select(item => (JsonNode)item)]),
        };
        var flats = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["signature"] = [flatSignature],
            ["sense-before"] = [],
            ["sense-after"] = [],
            ["slot"] = causes is null || analysis.Signature is null ? [] : Slots(analysis.Signature, causes),
            [FormClassColumn] = causes is null || analysis.Signature is null ? [] : FormClasses(analysis.Signature, causes),
        };
        if (repeats is { Count: > 0 })
        {
            values["repeats"] = new JsonArray([.. repeats.Select(item => (JsonNode)item)]);
            flats["repeats"] = repeats;
        }
        return new SubjectRow($"{wordNfc}\0{rawWord}\0{index:D6}", values, flats);
    }

    private static JsonNode AssessmentSignatureNode(ParseAnalysis analysis, out bool completeSignature,
        out string[] entries, out string flatSignature)
    {
        if (analysis.Signature is { } signature && ReadingManifestFormat.IsComplete(signature))
        {
            completeSignature = true;
            entries = [.. signature.Morphemes.Select(morph => morph.EntryId ?? "")];
            flatSignature = string.Join(" + ", entries);
            return JsonNode.Parse(ReadingManifestFormat.ToElement(signature).GetRawText())!;
        }

        completeSignature = false;
        if (analysis.Signature is { } partial)
        {
            var items = new JsonArray();
            var entryList = new List<string>(partial.Morphemes.Length);
            var flatParts = new List<string>(partial.Morphemes.Length);
            for (var i = 0; i < partial.Morphemes.Length; i++)
            {
                var morph = partial.Morphemes[i];
                var features = new JsonObject();
                foreach (var feature in morph.FeatureValues)
                {
                    var key = FeatureRoleName(feature.Role) + ":" + string.Join("/", feature.FeaturePath);
                    features[key] = string.Join(",", feature.ValueIds.Order(StringComparer.Ordinal));
                }
                var obj = new JsonObject
                {
                    ["allomorphId"] = morph.AllomorphId,
                    ["entryId"] = morph.EntryId,
                    ["features"] = features,
                    ["isStem"] = morph.IsStem,
                    ["msaId"] = morph.MsaId,
                };
                if (morph.SenseStatus == ReadingSenseStatus.Ambiguous)
                    obj["senseCandidates"] = new JsonArray([.. morph.SenseCandidates.Order(StringComparer.Ordinal).Select(id => (JsonNode)id)]);
                else
                    obj["senseId"] = morph.SenseId;
                if (morph.InflectionTypeId is not null) obj["inflectionTypeId"] = morph.InflectionTypeId;
                if (morph.Derivation is { } derivation)
                    obj["derivation"] = new JsonObject
                    {
                        ["fromCategoryId"] = derivation.FromCategoryId,
                        ["toCategoryId"] = derivation.ToCategoryId,
                    };
                var guessed = i < analysis.Morphs.Count ? analysis.Morphs[i].GuessedString : null;
                if (guessed is not null) obj["guessedString"] = guessed;
                items.Add(obj);
                if (morph.EntryId is { Length: > 0 } entryId) entryList.Add(entryId);
                flatParts.Add(morph.EntryId ?? morph.MsaId ?? morph.AllomorphId ?? guessed ?? "?");
            }
            entries = [.. entryList];
            flatSignature = string.Join(" + ", flatParts);
            return items;
        }

        var fallback = new JsonArray();
        var fallbackParts = new List<string>(analysis.Morphs.Count);
        foreach (var morph in analysis.Morphs)
        {
            var allomorphId = CanonicalOrRaw(morph.Form);
            var msaId = CanonicalOrRaw(morph.Msa);
            var obj = new JsonObject
            {
                ["allomorphId"] = allomorphId,
                ["entryId"] = null,
                ["features"] = new JsonObject(),
                ["msaId"] = msaId,
            };
            if (morph.InflType is not null) obj["inflectionTypeId"] = CanonicalOrRaw(morph.InflType);
            if (morph.GuessedString is not null) obj["guessedString"] = morph.GuessedString;
            fallback.Add(obj);
            fallbackParts.Add(allomorphId ?? morph.GuessedString ?? msaId ?? "?");
        }
        entries = [];
        flatSignature = string.Join(" + ", fallbackParts);
        return fallback;
    }

    private static IReadOnlyList<string>? AssessmentRepeats(ParseAnalysis analysis)
    {
        if (analysis.Occurrences is not { Count: > 0 } occurrences) return null;
        if (!ShownMorphs.Adds(analysis.Morphs, occurrences, m => m.Msa, analysis.Morphs.Any(m => m.GuessedString is not null)))
            return null;
        var entryByMorph = new Dictionary<(string? Form, string? Msa, string? InflType, string? Guessed), string>();
        if (analysis.Signature is { } sig && sig.Morphemes.Length == analysis.Morphs.Count)
        {
            for (var i = 0; i < analysis.Morphs.Count; i++)
            {
                if (sig.Morphemes[i].EntryId is not { Length: > 0 } entryId) continue;
                var m = analysis.Morphs[i];
                entryByMorph.TryAdd((m.Form, m.Msa, m.InflType, m.GuessedString), entryId);
            }
        }
        return [.. occurrences.Select(list => string.Join(" + ", list.Select(m =>
            entryByMorph.GetValueOrDefault((m.Form, m.Msa, m.InflType, m.GuessedString))
            ?? CanonicalOrRaw(m.Form) ?? m.GuessedString ?? CanonicalOrRaw(m.Msa) ?? "?")))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    private static string? CanonicalOrRaw(string? value) =>
        value is not null && Guid.TryParse(value, out var guid) && guid != Guid.Empty
            ? CanonicalId.FromGuid(guid).Value
            : value;

    private static string FeatureRoleName(ReadingFeatureRole role) => role switch
    {
        ReadingFeatureRole.Stem => "stem",
        ReadingFeatureRole.Inflection => "inflection",
        ReadingFeatureRole.DerivationInput => "derivation-input",
        ReadingFeatureRole.DerivationOutput => "derivation-output",
        _ => "derivational-step",
    };

    private static CommandOutcome<JsonObject> Measured(SubjectQueryRequest request, SubjectQuery query, SubjectOut? output, QueryState source,
        SubjectPlan plan, (SIL.Motif.Host.Gdr.GuideLinkIndex Index, SIL.LCModel.LcmCache Cache, SIL.Motif.Host.Gdr.GuidePatternMatcher Patterns)? guides, Actor actor)
    {
        var subject = ReadSubjects.Readings;
        var next = subject.Example;
        var needed = plan.Needed;
        return TrialReadingDelta.ReadMeasured(request.ProjectPath!, source.Value, needed.Contains("slot") || needed.Contains(FormClassColumn),
            request.Vs is not null, patterns: true, measure =>
            {
                if ((needed.Contains("slot") || needed.Contains(FormClassColumn)) && measure.Causes is { CanNameSlots: false })
                    return SubjectEngine.Refuse<JsonObject>(subject, "Slots and form classes are read from the current Baseline's project copy, which could not be opened. Group by entry, or take a new Baseline.", "group", [], next);
                IReadOnlyDictionary<string, string>? alerts = null;
                if (needed.Contains("alert"))
                {
                    var read = measure.Alerts.Value;
                    if (read.Result is null)
                        return SubjectEngine.Refuse<JsonObject>(subject, read.Unavailable!, "alert", [], next);
                    alerts = read.Result.ByChange;
                }
                var result = SubjectEngine.Run(plan, Rows(measure, alerts, guides is { } g ? (signature, word) => SectionsOf(signature, word, g.Cache, g.Index) : null,
                    guides is { } p ? (form, retired) => PatternsOf(p.Patterns, retired ? form.BeforeReadings : form.AfterReadings) : null));
                if (!result.Succeeded) return CommandOutcome<JsonObject>.Refused(result.Refusal!);
                var header = new JsonObject
                {
                    ["in"] = source.ToString(), ["at"] = source.ToString(), ["jobId"] = measure.Receipt.JobId,
                    ["counts"] = JsonSerializer.SerializeToNode(measure.Measured.Counts, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                    ["limitations"] = new JsonArray([.. measure.Measured.Limitations.Select(item => (JsonNode)item)]),
                };
                if (request.Vs is not null) header["vs"] = "baseline";
                return output is null
                    ? CommandOutcome<JsonObject>.Success(SubjectEngine.Page(plan, result.Value!, header))
                    : SubjectRunner.WriteOut(plan, result.Value!, output, actor, header);
            }, changedOnly: true);
    }

    /// <summary>The sections that link a morph of the Reading or name its word, in outline order.</summary>
    private static IReadOnlyList<SIL.Motif.Host.Gdr.GuideSection> SectionsOf(SIL.Motif.Contract.HandAnalysis.ReadingSignature signature, string word,
        SIL.LCModel.LcmCache cache, SIL.Motif.Host.Gdr.GuideLinkIndex index)
    {
        var found = new HashSet<SIL.Motif.Host.Gdr.GuideSection>();
        foreach (var morph in signature.Morphemes)
            foreach (var id in new[] { morph.EntryId, morph.MsaId, morph.AllomorphId })
                if (id is not null && SIL.Motif.Contract.Ids.CanonicalId.TryParse(id, out var parsed))
                    found.UnionWith(index.SectionsFor(cache, parsed.ToGuid()));
        found.UnionWith(index.SectionsForWord(word));
        return [.. index.Sections.Where(found.Contains)];
    }

    /// <summary>The column that names the approved ambiguity patterns covering a Reading's word (#1467).</summary>
    internal const string PatternColumn = "pattern";

    // Each Reading becomes a WordReading for the one matcher.
    private static IReadOnlyList<string> PatternsOf(SIL.Motif.Host.Gdr.GuidePatternMatcher matcher, IReadOnlyList<SIL.Motif.Contract.HandAnalysis.ReadingSignature> readings) =>
        [.. matcher.Cover([.. readings.Select(reading => new SIL.Motif.Contract.Query.Readings.WordReading([.. reading.Morphemes.Select(morph =>
            new SIL.Motif.Contract.Query.Readings.ReadingMorph(morph.AllomorphId ?? "", morph.MsaId ?? "", "", SIL.Motif.Contract.Query.Readings.MorphPlace.NotRecorded, morph.InflectionTypeId, morph.EntryId,
                (morph.IsStem ? SIL.Motif.Contract.Query.Readings.MorphKinds.Stem : "affix")))]))])
            .Select(pattern => SIL.Motif.Contract.Ids.CanonicalId.FromGuid(pattern.Id).Value)];

    /// <summary>Every row of the Trial's delta: a row per retired Reading, per added Reading and per sense change.</summary>
    internal static IEnumerable<SubjectRow> Rows(TrialReadingDelta.TrialMeasure measure, IReadOnlyDictionary<string, string>? alerts = null,
        Func<SIL.Motif.Contract.HandAnalysis.ReadingSignature, string, IReadOnlyList<SIL.Motif.Host.Gdr.GuideSection>>? guideOf = null,
        Func<ReadingDeltaForm, bool, IReadOnlyList<string>>? patternOf = null)
    {
        foreach (var form in measure.Measured.Forms)
        {
            var changes = new JsonArray([.. form.Classes.Order(StringComparer.Ordinal).Select(item => (JsonNode)item)]);
            var index = 0;
            foreach (var (readings, retired) in new[] { (form.Retired, true), (form.Added, false) })
            {
                var other = (retired ? form.Added : form.Retired).Select(item => item.Signature).ToArray();
                var ordered = readings.OrderBy(item => ReadingManifestFormat.Key(item.Signature), StringComparer.Ordinal).ToArray();
                var mechanisms = ReadingMechanisms.ClassifyWithChange([.. ordered.Select(item => item.Signature)], other, retired, form.EntryMerges);
                for (var i = 0; i < ordered.Length; i++)
                    yield return Row(form, changes, ordered[i].Signature, ordered[i].Count, retired ? "retired" : "added", mechanisms[i].Mechanism, null, null, ++index, measure, alerts, guideOf, patternOf);
            }
            foreach (var (before, after, count) in form.SenseChanges ?? [])
                yield return Row(form, changes, after, count, null, null, before, after, ++index, measure, alerts, guideOf, patternOf);
        }
    }

    private static SubjectRow Row(ReadingDeltaForm form, JsonArray changes, SIL.Motif.Contract.HandAnalysis.ReadingSignature signature, long count,
        string? side, string? mechanism, SIL.Motif.Contract.HandAnalysis.ReadingSignature? before, SIL.Motif.Contract.HandAnalysis.ReadingSignature? after,
        int index, TrialReadingDelta.TrialMeasure measure, IReadOnlyDictionary<string, string>? alerts,
        Func<SIL.Motif.Contract.HandAnalysis.ReadingSignature, string, IReadOnlyList<SIL.Motif.Host.Gdr.GuideSection>>? guideOf,
        Func<ReadingDeltaForm, bool, IReadOnlyList<string>>? patternOf)
    {
        var changeId = before is null ? ReadingChangeIds.Of(form.Word, side!, signature) : ReadingChangeIds.OfSense(form.Word, before, after!);
        static JsonNode? Node(SIL.Motif.Contract.HandAnalysis.ReadingSignature? item) =>
            item is null ? null : JsonNode.Parse(ReadingManifestFormat.ToElement(item).GetRawText());
        var entries = signature.Morphemes.Select(morph => morph.EntryId ?? "").ToArray();
        var repeats = (side == "retired" ? form.BeforeRepeats : form.AfterRepeats).GetValueOrDefault(signature.Id);
        var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
        {
            ["word"] = form.Word, ["case"] = form.CaseKey, ["signature"] = Node(signature), ["count"] = count, ["side"] = side, ["bucket"] = side ?? "sense",
            ["change"] = changes.DeepClone(), ["mechanism"] = mechanism, ["sense-before"] = Node(before), ["sense-after"] = Node(after),
            ["change-id"] = changeId,
            ["group"] = before is null ? ReadingChangeIds.GroupOf(side!, signature) : ReadingChangeIds.GroupOfSense(before, after!),
            ["alert"] = alerts?.GetValueOrDefault(changeId),
            ["morph"] = new JsonArray([.. entries.Select(item => (JsonNode)item)]),
            ["entry"] = new JsonArray([.. entries.Distinct(StringComparer.Ordinal).Select(item => (JsonNode)item)]),
        };
        var flats = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["signature"] = [string.Join(" + ", entries)],
            ["sense-before"] = before is null ? [] : [ReadingManifestFormat.Key(before)],
            ["sense-after"] = after is null ? [] : [ReadingManifestFormat.Key(after)],
            ["slot"] = measure.Causes is null ? [] : Slots(signature, measure.Causes),
            [FormClassColumn] = measure.Causes is null ? [] : FormClasses(signature, measure.Causes),
        };
        if (repeats is not null)
        {
            values["repeats"] = new JsonArray([.. repeats.Select(item => (JsonNode)item)]);
            flats["repeats"] = repeats;
        }
        if (guideOf is not null)
        {
            var sections = guideOf(signature, form.Word);
            values[GuideSubject.Column] = new JsonArray([.. sections.Select(section => (JsonNode)GuideSubject.Cell(section))]);
            flats[GuideSubject.Column] = GuideSubject.Flat(sections);
        }
        if (patternOf is not null)
        {
            var patterns = SIL.Motif.Host.Gdr.GuidePatternRules.Cell(patternOf(form, side == "retired"));
            values[PatternColumn] = new JsonArray([.. patterns.Select(id => (JsonNode)id)]);
            flats[PatternColumn] = patterns;
        }
        return new SubjectRow($"{form.Word}\0{form.CaseKey}\0{side}\0{index:D6}", values, flats);
    }

    /// <summary>The column that names the inflection classes the Reading's affix allomorphs are restricted to (#977).</summary>
    internal const string FormClassColumn = "form-class";

    // Classes of inflectional affixes only; stems and derivational affixes name none, as HermitCrab ignores them.
    internal static IReadOnlyList<string> FormClasses(SIL.Motif.Contract.HandAnalysis.ReadingSignature signature, IReadingCauseSource source)
    {
        var seen = new List<string>();
        foreach (var morph in signature.Morphemes.Where(item => !item.IsStem))
        {
            if (morph.MsaId is { } msaId && source.Slots(msaId) is [{ Id: ReadingDeltaGroupings.Derivational }]) continue;
            var classes = morph.AllomorphId is { } allomorph ? source.FormClasses(allomorph) : null;
            if (classes is null || classes.Count == 0) seen.Add(classes is null ? ReadingDeltaGroupings.UnknownForm : ReadingDeltaGroupings.NoFormClass);
            else seen.AddRange(classes.Select(cls => cls.Id));
        }
        return [.. seen.Distinct(StringComparer.Ordinal)];
    }

    // The distinct slots the Reading's affixes fill; a stem names none.
    private static IReadOnlyList<string> Slots(SIL.Motif.Contract.HandAnalysis.ReadingSignature signature, IReadingCauseSource source)
    {
        var seen = new List<string>();
        foreach (var morph in signature.Morphemes.Where(item => !item.IsStem))
        {
            var slots = morph.MsaId is { } msa ? source.Slots(msa) : null;
            if (slots is null || slots.Count == 0) seen.Add(slots is null ? ReadingDeltaGroupings.UnknownMsa : ReadingDeltaGroupings.NoSlot);
            else seen.AddRange(slots.Select(slot => slot.Id));
        }
        return [.. seen.Distinct(StringComparer.Ordinal)];
    }
}
