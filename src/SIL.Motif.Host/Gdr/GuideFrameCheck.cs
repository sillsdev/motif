using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Projection;

namespace SIL.Motif.Host.Gdr;

/// <summary>
/// Compares the Frame a Guide names with the grammar's objects (<see cref="FrameObjects"/>): objects not
/// named by the Frame, and Frame entries naming no object. Each kind gives one finding of at most ten names.
/// </summary>
public static class GuideFrameCheck
{
    private const int SubjectCap = 10;

    /// <summary>
    /// Findings and coverage per kind; a missing Frame over grammar objects gives one finding.
    /// </summary>
    public static (IReadOnlyList<GdrSyncFinding> Findings, IReadOnlyList<GdrCoverageKind> Coverage) Check(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var frame = GdrSyncChecker.ReadFrame(cache);
        var (findings, coverage) = Compare(frame, FrameObjects(cache));
        return ([.. findings, .. SlotOrder(frame, FrameTemplates(cache))], coverage);
    }

    /// <summary>
    /// The names the Frame has to cover: word classes, affix slots, inflection classes, phonemes, and the
    /// abbreviations of closed inflection features' values (FieldWorks glosses of inflectional morphemes).
    /// </summary>
    public static IReadOnlyList<GuideFrameObject> FrameObjects(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var categories = Categories(cache.LangProject.PartsOfSpeechOA?.PossibilitiesOS ?? Enumerable.Empty<ICmPossibility>()).ToArray();
        var featureSystem = cache.LangProject.MsFeatureSystemOA;
        var entries = new List<GuideFrameObject>();
        entries.AddRange(categories.Select(item => Entry("word class", Name(cache, item.Name, ""))));
        entries.AddRange(categories.SelectMany(item => item.AffixSlotsOC)
            .Select(item => Entry("slot", Name(cache, item.Name, ""))));
        entries.AddRange(categories.SelectMany(item => item.InflectionClassesOC.SelectMany(Classes))
            .Select(item => Entry("class", Name(cache, item.Name, ""))));
        entries.AddRange((cache.LangProject.PhonologicalDataOA?.PhonemeSetsOS ?? Enumerable.Empty<IPhPhonemeSet>())
            .SelectMany(set => set.PhonemesOC).Select(item => Phoneme(cache, item)));
        entries.AddRange((featureSystem?.FeaturesOC ?? Enumerable.Empty<IFsFeatDefn>()).OfType<IFsClosedFeature>()
            .SelectMany(feature => feature.ValuesOC).Select(item => Entry("gloss", Name(cache, item.Abbreviation, ""))));
        return entries.Where(item => item.Name.Length > 0).GroupBy(item => (item.Kind, item.Name))
            .Select(group => group.First())
            .OrderBy(item => GuideFrame.Kinds.ToList().IndexOf(item.Kind))
            .ThenBy(item => item.Name, StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Each affix template's slot names in word order: prefixes outermost first (FieldWorks stores them
    /// nearest the stem first), then suffixes nearest the stem first. Duplicate names keep their first place.
    /// </summary>
    public static IReadOnlyList<GuideFrameTemplate> FrameTemplates(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var categories = Categories(cache.LangProject.PartsOfSpeechOA?.PossibilitiesOS ?? Enumerable.Empty<ICmPossibility>());
        return [.. categories.SelectMany(category => category.AffixTemplatesOS.Select(template =>
        {
            var categoryName = Composed(Name(cache, category.Name, ""));
            var name = Composed(Name(cache, template.Name, ""));
            var slots = template.PrefixSlotsRS.Reverse().Concat(template.SuffixSlotsRS)
                .Select(slot => Composed(Name(cache, slot.Name, ""))).Where(text => text.Length > 0).Distinct().ToArray();
            return new GuideFrameTemplate(name.Length > 0 ? name : categoryName, categoryName, slots);
        })).Where(item => item.Slots.Count > 1)];
    }

    /// <summary>
    /// Per template whose slots the Frame lists in another order, reports the template, expected order,
    /// Frame order, and first bullet out of place.
    /// </summary>
    public static IReadOnlyList<GdrSyncFinding> SlotOrder(GuideFrame? frame, IReadOnlyList<GuideFrameTemplate> templates)
    {
        if (frame is null) return [];
        var framed = frame.Entries.Where(item => item.Kind == "slot").Select(item => item.Name).ToList();
        var findings = new List<GdrSyncFinding>();
        var conflicts = Cycles(templates);
        var frameOrder = framed.Distinct(StringComparer.Ordinal).ToList();
        var constraints = Constraints(templates, frameOrder.Contains);
        var contested = constraints.Keys.Where(slot => ShortestCycle(constraints, [slot]) is not null)
            .ToHashSet(StringComparer.Ordinal);
        var proposed = Satisfying(frameOrder.Where(slot => !contested.Contains(slot)).ToList(), constraints);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var template in templates)
        {
            var expected = template.Slots.Where(item => framed.Contains(item) && !contested.Contains(item)).ToArray();
            if (expected.Length < 2) continue;
            var actual = framed.Where(expected.Contains).ToArray();
            if (expected.SequenceEqual(actual) || !seen.Add($"{template.Name}|{string.Join("|", expected)}")) continue;
            var at = Enumerable.Range(0, expected.Length).First(index => expected[index] != actual[index]);
            findings.Add(new GdrSyncFinding(GdrSyncCodes.FrameSlotOrder,
                $"The Frame lists the slots of template '{template.Name}' ({template.Category}) as {Order(actual)}, but the template has them as {Order(expected)} " +
                $"(prefix slots outermost first, then suffix slots). The first bullet out of place is '- {actual[at]} (slot)': the template has '{expected[at]}' there. Reorder the slot bullets to {Order(proposed)}, which every template agrees with.",
                null, GdrTemplate.FramePartTitle, "slot", 1, [template.Name, .. expected.Take(SubjectCap)]));
        }
        if (findings.Count <= SubjectCap) return [.. findings, .. conflicts.Take(SubjectCap)];
        var extra = findings.Count - SubjectCap;
        return [.. conflicts.Take(SubjectCap), .. findings.Take(SubjectCap - 1), new GdrSyncFinding(GdrSyncCodes.FrameSlotOrder,
            $"{extra + 1} more templates list their slots in a different order in the Frame than the template has them: {string.Join(", ", findings.Skip(SubjectCap - 1).Take(SubjectCap).Select(item => item.Subjects[0]))}.",
            null, GdrTemplate.FramePartTitle, "slot", extra + 1, findings.Skip(SubjectCap - 1).Take(SubjectCap).Select(item => item.Subjects[0]).ToArray())];
    }

    /// <summary>Compares a parsed Frame against the grammar's object names.</summary>
    public static (IReadOnlyList<GdrSyncFinding> Findings, IReadOnlyList<GdrCoverageKind> Coverage) Compare(
        GuideFrame? frame, IReadOnlyList<GuideFrameObject> objects)
    {
        if (frame is null)
            return objects.Count == 0 ? ([], []) :
            ([new GdrSyncFinding(GdrSyncCodes.FrameMissing,
                $"The Guide has no part titled '{GdrTemplate.FramePartTitle}', so none of the grammar's {objects.Count} word classes, slots, classes, phonemes and glosses is named. " +
                $"Add a part titled '{GdrTemplate.FramePartTitle}' with one bullet per name, such as '- Noun (word class)'. The kinds are {string.Join(", ", GuideFrame.Kinds)}.",
                null, null, null, objects.Count, [])], []);
        var findings = new List<GdrSyncFinding>();
        var coverage = new List<GdrCoverageKind>();
        var named = frame.Entries.ToHashSet();
        var present = objects.SelectMany(item => item.Spellings.Select(name => new GuideFrameEntry(item.Kind, name))).ToHashSet();
        foreach (var kind in GuideFrame.Kinds)
        {
            var ofKind = objects.Where(item => item.Kind == kind).ToArray();
            var unnamed = ofKind.Where(item => !item.Spellings.Any(name => named.Contains(new GuideFrameEntry(item.Kind, name)))).ToArray();
            var orphans = frame.Entries.Where(item => item.Kind == kind && !present.Contains(item)).ToArray();
            coverage.Add(new GdrCoverageKind($"Frame {kind}", ofKind.Length, ofKind.Length - unnamed.Length));
            if (unnamed.Length > 0)
                findings.Add(new GdrSyncFinding(GdrSyncCodes.FrameObjectUnnamed,
                    $"{unnamed.Length} of {ofKind.Length} {kind}(s) are not named in the Frame. Add a bullet '- <name> ({kind})' for each, or remove the object from the grammar.",
                    null, GdrTemplate.FramePartTitle, kind, unnamed.Length, unnamed.Take(SubjectCap).Select(item => item.Name).ToArray()));
            if (orphans.Length > 0)
                findings.Add(new GdrSyncFinding(GdrSyncCodes.FrameEntryNoObject,
                    $"{orphans.Length} {kind} entr{(orphans.Length == 1 ? "y" : "ies")} in the Frame name no object in the grammar. Correct the spelling or remove the bullet.",
                    null, GdrTemplate.FramePartTitle, kind, orphans.Length, orphans.Take(SubjectCap).Select(item => item.Name).ToArray()));
        }
        return (findings, coverage);
    }

    private static GuideFrameObject Entry(string kind, string name) => new(kind, Composed(name));

    private static string Composed(string name) => name.Trim().Normalize(System.Text.NormalizationForm.FormC);

    // Phonemes display by their first code; their Name may describe them, and the Frame may use either.
    private static GuideFrameObject Phoneme(LcmCache cache, IPhPhoneme phoneme)
    {
        var spellings = phoneme.CodesOS.SelectMany(code => code.Representation.AvailableWritingSystemIds
                .Select(ws => code.Representation.get_String(ws)?.Text)).OfType<string>().Select(Composed)
            .Where(text => text.Length > 0).ToArray();
        var name = Composed(Name(cache, phoneme.Name, ""));
        var shown = name.Length > 0 ? name : spellings.FirstOrDefault() ?? "";
        return new GuideFrameObject("phoneme", shown, [.. spellings.Where(text => text != shown).Distinct()]);
    }

    private static IEnumerable<IMoInflClass> Classes(IMoInflClass item) =>
        new[] { item }.Concat(item.SubclassesOC.SelectMany(Classes));

    private static IEnumerable<IPartOfSpeech> Categories(IEnumerable<ICmPossibility> items)
    {
        foreach (var category in items.OfType<IPartOfSpeech>())
        {
            yield return category;
            foreach (var child in Categories(category.SubPossibilitiesOS)) yield return child;
        }
    }

    private static string Name(LcmCache cache, IMultiAccessorBase? name, string fallback)
    {
        if (name is null) return fallback;
        var text = WritingSystemTextReader.BestAnalysis(cache, name).Text;
        if (text.Length == 0) text = WritingSystemTextReader.First(cache, name).Text;
        return text.Length == 0 ? fallback : text;
    }

    // One finding per group of slots that no flat order satisfies, naming its shortest cycle.
    private static List<GdrSyncFinding> Cycles(IReadOnlyList<GuideFrameTemplate> templates)
    {
        var constraints = Constraints(templates, _ => true);
        var found = new List<GdrSyncFinding>();
        var reported = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slot in constraints.Keys)
        {
            if (reported.Contains(slot) || ShortestCycle(constraints, [slot]) is null) continue;
            var tangle = Reachable(constraints, slot).Where(other => Reachable(constraints, other).Contains(slot)).ToList();
            reported.UnionWith(tangle);
            var cycle = ShortestCycle(constraints, constraints.Keys.Where(tangle.Contains).ToList())!;
            var steps = cycle.Select((from, index) => (From: from, To: cycle[(index + 1) % cycle.Count])).ToList();
            var names = steps.Select(step => constraints[step.From][step.To]).Distinct(StringComparer.Ordinal).ToList();
            found.Add(new GdrSyncFinding(GdrSyncCodes.FrameSlotConflict,
                $"Templates {string.Join(", ", names.Take(SubjectCap).Select(name => $"'{name}'"))} order slots in a cycle, " +
                $"{Order([.. cycle, cycle[0]])} ({string.Join("; ", steps.Take(SubjectCap).Select(step => $"'{constraints[step.From][step.To]}' has {step.From} before {step.To}"))}), " +
                "so no flat order satisfies them and the Frame's order of these slots is not compared. It is not the order of your bullets. " +
                "Make the templates agree, or accept the difference.",
                null, GdrTemplate.FramePartTitle, "slot", 1, [.. names.Take(SubjectCap), .. cycle.Take(SubjectCap)]));
        }
        return found;
    }

