using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>
/// Advisory translation-readiness coverage for a checked Baseline. Never affects findings, exit codes,
/// or gates.
/// </summary>
public sealed record TranslationReadinessReport(
    InflectionFeatureReadiness InflectionFeatures,
    DerivationalTransitionReadiness DerivationalTransitions,
    StemReadiness Stems)
{
    /// <summary>Inflectional affixes and templates encoding person or number without an agreement role container.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgreementRoleAmbiguityReadiness? AgreementRoleAmbiguity { get; init; }
}

/// <summary>Coverage of inflection feature values and MSAs by CatalogSourceId or Leipzig tags.</summary>
public sealed record InflectionFeatureReadiness(
    int TotalFeatureValues,
    int MappedFeatureValues,
    int MappedByCatalogSourceId,
    int MappedByLeipzig,
    double? CoveragePercent,
    IReadOnlyList<UnmappedFeatureTag> TopUnmappedTags,
    int TotalInflectionalMsas,
    int InflectionalMsasWithGlossOrFeatures)
{
    /// <summary>Inflectional affix MSAs whose feature values or English gloss resolve via CatalogSourceId or Leipzig.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MappedInflectionalMsas { get; init; }

    /// <summary>Percentage of inflectional affix MSAs mapped via CatalogSourceId or Leipzig.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? InflectionalMsaCoveragePercent { get; init; }
}

/// <summary>One unmapped custom feature-value tag and how many feature values use it.</summary>
public sealed record UnmappedFeatureTag(string Tag, int Count);

/// <summary>Inflectional affixes and templates encoding person or number without an agreement container CatalogSourceId.</summary>
public sealed record AgreementRoleAmbiguityReadiness(
    int CheckedInflectionalMsas,
    int AmbiguousCount,
    int AmbiguousTemplateCount,
    IReadOnlyList<AgreementRoleAmbiguityGap> Flagged);

/// <summary>One <c>MoInflAffMsa</c> encoding person or number without a distinguishing agreement role container.</summary>
public sealed record AgreementRoleAmbiguityGap(
    string Id,
    string Label,
    IReadOnlyList<string> Features,
    IReadOnlyList<string> Templates);

/// <summary>Derivational affix MSAs checked for a From POS and an English sense gloss.</summary>
public sealed record DerivationalTransitionReadiness(
    int Total,
    int Complete,
    int MissingFromPos,
    int MissingEnglishGloss,
    IReadOnlyList<DerivationalTransitionGap> Flagged);

/// <summary>One <c>MoDerivAffMsa</c> missing its From part of speech or an English sense gloss.</summary>
public sealed record DerivationalTransitionGap(string Id, string Label, IReadOnlyList<string> Missing);

/// <summary>Coverage of stem entries by English gloss/definition and standard POS CatalogSourceId.</summary>
public sealed record StemReadiness(
    int Total,
    int MissingEnglishGlossOrDefinition,
    int MissingStandardPosCatalogSourceId,
    double? EnglishGlossCoveragePercent,
    double? PosCatalogSourceIdCoveragePercent);
