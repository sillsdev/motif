using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.Effects;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Adds a Dry Run warning when a touched allomorph's environment pre-empts a later allomorph of the same entry (ADR 0037).
/// Hermit Crab's loader adds an entry's allomorphs as alternates then lexeme form, and its disjunctive allomorph check
/// drops an allomorph when an earlier one that does not free-fluctuate with it has no environment or one that holds.
/// Neighbours with identical environments free-fluctuate. So an alternate with an environment blocks the unconditioned
/// lexeme form wherever it holds; the fix is an alternate carrying the lexeme form's text and the same environment.
/// This reads the project's allomorphs, not a parse; a Trial counts the words that lose their parse.
/// </summary>
internal static class AllomorphBlockWarnings
{
    internal static void Append(LcmCache cache, IReadOnlyList<OperationEnvelope> operations, List<ExpectedEffect> effects)
    {
        var touched = TouchedForms(cache, operations);
        if (touched.Count == 0) return;
        var reported = new HashSet<(Guid, Guid)>();
        foreach (var entry in touched.Values.Select(form => form.Owner).OfType<ILexEntry>().DistinctBy(entry => entry.Guid))
        {
            var forms = Ordered(entry);
            for (var blocker = 0; blocker < forms.Count; blocker++)
            {
                var blockerEnvironments = Environments(forms[blocker]);
                if (blockerEnvironments.Count == 0) continue;
                for (var blocked = blocker + 1; blocked < forms.Count; blocked++)
                {
                    if (!touched.ContainsKey(forms[blocker].Guid) && !touched.ContainsKey(forms[blocked].Guid)) continue;
                    if (FreeFluctuates(forms, blocker, blocked)) continue;
                    var blockedEnvironments = Environments(forms[blocked]);
                    var shared = blockerEnvironments.Where(blockedEnvironments.Contains).ToArray();
                    if (blockedEnvironments.Count != 0 && shared.Length == 0) continue;
                    if (Covered(forms, blocker, blocked, blockerEnvironments)) continue;
                    if (!reported.Add((forms[blocker].Guid, forms[blocked].Guid))) continue;
                    IEnumerable<string> context = blockedEnvironments.Count == 0 ? blockerEnvironments : shared;
                    var warning = Warning(entry, forms[blocker], forms[blocked], context, blockedEnvironments.Count == 0);
                    effects.Add(new(CanonicalId.FromGuid(entry.Guid), "dryRunWarning", new Dictionary<string, string>(),
                        new Dictionary<string, string> { ["warning"] = warning },
                        System.Text.Json.JsonSerializer.SerializeToElement(new { warning })));
                }
            }
        }
    }

    /// <summary>The entry's allomorphs in the order the Hermit Crab loader adds them: alternates, then the lexeme form.</summary>
    internal static IReadOnlyList<IMoForm> Ordered(ILexEntry entry) =>
        entry.AlternateFormsOS.Concat(entry.LexemeFormOA is { } lexeme ? [lexeme] : []).ToArray();

    internal static string Warning(ILexEntry entry, IMoForm blocker, IMoForm blocked, IEnumerable<string> context, bool unconditioned)
    {
        var environment = string.Join(" or ", context.Select(item => $"'{item}'"));
        var blockedKind = unconditioned ? "unconditioned form" : "form with a less specific environment";
        return $"Entry '{entry.HeadWord?.Text}': the alternate form '{Text(blocker)}' is listed before the {blockedKind} " +
            $"'{Text(blocked)}' and has the environment {environment}, so Hermit Crab blocks '{Text(blocked)}' wherever " +
            $"{environment} holds, and words that need '{Text(blocked)}' there lose their parse. Give '{Text(blocked)}' " +
            $"its own alternate form with the same environment (allomorphs with identical environments do not block each " +
            "other), or move the environment to a form listed after it.";
    }

    // The fix: another form with the blocked text carries the blocker's environments.
    private static bool Covered(IReadOnlyList<IMoForm> forms, int blocker, int blocked, HashSet<string> environments) =>
        forms.Where((form, index) => index != blocked && index != blocker && Text(form) == Text(forms[blocked]))
            .Any(form => Environments(form).SetEquals(environments));

    private static bool FreeFluctuates(IReadOnlyList<IMoForm> forms, int from, int to)
    {
        for (var i = from; i < to; i++)
            if (!Environments(forms[i]).SetEquals(Environments(forms[i + 1]))) return false;
        return true;
    }

    private static string Text(IMoForm form) => form.Form.VernacularDefaultWritingSystem.Text is { Length: > 0 } text
        ? text : CanonicalId.FromGuid(form.Guid).Value;

    private static HashSet<string> Environments(IMoForm form)
    {
        var environments = form switch
        {
            IMoStemAllomorph stem => stem.PhoneEnvRC.ToArray(),
            IMoAffixAllomorph affix => affix.PhoneEnvRC.ToArray(),
            _ => [],
        };
        return environments.Select(Name).ToHashSet(StringComparer.Ordinal);
    }

    private static string Name(IPhEnvironment environment) =>
        environment.StringRepresentation?.Text is { Length: > 0 } text ? text : CanonicalId.FromGuid(environment.Guid).Value;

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
