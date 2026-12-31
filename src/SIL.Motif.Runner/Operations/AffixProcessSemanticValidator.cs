using System;
using System.Collections.Generic;
using System.Linq;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;

namespace SIL.Motif.Runner.Operations;

internal static class AffixProcessSemanticValidator
{
    internal static void ValidateProposal(LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        foreach (var process in FindAffectedProcesses(cache, operations)) Validate(cache, process);
    }

    /// <summary>The fact shown in a Dry Run for an affix process of one input and one output; it is allowed, never refused.</summary>
    internal const string OneInputOneOutputWarning =
        "This affix process has one input and one output. FieldWorks and PanGloss skip such a process when they load " +
        "the grammar, so it will not parse; add another part to the process.";

    /// <summary>The fact shown in a Dry Run for an affix process that names the word boundary '#' in its input; it is allowed, never refused.</summary>
    internal const string WordBoundaryInputWarning =
        "This affix process uses the word boundary '#' in its input. FieldWorks and PanGloss drop such a process " +
        "when they load the grammar, so it will not parse; remove '#' from the input or use a morpheme boundary '+'.";

    /// <summary>Adds Dry Run warnings for touched affix processes that FieldWorks and PanGloss skip or drop when loading.</summary>
    internal static void AppendUnparsedShapeWarnings(LcmCache cache,
        IReadOnlyList<OperationEnvelope> operations, List<SIL.Motif.Model.Effects.ExpectedEffect> effects)
    {
        var shapePreview = System.Text.Json.JsonSerializer.SerializeToElement(new { warning = OneInputOneOutputWarning });
        var wordBoundaryPreview = System.Text.Json.JsonSerializer.SerializeToElement(new { warning = WordBoundaryInputWarning });
        foreach (var process in FindAffectedProcesses(cache, operations))
        {
            if (process.InputOS.Count == 1 && process.OutputOS.Count == 1)
                effects.Add(new(CanonicalId.FromGuid(process.Guid), SIL.Motif.Model.Effects.ExpectedEffect.WarningField,
                    new Dictionary<string, string>(),
                    new Dictionary<string, string> { ["warning"] = OneInputOneOutputWarning }, shapePreview));
            if (process.InputOS.Any(input => input is IPhSimpleContextBdry
                    { FeatureStructureRA.Guid: var markerGuid } && markerGuid == LangProjectTags.kguidPhRuleWordBdry))
                effects.Add(new(CanonicalId.FromGuid(process.Guid), SIL.Motif.Model.Effects.ExpectedEffect.WarningField,
                    new Dictionary<string, string>(),
                    new Dictionary<string, string> { ["warning"] = WordBoundaryInputWarning }, wordBoundaryPreview));
        }
    }

    internal static IReadOnlyList<IMoAffixProcess> FindAffectedProcesses(LcmCache cache,
        IReadOnlyList<OperationEnvelope> operations)
    {
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var processes = new Dictionary<Guid, IMoAffixProcess>();
        foreach (var operation in operations.Where(ChangesProcessSemantics))
        {
            if (operation.Target is { } target && repository.IsValidObjectId(target.ToGuid()))
                Include(repository.GetObject(target.ToGuid()), ChangesSharedEntryMetadata(operation));
            if (operation.EntityId is { } entity && repository.IsValidObjectId(entity.ToGuid()))
                Include(repository.GetObject(entity.ToGuid()), ChangesSharedEntryMetadata(operation));
        }
        return processes.Values.ToArray();

        void Include(ICmObject value, bool includeEntryProcesses)
        {
            for (ICmObject? current = value; current is not null; current = current.Owner)
            {
                if (current is IMoAffixProcess process)
                {
                    processes[process.Guid] = process;
                    return;
                }
                if (includeEntryProcesses && current is ILexEntry entry)
                {
                    if (entry.LexemeFormOA is IMoAffixProcess lexeme) processes[lexeme.Guid] = lexeme;
                    foreach (var alternate in entry.AlternateFormsOS.OfType<IMoAffixProcess>())
                        processes[alternate.Guid] = alternate;
                    return;
                }
            }
        }
    }

