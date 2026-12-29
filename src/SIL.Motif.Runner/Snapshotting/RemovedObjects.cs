using System.Reflection;
using System.Xml;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Snapshotting;

/// <summary>
/// The objects the open unit of work has removed from the project, LibLCM's own cleanup included, and which of them a
/// Dry Run listed (ADR 0051). The Dry Run and Apply both read them here.
/// </summary>
/// <remarks>
/// LibLCM records every deletion in its open unit of work but has no public way to read them, so this reads that record
/// by reflection, pinned by <c>RemovedObjectsReadTests</c>. A LibLCM that keeps it elsewhere is refused, never passed.
/// </remarks>
internal static class RemovedObjects
{
    private const int NamedInRefusal = 10;

    internal readonly record struct Removed(Guid Id, string ClassName, Guid Owner);

    /// <summary>A position in the open unit of work, so a later <see cref="Read"/> can report only what follows.</summary>
    internal static int Mark(LcmCache cache) => Changes(cache).Count;

    /// <summary>Every object removed since <paramref name="mark"/> that existed before it.</summary>
    internal static IReadOnlyList<Removed> Read(LcmCache cache, int mark = 0)
    {
        var changes = Changes(cache);
        var repository = cache.ServiceLocator.ObjectRepository;
        var created = new HashSet<Guid>();
        var removed = new Dictionary<Guid, Removed>();
        for (var index = mark; index < changes.Count; index++)
        {
            var change = changes[index] ?? throw Unreadable();
            var kind = change.GetType().Name;
            if (kind is not ("LcmStateChangeObjectCreation" or "LcmStateChangeObjectDeletion")) continue;
            var item = Field(change, "m_changedObject") as ICmObject ?? throw Unreadable();
            if (kind == "LcmStateChangeObjectCreation") created.Add(item.Guid);
            else if (!created.Contains(item.Guid) && !repository.IsValidObjectId(item.Guid))
                removed[item.Guid] = Parse(item.Guid, Field(change, "m_beforeStateXML") as string ?? throw Unreadable());
        }
        return removed.Values.ToArray();
    }

    /// <summary>The ids <paramref name="proposal"/>'s delete operations name; read before its operations run.</summary>
    internal static HashSet<Guid> NamedBy(LcmCache cache, Proposal proposal) =>
        DeletedObjectFootprint.Named(cache, AnswerOperations.WithoutAnswers(proposal));

    /// <summary>The ids a Dry Run's effects list as removed.</summary>
    internal static HashSet<Guid> ListedIn(IEnumerable<ExpectedEffect> effects) =>
        effects.Where(effect => effect.Field is RemovedObjectViews.Field or RemovedSegmentViews.Field or
                ParagraphAnnotationViews.RemovedTextTags or ParagraphAnnotationViews.RemovedChartCells)
            .SelectMany(effect => effect.Before.Keys)
            .Select(id => CanonicalId.Parse(id).ToGuid())
            // A prohibition's cleanup lists each analysis it deletes as an effect on that analysis.
            .Concat(effects.Where(effect => effect.Field == ProhibitionMsaCleanup.AnalysisField && effect.After.Count == 0)
                .Select(effect => effect.CanonicalId.ToGuid()))
            .ToHashSet();

    /// <summary>The removed objects that neither are in <paramref name="allowed"/> nor belong to something that is.</summary>
    internal static IReadOnlyList<Removed> Unlisted(LcmCache cache, IReadOnlyList<Removed> removed, IReadOnlySet<Guid> allowed)
    {
        var gone = removed.Select(item => item.Id).ToHashSet();
        var repository = cache.ServiceLocator.ObjectRepository;
        bool Covered(Guid owner)
        {
            if (allowed.Contains(owner)) return true;
            if (!repository.TryGetObject(owner, out var item)) return false;
            for (var above = item.Owner; above is not null; above = above.Owner)
                if (allowed.Contains(above.Guid)) return true;
            return false;
        }
        // Only the topmost removed object of each owned graph is reported.
        return removed.Where(item => !gone.Contains(item.Owner) && !allowed.Contains(item.Id) && !Covered(item.Owner))
            .OrderBy(item => item.ClassName, StringComparer.Ordinal).ThenBy(item => item.Id)
            .ToArray();
    }

