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

/// <summary>The kind of grammatical info a new entry's sense carries, which decides how the parser uses it.</summary>
public enum LexicalEntryMsaKind
{
    /// <summary>A stem or root of one category.</summary>
    Stem,
    /// <summary>An inflectional affix attached to words of one category, optionally in slots.</summary>
    Inflectional,
    /// <summary>A derivational affix turning words of one category into another.</summary>
    Derivational,
    /// <summary>An affix whose function is not yet analysed, attached to words of one category.</summary>
    Unclassified,
}

/// <summary>The grammatical info (FieldWorks' morphosyntactic analysis) of a new entry.</summary>
/// <param name="Kind">Stem, inflectional, derivational, or unclassified.</param>
/// <param name="Category">The part of speech; for a derivational affix, the category it attaches to.</param>
/// <param name="ToCategory">For a derivational affix only, the category of the word it makes.</param>
/// <param name="Slots">For an inflectional affix only, the existing slots it fills.</param>
/// <param name="InflectionClass">For a stem only, its inflection class, such as a noun class.</param>
/// <param name="ExceptionFeatures">
/// For a stem only, the existing exception features the analysis carries; two stem analyses that differ only by these
/// are distinct, as LibLCM holds them, so each can be the one a rule requires or excludes.
/// </param>
/// <param name="InflFeats">
/// For a stem or an inflectional affix, closed feature values (a stem's MsFeatures, an affix's Inflection Features), each
/// naming an existing feature and one of that feature's own values; a feature may occur once.
/// </param>
/// <param name="FromPartsOfSpeech">
/// For a clitic stem analysis only (proclitic, enclitic or clitic), the existing parts of speech the clitic may
/// attach to (FieldWorks' Attaches to Categories, <c>MoStemMsa.FromPartsOfSpeechRC</c>).
/// </param>
public sealed record LexicalEntryMsa(
    LexicalEntryMsaKind Kind,
    CanonicalId Category,
    CanonicalId? ToCategory = null,
    IReadOnlyList<CanonicalId>? Slots = null,
    CanonicalId? InflectionClass = null,
    IReadOnlyList<CanonicalId>? ExceptionFeatures = null,
    IReadOnlyList<InflectionFeatureChoice>? InflFeats = null,
    IReadOnlyList<CanonicalId>? FromPartsOfSpeech = null);

/// <summary>The gloss and optional definition of a new entry's sense.</summary>
/// <param name="Gloss">The sense's gloss.</param>
/// <param name="Definition">The sense's optional definition.</param>
public sealed record LexicalSenseText(string Gloss, string? Definition = null);

/// <summary>What makes a new entry a complex form, such as a derived word with a meaning of its own.</summary>
/// <param name="Components">The entries or senses it is made of, in word order; any may be an affix.</param>
/// <param name="ComplexFormType">The id, name or abbreviation of a complex form type; null for FieldWorks' Derivation.</param>
/// <param name="Primary">The component it is listed under; null for the only stem among them.</param>
public sealed record LexicalComplexForm(
    IReadOnlyList<CanonicalId> Components, string? ComplexFormType = null, CanonicalId? Primary = null);

/// <summary>One new dictionary entry with its senses and typed grammatical info.</summary>
/// <param name="Form">The lexeme form, without affix hyphens; an affix may leave it empty for a null allomorph, stored as ∅.</param>
/// <param name="FormWritingSystem">The vernacular writing system tag of <paramref name="Form"/>.</param>
/// <param name="MorphType">The existing morph type, such as stem, root, prefix or suffix.</param>
/// <param name="Gloss">The sense's gloss.</param>
/// <param name="AnalysisWritingSystem">The writing system tag of the gloss and definition.</param>
/// <param name="Msa">The sense's grammatical info.</param>
/// <param name="Definition">The sense's optional definition.</param>
/// <param name="InflectionClasses">
/// For an inflectional affix form only, the classes it may attach to; a derivational affix uses its MSA restriction.
/// </param>
/// <param name="Environments">The phonological environments the lexeme form occurs in; absent means any.</param>
/// <param name="MoreSenses">The senses after the first, on the same grammatical info.</param>
/// <param name="ComplexForm">The entry's components; null for an entry that is not a complex form.</param>
/// <param name="Abstract">The lexeme form is abstract, so the parser does not read it.</param>
public sealed record AuthorLexicalEntryIntent(
    string Form,
    string FormWritingSystem,
    CanonicalId MorphType,
    string Gloss,
    string AnalysisWritingSystem,
    LexicalEntryMsa Msa,
    string? Definition = null,
    IReadOnlyList<CanonicalId>? InflectionClasses = null,
    IReadOnlyList<CanonicalId>? Environments = null,
    IReadOnlyList<LexicalSenseText>? MoreSenses = null,
    LexicalComplexForm? ComplexForm = null,
    bool Abstract = false);