    private static bool ChangesSharedEntryMetadata(OperationEnvelope operation) =>
        operation.Kind is LexEntryMorphoSyntaxAnalysesOperationKinds.Create or
        LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis or
        LexSenseMorphoSyntaxAnalysisOperationKinds.ClearMorphoSyntaxAnalysis ||
        operation.Kind.StartsWith("grammar/moInflAffMsa/", StringComparison.Ordinal) ||
        operation.Kind.StartsWith("grammar/moDerivAffMsa/", StringComparison.Ordinal) ||
        operation.Kind.StartsWith("grammar/moUnclassifiedAffixMsa/", StringComparison.Ordinal);

    private static bool ChangesProcessSemantics(OperationEnvelope operation) =>
        operation.Kind is LexEntryLexemeFormOperationKinds.CreateLexemeForm or
            LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms &&
        operation.After is { ValueKind: System.Text.Json.JsonValueKind.Object } after &&
        after.TryGetProperty("class", out var concreteClass) &&
        concreteClass.ValueKind == System.Text.Json.JsonValueKind.String && concreteClass.GetString() == "MoAffixProcess" ||
        ChangesSharedEntryMetadata(operation) ||
        operation.Kind.StartsWith("grammar/moAffixProcess/", StringComparison.Ordinal) ||
        operation.Kind.StartsWith("grammar/moForm/", StringComparison.Ordinal) ||
        operation.Kind.StartsWith("grammar/moAffixForm/", StringComparison.Ordinal) ||
        operation.Kind.StartsWith("grammar/moCopyFromInput/", StringComparison.Ordinal) ||
        operation.Kind.StartsWith("grammar/moInsertPhones/", StringComparison.Ordinal) ||
        operation.Kind.StartsWith("grammar/moInsertNC/", StringComparison.Ordinal) ||
        operation.Kind.StartsWith("grammar/moModifyFromInput/", StringComparison.Ordinal) ||
        operation.Kind.StartsWith("grammar/phSimpleContext", StringComparison.Ordinal) ||
        operation.Kind.StartsWith("grammar/phSequenceContext/", StringComparison.Ordinal) ||
        operation.Kind.StartsWith("grammar/phIterationContext/", StringComparison.Ordinal);

