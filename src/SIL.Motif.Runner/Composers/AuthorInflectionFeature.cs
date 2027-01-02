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

/// <summary>One named choice in a closed inflection feature.</summary>
public sealed record InflectionFeatureOption(string Name, string? Abbreviation = null, string? CatalogSourceId = null);

/// <summary>Authors a closed morphosyntactic feature and its explicit choices.</summary>
/// <param name="Categories">The existing parts of speech whose Inflectable Features gain the feature, as FieldWorks' chooser shows it.</param>
/// <param name="CatalogSourceId">The optional catalog source identifier to record on the new feature.</param>
public sealed record AuthorInflectionFeatureIntent(string Name, string WritingSystem,
    IReadOnlyList<InflectionFeatureOption> Values, string? Abbreviation = null,
    IReadOnlyList<CanonicalId>? Categories = null, string? CatalogSourceId = null);

/// <summary>Parses the closed feature input, including a nonempty list of named value objects.</summary>
public static class AuthorInflectionFeatureIntentParser
{
    public static AuthorInflectionFeatureIntent Parse(JsonElement input)
    {
        SoundSystemIntentParsing.Object(input, "AuthorInflectionFeature", "name", "ws", "values", "abbreviation", "categories", "catalogSourceId");
        if (!input.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Array)
            throw new ContractParseException("'AuthorInflectionFeature': 'values' must be an array of named choices.");
        var choices = values.EnumerateArray().Select(value =>
        {
            SoundSystemIntentParsing.Object(value, "inflection feature value", "name", "abbreviation", "catalogSourceId");
            return new InflectionFeatureOption(SoundSystemIntentParsing.Text(value, "name"),
                value.TryGetProperty("abbreviation", out _) ? SoundSystemIntentParsing.Text(value, "abbreviation") : null,
                value.TryGetProperty("catalogSourceId", out _) ? SoundSystemIntentParsing.Text(value, "catalogSourceId") : null);
        }).ToArray();
        return new(SoundSystemIntentParsing.Text(input, "name"), SoundSystemIntentParsing.Text(input, "ws"), choices,
            input.TryGetProperty("abbreviation", out _) ? SoundSystemIntentParsing.Text(input, "abbreviation") : null,
            AuthorLexicalEntryIntentParser.NonEmptyIds(input, "categories"),
            input.TryGetProperty("catalogSourceId", out _) ? SoundSystemIntentParsing.Text(input, "catalogSourceId") : null);
    }
}

/// <summary>Creates a feature in the morphosyntactic system without changing the caller's model.</summary>
public static class AuthorInflectionFeatureComposer
{
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, AuthorInflectionFeatureIntent intent,
        Func<CanonicalId>? mintId = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var name = InflectionAuthoring.Text(intent.Name, "name");
        var ws = InflectionAuthoring.WritingSystem(cache, intent.WritingSystem);
        var abbreviation = intent.Abbreviation is null ? null : InflectionAuthoring.Text(intent.Abbreviation, "abbreviation");
        if (intent.Values is not { Count: > 0 }) throw new InvalidOperationException("A closed feature needs at least one value.");
        var names = intent.Values.Select(value => InflectionAuthoring.Text(value.Name, "value name")).ToArray();
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length)
            throw new InvalidOperationException("Feature value names must be distinct after normalization.");
        var abbreviations = intent.Values.Select(value => value.Abbreviation is null ? null :
            InflectionAuthoring.Text(value.Abbreviation, "value abbreviation")).ToArray();
        var catalogSourceId = intent.CatalogSourceId is null ? null :
            SetCatalogSourceIdComposer.RequireValue(intent.CatalogSourceId, "AuthorInflectionFeature");
        var valueCatalogSourceIds = intent.Values.Select(value => value.CatalogSourceId is null ? null :
            SetCatalogSourceIdComposer.RequireValue(value.CatalogSourceId, "AuthorInflectionFeature")).ToArray();
        var categories = (LexicalFormAuthoring.Normalize(intent.Categories) ?? [])
            .Select(id => InflectionReferences.Category(cache, id, "AuthorInflectionFeature")).ToArray();
        var system = cache.LangProject.MsFeatureSystemOA ?? throw new InvalidOperationException("The project has no morphosyntactic feature system.");
        InflectionAuthoring.UniqueName(system.FeaturesOC, feature => feature.Name.get_String(ws)?.Text, name);
        var builder = new SoundSystemAuthoring.Builder(mintId, "Authored by the AuthorInflectionFeature composer.");
        var feature = builder.Create(FsFeatureSystemFeaturesOperationKinds.Create, CanonicalId.FromGuid(system.Guid),
            new { @class = "FsClosedFeature" });
        var createFeature = builder.Operations[0];
        foreach (var category in categories)
            builder.Add(PartOfSpeechInflectableFeatsOperationKinds.AddRefInflectableFeats, CanonicalId.FromGuid(category.Guid),
                new { member = feature.Value }, requires: [createFeature]);
        builder.Text(FsFeatDefnNameOperationKinds.SetName, feature, cache, ws, name);
        if (abbreviation is not null) builder.Text(FsFeatDefnAbbreviationOperationKinds.SetAbbreviation, feature, cache, ws, abbreviation);
        if (catalogSourceId is not null)
            builder.Add(CatalogSourceIdOperationKinds.Set, feature, new { value = catalogSourceId });
        for (var index = 0; index < names.Length; index++)
            AddValue(builder, cache, feature, ws, names[index], abbreviations[index], valueCatalogSourceIds[index]);
        return builder.Operations;
    }

    internal static void AddValue(SoundSystemAuthoring.Builder builder, LcmCache cache, CanonicalId feature, int ws,
        string name, string? abbreviation, string? catalogSourceId = null)
    {
        var value = builder.Create(FsClosedFeatureValuesOperationKinds.Create, feature);
        builder.Text(FsSymFeatValNameOperationKinds.SetName, value, cache, ws, name);
        if (abbreviation is not null)
            builder.Text(FsSymFeatValAbbreviationOperationKinds.SetAbbreviation, value, cache, ws, abbreviation);
        if (catalogSourceId is not null)
            builder.Add(CatalogSourceIdOperationKinds.Set, value, new { value = catalogSourceId });
    }
}

