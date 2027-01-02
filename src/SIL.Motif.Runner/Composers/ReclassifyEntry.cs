using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Typed refusal thrown by <see cref="ReclassifyEntryComposer"/>.</summary>
internal sealed class ReclassifyEntryRefusalException(
    string code,
    FailureReason reason,
    string message,
    IReadOnlyDictionary<string, string>? facts = null)
    : ProposalRefusalException(code, reason, message, facts ?? new Dictionary<string, string>());

/// <summary>
/// Reclassifies an existing lexical entry's stem analysis into another inflection class while optionally retiring
/// named alternate stem allomorphs and clearing stem-name uses on kept stem allomorphs, keeping the entry, sense,
/// and MSA identities intact.
/// </summary>
/// <param name="Entry">The lexical entry to reclassify.</param>
/// <param name="InflectionClass">The desired inflection class, or <see langword="null"/> to clear it.</param>
/// <param name="Msa">The target stem analysis; may be omitted when the entry has exactly one stem analysis.</param>
/// <param name="HasExpectedInflectionClass">Whether <paramref name="ExpectedInflectionClass"/> should be checked.</param>
/// <param name="ExpectedInflectionClass">The expected current inflection class when guarded; <see langword="null"/> asserts none.</param>
/// <param name="ClearFeatures">When true, deletes the target stem analysis's <c>MsFeatures</c> if present.</param>
/// <param name="RetireAllomorphs">Alternate stem allomorphs of the entry to remove.</param>
/// <param name="ClearStemNames">When true (default), clears <c>StemNameRA</c> on kept stem allomorphs of the entry.</param>
public sealed record ReclassifyEntryIntent(
    CanonicalId Entry,
    CanonicalId? InflectionClass,
    CanonicalId? Msa = null,
    bool HasExpectedInflectionClass = false,
    CanonicalId? ExpectedInflectionClass = null,
    bool ClearFeatures = false,
    IReadOnlyList<CanonicalId>? RetireAllomorphs = null,
    bool ClearStemNames = true);

/// <summary>Parses the closed JSON intent for <see cref="ReclassifyEntryComposer"/>.</summary>
public static class ReclassifyEntryIntentParser
{
    /// <summary>Reads the closed intent, rejecting unknown properties and malformed ids.</summary>
    public static ReclassifyEntryIntent Parse(JsonElement input)
    {
        SoundSystemIntentParsing.Object(input, "ReclassifyEntry",
            "entry", "msa", "expectedInflectionClass", "inflectionClass",
            "clearFeatures", "retireAllomorphs", "clearStemNames");
        var entry = LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Id(input, "entry"));
        var inflectionClass = RequiredNullableId(input, "inflectionClass");
        var msa = input.TryGetProperty("msa", out _)
            ? LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Id(input, "msa"))
            : (CanonicalId?)null;
        var hasExpected = input.TryGetProperty("expectedInflectionClass", out var expectedValue);
        var expected = hasExpected
            ? expectedValue.ValueKind == JsonValueKind.Null
                ? (CanonicalId?)null
                : LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Id(input, "expectedInflectionClass"))
            : null;
        var clearFeatures = OptionalBoolean(input, "clearFeatures", defaultValue: false);
        var retireAllomorphs = input.TryGetProperty("retireAllomorphs", out _)
            ? LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Ids(input, "retireAllomorphs", ordered: false))
            : null;
        var clearStemNames = OptionalBoolean(input, "clearStemNames", defaultValue: true);
        return new ReclassifyEntryIntent(
            entry, inflectionClass, msa, hasExpected, expected, clearFeatures, retireAllomorphs, clearStemNames);
    }

    private static CanonicalId? RequiredNullableId(JsonElement input, string field)
    {
        if (!input.TryGetProperty(field, out var value))
            throw new ContractParseException($"'{field}' is required and must be an identity or null.");
        return value.ValueKind == JsonValueKind.Null
            ? null
            : LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Id(input, field));
    }

    private static bool OptionalBoolean(JsonElement input, string field, bool defaultValue)
    {
        if (!input.TryGetProperty(field, out var value)) return defaultValue;
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ContractParseException($"'{field}' must be a boolean.");
        return value.GetBoolean();
    }
}