/// <summary>Parses the closed JSON intent for creating one dictionary entry.</summary>
public static class AuthorLexicalEntryIntentParser
{
    private const string ConstructName = "AuthorLexicalEntry";

    private const string AbstractChoice = "'abstract' is required with 'components': true when the entry only records " +
        "a meaning of a word the grammar already builds from these components (the parser then does not read it, so the " +
        "word is not analysed twice); false when no rule builds the word, so the parser must read this form.";

    /// <summary>Reads the form, morph type, senses, grammatical info and, for a complex form, its components.</summary>
    public static AuthorLexicalEntryIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, ConstructName,
            "form", "formWs", "morphType", "gloss", "analysisWs", "definition", "msa", "inflectionClasses",
            "environments", "senses", "components", "complexFormType", "primary", "abstract");
        var parsedMsa = ParseMsa(authored, ConstructName, allowExceptionFeatures: true, allowInflFeats: true,
            allowFromPartsOfSpeech: true);
        var senses = ParseSenses(authored);
        var complexForm = ParseComplexForm(authored);
        return new AuthorLexicalEntryIntent(
            SoundSystemIntentParsing.Text(authored, "form"),
            SoundSystemIntentParsing.Text(authored, "formWs"),
            SoundSystemIntentParsing.Id(authored, "morphType"),
            senses[0].Gloss,
            SoundSystemIntentParsing.Text(authored, "analysisWs"),
            parsedMsa,
            senses[0].Definition,
            NonEmptyIds(authored, "inflectionClasses"), NonEmptyIds(authored, "environments"),
            senses.Length > 1 ? senses[1..] : null,
            complexForm,
            complexForm is not null && authored.GetProperty("abstract").GetBoolean());
    }

    // Either 'gloss' with its optional 'definition', or 'senses'.
    private static LexicalSenseText[] ParseSenses(JsonElement authored)
    {
        static LexicalSenseText One(JsonElement sense) => new(SoundSystemIntentParsing.Text(sense, "gloss"),
            sense.TryGetProperty("definition", out _) ? SoundSystemIntentParsing.Text(sense, "definition") : null);
        if (!authored.TryGetProperty("senses", out _)) return [One(authored)];
        if (authored.TryGetProperty("gloss", out _) || authored.TryGetProperty("definition", out _))
            throw new ContractParseException(
                $"'{ConstructName}': give 'senses', or 'gloss' with its optional 'definition', not both.");
        var senses = SoundSystemIntentParsing.Array(authored, "senses").Select(sense =>
        {
            SoundSystemIntentParsing.Object(sense, ConstructName + ".senses", "gloss", "definition");
            return One(sense);
        }).ToArray();
        return senses.Length > 0 ? senses
            : throw new ContractParseException($"'{ConstructName}': 'senses' must hold at least one sense.");
    }

    private static LexicalComplexForm? ParseComplexForm(JsonElement authored)
    {
        if (!authored.TryGetProperty("components", out _))
        {
            foreach (var name in new[] { "complexFormType", "primary", "abstract" })
                if (authored.TryGetProperty(name, out _))
                    throw new ContractParseException($"'{ConstructName}': '{name}' needs 'components'.");
            return null;
        }
        var components = SoundSystemIntentParsing.Ids(authored, "components", ordered: true);
        if (components.Length == 0)
            throw new ContractParseException($"'{ConstructName}': 'components' must name at least one entry or sense.");
        if (!authored.TryGetProperty("abstract", out var isAbstract) ||
            isAbstract.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ContractParseException($"'{ConstructName}': {AbstractChoice}");
        return new LexicalComplexForm(components,
            authored.TryGetProperty("complexFormType", out _) ? SoundSystemIntentParsing.Text(authored, "complexFormType") : null,
            Optional(authored, "primary"));
    }

    internal static LexicalEntryMsa ParseMsa(JsonElement authored, string constructName,
        bool allowExceptionFeatures = false, bool allowInflFeats = false, bool allowFromPartsOfSpeech = false)
    {
        if (!authored.TryGetProperty("msa", out var msa))
            throw new ContractParseException($"'{constructName}': 'msa' is required.");
        var allowed = new List<string> { "kind", "category", "toCategory", "slots", "inflectionClass" };
        if (allowExceptionFeatures) allowed.Add("exceptionFeatures");
        if (allowInflFeats) allowed.Add("inflFeats");
        if (allowFromPartsOfSpeech) allowed.Add("fromPartsOfSpeech");
        SoundSystemIntentParsing.Object(msa, constructName + ".msa", [.. allowed]);
        var kind = SoundSystemIntentParsing.Text(msa, "kind") switch
        {
            "stem" => LexicalEntryMsaKind.Stem,
            "inflectional" => LexicalEntryMsaKind.Inflectional,
            "derivational" => LexicalEntryMsaKind.Derivational,
            "unclassified" => LexicalEntryMsaKind.Unclassified,
            var other => throw new ContractParseException(
                $"'{constructName}': msa kind '{other}' must be stem, inflectional, derivational or unclassified."),
        };
        var toCategory = Optional(msa, "toCategory");
        var slots = msa.TryGetProperty("slots", out _) ? SoundSystemIntentParsing.Ids(msa, "slots", ordered: false) : null;
        var inflectionClass = Optional(msa, "inflectionClass");
        var exceptionFeatures = msa.TryGetProperty("exceptionFeatures", out _)
            ? NonEmptyIds(msa, "exceptionFeatures") : null;
        var inflFeats = msa.TryGetProperty("inflFeats", out _) ? ParseInflFeats(msa, constructName) : null;
        var fromPartsOfSpeech = msa.TryGetProperty("fromPartsOfSpeech", out _)
            ? NonEmptyIds(msa, "fromPartsOfSpeech") : null;
        if (fromPartsOfSpeech is not null && kind != LexicalEntryMsaKind.Stem)
            throw new ContractParseException($"'{constructName}': only a stem msa takes 'fromPartsOfSpeech'.");
        if (inflFeats is not null && kind is not (LexicalEntryMsaKind.Inflectional or LexicalEntryMsaKind.Stem))
            throw new ContractParseException($"'{constructName}': only a stem or inflectional msa takes 'inflFeats'.");
        if (exceptionFeatures is not null && kind != LexicalEntryMsaKind.Stem)
            throw new ContractParseException($"'{constructName}': only a stem msa takes 'exceptionFeatures'.");
        if (toCategory is not null && kind != LexicalEntryMsaKind.Derivational)
            throw new ContractParseException($"'{constructName}': only a derivational msa takes 'toCategory'.");
        if (kind == LexicalEntryMsaKind.Derivational && toCategory is null)
            throw new ContractParseException($"'{constructName}': a derivational msa needs 'toCategory'.");
        if (slots is not null && kind != LexicalEntryMsaKind.Inflectional)
            throw new ContractParseException($"'{constructName}': only an inflectional msa takes 'slots'.");
        if (inflectionClass is not null && kind != LexicalEntryMsaKind.Stem)
            throw new ContractParseException($"'{constructName}': only a stem msa takes 'inflectionClass'.");
        return new LexicalEntryMsa(kind, SoundSystemIntentParsing.Id(msa, "category"), toCategory, slots, inflectionClass,
            exceptionFeatures, inflFeats, fromPartsOfSpeech);
    }

    private static InflectionFeatureChoice[] ParseInflFeats(JsonElement msa, string constructName)
    {
        if (msa.GetProperty("inflFeats").ValueKind != JsonValueKind.Array)
            throw new ContractParseException($"'{constructName}': 'inflFeats' must be an array of feature and value pairs.");
        var choices = msa.GetProperty("inflFeats").EnumerateArray().Select(choice =>
        {
            SoundSystemIntentParsing.Object(choice, constructName + ".msa.inflFeats", "feature", "value");
            return new InflectionFeatureChoice(SoundSystemIntentParsing.Id(choice, "feature"),
                SoundSystemIntentParsing.Id(choice, "value"));
        }).ToArray();
        if (choices.Length == 0)
            throw new ContractParseException($"'{constructName}': 'inflFeats' must name at least one feature when present.");
        return choices;
    }

    /// <summary>Reads an optional unordered identity list; present means nonempty and free of repeats.</summary>
    internal static IReadOnlyList<CanonicalId>? NonEmptyIds(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out _)) return null;
        var ids = SoundSystemIntentParsing.Ids(element, name, ordered: false);
        if (ids.Length == 0) throw new ContractParseException($"'{name}' must name at least one identity when present.");
        if (ids.Select(id => id.ToGuid()).Distinct().Count() != ids.Length)
            throw new ContractParseException($"'{name}' must not repeat an identity.");
        return ids;
    }

    private static CanonicalId? Optional(JsonElement element, string name) =>
        element.TryGetProperty(name, out _) ? SoundSystemIntentParsing.Id(element, name) : null;
}