    internal static void Validate(LcmCache cache, IMoAffixProcess process)
    {
        if (process.Owner is not ILexEntry entry || !cache.LangProject.LexDbOA.Entries.Contains(entry) ||
            (entry.LexemeFormOA?.Guid != process.Guid && !entry.AlternateFormsOS.Contains(process)))
            throw new InvalidOperationException("An affix process must belong to an entry in this project's lexicon.");
        if (process.MorphTypeRA is not { } morphType)
            throw new InvalidOperationException("An affix process needs a morph type.");
        AffixProcessConstruction.RequireAffixMorphType(morphType);
        if (entry.AlternateFormsOS.Contains(process)) AffixProcessConstruction.RequireAffixEntry(entry, "affix process");
        if (process.IsAbstract)
            throw new InvalidOperationException("An authored affix process must be concrete.");
        if (process.InputOS.Count is < 1 or > 16 || process.OutputOS.Count is < 1 or > 256)
            throw new InvalidOperationException("An affix process needs 1–16 flat inputs and 1–256 expanded output mappings.");
        var copies = new Dictionary<Guid, int>();
        foreach (var input in process.InputOS)
        {
            if (input.Owner?.Guid != process.Guid)
                throw new InvalidOperationException("Every process input must belong to its process.");
            copies.Add(input.Guid, 0);
            switch (input)
            {
                case IPhVariable:
                    break;
                case IPhSequenceContext column when column.MembersRS.Count > 0:
                    foreach (var member in column.MembersRS)
                        RequireColumnMember(cache, member);
                    break;
                case IPhSimpleContext simple:
                    RequireSimpleInput(cache, simple);
                    break;
                default:
                    throw new InvalidOperationException("Affix input must be a stem variable, a segment, boundary or class context, or a column of those.");
            }
        }
        var inserted = false;
        foreach (var output in process.OutputOS)
        {
            if (output.Owner?.Guid != process.Guid)
                throw new InvalidOperationException("Every output mapping must belong to its process.");
            switch (output)
            {
                case IMoModifyFromInput modify when modify.ContentRA is { } part && copies.ContainsKey(part.Guid) &&
                    part.Owner?.Guid == process.Guid && modify.ModificationRA is { } features:
                    RequireFeatureClass(cache, CanonicalId.FromGuid(features.Guid));
                    copies[part.Guid]++;
                    inserted = true;
                    break;
                case IMoInsertNC insertClass when insertClass.ContentRA is { } naturalClass:
                    RequireNaturalClass(cache, CanonicalId.FromGuid(naturalClass.Guid));
                    inserted = true;
                    break;
                case IMoCopyFromInput copy when copy.ContentRA is { } part && copies.ContainsKey(part.Guid) &&
                    part.Owner?.Guid == process.Guid:
                    copies[part.Guid]++;
                    break;
                case IMoInsertPhones insert when insert.ContentRS.Count >= 1:
                    foreach (var unit in insert.ContentRS)
                        RequireTerminalUnit(cache, unit);
                    inserted = true;
                    break;
                default:
                    throw new InvalidOperationException("Affix output must copy or modify a top-level input of the same process, insert phonemes or boundary markers, or insert one natural class.");
            }
        }
        foreach (var variable in process.InputOS.OfType<IPhVariable>())
            if (copies[variable.Guid] == 0)
                throw new InvalidOperationException("A stem variable of the input must survive at least once; omitting it deletes the stem.");
        if (copies.Values.All(count => count == 0))
            throw new InvalidOperationException("An output that copies no input deletes the whole stem.");
        if (!inserted && IsIdentityOrder(process))
            throw new InvalidOperationException("An identity-only realization is not an affix process.");
        if (entry.MorphoSyntaxAnalysesOC.Count == 0 || entry.SensesOS.Count == 0)
            throw new InvalidOperationException("A process entry needs affix grammatical info and a sense.");
        foreach (var msa in entry.MorphoSyntaxAnalysesOC)
        {
            switch (msa)
            {
                case IMoInflAffMsa inflectional when inflectional.PartOfSpeechRA is { } category:
                    RequireCategory(cache, category);
                    foreach (var slot in inflectional.SlotsRC)
                    {
                        var owner = slot.Owner as IPartOfSpeech;
                        var current = category;
                        while (current is not null && current.Guid != owner?.Guid) current = current.Owner as IPartOfSpeech;
                        if (current is null) throw new InvalidOperationException("An affix slot must belong to its category or an ancestor.");
                    }
                    break;
                // An empty To is complete: the parser keeps the category of the word the process applies to.
                case IMoDerivAffMsa derivational when derivational.FromPartOfSpeechRA is { } from:
                    RequireCategory(cache, from);
                    if (derivational.ToPartOfSpeechRA is { } to) RequireCategory(cache, to);
                    break;
                case IMoUnclassifiedAffixMsa unclassified when unclassified.PartOfSpeechRA is { } category:
                    RequireCategory(cache, category);
                    break;
                default:
                    throw new InvalidOperationException("A process entry needs complete affix grammatical info, never a stem msa.");
            }
        }
        foreach (var sense in entry.SensesOS)
            if (sense.MorphoSyntaxAnalysisRA is not { } msa || !entry.MorphoSyntaxAnalysesOC.Contains(msa))
                throw new InvalidOperationException("A process sense must reference grammatical info of its own entry.");
    }

    private static bool IsIdentityOrder(IMoAffixProcess process) =>
        process.OutputOS.Count == process.InputOS.Count &&
        Enumerable.Range(0, process.InputOS.Count).All(index =>
            process.OutputOS[index] is IMoCopyFromInput copy &&
            copy.ContentRA?.Guid == process.InputOS[index].Guid);

    private static void RequireSimpleInput(LcmCache cache, IPhSimpleContext context)
    {
        switch (context)
        {
            case IPhSimpleContextSeg segment when segment.FeatureStructureRA is { } phone:
                RequirePhoneme(cache, CanonicalId.FromGuid(phone.Guid));
                break;
            case IPhSimpleContextBdry boundary when boundary.FeatureStructureRA is { } marker:
                RequireTerminalUnit(cache, marker);
                break;
            case IPhSimpleContextNC naturalClassContext when naturalClassContext.FeatureStructureRA is { } naturalClass:
                if (naturalClassContext.PlusConstrRS.Count != 0 || naturalClassContext.MinusConstrRS.Count != 0)
                    throw new InvalidOperationException("Affix input classes cannot carry alpha feature constraints.");
                RequireNaturalClass(cache, CanonicalId.FromGuid(naturalClass.Guid));
                break;
            default:
                throw new InvalidOperationException("Affix input contexts must name a phoneme, boundary marker or natural class.");
        }
    }