    // Each slot to the slots some template puts after it, with the first such template's name.
    private static Dictionary<string, Dictionary<string, string>> Constraints(
        IReadOnlyList<GuideFrameTemplate> templates, Func<string, bool> included)
    {
        var after = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var template in templates)
        {
            var slots = template.Slots.Where(included).Distinct(StringComparer.Ordinal).ToList();
            foreach (var slot in slots)
                after.TryAdd(slot, new Dictionary<string, string>(StringComparer.Ordinal));
            for (var a = 0; a < slots.Count; a++)
                for (var b = a + 1; b < slots.Count; b++)
                    after[slots[a]].TryAdd(slots[b], template.Name);
        }
        return after;
    }

    private static List<string>? ShortestCycle(Dictionary<string, Dictionary<string, string>> after, IReadOnlyList<string> starts)
    {
        List<string>? shortest = null;
        foreach (var start in starts)
        {
            var paths = new Queue<List<string>>([[start]]);
            var seen = new HashSet<string>(StringComparer.Ordinal) { start };
            while (paths.TryDequeue(out var path) && (shortest is null || path.Count < shortest.Count))
            {
                if (after[path[^1]].ContainsKey(start))
                {
                    shortest = path;
                    break;
                }
                foreach (var next in after[path[^1]].Keys.Where(seen.Add))
                    paths.Enqueue([.. path, next]);
            }
        }
        return shortest;
    }

    private static HashSet<string> Reachable(Dictionary<string, Dictionary<string, string>> after, string from)
    {
        var reached = new HashSet<string>(StringComparer.Ordinal);
        var next = new Stack<string>([from]);
        while (next.TryPop(out var slot))
            foreach (var later in after[slot].Keys.Where(reached.Add))
                next.Push(later);
        return reached;
    }

    // The order closest to the Frame's that keeps every constraint; the slots given must hold no cycle.
    private static List<string> Satisfying(List<string> slots, Dictionary<string, Dictionary<string, string>> after)
    {
        var left = slots.ToList();
        var order = new List<string>();
        while (left.Count > 0)
        {
            var next = left.FirstOrDefault(slot => !left.Any(other =>
                after.TryGetValue(other, out var later) && later.ContainsKey(slot))) ?? left[0];
            order.Add(next);
            left.Remove(next);
        }
        return order;
    }

    private static string Order(IReadOnlyList<string> names) =>
        string.Join(" > ", names.Take(SubjectCap)) + (names.Count > SubjectCap ? $" > ... ({names.Count} slots)" : "");
}

/// <summary>An affix template and its slot names in word order.</summary>
public sealed record GuideFrameTemplate(string Name, string Category, IReadOnlyList<string> Slots);

/// <summary>A grammar object the Frame must name, with optional alternate spellings.</summary>
/// <param name="Kind">One of <see cref="GuideFrame.Kinds"/>.</param>
/// <param name="Name">The name reported when the Frame lacks the object.</param>
/// <param name="Aliases">Other spellings that name the same object, such as a phoneme's codes.</param>
public sealed record GuideFrameObject(string Kind, string Name, IReadOnlyList<string>? Aliases = null)
{
    internal IEnumerable<string> Spellings => new[] { Name }.Concat(Aliases ?? []);
}
