using SIL.LCModel;
using SIL.LCModel.Core.Phonology;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Model.Effects;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Adds a Dry Run warning when a touched allomorph's environment pre-empts a later allomorph of the same entry (ADR 0037).
/// Hermit Crab's loader adds an entry's allomorphs as alternates then lexeme form, and its disjunctive allomorph check
/// drops an allomorph when an earlier one that does not free-fluctuate with it has no environment or one that holds.
/// Neighbours with identical environments free-fluctuate. So an alternate with an environment blocks the unconditioned
/// lexeme form wherever it holds; the fix is an alternate carrying the lexeme form's text and the same environment.
/// Affix forms get one Hermit Crab allomorph per environment, and an earlier allomorph with inflection classes blocks only
/// words of those classes. Two forms with identical constraints but several environments each get their own warning: they do
/// not free-fluctuate, so the first listed blocks the later. Grounding: fpc fc46a78, edge-cases/disjunctive-recheck cell 'me'.
/// A stem form with several environments is one RootAllomorph (HCLoader.cs:858-870) and free-fluctuates with an equal-set sibling,
/// so it never warns. An affix form is written as one AffixProcessAllomorph per environment, form after form (HCLoader.cs:1166-1171,
/// 1627, 1654), so the first form's own allomorphs sit between the pair and the later form is blocked in at least one environment;
/// a left-context suffix environment is one allomorph too, its context moving into the input pattern, and the same adjacency decides.
/// Environment order within a form is unsorted (HCLoader.cs:1217-1220), so the warning never says which environment. Overlap between different environment texts, and the left-hand side of an affix process, are not considered. This reads the project's allomorphs, not a parse; a Trial counts the words that lose their parse.
/// </summary>
public static class AllomorphBlockWarnings
{
    /// <summary>One blocked affix allomorph pair in an entry's load order.</summary>
    public sealed record BlockedAllomorph(
        ILexEntry Entry,
        IMoForm Blocker,
        IMoForm Blocked,
        string BlockerText,
        string BlockedText,
        string Message);

    /// <summary>A Hermit Crab allomorph: a stem form, or one environment of an affix form.</summary>
    internal sealed record Hc(IMoForm Form, HashSet<string> Environments, HashSet<Guid> Classes, bool Bound, bool EnvFeatures)
    {
        internal bool ConstraintsEqual(Hc other) => Environments.SetEquals(other.Environments) && Classes.SetEquals(other.Classes)
            && Bound == other.Bound && EnvFeatures == other.EnvFeatures;
    }

    /// <summary>Finds every affix allomorph blocked by an earlier allomorph of the same entry.</summary>
    public static IReadOnlyList<BlockedAllomorph> FindAffixBlocks(LcmCache cache)
    {
        var recognizer = Recognizer(cache);
        var hits = new List<BlockedAllomorph>();
        foreach (var entry in cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                     .Where(entry => !entry.DoNotUseForParsing && entry.LexemeFormOA is IMoAffixAllomorph or IMoAffixProcess)
                     .OrderBy(entry => entry.Guid))
        {
            if (Model(entry, recognizer) is not { } allomorphs) continue;
            foreach (var (blocker, blocked, context) in FindPairs(allomorphs).Values)
            {
                var message = SameConstraintsOverSeveralEnvironments(allomorphs, blocker.Form, blocked.Form)
                    ? TwinWarning(entry, blocker, blocked, prefix: null)
                    : Warning(cache, entry, blocker, blocked, context);
                hits.Add(new BlockedAllomorph(entry, blocker.Form, blocked.Form, Text(blocker.Form), Text(blocked.Form), message));
            }
        }
        return hits;
    }

