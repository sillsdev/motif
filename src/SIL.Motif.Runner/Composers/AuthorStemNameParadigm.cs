using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>One existing inflectional affix analysis and the closed feature values it should require of the word.</summary>
public sealed record StemNameParadigmAffix(CanonicalId Msa, IReadOnlyList<InflectionFeatureChoice> InflFeats);

/// <summary>
/// A stem name, the stem allomorphs that carry it and the inflectional affixes whose Inflection Features select it.
/// Either <see cref="StemName"/> names an existing stem name, or <see cref="Category"/>, <see cref="Name"/>,
/// <see cref="WritingSystem"/> and <see cref="Regions"/> describe a new one.
/// </summary>
public sealed record AuthorStemNameParadigmIntent(
    IReadOnlyList<CanonicalId> Allomorphs,
    IReadOnlyList<StemNameParadigmAffix> Affixes,
    CanonicalId? StemName = null,
    CanonicalId? Category = null,
    string? Name = null,
    string? WritingSystem = null,
    string? Abbreviation = null,
    IReadOnlyList<IReadOnlyList<InflectionFeatureChoice>>? Regions = null);

/// <summary>Parses the closed stem-name paradigm intent.</summary>
public static class AuthorStemNameParadigmIntentParser
{
    private const string ConstructName = "AuthorStemNameParadigm";

    public static AuthorStemNameParadigmIntent Parse(JsonElement input)
    {
        SoundSystemIntentParsing.Object(input, ConstructName,
            "stemName", "category", "name", "ws", "abbreviation", "regions", "allomorphs", "affixes");
        var existing = input.TryGetProperty("stemName", out _);
        var authored = new[] { "category", "name", "ws", "regions" }.Where(field => input.TryGetProperty(field, out _)).ToArray();
        if (existing && (authored.Length > 0 || input.TryGetProperty("abbreviation", out _)))
            throw new ContractParseException($"'{ConstructName}': give 'stemName' to reuse one, or 'category', 'name', 'ws' and 'regions' to author one, not both.");
        if (!existing && authored.Length < 4)
            throw new ContractParseException($"'{ConstructName}': give 'stemName' to reuse one, or all of 'category', 'name', 'ws' and 'regions' to author one.");
        var allomorphs = AuthorLexicalEntryIntentParser.NonEmptyIds(input, "allomorphs")
            ?? throw new ContractParseException($"'{ConstructName}': 'allomorphs' must name at least one stem allomorph.");
        var affixes = Affixes(input);
        return new(allomorphs, affixes,
            existing ? SoundSystemIntentParsing.Id(input, "stemName") : null,
            existing ? null : SoundSystemIntentParsing.Id(input, "category"),
            existing ? null : SoundSystemIntentParsing.Text(input, "name"),
            existing ? null : SoundSystemIntentParsing.Text(input, "ws"),
            input.TryGetProperty("abbreviation", out _) ? SoundSystemIntentParsing.Text(input, "abbreviation") : null,
            existing ? null : Regions(input));
    }

    private static IReadOnlyList<IReadOnlyList<InflectionFeatureChoice>> Regions(JsonElement input)
    {
        if (input.GetProperty("regions").ValueKind != JsonValueKind.Array)
            throw new ContractParseException($"'{ConstructName}': 'regions' must be an array of regions.");
        var regions = input.GetProperty("regions").EnumerateArray().Select(region =>
        {
            SoundSystemIntentParsing.Object(region, ConstructName + ".regions", "choices");
            return Choices(region, "choices");
        }).ToArray();
        if (regions.Length == 0) throw new ContractParseException($"'{ConstructName}': 'regions' needs at least one region.");
        return regions;
    }

