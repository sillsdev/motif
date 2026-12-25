using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Phonology;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>One further form of an existing entry, with the conditions under which it occurs.</summary>
/// <param name="Entry">The existing, or earlier-staged, dictionary entry that gains the form.</param>
/// <param name="Form">The written form, without affix hyphens.</param>
/// <param name="FormWritingSystem">The vernacular writing system tag of <paramref name="Form"/>.</param>
/// <param name="MorphType">The existing morph type; it must be the same kind (stem or affix) as the entry.</param>
/// <param name="Environments">The phonological environments the form occurs in; absent means any.</param>
/// <param name="InflectionClasses">
/// The classes this form attaches to for an inflectional MSA; a derivational MSA uses its MSA restriction.
/// </param>
/// <param name="Placement">
/// The neighbouring alternate forms that define the insertion gap. Left out, a restricted form goes just before the
/// first unrestricted alternate form and any other form goes after the last alternate form.
/// </param>
/// <param name="StemName">
/// For a stem form only, the existing stem name of the entry's stem category (or one above it) that restricts the
/// form to the word-forms the name's regions describe.
/// </param>
public sealed record AuthorAlternateFormIntent(
    CanonicalId Entry,
    string Form,
    string FormWritingSystem,
    CanonicalId MorphType,
    IReadOnlyList<CanonicalId>? Environments = null,
    IReadOnlyList<CanonicalId>? InflectionClasses = null,
    Placement? Placement = null,
    CanonicalId? StemName = null);

/// <summary>Parses the closed JSON intent for adding one alternate form to an entry.</summary>
public static class AuthorAlternateFormIntentParser
{
    private const string ConstructName = "AuthorAlternateForm";

    /// <summary>Reads the entry, form, writing system, morph type, conditions and placement.</summary>
    public static AuthorAlternateFormIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, ConstructName,
            "entry", "form", "formWs", "morphType", "environments", "inflectionClasses", "placement", "stemName");
        return new AuthorAlternateFormIntent(
            SoundSystemIntentParsing.Id(authored, "entry"),
            SoundSystemIntentParsing.Text(authored, "form"),
            SoundSystemIntentParsing.Text(authored, "formWs"),
            SoundSystemIntentParsing.Id(authored, "morphType"),
            AuthorLexicalEntryIntentParser.NonEmptyIds(authored, "environments"),
            AuthorLexicalEntryIntentParser.NonEmptyIds(authored, "inflectionClasses"),
            ParsePlacement(authored),
            authored.TryGetProperty("stemName", out _) ? SoundSystemIntentParsing.Id(authored, "stemName") : null);
    }

    internal static Placement? ParsePlacement(JsonElement authored, string constructName = ConstructName)
    {
        if (!authored.TryGetProperty("placement", out var value)) return null;
        SoundSystemIntentParsing.Object(value, constructName + ".placement", "after", "before");
        CanonicalId? after = value.TryGetProperty("after", out _) ? SoundSystemIntentParsing.Id(value, "after") : null;
        CanonicalId? before = value.TryGetProperty("before", out _) ? SoundSystemIntentParsing.Id(value, "before") : null;
        if (after is null && before is null)
            throw new ContractParseException($"'{constructName}': placement must name a neighbouring alternate form.");
        return new Placement(after, before);
    }
}

/// <summary>
/// Lowers one <see cref="AuthorAlternateFormIntent"/> into the operations that add an ordinary stem or affix
/// allomorph to an existing entry's ordered alternate forms and link its conditions. It adds no entry, sense
/// or grammatical info, never changes the incumbent lexeme form, and copies no restriction from it: each
/// form states its own environments and inflection classes.
/// </summary>
public static class AuthorAlternateFormComposer
{
    private const string ConstructName = "AuthorAlternateForm";
    private const string Rationale = "Authored by the AuthorAlternateForm composer.";

