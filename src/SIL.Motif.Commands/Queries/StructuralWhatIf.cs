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

    private sealed class Plan(DraftStep step, string? objectText, string objectKind, string precision, string note, Func<ReadingMorph[], bool>? touches,
        Func<ReadingMorph[], bool>? atRisk = null, string? refusal = null)
    {
        public DraftStep Step { get; } = step;
        public string? Object { get; } = objectText;
        public string ObjectKind { get; } = objectKind;
        public string Precision { get; } = precision;
        public string Note { get; } = note;
        public Func<ReadingMorph[], bool>? Touches { get; } = touches;
        public Func<ReadingMorph[], bool>? AtRisk { get; } = atRisk;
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
        var overlay = structure is null ? null : PlacementOverlay.From(steps, structure);
        var plans = steps.Select(step => Classify(step, catalog, structure, readings, overlay)).ToList();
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
                var unsure = 0;
                for (var at = 0; at < morphs.Count; at++)
                    if (plan.AtRisk!(morphs[at])) { unsure++; maybe[at] = true; }
                if (unsure == 0) continue;
                placedVia.Add(plan);
                if (entry.MayBeIncomplete) continue;
                if (unsure == morphs.Count) { plan.MayLoseTypes++; plan.MayLoseTokens += tokens; }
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

    private static Plan Classify(DraftStep step, MorphCatalog catalog, StructureMap? structure, ParsedReadings readings, PlacementOverlay? overlay)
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
            case "grammar/partOfSpeech/deleteAffixSlots" when target is not null && structure?.KindOf(target) == StructureMap.Slot && overlay is not null:
            {
                var users = structure.MsasOf(target).ToList();
                return new Plan(step, target, StructureMap.Slot, StructuralPrecision.Placement,
                    "removes the slot: an affix left with no slot may still apply as a partial rule, so words whose readings use an analysis in the slot may lose them (may lose; only a Trial parse decides)",
                    null, reading => overlay.AtRisk(reading) && reading.Any(morph => users.Contains(morph.Msa, StringComparer.OrdinalIgnoreCase)));
            }
        }
        if (Placed(step, target, structure, overlay) is { } placed) return placed;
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
    private static Plan? Placed(DraftStep step, string? target, StructureMap? structure, PlacementOverlay? overlay)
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
        if (structure is null || overlay is null) return Refuse(step, target, isReparent ? StructureMap.InflectionClass : "msa", "the project's classes, categories and slots could not be read");
        if (isReparent)
        {
            var toOwner = FirstId("toOwner");
            if (structure.KindOf(target) != StructureMap.InflectionClass || toOwner is null)
                return Refuse(step, target, StructureMap.InflectionClass, "the class or its new owner is not one the project holds");
            if (overlay.Looped) return Refuse(step, target, StructureMap.InflectionClass, "the Draft moves a class under itself or one of its own subclasses");
            if (overlay.RulesAbout(overlay.ReparentClasses(target)) is { Count: > 0 } rules)
                return Refuse(step, target, StructureMap.InflectionClass, $"phonological rule(s) {string.Join(", ", rules)} require or exclude a class this move changes");
            return new Plan(step, target, StructureMap.InflectionClass, StructuralPrecision.Placement,
                "reparents the class: a word may lose its readings where a stem of the class or a subclass met an affix allomorph that listed a class it no longer sits under (may lose; only a Trial parse decides)",
                null, reading => overlay.AtRisk(reading) && overlay.InSubtree(reading, target));
        }
        if (isPos)
            return new Plan(step, target, "msa", StructuralPrecision.Placement,
                "retargets the analysis's category: a word may lose its readings where the new category does not provably fit its stem and affixes, or changes a default class (may lose; only a Trial parse decides, and a retarget may also license other readings)",
                null, reading => overlay.AtRisk(reading) && Uses(reading, target));
        if (isStemClass)
        {
            if (overlay.RulesAbout(overlay.StemClassChanges(target)) is { Count: > 0 } rules)
                return Refuse(step, target, "msa", $"phonological rule(s) {string.Join(", ", rules)} require or exclude a class this change touches");
            return new Plan(step, target, "msa", StructuralPrecision.Placement,
                "retargets the stem analysis's class: a word may lose its readings where an affix allomorph listed the old class (may lose; only a Trial parse decides)",
                null, reading => overlay.AtRisk(reading) && Uses(reading, target));
        }
        return new Plan(step, target, "msa", StructuralPrecision.Placement,
            "removes a slot of the analysis: an affix left with no slot may still apply as a partial rule, and a slot move is removal plus addition, so words using it may lose their readings (may lose; only a Trial parse decides)",
            null, reading => overlay.AtRisk(reading) && Uses(reading, target));
    }

    private static bool Uses(ReadingMorph[] reading, string msa) => reading.Any(morph => string.Equals(morph.Msa, msa, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// The net result of every placement operation of a Draft, applied to the project's classes, categories and slots at once, so each
/// reading is judged against the project as the whole Draft leaves it. A reading is at risk when its licence rests on a placement
/// the Draft changes, or on one the parse does not record; the overlay never reports a reading as certainly lost.
/// </summary>
internal sealed class PlacementOverlay
{
    private readonly StructureMap _structure;
    private readonly Dictionary<string, string?> _owners = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _stemClass = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _pos = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _unslotted = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _changedClasses = new(StringComparer.OrdinalIgnoreCase);

    public bool Looped { get; private set; }

    private PlacementOverlay(StructureMap structure) => _structure = structure;

    public static PlacementOverlay From(IReadOnlyList<DraftStep> steps, StructureMap structure)
    {
        var overlay = new PlacementOverlay(structure);
        foreach (var step in steps)
        {
            var target = DraftSteps.GuidOf(step.Target);
            string? Id(string property) => step.Ids.TryGetValue(property, out var found) ? found.FirstOrDefault() : null;
            if (target is null) continue;
            switch (step.Kind)
            {
                case "grammar/moInflClass/moveToOwner" when Id("toOwner") is { } to:
                    overlay._owners[target] = structure.KindOf(to) == StructureMap.InflectionClass ? to : null;
                    break;
                case "grammar/moInflAffMsa/setPartOfSpeech" or "grammar/moStemMsa/setPartOfSpeech": overlay._pos[target] = Id("ref"); break;
                case "grammar/moInflAffMsa/clearPartOfSpeech" or "grammar/moStemMsa/clearPartOfSpeech": overlay._pos[target] = null; break;
                case "grammar/moStemMsa/setInflectionClass": overlay._stemClass[target] = Id("ref"); break;
                case "grammar/moStemMsa/clearInflectionClass": overlay._stemClass[target] = null; break;
                case "grammar/moInflAffMsa/removeRefSlots": overlay._unslotted.Add(target); break;
                case "grammar/partOfSpeech/deleteAffixSlots" when structure.KindOf(target) == StructureMap.Slot:
                    foreach (var msa in structure.MsasOf(target)) overlay._unslotted.Add(msa);
                    break;
            }
        }
        foreach (var moved in overlay._owners.Keys)
            if (structure.Loops(moved, overlay._owners)) overlay.Looped = true;
        if (!overlay.Looped)
            foreach (var cls in structure.Classes)
                if (!structure.ClassChain(cls).SequenceEqual(structure.ClassChain(cls, overlay._owners), StringComparer.OrdinalIgnoreCase)) overlay._changedClasses.Add(cls);
        return overlay;
    }

    /// <summary>The class and every class below it, and the classes above it before and after the move: the classes a phonological rule may name.</summary>
    public IReadOnlyCollection<string> ReparentClasses(string moved)
    {
        var all = new HashSet<string>(_changedClasses, StringComparer.OrdinalIgnoreCase) { moved };
        foreach (var cls in _structure.Classes.Where(cls => _structure.ClassChain(cls).Contains(moved, StringComparer.OrdinalIgnoreCase)).ToList())
            foreach (var up in _structure.ClassChain(cls).Concat(_structure.ClassChain(cls, _owners))) all.Add(up);
        return all;
    }

    public IReadOnlyCollection<string> StemClassChanges(string msa)
    {
        var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cls in new[] { _structure.StemClassOf(msa), _stemClass.GetValueOrDefault(msa) }.Where(item => item is not null))
            foreach (var up in _structure.ClassChain(cls!)) all.Add(up);
        return all;
    }

    /// <summary>The ids of phonological rules that require or exclude any of the classes, sorted.</summary>
    public IReadOnlyCollection<string> RulesAbout(IReadOnlyCollection<string> classes) =>
        [.. classes.SelectMany(_structure.RulesNaming).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal)];

    /// <summary>The stem class, else its category default.</summary>
    private string? EffectiveClass(string msa, bool after)
    {
        var own = after && _stemClass.TryGetValue(msa, out var set) ? set : _structure.StemClassOf(msa);
        if (own is not null) return own;
        var pos = after && _pos.TryGetValue(msa, out var moved) ? moved : _structure.PosOf(msa);
        return pos is null ? null : _structure.DefaultClassOf(pos);
    }

    /// <summary>Whether a stem of the reading sits in the class's subtree as the project holds it now.</summary>
    public bool InSubtree(ReadingMorph[] reading, string moved) =>
        reading.Any(morph => morph.Kind == MorphKinds.Stem && EffectiveClass(morph.Msa, false) is { } cls && _structure.ClassChain(cls).Contains(moved, StringComparer.OrdinalIgnoreCase))
        || Unevaluable(reading);

    private static bool Unevaluable(ReadingMorph[] reading) =>
        reading.Any(morph => morph.Kind == MorphKinds.Derivational) || reading.Count(morph => morph.Kind == MorphKinds.Stem) >= 2;

    private static bool Matches(IEnumerable<string> chain, IReadOnlyCollection<string> listed) => chain.Any(id => listed.Contains(id, StringComparer.OrdinalIgnoreCase));

    private bool Narrows(string cls, IReadOnlyCollection<string> listed) =>
        Matches(_structure.ClassChain(cls), listed) && !Matches(_structure.ClassChain(cls, _owners), listed);

    /// <summary>Whether the reading may stop parsing once the whole Draft is applied.</summary>
    public bool AtRisk(ReadingMorph[] reading)
    {
        var stems = reading.Where(morph => morph.Kind == MorphKinds.Stem).ToList();
        var lists = reading.Where(morph => morph.Kind != MorphKinds.Stem).SelectMany(morph => _structure.ClassListsOf(morph.Form)).ToList();
        foreach (var stem in stems)
        {
            var before = EffectiveClass(stem.Msa, false);
            var after = EffectiveClass(stem.Msa, true);
            if (before is null) continue;
            foreach (var list in lists)
                if (Matches(_structure.ClassChain(before), list) && (after is null || !Matches(_structure.ClassChain(after, _owners), list))) return true;
        }
        // A derivation or compound may change the class unseen.
        if (Unevaluable(reading) && lists.Any(list => _changedClasses.Any(cls => Narrows(cls, list)))) return true;
        if (Unevaluable(reading) && reading.Any(morph => _stemClass.ContainsKey(morph.Msa) || _pos.ContainsKey(morph.Msa))) return true;
        if (reading.Any(morph => _unslotted.Contains(morph.Msa))) return true;
        var moved = reading.Where(morph => _pos.ContainsKey(morph.Msa)).ToList();
        if (moved.Count == 0) return false;
        // A category change is safe only for one stem and inflectional affixes whose new categories provably still fit.
        if (stems.Count != 1 || reading.Any(morph => morph.Kind != MorphKinds.Stem && morph.Kind != MorphKinds.Inflectional)) return true;
        if (_pos.ContainsKey(stems[0].Msa) && reading.Length > 1) return true;
        foreach (var affix in reading.Where(morph => morph.Kind == MorphKinds.Inflectional && _pos.ContainsKey(morph.Msa)))
        {
            var stemPos = _pos.TryGetValue(stems[0].Msa, out var newStem) ? newStem : _structure.PosOf(stems[0].Msa);
            var affixPos = _pos[affix.Msa];
            if (stemPos is null || affixPos is null || !_structure.PosChain(stemPos).Contains(affixPos, StringComparer.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
