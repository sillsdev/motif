using System.Globalization;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Texts;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;

namespace SIL.Motif.Host.Review;

/// <summary>
/// Shared analyzer that finds words across project Texts and dictionary example sentences whose readings
/// relied on removed entries, removed senses, or shortened sense glosses. Strictly informational: never gates.
/// </summary>
public static class MeaningLossFinder
{
    private static readonly char[] GlossSeparators = [',', ';', '/'];

    /// <summary>One gloss part with its normalized comparison key and original display text.</summary>
    public readonly record struct GlossPart(string Ws, string Key, string Display);

    /// <summary>One changed/removed target extracted from a Proposal's expected effects.</summary>
    public sealed record TargetChange(
        MeaningLossKind Kind,
        string TargetId,
        string? EntryId,
        string Headword,
        IReadOnlyList<GlossPart> Dropped,
        IReadOnlyDictionary<string, IReadOnlyList<GlossPart>> DroppedBySense);

    /// <summary>Extracted targets, removed object IDs, and per-sense gloss overlays from a Proposal's effects.</summary>
    public sealed record Extracted(
        IReadOnlyList<TargetChange> Targets,
        IReadOnlySet<string> RemovedSenseIds,
        IReadOnlySet<string> RemovedEntryIds,
        IReadOnlyDictionary<string, Dictionary<string, string>> GlossOverlays)
    {
        public bool HasAnyChange => Targets.Count > 0;
        public bool HasStructuralRemoval => RemovedSenseIds.Count > 0 || RemovedEntryIds.Count > 0;
    }

