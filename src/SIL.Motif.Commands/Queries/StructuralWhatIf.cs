using System.Globalization;
using System.Text.Json;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Queries;

/// <summary>One operation of a Draft as the structural what-if reads it.</summary>
/// <param name="OperationId">The operation's id.</param>
/// <param name="Kind">The operation kind.</param>
/// <param name="Target">The id of the object it targets, as the Draft stores it; null when none.</param>
/// <param name="Ids">Every id its payload names, each as a guid text, under the payload property that holds it.</param>
internal sealed record DraftStep(string OperationId, string Kind, string? Target, IReadOnlyDictionary<string, IReadOnlyList<string>> Ids);

/// <summary>What a test injects in place of the project's store and file.</summary>
internal sealed record StructuralInputs(IReadOnlyList<DraftStep>? Steps = null, StructureMap? Structure = null);

/// <summary>Reads the operations of a Draft or Proposal from the project's existing store.</summary>
internal static class DraftSteps
{
    public static CommandOutcome<IReadOnlyList<DraftStep>> Read(string fwdataPath, string nameOrId)
    {
        var absent = CommandOutcome<IReadOnlyList<DraftStep>>.Refused(Unreadable($"The project has no Motif store, so it holds no Draft '{nameOrId}'."));
        return ProjectStoreCommand.ReadExisting(fwdataPath, absent, (database, _) =>
        {
            OperationRegistryBootstrap.Initialize();
            var repository = new ProposalRepository(database);
            try
            {
                ProposalRecord record;
                try { record = repository.GetDraft(nameOrId); }
                catch (KeyNotFoundException) { record = repository.Get(CanonicalId.Parse(ProposalCommands.NormalizeId(nameOrId))); }
                DraftDocument draft;
                if (record.DraftName is not null) draft = ProposalCommands.DeserializeDraft(record.ProposalJson!);
                else
                {
                    var (finalized, envelope) = repository.GetFinalized(record.ProposalId);
                    draft = ProposalCommands.ToDraftDocument(record.ProposalId.Value, envelope, finalized.Label);
                }
                return CommandOutcome<IReadOnlyList<DraftStep>>.Success([.. draft.Operations.Select(StepOf)]);
            }
            catch (Exception exception) when (exception is KeyNotFoundException or ArgumentException or FormatException or JsonException or InvalidOperationException)
            {
                return CommandOutcome<IReadOnlyList<DraftStep>>.Refused(Unreadable($"'{nameOrId}' is not a Draft or Proposal of this project: {exception.Message}"));
            }
        });
    }

    private static Refusal Unreadable(string message) => new(RefusalCodes.QueryDraftUnreadable, FailureReason.InvalidArgument, message);

    private static DraftStep StepOf(DraftOperation operation)
    {
        var ids = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var (name, value) in operation.After)
        {
            var found = new List<string>();
            Collect(value, found);
            if (found.Count > 0) ids[name] = found;
        }
        return new DraftStep(operation.OperationId, operation.Kind, operation.Target, ids);
    }

    private static void Collect(JsonElement value, List<string> into)
    {
        if (value.ValueKind == JsonValueKind.String && GuidOf(value.GetString()) is { } id) into.Add(id);
        else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) Collect(item, into);
    }

    /// <summary>The guid text of an id as the Draft writes it (a canonical id or a plain guid); null when it is neither.</summary>
    internal static string? GuidOf(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (Guid.TryParse(text, out var plain)) return plain.ToString("D");
        try { return CanonicalId.Parse(text).ToGuid().ToString("D"); }
        catch (Exception exception) when (exception is FormatException or ArgumentException) { return null; }
    }
}

/// <summary>
/// What a Draft's structural change would do to the stored corpus parse. Retiring an entry, an analysis or a form, deleting an analysis and
/// removing a slot are decided by the parse: a word loses every reading or keeps some. Every other operation that names an object the parse
/// can reach is reported as candidates, the words whose readings touch it, and needs a Trial parse for an exact answer. An operation the
/// parse cannot speak to is listed as not analysed.
/// </summary>
internal static class StructuralWhatIf
{
    public const string MethodName = "operation-to-object mapping over the cached corpus parse";
    public const string Caution = "exact rows are an estimate read from the cached parse; candidates (needs parse) and may-lose words need a Trial parse for an exact answer";

