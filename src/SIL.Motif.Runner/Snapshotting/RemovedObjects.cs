using System.Reflection;
using System.Xml;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.Commands;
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

    private static readonly string[] ChangeClasses = ["LcmStateChangeObjectCreation", "LcmStateChangeObjectDeletion"];

    private static readonly Lazy<Type[]> LibraryTypes = new(() =>
    {
        try { return typeof(LcmCache).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException partial) { return partial.Types.OfType<Type>().ToArray(); }
    });

    internal readonly record struct Removed(Guid Id, string ClassName, Guid Owner);

    /// <summary>Thrown to roll the unit of work back, so the objects can be named once they exist again.</summary>
    internal sealed class Found(IReadOnlyList<Removed> unlisted) : Exception
    {
        public IReadOnlyList<Removed> Unlisted { get; } = unlisted;
    }

    /// <summary>Throws for a library without the two change classes, which would otherwise read as removing nothing.</summary>
    internal static void RequireChangeClasses(IEnumerable<Type> libraryTypes)
    {
        var names = libraryTypes.Select(type => type.Name).ToHashSet(StringComparer.Ordinal);
        if (!ChangeClasses.All(names.Contains)) throw Unreadable();
    }

    /// <summary>A position in the open unit of work, so a later <see cref="Read"/> can report only what follows.</summary>
    internal static int Mark(LcmCache cache) => Changes(cache).Count;

    /// <summary>Every object removed since <paramref name="mark"/> that existed before it.</summary>
    internal static IReadOnlyList<Removed> Read(LcmCache cache, int mark = 0)
    {
        RequireChangeClasses(LibraryTypes.Value);
        var changes = Changes(cache);
        var created = new HashSet<Guid>();
        var removed = new Dictionary<Guid, Removed>();
        for (var index = mark; index < changes.Count; index++)
        {
            var change = changes[index] ?? throw Unreadable();
            var kind = change.GetType().Name;
            if (!ChangeClasses.Contains(kind)) continue;
            var item = Field(change, "m_changedObject") as ICmObject ?? throw Unreadable();
            if (kind == ChangeClasses[0]) created.Add(item.Guid);
            // An object recreated under the same id still lost what it held, so its deletion counts.
            else if (!created.Contains(item.Guid))
                removed.TryAdd(item.Guid, Parse(item.Guid, Field(change, "m_beforeStateXML") as string ?? throw Unreadable()));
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

    /// <summary>
    /// The removed objects that are neither <paramref name="named"/> nor <paramref name="listed"/>, and belong to
    /// nothing named.
    /// </summary>
    internal static IReadOnlyList<Removed> Unlisted(LcmCache cache, IReadOnlyList<Removed> removed,
        IReadOnlySet<Guid> named, IReadOnlySet<Guid> listed)
    {
        var gone = removed.Select(item => item.Id).ToHashSet();
        var repository = cache.ServiceLocator.ObjectRepository;
        // A listed object that survives covers nothing: the Dry Run said it would go, not that its parts would.
        bool Covered(Guid owner)
        {
            if (named.Contains(owner)) return true;
            if (!repository.TryGetObject(owner, out var item)) return false;
            for (var above = item.Owner; above is not null; above = above.Owner)
                if (named.Contains(above.Guid)) return true;
            return false;
        }
        // Only the topmost removed object of each owned graph is reported.
        return removed.Where(item => !gone.Contains(item.Owner) && !named.Contains(item.Id) &&
                !listed.Contains(item.Id) && !Covered(item.Owner))
            .OrderBy(item => item.ClassName, StringComparer.Ordinal).ThenBy(item => item.Id)
            .ToArray();
    }

    /// <summary>Lists in a Dry Run's effects what it removes beyond <paramref name="named"/> and its other effects.</summary>
    internal static void Append(LcmCache cache, Proposal proposal, int mark, IReadOnlySet<Guid> named,
        List<ExpectedEffect> effects)
    {
        var extras = Unlisted(cache, Read(cache, mark), named, ListedIn(effects));
        if (extras.Count == 0) return;
        effects.Add(new ExpectedEffect(proposal.ProposalId, RemovedObjectViews.Field,
            extras.ToDictionary(item => CanonicalId.FromGuid(item.Id).Value, item => item.ClassName),
            new Dictionary<string, string>()));
    }

    /// <summary>Apply's refusal of a removal the Dry Run did not list, read once the removal is rolled back.</summary>
    internal static PreconditionRefusal Refusal(LcmCache cache, IReadOnlyList<Removed> unlisted,
        IReadOnlySet<Guid> byAnswers)
    {
        var classes = unlisted.GroupBy(item => item.ClassName, StringComparer.Ordinal)
            .Select(group => $"{group.Key} {group.Count()}");
        var repository = cache.ServiceLocator.ObjectRepository;
        var named = string.Join(", ", unlisted.Take(NamedInRefusal).Select(item =>
            (repository.TryGetObject(item.Id, out var found) ? RemovedObjectNames.Of(found) : item.ClassName) +
            $" ({CanonicalId.FromGuid(item.Id).Value})"));
        var more = unlisted.Count > NamedInRefusal
            ? $" and {unlisted.Count - NamedInRefusal} more (every id is in the `ids` fact, shown with --json)" : "";
        var why = string.Join(" ", unlisted.Select(item => Why(item.ClassName)).OfType<string>().Distinct());
        return new PreconditionRefusal(PreconditionKind.UnlistedRemoval,
            $"Apply stopped and changed nothing: it would remove {unlisted.Count} object(s) the Dry Run did not list: " +
            $"{named}{more}." + (why.Length == 0 ? "" : " " + why) + " " +
            Next(unlisted.Count(item => byAnswers.Contains(item.Id)), unlisted.Count),
            new Dictionary<string, string>
            {
                ["count"] = unlisted.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["classes"] = string.Join(", ", classes),
                ["ids"] = RefusalText.JsonArray(unlisted.Select(item => CanonicalId.FromGuid(item.Id).Value)),
            });
    }

    private static string Next(int answered, int total)
    {
        const string rerun = "then apply again; if it still stops, capture a new Baseline and try the Proposal again.";
        if (answered == 0) return "Run a new Dry Run, which lists them, " + rerun;
        var answers = $"{answered} of them are removed by the Proposal's Answers, which a Dry Run does not run, so " +
            "it cannot list them: take those Answers out of the Proposal with remove-operations";
        return answered == total ? answers + ", then apply again." : answers + ". Run a new Dry Run for the rest, " + rerun;
    }

    private static string? Why(string className) => className switch
    {
        "MoStemMsa" or "MoInflAffMsa" or "MoDerivAffMsa" or "MoDerivStepMsa" or "MoUnclassifiedAffixMsa" =>
            "FieldWorks' library removes an entry's grammatical info once no sense or word analysis uses it.",
        "Segment" => "FieldWorks' library removes a sentence's record once the paragraph's text no longer holds it.",
        "TextTag" => "FieldWorks' library removes a text tag once its words are gone.",
        "ConstChartRow" or "ConstChartWordGroup" or "ConstChartMovedTextMarker" or "ConstChartClauseMarker" or "ConstChartTag" =>
            "FieldWorks' library removes chart cells and rows that are left without words.",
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