    internal static void Append(LcmCache cache, IReadOnlyList<OperationEnvelope> operations, List<ExpectedEffect> effects)
    {
        var touched = TouchedForms(cache, operations);
        if (touched.Count == 0) return;
        var recognizer = Recognizer(cache);
        foreach (var entry in touched.Values.Select(form => form.Owner).OfType<ILexEntry>().DistinctBy(entry => entry.Guid))
        {
            if (Model(entry, recognizer) is not { } allomorphs) continue;
            var reported = FindPairs(allomorphs, (a, b) => touched.ContainsKey(a.Form.Guid) || touched.ContainsKey(b.Form.Guid));
            foreach (var (blocker, blocked, context) in reported.Values)
            {
                if (SameConstraintsOverSeveralEnvironments(allomorphs, blocker.Form, blocked.Form))
                {
                    var twin = TwinWarning(entry, blocker, blocked, prefix: DryRunWarningMarkers.AlternateFormBlocked + ": ");
                    effects.Add(new(CanonicalId.FromGuid(entry.Guid), ExpectedEffect.WarningField, new Dictionary<string, string>(),
                        new Dictionary<string, string> { ["warning"] = twin },
                        System.Text.Json.JsonSerializer.SerializeToElement(new
                        {
                            warning = twin,
                            code = DryRunWarningMarkers.AlternateFormBlocked,
                            entry = CanonicalId.FromGuid(entry.Guid).Value,
                            blocked = Text(blocked.Form),
                            blockedId = CanonicalId.FromGuid(blocked.Form.Guid).Value,
                            blockedBy = Text(blocker.Form),
                            blockedById = CanonicalId.FromGuid(blocker.Form.Guid).Value,
                            cause = TwinCause,
                            nextSteps = TwinNextSteps(entry, blocked),
                        })));
                    continue;
                }
                var warning = Warning(cache, entry, blocker, blocked, context);
                effects.Add(new(CanonicalId.FromGuid(entry.Guid), ExpectedEffect.WarningField, new Dictionary<string, string>(),
                    new Dictionary<string, string> { ["warning"] = warning },
                    System.Text.Json.JsonSerializer.SerializeToElement(new { warning })));
            }
        }
    }

    private static Dictionary<(Guid, Guid), (Hc Blocker, Hc Blocked, SortedSet<string> Context)> FindPairs(
        List<Hc> allomorphs, Func<Hc, Hc, bool>? include = null)
    {
        var reported = new Dictionary<(Guid, Guid), (Hc Blocker, Hc Blocked, SortedSet<string> Context)>();
        for (var blocked = 0; blocked < allomorphs.Count; blocked++)
        {
            var blockers = new List<int>();
            for (var blocker = 0; blocker < blocked; blocker++)
                if (Blocks(allomorphs, blocker, blocked)) blockers.Add(blocker);
            // An earlier unconditioned form blocks everything after it, so report only it.
            if (blockers.FirstOrDefault(i => allomorphs[i].Environments.Count == 0, -1) is var bare and >= 0) blockers = [bare];
            foreach (var blocker in blockers)
            {
                var (a, b) = (allomorphs[blocker], allomorphs[blocked]);
                if (include is not null && !include(a, b)) continue;
                var key = (a.Form.Guid, b.Form.Guid);
                if (!reported.TryGetValue(key, out var found)) reported[key] = found = (a, b, []);
                foreach (var item in b.Environments.Count == 0 || a.Environments.Count == 0 ? a.Environments : a.Environments.Intersect(b.Environments))
                    found.Context.Add(item);
            }
        }
        return reported;
    }

    private const string TwinCause =
        "HermitCrab free variation needs every adjacent pair of allomorphs between the two forms to have equal constraints " +
        "(Black §3.1.4.1), and the loader writes one allomorph per environment, so not every allomorph of the later form is adjacent to its match.";

    // Affix forms only; stem forms never warn (fpc fc46a78 cell 'me', class summary).
    private static bool SameConstraintsOverSeveralEnvironments(IReadOnlyList<Hc> all, IMoForm first, IMoForm later)
    {
        var a = all.Where(hc => hc.Form == first).ToArray();
        var b = all.Where(hc => hc.Form == later).ToArray();
        if (a.Length < 2 || b.Length < 2 || a.Length != b.Length) return false;
        return a.All(left => b.Any(right => left.ConstraintsEqual(right))) && b.All(right => a.Any(left => left.ConstraintsEqual(right)));
    }

    // Runnable steps: list the entry's forms, then edit the blocked form's environments.
    private static string[] TwinNextSteps(ILexEntry entry, Hc blocked) =>
    [
        $"motif query forms --project <fwdata> --at baseline --where entry={CanonicalId.FromGuid(entry.Guid).Value}",
        "motif compose-edit-allomorph-condition --project <fwdata> --draft <name> --intent " +
            $"'{{\"target\":\"{CanonicalId.FromGuid(blocked.Form.Guid).Value}\",\"field\":\"phoneEnv\",\"expectedEnvironments\":[\"<id>\",\"<id>\"],\"environments\":[\"<id>\"]}}'",
    ];

    // fpc fc46a78 cell 'me' (rFw, rLEq): blocked in at least one environment, not all.
    private static string TwinWarning(ILexEntry entry, Hc blocker, Hc blocked, string? prefix) =>
        $"{prefix}Entry '{entry.HeadWord?.Text}': '{Text(blocked.Form)}' will be blocked by '{Text(blocker.Form)}' in at least one environment; '{Text(blocker.Form)}' is listed first. " +
        $"The two forms have the same constraints but each has several environments, and {TwinCause} " +
        $"So words that need '{Text(blocked.Form)}' in those environments lose their parse " +
        "(a Trial counts them). Next: " + string.Join(" Then: ", TwinNextSteps(entry, blocked));