    /// <summary>What a placement change does to one reading: nothing, maybe kills it (only a Trial tells), or kills it.</summary>
    internal enum Verdict { Unaffected, MayDie, Dead }

    private sealed class Plan(DraftStep step, string? objectText, string objectKind, string precision, string note, Func<ReadingMorph[], bool>? touches,
        Func<ReadingMorph[], Verdict>? judge = null, string? refusal = null)
    {
        public DraftStep Step { get; } = step;
        public string? Object { get; } = objectText;
        public string ObjectKind { get; } = objectKind;
        public string Precision { get; } = precision;
        public string Note { get; } = note;
        public Func<ReadingMorph[], bool>? Touches { get; } = touches;
        public Func<ReadingMorph[], Verdict>? Judge { get; } = judge;
        public string? Refusal { get; } = refusal;
        public long LostTypes, LostTokens, ReducedTypes, ReducedTokens, CandidateTypes, CandidateTokens, MayLoseTypes, MayLoseTokens;
    }

    private static int Rank(string outcome) => outcome switch
    {
        StructuralPrecision.Lost => 0, StructuralPrecision.MayLose => 1, StructuralPrecision.Reduced => 2, StructuralPrecision.CandidateWord => 3, StructuralPrecision.CappedWord => 4, _ => 5,
    };

    public static StructuralWhatIfReport Run(string draft, IReadOnlyList<DraftStep> steps, MorphCatalog catalog, StructureMap? structure, ParsedReadings readings,
        IReadOnlyList<(string Word, long Tokens)> words, bool complete, int limit, StructuralWordsWritten? written = null, Action<IReadOnlyList<StructuralWord>>? sink = null)
    {
        var plans = steps.Select(step => Classify(step, catalog, structure, readings)).ToList();
        var exact = plans.Where(plan => plan.Precision == StructuralPrecision.Exact).ToList();
        var placement = plans.Where(plan => plan.Precision == StructuralPrecision.Placement).ToList();
        var candidate = plans.Where(plan => plan.Precision == StructuralPrecision.Candidate).ToList();
        var affected = new List<StructuralWord>();
        var capped = new List<long>();
        var failed = new List<long>();
        long lostTokens = 0, reducedTokens = 0, candidateTokens = 0, mayLoseTokens = 0;
        int lost = 0, reduced = 0, candidates = 0, mayLose = 0;
        foreach (var (word, tokens) in words)
        {
            if (readings.Get(word) is not { } entry || entry.State == ReadingStates.Failed)
            {
                failed.Add(tokens);
                if (exact.Count + placement.Count > 0) affected.Add(new StructuralWord(word, tokens, StructuralPrecision.FailedWord, []));
                continue;
            }
            var morphs = entry.Readings.Select(reading => reading.Morphs.ToArray()).ToList();
            var dead = new bool[morphs.Count];
            var maybe = new bool[morphs.Count];
            var exactVia = new List<Plan>();
            foreach (var plan in exact)
            {
                var via = 0;
                for (var at = 0; at < morphs.Count; at++) if (plan.Touches!(morphs[at])) { via++; dead[at] = true; }
                if (via == 0) continue;
                exactVia.Add(plan);
                if (entry.MayBeIncomplete) continue;
                if (via == morphs.Count) { plan.LostTypes++; plan.LostTokens += tokens; }
                else { plan.ReducedTypes++; plan.ReducedTokens += tokens; }
            }
            var placedVia = new List<Plan>();
            foreach (var plan in placement)
            {
                int sure = 0, unsure = 0;
                for (var at = 0; at < morphs.Count; at++)
                {
                    var verdict = plan.Judge!(morphs[at]);
                    if (verdict == Verdict.Dead) { sure++; dead[at] = true; }
                    else if (verdict == Verdict.MayDie) { unsure++; maybe[at] = true; }
                }
                if (sure + unsure == 0) continue;
                placedVia.Add(plan);
                if (entry.MayBeIncomplete) continue;
                if (sure == morphs.Count) { plan.LostTypes++; plan.LostTokens += tokens; }
                else if (sure > 0) { plan.ReducedTypes++; plan.ReducedTokens += tokens; }
                else if (unsure == morphs.Count) { plan.MayLoseTypes++; plan.MayLoseTokens += tokens; }
                else { plan.CandidateTypes++; plan.CandidateTokens += tokens; }
            }
            var decided = exactVia.Concat(placedVia).ToList();
            if (decided.Count > 0 && entry.MayBeIncomplete)
            {
                capped.Add(tokens);
                affected.Add(new StructuralWord(word, tokens, StructuralPrecision.CappedWord, [.. decided.Select(plan => plan.Step.OperationId).Distinct(StringComparer.Ordinal)]));
                continue;
            }
            var touched = candidate.Where(plan => morphs.Any(reading => plan.Touches!(reading))).ToList();
            foreach (var plan in touched) { plan.CandidateTypes++; plan.CandidateTokens += tokens; }
            var anyReading = morphs.Count > 0;
            var allDead = anyReading && Enumerable.Range(0, morphs.Count).All(at => dead[at]);
            var allAtRisk = anyReading && Enumerable.Range(0, morphs.Count).All(at => dead[at] || maybe[at]);
            var anyDead = dead.Any(item => item);
            string? outcome = allDead ? StructuralPrecision.Lost : allAtRisk ? StructuralPrecision.MayLose : anyDead ? StructuralPrecision.Reduced
                : (maybe.Any(item => item) || touched.Count > 0) ? StructuralPrecision.CandidateWord : null;
            if (outcome is null) continue;
            if (outcome == StructuralPrecision.Lost) { lost++; lostTokens += tokens; }
            else if (outcome == StructuralPrecision.MayLose) { mayLose++; mayLoseTokens += tokens; }
            else if (outcome == StructuralPrecision.Reduced) { reduced++; reducedTokens += tokens; }
            else { candidates++; candidateTokens += tokens; }
            affected.Add(new StructuralWord(word, tokens, outcome, [.. decided.Concat(touched).Select(plan => plan.Step.OperationId).Distinct(StringComparer.Ordinal)]));
        }
        var ordered = affected.OrderBy(item => Rank(item.Outcome)).ThenByDescending(item => item.Tokens).ThenBy(item => item.Word, StringComparer.Ordinal).ToList();
        sink?.Invoke(ordered);
        var rows = plans.Select(plan => new DraftOperationRow(plan.Step.OperationId, plan.Step.Kind, plan.Object, plan.ObjectKind, plan.Precision, plan.Note,
            new TypesTokens((int)plan.LostTypes, plan.LostTokens), new TypesTokens((int)plan.ReducedTypes, plan.ReducedTokens), new TypesTokens((int)plan.CandidateTypes, plan.CandidateTokens),
            new TypesTokens((int)plan.MayLoseTypes, plan.MayLoseTokens), plan.Refusal)).ToList();
        return new StructuralWhatIfReport(draft, complete, MethodName, Caution, rows, new TypesTokens(lost, lostTokens), new TypesTokens(reduced, reducedTokens),
            new TypesTokens(capped.Count, capped.Sum()), new TypesTokens(failed.Count, failed.Sum()), new TypesTokens(candidates, candidateTokens), new TypesTokens(mayLose, mayLoseTokens),
            plans.Count(plan => plan.Precision == StructuralPrecision.NotAnalysed), plans.Count(plan => plan.Precision == StructuralPrecision.Refused), ordered.Count, [.. ordered.Take(limit)], written);
    }