/// <summary>The ids a caller chooses for the objects a composer creates, so a record file's GUIDs become the new objects' ids.</summary>
/// <param name="Entry">The entry.</param>
/// <param name="Form">The lexeme form.</param>
/// <param name="Msa">The grammatical info; absent for an entry that has none.</param>
/// <param name="Sense">The sense; absent for an entry that has none.</param>
/// <param name="VariantRef">The variant reference of a variant entry.</param>
public sealed record NewEntryIds(
    CanonicalId Entry,
    CanonicalId Form,
    CanonicalId? Msa = null,
    CanonicalId? Sense = null,
    CanonicalId? VariantRef = null);

/// <summary>
/// Lowers one <see cref="AuthorLexicalEntryIntent"/> into the Layer-0 operations that make a complete entry:
/// the entry, its lexeme form, its grammatical info with category and slots or class, its senses with gloss,
/// optional definition and a link to that grammatical info, and for a complex form the link to its components.
/// Every write after a create declares its dependency.
/// </summary>
public static class AuthorLexicalEntryComposer
{
    private const string ConstructName = "AuthorLexicalEntry";
    private const string Rationale = "Authored by the AuthorLexicalEntry composer.";

    /// <summary>Authors one entry without mutating the caller's project.</summary>
    /// <param name="cache">The project to resolve <paramref name="intent"/>'s references against.</param>
    /// <param name="intent">The authored entry.</param>
    /// <param name="mintId">Overrides id minting; tests supply a deterministic source.</param>
    public static IReadOnlyList<OperationEnvelope> Build(
        LcmCache cache, AuthorLexicalEntryIntent intent, Func<CanonicalId>? mintId = null) =>
        BuildEntry(cache, intent, mintId, null);