    private static IReadOnlyList<StemNameParadigmAffix> Affixes(JsonElement input)
    {
        if (!input.TryGetProperty("affixes", out var affixes) || affixes.ValueKind != JsonValueKind.Array)
            throw new ContractParseException($"'{ConstructName}': 'affixes' must be an array.");
        var parsed = affixes.EnumerateArray().Select(affix =>
        {
            SoundSystemIntentParsing.Object(affix, ConstructName + ".affixes", "msa", "inflFeats");
            return new StemNameParadigmAffix(SoundSystemIntentParsing.Id(affix, "msa"), Choices(affix, "inflFeats"));
        }).ToArray();
        if (parsed.Length == 0) throw new ContractParseException($"'{ConstructName}': 'affixes' needs at least one affix.");
        if (parsed.Select(item => item.Msa.ToGuid()).Distinct().Count() != parsed.Length)
            throw new ContractParseException($"'{ConstructName}': 'affixes' must not repeat an affix analysis.");
        return parsed;
    }

    private static InflectionFeatureChoice[] Choices(JsonElement owner, string field)
    {
        if (!owner.TryGetProperty(field, out var choices) || choices.ValueKind != JsonValueKind.Array)
            throw new ContractParseException($"'{ConstructName}': '{field}' must be an array of feature and value pairs.");
        var parsed = choices.EnumerateArray().Select(choice =>
        {
            SoundSystemIntentParsing.Object(choice, ConstructName + "." + field, "feature", "value");
            return new InflectionFeatureChoice(SoundSystemIntentParsing.Id(choice, "feature"),
                SoundSystemIntentParsing.Id(choice, "value"));
        }).ToArray();
        if (parsed.Length == 0) throw new ContractParseException($"'{ConstructName}': '{field}' needs at least one feature and value.");
        return parsed;
    }
}

/// <summary>
/// Lowers one stem-name paradigm: the stem name with its regions (or an existing one), the stem name on each listed
/// stem allomorph, and each listed inflectional affix's Inflection Features merged with the feature values asked for.
/// </summary>
/// <remarks>
/// FieldWorks accepts a stem allomorph that carries a stem name only when the word's features fit one of the name's
/// regions, and an inflectional affix supplies those features through its Inflection Features. The compose therefore
/// turns away an affix that gives no value any region accepts. It cannot show that a word parses; a Trial with declared
/// words does.
/// </remarks>
public static class AuthorStemNameParadigmComposer
{
    private const string ConstructName = "AuthorStemNameParadigm";
    private const string Rationale = "Authored by the AuthorStemNameParadigm composer.";

    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, AuthorStemNameParadigmIntent intent,
        Func<CanonicalId>? mintId = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var mint = mintId ?? (() => CanonicalId.Mint());
        var operations = new List<OperationEnvelope>();

        // Resolve and check everything before authoring anything.
        var allomorphs = intent.Allomorphs.Select(id => Allomorph(cache, id)).ToArray();
        if (allomorphs.Select(item => item.Guid).Distinct().Count() != allomorphs.Length)
            throw new InflectionReferenceRefusal(RefusalCodes.InflectionRepeatedAllomorph, ConstructName, "allomorph",
                CanonicalId.FromGuid(allomorphs.GroupBy(item => item.Guid).First(group => group.Count() > 1).Key).Value,
                "'allomorphs' names a stem allomorph more than once.");
        var affixes = intent.Affixes.Select(item => (item, msa: Affix(cache, item.Msa))).ToArray();

        OperationEnvelope? creation = null;
        CanonicalId nameId;
        IReadOnlyList<IReadOnlyList<(Guid Feature, Guid Value)>>? regions;
        if (intent.StemName is { } existing)
        {
            nameId = LexicalFormAuthoring.Normalize(existing);
            var name = InflectionReferences.StemName(cache, nameId, ConstructName);
            regions = ExistingRegions(name);
            foreach (var allomorph in allomorphs)
                InflectionReferences.RequireStemNameFits(Entry(allomorph), name, nameId, ConstructName);
        }
        else
        {
            var authored = AuthorStemNameComposer.Build(cache, new AuthorStemNameIntent(intent.Category!.Value, intent.Name!,
                intent.WritingSystem!, intent.Regions!, intent.Abbreviation), mint);
            operations.AddRange(authored);
            creation = authored[0];
            nameId = creation.EntityId!.Value;
            regions = intent.Regions!.Select(region => (IReadOnlyList<(Guid, Guid)>)region
                .Select(choice => (choice.Feature.ToGuid(), choice.Value.ToGuid())).ToArray()).ToArray();
            var category = InflectionReferences.Category(cache, intent.Category!.Value, ConstructName);
            foreach (var allomorph in allomorphs)
                RequireCategoryFits(Entry(allomorph), category, intent.Category.Value, nameId);
        }