    /// <summary>Splits a single gloss string on <c>,</c>, <c>;</c>, and <c>/</c>, NFC-normalizing and case-folding keys.</summary>
    public static IReadOnlyList<(string Key, string Display)> SplitGlossParts(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var nfc = text.Normalize(NormalizationForm.FormC).Trim();
        if (nfc.Length == 0 || nfc.StartsWith("***", StringComparison.Ordinal)) return [];
        var result = new List<(string Key, string Display)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in nfc.Split(GlossSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.Length == 0 || raw.StartsWith("***", StringComparison.Ordinal)) continue;
            var key = raw.ToLowerInvariant();
            if (seen.Add(key))
                result.Add((key, raw));
        }
        return result;
    }

    /// <summary>Extracts removed entries, removed senses, and dropped gloss parts from a Proposal's expected effects.</summary>
    public static Extracted Extract(
        IReadOnlyList<ExpectedEffect> effects,
        LcmCache? beforeCache = null,
        LcmCache? afterCache = null)
    {
        ArgumentNullException.ThrowIfNull(effects);
        var targets = new List<TargetChange>();
        var removedSenseIds = new HashSet<string>(StringComparer.Ordinal);
        var removedEntryIds = new HashSet<string>(StringComparer.Ordinal);

        // Track net gloss edits per sense (first before, latest after) across multiple ops in one Proposal.
        var glossBefore = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var glossAfter = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var pendingMerges = new List<(string MergedId, string IntoId, string Headword, Dictionary<string, string> MergedGloss, Dictionary<string, string> IntoGloss)>();
        var pendingRemovedObjects = new List<(string Id, string ClassName)>();

        foreach (var effect in effects)
        {
            var field = effect.Field;
            if (string.Equals(field, SnapshotFields.LexSenseGloss, StringComparison.Ordinal))
            {
                var senseId = NormalizeId(effect.CanonicalId.Value);
                if (senseId is null) continue;
                var beforeMap = GetOrCreate(glossBefore, senseId);
                var afterMap = GetOrCreate(glossAfter, senseId);
                foreach (var ws in effect.Before.Keys.Union(effect.After.Keys, StringComparer.Ordinal))
                {
                    if (!beforeMap.ContainsKey(ws))
                        beforeMap[ws] = effect.Before.TryGetValue(ws, out var b) ? b : "";
                    afterMap[ws] = effect.After.TryGetValue(ws, out var a) ? a : "";
                }
            }
            else if (string.Equals(field, SnapshotFields.LexEntrySenses, StringComparison.Ordinal) ||
                     string.Equals(field, SnapshotFields.LexSenseSubsenses, StringComparison.Ordinal))
            {
                if (effect.Preview is not { ValueKind: JsonValueKind.Object } preview) continue;
                ExtractSenseEffectPreview(preview, beforeCache, targets, removedSenseIds, pendingMerges);
            }
            else if (string.Equals(field, SnapshotFields.LexDbEntries, StringComparison.Ordinal))
            {
                if (effect.Preview is not { ValueKind: JsonValueKind.Object } preview) continue;
                ExtractEntryRemovePreview(preview, targets, removedSenseIds, removedEntryIds);
            }
            else if (string.Equals(field, RemovedObjectViews.Field, StringComparison.Ordinal))
            {
                foreach (var (idText, className) in effect.Before)
                {
                    if (className is not ("LexEntry" or "LexSense")) continue;
                    var id = NormalizeId(idText);
                    if (id is not null) pendingRemovedObjects.Add((id, className));
                }
            }
        }

        // Net gloss edits (skip senses that were also removed in the same Proposal).
        foreach (var (senseId, beforeMap) in glossBefore)
        {
            if (removedSenseIds.Contains(senseId)) continue;
            var afterMap = glossAfter.GetValueOrDefault(senseId);
            var dropped = ComputeDropped(beforeMap, afterMap);
            if (dropped.Count == 0) continue;
            var (entryId, headword) = ResolveSenseOwner(senseId, beforeCache, afterCache);
            if (entryId is not null && removedEntryIds.Contains(entryId)) continue;
            targets.Add(new TargetChange(
                MeaningLossKind.GlossEdited,
                senseId,
                entryId,
                headword,
                dropped,
                new Dictionary<string, IReadOnlyList<GlossPart>>(StringComparer.Ordinal) { [senseId] = dropped }));
        }

        // Forced sense merges: compare against the surviving sense's actual after gloss (or overlay).
        foreach (var (mergedId, intoId, headword, mergedGloss, intoGloss) in pendingMerges)
        {
            removedSenseIds.Add(mergedId);
            Dictionary<string, string>? actualAfter = null;
            if (afterCache is not null && TryFindSense(afterCache, intoId) is { } survivingSense)
                actualAfter = ReadGlossMap(afterCache, survivingSense);
            else if (glossAfter.TryGetValue(intoId, out var overlay))
                actualAfter = overlay;
            if (actualAfter is null) continue;

            var mergedDropped = ComputeDropped(mergedGloss, actualAfter);
            if (mergedDropped.Count > 0)
            {
                var (entryId, resolvedHeadword) = ResolveSenseOwner(intoId, beforeCache, afterCache);
                var name = !string.IsNullOrEmpty(headword) ? headword : resolvedHeadword;
                targets.Add(new TargetChange(
                    MeaningLossKind.RemovedSense,
                    mergedId,
                    entryId,
                    name,
                    mergedDropped,
                    new Dictionary<string, IReadOnlyList<GlossPart>>(StringComparer.Ordinal) { [mergedId] = mergedDropped }));
            }
        }

        // Cascade removals not already reported via explicit remove previews.
        foreach (var (id, className) in pendingRemovedObjects)
        {
            if (className == "LexSense")
            {
                if (!removedSenseIds.Add(id)) continue;
                if (beforeCache is null || TryFindSense(beforeCache, id) is not { } sense) continue;
                var dropped = AllGlossParts(ReadGlossMap(beforeCache, sense));
                if (dropped.Count == 0) continue;
                var entry = EntryOf(sense);
                var entryId = entry is null ? null : CanonicalId.FromGuid(entry.Guid).Value;
                if (entryId is not null && removedEntryIds.Contains(entryId)) continue;
                targets.Add(new TargetChange(
                    MeaningLossKind.RemovedSense,
                    id,
                    entryId,
                    entry?.HeadWord?.Text ?? "",
                    dropped,
                    new Dictionary<string, IReadOnlyList<GlossPart>>(StringComparer.Ordinal) { [id] = dropped }));
            }
            else if (className == "LexEntry")
            {
                if (!removedEntryIds.Add(id)) continue;
                if (beforeCache is null || TryFindEntry(beforeCache, id) is not { } entry) continue;
                var bySense = new Dictionary<string, IReadOnlyList<GlossPart>>(StringComparer.Ordinal);
                var allDropped = new List<GlossPart>();
                var seen = new HashSet<(string Ws, string Key)>();
                foreach (var sense in entry.AllSenses)
                {
                    var senseId = CanonicalId.FromGuid(sense.Guid).Value;
                    removedSenseIds.Add(senseId);
                    var parts = AllGlossParts(ReadGlossMap(beforeCache, sense));
                    if (parts.Count == 0) continue;
                    bySense[senseId] = parts;
                    foreach (var part in parts)
                        if (seen.Add((part.Ws, part.Key)))
                            allDropped.Add(part);
                }
                if (allDropped.Count == 0) continue;
                targets.Add(new TargetChange(
                    MeaningLossKind.RemovedEntry,
                    id,
                    id,
                    entry.HeadWord?.Text ?? "",
                    allDropped,
                    bySense));
            }
        }

        return new Extracted(targets, removedSenseIds, removedEntryIds, glossAfter);
    }

    /// <summary>Builds a map from NFD word spelling to its per-Text (and dictionary example) occurrence counts.</summary>
    public static Dictionary<string, List<MeaningLossText>> BuildWordTexts(
        IReadOnlyList<ProjectTextSummary> texts,
        IReadOnlyDictionary<string, int>? exampleWordCounts = null)
    {
        var byWord = new Dictionary<string, Dictionary<string, long>>(StringComparer.Ordinal);
        void Add(string word, string title, long count)
        {
            if (count <= 0 || string.IsNullOrEmpty(word)) return;
            var key = word.Normalize(NormalizationForm.FormD);
            if (!byWord.TryGetValue(key, out var sources))
                byWord[key] = sources = new Dictionary<string, long>(StringComparer.Ordinal);
            sources[title] = sources.GetValueOrDefault(title) + count;
        }

        foreach (var text in texts)
            foreach (var (word, count) in text.OccurrencesByWord)
                Add(word, text.Title, count);

        if (exampleWordCounts is not null)
            foreach (var (word, count) in exampleWordCounts)
                Add(word, MeaningLossSummary.DictionaryExamplesLabel, count);

        var result = new Dictionary<string, List<MeaningLossText>>(byWord.Count, StringComparer.Ordinal);
        foreach (var (word, sources) in byWord)
            result[word] = sources
                .Select(pair => new MeaningLossText(pair.Key, pair.Value))
                .OrderByDescending(item => item.Uses)
                .ThenBy(item => item.Title, StringComparer.Ordinal)
                .ToList();
        return result;
    }

    /// <summary>
    /// Creates a cached lookup of post-Proposal gloss-part keys <c>(ws, key)</c> for a sense ID.
    /// For an after-state cache pass null for overlays and removed sets; for a before-state Baseline cache pass all three.
    /// </summary>
    public static Func<string, IReadOnlySet<(string Ws, string Key)>> CreateGlossPartLookup(
        LcmCache cache,
        IReadOnlyDictionary<string, Dictionary<string, string>>? glossOverlays = null,
        IReadOnlySet<string>? removedSenseIds = null,
        IReadOnlySet<string>? removedEntryIds = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var memo = new Dictionary<string, IReadOnlySet<(string Ws, string Key)>>(StringComparer.Ordinal);
        return senseId =>
        {
            if (memo.TryGetValue(senseId, out var cached)) return cached;
            if (removedSenseIds?.Contains(senseId) == true)
                return memo[senseId] = EmptyPartKeys;
            if (TryFindSense(cache, senseId) is not { } sense)
                return memo[senseId] = EmptyPartKeys;
            if (removedEntryIds is { Count: > 0 } && EntryOf(sense) is { } owner &&
                removedEntryIds.Contains(CanonicalId.FromGuid(owner.Guid).Value))
                return memo[senseId] = EmptyPartKeys;
            var map = ReadGlossMap(cache, sense);
            if (glossOverlays is not null && glossOverlays.TryGetValue(senseId, out var overlay))
                foreach (var (ws, text) in overlay)
                {
                    if (string.IsNullOrEmpty(text)) map.Remove(ws);
                    else map[ws] = text;
                }
            var keys = new HashSet<(string Ws, string Key)>();
            foreach (var (ws, text) in map)
                foreach (var (key, _) in SplitGlossParts(text))
                    keys.Add((ws, key));
            return memo[senseId] = keys;
        };
    }

    /// <summary>Filters out before readings that reference a removed sense or removed entry (for un-reparsed estimates).</summary>
    public static IReadOnlyList<ReadingSignature> FilterSurviving(
        IReadOnlyList<ReadingSignature> before,
        IReadOnlySet<string> removedSenseIds,
        IReadOnlySet<string> removedEntryIds)
    {
        if (before.Count == 0 || (removedSenseIds.Count == 0 && removedEntryIds.Count == 0)) return before;
        var kept = new List<ReadingSignature>(before.Count);
        foreach (var reading in before)
        {
            var removed = false;
            foreach (var morph in reading.Morphemes)
            {
                if (morph.EntryId is not null && removedEntryIds.Contains(morph.EntryId))
                {
                    removed = true;
                    break;
                }
                if (morph.SenseId is not null && removedSenseIds.Contains(morph.SenseId))
                {
                    removed = true;
                    break;
                }
                if (morph.SenseId is null && morph.SenseCandidates.Length > 0 &&
                    morph.SenseCandidates.All(removedSenseIds.Contains))
                {
                    removed = true;
                    break;
                }
            }
            if (!removed) kept.Add(reading);
        }
        return kept;
    }

    /// <summary>Analyzes all project words against extracted meaning-loss targets and returns null when there are no targets.</summary>
    public static MeaningLossSummary? Analyze(
        Extracted extracted,
        IReadOnlyList<ProjectTextSummary> texts,
        IReadOnlyDictionary<string, int>? exampleWordCounts,
        Func<string, IReadOnlyList<ReadingSignature>?> beforeReadings,
        Func<string, (IReadOnlyList<ReadingSignature>? Readings, bool Measured)> afterReadings,
        Func<string, IReadOnlySet<(string Ws, string Key)>> afterGlossParts,
        bool readingsAvailable,
        int changesCap,
        int wordsCap,
        string? sourceNote = null)
    {
        ArgumentNullException.ThrowIfNull(extracted);
        if (!extracted.HasAnyChange) return null;

        if (!readingsAvailable)
        {
            var emptyChanges = extracted.Targets
                .OrderBy(t => t.TargetId, StringComparer.Ordinal)
                .Take(changesCap)
                .Select(t => new MeaningLossChange(
                    t.Kind,
                    t.TargetId,
                    t.EntryId,
                    t.Headword,
                    t.Dropped.Select(p => new MeaningLossGlossPart(p.Ws, p.Display)).ToArray(),
                    0,
                    null,
                    0,
                    null,
                    []))
                .ToArray();
            return new MeaningLossSummary(
                emptyChanges,
                extracted.Targets.Count,
                Math.Max(0, extracted.Targets.Count - emptyChanges.Length),
                0,
                null,
                0,
                null,
                ReadingsAvailable: false,
                sourceNote ?? "No saved readings were available to check which words read through the changed senses.");
        }

        // Build lookup indexes from senseId / entryId -> list of matching TargetChange entries.
        var bySense = new Dictionary<string, List<(TargetChange Target, IReadOnlyList<GlossPart> Parts)>>(StringComparer.Ordinal);
        var byEntry = new Dictionary<string, List<TargetChange>>(StringComparer.Ordinal);
        foreach (var target in extracted.Targets)
        {
            foreach (var (senseId, parts) in target.DroppedBySense)
            {
                if (!bySense.TryGetValue(senseId, out var list))
                    bySense[senseId] = list = [];
                list.Add((target, parts));
            }
            if (target.Kind == MeaningLossKind.RemovedEntry && target.EntryId is { } entryId)
            {
                if (!byEntry.TryGetValue(entryId, out var list))
                    byEntry[entryId] = list = [];
                list.Add(target);
            }
        }

        var wordTexts = BuildWordTexts(texts, exampleWordCounts);
        var wordsByTarget = new Dictionary<TargetChange, List<MeaningLossWord>>();
        foreach (var target in extracted.Targets) wordsByTarget[target] = [];

        var allAffectedWords = new Dictionary<string, (long? Uses, bool NowhereElse)>(StringComparer.Ordinal);
        var anyEstimated = false;

        foreach (var (nfdWord, textList) in wordTexts)
        {
            var bReadings = beforeReadings(nfdWord);
            if (bReadings is null || bReadings.Count == 0) continue;

            // Collect which targets (and which specific dropped parts) this word's before readings touch.
            Dictionary<TargetChange, List<GlossPart>>? matched = null;
            Dictionary<TargetChange, HashSet<(string Ws, string Key)>>? matchedKeys = null;
            void AddMatch(TargetChange target, IReadOnlyList<GlossPart> parts)
            {
                matched ??= [];
                matchedKeys ??= [];
                if (!matched.TryGetValue(target, out var list))
                {
                    matched[target] = list = [];
                    matchedKeys[target] = [];
                }
                var seen = matchedKeys[target];
                foreach (var part in parts)
                    if (seen.Add((part.Ws, part.Key)))
                        list.Add(part);
            }

            foreach (var reading in bReadings)
            {
                foreach (var morph in reading.Morphemes)
                {
                    var senseMatched = false;
                    if (morph.SenseId is not null && bySense.TryGetValue(morph.SenseId, out var exactTargets))
                    {
                        senseMatched = true;
                        foreach (var (target, parts) in exactTargets) AddMatch(target, parts);
                    }
                    else if (morph.SenseId is null && morph.SenseCandidates.Length > 0)
                    {
                        foreach (var candidate in morph.SenseCandidates)
                        {
                            if (!bySense.TryGetValue(candidate, out var candTargets)) continue;
                            senseMatched = true;
                            foreach (var (target, parts) in candTargets) AddMatch(target, parts);
                        }
                    }
                    if (!senseMatched && morph.EntryId is not null && byEntry.TryGetValue(morph.EntryId, out var entryTargets))
                        foreach (var target in entryTargets) AddMatch(target, target.Dropped);
                }
            }

            if (matched is null) continue;

            var (aReadings, afterMeasured) = afterReadings(nfdWord);
            if (!afterMeasured) anyEstimated = true;
            var surviving = aReadings ?? [];
            var afterKeys = new HashSet<(string Ws, string Key)>();
            foreach (var reading in surviving)
                foreach (var morph in reading.Morphemes)
                {
                    if (morph.SenseId is not null)
                        afterKeys.UnionWith(afterGlossParts(morph.SenseId));
                    else if (morph.SenseCandidates.Length > 0)
                        foreach (var candidate in morph.SenseCandidates)
                            afterKeys.UnionWith(afterGlossParts(candidate));
                }

            var displayWord = nfdWord.Normalize(NormalizationForm.FormC);
            long? totalWordUses = textList.Count == 0 ? null : textList.Sum(t => t.Uses);
            var cappedTexts = textList.Take(MeaningLossSummary.TextsPerWordKept).ToArray();
            int? afterReadingCount = aReadings is null ? null : surviving.Count;
            var wordNowhereElse = false;

            foreach (var (target, droppedParts) in matched)
            {
                var missing = droppedParts
                    .Where(p => !afterKeys.Contains((p.Ws, p.Key)))
                    .Select(p => new MeaningLossGlossPart(p.Ws, p.Display))
                    .ToArray();
                var nowhereElse = missing.Length > 0;
                wordNowhereElse |= nowhereElse;
                wordsByTarget[target].Add(new MeaningLossWord(
                    displayWord,
                    totalWordUses,
                    nowhereElse,
                    afterMeasured,
                    afterReadingCount,
                    cappedTexts,
                    textList.Count,
                    missing));
            }

            if (!allAffectedWords.TryGetValue(displayWord, out var prev))
                allAffectedWords[displayWord] = (totalWordUses, wordNowhereElse);
            else
                allAffectedWords[displayWord] = (prev.Uses ?? totalWordUses, prev.NowhereElse || wordNowhereElse);
        }

        var changes = extracted.Targets.Select(target =>
        {
            var sortedWords = wordsByTarget[target]
                .OrderByDescending(w => w.NowhereElse)
                .ThenByDescending(w => w.Uses.HasValue)
                .ThenByDescending(w => w.Uses ?? 0)
                .ThenBy(w => w.Word, StringComparer.Ordinal)
                .ToArray();
            long? totalUses = sortedWords.Any(w => w.Uses is null) ? null : sortedWords.Sum(w => w.Uses!.Value);
            var neWords = sortedWords.Where(w => w.NowhereElse).ToArray();
            long? neUses = neWords.Any(w => w.Uses is null) ? null : neWords.Sum(w => w.Uses!.Value);
            return new MeaningLossChange(
                target.Kind,
                target.TargetId,
                target.EntryId,
                target.Headword,
                target.Dropped.Select(p => new MeaningLossGlossPart(p.Ws, p.Display)).ToArray(),
                sortedWords.Length,
                totalUses,
                neWords.Length,
                neUses,
                sortedWords.Take(wordsCap).ToArray());
        })
        .OrderByDescending(c => c.NowhereElseUses ?? -1)
        .ThenByDescending(c => c.NowhereElseWords)
        .ThenByDescending(c => c.TotalUses ?? -1)
        .ThenByDescending(c => c.TotalWords)
        .ThenBy(c => c.TargetId, StringComparer.Ordinal)
        .ToArray();

        var cappedChanges = changes.Take(changesCap).ToArray();
        long? summaryUses = allAffectedWords.Values.Any(v => v.Uses is null) ? null : allAffectedWords.Values.Sum(v => v.Uses!.Value);
        var neSummary = allAffectedWords.Values.Where(v => v.NowhereElse).ToArray();
        long? summaryNeUses = neSummary.Any(v => v.Uses is null) ? null : neSummary.Sum(v => v.Uses!.Value);
        var note = sourceNote ?? (anyEstimated ? "Some after readings were estimated by removing deleted senses/entries without re-parsing." : null);

        return new MeaningLossSummary(
            cappedChanges,
            changes.Length,
            Math.Max(0, changes.Length - cappedChanges.Length),
            allAffectedWords.Count,
            summaryUses,
            neSummary.Length,
            summaryNeUses,
            ReadingsAvailable: true,
            note);
    }

    private static void ExtractSenseEffectPreview(
        JsonElement preview,
        LcmCache? beforeCache,
        List<TargetChange> targets,
        HashSet<string> removedSenseIds,
        List<(string MergedId, string IntoId, string Headword, Dictionary<string, string> MergedGloss, Dictionary<string, string> IntoGloss)> pendingMerges)
    {
        if (preview.TryGetProperty("deletedSenses", out var deletedSenses) && deletedSenses.ValueKind == JsonValueKind.Array)
        {
            var headword = preview.TryGetProperty("deletedSense", out var ds) && ds.ValueKind == JsonValueKind.Object &&
                ds.TryGetProperty("entry", out var entryProp) && entryProp.ValueKind == JsonValueKind.String
                ? entryProp.GetString() ?? "" : "";
            foreach (var item in deletedSenses.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = item.TryGetProperty("id", out var idProp) ? NormalizeId(idProp.GetString()) : null;
                if (id is null) continue;
                removedSenseIds.Add(id);
                var glossMap = ReadGlossJson(item);
                var dropped = AllGlossParts(glossMap);
                if (dropped.Count == 0) continue;
                var (entryId, resolvedHeadword) = ResolveSenseOwner(id, beforeCache, null);
                targets.Add(new TargetChange(
                    MeaningLossKind.RemovedSense,
                    id,
                    entryId,
                    !string.IsNullOrEmpty(headword) ? headword : resolvedHeadword,
                    dropped,
                    new Dictionary<string, IReadOnlyList<GlossPart>>(StringComparer.Ordinal) { [id] = dropped }));
            }
            return;
        }

        if (preview.TryGetProperty("deletedSense", out var singleDeleted) && singleDeleted.ValueKind == JsonValueKind.Object)
        {
            var id = singleDeleted.TryGetProperty("id", out var idProp) ? NormalizeId(idProp.GetString()) : null;
            if (id is not null)
            {
                removedSenseIds.Add(id);
                var dropped = AllGlossParts(ReadGlossJson(singleDeleted));
                if (dropped.Count > 0)
                {
                    var headword = singleDeleted.TryGetProperty("entry", out var entryProp) && entryProp.ValueKind == JsonValueKind.String
                        ? entryProp.GetString() ?? "" : "";
                    var (entryId, resolvedHeadword) = ResolveSenseOwner(id, beforeCache, null);
                    targets.Add(new TargetChange(
                        MeaningLossKind.RemovedSense,
                        id,
                        entryId,
                        !string.IsNullOrEmpty(headword) ? headword : resolvedHeadword,
                        dropped,
                        new Dictionary<string, IReadOnlyList<GlossPart>>(StringComparer.Ordinal) { [id] = dropped }));
                }
            }
            return;
        }

        if (preview.TryGetProperty("mergedSense", out var merged) && merged.ValueKind == JsonValueKind.Object &&
            preview.TryGetProperty("intoSense", out var into) && into.ValueKind == JsonValueKind.Object)
        {
            var duplicate = preview.TryGetProperty("duplicate", out var dupProp) && dupProp.ValueKind == JsonValueKind.True;
            var mergedId = merged.TryGetProperty("id", out var mId) ? NormalizeId(mId.GetString()) : null;
            var intoId = into.TryGetProperty("id", out var iId) ? NormalizeId(iId.GetString()) : null;
            if (mergedId is not null) removedSenseIds.Add(mergedId);
            if (!duplicate && mergedId is not null && intoId is not null)
            {
                var headword = merged.TryGetProperty("entry", out var eProp) && eProp.ValueKind == JsonValueKind.String
                    ? eProp.GetString() ?? "" : "";
                pendingMerges.Add((mergedId, intoId, headword, ReadGlossJson(merged), ReadGlossJson(into)));
            }
        }
    }

    private static void ExtractEntryRemovePreview(
        JsonElement preview,
        List<TargetChange> targets,
        HashSet<string> removedSenseIds,
        HashSet<string> removedEntryIds)
    {
        if (!preview.TryGetProperty("deletedEntry", out var deleted) || deleted.ValueKind != JsonValueKind.Object) return;
        var entryId = deleted.TryGetProperty("id", out var idProp) ? NormalizeId(idProp.GetString()) : null;
        if (entryId is null) return;
        removedEntryIds.Add(entryId);
        var headword = deleted.TryGetProperty("headword", out var hwProp) && hwProp.ValueKind == JsonValueKind.String
            ? hwProp.GetString() ?? "" : "";

        var bySense = new Dictionary<string, IReadOnlyList<GlossPart>>(StringComparer.Ordinal);
        var allDropped = new List<GlossPart>();
        var seen = new HashSet<(string Ws, string Key)>();

        if (deleted.TryGetProperty("senses", out var senses) && senses.ValueKind == JsonValueKind.Array)
        {
            foreach (var sense in senses.EnumerateArray())
            {
                if (sense.ValueKind != JsonValueKind.Object) continue;
                var senseId = sense.TryGetProperty("id", out var sIdProp) ? NormalizeId(sIdProp.GetString()) : null;
                if (senseId is null) continue;
                removedSenseIds.Add(senseId);
                var parts = AllGlossParts(ReadGlossJson(sense));
                if (parts.Count == 0) continue;
                bySense[senseId] = parts;
                foreach (var part in parts)
                    if (seen.Add((part.Ws, part.Key)))
                        allDropped.Add(part);
            }
        }

        if (allDropped.Count == 0) return;
        targets.Add(new TargetChange(MeaningLossKind.RemovedEntry, entryId, entryId, headword, allDropped, bySense));
    }

    private static Dictionary<string, string> ReadGlossJson(JsonElement container)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!container.TryGetProperty("gloss", out var gloss) || gloss.ValueKind != JsonValueKind.Object)
            return map;
        foreach (var prop in gloss.EnumerateObject())
            if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { Length: > 0 } text)
                map[prop.Name] = text;
        return map;
    }

    private static List<GlossPart> ComputeDropped(
        IReadOnlyDictionary<string, string> before,
        IReadOnlyDictionary<string, string>? after)
    {
        var dropped = new List<GlossPart>();
        foreach (var ws in before.Keys.Order(StringComparer.Ordinal))
        {
            var beforeParts = SplitGlossParts(before[ws]);
            if (beforeParts.Count == 0) continue;
            var afterKeys = after is not null && after.TryGetValue(ws, out var afterText)
                ? SplitGlossParts(afterText).Select(p => p.Key).ToHashSet(StringComparer.Ordinal)
                : [];
            foreach (var (key, display) in beforeParts)
                if (!afterKeys.Contains(key))
                    dropped.Add(new GlossPart(ws, key, display));
        }
        return dropped;
    }

    private static List<GlossPart> AllGlossParts(IReadOnlyDictionary<string, string> gloss)
    {
        var parts = new List<GlossPart>();
        foreach (var ws in gloss.Keys.Order(StringComparer.Ordinal))
            foreach (var (key, display) in SplitGlossParts(gloss[ws]))
                parts.Add(new GlossPart(ws, key, display));
        return parts;
    }

    private static Dictionary<string, string> ReadGlossMap(LcmCache cache, ILexSense sense)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var handle in sense.Gloss.AvailableWritingSystemIds)
            if (sense.Gloss.get_String(handle)?.Text is { Length: > 0 } text)
                map[WritingSystemTag(cache, handle)] = text;
        return map;
    }

    private static string WritingSystemTag(LcmCache cache, int handle)
    {
        try
        {
            if (cache.ServiceLocator.WritingSystemManager.Get(handle)?.Id is { Length: > 0 } tag)
                return tag;
        }
        catch (ArgumentException) { }
        catch (KeyNotFoundException) { }
        return handle.ToString(CultureInfo.InvariantCulture);
    }

    private static (string? EntryId, string Headword) ResolveSenseOwner(string senseId, LcmCache? first, LcmCache? second)
    {
        var sense = (first is null ? null : TryFindSense(first, senseId))
            ?? (second is null ? null : TryFindSense(second, senseId));
        if (sense is null) return (null, "");
        var entry = EntryOf(sense);
        return entry is null ? (null, "") : (CanonicalId.FromGuid(entry.Guid).Value, entry.HeadWord?.Text ?? "");
    }

    private static ILexSense? TryFindSense(LcmCache cache, string id) =>
        CanonicalId.TryParse(id, out var parsed) &&
        cache.ServiceLocator.ObjectRepository.TryGetObject(parsed.ToGuid(), out var found)
            ? found as ILexSense : null;

    private static ILexEntry? TryFindEntry(LcmCache cache, string id) =>
        CanonicalId.TryParse(id, out var parsed) &&
        cache.ServiceLocator.ObjectRepository.TryGetObject(parsed.ToGuid(), out var found)
            ? found as ILexEntry : null;

    private static ILexEntry? EntryOf(ILexSense sense)
    {
        ICmObject? current = sense;
        while (current is ILexSense parent) current = parent.Owner;
        return current as ILexEntry;
    }

    private static string? NormalizeId(string? raw) =>
        CanonicalId.TryParse(raw ?? "", out var parsed) && parsed.Prefix.Length == 0 && parsed.ToGuid() != Guid.Empty
            ? CanonicalId.FromGuid(parsed.ToGuid()).Value
            : CanonicalId.TryParse(raw ?? "", out var prefixed) && prefixed.ToGuid() != Guid.Empty
                ? CanonicalId.FromGuid(prefixed.ToGuid()).Value
                : null;

    private static Dictionary<string, string> GetOrCreate(Dictionary<string, Dictionary<string, string>> outer, string key)
    {
        if (!outer.TryGetValue(key, out var inner))
            outer[key] = inner = new Dictionary<string, string>(StringComparer.Ordinal);
        return inner;
    }

    private static readonly HashSet<(string Ws, string Key)> EmptyPartKeys = [];
}
