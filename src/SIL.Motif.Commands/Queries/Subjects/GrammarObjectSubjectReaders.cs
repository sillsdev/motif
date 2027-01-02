using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Projection.Grammar;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands.Queries.Subjects;

/// <summary>Reads the grammar objects of an open project copy, and what refers to them, as subject rows; it never writes.</summary>
public sealed class GrammarObjectSubjectReaders(LcmCache cache, string? projectName = null)
{
    private sealed record Found(string Class, ICmObject Object, string? Label, string? Abbreviation, string? Parent);

    /// <summary>One row per grammar object carrying the columns in <paramref name="needed"/>.</summary>
    public IEnumerable<SubjectRow> Objects(IReadOnlySet<string> needed)
    {
        var details = needed.Contains("detail") ? Details() : null;
        var stemCounts = needed.Contains("stem-count") ? StemCounts() : null;
        foreach (var found in Enumerate())
        {
            var id = Id(found.Object);
            var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["id"] = id };
            if (needed.Contains("class")) values["class"] = found.Class;
            if (needed.Contains("liblcm-class")) values["liblcm-class"] = found.Object.ClassName;
            if (needed.Contains("label")) values["label"] = found.Label;
            if (needed.Contains("abbreviation")) values["abbreviation"] = found.Abbreviation;
            if (needed.Contains("graphemes"))
                values["graphemes"] = found.Object is IPhPhoneme phoneme ? string.Join(" / ", PhonemeLetters.Of(cache, phoneme)) : null;
            if (needed.Contains("parent")) values["parent"] = found.Parent;
            if (needed.Contains("notation") || needed.Contains("whole-word"))
            {
                var notation = found.Object switch
                {
                    IPhEnvironment environment => environment.StringRepresentation?.Text,
                    IPhSegmentRule rule => PhonologicalRuleNotation.Render(rule),
                    _ => null,
                };
                values["notation"] = notation;
                if (found.Object is IPhEnvironment) values["whole-word"] = WholeWord(notation);
            }
            var prohibition = found.Object as IMoAdhocProhib;
            var prohibitionMembers = prohibition is null ? null : Members(prohibition);
            if (needed.Contains("features"))
                values["features"] = found.Object switch
                {
                    IPhPhoneme featured => FeatureEntries(featured.FeaturesOA),
                    ILexEntryInflType inflType => FeatureEntries(inflType.InflFeatsOA),
                    _ => null,
                };
            if (needed.Contains("members"))
                values["members"] = found.Object switch
                {
                    IPhNCSegments segments => new JsonArray([.. segments.SegmentsRC.Select(member => Label(member.Name) ?? Id(member))
                        .Order(StringComparer.Ordinal).Select(name => (JsonNode?)name)]),
                    IPhNCFeatures defined => FeatureEntries(defined.FeaturesOA),
                    IFsClosedFeature closed when found.Class == "inflection_feature" => ClosedFeatureValues(closed),
                    _ => null,
                };
            if (needed.Contains("member-count"))
                values["member-count"] = found.Object is IPhNCSegments counted ? counted.SegmentsRC.Count : prohibitionMembers?.Count;
            if (needed.Contains("adjacency")) values["adjacency"] = prohibition?.Adjacency;
            if (needed.Contains("member-ids"))
                values["member-ids"] = prohibitionMembers is null ? null : string.Join(", ", prohibitionMembers.Select(member => Id(member)));
            if (needed.Contains("member-labels"))
                values["member-labels"] = prohibitionMembers is null ? null : string.Join(", ", prohibitionMembers.Select(MemberLabel));
            if (needed.Contains("slots"))
                values["slots"] = found.Object switch
                {
                    IMoInflAffixTemplate template => SlotsInOrder(template),
                    ILexEntryInflType inflType => SlotNames(inflType.SlotsRC),
                    _ => null,
                };
            if (needed.Contains("subclasses"))
                values["subclasses"] = found.Object is IMoInflClass withSubclasses
                    ? new JsonArray([.. withSubclasses.SubclassesOC.Select(sub => Label(sub.Name) ?? Id(sub))
                        .Order(StringComparer.Ordinal).Select(name => (JsonNode?)name)])
                    : null;
            if (needed.Contains("stem-count"))
                values["stem-count"] = found.Object is IMoInflClass countedClass
                    ? stemCounts!.GetValueOrDefault(countedClass.Guid)
                    : null;
            if (needed.Contains("default-inflection-class"))
                values["default-inflection-class"] = found.Object is IPartOfSpeech { DefaultInflectionClassRA: { } defaultClass }
                    ? Label(defaultClass.Name) ?? Id(defaultClass)
                    : null;
            if (needed.Contains("uses")) values["uses"] = Users(found.Object, found.Class).Count;
            var compound = found.Object as IMoCompoundRule;
            if (needed.Contains("kind")) values["kind"] = compound is null ? null : compound is IMoEndoCompound ? "endo" : "exo";
            if (needed.Contains("left-category")) values["left-category"] = Member(compound, left: true)?.PartOfSpeechRA is { } leftCategory ? Label(leftCategory.Name) : null;
            if (needed.Contains("left-class")) values["left-class"] = Member(compound, left: true)?.InflectionClassRA is { } leftClass ? Label(leftClass.Name) : null;
            if (needed.Contains("right-category")) values["right-category"] = Member(compound, left: false)?.PartOfSpeechRA is { } rightCategory ? Label(rightCategory.Name) : null;
            if (needed.Contains("right-class")) values["right-class"] = Member(compound, left: false)?.InflectionClassRA is { } rightClass ? Label(rightClass.Name) : null;
            if (needed.Contains("result-category")) values["result-category"] = Result(compound)?.PartOfSpeechRA is { } resultCategory ? Label(resultCategory.Name) : null;
            if (needed.Contains("result-class")) values["result-class"] = Result(compound)?.InflectionClassRA is { } resultClass ? Label(resultClass.Name) : null;
            if (needed.Contains("headedness"))
                values["headedness"] = compound is IMoEndoCompound endo ? endo.HeadLast ? "right" : "left" : null;
            if (needed.Contains("disabled"))
                values["disabled"] = compound is not null ? compound.Disabled : prohibition?.Disabled;
            if (needed.Contains("inflect-before-compounding"))
                values["inflect-before-compounding"] = BeforeCompounding(compound, BeforeCompoundingOption.InflectBeforeCompounding);
            if (needed.Contains("derive-before-compounding"))
                values["derive-before-compounding"] = BeforeCompounding(compound, BeforeCompoundingOption.DeriveBeforeCompounding);
            if (needed.Contains("max-apps")) values["max-apps"] = MaxApps(compound);
            if (needed.Contains("max-roots")) values["max-roots"] = compound is null ? null : MaxRoots();
            if (needed.Contains("stratum")) values["stratum"] = compound?.StratumRA is { } stratum ? Label(stratum.Name) : null;
            if (needed.Contains("link"))
                values["link"] = projectName is null ? null : FieldWorksLinks.For(cache, projectName, found.Object);
            if (needed.Contains("guid")) values["guid"] = found.Object.Guid.ToString();
            if (needed.Contains("detail")) values["detail"] = details!.TryGetValue(id, out var detail) ? detail.DeepClone() : null;
            yield return new SubjectRow(id, values);
        }
    }

    // One pass over all stem analyses counts direct members per inflection class (skipping compound MSAs).
    private Dictionary<Guid, int> StemCounts()
    {
        var counts = new Dictionary<Guid, int>();
        foreach (var msa in cache.ServiceLocator.GetInstance<IMoStemMsaRepository>().AllInstances())
            if (msa.Owner is ILexEntry && msa.InflectionClassRA is { } cls)
                counts[cls.Guid] = counts.GetValueOrDefault(cls.Guid) + 1;
        return counts;
    }

    // Word order: outermost prefix slot first, the stem, then the suffix slots.
    private JsonArray SlotsInOrder(IMoInflAffixTemplate template)
    {
        string Slot(IMoInflAffixSlot slot) => Label(slot.Name) ?? Id(slot);
        return new JsonArray([.. template.PrefixSlotsRS.Reverse().Select(Slot).Append("[stem]").Concat(template.SuffixSlotsRS.Select(Slot))
            .Select(name => (JsonNode?)name)]);
    }

    private JsonArray SlotNames(IEnumerable<IMoInflAffixSlot> slots) =>
        new([.. slots.Select(slot => Label(slot.Name) ?? Id(slot))
            .Order(StringComparer.Ordinal).Select(name => (JsonNode?)name)]);

    private JsonArray ClosedFeatureValues(IFsClosedFeature feature) =>
        new([.. feature.ValuesOC
            .OrderBy(value => Label(value.Name) ?? "", StringComparer.Ordinal)
            .ThenBy(value => value.Guid)
            .Select(value => (JsonNode)new JsonObject
            {
                ["id"] = Id(value),
                ["name"] = Label(value.Name),
                ["abbreviation"] = Label(value.Abbreviation),
            })]);

    // Each feature spec as name:value in name order; a blank value reads *, a complex one [...], any other ?.
    private JsonArray FeatureEntries(IFsFeatStruc? structure)
    {
        var entries = structure is null ? [] : structure.FeatureSpecsOC
            .Select(spec =>
            {
                var feature = spec.FeatureRA is { } named ? Label(named.Name) ?? Id(named) : Id(spec);
                var value = spec switch
                {
                    IFsClosedValue closed => closed.ValueRA is { } closedValue ? Label(closedValue.Name) ?? Id(closedValue) : "*",
                    IFsComplexValue => "[...]",
                    _ => "?",
                };
                return $"{feature}:{value}";
            })
            .Order(StringComparer.Ordinal).ToList();
        return new JsonArray([.. entries.Select(entry => (JsonNode?)entry)]);
    }

    // Unreadable parser settings read as off, as the parser does for a flag it cannot parse.
    private bool? BeforeCompounding(IMoCompoundRule? rule, BeforeCompoundingOption option)
    {
        if (rule is null) return null;
        try { return CompoundRuleBeforeCompoundingParserParameters.Read(cache.LangProject.MorphologicalDataOA?.ParserParameters, rule.Guid, option); }
        catch (Exception exception) when (exception is FormatException or System.Xml.XmlException) { return false; }
    }

    private int? MaxApps(IMoCompoundRule? rule)
    {
        if (rule is not IMoEndoCompound) return null;
        try { return CompoundRuleMaxAppsParserParameters.Read(cache.LangProject.MorphologicalDataOA?.ParserParameters, rule.Guid); }
        catch (Exception exception) when (exception is FormatException or System.Xml.XmlException) { return null; }
    }

    private int? MaxRoots()
    {
        try { return MaxRootsParserParameters.Read(cache.LangProject.MorphologicalDataOA?.ParserParameters); }
        catch (Exception exception) when (exception is FormatException or System.Xml.XmlException) { return null; }
    }

    // A prohibition lists its first member, then the rest.
    private static List<ICmObject> Members(IMoAdhocProhib prohibition)
    {
        var members = new List<ICmObject>();
        switch (prohibition)
        {
            case IMoAlloAdhocProhib allomorphs:
                if (allomorphs.FirstAllomorphRA is { } first) members.Add(first);
                members.AddRange(allomorphs.RestOfAllosRS);
                break;
            case IMoMorphAdhocProhib morphemes:
                if (morphemes.FirstMorphemeRA is { } firstMorpheme) members.Add(firstMorpheme);
                members.AddRange(morphemes.RestOfMorphsRS);
                break;
        }
        return members;
    }

    // A form reads as its text and its entry's headword; an analysis as its entry's headword and kind.
    private string MemberLabel(ICmObject member)
    {
        var entry = member.Owner as ILexEntry;
        var headword = entry?.HeadWord?.Text;
        return member switch
        {
            IMoForm form => FormLabel(LexiconReader.FormText(cache, form), headword, member),
            IMoMorphSynAnalysis msa => $"{headword ?? Id(member)} ({msa.ClassName.Replace("Mo", "", StringComparison.Ordinal).Replace("Msa", "", StringComparison.Ordinal)})",
            _ => Id(member),
        };
    }

    private static string FormLabel(string? text, string? headword, ICmObject member) =>
        string.IsNullOrEmpty(text) ? headword ?? Id(member) : text == headword || headword is null ? text : $"{text} ({headword})";

    private string? Label(IMultiAccessorBase? accessor) => LexiconReader.Text(cache, accessor);

    private static IMoStemMsa? Member(IMoCompoundRule? rule, bool left) =>
        rule is IMoBinaryCompoundRule binary ? left ? binary.LeftMsaOA : binary.RightMsaOA : null;

    // An exocentric rule's own result, or an endocentric rule's overriding analysis.
    private static IMoStemMsa? Result(IMoCompoundRule? rule) => rule switch
    {
        IMoExoCompound exo => exo.ToMsaOA,
        IMoEndoCompound endo => endo.OverridingMsaOA,
        _ => null,
    };

    /// <summary>One row per object that refers to a grammar object.</summary>
    public IEnumerable<SubjectRow> Uses(IReadOnlySet<string> needed)
    {
        foreach (var found in Enumerate().Where(item => item.Class != "adhoc_prohibition"))
            foreach (var user in Users(found.Object, found.Class))
            {
                var targetId = Id(found.Object);
                var userId = Id(user);
                var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                if (needed.Contains("target-kind")) values["target-kind"] = found.Class;
                if (needed.Contains("target")) values["target"] = targetId;
                if (needed.Contains("target-label")) values["target-label"] = found.Label;
                if (needed.Contains("user-kind")) values["user-kind"] = user.ClassName;
                if (needed.Contains("user")) values["user"] = userId;
                if (needed.Contains("role")) values["role"] = Role(found.Class, found.Object, user);
                if (needed.Contains("owner") || needed.Contains("owner-label"))
                {
                    var owner = Owner(user);
                    values["owner"] = owner is null ? null : Id(owner);
                    values["owner-label"] = owner switch
                    {
                        ILexEntry entry => entry.HeadWord?.Text,
                        IPhSegmentRule rule => LexiconReader.Text(cache, rule.Name),
                        _ => null,
                    };
                }
                yield return new SubjectRow(targetId + ">" + userId, values);
            }
    }

    private static string Role(string targetClass, ICmObject target, ICmObject user)
    {
        if (user is IMoDerivAffMsa derivation && target is IPartOfSpeech)
        {
            var from = derivation.FromPartOfSpeechRA?.Guid == target.Guid;
            var to = derivation.ToPartOfSpeechRA?.Guid == target.Guid;
            return from && to ? "from-and-to-" + targetClass : from ? "from-" + targetClass : to ? "to-" + targetClass : targetClass;
        }
        if (user is IMoDerivAffMsa classes && target is IMoInflClass)
        {
            var from = classes.FromInflectionClassRA?.Guid == target.Guid;
            var to = classes.ToInflectionClassRA?.Guid == target.Guid;
            return from && to ? "from-and-to-" + targetClass : from ? "from-" + targetClass : to ? "to-" + targetClass : targetClass;
        }
        return targetClass;
    }

    private static ICmObject? Owner(ICmObject user)
    {
        for (var current = user; current is not null; current = current.Owner)
            if (current is ILexEntry or IPhSegmentRule or IPhEnvironment or IMoCompoundRule) return current;
        return null;
    }

    private static bool WholeWord(string? notation)
    {
        if (notation is not { Length: > 0 }) return false;
        var target = notation.IndexOf('_', StringComparison.Ordinal);
        return target > 0 && notation[..target].Contains('#') && notation[(target + 1)..].Contains('#');
    }

    // A natural class is also used by an environment whose string names it, as the delete refusal counts it.
    private List<ICmObject> Users(ICmObject target, string kind)
    {
        var users = UnusedObjects.Referrers(target).ToList();
        if (target is IPhNaturalClass naturalClass && cache.LangProject.PhonologicalDataOA is { } data)
        {
            var labels = new[] { naturalClass.Name, naturalClass.Abbreviation }.SelectMany(field => field.AvailableWritingSystemIds
                .Select(ws => field.get_String(ws)?.Text?.Trim())).OfType<string>().Where(text => text.Length > 0).ToHashSet(StringComparer.Ordinal);
            foreach (var environment in data.EnvironmentsOS)
                if (!users.Contains(environment) && UnusedObjects.BracketedNames(environment.StringRepresentation?.Text).Any(labels.Contains))
                    users.Add(environment);
        }
        return users;
    }

    private IEnumerable<Found> Enumerate()
    {
        var language = cache.LangProject;
        string? Name(IMultiAccessorBase? accessor) => LexiconReader.Text(cache, accessor);
        var phonology = language.PhonologicalDataOA;
        foreach (var phoneme in phonology.PhonemeSetsOS.SelectMany(set => set.PhonemesOC))
            yield return new("phoneme", phoneme, Name(phoneme.Name), null, null);
        foreach (var naturalClass in phonology.NaturalClassesOS)
            yield return new("natural_class", naturalClass, Name(naturalClass.Name), Name(naturalClass.Abbreviation), null);
        foreach (var environment in phonology.EnvironmentsOS)
            yield return new("environment", environment, Name(environment.Name), null, null);
        var categories = Flatten(language.PartsOfSpeechOA.PossibilitiesOS).OfType<IPartOfSpeech>().ToList();
        foreach (var category in categories)
            yield return new("part_of_speech", category, Name(category.Name), Name(category.Abbreviation), category.Owner is IPartOfSpeech parent ? Name(parent.Name) : null);
        foreach (var feature in language.MsFeatureSystemOA.FeaturesOC)
            yield return new("inflection_feature", feature, Name(feature.Name), Name(feature.Abbreviation), null);
        foreach (var rule in phonology.PhonRulesOS)
            yield return new("phonological_rule", rule, Name(rule.Name), null, null);
        foreach (var template in cache.ServiceLocator.GetInstance<IMoInflAffixTemplateRepository>().AllInstances().OrderBy(item => item.Guid))
            yield return new("affix_template", template, Name(template.Name), null, template.Owner is IPartOfSpeech owner ? Name(owner.Name) : null);
        foreach (var slot in cache.ServiceLocator.GetInstance<IMoInflAffixSlotRepository>().AllInstances().OrderBy(item => item.Guid))
            yield return new("affix_slot", slot, Name(slot.Name), null, slot.Owner is IPartOfSpeech owner ? Name(owner.Name) : null);
        foreach (var category in categories)
            foreach (var inflectionClass in category.InflectionClassesOC.SelectMany(ClassTree))
                yield return new("inflection_class", inflectionClass, Name(inflectionClass.Name), Name(inflectionClass.Abbreviation),
                    inflectionClass.Owner is IMoInflClass parentClass ? Name(parentClass.Name) : Name(category.Name));
        foreach (var feature in language.PhFeatureSystemOA.FeaturesOC)
            yield return new("phonological_feature", feature, Name(feature.Name), Name(feature.Abbreviation), null);
        foreach (var stratum in language.MorphologicalDataOA.StrataOS)
            yield return new("stratum", stratum, Name(stratum.Name), Name(stratum.Abbreviation), null);
        foreach (var type in language.LexDbOA.MorphTypesOA.PossibilitiesOS)
            yield return new("morph_type", type, Name(type.Name), Name(type.Abbreviation), null);
        if (language.MorphologicalDataOA.ProdRestrictOA is { } exceptions)
            foreach (var feature in Flatten(exceptions.PossibilitiesOS))
                yield return new("exception_feature", feature, Name(feature.Name), Name(feature.Abbreviation), feature.Owner is ICmPossibility parent ? Name(parent.Name) : null);
        foreach (var category in categories)
            foreach (var stemName in category.StemNamesOC.OrderBy(item => item.Guid))
                yield return new("stem_name", stemName, Name(stemName.Name), null, Name(category.Name));
        foreach (var rule in language.MorphologicalDataOA.CompoundRulesOS)
            yield return new("compound_rule", rule, Name(rule.Name), null, null);
        foreach (var prohibition in language.MorphologicalDataOA.AdhocCoProhibitionsOC.OrderBy(item => item.Guid))
            yield return new("adhoc_prohibition", prohibition, null, null, null);
        if (language.LexDbOA?.VariantEntryTypesOA is { } variantTypes)
            foreach (var type in Flatten(variantTypes.PossibilitiesOS).OfType<ILexEntryType>())
                yield return new("variant_type", type, Name(type.Name), Name(type.Abbreviation),
                    type.Owner is ICmPossibility parent ? Name(parent.Name) : null);
    }

    private static IEnumerable<ICmPossibility> Flatten(IEnumerable<ICmPossibility> items) =>
        items.SelectMany(item => new[] { item }.Concat(Flatten(item.SubPossibilitiesOS)));

    private static IEnumerable<IMoInflClass> ClassTree(IMoInflClass root) =>
        new[] { root }.Concat(root.SubclassesOC.SelectMany(ClassTree));

    // Each kind of grammar object is read once and keyed by id, so +detail costs one pass per kind.
    private Dictionary<string, JsonNode> Details()
    {
        var details = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        foreach (var kind in Enum.GetValues<GrammarReadKind>().Where(kind => kind != GrammarReadKind.lexical_entry))
        {
            var page = GrammarReadProjectionBuilder.Build(cache, new GrammarReadRequest("", kind, Limit: int.MaxValue));
            foreach (var item in page.Items)
                if (ProjectionJson.ToNode(item) is { } node && node["id"] is { } id) details[id.GetValue<string>()] = node;
        }
        return details;
    }

    private static string Id(ICmObject target) => CanonicalId.FromGuid(target.Guid).Value;
}