    /// <summary>Lists in a Dry Run's effects what it removes beyond <paramref name="named"/> and its other effects.</summary>
    internal static void Append(LcmCache cache, Proposal proposal, int mark, IReadOnlySet<Guid> named,
        List<ExpectedEffect> effects)
    {
        var allowed = ListedIn(effects);
        allowed.UnionWith(named);
        var extras = Unlisted(cache, Read(cache, mark), allowed);
        if (extras.Count == 0) return;
        effects.Add(new ExpectedEffect(proposal.ProposalId, RemovedObjectViews.Field,
            extras.ToDictionary(item => CanonicalId.FromGuid(item.Id).Value, item => item.ClassName),
            new Dictionary<string, string>()));
    }

    /// <summary>Apply's refusal of a removal the Dry Run did not list.</summary>
    internal static PreconditionRefusal Refusal(IReadOnlyList<Removed> unlisted, IReadOnlySet<Guid> byAnswers)
    {
        var classes = unlisted.GroupBy(item => item.ClassName, StringComparer.Ordinal)
            .Select(group => $"{group.Key} {group.Count()}").ToArray();
        var ids = string.Join(", ", unlisted.Take(NamedInRefusal).Select(item => CanonicalId.FromGuid(item.Id).Value));
        var more = unlisted.Count > NamedInRefusal ? $" and {unlisted.Count - NamedInRefusal} more" : "";
        var why = string.Join(" ", unlisted.Select(item => Why(item.ClassName)).OfType<string>().Distinct());
        var answered = unlisted.Count(item => byAnswers.Contains(item.Id));
        var fromAnswers = answered == 0 ? "" :
            $" {answered} of them are removed by the Proposal's Answers, which a Dry Run does not run.";
        return new PreconditionRefusal(PreconditionKind.UnlistedRemoval,
            $"Apply stopped and changed nothing: it would remove {unlisted.Count} object(s) the Dry Run did not list " +
            $"({string.Join(", ", classes)}): {ids}{more}." + (why.Length == 0 ? "" : " " + why) + fromAnswers +
            " Run a new Dry Run, which lists them, then apply again.",
            new Dictionary<string, string>
            {
                ["count"] = unlisted.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["classes"] = string.Join(", ", classes),
                ["ids"] = ids,
            });
    }

    private static string? Why(string className) => className switch
    {
        "MoStemMsa" or "MoInflAffMsa" or "MoDerivAffMsa" or "MoDerivStepMsa" or "MoUnclassifiedAffixMsa" =>
            "FieldWorks' library removes an entry's grammatical info once no sense or word analysis uses it.",
        "Segment" => "FieldWorks' library removes a sentence's record once the paragraph's text no longer holds it.",
        "TextTag" => "FieldWorks' library removes a text tag once its words are gone.",
        "ConstChartRow" or "ConstChartWordGroup" or "ConstChartMovedTextMarker" or "ConstChartClauseMarker" or "ConstChartTag" =>
            "FieldWorks' library removes chart cells and rows that are left without words.",
        "LexEntryRef" => "FieldWorks' library removes a complex form or variant link that is left without a component.",
        "LexReference" => "FieldWorks' library removes a lexical relation that is left with too few members.",
        "WfiMorphBundle" => "FieldWorks' library removes a morpheme of a word analysis whose parts are gone.",
        _ => null,
    };

    private static Removed Parse(Guid id, string xml)
    {
        using var reader = XmlReader.Create(new StringReader(xml));
        if (reader.MoveToContent() != XmlNodeType.Element || reader.GetAttribute("class") is not { } className)
            throw Unreadable();
        return new(id, className, Guid.TryParse(reader.GetAttribute("ownerguid"), out var owner) ? owner : Guid.Empty);
    }

    private static System.Collections.IList Changes(LcmCache cache)
    {
        var stack = cache.ServiceLocator.GetInstance<IActionHandler>();
        var unit = Field(stack, "m_currentBundle") ?? throw Unreadable();
        return Field(unit, "m_changes") as System.Collections.IList ?? throw Unreadable();
    }

    private static object? Field(object target, string name)
    {
        for (var type = target.GetType(); type is not null; type = type.BaseType)
            if (type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly) is { } field)
                return field.GetValue(target);
        throw Unreadable();
    }

    private static PreconditionRefusal Unreadable() => new(PreconditionKind.RemovalsUnreadable,
        "Motif cannot read what this change removes from the project, so it changed nothing. " +
        "This version of FieldWorks' library is not one this Motif was built for.");
}
