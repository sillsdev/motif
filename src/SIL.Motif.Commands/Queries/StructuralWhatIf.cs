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
    public const string Caution = "exact rows are an estimate read from the cached parse; candidates (needs parse) need a Trial parse for an exact answer";

    private sealed class Plan(DraftStep step, string? objectText, string objectKind, string precision, string note, Func<ReadingMorph[], bool>? touches)
    {
        public DraftStep Step { get; } = step;
        public string? Object { get; } = objectText;
        public string ObjectKind { get; } = objectKind;
        public string Precision { get; } = precision;
        public string Note { get; } = note;
        public Func<ReadingMorph[], bool>? Touches { get; } = touches;
        public long LostTypes, LostTokens, ReducedTypes, ReducedTokens, CandidateTypes, CandidateTokens;
    }

    public static StructuralWhatIfReport Run(string draft, IReadOnlyList<DraftStep> steps, MorphCatalog catalog, StructureMap? structure, ParsedReadings readings,
        IReadOnlyList<(string Word, long Tokens)> words, bool complete, int limit, StructuralWordsWritten? written = null, Action<IReadOnlyList<StructuralWord>>? sink = null)
    {
        var plans = steps.Select(step => Classify(step, catalog, structure, readings)).ToList();
        var exact = plans.Where(plan => plan.Precision == StructuralPrecision.Exact).ToList();
        var candidate = plans.Where(plan => plan.Precision == StructuralPrecision.Candidate).ToList();
        var affected = new List<StructuralWord>();
        var capped = new List<long>();
        var failed = new List<long>();
        long lostTokens = 0, reducedTokens = 0, candidateTokens = 0;
        int lost = 0, reduced = 0, candidates = 0;
        foreach (var (word, tokens) in words)
        {
            if (readings.Get(word) is not { } entry || entry.State == ReadingStates.Failed)
            {
                failed.Add(tokens);
                if (exact.Count > 0) affected.Add(new StructuralWord(word, tokens, StructuralPrecision.FailedWord, []));
                continue;
            }
            var morphs = entry.Readings.Select(reading => reading.Morphs.ToArray()).ToList();
            var exactVia = new List<Plan>();
            foreach (var plan in exact)
            {
                var via = morphs.Count(reading => plan.Touches!(reading));
                if (via == 0) continue;
                exactVia.Add(plan);
                if (entry.MayBeIncomplete) continue;
                if (via == morphs.Count) { plan.LostTypes++; plan.LostTokens += tokens; }
                else { plan.ReducedTypes++; plan.ReducedTokens += tokens; }
            }
            if (exactVia.Count > 0 && entry.MayBeIncomplete)
            {
                capped.Add(tokens);
                affected.Add(new StructuralWord(word, tokens, StructuralPrecision.CappedWord, [.. exactVia.Select(plan => plan.Step.OperationId).Distinct(StringComparer.Ordinal)]));
                continue;
            }
            var touched = candidate.Where(plan => morphs.Any(reading => plan.Touches!(reading))).ToList();
            foreach (var plan in touched) { plan.CandidateTypes++; plan.CandidateTokens += tokens; }
            var allDead = exactVia.Count > 0 && !entry.MayBeIncomplete && morphs.Count > 0 && morphs.All(reading => exact.Any(plan => plan.Touches!(reading)));
            string? outcome = allDead ? StructuralPrecision.Lost : exactVia.Count > 0 ? StructuralPrecision.Reduced : touched.Count > 0 ? StructuralPrecision.CandidateWord : null;
            if (outcome is null) continue;
            if (outcome == StructuralPrecision.Lost) { lost++; lostTokens += tokens; }
            else if (outcome == StructuralPrecision.Reduced) { reduced++; reducedTokens += tokens; }
            else { candidates++; candidateTokens += tokens; }
            affected.Add(new StructuralWord(word, tokens, outcome, [.. exactVia.Concat(touched).Select(plan => plan.Step.OperationId).Distinct(StringComparer.Ordinal)]));
        }
        var ordered = affected.OrderBy(item => item.Outcome == StructuralPrecision.Lost ? 0 : item.Outcome == StructuralPrecision.Reduced ? 1 : item.Outcome == StructuralPrecision.CandidateWord ? 2 : item.Outcome == StructuralPrecision.CappedWord ? 3 : 4)
            .ThenByDescending(item => item.Tokens).ThenBy(item => item.Word, StringComparer.Ordinal).ToList();
        sink?.Invoke(ordered);
        var rows = plans.Select(plan => new DraftOperationRow(plan.Step.OperationId, plan.Step.Kind, plan.Object, plan.ObjectKind, plan.Precision, plan.Note,
            new TypesTokens((int)plan.LostTypes, plan.LostTokens), new TypesTokens((int)plan.ReducedTypes, plan.ReducedTokens), new TypesTokens((int)plan.CandidateTypes, plan.CandidateTokens))).ToList();
        return new StructuralWhatIfReport(draft, complete, MethodName, Caution, rows, new TypesTokens(lost, lostTokens), new TypesTokens(reduced, reducedTokens),
            new TypesTokens(capped.Count, capped.Sum()), new TypesTokens(failed.Count, failed.Sum()), new TypesTokens(candidates, candidateTokens),
            plans.Count(plan => plan.Precision == StructuralPrecision.NotAnalysed), ordered.Count, [.. ordered.Take(limit)], written);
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
}