    /// <summary>Writes every affected word, one line each. Without <paramref name="force"/> the file is created only if absent; false when it exists.</summary>
    public static bool Write(string path, IReadOnlyList<StructuralWord> words, bool force)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        FileStream stream;
        try { stream = new FileStream(full, force ? FileMode.Create : FileMode.CreateNew, FileAccess.Write); }
        catch (IOException) when (!force && File.Exists(full)) { return false; }
        using (stream)
        {
            var bytes = new System.Text.UTF8Encoding(false).GetBytes(string.Concat(words.Select(word =>
                string.Join('\t', word.Outcome, word.Word, word.Tokens.ToString(CultureInfo.InvariantCulture), string.Join(',', word.Operations)) + "\n")));
            stream.Write(bytes);
        }
        return true;
    }

    private static Plan Classify(DraftStep step, MorphCatalog catalog, StructureMap? structure, ParsedReadings readings)
    {
        var target = DraftSteps.GuidOf(step.Target);
        Func<ReadingMorph[], bool> Any(IEnumerable<ReadingTarget> targets)
        {
            var list = targets.ToList();
            return reading => reading.Any(morph => list.Any(item => item.Matches(morph)));
        }
        Plan Exact(string? text, string kind, string note, IEnumerable<ReadingTarget> targets) => new(step, text, kind, StructuralPrecision.Exact, note, Any(targets));
        Plan Not(string? text, string kind, string note) => new(step, text, kind, StructuralPrecision.NotAnalysed, note, null);
        string? FirstId(string property) => step.Ids.TryGetValue(property, out var found) ? found.FirstOrDefault() : null;

        switch (step.Kind)
        {
            case "lexical/lexEntry/remove" when target is not null:
                return Exact(target, "entry", "retires the entry: words whose every reading uses it are lost", [new ReadingTarget("entry", target)]);
            case "lexical/lexEntry/deleteMorphoSyntaxAnalyses" when target is not null:
                return Exact(target, "msa", "deletes the analysis: words whose every reading uses it are lost", [new ReadingTarget("msa", target)]);
            case "lexical/lexEntry/removeAlternateForm" when FirstId("form") is { } form:
                return Exact(form, "form", "removes the allomorph: words whose every reading uses it are lost", [new ReadingTarget("form", form)]);
            case "lexical/lexEntry/deleteAlternateForm" when step.Ids.TryGetValue("forms", out var survived) && survived.Count > 0 &&
                step.Ids.TryGetValue("duplicateSurvivors", out var survivors) && survivors.Count > 0:
                return Candidate(step, string.Join(",", survived), "form", "deletes allomorphs that have duplicate survivors: a word using one may still parse through the survivor, so these are candidates (needs parse), never lost",
                    survived.Select(id => new ReadingTarget("form", id)));
            case "lexical/lexEntry/deleteAlternateForm" when step.Ids.TryGetValue("forms", out var forms) && forms.Count > 0:
                return Exact(string.Join(",", forms), "form", "deletes the allomorphs: words whose every reading uses one are lost", forms.Select(id => new ReadingTarget("form", id)));
            case "grammar/partOfSpeech/deleteAffixSlots" when target is not null && structure?.KindOf(target) == StructureMap.Slot:
                return Exact(target, StructureMap.Slot, "removes the slot: words whose every reading uses an analysis that names the slot are lost (analyses as the project holds them now)",
                    structure.MsasOf(target).Select(msa => new ReadingTarget("msa", msa)));
        }
        if (Placed(step, target, structure) is { } placed) return placed;
        if (step.Kind.StartsWith("grammar/moCompoundRule/", StringComparison.Ordinal) || step.Kind.StartsWith("grammar/moEndoCompound/", StringComparison.Ordinal) ||
            step.Kind.StartsWith("grammar/moExoCompound/", StringComparison.Ordinal) || step.Kind == "grammar/moMorphData/createCompoundRule")
            return new Plan(step, target, "compound", StructuralPrecision.Candidate,
                "the parse does not record which rule built a compound: candidates are the words with a reading of two or more stems", reading => reading.Count(morph => morph.Kind == MorphKinds.Stem) >= 2);
        if (target is null) return Not(null, "unknown", "the operation names no existing object to follow through the parse");
        if (catalog.HasEntry(target))
            return Candidate(step, target, "entry", "changes the entry: candidates are the words whose readings use it", [new ReadingTarget("entry", target)]);
        if (catalog.Of(target) is not null)
            return Candidate(step, target, "msa", "changes the analysis: candidates are the words whose readings use it", [new ReadingTarget("msa", target)]);
        if (structure?.KindOf(target) is { } kind)
        {
            var reached = structure.MsasOf(target).Select(msa => new ReadingTarget("msa", msa)).Concat(structure.FormsOf(target).Select(form => new ReadingTarget("form", form)));
            return Candidate(step, target, kind, $"changes the {kind.Replace('-', ' ')}: candidates are the words whose readings use an analysis or allomorph that names it", reached);
        }
        if (readings.Mentions(target))
            return Candidate(step, target, "form", "changes the allomorph: candidates are the words whose readings use it", [new ReadingTarget("form", target)]);
        return Not(target, "unknown", $"the stored parse records no route through this {step.Kind.Split('/').ElementAtOrDefault(1) ?? "object"}; a Trial parse answers it");
    }

    private static Plan Candidate(DraftStep step, string id, string kind, string note, IEnumerable<ReadingTarget> targets)
    {
        var list = targets.ToList();
        return new Plan(step, id, kind, StructuralPrecision.Candidate, note, reading => reading.Any(morph => list.Any(item => item.Matches(morph))));
    }

    private const string NeedsTrial = "run a Trial";

    private static readonly string[] DerivationalRetargets =
    [
        "grammar/moDerivAffMsa/setFromPartOfSpeech", "grammar/moDerivAffMsa/clearFromPartOfSpeech", "grammar/moDerivAffMsa/setToPartOfSpeech", "grammar/moDerivAffMsa/clearToPartOfSpeech",
        "grammar/moDerivAffMsa/setFromInflectionClass", "grammar/moDerivAffMsa/clearFromInflectionClass", "grammar/moDerivAffMsa/setToInflectionClass", "grammar/moDerivAffMsa/clearToInflectionClass",
    ];

    private static Plan Refuse(DraftStep step, string? target, string kind, string why) =>
        new(step, target, kind, StructuralPrecision.Refused, $"'{step.Kind}' is refused: {why}; {NeedsTrial}.", null, null, RefusalCodes.QueryDraftOperationNeedsTrial);

    /// <summary>A class reparent or analysis retarget costed from the parse; null for any other operation.</summary>
    private static Plan? Placed(DraftStep step, string? target, StructureMap? structure)
    {
        string? FirstId(string property) => step.Ids.TryGetValue(property, out var found) ? found.FirstOrDefault() : null;
        if (DerivationalRetargets.Contains(step.Kind))
            return Refuse(step, target, "msa", "a derivational affix changes the category or class of everything built on it, which the stored parse does not record");
        var isReparent = step.Kind == "grammar/moInflClass/moveToOwner";
        var isPos = step.Kind is "grammar/moInflAffMsa/setPartOfSpeech" or "grammar/moInflAffMsa/clearPartOfSpeech" or "grammar/moStemMsa/setPartOfSpeech" or "grammar/moStemMsa/clearPartOfSpeech";
        var isStemClass = step.Kind is "grammar/moStemMsa/setInflectionClass" or "grammar/moStemMsa/clearInflectionClass";
        var isSlot = step.Kind == "grammar/moInflAffMsa/removeRefSlots";
        if (!isReparent && !isPos && !isStemClass && !isSlot) return null;
        if (target is null) return Refuse(step, null, "unknown", "it names no target object");
        if (structure is null) return Refuse(step, target, isReparent ? StructureMap.InflectionClass : "msa", "the project's classes, categories and slots could not be read");
        var isClear = step.Kind.Contains("/clear", StringComparison.Ordinal);
        if (isReparent)
        {
            var toOwner = FirstId("toOwner");
            if (structure.KindOf(target) != StructureMap.InflectionClass || toOwner is null)
                return Refuse(step, target, StructureMap.InflectionClass, "the class or its new owner is not one the project holds");
            var move = (target, structure.KindOf(toOwner) == StructureMap.InflectionClass ? toOwner : (string?)null);
            return new Plan(step, target, StructureMap.InflectionClass, StructuralPrecision.Placement,
                "reparents the class: a word may lose its readings where a stem of the class or a subclass met an affix allomorph that listed a class it no longer sits under (may lose; only a Trial parse decides)",
                null, reading => ReparentVerdict(reading, structure, move));
        }
        if (isPos)
        {
            var newPos = isClear ? null : FirstId("ref");
            if (!isClear && newPos is null) return Refuse(step, target, "msa", "the operation names no category");
            return new Plan(step, target, "msa", StructuralPrecision.Placement,
                "retargets the analysis's category: a reading is lost where the project's categories show an affix no longer attaches to its stem, and may be lost where they cannot show it (may lose; only a Trial parse decides)",
                null, reading => PosVerdict(reading, structure, target, newPos));
        }
        if (isStemClass)
        {
            var newClass = isClear ? null : FirstId("ref");
            if (!isClear && newClass is null) return Refuse(step, target, "msa", "the operation names no class");
            return new Plan(step, target, "msa", StructuralPrecision.Placement,
                "retargets the stem analysis's class: a word may lose its readings where an affix allomorph listed the old class (may lose; only a Trial parse decides)",
                null, reading => StemClassVerdict(reading, structure, target, newClass));
        }
        var slot = FirstId("member");
        var sole = slot is not null && structure.SlotCountOf(target) == 1 && structure.MsasOf(slot).Contains(target, StringComparer.OrdinalIgnoreCase);
        return new Plan(step, target, "msa", StructuralPrecision.Placement,
            sole ? "removes the only slot of the analysis: words whose every reading uses it are lost"
                : "removes one slot of an analysis that fills others: a word whose reading is built on that slot may be lost (may lose; only a Trial parse decides)",
            null, reading => reading.Any(morph => string.Equals(morph.Msa, target, StringComparison.OrdinalIgnoreCase))
                ? (sole ? Verdict.Dead : Verdict.MayDie) : Verdict.Unaffected);
    }

    private static bool Uses(ReadingMorph[] reading, string msa) => reading.Any(morph => string.Equals(morph.Msa, msa, StringComparison.OrdinalIgnoreCase));

    private static bool Matches(IEnumerable<string> chain, IReadOnlyCollection<string> listed) => chain.Any(id => listed.Contains(id, StringComparer.OrdinalIgnoreCase));

    private static Verdict ReparentVerdict(ReadingMorph[] reading, StructureMap structure, (string Moved, string? NewOwner) move)
    {
        var stems = reading.Where(morph => morph.Kind == MorphKinds.Stem && structure.StemClassOf(morph.Msa) is { } cls
            && structure.ClassChain(cls).Contains(move.Moved, StringComparer.OrdinalIgnoreCase)).Select(morph => structure.StemClassOf(morph.Msa)!).ToList();
        if (stems.Count == 0) return Verdict.Unaffected;
        // A derivation may change the class part way.
        if (reading.Any(morph => morph.Kind == MorphKinds.Derivational)) return Verdict.MayDie;
        foreach (var stem in stems)
        {
            var before = structure.ClassChain(stem).ToList();
            var after = structure.ClassChain(stem, move).ToList();
            foreach (var morph in reading.Where(morph => morph.Kind != MorphKinds.Stem))
            {
                var listed = structure.ClassesListedBy(morph.Form);
                if (listed.Count > 0 && Matches(before, listed) && !Matches(after, listed)) return Verdict.MayDie;
            }
        }
        return Verdict.Unaffected;
    }

    private static Verdict StemClassVerdict(ReadingMorph[] reading, StructureMap structure, string msa, string? newClass)
    {
        if (!Uses(reading, msa)) return Verdict.Unaffected;
        if (reading.Any(morph => morph.Kind == MorphKinds.Derivational)) return Verdict.MayDie;
        var before = structure.StemClassOf(msa) is { } old ? structure.ClassChain(old).ToList() : [];
        var after = newClass is null ? [] : structure.ClassChain(newClass).ToList();
        foreach (var morph in reading.Where(morph => morph.Kind != MorphKinds.Stem))
        {
            var listed = structure.ClassesListedBy(morph.Form);
            if (listed.Count > 0 && Matches(before, listed) && !Matches(after, listed)) return Verdict.MayDie;
        }
        return Verdict.Unaffected;
    }

    private static Verdict PosVerdict(ReadingMorph[] reading, StructureMap structure, string msa, string? newPos)
    {
        if (!Uses(reading, msa)) return Verdict.Unaffected;
        var stems = reading.Where(morph => morph.Kind == MorphKinds.Stem).ToList();
        // Certain only for one stem with inflectional affixes.
        if (stems.Count != 1 || reading.Any(morph => morph.Kind != MorphKinds.Stem && morph.Kind != MorphKinds.Inflectional)) return Verdict.MayDie;
        string? Now(string id) => string.Equals(id, msa, StringComparison.OrdinalIgnoreCase) ? newPos : structure.PosOf(id);
        bool? Fits(string stem, string affix, Func<string, string?> pos) =>
            pos(stem) is { } stemPos && pos(affix) is { } affixPos ? structure.PosChain(stemPos).Contains(affixPos, StringComparer.OrdinalIgnoreCase) : null;
        var verdict = Verdict.Unaffected;
        foreach (var affix in reading.Where(morph => morph.Kind == MorphKinds.Inflectional))
        {
            if (!string.Equals(affix.Msa, msa, StringComparison.OrdinalIgnoreCase) && !string.Equals(stems[0].Msa, msa, StringComparison.OrdinalIgnoreCase)) continue;
            var after = Fits(stems[0].Msa, affix.Msa, Now);
            if (after == true) continue;
            var before = Fits(stems[0].Msa, affix.Msa, structure.PosOf);
            if (after == false && before == true) return Verdict.Dead;
            verdict = Verdict.MayDie;
        }
        return verdict;
    }
}