    /// <summary>Authors one entry whose new objects take the ids in <paramref name="ids"/>; <paramref name="mintId"/> makes only operation ids.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(
        LcmCache cache, AuthorLexicalEntryIntent intent, NewEntryIds ids, Func<CanonicalId> mintId)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(mintId);
        return BuildEntry(cache, intent, mintId, null, ids: ids);
    }

    /// <summary>The concrete lexeme-form class FieldWorks gives a form of <paramref name="morphType"/>: MoStemAllomorph or MoAffixAllomorph.</summary>
    public static string FormClassName(LcmCache cache, CanonicalId morphType)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var resolved = LexicalFormAuthoring.Resolve<IMoMorphType>(cache, LexicalFormAuthoring.Normalize(morphType), ConstructName);
        return MoFormConcreteClassSelection.ClassFor(resolved, ConstructName) == MoFormConcreteClass.StemAllomorph
            ? "MoStemAllomorph" : "MoAffixAllomorph";
    }

    /// <summary>
    /// Builds an entry whose lexeme form is created from <paramref name="formPayload"/> when it is given. With
    /// <paramref name="withSense"/> false the entry gets no sense, gloss or definition, because a sense that already
    /// exists is moved into it afterwards. With <paramref name="withMsa"/> false it also gets no grammatical info, as a
    /// variant entry made by LibLCM's CreateVariantEntryAndBackRef has none.
    /// </summary>
    internal static IReadOnlyList<OperationEnvelope> BuildEntry(
        LcmCache cache, AuthorLexicalEntryIntent intent, Func<CanonicalId>? mintId, object? formPayload,
        bool withSense = true, bool withMsa = true, NewEntryIds? ids = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        if (withMsa) ArgumentNullException.ThrowIfNull(intent.Msa);
        intent = intent with
        {
            MorphType = LexicalFormAuthoring.Normalize(intent.MorphType),
            InflectionClasses = LexicalFormAuthoring.Normalize(intent.InflectionClasses),
            Environments = LexicalFormAuthoring.Normalize(intent.Environments),
            Msa = !withMsa ? intent.Msa : intent.Msa with
            {
                Category = LexicalFormAuthoring.Normalize(intent.Msa.Category),
                ToCategory = intent.Msa.ToCategory is { } to ? LexicalFormAuthoring.Normalize(to) : null,
                InflectionClass = intent.Msa.InflectionClass is { } cls ? LexicalFormAuthoring.Normalize(cls) : null,
                Slots = LexicalFormAuthoring.Normalize(intent.Msa.Slots),
                InflFeats = intent.Msa.InflFeats?.Select(choice => new InflectionFeatureChoice(
                    LexicalFormAuthoring.Normalize(choice.Feature), LexicalFormAuthoring.Normalize(choice.Value))).ToArray(),
                FromPartsOfSpeech = LexicalFormAuthoring.Normalize(intent.Msa.FromPartsOfSpeech),
            },
        };
        if (withMsa) RequireMsaShape(intent.Msa, ConstructName);
        LexicalSenseText[] senses = !withSense ? [] : new[] { new LexicalSenseText(intent.Gloss, intent.Definition) }
            .Concat(intent.MoreSenses ?? [])
            .Select(sense => new LexicalSenseText(
                LexicalFormAuthoring.RequireText(sense.Gloss, "gloss", ConstructName),
                sense.Definition is null ? null : LexicalFormAuthoring.RequireText(sense.Definition, "definition", ConstructName)))
            .ToArray();
        if (formPayload is null)
            LexicalFormAuthoring.RequireWritingSystem(cache, intent.FormWritingSystem, vernacular: true, ConstructName);
        if (withSense)
            LexicalFormAuthoring.RequireWritingSystem(cache, intent.AnalysisWritingSystem, vernacular: false, ConstructName);

        var morphType = LexicalFormAuthoring.Resolve<IMoMorphType>(cache, intent.MorphType, ConstructName);
        var formClass = MoFormConcreteClassSelection.ClassFor(morphType, ConstructName);
        var form = formPayload is null ? LexicalFormAuthoring.RequireFormText(intent.Form, formClass, ConstructName) : "";
        var msa = intent.Msa;
        if (withMsa && (formClass == MoFormConcreteClass.StemAllomorph) != (msa.Kind == LexicalEntryMsaKind.Stem))
            throw new InvalidOperationException(
                $"'{ConstructName}': morph type '{morphType.Name.BestAnalysisAlternative.Text}' needs " +
                (formClass == MoFormConcreteClass.StemAllomorph ? "a stem msa." : "an affix msa, not a stem msa."));
        if (intent.InflectionClasses is not null && formClass != MoFormConcreteClass.AffixAllomorph)
            throw new InvalidOperationException($"'{ConstructName}': only an affix form takes 'inflectionClasses'.");
        if (intent.InflectionClasses is not null && msa.Kind == LexicalEntryMsaKind.Derivational)
            throw new InvalidOperationException(LexicalFormAuthoring.DerivationalClassesRefusal(ConstructName));
        if (withMsa && msa.FromPartsOfSpeech is not null && !CliticAttachmentEdit.IsCliticMorphType(morphType.Guid))
            throw new CliticAttachmentRefusal(RefusalCodes.CliticAttachmentNotClitic,
                $"'{ConstructName}': 'fromPartsOfSpeech' applies only to a proclitic, enclitic or clitic entry, not morph type '{morphType.Name.BestAnalysisAlternative.Text}'.",
                ("morphType", CanonicalId.FromGuid(morphType.Guid).Value));
        var category = withMsa ? RequireMsaReferences(cache, msa, ConstructName) : null!;
        (IReadOnlyList<CanonicalId> Components, CanonicalId Type, CanonicalId Primary)? link =
            intent.ComplexForm is { } complexForm ? ResolveLink(cache, complexForm, morphType) : null;
        if (withMsa && withSense && formPayload is null) DuplicateEntryGuard.Require(cache, intent, ids?.Entry.ToGuid());
        var slots = msa.Slots ?? [];
        IReadOnlyList<CanonicalId> environments = intent.Environments is null ? []
            : LexicalFormAuthoring.RequireEnvironments(cache, intent.Environments, ConstructName);
        IReadOnlyList<CanonicalId> restrictedClasses = intent.InflectionClasses is null ? []
            : LexicalFormAuthoring.RequireInflectionClasses(cache, intent.InflectionClasses, [category], ConstructName);

        var source = mintId ?? (() => CanonicalId.Mint());
        CanonicalId Mint() => LexicalFormAuthoring.Normalize(source());
        var operations = new List<OperationEnvelope>();
        var entryId = ids is null ? Mint() : LexicalFormAuthoring.Normalize(ids.Entry);
        var createEntry = Add(LexDbEntriesOperationKinds.Create, CanonicalId.FromGuid(cache.LangProject.LexDbOA.Guid),
            new { }, entityId: entryId);
        var afterEntry = new[] { new OperationDependency(createEntry) };
        var formId = ids is null ? Mint() : LexicalFormAuthoring.Normalize(ids.Form);
        var createForm = Add(LexEntryLexemeFormOperationKinds.CreateLexemeForm, entryId,
            formPayload ?? new { morphType = intent.MorphType.Value, ws = intent.FormWritingSystem, text = form },
            entityId: formId, dependsOn: afterEntry);
        foreach (var (kind, member) in LexicalFormAuthoring.Links(formClass, environments, restrictedClasses))
            Add(kind, formId, new { member = member.Value }, dependsOn: [new OperationDependency(createForm)]);

        var msaId = ids?.Msa is { } given ? LexicalFormAuthoring.Normalize(given) : Mint();
        var createMsa = default(CanonicalId);
        if (withMsa)
        {
            createMsa = Add(LexEntryMorphoSyntaxAnalysesOperationKinds.Create, entryId,
                new { @class = MsaClass(msa.Kind) }, entityId: msaId, dependsOn: afterEntry);
            var afterMsa = new[] { new OperationDependency(createMsa) };
            foreach (var (kind, after) in MsaFieldWrites(msa, slots))
                Add(kind, msaId, after, dependsOn: afterMsa);
            if (msa.InflFeats is { Count: > 0 } choices)
            {
                var structure = Mint();
                var createKind = msa.Kind == LexicalEntryMsaKind.Stem
                    ? MoStemMsaMsFeaturesOperationKinds.CreateMsFeatures
                    : MoInflAffMsaInflFeatsOperationKinds.CreateInflFeats;
                var createStructure = Add(createKind, msaId, new { },
                    entityId: structure, dependsOn: afterMsa);
                foreach (var choice in choices.OrderBy(item => item.Feature.Value, StringComparer.Ordinal))
                {
                    var spec = Mint();
                    var createSpec = Add(FsFeatStrucFeatureSpecsOperationKinds.CreateFeatureSpecs, structure, new { },
                        entityId: spec, dependsOn: [new OperationDependency(createStructure)]);
                    Add(FsFeatureSpecificationFeatureOperationKinds.SetFeature, spec, new { @ref = choice.Feature.Value },
                        dependsOn: [new OperationDependency(createSpec)]);
                    Add(FsClosedValueValueOperationKinds.SetValue, spec, new { @ref = choice.Value.Value },
                        dependsOn: [new OperationDependency(createSpec)]);
                }
            }
        }

        if (intent.Abstract)
            Add(MoFormIsAbstractOperationKinds.SetIsAbstract, formId, new { value = true },
                dependsOn: [new OperationDependency(createForm)]);

        if (!withSense) return operations;
        CanonicalId? previous = null;
        foreach (var sense in senses)
        {
            var senseId = previous is null && ids?.Sense is { } givenSense ? LexicalFormAuthoring.Normalize(givenSense) : Mint();
            var createSense = Add(LexEntrySensesOperationKinds.Create, entryId, new { }, entityId: senseId,
                dependsOn: afterEntry, placement: previous is { } before ? new Placement(before, null) : null);
            previous = senseId;
            var afterSense = new[] { new OperationDependency(createSense) };
            Add(LexicalSenseOperationKinds.SetGloss, senseId, new { ws = intent.AnalysisWritingSystem, text = sense.Gloss },
                dependsOn: afterSense);
            if (sense.Definition is not null)
                Add(LexSenseDefinitionOperationKinds.SetDefinition, senseId,
                    new { ws = intent.AnalysisWritingSystem, text = sense.Definition }, dependsOn: afterSense);
            Add(LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis, senseId, new { @ref = msaId.Value },
                dependsOn: [new OperationDependency(createSense), new OperationDependency(createMsa)]);
        }
        if (link is { } complex)
            operations.Add(ComplexFormRefComposer.Build(cache,
                new ComplexFormRefIntent(entryId, complex.Components, [complex.Type], [complex.Primary]),
                Mint(), Mint(), createEntry));
        return operations;

        CanonicalId Add(string kind, CanonicalId target, object after, CanonicalId? entityId = null,
            IReadOnlyList<OperationDependency>? dependsOn = null, Placement? placement = null)
        {
            var operationId = Mint();
            operations.Add(new OperationEnvelope(operationId, kind, entityId: entityId, target: target, placement: placement,
                after: JsonSerializer.SerializeToElement(after), dependsOn: dependsOn, rationale: Rationale));
            return operationId;
        }
    }


    // The components, type and primary of a complex form, each checked against the project.
    private static (IReadOnlyList<CanonicalId> Components, CanonicalId Type, CanonicalId Primary) ResolveLink(
        LcmCache cache, LexicalComplexForm complexForm, IMoMorphType morphType)
    {
        if (morphType.Guid == MoMorphTypeTags.kguidMorphRoot || morphType.Guid == MoMorphTypeTags.kguidMorphBoundRoot)
            throw new InvalidOperationException(
                $"'{ConstructName}': a complex form is not a root; use the morph type stem, or bound stem.");
        var components = complexForm.Components.Select(LexicalFormAuthoring.Normalize).ToArray();
        var objects = cache.ServiceLocator.ObjectRepository;
        var entries = components.Select(id =>
        {
            objects.TryGetObject(id.ToGuid(), out ICmObject? found);
            var owner = found is ILexSense sense ? sense.Entry : found as ILexEntry;
            return owner ?? throw VariantLinkSafety.Refuse(RefusalCodes.VariantInvalidComponent,
                $"'{ConstructName}': component '{id.Value}' must be an entry or sense.");
        }).ToArray();
        CanonicalId primary;
        if (complexForm.Primary is { } named)
        {
            primary = LexicalFormAuthoring.Normalize(named);
            if (!components.Any(item => item.ToGuid() == primary.ToGuid()))
                throw VariantLinkSafety.Refuse(RefusalCodes.VariantInvalidComponent,
                    $"'{ConstructName}': 'primary' must be one of the components.");
        }
        else
        {
            var stems = components.Where((_, at) => entries[at].LexemeFormOA?.MorphTypeRA is { IsAffixType: false }).ToArray();
            primary = stems.Length == 1 ? stems[0] : throw VariantLinkSafety.Refuse(RefusalCodes.VariantInvalidComponent,
                $"'{ConstructName}': {stems.Length} of the components are stems, so name the one the word is listed " +
                "under in 'primary'.");
        }
        return (components, ComplexFormType(cache, complexForm.ComplexFormType), primary);
    }

    private static CanonicalId ComplexFormType(LcmCache cache, string? named)
    {
        var types = cache.LangProject.LexDbOA.ComplexEntryTypesOA?.ReallyReallyAllPossibilities.OfType<ILexEntryType>()
            .ToArray() ?? [];
        var id = default(CanonicalId);
        var byId = named is not null && CanonicalId.TryParse(named, out id);
        var found = types.Where(type => named is null ? type.Guid == LexEntryTypeTags.kguidLexTypDerivation
            : byId ? type.Guid == id.ToGuid()
            : new[] { type.Name.BestAnalysisAlternative.Text, type.Abbreviation.BestAnalysisAlternative.Text }
                .Contains(named, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (found.Length == 1) return CanonicalId.FromGuid(found[0].Guid);
        throw VariantLinkSafety.Refuse(RefusalCodes.VariantInvalidType,
            $"'{ConstructName}': {found.Length} complex form types match '{named ?? "Derivation"}'; give 'complexFormType' " +
            "as one of " + string.Join(", ", types.Select(type =>
                $"'{type.Name.BestAnalysisAlternative.Text}' ({CanonicalId.FromGuid(type.Guid).Value})")) + ".");
    }

    /// <summary>
    /// Checks the categories, slots and stem class a grammatical info names exist and fit each other, and returns the
    /// category it is about.
    /// </summary>
    internal static IPartOfSpeech RequireMsaReferences(LcmCache cache, LexicalEntryMsa msa, string construct)
    {
        var category = LexicalFormAuthoring.Resolve<IPartOfSpeech>(cache, msa.Category, construct);
        if (msa.ToCategory is { } toCategory) LexicalFormAuthoring.Resolve<IPartOfSpeech>(cache, toCategory, construct);
        var slots = msa.Slots ?? [];
        if (slots.Select(id => id.ToGuid()).Distinct().Count() != slots.Count)
            throw new InvalidOperationException($"'{construct}': slots must not repeat.");
        foreach (var slotId in slots)
        {
            var slot = LexicalFormAuthoring.Resolve<IMoInflAffixSlot>(cache, slotId, construct);
            if (!LexicalFormAuthoring.SlotServesCategory(slot.Owner as IPartOfSpeech, category))
                throw new InvalidOperationException(
                    $"'{construct}': slot '{slotId.Value}' does not belong to the category or one of its ancestors or subcategories." +
                    LexicalFormAuthoring.UnrelatedSlotAdvice);
        }
        if (msa.InflectionClass is { } classId)
        {
            var inflectionClass = LexicalFormAuthoring.Resolve<IMoInflClass>(cache, classId, construct);
            if (!LexicalFormAuthoring.InCategoryOrAncestor(LexicalFormAuthoring.OwningCategory(inflectionClass), category))
                throw new InvalidOperationException(
                    $"'{construct}': inflection class '{classId.Value}' does not belong to the category.");
        }
        if (msa.InflFeats is { } inflFeats)
        {
            var seen = new HashSet<Guid>();
            foreach (var choice in inflFeats)
            {
                var feature = InflectionReferences.Feature(cache, choice.Feature, construct);
                InflectionReferences.Value(cache, feature, choice.Value, construct);
                if (!seen.Add(feature.Guid))
                    throw new InvalidOperationException(
                        $"'{construct}': 'inflFeats' names feature '{choice.Feature.Value}' more than once.");
            }
        }
        if (msa.ExceptionFeatures is { } features)
        {
            if (features.Select(id => id.ToGuid()).Distinct().Count() != features.Count)
                throw new InvalidOperationException($"'{construct}': 'exceptionFeatures' must not repeat an identity.");
            var allowed = cache.LangProject.MorphologicalDataOA?.ProdRestrictOA?.ReallyReallyAllPossibilities
                .Select(item => item.Guid).ToHashSet() ?? [];
            foreach (var featureId in features.Where(id => !allowed.Contains(id.ToGuid())))
                throw new InvalidOperationException(
                    $"'{construct}': '{featureId.Value}' is not one of the project's exception features.");
        }
        if (msa.FromPartsOfSpeech is { } hostCategories)
        {
            if (hostCategories.Count == 0)
                throw new InvalidOperationException($"'{construct}': 'fromPartsOfSpeech' must name at least one identity when present.");
            if (hostCategories.Select(id => id.ToGuid()).Distinct().Count() != hostCategories.Count)
                throw new InvalidOperationException($"'{construct}': 'fromPartsOfSpeech' must not repeat an identity.");
            var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
            foreach (var hostId in hostCategories)
                if (!repository.IsValidObjectId(hostId.ToGuid()) || repository.GetObject(hostId.ToGuid()) is not IPartOfSpeech)
                    throw new CliticAttachmentRefusal(RefusalCodes.CliticAttachmentInvalidCategory,
                        $"'{construct}': 'fromPartsOfSpeech' category '{hostId.Value}' must be a part of speech in this project.",
                        ("category", hostId.Value));
        }
        return category;
    }

    /// <summary>The field writes, in order, that fill a freshly created grammatical info of <paramref name="msa"/>'s kind.</summary>
    internal static IEnumerable<(string Kind, object After)> MsaFieldWrites(LexicalEntryMsa msa,
        IReadOnlyList<CanonicalId> slots)
    {
        switch (msa.Kind)
        {
            case LexicalEntryMsaKind.Stem:
                yield return (MoStemMsaPartOfSpeechOperationKinds.SetPartOfSpeech, new { @ref = msa.Category.Value });
                if (msa.InflectionClass is { } inflectionClass)
                    yield return (MoStemMsaInflectionClassOperationKinds.SetInflectionClass,
                        new { @ref = inflectionClass.Value });
                foreach (var feature in (msa.ExceptionFeatures ?? []).OrderBy(id => id.Value, StringComparer.Ordinal))
                    yield return (MoStemMsaProdRestrictOperationKinds.AddRefProdRestrict, new { member = feature.Value });
                foreach (var host in (msa.FromPartsOfSpeech ?? []).OrderBy(id => id.Value, StringComparer.Ordinal))
                    yield return (MoStemMsaFromPartsOfSpeechOperationKinds.AddRefFromPartsOfSpeech, new { member = host.Value });
                break;
            case LexicalEntryMsaKind.Inflectional:
                yield return (MoInflAffMsaPartOfSpeechOperationKinds.SetPartOfSpeech, new { @ref = msa.Category.Value });
                foreach (var slot in slots.OrderBy(id => id.Value, StringComparer.Ordinal))
                    yield return (MoInflAffMsaSlotsOperationKinds.AddRefSlots, new { member = slot.Value });
                break;
            case LexicalEntryMsaKind.Derivational:
                yield return (MoDerivAffMsaFromPartOfSpeechOperationKinds.SetFromPartOfSpeech,
                    new { @ref = msa.Category.Value });
                yield return (MoDerivAffMsaToPartOfSpeechOperationKinds.SetToPartOfSpeech,
                    new { @ref = msa.ToCategory!.Value.Value });
                break;
            case LexicalEntryMsaKind.Unclassified:
                yield return (MoUnclassifiedAffixMsaPartOfSpeechOperationKinds.SetPartOfSpeech,
                    new { @ref = msa.Category.Value });
                break;
        }
    }

    internal static void RequireMsaShape(LexicalEntryMsa msa, string construct)
    {
        if (!Enum.IsDefined(msa.Kind))
            throw new InvalidOperationException($"'{construct}': unknown msa kind '{msa.Kind}'.");
        if (msa.ToCategory is not null && msa.Kind != LexicalEntryMsaKind.Derivational)
            throw new InvalidOperationException($"'{construct}': only a derivational msa takes 'toCategory'.");
        if (msa.Kind == LexicalEntryMsaKind.Derivational && msa.ToCategory is null)
            throw new InvalidOperationException($"'{construct}': a derivational msa needs 'toCategory'.");
        if (msa.Slots is not null && msa.Kind != LexicalEntryMsaKind.Inflectional)
            throw new InvalidOperationException($"'{construct}': only an inflectional msa takes 'slots'.");
        if (msa.InflectionClass is not null && msa.Kind != LexicalEntryMsaKind.Stem)
            throw new InvalidOperationException($"'{construct}': only a stem msa takes 'inflectionClass'.");
        if (msa.ExceptionFeatures is not null && msa.Kind != LexicalEntryMsaKind.Stem)
            throw new InvalidOperationException($"'{construct}': only a stem msa takes 'exceptionFeatures'.");
        if (msa.FromPartsOfSpeech is not null && msa.Kind != LexicalEntryMsaKind.Stem)
            throw new InvalidOperationException($"'{construct}': only a stem msa takes 'fromPartsOfSpeech'.");
        if (msa.InflFeats is not null && msa.Kind is not (LexicalEntryMsaKind.Inflectional or LexicalEntryMsaKind.Stem))
            throw new InvalidOperationException($"'{construct}': only a stem or inflectional msa takes 'inflFeats'.");
    }

    internal static string MsaClass(LexicalEntryMsaKind kind) => kind switch
    {
        LexicalEntryMsaKind.Stem => "MoStemMsa",
        LexicalEntryMsaKind.Inflectional => "MoInflAffMsa",
        LexicalEntryMsaKind.Derivational => "MoDerivAffMsa",
        LexicalEntryMsaKind.Unclassified => "MoUnclassifiedAffixMsa",
        _ => throw new InvalidOperationException($"unknown msa kind '{kind}'."),
    };
}