        foreach (var allomorph in allomorphs)
        {
            var current = allomorph.StemNameRA;
            if (current is not null && current.Guid != nameId.ToGuid())
                throw new InflectionReferenceRefusal(RefusalCodes.InflectionStemNameConflict, ConstructName, "allomorph",
                    CanonicalId.FromGuid(allomorph.Guid).Value,
                    $"stem allomorph '{CanonicalId.FromGuid(allomorph.Guid).Value}' already carries stem name " +
                    $"'{CanonicalId.FromGuid(current.Guid).Value}'.",
                    ("existingStemName", CanonicalId.FromGuid(current.Guid).Value), ("stemName", nameId.Value));
            if (current is not null) continue;
            operations.Add(new OperationEnvelope(mint(), MoStemAllomorphStemNameOperationKinds.SetStemName,
                target: CanonicalId.FromGuid(allomorph.Guid), after: JsonSerializer.SerializeToElement(new { @ref = nameId.Value }),
                dependsOn: creation is null ? null : [new OperationDependency(creation.OperationId)], rationale: Rationale));
        }

        var stemValues = allomorphs.Select(allomorph => StemValues(Entry(allomorph))).ToArray();
        foreach (var (item, msa) in affixes)
        {
            var wanted = Wanted(cache, item);
            var changes = InflFeatsOperations(msa, wanted, mint).ToList();
            RequireInsideRegions(msa, wanted, regions, stemValues, nameId);
            operations.AddRange(changes);
        }
        return operations;
    }

    /// <summary>The closed values of each region FieldWorks loads, or null when none is readable.</summary>
    private static IReadOnlyList<IReadOnlyList<(Guid Feature, Guid Value)>>? ExistingRegions(IMoStemName name)
    {
        var regions = new List<IReadOnlyList<(Guid, Guid)>>();
        foreach (var region in name.RegionsOC.Where(region => region.FeatureSpecsOC.Count > 0))
        {
            var closed = region.FeatureSpecsOC.OfType<IFsClosedValue>()
                .Where(spec => spec.FeatureRA is not null && spec.ValueRA is not null)
                .Select(spec => (spec.FeatureRA.Guid, spec.ValueRA.Guid)).ToArray();
            if (closed.Length != region.FeatureSpecsOC.Count) return null;
            regions.Add(closed);
        }
        return regions.Count == 0 ? null : regions;
    }

    /// <summary>The closed values each stem analysis of the entry supplies to the word.</summary>
    private static IReadOnlyList<IReadOnlyDictionary<Guid, Guid>> StemValues(ILexEntry entry) =>
        entry.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().Select(msa => (IReadOnlyDictionary<Guid, Guid>)
            (msa.MsFeaturesOA?.FeatureSpecsOC.OfType<IFsClosedValue>()
                .Where(spec => spec.FeatureRA is not null && spec.ValueRA is not null)
                .GroupBy(spec => spec.FeatureRA.Guid).ToDictionary(group => group.Key, group => group.First().ValueRA.Guid)
                ?? [])).ToArray();

    private static IMoStemAllomorph Allomorph(LcmCache cache, CanonicalId id) =>
        InflectionReferences.Find<IMoStemAllomorph>(cache, LexicalFormAuthoring.Normalize(id), ConstructName,
            RefusalCodes.InflectionUnknownAllomorph, "allomorph", "a stem allomorph");

    private static IMoInflAffMsa Affix(LcmCache cache, CanonicalId id) =>
        InflectionReferences.Find<IMoInflAffMsa>(cache, LexicalFormAuthoring.Normalize(id), ConstructName,
            RefusalCodes.InflectionUnknownAffixMsa, "msa", "an inflectional affix analysis");

    private static ILexEntry Entry(IMoStemAllomorph allomorph) =>
        allomorph.Owner as ILexEntry ?? throw new InflectionReferenceRefusal(RefusalCodes.InflectionAllomorphWithoutEntry,
            ConstructName, "allomorph", CanonicalId.FromGuid(allomorph.Guid).Value, "a stem allomorph belongs to no lexical entry.");

    private static void RequireCategoryFits(ILexEntry entry, IPartOfSpeech category, CanonicalId categoryId, CanonicalId nameId)
    {
        var categories = entry.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>()
            .Select(msa => msa.PartOfSpeechRA).OfType<IPartOfSpeech>().ToArray();
        if (!categories.Any(item => LexicalFormAuthoring.InCategoryOrAncestor(category, item)))
            throw new InflectionReferenceRefusal(RefusalCodes.InflectionStemNameWrongCategory, ConstructName, "category",
                categoryId.Value, $"category '{categoryId.Value}' is not a stem category of the entry " +
                    $"('{string.Join("', '", categories.Select(item => InflectionReferences.CategoryId(item)))}') or one of its ancestors.",
                ("entryCategory", string.Join(",", categories.Select(InflectionReferences.CategoryId))));
    }

    /// <summary>Resolves each choice; an unknown id or a repeated feature is turned away.</summary>
    private static (IFsClosedFeature Feature, IFsSymFeatVal Value)[] Wanted(LcmCache cache, StemNameParadigmAffix item)
    {
        var wanted = item.InflFeats.Select(choice =>
        {
            var feature = InflectionReferences.Feature(cache, LexicalFormAuthoring.Normalize(choice.Feature), ConstructName);
            return (feature, InflectionReferences.Value(cache, feature, LexicalFormAuthoring.Normalize(choice.Value), ConstructName));
        }).ToArray();
        if (wanted.Select(pair => pair.feature.Guid).Distinct().Count() != wanted.Length)
            throw new InflectionReferenceRefusal(RefusalCodes.InflectionRepeatedFeature, ConstructName, "msa", item.Msa.Value,
                $"affix '{item.Msa.Value}' names a feature more than once.",
                ("feature", CanonicalId.FromGuid(wanted.GroupBy(pair => pair.feature.Guid).First(group => group.Count() > 1).Key).Value));
        return wanted;
    }

    /// <summary>An affix no stem allomorph could take is turned away.</summary>
    private static void RequireInsideRegions(IMoInflAffMsa msa, (IFsClosedFeature Feature, IFsSymFeatVal Value)[] wanted,
        IReadOnlyList<IReadOnlyList<(Guid Feature, Guid Value)>>? regions, IReadOnlyList<IReadOnlyList<IReadOnlyDictionary<Guid, Guid>>> stemValues,
        CanonicalId nameId)
    {
        var affixValues = new Dictionary<Guid, Guid>();
        foreach (var spec in msa.InflFeatsOA?.FeatureSpecsOC.OfType<IFsClosedValue>() ?? [])
            if (spec.FeatureRA is { } feature && spec.ValueRA is { } value) affixValues[feature.Guid] = value.Guid;
        foreach (var (feature, value) in wanted) affixValues.TryAdd(feature.Guid, value.Guid);
        // SynthesisAffixProcessRule unifies the affix's required features with the stem's, so a clash never parses.
        var usable = stemValues.SelectMany(perAllomorph => perAllomorph.DefaultIfEmpty(new Dictionary<Guid, Guid>()))
            .Where(stem => affixValues.All(pair => !stem.TryGetValue(pair.Key, out var held) || held == pair.Value)).ToArray();
        if (usable.Length == 0)
        {
            var affixId = CanonicalId.FromGuid(msa.Guid).Value;
            var clash = stemValues.SelectMany(perAllomorph => perAllomorph).SelectMany(stem => stem)
                .First(pair => affixValues.TryGetValue(pair.Key, out var asked) && asked != pair.Value);
            throw new InflectionReferenceRefusal(RefusalCodes.InflectionAffixConflictsWithStem, ConstructName, "msa", affixId,
                $"affix '{affixId}' requires a value of feature '{CanonicalId.FromGuid(clash.Key).Value}' that the stem analysis " +
                $"holds with another value ('{CanonicalId.FromGuid(clash.Value).Value}'), so the word never parses.",
                ("feature", CanonicalId.FromGuid(clash.Key).Value), ("stemValue", CanonicalId.FromGuid(clash.Value).Value));
        }
        if (regions is null) return;
        var accepted = usable.Any(given =>
        {
            var word = new Dictionary<Guid, Guid>(given);
            foreach (var pair in affixValues) word[pair.Key] = pair.Value;
            return regions.Any(region => region.Any(pair => word.TryGetValue(pair.Feature, out var value) && value == pair.Value)
                && region.All(pair => !word.TryGetValue(pair.Feature, out var value) || value == pair.Value));
        });
        if (accepted) return;
        var affix = CanonicalId.FromGuid(msa.Guid).Value;
        throw new InflectionReferenceRefusal(RefusalCodes.InflectionAffixOutsideStemName, ConstructName, "msa", affix,
            $"affix '{affix}' gives the word no feature value that any region of stem name '{nameId.Value}' accepts, " +
            "even with the values its stem analysis supplies, so the stem allomorph would never take it.", ("stemName", nameId.Value));
    }

    private static IEnumerable<OperationEnvelope> InflFeatsOperations(IMoInflAffMsa msa,
        (IFsClosedFeature Feature, IFsSymFeatVal Value)[] wanted, Func<CanonicalId> mint)
    {
        var msaId = CanonicalId.FromGuid(msa.Guid);
        var structure = msa.InflFeatsOA;
        OperationEnvelope? createStructure = null;
        CanonicalId structureId;
        if (structure is null)
        {
            structureId = mint();
            createStructure = new OperationEnvelope(mint(), MoInflAffMsaInflFeatsOperationKinds.CreateInflFeats,
                entityId: structureId, target: msaId, after: JsonSerializer.SerializeToElement(new { }), rationale: Rationale);
            yield return createStructure;
        }
        else structureId = CanonicalId.FromGuid(structure.Guid);

        foreach (var (feature, value) in wanted.OrderBy(pair => CanonicalId.FromGuid(pair.Feature.Guid).Value, StringComparer.Ordinal))
        {
            var spec = structure?.FeatureSpecsOC.FirstOrDefault(item => item.FeatureRA?.Guid == feature.Guid);
            var featureId = CanonicalId.FromGuid(feature.Guid);
            var valueId = CanonicalId.FromGuid(value.Guid);
            if (spec is IFsClosedValue { ValueRA: { } held })
            {
                if (held.Guid == value.Guid) continue;
                throw new InflectionReferenceRefusal(RefusalCodes.InflectionFeatureConflict, ConstructName, "msa",
                    msaId.Value, $"affix '{msaId.Value}' already requires value '{CanonicalId.FromGuid(held.Guid).Value}' " +
                        $"of feature '{featureId.Value}', not '{valueId.Value}'.",
                    ("feature", featureId.Value), ("existingValue", CanonicalId.FromGuid(held.Guid).Value), ("value", valueId.Value));
            }
            var after = createStructure is null ? null : new[] { new OperationDependency(createStructure.OperationId) };
            CanonicalId specId;
            OperationEnvelope? createSpec = null;
            if (spec is null)
            {
                specId = mint();
                createSpec = new OperationEnvelope(mint(), FsFeatStrucFeatureSpecsOperationKinds.CreateFeatureSpecs,
                    entityId: specId, target: structureId, after: JsonSerializer.SerializeToElement(new { }),
                    dependsOn: after, rationale: Rationale);
                yield return createSpec;
                yield return new OperationEnvelope(mint(), FsFeatureSpecificationFeatureOperationKinds.SetFeature, target: specId,
                    after: JsonSerializer.SerializeToElement(new { @ref = featureId.Value }),
                    dependsOn: [new OperationDependency(createSpec.OperationId)], rationale: Rationale);
            }
            else specId = CanonicalId.FromGuid(spec.Guid);
            yield return new OperationEnvelope(mint(), FsClosedValueValueOperationKinds.SetValue, target: specId,
                after: JsonSerializer.SerializeToElement(new { @ref = valueId.Value }),
                dependsOn: createSpec is null ? null : [new OperationDependency(createSpec.OperationId)], rationale: Rationale);
        }
    }
}
