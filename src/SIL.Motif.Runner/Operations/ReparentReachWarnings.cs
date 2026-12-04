using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Names every object whose inflection class reach changes when a Draft moves a class to another owner. HermitCrab reads a
/// class an affix names as that class and all its subclasses (FieldWorks HCLoader.LoadAllInflClasses over an allomorph's
/// InflectionClassesRC and a derivational MSA's FromInflectionClassRA), while a stem, and the output of a derivational MSA
/// (ToInflectionClassRA), carry exactly the one class they name, so they are reached by the affixes naming that class or an
/// ancestor of it. A move therefore changes two things, both over the classes in the difference of the old and new owner
/// chains: an affix that names a class only the old chain holds stops reaching the moved class and its subclasses, one that
/// names a class only the new chain holds starts to; and a stem or output class inside the moved subtree is reached by
/// different affixes. Slots and templates carry no class. Each group is one warning with a count and a few examples; its
/// preview carries every object, so nothing is cut silently. The old chain and subtree of every moved class are read before any operation runs, so a Draft that moves a class and then one of its subclasses is judged against the grammar as it was.
/// </summary>
internal static class ReparentReachWarnings
{
    private const int Examples = 5;

    /// <summary>The owner chain and subtree of every class a Draft moves, read before any operation runs.</summary>
    internal static Dictionary<Guid, (List<Guid> Chain, List<Guid> Subtree)> Before(LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        var before = new Dictionary<Guid, (List<Guid>, List<Guid>)>();
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        foreach (var operation in operations.Where(op => op.Kind == MoInflClassMoveOperationKinds.MoveToOwner))
            if (operation.Target is { } target && repository.TryGetObject(target.ToGuid(), out var found) && found is IMoInflClass moved)
                before[moved.Guid] = (Chain(moved.Owner).Select(item => item.Guid).ToList(), Subtree(moved).Select(item => item.Guid).ToList());
        return before;
    }

    internal static void Append(LcmCache cache, IReadOnlyList<OperationEnvelope> operations,
        Dictionary<Guid, (List<Guid> Chain, List<Guid> Subtree)> before, List<ExpectedEffect> effects)
    {
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        foreach (var operation in operations.Where(op => op.Kind == MoInflClassMoveOperationKinds.MoveToOwner))
        {
            if (operation.After is not { } after || operation.Target is not { } target ||
                !repository.TryGetObject(target.ToGuid(), out var found) || found is not IMoInflClass moved) continue;
            var payload = MoInflClassMovePayload.Parse(after);
            var oldChain = before.TryGetValue(moved.Guid, out var pre)
                ? Existing(repository, pre.Chain).ToList()
                : Chain(Owner(repository, payload.FromOwner));
            var newChain = Chain(moved.Owner);
            var lost = oldChain.Where(item => !newChain.Contains(item)).ToArray();
            var gained = newChain.Where(item => !oldChain.Contains(item)).ToArray();
            if (lost.Length == 0 && gained.Length == 0) continue;
            var subtree = Subtree(moved).Concat(before.TryGetValue(moved.Guid, out var preTree)
                ? Existing(repository, preTree.Subtree) : [])
                .DistinctBy(item => item.Guid).ToArray();
            foreach (var (direction, changed) in new[] { ("lose", lost), ("gain", gained) })
            {
                if (changed.Length == 0) continue;
                var names = string.Join(", ", changed.Select(Name));
                var subclasses = subtree.Length - 1;
                var requirerHead = $"{direction} {Name(moved)} and its {subclasses} subclasses";
                var requirerTail = direction == "lose"
                    ? $"Before the move they matched {Name(moved)} and its subclasses; after it they do not"
                    : $"Before the move they did not match {Name(moved)} or its subclasses; after it they do";
                var reached = changed.Select(item => (item, hits: Referrers(item))).Where(pair => pair.hits.Count > 0).ToArray();
                var from = ChainName(oldChain);
                var to = ChainName(newChain);
                Group(effects, moved, "allomorph restriction(s)", direction, requirerHead, requirerTail,
                    reached.SelectMany(pair => pair.hits.OfType<IMoAffixForm>().Select(form => (Obj: (ICmObject)form, Why: pair.item))),
                    (form, why) => $"allomorph {AllomorphBlockWarnings.Text((IMoForm)form)} of {OwnerName(form)} (restricted to {Name(why)})", from, to);
                Group(effects, moved, "derivational from-class restriction(s)", direction, requirerHead, requirerTail,
                    reached.SelectMany(pair => pair.hits.OfType<IMoDerivAffMsa>().Where(msa => msa.FromInflectionClassRA == pair.item)
                        .Select(msa => (Obj: (ICmObject)msa, Why: pair.item))),
                    (msa, why) => $"derivational affix {OwnerName(msa)} (from class {Name(why)})", from, to);
                Group(effects, moved, "phonological rule feature(s)", direction, requirerHead, requirerTail,
                    reached.SelectMany(pair => pair.hits.OfType<IPhPhonRuleFeat>().Where(feat => feat.ItemRA == pair.item)
                        .Select(feat => (Obj: (ICmObject)feat, Why: pair.item))),
                    (feat, why) => $"phonological rule feature {((IPhPhonRuleFeat)feat).Name.BestAnalysisAlternative.Text} (names class {Name(why)})", from, to);
                if (reached.Length == 0) continue;
                // A carrier's own class is unchanged; the affixes naming the changed ancestors reach it differently.
                var carriers = subtree.SelectMany(item => item.ReferringObjects.Select(referrer => (Referrer: referrer, Class: item))).ToArray();
                var carrierHead = $"{(direction == "lose" ? "are no longer" : "are newly")} reached by affixes restricted to {names}";
                var carrierTail = direction == "lose"
                    ? $"Those affixes matched them before the move through {Name(moved)}'s old owner"
                    : $"Those affixes match them after the move through {Name(moved)}'s new owner";
                Group(effects, moved, "stem class(es)", direction, carrierHead, carrierTail,
                    carriers.Where(pair => pair.Referrer is IMoStemMsa).Select(pair => (Obj: pair.Referrer, Why: pair.Class)),
                    (msa, why) => msa.Owner is ILexEntry ? $"stem {OwnerName(msa)} (class {Name(why)})" : $"compound rule {RuleName(msa)} output (class {Name(why)})", from, to);
                Group(effects, moved, "derivational output class(es)", direction, carrierHead, carrierTail,
                    carriers.Where(pair => pair.Referrer is IMoDerivAffMsa msa && msa.ToInflectionClassRA == pair.Class).Select(pair => (Obj: pair.Referrer, Why: pair.Class)),
                    (msa, why) => $"derivational affix {OwnerName(msa)} (output class {Name(why)})", from, to);
                Group(effects, moved, "part of speech default(s)", direction, carrierHead, carrierTail,
                    carriers.Where(pair => pair.Referrer is IPartOfSpeech category && category.DefaultInflectionClassRA == pair.Class)
                        .Select(pair => (Obj: pair.Referrer, Why: pair.Class)),
                    (category, why) => $"default class {Name(why)} of {PosName((IPartOfSpeech)category)}", from, to);
            }
        }
    }