    internal static PhonEnvRecognizer? Recognizer(LcmCache cache)
    {
        var phonology = cache.LangProject.PhonologicalDataOA;
        return phonology is null ? null : new PhonEnvRecognizer(
            phonology.AllPhonemes().Select(phoneme => phoneme.Replace("\u25cc", string.Empty)).ToArray(),
            phonology.AllNaturalClassAbbrs().ToArray());
    }

    /// <summary>The entry's allomorphs in load order, without abstract or empty forms.</summary>
    internal static List<Hc>? Model(ILexEntry entry, PhonEnvRecognizer? recognizer)
    {
        var forms = entry.AlternateFormsOS.Concat(entry.LexemeFormOA is { } lexeme ? [lexeme] : [])
            .Where(form => !form.IsAbstract && !string.IsNullOrEmpty(form.Form.VernacularDefaultWritingSystem.Text)).ToArray();
        if (forms.Any(form => form.MorphTypeRA?.Guid == MoMorphTypeTags.kguidMorphCircumfix)) return null;
        var affix = entry.LexemeFormOA is IMoAffixAllomorph or IMoAffixProcess;
        var classesApply = entry.MorphoSyntaxAnalysesOC.OfType<IMoInflAffMsa>().Any();
        var result = new List<Hc>();
        foreach (var form in forms)
        {
            var declared = form switch
            {
                IMoAffixAllomorph a => a.PhoneEnvRC.Concat(a.PositionRS).ToArray(),
                IMoStemAllomorph s => s.PhoneEnvRC.ToArray(),
                _ => null,
            };
            if (declared is null) continue;
            // An unreadable environment is dropped by the loader.
            var readable = declared.Where(item => recognizer is null || recognizer.Recognize(item.StringRepresentation?.Text ?? "")).ToArray();
            var environments = readable.Select(Name).Distinct().ToArray();
            var unconditioned = readable.Length < declared.Length || declared.Length == 0;
            var classes = classesApply && form is IMoAffixAllomorph withClasses
                ? withClasses.InflectionClassesRC.SelectMany(WithSubclasses).ToHashSet() : [];
            var bound = !affix && form.MorphTypeRA?.Guid is { } type &&
                (type == MoMorphTypeTags.kguidMorphBoundRoot || type == MoMorphTypeTags.kguidMorphBoundStem);
            var envFeatures = form is IMoAffixAllomorph { MsEnvFeaturesOA: { } features } && !features.IsEmpty;
            if (!affix) result.Add(new(form, environments.ToHashSet(), classes, bound, envFeatures));
            else
            {
                foreach (var environment in environments) result.Add(new(form, [environment], classes, bound, envFeatures));
                if (unconditioned) result.Add(new(form, [], classes, bound, envFeatures));
            }
        }
        return result;
    }

    private static IEnumerable<Guid> WithSubclasses(IMoInflClass item) =>
        item.SubclassesOC.SelectMany(WithSubclasses).Prepend(item.Guid);

    private static bool Blocks(IReadOnlyList<Hc> all, int first, int later)
    {
        var (a, b) = (all[first], all[later]);
        if (a.Form == b.Form || Text(a.Form) == Text(b.Form)) return false;
        if (a.Classes.Count > 0 && b.Classes.Count > 0 && !a.Classes.Overlaps(b.Classes)) return false;
        if (a.Environments.Count > 0 && b.Environments.Count > 0 && !a.Environments.Overlaps(b.Environments)) return false;
        // A bare form for fewer classes is the per-class form.
        if (a.Environments.Count == 0 && a.Classes.Count > 0 && (b.Classes.Count == 0 || (b.Classes.IsSupersetOf(a.Classes) &&
                b.Classes.Count > a.Classes.Count))) return false;
        if (FreeFluctuates(all, first, later)) return false;
        return a.Environments.Count == 0 || !Covered(all, first, later);
    }

    // The fix: another form with the blocked text and the blocker's constraints, next to the blocker.
    private static bool Covered(IReadOnlyList<Hc> all, int blocker, int blocked)
    {
        var (a, b) = (all[blocker], all[blocked]);
        for (var k = 0; k < all.Count; k++)
            if (k != blocker && all[k].Form != a.Form && all[k].Form != b.Form && Text(all[k].Form) == Text(b.Form) &&
                all[k].Environments.SetEquals(a.Environments) &&
                FreeFluctuates(all, Math.Min(k, blocker), Math.Max(k, blocker))) return true;
        return false;
    }

    internal static bool FreeFluctuates(IReadOnlyList<Hc> all, int from, int to)
    {
        for (var i = from; i < to; i++)
            if (!all[i].ConstraintsEqual(all[i + 1])) return false;
        return true;
    }