/// <summary>
/// Lowers a reclassification intent to existing stem-class, stem-name, feature-delete, and alternate-form-remove
/// operations without deleting or recreating the entry, its senses, or its stem analysis.
/// </summary>
public static class ReclassifyEntryComposer
{
    private const string ConstructName = "ReclassifyEntry";
    private const string Rationale = "Authored by the ReclassifyEntry composer: reclassifies the entry while preserving its identities.";

    /// <summary>Composes the reclassification operations without mutating the caller's project.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(
        LcmCache cache, ReclassifyEntryIntent intent, Func<CanonicalId>? mintId = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var plan = Plan(cache, intent);
        var mint = mintId ?? (() => CanonicalId.Mint());
        var operations = new List<OperationEnvelope>();
        var msaId = CanonicalId.FromGuid(plan.Msa.Guid);
        var entryId = CanonicalId.FromGuid(plan.Entry.Guid);

        if (plan.Msa.InflectionClassRA?.Guid != intent.InflectionClass?.ToGuid())
        {
            var kind = intent.InflectionClass is null
                ? MoStemMsaInflectionClassOperationKinds.ClearInflectionClass
                : MoStemMsaInflectionClassOperationKinds.SetInflectionClass;
            var after = intent.InflectionClass is { } clsId
                ? JsonSerializer.SerializeToElement(new { @ref = LexicalFormAuthoring.Normalize(clsId).Value })
                : JsonSerializer.SerializeToElement(new { });
            operations.Add(new OperationEnvelope(mint(), kind, target: msaId, after: after, rationale: Rationale));
        }

        if (intent.ClearFeatures && plan.Msa.MsFeaturesOA is not null)
        {
            operations.Add(new OperationEnvelope(
                mint(), MoStemMsaMsFeaturesOperationKinds.DeleteMsFeatures,
                target: msaId, after: JsonSerializer.SerializeToElement(new { }), rationale: Rationale));
        }

        foreach (var form in plan.StemNamesToClear)
        {
            operations.Add(new OperationEnvelope(
                mint(), MoStemAllomorphStemNameOperationKinds.ClearStemName,
                target: CanonicalId.FromGuid(form.Guid),
                after: JsonSerializer.SerializeToElement(new { }),
                rationale: Rationale));
        }

        foreach (var form in plan.AllomorphsToRetire)
        {
            var formId = CanonicalId.FromGuid(form.Guid);
            operations.Add(new OperationEnvelope(
                mint(), AlternateFormRemoveOperationKinds.Remove,
                target: entryId,
                after: JsonSerializer.SerializeToElement(new { form = formId.Value }),
                rationale: Rationale));
        }