/// <summary>Adds one symbolic value to an existing closed inflection feature in the morphosyntactic feature system.</summary>
public sealed record AddInflectionFeatureValueIntent(
    CanonicalId Feature,
    InflectionFeatureOption Value,
    string? WritingSystem = null);

/// <summary>Parses the closed add-inflection-feature-value intent.</summary>
public static class AddInflectionFeatureValueIntentParser
{
    /// <summary>Reads the target feature id, the new value name, and the optional abbreviation, writing system, and catalog source id.</summary>
    public static AddInflectionFeatureValueIntent Parse(JsonElement input)
    {
        SoundSystemIntentParsing.Object(input, "AddInflectionFeatureValue", "feature", "name", "abbreviation", "ws", "catalogSourceId");
        return new(
            SoundSystemIntentParsing.Id(input, "feature"),
            new InflectionFeatureOption(
                SoundSystemIntentParsing.Text(input, "name"),
                input.TryGetProperty("abbreviation", out _) ? SoundSystemIntentParsing.Text(input, "abbreviation") : null,
                input.TryGetProperty("catalogSourceId", out _) ? SoundSystemIntentParsing.Text(input, "catalogSourceId") : null),
            input.TryGetProperty("ws", out _) ? SoundSystemIntentParsing.Text(input, "ws") : null);
    }
}

/// <summary>Adds a value to a closed morphosyntactic feature, refusing duplicates and non-morphosyntactic features.</summary>
public static class AddInflectionFeatureValueComposer
{
    private const string ConstructName = "AddInflectionFeatureValue";

    /// <summary>Lowers the add-value intent without mutating the caller's project.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, AddInflectionFeatureValueIntent intent,
        Func<CanonicalId>? mintId = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(intent.Value);
        var system = cache.LangProject.MsFeatureSystemOA ??
            throw new InvalidOperationException("The project has no morphosyntactic feature system.");
        var feature = InflectionReferences.Feature(cache, intent.Feature, ConstructName);
        if (feature.Owner?.Guid != system.Guid || !system.FeaturesOC.Contains(feature))
            throw new InflectionReferenceRefusal(
                RefusalCodes.InflectionUnknownFeature,
                ConstructName,
                "feature",
                intent.Feature.Value,
                $"'{intent.Feature.Value}' does not belong to the morphosyntactic feature system.");
        var ws = intent.WritingSystem is null
            ? cache.DefaultAnalWs
            : InflectionAuthoring.WritingSystem(cache, intent.WritingSystem);
        var name = InflectionAuthoring.Text(intent.Value.Name, "name");
        var abbreviation = intent.Value.Abbreviation is null
            ? null
            : InflectionAuthoring.Text(intent.Value.Abbreviation, "abbreviation");
        var catalogSourceId = intent.Value.CatalogSourceId is null
            ? null
            : SetCatalogSourceIdComposer.RequireValue(intent.Value.CatalogSourceId, ConstructName);
        InflectionAuthoring.UniqueName(feature.ValuesOC, value => value.Name.get_String(ws)?.Text, name);
        if (abbreviation is not null)
            InflectionAuthoring.UniqueName(feature.ValuesOC, value => value.Abbreviation.get_String(ws)?.Text, abbreviation);
        var builder = new SoundSystemAuthoring.Builder(mintId, "Authored by the AddInflectionFeatureValue composer.");
        AuthorInflectionFeatureComposer.AddValue(
            builder, cache, CanonicalId.FromGuid(feature.Guid), ws, name, abbreviation, catalogSourceId);
        return builder.Operations;
    }
}
