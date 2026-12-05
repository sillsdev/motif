using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.Effects;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Adds a Dry Run warning for each compound rule a Draft deletes, naming what the rule joined and what refers to it or to
/// the member and result analyses it owns. The references are read before any operation runs, because the deletion clears
/// them; the warning lists them and stops nothing.
/// </summary>
internal static class CompoundRuleDeleteWarnings
{
    private const int Examples = 5;

    internal sealed record Referrer(string Id, string Description);

    internal sealed record Before(string Name, string Joins, IReadOnlyList<Referrer> Referrers);

    /// <summary>The name, members and referrers of every compound rule a Draft deletes, read before any operation runs.</summary>
    internal static Dictionary<Guid, Before> Read(LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        var result = new Dictionary<Guid, Before>();
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        foreach (var operation in operations.Where(op => op.Kind == CompoundRuleDeleteOperationKinds.Delete))
            if (operation.Target is { } target && repository.TryGetObject(target.ToGuid(), out var found) && found is IMoCompoundRule rule)
                result[rule.Guid] = new(Name(rule), Joins(rule), Referrers(rule));
        return result;
    }

    internal static void Append(IReadOnlyList<OperationEnvelope> operations, Dictionary<Guid, Before> before, List<ExpectedEffect> effects)
    {
        foreach (var operation in operations.Where(op => op.Kind == CompoundRuleDeleteOperationKinds.Delete))
        {
            if (operation.Target is not { } target || !before.TryGetValue(target.ToGuid(), out var rule)) continue;
            var references = rule.Referrers.Count == 0
                ? "nothing else refers to it"
                : $"{rule.Referrers.Count} object(s) refer to it or to its member analyses and lose that reference: " +
                  string.Join("; ", rule.Referrers.Take(Examples).Select(item => $"{item.Description} [{item.Id}]")) +
                  (rule.Referrers.Count > Examples ? $" and {rule.Referrers.Count - Examples} more (all {rule.Referrers.Count} are in this warning's preview objects)" : "");
            var warning = $"Deleting compound rule '{rule.Name}' ({rule.Joins}) removes every word it builds; {references}. " +
                "Run a Trial on known compounds to count the words that change; disabling the rule instead keeps it " +
                "(compose-edit-compound-rule).";
            effects.Add(new(target, ExpectedEffect.WarningField, new Dictionary<string, string>(),
                new Dictionary<string, string> { ["warning"] = warning },
                JsonSerializer.SerializeToElement(new
                {
                    warning, rule = target.Value, name = rule.Name, joins = rule.Joins, count = rule.Referrers.Count,
                    objects = rule.Referrers.Select(item => new { id = item.Id, description = item.Description }).ToArray(),
                })));
        }
    }

    private static string Name(IMoCompoundRule rule) =>
        rule.Name.BestAnalysisAlternative.Text is { Length: > 0 } text && text != "***" ? text : CanonicalId.FromGuid(rule.Guid).Value;

    /// <summary>What the rule joins and makes, such as "Noun + Noun makes a Noun": the guard text for a rule with no name.</summary>
    internal static string Joins(IMoCompoundRule rule) => rule is IMoBinaryCompoundRule binary
        ? $"{Category(binary.LeftMsaOA)} + {Category(binary.RightMsaOA)} makes a {Category(rule is IMoExoCompound exo ? exo.ToMsaOA : null, CompoundRule.OutputCategory(rule))}"
        : "no members";

    private static string Category(IMoStemMsa? member, IPartOfSpeech? fallback = null) =>
        (member?.PartOfSpeechRA ?? fallback) is { } pos
            ? pos.Name.BestAnalysisAlternative.Text is { Length: > 0 } text && text != "***" ? text : CanonicalId.FromGuid(pos.Guid).Value
            : "(no category)";

    private static List<Referrer> Referrers(IMoCompoundRule rule)
    {
        var owned = new HashSet<Guid> { rule.Guid };
        var subjects = new List<ICmObject> { rule };
        if (rule is IMoBinaryCompoundRule binary)
            foreach (var member in new ICmObject?[] { binary.LeftMsaOA, binary.RightMsaOA, (rule as IMoEndoCompound)?.OverridingMsaOA, (rule as IMoExoCompound)?.ToMsaOA })
                if (member is not null) { owned.Add(member.Guid); subjects.Add(member); }
        return subjects.SelectMany(item => item.ReferringObjects)
            .Where(user => !owned.Contains(user.Guid) && !IsOwnedBy(user, rule))
            .DistinctBy(user => user.Guid)
            .Select(user => new Referrer(CanonicalId.FromGuid(user.Guid).Value, $"{user.ClassName}"))
            .OrderBy(item => item.Description, StringComparer.Ordinal).ThenBy(item => item.Id, StringComparer.Ordinal).ToList();
    }

    private static bool IsOwnedBy(ICmObject value, ICmObject owner)
    {
        for (var current = value.Owner; current is not null; current = current.Owner)
            if (current.Guid == owner.Guid) return true;
        return false;
    }
}