    /// <summary>Authors one alternate form without mutating the caller's project.</summary>
    /// <param name="cache">The project to resolve <paramref name="intent"/>'s references against.</param>
    /// <param name="intent">The authored form.</param>
    /// <param name="mintId">Overrides id minting; tests supply a deterministic source.</param>
    public static IReadOnlyList<OperationEnvelope> Build(
        LcmCache cache, AuthorAlternateFormIntent intent, Func<CanonicalId>? mintId = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        intent = intent with
        {
            Entry = LexicalFormAuthoring.Normalize(intent.Entry),
            MorphType = LexicalFormAuthoring.Normalize(intent.MorphType),
            InflectionClasses = LexicalFormAuthoring.Normalize(intent.InflectionClasses),
            Environments = LexicalFormAuthoring.Normalize(intent.Environments),
            StemName = intent.StemName is { } name ? LexicalFormAuthoring.Normalize(name) : null,
            Placement = intent.Placement is { } gap ? new Placement(
                gap.After is { } left ? LexicalFormAuthoring.Normalize(left) : null,
                gap.Before is { } right ? LexicalFormAuthoring.Normalize(right) : null) : null,
        };
        LexicalFormAuthoring.RequireWritingSystem(cache, intent.FormWritingSystem, vernacular: true, ConstructName);

        var entry = LexicalFormAuthoring.Resolve<ILexEntry>(cache, intent.Entry, ConstructName);
        var morphType = LexicalFormAuthoring.Resolve<IMoMorphType>(cache, intent.MorphType, ConstructName);
        var formClass = MoFormConcreteClassSelection.ClassFor(morphType, ConstructName);
        var text = LexicalFormAuthoring.RequireFormText(intent.Form, formClass, ConstructName);
        LexicalFormAuthoring.RequireMatchingKind(entry, formClass, ConstructName);

        IReadOnlyList<CanonicalId> environments = intent.Environments is null ? []
            : LexicalFormAuthoring.RequireEnvironments(cache, intent.Environments, ConstructName);
        IReadOnlyList<CanonicalId> classes = [];
        if (intent.InflectionClasses is { } requested)
        {
            if (formClass != MoFormConcreteClass.AffixAllomorph)
                throw new InvalidOperationException($"'{ConstructName}': only an affix form takes 'inflectionClasses'.");
            var inflectionalCategories = LexicalFormAuthoring.InflectionalAffixCategories(entry, ConstructName);
            classes = LexicalFormAuthoring.RequireInflectionClasses(cache, requested, inflectionalCategories, ConstructName);
        }

        if (intent.StemName is { } stemName)
        {
            if (formClass != MoFormConcreteClass.StemAllomorph)
                throw new InflectionReferenceRefusal(RefusalCodes.InflectionStemNameOnAffix, ConstructName, "stemName",
                    stemName.Value, "only a stem form takes 'stemName'; this form is an affix.");
            InflectionReferences.RequireStemNameFits(entry, InflectionReferences.StemName(cache, stemName, ConstructName),
                stemName, ConstructName);
        }

        // Any selection condition makes a form restricted, not only environments.
        var recognizer = AllomorphBlockWarnings.Recognizer(cache);
        var restricted = NewFormIsConditioned(cache, entry, formClass, environments, classes, intent.StemName, recognizer);
        if (intent.Placement is null) intent = intent with { Placement = DefaultPlacement(entry, restricted, recognizer) };
        var placement = ResolvePlacement(entry, intent.Placement);
        RequireOrderThatCanBeSelected(entry, placement, restricted, recognizer);

        var source = mintId ?? (() => CanonicalId.Mint());
        CanonicalId Mint() => LexicalFormAuthoring.Normalize(source());
        var operations = new List<OperationEnvelope>();
        var formId = Mint();
        var createId = Mint();
        operations.Add(new OperationEnvelope(createId, LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms,
            entityId: formId, target: intent.Entry, placement: placement,
            after: JsonSerializer.SerializeToElement(new
                { morphType = intent.MorphType.Value, ws = intent.FormWritingSystem, text }),
            rationale: Rationale));
        foreach (var (kind, member) in LexicalFormAuthoring.Links(formClass, environments, classes))
            operations.Add(new OperationEnvelope(Mint(), kind, target: formId,
                after: JsonSerializer.SerializeToElement(new { member = member.Value }),
                dependsOn: [new OperationDependency(createId)], rationale: Rationale));
        if (intent.StemName is { } chosen)
            operations.Add(new OperationEnvelope(Mint(), MoStemAllomorphStemNameOperationKinds.SetStemName, target: formId,
                after: JsonSerializer.SerializeToElement(new { @ref = chosen.Value }),
                dependsOn: [new OperationDependency(createId)], rationale: Rationale));
        return operations;
    }

