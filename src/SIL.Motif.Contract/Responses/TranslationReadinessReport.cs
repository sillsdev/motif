using System.Collections.Generic;

namespace SIL.Motif.Contract.Responses;

/// <summary>
/// Advisory translation-readiness coverage for a checked Baseline. Never affects findings, exit codes,
/// or gates.
/// </summary>
public sealed record TranslationReadinessReport(
    InflectionFeatureReadiness InflectionFeatures,
    DerivationalTransitionReadiness DerivationalTransitions,
    StemReadiness Stems);

/// <summary>Coverage of inflection feature values and MSAs by CatalogSourceId or Leipzig tags.</summary>
public sealed record InflectionFeatureReadiness(
    int TotalFeatureValues,
    int MappedFeatureValues,
    int MappedByCatalogSourceId,
    int MappedByLeipzig,
    double? CoveragePercent,
    IReadOnlyList<UnmappedFeatureTag> TopUnmappedTags,
    int TotalInflectionalMsas,
    int InflectionalMsasWithGlossOrFeatures);

/// <summary>One unmapped custom feature-value tag and how many feature values use it.</summary>
public sealed record UnmappedFeatureTag(string Tag, int Count);

/// <summary>Derivational affix MSAs checked for From/To POS endpoints and an English sense gloss.</summary>
public sealed record DerivationalTransitionReadiness(
    int Total,
    int Complete,
    int MissingFromPos,
    int MissingToPos,
    int MissingEnglishGloss,
    IReadOnlyList<DerivationalTransitionGap> Flagged);

/// <summary>One <c>MoDerivAffMsa</c> missing part-of-speech endpoints or an English sense gloss.</summary>
public sealed record DerivationalTransitionGap(string Id, string Label, IReadOnlyList<string> Missing);

/// <summary>Coverage of stem entries by English gloss/definition and standard POS CatalogSourceId.</summary>
public sealed record StemReadiness(
    int Total,
    int MissingEnglishGlossOrDefinition,
    int MissingStandardPosCatalogSourceId,
    double? EnglishGlossCoveragePercent,
    double? PosCatalogSourceIdCoveragePercent);