    private static string Warning(LcmCache cache, ILexEntry entry, Hc blocker, Hc blocked, IEnumerable<string> context)
    {
        var (first, later) = (Text(blocker.Form), Text(blocked.Form));
        var scope = blocker.Classes.Count == 0 ? "" : " for words of inflection class " + string.Join(" or ", blocker.Classes
            .Select(guid => cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(guid) is IMoInflClass item
                ? $"'{item.Name.BestAnalysisAlternative.Text}'" : guid.ToString("D")));
        var bound = blocker.Bound ? " (a bound root blocks only words that also carry an affix)" : "";
        var head = $"Entry '{entry.HeadWord?.Text}': the form '{first}' is listed before '{later}'";
        var sameConstraints = blocker.ConstraintsEqual(blocked);
        if (blocker.Environments.Count == 0)
        {
            if (sameConstraints)
                return $"{head} and has no environment, so Hermit Crab blocks '{later}' and every form after it{scope}{bound}, and words " +
                    $"that need them lose their parse. The two forms have the same constraints but are not adjacent, so they do not " +
                    $"free-fluctuate (Black §3.1.4.1). Order '{first}' and '{later}' next to each other.";
            return $"{head} and has no environment, so Hermit Crab blocks '{later}' and every form after it{scope}{bound}, and words " +
                $"that need them lose their parse. List '{first}' after the conditioned forms (allomorph order), or give it the " +
                "same environment and inflection classes as the form that follows it and order them next to each other (Black §3.1.4.1).";
        }
        var environment = string.Join(" or ", context.Select(item => $"'{Original(entry, item)}'"));
        var what = blocked.Environments.Count == 0 ? "unconditioned form" : "form";
        if (sameConstraints)
            return $"{head} and has the environment {environment}, so Hermit Crab blocks the {what} '{later}' wherever " +
                $"{environment} holds{scope}{bound}, and words that need '{later}' there lose their parse. The two forms have the same " +
                $"constraints but are not adjacent, so they do not free-fluctuate (Black §3.1.4.1). Order '{first}' and '{later}' next to each other.";
        return $"{head} and has the environment {environment}, so Hermit Crab blocks the {what} '{later}' wherever " +
            $"{environment} holds{scope}{bound}, and words that need '{later}' there lose their parse. Give '{later}' its own " +
            "alternate form with the same environment and inflection classes, next to it (allomorphs with identical constraints " +
            "free-fluctuate and do not block each other; Black §3.1.4.1).";
    }

    internal static string Text(IMoForm form) => form.Form.VernacularDefaultWritingSystem.Text is { Length: > 0 } text
        ? text : CanonicalId.FromGuid(form.Guid).Value;

    private static string Original(ILexEntry entry, string key) => entry.AlternateFormsOS.Concat(entry.LexemeFormOA is { } lexeme ? [lexeme] : [])
        .SelectMany(form => form switch
        {
            IMoAffixAllomorph a => a.PhoneEnvRC.Concat(a.PositionRS),
            IMoStemAllomorph s => s.PhoneEnvRC,
            _ => [],
        }).FirstOrDefault(item => Name(item) == key)?.StringRepresentation?.Text ?? key;

    internal static string Name(IPhEnvironment environment) =>
        string.Concat((environment.StringRepresentation?.Text ?? CanonicalId.FromGuid(environment.Guid).Value).Where(c => !char.IsWhiteSpace(c)));

    private static Dictionary<Guid, IMoForm> TouchedForms(LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var touched = new Dictionary<Guid, IMoForm>();
        var environments = new HashSet<Guid>();
        foreach (var operation in operations)
            foreach (var id in new[] { operation.Target, operation.EntityId })
            {
                if (id is not { } value || !repository.TryGetObject(value.ToGuid(), out var found)) continue;
                if (found is IMoForm { Owner: ILexEntry } form) touched[form.Guid] = form;
                else if (found is IPhEnvironment environment) environments.Add(environment.Guid);
            }
        if (environments.Count == 0) return touched;
        foreach (var form in cache.ServiceLocator.GetInstance<IMoStemAllomorphRepository>().AllInstances().Cast<IMoForm>()
                     .Concat(cache.ServiceLocator.GetInstance<IMoAffixAllomorphRepository>().AllInstances()))
            if (form.Owner is ILexEntry && (form is IMoStemAllomorph stem ? stem.PhoneEnvRC : ((IMoAffixAllomorph)form).PhoneEnvRC)
                    .Any(environment => environments.Contains(environment.Guid)))
                touched[form.Guid] = form;
        return touched;
    }
}