    private static void Group(List<ExpectedEffect> effects, IMoInflClass moved, string kind, string direction, string head, string tail,
        IEnumerable<(ICmObject Obj, IMoInflClass Why)> objects, Func<ICmObject, IMoInflClass, string> describe, string from, string to)
    {
        var items = objects.DistinctBy(pair => (pair.Obj.Guid, pair.Why.Guid))
            .Select(pair => (Id: CanonicalId.FromGuid(pair.Obj.Guid).Value, Text: describe(pair.Obj, pair.Why)))
            .OrderBy(pair => pair.Text, StringComparer.Ordinal).ThenBy(pair => pair.Id, StringComparer.Ordinal).ToArray();
        if (items.Length == 0) return;
        var more = items.Length > Examples ? $" and {items.Length - Examples} more (all {items.Length} are in this warning's preview objects)" : "";
        var warning = $"Moving class {Name(moved)} from {from} to {to} changes class reach: {items.Length} {kind} {head}. {tail}: " +
            $"{string.Join("; ", items.Take(Examples).Select(item => $"{item.Text} [{item.Id}]"))}{more}. " +
            $"Run a Trial to count the words that change. See {InflectionClassRecipe.HelpPage}.";
        var objectsJson = items.Select(item => new { id = item.Id, description = item.Text }).ToArray();
        effects.Add(new(CanonicalId.FromGuid(moved.Guid), ExpectedEffect.WarningField, new Dictionary<string, string>(),
            new Dictionary<string, string> { ["warning"] = warning },
            JsonSerializer.SerializeToElement(new { warning, kind, direction, count = items.Length, objects = objectsJson })));
    }

    /// <summary>The allomorph forms, derivational MSAs and rule features that name the class.</summary>
    private static List<ICmObject> Referrers(IMoInflClass item) =>
        item.ReferringObjects.Where(referrer => referrer is IMoAffixForm or IMoDerivAffMsa or IPhPhonRuleFeat).ToList();

    private static IEnumerable<IMoInflClass> Subtree(IMoInflClass root)
    {
        yield return root;
        foreach (var child in root.SubclassesOC)
            foreach (var item in Subtree(child)) yield return item;
    }

    /// <summary>The recorded classes the Draft has not deleted.</summary>
    private static IEnumerable<IMoInflClass> Existing(ICmObjectRepository repository, IEnumerable<Guid> guids)
    {
        foreach (var guid in guids)
            if (repository.TryGetObject(guid, out var found) && found is IMoInflClass item) yield return item;
    }

    private static ICmObject? Owner(ICmObjectRepository repository, CanonicalId id) =>
        repository.TryGetObject(id.ToGuid(), out var found) ? found : null;

    private static List<IMoInflClass> Chain(ICmObject? owner)
    {
        var chain = new List<IMoInflClass>();
        for (var current = owner; current is IMoInflClass item; current = current.Owner)
            chain.Add(item);
        return chain;
    }

    private static string ChainName(List<IMoInflClass> chain) => chain.Count == 0 ? "the top level" : Name(chain[0]);

    private static string RuleName(ICmObject msa) =>
        msa.Owner is IMoCompoundRule rule && rule.Name.BestAnalysisAlternative.Text is { Length: > 0 } text && text != "***"
            ? text : CanonicalId.FromGuid(msa.Owner?.Guid ?? msa.Guid).Value;

    private static string OwnerName(ICmObject item)
    {
        var entry = item.Owner as ILexEntry ?? item.Owner?.Owner as ILexEntry;
        return entry is null ? CanonicalId.FromGuid(item.Guid).Value : entry.HeadWord?.Text ?? CanonicalId.FromGuid(entry.Guid).Value;
    }

    private static string Name(IMoInflClass item) =>
        item.Name.BestAnalysisAlternative.Text is { Length: > 0 } text && text != "***"
            ? text : CanonicalId.FromGuid(item.Guid).Value;

    private static string PosName(IPartOfSpeech category) =>
        category.Name.BestAnalysisAlternative.Text is { Length: > 0 } text && text != "***"
            ? text : CanonicalId.FromGuid(category.Guid).Value;
}