    /// <summary>The gap for a form with no named neighbour.</summary>
    private static Placement? DefaultPlacement(ILexEntry entry, bool restricted, PhonEnvRecognizer? recognizer)
    {
        var forms = entry.AlternateFormsOS.ToList();
        if (forms.Count == 0) return null;
        var gap = restricted && forms.FindIndex(form => IsUnconditionedBlocker(form, entry, recognizer)) is var blocker and >= 0 ? blocker : forms.Count;
        return new Placement(
            gap > 0 ? CanonicalId.FromGuid(forms[gap - 1].Guid) : null,
            gap < forms.Count ? CanonicalId.FromGuid(forms[gap].Guid) : null);
    }

    internal static Placement? ResolvePlacement(ILexEntry entry, Placement? placement, string constructName = ConstructName)
    {
        var named = $" Entry '{CanonicalId.FromGuid(entry.Guid).Value}'.";
        var forms = entry.AlternateFormsOS.Select(form => form.Guid).ToArray();
        if (forms.Length == 0)
        {
            if (placement is not null)
                throw new InvalidOperationException($"'{constructName}': the first alternate form cannot name a neighbour." + named);
            return null;
        }
        if (placement is null)
            throw new InvalidOperationException(
                $"'{constructName}': an entry with alternate forms requires placement beside an existing one." + named);
        if (placement.After is null && placement.Before is null)
            throw new InvalidOperationException($"'{constructName}': placement must name a neighbouring alternate form." + named);
        var left = placement.After is { } after ? Array.IndexOf(forms, after.ToGuid()) : -1;
        var right = placement.Before is { } before ? Array.IndexOf(forms, before.ToGuid()) : forms.Length;
        if ((placement.After is not null && left < 0) || (placement.Before is not null && right < 0))
            throw new InvalidOperationException(PlacementRefusal(entry, placement, constructName, left, right) + named);
        if (placement.After is null) left = right - 1;
        else if (placement.Before is null) right = left + 1;
        if (right != left + 1)
            throw new InvalidOperationException(PlacementRefusal(entry, placement, constructName, left, right) + named);
        CanonicalId? derivedAfter = left >= 0 ? CanonicalId.FromGuid(forms[left]) : null;
        CanonicalId? derivedBefore = right < forms.Length ? CanonicalId.FromGuid(forms[right]) : null;
        return new Placement(derivedAfter, derivedBefore);
    }

    private static string PlacementRefusal(ILexEntry entry, Placement placement, string constructName, int left, int right)
    {
        var order = string.Join(", ", entry.AlternateFormsOS.Select(form =>
            $"'{FormText(form)}' ({CanonicalId.FromGuid(form.Guid).Value})"));
        var lexeme = entry.LexemeFormOA;
        foreach (var (word, anchor) in new[] { ("after", placement.After), ("before", placement.Before) })
        {
            if (anchor is not { } id) continue;
            if (lexeme is not null && lexeme.Guid == id.ToGuid())
                return $"'{constructName}': '{word}' names the lexeme form '{FormText(lexeme)}', which is not an alternate form " +
                    "and cannot be a neighbour; the alternate forms always come before it. To place the new form last, put it " +
                    "after the last alternate form. To make the new form win over the lexeme form's text, or to swap the two, " +
                    "see 'Swapping the lexeme form with an alternate form' in the compose-author-alternate-form help. " +
                    $"Alternate forms in order: {order}.";
            if (!entry.AlternateFormsOS.Any(form => form.Guid == id.ToGuid()))
                return $"'{constructName}': '{word}' names {id.Value}, which is not an alternate form of this entry. " +
                    $"Alternate forms in order: {order}.";
        }
        return $"'{constructName}': the 'after' and 'before' forms are not adjacent in the current order, so the new " +
            $"form has no place between them. Name one, or two adjacent forms. Alternate forms in order: {order}.";
    }

