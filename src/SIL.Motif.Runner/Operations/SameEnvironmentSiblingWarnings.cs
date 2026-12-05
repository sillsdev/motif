using SIL.LCModel;
using SIL.LCModel.Core.Phonology;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.Effects;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Adds a Dry Run warning when a newly created allomorph has the same environments as a sibling of its entry, or more.
/// The warning states data only: which forms, which environments, and the order. It does not say which form the parser
/// selects, because that claim about FieldWorks and Hermit Crab needs the grounding rule of ADR 0037 asks for (a definition, an
/// fpc run on the C# reference and the conformance lead's verdict). <see cref="AllomorphBlockWarnings"/> keeps the claims
/// it already makes; this one covers the case it stays silent on, an equal or wider environment set.
/// </summary>
internal static class SameEnvironmentSiblingWarnings
{
    internal static void Append(LcmCache cache, IReadOnlyList<OperationEnvelope> operations, List<ExpectedEffect> effects)
    {
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var recognizer = AllomorphBlockWarnings.Recognizer(cache);
        var seen = new HashSet<Guid>();
        foreach (var operation in operations)
        {
            if (operation.Kind != LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms ||
                operation.EntityId is not { } id || !seen.Add(id.ToGuid()) ||
                !repository.TryGetObject(id.ToGuid(), out var found) || found is not IMoForm { Owner: ILexEntry entry } form) continue;
            var added = Environments(form, recognizer);
            if (added.Count == 0) continue;
            var order = entry.AlternateFormsOS.Concat(entry.LexemeFormOA is { } lexeme ? [lexeme] : []).ToList();
            foreach (var sibling in order.Where(other => other.Guid != form.Guid))
            {
                var existing = Environments(sibling, recognizer);
                if (existing.Count == 0 || !added.IsSupersetOf(existing)) continue;
                var warning = Warning(entry, form, sibling, added, existing, order);
                effects.Add(new(CanonicalId.FromGuid(entry.Guid), ExpectedEffect.WarningField, new Dictionary<string, string>(),
                    new Dictionary<string, string> { ["warning"] = warning },
                    System.Text.Json.JsonSerializer.SerializeToElement(new { warning })));
            }
        }
    }

    // Readable environments only: the loader drops the rest.
    private static SortedSet<string> Environments(IMoForm form, PhonEnvRecognizer? recognizer)
    {
        var declared = form switch
        {
            IMoAffixAllomorph affix => affix.PhoneEnvRC.Concat(affix.PositionRS).ToArray(),
            IMoStemAllomorph stem => stem.PhoneEnvRC.ToArray(),
            _ => [],
        };
        return new SortedSet<string>(declared
            .Where(item => recognizer is null || recognizer.Recognize(item.StringRepresentation?.Text ?? ""))
            .Select(item => item.StringRepresentation?.Text ?? AllomorphBlockWarnings.Name(item)), StringComparer.Ordinal);
    }

    private static string Warning(ILexEntry entry, IMoForm added, IMoForm sibling, SortedSet<string> addedEnvironments,
        SortedSet<string> siblingEnvironments, IReadOnlyList<IMoForm> order)
    {
        var (first, other) = (AllomorphBlockWarnings.Text(added), AllomorphBlockWarnings.Text(sibling));
        var same = addedEnvironments.SetEquals(siblingEnvironments)
            ? $"the same environments as '{other}' ({Join(siblingEnvironments)})"
            : $"every environment of '{other}' ({Join(siblingEnvironments)}) and also {Join(addedEnvironments.Except(siblingEnvironments))}";
        var position = order.ToList().FindIndex(form => form.Guid == added.Guid) < order.ToList().FindIndex(form => form.Guid == sibling.Guid)
            ? "before" : "after";
        var list = string.Join(", ", order.Select(form => form.Guid == added.Guid ? $"'{first}' (new)" : $"'{AllomorphBlockWarnings.Text(form)}'"));
        return $"Entry '{entry.HeadWord?.Text}': the new form '{first}' has {same}, and is listed {position} '{other}'; " +
            $"allomorph order decides which applies. Allomorph order: {list}.";
    }

    private static string Join(IEnumerable<string> items) => string.Join(" and ", items.Select(item => $"'{item}'"));
}