        return operations;
    }

    /// <summary>Reports kept alternate stem allomorphs whose stem-name clear leaves them unconditioned.</summary>
    public static IReadOnlyList<ComposedRelatedObject> ReadWarnings(LcmCache cache, ReclassifyEntryIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var plan = Plan(cache, intent);
        var warnings = new List<ComposedRelatedObject>();
        var retired = plan.AllomorphsToRetire.Select(form => form.Guid).ToHashSet();
        foreach (var form in plan.StemNamesToClear)
        {
            if (plan.Entry.LexemeFormOA?.Guid == form.Guid || retired.Contains(form.Guid)) continue;
            if (form.PhoneEnvRC.Count > 0) continue;
            var formId = CanonicalId.FromGuid(form.Guid).Value;
            warnings.Add(new ComposedRelatedObject(
                "unrestricted-alternate-form",
                formId,
                $"Clearing the stem name on kept alternate form {AlternateFormRemoval.Describe(form)} leaves it " +
                "with no stem name and no phonological environment; retire it in 'retireAllomorphs' if it is no longer needed."));
        }
        return warnings;
    }

    private sealed record ReclassifyPlan(
        ILexEntry Entry,
        IMoStemMsa Msa,
        IReadOnlyList<IMoStemAllomorph> StemNamesToClear,
        IReadOnlyList<IMoStemAllomorph> AllomorphsToRetire);

    private static ReclassifyPlan Plan(LcmCache cache, ReclassifyEntryIntent intent)
    {
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var entryId = LexicalFormAuthoring.Normalize(intent.Entry);
        if (!repository.TryGetObject(entryId.ToGuid(), out var entryObject) || entryObject is not ILexEntry entry)
            throw new ReclassifyEntryRefusalException(
                RefusalCodes.ReclassifyEntryInvalidEntry, FailureReason.Refused,
                $"'{ConstructName}': '{entryId.Value}' is not a lexical entry in this project.",
                new Dictionary<string, string> { ["entry"] = entryId.Value });

        var msa = ResolveMsa(repository, entry, entryId, intent.Msa);
        var category = msa.PartOfSpeechRA
            ?? throw new ReclassifyEntryRefusalException(
                RefusalCodes.ReclassifyEntryMissingPartOfSpeech, FailureReason.Refused,
                $"'{ConstructName}': stem analysis '{CanonicalId.FromGuid(msa.Guid).Value}' has no part of speech.",
                new Dictionary<string, string> { ["msa"] = CanonicalId.FromGuid(msa.Guid).Value });

        if (intent.HasExpectedInflectionClass &&
            msa.InflectionClassRA?.Guid != intent.ExpectedInflectionClass?.ToGuid())
        {
            var actual = msa.InflectionClassRA is { } existing ? CanonicalId.FromGuid(existing.Guid).Value : "null";
            var expected = intent.ExpectedInflectionClass is { } exp ? LexicalFormAuthoring.Normalize(exp).Value : "null";
            throw new ReclassifyEntryRefusalException(
                RefusalCodes.ReclassifyEntryInflectionClassMismatch, FailureReason.Refused,
                $"'{ConstructName}': stem analysis '{CanonicalId.FromGuid(msa.Guid).Value}' has inflection class '{actual}', not expected '{expected}'.",
                new Dictionary<string, string> { ["msa"] = CanonicalId.FromGuid(msa.Guid).Value, ["actual"] = actual, ["expected"] = expected });
        }

        if (intent.InflectionClass is { } desired)
        {
            var clsId = LexicalFormAuthoring.Normalize(desired);
            if (!repository.TryGetObject(clsId.ToGuid(), out var clsObject) || clsObject is not IMoInflClass cls)
                throw new ReclassifyEntryRefusalException(
                    RefusalCodes.ReclassifyEntryInvalidInflectionClass, FailureReason.Refused,
                    $"'{ConstructName}': '{clsId.Value}' is not an inflection class in this project.",
                    new Dictionary<string, string> { ["inflectionClass"] = clsId.Value });
            if (!LexicalFormAuthoring.InCategoryOrAncestor(InflectionAuthoring.OwningCategory(cls), category))
                throw new ReclassifyEntryRefusalException(
                    RefusalCodes.ReclassifyEntryInvalidInflectionClass, FailureReason.Refused,
                    $"'{ConstructName}': inflection class '{clsId.Value}' must belong to the analysis's part of speech or one of its ancestors.",
                    new Dictionary<string, string> { ["inflectionClass"] = clsId.Value });
        }

        var retired = ResolveRetireAllomorphs(entry, entryId, intent.RetireAllomorphs);
        var retiredGuids = retired.Select(form => form.Guid).ToHashSet();
        var stemNamesToClear = new List<IMoStemAllomorph>();
        if (intent.ClearStemNames)
        {
            if (entry.LexemeFormOA is IMoStemAllomorph lexeme && lexeme.StemNameRA is not null)
                stemNamesToClear.Add(lexeme);
            foreach (var alternate in entry.AlternateFormsOS.OfType<IMoStemAllomorph>()
                         .Where(form => !retiredGuids.Contains(form.Guid) && form.StemNameRA is not null)
                         .OrderBy(form => CanonicalId.FromGuid(form.Guid).Value, StringComparer.Ordinal))
            {
                stemNamesToClear.Add(alternate);
            }
        }

        return new ReclassifyPlan(entry, msa, stemNamesToClear, retired);
    }

    private static IMoStemMsa ResolveMsa(
        ICmObjectRepository repository, ILexEntry entry, CanonicalId entryId, CanonicalId? requested)
    {
        if (requested is { } msaIdRaw)
        {
            var msaId = LexicalFormAuthoring.Normalize(msaIdRaw);
            if (!repository.TryGetObject(msaId.ToGuid(), out var found) || found is not IMoStemMsa msa)
                throw new ReclassifyEntryRefusalException(
                    RefusalCodes.ReclassifyEntryInvalidMsa, FailureReason.Refused,
                    $"'{ConstructName}': '{msaId.Value}' is not a stem analysis in this project.",
                    new Dictionary<string, string> { ["entry"] = entryId.Value, ["msa"] = msaId.Value });
            if (msa.Owner?.Guid != entry.Guid)
                throw new ReclassifyEntryRefusalException(
                    RefusalCodes.ReclassifyEntryInvalidMsa, FailureReason.Refused,
                    $"'{ConstructName}': stem analysis '{msaId.Value}' does not belong to entry '{entryId.Value}'.",
                    new Dictionary<string, string> { ["entry"] = entryId.Value, ["msa"] = msaId.Value });
            return msa;
        }

        var stemMsas = entry.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().ToArray();
        if (stemMsas.Length == 0)
            throw new ReclassifyEntryRefusalException(
                RefusalCodes.ReclassifyEntryInvalidMsa, FailureReason.Refused,
                $"'{ConstructName}': entry '{entryId.Value}' has no stem analysis to reclassify.",
                new Dictionary<string, string> { ["entry"] = entryId.Value });
        if (stemMsas.Length > 1)
        {
            var candidates = string.Join(", ", stemMsas
                .Select(item => CanonicalId.FromGuid(item.Guid).Value)
                .OrderBy(id => id, StringComparer.Ordinal));
            throw new ReclassifyEntryRefusalException(
                RefusalCodes.ReclassifyEntryInvalidMsa, FailureReason.Refused,
                $"'{ConstructName}': entry '{entryId.Value}' has multiple stem analyses ({candidates}); pass 'msa' to pick one.",
                new Dictionary<string, string> { ["entry"] = entryId.Value });
        }
        return stemMsas[0];
    }

    private static IReadOnlyList<IMoStemAllomorph> ResolveRetireAllomorphs(
        ILexEntry entry, CanonicalId entryId, IReadOnlyList<CanonicalId>? requested)
    {
        if (requested is null || requested.Count == 0) return [];
        var seen = new HashSet<Guid>();
        var result = new List<IMoStemAllomorph>(requested.Count);
        foreach (var raw in requested.Select(LexicalFormAuthoring.Normalize)
                     .OrderBy(id => id.Value, StringComparer.Ordinal))
        {
            var formGuid = raw.ToGuid();
            if (!seen.Add(formGuid))
                throw new ReclassifyEntryRefusalException(
                    RefusalCodes.ReclassifyEntryUnknownAllomorph, FailureReason.Refused,
                    $"'{ConstructName}': duplicate allomorph id '{raw.Value}' in 'retireAllomorphs'.",
                    new Dictionary<string, string> { ["entry"] = entryId.Value, ["form"] = raw.Value });
            if (entry.LexemeFormOA?.Guid == formGuid)
                throw new ReclassifyEntryRefusalException(
                    RefusalCodes.ReclassifyEntryUnknownAllomorph, FailureReason.Refused,
                    $"'{ConstructName}': '{raw.Value}' is the entry's lexeme form and cannot be retired; clear its stem name with 'clearStemNames' instead.",
                    new Dictionary<string, string> { ["entry"] = entryId.Value, ["form"] = raw.Value });
            var alternate = entry.AlternateFormsOS.FirstOrDefault(item => item.Guid == formGuid);
            if (alternate is null)
                throw new ReclassifyEntryRefusalException(
                    RefusalCodes.ReclassifyEntryUnknownAllomorph, FailureReason.Refused,
                    $"'{ConstructName}': '{raw.Value}' is not an alternate form of entry '{entryId.Value}'.",
                    new Dictionary<string, string> { ["entry"] = entryId.Value, ["form"] = raw.Value });
            if (alternate is not IMoStemAllomorph stemAllomorph)
                throw new ReclassifyEntryRefusalException(
                    RefusalCodes.ReclassifyEntryUnknownAllomorph, FailureReason.Refused,
                    $"'{ConstructName}': '{raw.Value}' is a {alternate.ClassName}, not a stem allomorph.",
                    new Dictionary<string, string> { ["entry"] = entryId.Value, ["form"] = raw.Value });
            foreach (var referrer in stemAllomorph.ReferringObjects)
                throw new ReclassifyEntryRefusalException(
                    RefusalCodes.ReclassifyEntryAllomorphInUse, FailureReason.Refused,
                    $"'{ConstructName}': refuses alternate form {AlternateFormRemoval.Describe(stemAllomorph)} because " +
                    $"{SenseRemoval.Describe(referrer)} still refers to it; retarget or remove that reference first.",
                    new Dictionary<string, string> { ["entry"] = entryId.Value, ["form"] = raw.Value });
            result.Add(stemAllomorph);
        }
        return result;
    }
}