    // Selection order is pinned by AnOrderThatLetsAnUnrestrictedFormShadowARestrictedOneIsRefusedWithTheNextStep.
    private static void RequireOrderThatCanBeSelected(ILexEntry entry, Placement? placement, bool restricted, PhonEnvRecognizer? recognizer)
    {
        var forms = entry.AlternateFormsOS.ToList();
        var gap = placement is null ? 0
            : placement.After is { } after ? forms.FindIndex(form => form.Guid == after.ToGuid()) + 1
            : forms.FindIndex(form => form.Guid == placement.Before!.Value.ToGuid());
        var ahead = forms.Take(gap).ToList();
        var behind = forms.Skip(gap).ToList();
        if (entry.LexemeFormOA is { } lexeme) behind.Add(lexeme);
        if (restricted)
        {
            if (ahead.FirstOrDefault(form => IsUnconditionedBlocker(form, entry, recognizer)) is { } blocker)
                throw new InvalidOperationException(
                    $"'{ConstructName}': a restricted form placed after the unconditioned form '{FormText(blocker)}' would " +
                    "never be selected, because a form with no environments, positions, inflection classes, stem name or feature " +
                    "requirements applies to every word, so it always wins when it comes earlier in the order. Place it " +
                    $"before '{FormText(blocker)}'. The lexeme form is always the last candidate and is never a placement neighbour.");
        }
        else if (behind.FirstOrDefault(form => form is not IMoAffixProcess && HasEnvironments(form)) is { } shadowed)
        {
            throw new InvalidOperationException(
                $"'{ConstructName}': an unrestricted form placed before the restricted form '{FormText(shadowed)}' " +
                $"would stop it from ever being selected. Place it after '{FormText(shadowed)}', or give it environments." +
                (shadowed == entry.LexemeFormOA
                    ? " The lexeme form is always the last candidate and cannot be moved behind or in front of an alternate form; " +
                      "give the new form environments, or swap the two as the compose-author-alternate-form help describes."
                    : ""));
        }
    }

    // Reverse check: environments only, so it may pass a dead form but never blocks a valid one.
    private static bool HasEnvironments(IMoForm form) => form switch
    {
        IMoAffixAllomorph affix => affix.PhoneEnvRC.Count > 0,
        IMoStemAllomorph stem => stem.PhoneEnvRC.Count > 0,
        // A process is conditioned by its input pattern; only a bare remaining-stem input matches everything.
        IMoAffixProcess process => process.InputOS.Any(part => part is not IPhVariable),
        _ => false,
    };

    private static bool NewFormIsConditioned(LcmCache cache, ILexEntry entry, MoFormConcreteClass formClass,
        IReadOnlyList<CanonicalId> environments, IReadOnlyList<CanonicalId> classes, CanonicalId? stemName, PhonEnvRecognizer? recognizer)
    {
        var affix = formClass == MoFormConcreteClass.AffixAllomorph;
        var declared = environments.Select(id => LexicalFormAuthoring.Resolve<IPhEnvironment>(cache, id, ConstructName)).ToList();
        if (EnvironmentsCondition(declared, affix, recognizer)) return true;
        if (affix) return classes.Count > 0 && entry.MorphoSyntaxAnalysesOC.Any(msa => msa is IMoInflAffMsa);
        return stemName is not null || entry.AllAllomorphs.OfType<IMoStemAllomorph>().Any(HasStemName);
    }

    // An unreadable environment is dropped; an affix with one also gets a bare variant, so it is unconditioned.
    private static bool EnvironmentsCondition(IReadOnlyCollection<IPhEnvironment> declared, bool affix, PhonEnvRecognizer? recognizer)
    {
        var readable = declared.Count(item => recognizer is null || recognizer.Recognize(item.StringRepresentation?.Text ?? ""));
        return affix ? declared.Count > 0 && readable == declared.Count : readable > 0;
    }

    // A form HC never loads cannot shadow a later one, so only a loaded, unconditioned form blocks.
    private static bool IsUnconditionedBlocker(IMoForm form, ILexEntry entry, PhonEnvRecognizer? recognizer) =>
        IsLoadedByHermitCrab(form, entry, recognizer) && !IsConditioned(form, entry, recognizer);

