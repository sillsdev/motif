using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>
/// Advisories on composed intents, grounded in Black's Parsing Conceptual Introduction and in grammar lanes that
/// padded a grammar with copies. They advise and never refuse (ADR 0004).
/// </summary>
public static partial class ProposalCommands
{
    /// <summary>How many intents adding the same condition make a pattern worth an advisory.</summary>
    internal const int RepeatedConditionLimit = 5;

    // Advisories read from the intents alone: repeated analyses and whole-word environments.
    private static List<ComposeAdvisory> IntentAdvisories(IReadOnlyList<ComposeStep> steps)
    {
        var advisories = new List<ComposeAdvisory>();
        var analyses = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var index = 0; index < steps.Count; index++)
        {
            if (steps[index] is not { Verb: { } verb, Authored: { ValueKind: JsonValueKind.Object } intent }) continue;
            if (verb == "compose-add-morphosyntax-analysis" && intent.TryGetProperty("msa", out var msa))
            {
                var key = JsonNode.Parse(msa.GetRawText())?.ToJsonString() ?? "";
                if (!analyses.TryGetValue(key, out var at)) analyses[key] = at = [];
                at.Add(index);
            }
            if (verb == "compose-author-environment" && SpellsWholeWord(intent))
                advisories.Add(new(ComposeAdvisoryCodes.WholeWordEnvironment,
                    WholeWordEnvironmentMessage(Text(intent, "name")), [index]));
        }
        foreach (var (key, at) in analyses.Where(pair => pair.Value.Count >= RepeatedConditionLimit))
            advisories.Add(new(ComposeAdvisoryCodes.RepeatedCondition,
                $"{at.Count} compose-add-morphosyntax-analysis intents add the same analysis. A regular change of " +
                "category across many entries is usually one derivational affix, possibly zero (Black 2.1.5)" +
                (key.Contains("\"inflectionClass\"", StringComparison.Ordinal)
                    ? "; a shared inflection class belongs at the highest category that shares it (2.1.2.6.2)"
                    : "") +
                ". Keep the analyses only if each entry is a listed exception.", at));
        return advisories;
    }

    // A word boundary at both outer edges and nothing but phonemes between spells one whole word.
    internal static bool SpellsWholeWord(JsonElement intent)
    {
        if (!intent.TryGetProperty("left", out var left) || left.ValueKind != JsonValueKind.Array ||
            !intent.TryGetProperty("right", out var right) || right.ValueKind != JsonValueKind.Array) return false;
        var items = left.EnumerateArray().Concat(right.EnumerateArray()).ToArray();
        if (items.Any(item => item.ValueKind != JsonValueKind.Object)) return false;
        static bool IsWordBoundary(JsonElement item) =>
            item.TryGetProperty("boundary", out var boundary) && boundary.ValueKind == JsonValueKind.String &&
            boundary.GetString() == "word";
        var lefts = left.EnumerateArray().ToArray();
        var rights = right.EnumerateArray().ToArray();
        return lefts.Length > 0 && rights.Length > 0 && IsWordBoundary(lefts[0]) && IsWordBoundary(rights[^1]) &&
            items.Any(item => item.TryGetProperty("phoneme", out _)) &&
            items.All(item => item.TryGetProperty("phoneme", out _) || IsWordBoundary(item));
    }

    // Two or more literal phonemes without a class, boundary, or optional repetition; marks/modifiers do not count.
    internal static bool SpellsLiteralStem(JsonElement intent)
    {
        if (!intent.TryGetProperty("left", out var left) || left.ValueKind != JsonValueKind.Array ||
            !intent.TryGetProperty("right", out var right) || right.ValueKind != JsonValueKind.Array) return false;
        var items = left.EnumerateArray().Concat(right.EnumerateArray()).ToArray();
        if (items.Length == 0 || items.Any(item => item.ValueKind != JsonValueKind.Object)) return false;
        var segments = 0;
        foreach (var item in items)
        {
            if (!item.TryGetProperty("phoneme", out var phoneme) || phoneme.ValueKind != JsonValueKind.String)
                return false;
            var count = LiteralRepeatCount(item);
            if (count is null) return false;
            if (phoneme.GetString() is { } text && HasSegmentRune(text))
                segments += count.Value;
        }
        return segments >= 2;
    }

    // Returns the fixed repetition count, or null when optional or variable repetition produces '(x)'.
    private static int? LiteralRepeatCount(JsonElement item)
    {
        if (item.TryGetProperty("optional", out var optional) && optional.ValueKind == JsonValueKind.True)
            return null;
        var hasMin = item.TryGetProperty("minimum", out var minEl);
        var hasMax = item.TryGetProperty("maximum", out var maxEl);
        if (!hasMin && !hasMax) return 1;
        var min = hasMin && minEl.ValueKind == JsonValueKind.Number && minEl.TryGetInt32(out var minVal) ? minVal : 0;
        var max = hasMax && maxEl.ValueKind == JsonValueKind.Number && maxEl.TryGetInt32(out var maxVal) ? maxVal : -1;
        return max != -1 && min == max && min >= 1 ? min : null;
    }

    private static bool HasSegmentRune(string text)
    {
        foreach (var rune in text.EnumerateRunes())
            if (System.Text.Rune.GetUnicodeCategory(rune) is not (
                System.Globalization.UnicodeCategory.NonSpacingMark
                or System.Globalization.UnicodeCategory.SpacingCombiningMark
                or System.Globalization.UnicodeCategory.EnclosingMark
                or System.Globalization.UnicodeCategory.ModifierLetter
                or System.Globalization.UnicodeCategory.ModifierSymbol))
                return true;
        return false;
    }

    private static string Text(JsonElement intent, string property) =>
        intent.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    // The inflection class a stem analysis gets from one composed intent, or null when it sets none.
    private static CanonicalId? AssignedInflectionClass(string? verb, JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) return null;
        var holder = input;
        if (verb is "compose-author-lexical-entry" or "compose-add-morphosyntax-analysis")
        {
            if (!input.TryGetProperty("msa", out holder) || holder.ValueKind != JsonValueKind.Object ||
                !holder.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String ||
                kind.GetString() != "stem") return null;
        }
        else if (verb != "compose-edit-stem-inflection-class") return null;
        return holder.TryGetProperty("inflectionClass", out var value) && value.ValueKind == JsonValueKind.String &&
            CanonicalId.TryParse(value.GetString(), out var id) ? id : null;
    }

    // Reads the scratch project after every intent, for advice that depends on objects rather than intents.
    private static List<ComposeAdvisory> ScratchAdvisories(LcmCache cache, IReadOnlyList<ComposeStep> steps,
        IReadOnlyList<(JsonElement Input, OperationEnvelope[] Added)> results, ref bool lastApplied)
    {
        var advisories = LiteralEnvironmentAdvisories(cache, steps, results);
        advisories.AddRange(LiteralStemEnvironmentAdvisories(cache, steps, results));
        advisories.AddRange(UnsegmentableFormAdvisories(cache, steps, results));
        var stemNameSteps = Enumerable.Range(0, Math.Min(steps.Count, results.Count))
            .Where(index => steps[index].Verb is "compose-author-compound-rule" or "compose-edit-compound-rule"
                or "compose-author-stem-name" or "compose-edit-stem-allomorph-stem-name").ToArray();
        if (stemNameSteps.Length > 0)
        {
            try
            {
                // The last intent is left off the scratch while composing, so it is applied once before reading.
                if (!lastApplied && results.Count == steps.Count)
                {
                    ApplyToScratch(cache, results[^1].Added);
                    lastApplied = true;
                }
                advisories.AddRange(CompoundFeatureAdvisories(cache, steps, results));
                advisories.AddRange(Queries.CompoundStemNameAdvisories.Find(cache).Select(hit =>
                    new ComposeAdvisory(ComposeAdvisoryCodes.CompoundNonHeadStemName,
                        Queries.CompoundStemNameAdvisories.Message(hit), stemNameSteps)));
            }
            catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
            {
                // Only this advice is lost; the inflection-class advice below still runs.
            }
        }
        var assigned = new Dictionary<Guid, List<int>>();
        for (var index = 0; index < steps.Count && index < results.Count; index++)
            if (AssignedInflectionClass(steps[index].Verb, results[index].Input) is { } id)
            {
                if (!assigned.TryGetValue(id.ToGuid(), out var at)) assigned[id.ToGuid()] = at = [];
                at.Add(index);
            }
        if (assigned.Count == 0) return advisories;
        try
        {
            // The last intent is left off the scratch while composing, so its class is counted after applying it here.
            if (!lastApplied && results.Count == steps.Count && assigned.Values.Any(at => at.Contains(steps.Count - 1)))
            {
                ApplyToScratch(cache, results[^1].Added);
                lastApplied = true;
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            return advisories;
        }
        var stemClasses = cache.ServiceLocator.GetInstance<IMoStemMsaRepository>().AllInstances()
            .Select(msa => msa.InflectionClassRA).Where(stemClass => stemClass is not null).ToArray();
        foreach (var (guid, at) in assigned)
        {
            if (!cache.ServiceLocator.ObjectRepository.TryGetObject(guid, out var found) ||
                found is not IMoInflClass inflectionClass ||
                stemClasses.Count(stemClass => Within(stemClass, inflectionClass)) != 1) continue;
            advisories.Add(new(ComposeAdvisoryCodes.OneStemInflectionClass,
                OneStemInflectionClassMessage(inflectionClass.Name.BestAnalysisAlternative.Text, "after these intents"), at));
        }
        return advisories;
    }

    // Checks moved stems' MsFeatures after every step has run, so clearFeatures or removals silence the warning.
    private static List<ComposeAdvisory> StemClassFeatureConflictAdvisories(LcmCache cache,
        IReadOnlyList<ComposeStep> steps, IReadOnlyList<(JsonElement Input, OperationEnvelope[] Added)> results,
        ref bool lastApplied)
    {
        var moved = new Dictionary<Guid, List<int>>();
        for (var index = 0; index < steps.Count && index < results.Count; index++)
        {
            if (steps[index].Verb != "compose-edit-stem-inflection-class") continue;
            var setOp = results[index].Added.FirstOrDefault(op =>
                op.Kind == Runner.Operations.MoStemMsaInflectionClassOperationKinds.SetInflectionClass && op.Target is not null);
            if (setOp?.Target is not { } target) continue;
            if (!moved.TryGetValue(target.ToGuid(), out var at)) moved[target.ToGuid()] = at = [];
            at.Add(index);
        }
        if (moved.Count == 0) return [];
        try
        {
            if (!lastApplied && results.Count == steps.Count && results[^1].Added.Length > 0)
            {
                ApplyToScratch(cache, results[^1].Added);
                lastApplied = true;
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            return [];
        }
        var advisories = new List<ComposeAdvisory>();
        foreach (var (msaGuid, at) in moved)
        {
            if (!cache.ServiceLocator.ObjectRepository.TryGetObject(msaGuid, out var found) ||
                found is not IMoStemMsa msa || msa.InflectionClassRA is not { } inflectionClass) continue;
            var conflicts = Runner.Operations.StemInflectionClassFeatureWarnings.FindConflicts(cache, msa, inflectionClass);
            if (conflicts.Count == 0) continue;
            advisories.Add(new(ComposeAdvisoryCodes.StemClassFeatureConflict,
                Runner.Operations.StemInflectionClassFeatureWarnings.Message(msa, inflectionClass, conflicts), at));
        }
        return advisories;
    }

    // Reports inflection classes or features that a stem category move genuinely drops (not kept or restored).
    private static List<ComposeAdvisory> CategoryMoveDropsAdvisories(LcmCache cache, int stepIndex, string? verb,
        IReadOnlyList<OperationEnvelope> added)
    {
        if (verb is not ("compose-set-stem-part-of-speech" or "compose-set-stem-part-of-speech-by-query"))
            return [];
        var advisories = new List<ComposeAdvisory>();
        var repository = cache.ServiceLocator.ObjectRepository;
        foreach (var op in added.Where(operation =>
                     operation.Kind == Runner.Operations.MoStemMsaPartOfSpeechOperationKinds.SetPartOfSpeech &&
                     operation.Target is not null))
        {
            if (!repository.TryGetObject(op.Target!.Value.ToGuid(), out var found) ||
                found is not IMoStemMsa msa) continue;
            if (op.After is not { ValueKind: JsonValueKind.Object } after ||
                !after.TryGetProperty("ref", out var refElement) ||
                refElement.GetString() is not { } refText ||
                !CanonicalId.TryParse(refText, out var categoryId) ||
                !repository.TryGetObject(categoryId.ToGuid(), out var categoryFound) ||
                categoryFound is not IPartOfSpeech category) continue;
            var drops = SetStemPartOfSpeechComposer.UnrestorableDrops(msa, category);
            if (drops.Count == 0) continue;
            var stem = drops[0].Stem;
            var msaId = drops[0].MsaId.Value;
            var details = string.Join(", ", drops.Select(drop => drop.Value is { Length: > 0 } value
                ? $"{drop.ItemKind} {drop.Name}={value}"
                : $"{drop.ItemKind} {drop.Name}"));
            advisories.Add(new(ComposeAdvisoryCodes.CategoryMoveDropsMetadata,
                $"Stem '{stem}' [{msaId}]: moving to '{category.ShortName}' drops {details}, " +
                "which neither the new category nor its ancestors hold; moving the stem back does not restore them.",
                [stepIndex]));
        }
        return advisories;
    }

    // Advises when appending after AF[-1] separates an unconditioned AF[-1]/LF free-variation pair.
    private static ComposeAdvisory? AlternateFormBreaksFreeVariationAdvisory(LcmCache cache, int index,
        string? verb, IReadOnlyList<OperationEnvelope> added)
    {
        if (verb != "compose-author-alternate-form") return null;
        var createOp = added.FirstOrDefault(operation =>
            operation.Kind == LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms &&
            operation.Target is not null);
        if (createOp is null || createOp.Placement is not { Before: null }) return null;
        if (!cache.ServiceLocator.ObjectRepository.TryGetObject(createOp.Target!.Value.ToGuid(), out var found) ||
            found is not ILexEntry entry || entry.AlternateFormsOS.Count == 0 || entry.LexemeFormOA is not { } lf)
            return null;
        var lastAf = entry.AlternateFormsOS[^1];
        if (createOp.Placement.After is { } afterId && afterId.ToGuid() != lastAf.Guid) return null;
        if (entry.AlternateFormsOS.Concat([lf]).Any(form => form.MorphTypeRA?.Guid == MoMorphTypeTags.kguidMorphCircumfix))
            return null;
        if (IsUnloadedForm(lastAf) || IsUnloadedForm(lf)) return null;
        if (HasNonClassCondition(lastAf) || HasNonClassCondition(lf)) return null;

        static HashSet<Guid> ClassesOf(IMoForm form) => form switch
        {
            IMoAffixAllomorph affix => affix.InflectionClassesRC.Select(item => item.Guid).ToHashSet(),
            IMoAffixProcess process => process.InflectionClassesRC.Select(item => item.Guid).ToHashSet(),
            _ => [],
        };
        var afClasses = ClassesOf(lastAf);
        var lfClasses = ClassesOf(lf);
        var sharesClasses = (afClasses.Count == 0 && lfClasses.Count == 0) || afClasses.Overlaps(lfClasses);
        if (!sharesClasses) return null;

        var newHasEnv = added.Any(operation =>
            operation.Kind is MoAffixAllomorphPhoneEnvOperationKinds.AddRefPhoneEnv
                or MoStemAllomorphPhoneEnvOperationKinds.AddRefPhoneEnv);
        var newHasStemName = added.Any(operation =>
            operation.Kind == MoStemAllomorphStemNameOperationKinds.SetStemName);
        var newClasses = added
            .Where(operation => operation.Kind == MoAffixFormInflectionClassesOperationKinds.AddRefInflectionClasses &&
                operation.After is { ValueKind: JsonValueKind.Object } payload &&
                payload.TryGetProperty("member", out var member) && member.ValueKind == JsonValueKind.String &&
                CanonicalId.TryParse(member.GetString(), out _))
            .Select(operation => CanonicalId.Parse(operation.After!.Value.GetProperty("member").GetString()!).ToGuid())
            .ToHashSet();
        if (!newHasEnv && !newHasStemName && newClasses.SetEquals(afClasses) && newClasses.SetEquals(lfClasses))
            return null;

        var lastAfId = CanonicalId.FromGuid(lastAf.Guid).Value;
        var lastAfText = lastAf.Form.VernacularDefaultWritingSystem.Text is { Length: > 0 } afText ? afText : lastAfId;
        var lfText = lf.Form.VernacularDefaultWritingSystem.Text is { Length: > 0 } lexText
            ? lexText : CanonicalId.FromGuid(lf.Guid).Value;
        var headword = entry.HeadWord?.Text ?? CanonicalId.FromGuid(entry.Guid).Value;
        return new ComposeAdvisory(ComposeAdvisoryCodes.AlternateFormBreaksFreeVariation,
            $"Intent {index}: appending to entry '{headword}' after its last alternate form '{lastAfText}' ({lastAfId}) " +
            $"separates '{lastAfText}' from the lexeme form '{lfText}'. Because '{lastAfText}' has no phonological environment " +
            "and shares inflection classes with the lexeme form, placing a differently conditioned form between them breaks " +
            $"HermitCrab free-variation adjacency so '{lastAfText}' will shadow '{lfText}' (Black §3.1.4.1). " +
            $"Place this form before '{lastAfText}' instead with \"placement\": {{\"before\": \"{lastAfId}\"}}.",
            [index]);
    }

    private static bool IsUnloadedForm(IMoForm form) =>
        form.IsAbstract || string.IsNullOrEmpty(form.Form.VernacularDefaultWritingSystem.Text);

    // Matches AuthorAlternateFormComposer.IsConditioned for every condition other than inflection classes.
    private static bool HasNonClassCondition(IMoForm form) => form switch
    {
        IMoAffixAllomorph affix => affix.PhoneEnvRC.Count > 0 || affix.PositionRS.Count > 0 ||
            affix.MsEnvFeaturesOA is { IsEmpty: false },
        IMoStemAllomorph stem => stem.PhoneEnvRC.Count > 0 ||
            (stem.StemNameRA is { } name && name.RegionsOC.Any(region => !region.IsEmpty)),
        IMoAffixProcess process => process.InputOS.Any(part => part is not IPhVariable),
        _ => false,
    };

    // Warns when compose-edit-inflectional-affix sets "slots": [] (unslotted affix).
    private static List<ComposeAdvisory> UnslottedInflectionalAffixAdvisories(
        IReadOnlyList<ComposeStep> steps,
        IReadOnlyList<(JsonElement Input, OperationEnvelope[] Added)> results)
    {
        var advisories = new List<ComposeAdvisory>();
        for (var index = 0; index < steps.Count && index < results.Count; index++)
        {
            if (steps[index].Verb != "compose-edit-inflectional-affix") continue;
            var input = results[index].Input;
            if (input.ValueKind != JsonValueKind.Object ||
                !input.TryGetProperty("slots", out var slots) ||
                slots.ValueKind != JsonValueKind.Array ||
                slots.GetArrayLength() != 0)
                continue;
            advisories.Add(new ComposeAdvisory(ComposeAdvisoryCodes.UnslottedInflectionalAffix,
                $"Intent {index}: this inflectional affix is in no slot and will attach without a template; " +
                "to turn it off, delete the affix entry with compose-delete-lexical-entry (or retire it with retire-allomorph) instead.",
                [index]));
        }
        return advisories;
    }

    // Read from the operations alone, so a later step that fills the template's slots silences it.
    private static IEnumerable<ComposeAdvisory> SlotlessTemplateAdvisories(
        IReadOnlyList<(JsonElement Input, OperationEnvelope[] Added)> results)
    {
        var filled = results.SelectMany(result => result.Added)
            .Where(operation => operation.Kind is MoInflAffixTemplatePrefixSlotsOperationKinds.AddRefPrefixSlots
                or MoInflAffixTemplateSuffixSlotsOperationKinds.AddRefSuffixSlots)
            .Select(operation => operation.Target).ToHashSet();
        for (var index = 0; index < results.Count; index++)
            if (results[index].Added.Any(operation =>
                operation.Kind == PartOfSpeechAffixTemplatesOperationKinds.Create && !filled.Contains(operation.EntityId)))
                yield return new ComposeAdvisory(GrammarFindingCodes.TemplateHasNoSlots,
                    $"Intent {index}: the new affix template has no slots, so the parser skips it and its Final value " +
                    "has no effect. Attach a slot with compose-edit-affix-template (compose-author-affix-slot makes one), or leave the template out.", [index]);
    }

    // A composer that stages nothing answers like a success, so the reply says why the Draft did not change.
    private static ComposeAdvisory? NothingStagedAdvisory(int index, string? verb, IReadOnlyList<OperationEnvelope> added) =>
        added.Count != 0 ? null : verb switch
        {
            "compose-set-max-roots" => new(ComposeAdvisoryCodes.NothingStaged,
                $"Intent {index}: the parser already reads that many stems in one word, counting this Draft's " +
                "earlier writes, so nothing was staged.", [index]),
            "compose-set-del-reapps" => new(ComposeAdvisoryCodes.NothingStaged,
                $"Intent {index}: the parser already allows that many deletion reapplications, counting this Draft's " +
                "earlier writes, so nothing was staged.", [index]),
            "compose-set-catalog-source-id" => new(ComposeAdvisoryCodes.NothingStaged,
                $"Intent {index}: that object already holds that catalog source id, counting this Draft's " +
                "earlier writes, so nothing was staged.", [index]),
            "compose-set-text-occurrence-analysis" => new(ComposeAdvisoryCodes.NothingStaged,
                $"Intent {index}: that text occurrence already holds that analysis, counting this Draft's " +
                "earlier writes, so nothing was staged.", [index]),
            "compose-set-morph-bundle-sense" => new(ComposeAdvisoryCodes.NothingStaged,
                $"Intent {index}: that morph bundle already holds that sense, counting this Draft's " +
                "earlier writes, so nothing was staged.", [index]),
            _ => null,
        };

    // A merge that keeps equal-text forms apart is read before its step is applied, from the entries as they stand.
    private static IEnumerable<ComposeAdvisory> NearDuplicateAdvisories(int index, IEnumerable<EntryMatch> matches) =>
        matches.Select(match => new ComposeAdvisory(ComposeAdvisoryCodes.NearDuplicateEntry,
            $"Intent {index}: the new entry shares its form '{match.Form}', morph type, category and gloss '{match.Gloss}' with " +
            $"entry {CanonicalId.FromGuid(match.Entry).Value} from {match.Origin}, and differs in {string.Join(", ", match.Differs)}; " +
            "it is kept as a separate analysis, so check that it is a different morpheme and not a repeat.", [index]));

    // Read before the step is applied, so the new entry never matches itself.
    private static IEnumerable<ComposeAdvisory> SameComponentsAdvisories(LcmCache cache, int index,
        IReadOnlyList<OperationEnvelope> added)
    {
        foreach (var operation in added)
        {
            if (operation.Kind != Runner.Operations.ComplexFormRefCreateOperationKinds.Create) continue;
            var components = operation.After!.Value.GetProperty("components").EnumerateArray()
                .Select(item => CanonicalId.Parse(item.GetString()!).ToGuid()).ToArray();
            var same = cache.ServiceLocator.GetInstance<ILexEntryRefRepository>().AllInstances()
                .Where(reference => reference.RefType == LexEntryRefTags.krtComplexForm &&
                    reference.ComponentLexemesRS.Select(item => item.Guid).SequenceEqual(components))
                .Select(reference => (ILexEntry)reference.Owner).ToArray();
            if (same.Length == 0) continue;
            yield return new(ComposeAdvisoryCodes.SameComponentsEntry,
                $"Intent {index}: the same components in the same order already make " +
                string.Join("; ", same.Take(3).Select(entry =>
                    $"entry {CanonicalId.FromGuid(entry.Guid).Value} '{entry.HeadWord.Text}'")) +
                (same.Length > 3 ? $" and {same.Length - 3} more" : "") +
                ". Keep the new entry only if it is another word; otherwise add its meaning there with compose-add-sense.",
                [index]);
        }
    }

    private static IEnumerable<ComposeAdvisory> KeptApartAdvisories(LcmCache cache, int index, IReadOnlyList<OperationEnvelope> added)
    {
        foreach (var operation in added)
        {
            var pairs = SIL.Motif.Runner.Operations.LexEntryMergeKeptApart.Find(cache, operation);
            if (pairs.Count == 0) continue;
            yield return new(ComposeAdvisoryCodes.KeptApart, $"Intent {index}: {KeptApartPair.DescribeAll(pairs)}", [index]);
        }
    }

    // A restricted member that no stem of its category satisfies cannot match; read from the scratch.
    private static IEnumerable<ComposeAdvisory> CompoundFeatureAdvisories(LcmCache cache, IReadOnlyList<ComposeStep> steps,
        IReadOnlyList<(JsonElement Input, OperationEnvelope[] Added)> results)
    {
        for (var index = 0; index < steps.Count && index < results.Count; index++)
        {
            if (steps[index].Verb != "compose-edit-compound-rule" || results[index].Input is not { ValueKind: JsonValueKind.Object } input ||
                !input.TryGetProperty("target", out var target) || target.ValueKind != JsonValueKind.String ||
                !CanonicalId.TryParse(target.GetString(), out var id) ||
                !cache.ServiceLocator.ObjectRepository.TryGetObject(id.ToGuid(), out var found) ||
                found is not IMoCompoundRule rule) continue;
            foreach (var message in Runner.Operations.CompoundRule.FeatureWarnings(cache, rule))
                yield return new(ComposeAdvisoryCodes.CompoundFeatureNoStem, message, [index]);
        }
    }

    // Resolves structured phoneme refs against scratch so digraphs count as one and marks count as zero.
    private static List<ComposeAdvisory> LiteralStemEnvironmentAdvisories(
        LcmCache cache, IReadOnlyList<ComposeStep> steps, IReadOnlyList<(JsonElement Input, OperationEnvelope[] Added)> results)
    {
        var advisories = new List<ComposeAdvisory>();
        for (var index = 0; index < steps.Count && index < results.Count; index++)
        {
            if (steps[index].Verb != "compose-author-environment") continue;
            var setOp = results[index].Added.FirstOrDefault(operation =>
                operation.Kind == PhEnvironmentStringRepresentationOperationKinds.Set);
            if (setOp?.After is not { ValueKind: JsonValueKind.Object } after) continue;
            var pattern = after.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
                ? text.GetString() ?? string.Empty : string.Empty;
            if (!SpellsLiteralStemFromCache(cache, after)) continue;
            var label = steps[index].Authored is { ValueKind: JsonValueKind.Object } authored
                ? Text(authored, "name") : string.Empty;
            advisories.Add(new(ComposeAdvisoryCodes.LiteralStemEnvironment,
                LiteralStemEnvironmentMessage(label.Length > 0 ? label : pattern), [index]));
        }
        return advisories;
    }

    private static bool SpellsLiteralStemFromCache(LcmCache cache, JsonElement payload)
    {
        if (!payload.TryGetProperty("left", out var left) || left.ValueKind != JsonValueKind.Array ||
            !payload.TryGetProperty("right", out var right) || right.ValueKind != JsonValueKind.Array) return false;
        var items = left.EnumerateArray().Concat(right.EnumerateArray()).ToArray();
        if (items.Length == 0 || items.Any(item => item.ValueKind != JsonValueKind.Object)) return false;
        var repository = cache.ServiceLocator.ObjectRepository;
        var segments = 0;
        foreach (var item in items)
        {
            if (!item.TryGetProperty("phoneme", out var phonemeEl) || phonemeEl.ValueKind != JsonValueKind.String)
                return false;
            var count = LiteralRepeatCount(item);
            if (count is null) return false;
            if (!CanonicalId.TryParse(phonemeEl.GetString(), out var id) ||
                !repository.TryGetObject(id.ToGuid(), out var found) || found is not IPhPhoneme phoneme)
                return false;
            var code = phoneme.CodesOS.Select(c => c.Representation.get_String(cache.DefaultVernWs)?.Text)
                .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));
            if (code is not null && HasSegmentRune(code))
                segments += count.Value;
        }
        return segments >= 2;
    }

    // Forms sharing a natural-class environment are Black's model (3.1), so only literal sounds are advised.
    private static List<ComposeAdvisory> LiteralEnvironmentAdvisories(LcmCache cache, IReadOnlyList<ComposeStep> steps,
        IReadOnlyList<(JsonElement Input, OperationEnvelope[] Added)> results)
    {
        var advisories = new List<ComposeAdvisory>();
        var groups = new Dictionary<(string Verb, string Environments), List<int>>();
        for (var index = 0; index < steps.Count && index < results.Count; index++)
            if (steps[index].Verb is "compose-author-alternate-form" or "compose-edit-allomorph-condition" &&
                results[index].Input is { ValueKind: JsonValueKind.Object } input &&
                input.TryGetProperty("environments", out var environments) &&
                environments.ValueKind == JsonValueKind.Array && environments.GetArrayLength() > 0)
            {
                var key = (steps[index].Verb!, environments.GetRawText());
                if (!groups.TryGetValue(key, out var at)) groups[key] = at = [];
                at.Add(index);
            }
        // Rules are only named where the project could use them: HermitCrab active, or rules already written.
        var hasRules = cache.LanguageProject.MorphologicalDataOA?.ActiveParser == "HC" ||
            cache.LanguageProject.PhonologicalDataOA?.PhonRulesOS.Count > 0;
        foreach (var ((verb, environments), at) in groups.Where(pair => pair.Value.Count >= RepeatedConditionLimit))
        {
            var literal = JsonDocument.Parse(environments).RootElement.EnumerateArray()
                .Select(item => EnvironmentText(cache, item))
                .Where(text => text is not null && !text.Contains('[', StringComparison.Ordinal)).ToArray();
            if (literal.Length == 0) continue;
            advisories.Add(new(ComposeAdvisoryCodes.RepeatedCondition,
                $"{at.Count} {verb} intents give forms the environment {string.Join(", ", literal)}, which spells " +
                "literal sounds. Write it with a natural class so it covers every sound of the pattern (Black 3.1.2, " +
                "3.1.3)" + (hasRules ? "; if every form is a regular alternation, one phonological rule does the work " +
                "(6.1.2)" : "") + ". Keep the forms if each is a listed exception.", at));
        }
        return advisories;
    }

    private static string? EnvironmentText(LcmCache cache, JsonElement item) =>
        item.ValueKind == JsonValueKind.String && CanonicalId.TryParse(item.GetString(), out var id) &&
        cache.ServiceLocator.ObjectRepository.TryGetObject(id.ToGuid(), out var found) &&
        found is IPhEnvironment environment ? environment.StringRepresentation?.Text : null;

    /// <summary>The words of the whole-word-environment advisory, shared by compose-batch and the whole-grammar sweep.</summary>
    internal static string WholeWordEnvironmentMessage(string name) =>
        $"Environment '{name}' has a word boundary on both sides and only literal sounds " +
        "between, so it fits one word: forms conditioned by it are a stem list. Condition forms by sound " +
        "with natural classes (Black, Parsing Conceptual Introduction 3.1.2, 3.1.3); if it marks a " +
        "suppletive form, keep it or list the form as a variant.";

    /// <summary>The words of the literal-stem-environment advisory, shared by compose-batch and the whole-grammar sweep.</summary>
    internal static string LiteralStemEnvironmentMessage(string name) =>
        $"Environment '{name}' spells two or more literal sounds with no natural class or word boundary, " +
        "so it fits specific stem spellings rather than a sound pattern. Condition forms by sound " +
        "with natural classes (Black, Parsing Conceptual Introduction 3.1.2, 3.1.3); keep it only if it " +
        "targets a literal phonological sequence or a listed exception.";

    /// <summary>The words of the one-stem-inflection-class advisory, shared by compose-batch and the whole-grammar sweep.</summary>
    internal static string OneStemInflectionClassMessage(string name, string when) =>
        $"Inflection class '{name}' has one stem {when}. A class groups stems that take the same affix forms " +
        "(Black 2.1.2.6, 2.1.2.8); one stem is an exception, better a listed form or an exception feature (2.1.6). " +
        "Keep it if more stems will join.";

    /// <summary>How many stem analyses sit in <paramref name="inflectionClass"/> or one of its subclasses.</summary>
    internal static int StemCount(LcmCache cache, IMoInflClass inflectionClass) =>
        cache.ServiceLocator.GetInstance<IMoStemMsaRepository>().AllInstances()
            .Count(msa => msa.InflectionClassRA is { } stemClass && Within(stemClass, inflectionClass));

    private static bool Within(IMoInflClass candidate, IMoInflClass inflectionClass)
    {
        for (ICmObject? owner = candidate; owner is IMoInflClass; owner = owner.Owner)
            if (owner.Guid == inflectionClass.Guid) return true;
        return false;
    }

    private static ComposeAdvisory? SimultaneousOverlapAdvisory(LcmCache cache, int index, string? verb, JsonElement input)
    {
        var message = verb switch
        {
            "compose-author-phonological-rule" => SimultaneousFocusOverlap.WarningFor(
                cache, AuthorPhonologicalRuleIntentParser.Parse(input)),
            "compose-edit-phonological-rule" => SimultaneousFocusOverlap.WarningFor(
                cache, EditPhonologicalRuleIntentParser.Parse(input)),
            _ => null,
        };
        return message is null
            ? null
            : new(ComposeAdvisoryCodes.OverlappingSimultaneousMultiTokenFocus, message, [index]);
    }

    // Advises when an authored form fails phoneme segmentation or repeats a combining mark.
    private static IEnumerable<ComposeAdvisory> UnsegmentableFormAdvisories(LcmCache cache, IReadOnlyList<ComposeStep> steps,
        IReadOnlyList<(JsonElement Input, OperationEnvelope[] Added)> results)
    {
        var graphemesByWs = new Dictionary<string, string[]>(StringComparer.Ordinal);
        string[] GraphemesFor(string ws)
        {
            if (graphemesByWs.TryGetValue(ws, out var cached)) return cached;
            var codes = Queries.FormSegmentation.Graphemes(cache, ws)
                .Select(code => code.Normalize(System.Text.NormalizationForm.FormD))
                .Distinct(StringComparer.Ordinal)
                .OrderByDescending(code => code.Length)
                .ThenBy(code => code, StringComparer.Ordinal)
                .ToArray();
            return graphemesByWs[ws] = codes;
        }

        for (var index = 0; index < steps.Count && index < results.Count; index++)
        {
            if (steps[index].Verb is not ("compose-author-alternate-form" or "compose-author-lexical-entry")) continue;
            foreach (var operation in results[index].Added)
            {
                if (operation.Kind is not (LexEntryLexemeFormOperationKinds.CreateLexemeForm or
                    LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms or
                    MoFormFormOperationKinds.SetForm or
                    LexEntryCitationFormOperationKinds.SetCitationForm)) continue;
                if (operation.After is not { ValueKind: JsonValueKind.Object } after ||
                    !after.TryGetProperty("ws", out var wsEl) || wsEl.ValueKind != JsonValueKind.String ||
                    !after.TryGetProperty("text", out var textEl) || textEl.ValueKind != JsonValueKind.String) continue;
                var ws = wsEl.GetString()!;
                var raw = textEl.GetString()!;
                var graphemes = GraphemesFor(ws);
                if (FindUnsegmentableReason(raw, graphemes) is { } reason)
                    yield return new(ComposeAdvisoryCodes.UnsegmentableForm,
                        $"Intent {index}: form '{raw}' ({ws}) {reason}. It may fail to match any surface word when parsing; " +
                        "check the spelling and phoneme inventory.", [index]);
            }
        }
    }

    internal static string? FindUnsegmentableReason(string raw, IReadOnlyList<string> nfdGraphemesLongestFirst)
    {
        var core = raw.Trim().Trim('-', '=', '~').Normalize(System.Text.NormalizationForm.FormD);
        if (core.Length == 0) return null;
        if (nfdGraphemesLongestFirst.Count < 2)
        {
            for (var i = 1; i < core.Length; i++)
                if (core[i] == core[i - 1] &&
                    System.Globalization.CharUnicodeInfo.GetUnicodeCategory(core[i]) == System.Globalization.UnicodeCategory.NonSpacingMark &&
                    !nfdGraphemesLongestFirst.Any(grapheme => grapheme.Contains(core.Substring(i - 1, 2), StringComparison.Ordinal)))
                    return $"repeats combining mark U+{(int)core[i]:X4} consecutively without a matching phoneme grapheme";
            return null;
        }
        var at = 0;
        string? previousSingleMark = null;
        while (at < core.Length)
        {
            if (char.IsWhiteSpace(core[at])) { previousSingleMark = null; at++; continue; }
            var match = Runner.Operations.HermitCrabUnreadableForms.LongestGrapheme(core, at, nfdGraphemesLongestFirst);
            if (match is null)
            {
                var rune = System.Text.Rune.GetRuneAt(core, at);
                var code = $"U+{rune.Value:X4}";
                return $"cannot be segmented into the project's phonemes at '{rune}' ({code}, index {at})";
            }
            if (match.Length == 1 &&
                System.Globalization.CharUnicodeInfo.GetUnicodeCategory(match[0]) == System.Globalization.UnicodeCategory.NonSpacingMark)
            {
                if (previousSingleMark == match)
                    return $"repeats combining mark U+{(int)match[0]:X4} consecutively without a matching phoneme grapheme";
                previousSingleMark = match;
            }
            else
            {
                previousSingleMark = null;
            }
            at += match.Length;
        }
        return null;
    }
}