    private static void RequireColumnMember(LcmCache cache, IPhPhonContext member)
    {
        if (member is not IPhSimpleContext simple || member.Owner is not IPhPhonData)
            throw new InvalidOperationException("An input column holds simple contexts that the project's phonological data owns.");
        RequireSimpleInput(cache, simple);
    }

    /// <summary>A phoneme or boundary marker of the first phoneme set; a phoneme also needs a usable first vernacular code.</summary>
    internal static IPhTerminalUnit RequireTerminalUnit(LcmCache cache, IPhTerminalUnit unit)
    {
        if (unit is IPhPhoneme phone)
            return RequirePhoneme(cache, CanonicalId.FromGuid(phone.Guid));
        if (unit is not IPhBdryMarker marker)
            throw new InvalidOperationException("An affix boundary marker must belong to the project's first phoneme set.");
        return RequireBoundaryMarker(cache, CanonicalId.FromGuid(marker.Guid));
    }

    internal static IPhBdryMarker RequireBoundaryMarker(LcmCache cache, CanonicalId id)
    {
        var marker = ReferenceFieldLowering.Resolve<IPhBdryMarker>(cache, id, "affix process");
        var firstSet = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.FirstOrDefault();
        if (firstSet is null || !firstSet.BoundaryMarkersOC.Contains(marker) || marker.Owner?.Guid != firstSet.Guid)
            throw new InvalidOperationException("An affix boundary marker must belong to the project's first phoneme set.");
        return marker;
    }

    internal static IPhPhoneme RequirePhoneme(LcmCache cache, CanonicalId id)
    {
        var phone = ReferenceFieldLowering.Resolve<IPhPhoneme>(cache, id, "affix process");
        var firstSet = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.FirstOrDefault();
        if (firstSet is null || !firstSet.PhonemesOC.Contains(phone) || phone.Owner?.Guid != firstSet.Guid)
            throw new InvalidOperationException("An affix phoneme must belong to the project's first phoneme set.");
        if (phone.CodesOS.Count == 0 || string.IsNullOrWhiteSpace(phone.CodesOS[0].Representation.get_String(cache.DefaultVernWs)?.Text))
            throw new InvalidOperationException("An affix phoneme needs a usable first vernacular code.");
        return phone;
    }

    internal static IPhNaturalClass RequireNaturalClass(LcmCache cache, CanonicalId id)
    {
        var naturalClass = ReferenceFieldLowering.Resolve<IPhNaturalClass>(cache, id, "affix process");
        var data = cache.LangProject.PhonologicalDataOA;
        if (!data.NaturalClassesOS.Contains(naturalClass) || naturalClass.Owner?.Guid != data.Guid)
            throw new InvalidOperationException("An affix natural class must belong to this project's phonological data.");
        switch (naturalClass)
        {
            case IPhNCSegments segments when segments.SegmentsRC.Count > 0:
                foreach (var phone in segments.SegmentsRC) RequirePhoneme(cache, CanonicalId.FromGuid(phone.Guid));
                break;
            case IPhNCFeatures features when features.FeaturesOA is { } structure && structure.FeatureSpecsOC.Count > 0:
                var seen = new HashSet<Guid>();
                foreach (var spec in structure.FeatureSpecsOC)
                {
                    if (spec is not IFsClosedValue closed || closed.FeatureRA is not IFsClosedFeature feature ||
                        closed.ValueRA is not { } value || !cache.LangProject.PhFeatureSystemOA.FeaturesOC.Contains(feature) ||
                        !feature.ValuesOC.Contains(value) || !seen.Add(feature.Guid))
                        throw new InvalidOperationException("An affix feature class needs distinct closed phonological features and their values.");
                }
                break;
            default:
                throw new InvalidOperationException("An affix natural class must have nonempty segments or usable closed features.");
        }
        return naturalClass;
    }

    /// <summary>A modification overlays the features of a feature natural class, so a segment class cannot serve.</summary>
    internal static IPhNCFeatures RequireFeatureClass(LcmCache cache, CanonicalId id) =>
        RequireNaturalClass(cache, id) as IPhNCFeatures ??
        throw new InvalidOperationException("An affix modification needs a natural class defined by phonological features, not by segments.");

    internal static void RequireCategory(LcmCache cache, IPartOfSpeech category)
    {
        if (!cache.LangProject.PartsOfSpeechOA.ReallyReallyAllPossibilities.Contains(category))
            throw new InvalidOperationException("An affix category must belong to this project's parts-of-speech list.");
    }
}