    // HCLoader.IsValidRuleForm/IsValidLexEntryForm; no natural-class phoneme check, so it can under-refuse.
    private static bool IsLoadedByHermitCrab(IMoForm form, ILexEntry entry, PhonEnvRecognizer? recognizer)
    {
        if (form is IMoAffixProcess process) return process.InputOS.Count > 1 || process.OutputOS.Count > 1;
        var text = (form.Form.VernacularDefaultWritingSystem.Text ?? "").Replace("\u25cc", string.Empty);
        if (form.IsAbstract || text.Length == 0) return false;
        bool Valid(IPhEnvironment env) => recognizer is null || recognizer.Recognize(env.StringRepresentation?.Text ?? "");
        var type = form.MorphTypeRA?.Guid;
        if (type is null) return false;
        var affixEntry = entry.LexemeFormOA is IMoAffixAllomorph or IMoAffixProcess;
        if (!affixEntry && form is IMoStemAllomorph) return IsStemOrClitic(type.Value);
        if (type == MoMorphTypeTags.kguidMorphProclitic || type == MoMorphTypeTags.kguidMorphEnclitic) return true;
        if (form is not IMoAffixAllomorph affix) return false;
        if (type == MoMorphTypeTags.kguidMorphPrefix || type == MoMorphTypeTags.kguidMorphPrefixingInterfix
            || type == MoMorphTypeTags.kguidMorphSuffix || type == MoMorphTypeTags.kguidMorphSuffixingInterfix)
            return !(text.Contains('[') && !text.Contains("[...]")) || affix.PhoneEnvRC.Any(Valid);
        if (type == MoMorphTypeTags.kguidMorphInfix || type == MoMorphTypeTags.kguidMorphInfixingInterfix)
            return affix.PositionRS.Any(Valid);
        return false;
    }

    private static bool IsStemOrClitic(Guid type) => type == MoMorphTypeTags.kguidMorphRoot || type == MoMorphTypeTags.kguidMorphStem
        || type == MoMorphTypeTags.kguidMorphBoundRoot || type == MoMorphTypeTags.kguidMorphBoundStem
        || type == MoMorphTypeTags.kguidMorphPhrase || type == MoMorphTypeTags.kguidMorphProclitic
        || type == MoMorphTypeTags.kguidMorphEnclitic || type == MoMorphTypeTags.kguidMorphClitic
        || type == MoMorphTypeTags.kguidMorphParticle;

    // Selection conditions: environments, positions, inflection classes, stem name, MsEnvFeatures (see the PR).
    private static bool IsConditioned(IMoForm form, ILexEntry entry, PhonEnvRecognizer? recognizer) => form switch
    {
        IMoAffixAllomorph affix => EnvironmentsCondition([.. affix.PhoneEnvRC, .. affix.PositionRS], true, recognizer)
            || ClassesApply(entry, affix, affix.InflectionClassesRC.Count) || affix.MsEnvFeaturesOA is { IsEmpty: false },
        // A stem allomorph with a named sibling is the elsewhere form: HC excludes it from that name's regions.
        IMoStemAllomorph stem => EnvironmentsCondition([.. stem.PhoneEnvRC], entry.LexemeFormOA is IMoAffixAllomorph or IMoAffixProcess, recognizer)
            || HasStemName(stem) || entry.AllAllomorphs.OfType<IMoStemAllomorph>().Any(HasStemName),
        // A process is conditioned by its input pattern; only a bare remaining-stem input matches everything.
        IMoAffixProcess process => process.InputOS.Any(part => part is not IPhVariable) || ClassesApply(entry, process, process.InflectionClassesRC.Count),
        _ => false,
    };

    // HCLoader loads a stem name only when it has a non-empty region.
    private static bool HasStemName(IMoStemAllomorph stem) => stem.StemNameRA is { } name && name.RegionsOC.Any(region => !region.IsEmpty);

    // Classes bind only in an inflectional MSA's rule, and for a circumfix only on the prefix half.
    private static bool ClassesApply(ILexEntry entry, IMoForm form, int classCount) =>
        classCount > 0 && entry.MorphoSyntaxAnalysesOC.Any(msa => msa is IMoInflAffMsa)
        && !(form.MorphTypeRA?.Guid == MoMorphTypeTags.kguidMorphSuffix && entry.IsCircumfix() && entry.LexemeFormOA is IMoAffixAllomorph); // HCLoader.cs:1100

    private static string FormText(IMoForm form) => form.Form.BestVernacularAlternative.Text ?? "?";

    internal static IReadOnlyList<IPartOfSpeech> AffixCategories(ILexEntry entry)
    {
        var categories = new List<IPartOfSpeech>();
        foreach (var msa in entry.MorphoSyntaxAnalysesOC)
        {
            var category = msa switch
            {
                IMoInflAffMsa inflectional => inflectional.PartOfSpeechRA,
                IMoDerivAffMsa derivational => derivational.FromPartOfSpeechRA,
                IMoUnclassifiedAffixMsa unclassified => unclassified.PartOfSpeechRA,
                _ => null,
            };
            if (category is not null) categories.Add(category);
        }
        return categories;
    }
}
