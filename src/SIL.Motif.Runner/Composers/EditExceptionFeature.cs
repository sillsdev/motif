using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Edits the name, abbreviation and description of one existing exception feature in the project's Exception Features
/// list. The feature's identity and every stem, affix and rule that uses it stay intact.
/// </summary>
/// <param name="Target">Canonical id of the exception feature (<c>CmPossibility</c> in <c>ProdRestrictOA</c>).</param>
/// <param name="WritingSystem">Writing system tag for <paramref name="ExpectedName"/> and any edited text fields.</param>
/// <param name="ExpectedName">The feature's current name in <paramref name="WritingSystem"/>, guarding against stale edits.</param>
/// <param name="Name">New name, or null to keep the current name.</param>
/// <param name="Abbreviation">New abbreviation, empty string to clear it, or null to keep the current value.</param>
/// <param name="Description">New plain-text description, empty string to clear it, or null to keep the current value.</param>
public sealed record EditExceptionFeatureIntent(
    CanonicalId Target,
    string WritingSystem,
    string ExpectedName,
    string? Name = null,
    string? Abbreviation = null,
    string? Description = null);

/// <summary>Parses the closed JSON intent for editing one exception feature's text fields.</summary>
public static class EditExceptionFeatureIntentParser
{
    private const string ConstructName = "EditExceptionFeature";

    /// <summary>Reads the target, writing system, expected name, and at least one of name, abbreviation or description.</summary>
    public static EditExceptionFeatureIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, ConstructName, "target", "ws", "expectedName", "name",
            "abbreviation", "description");
        var hasName = authored.TryGetProperty("name", out _);
        var hasAbbreviation = authored.TryGetProperty("abbreviation", out _);
        var hasDescription = authored.TryGetProperty("description", out _);
        if (!hasName && !hasAbbreviation && !hasDescription)
            throw new ContractParseException(
                $"'{ConstructName}': give at least one of 'name', 'abbreviation' or 'description'.");
        return new EditExceptionFeatureIntent(
            SoundSystemIntentParsing.Id(authored, "target"),
            SoundSystemIntentParsing.Text(authored, "ws"),
            SoundSystemIntentParsing.Text(authored, "expectedName"),
            hasName ? SoundSystemIntentParsing.Text(authored, "name") : null,
            hasAbbreviation ? SoundSystemIntentParsing.Text(authored, "abbreviation") : null,
            hasDescription ? SoundSystemIntentParsing.Text(authored, "description") : null);
    }
}

/// <summary>
/// Lowers one <see cref="EditExceptionFeatureIntent"/> into text edits on an existing exception feature while keeping
/// its identity and every reference to it unchanged.
/// </summary>
public static class EditExceptionFeatureComposer
{
    private const string ConstructName = "EditExceptionFeature";
    private const string Rationale = "Authored by the EditExceptionFeature composer.";

    /// <summary>Builds only the operations whose fields actually change, without mutating the caller's project.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(
        LcmCache cache, EditExceptionFeatureIntent intent, Func<CanonicalId>? mintId = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var (feature, list, ws, wsTag) = Resolve(cache, intent);
        var currentName = feature.Name.get_String(ws)?.Text ?? string.Empty;
        if (!Same(currentName, intent.ExpectedName))
            throw new InvalidOperationException(
                $"'{ConstructName}': exception feature '{intent.Target.Value}' is named '{currentName}' in '{wsTag}', " +
                $"not the expected '{intent.ExpectedName}'.");
        if (intent.Name is null && intent.Abbreviation is null && intent.Description is null)
            throw new InvalidOperationException(
                $"'{ConstructName}': give at least one of 'name', 'abbreviation' or 'description'.");

        var builder = new SoundSystemAuthoring.Builder(mintId, Rationale);
        if (intent.Name is { } rawName)
        {
            SoundSystemAuthoring.RequireName(rawName);
            var newName = rawName.Trim().Normalize(NormalizationForm.FormD);
            var clash = list.ReallyReallyAllPossibilities.FirstOrDefault(existing =>
                existing.Guid != feature.Guid &&
                string.Equals(existing.Name.get_String(ws)?.Text?.Normalize(NormalizationForm.FormD), newName,
                    StringComparison.Ordinal));
            if (clash is not null)
                throw new InvalidOperationException(
                    $"'{ConstructName}': another exception feature is already named '{rawName.Trim()}' " +
                    $"('{CanonicalId.FromGuid(clash.Guid).Value}').");
            if (!Same(currentName, newName))
                builder.Text(CmPossibilityNameOperationKinds.SetName, intent.Target, cache, ws, newName);
        }

        if (intent.Abbreviation is { } rawAbbreviation)
        {
            var currentAbbreviation = feature.Abbreviation.get_String(ws)?.Text ?? string.Empty;
            var newAbbreviation = rawAbbreviation.Trim().Normalize(NormalizationForm.FormD);
            if (!Same(currentAbbreviation, newAbbreviation))
            {
                if (newAbbreviation.Length == 0)
                    builder.Add(CmPossibilityAbbreviationOperationKinds.ClearAbbreviation, intent.Target,
                        new { ws = wsTag });
                else
                    builder.Text(CmPossibilityAbbreviationOperationKinds.SetAbbreviation, intent.Target, cache, ws,
                        newAbbreviation);
            }
        }

        if (intent.Description is { } rawDescription)
        {
            var currentDescription = feature.Description.get_String(ws);
            var currentText = currentDescription?.Text ?? string.Empty;
            var trimmed = rawDescription.Trim();
            var newDescription = trimmed.Normalize(NormalizationForm.FormD);
            if (!Same(currentText, newDescription))
            {
                var runs = newDescription.Length == 0
                    ? Array.Empty<TextRun>()
                    : [new TextRun(trimmed, wsTag)];
                var payload = new TextRichStringPayload(
                    "CmPossibility.Description",
                    wsTag,
                    runs,
                    new TextRichStringExpected(currentText, TextRichStringHandler.Digest(currentDescription, cache)));
                builder.Add(TextRichStringOperationKinds.Set, intent.Target, payload.ToJson());
            }
        }

        return builder.Operations;
    }

    /// <summary>Returns the stems, affixes and rules that reference the exception feature, which stay unchanged.</summary>
    public static IReadOnlyList<ComposedRelatedObject> ReadAffectedUsers(LcmCache cache, EditExceptionFeatureIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var (feature, _, _, _) = Resolve(cache, intent);
        return feature.ReferringObjects
            .Where(user => user.Guid != feature.Guid)
            .SelectMany(user => user is IPhPhonRuleFeat wrapper
                ? wrapper.ReferringObjects.Where(other => other.Guid != wrapper.Guid)
                : [user])
            .DistinctBy(user => user.Guid)
            .Select(user => new ComposedRelatedObject(
                user.ClassName,
                CanonicalId.FromGuid(user.Guid).Value,
                Describe(user)))
            .OrderBy(item => item.Kind, StringComparer.Ordinal)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToArray();
    }

    private static (ICmPossibility Feature, ICmPossibilityList List, int Ws, string WsTag) Resolve(
        LcmCache cache, EditExceptionFeatureIntent intent)
    {
        var ws = cache.WritingSystemFactory.GetWsFromStr(intent.WritingSystem);
        if (string.IsNullOrWhiteSpace(intent.WritingSystem) || ws == 0)
            throw new InvalidOperationException(
                $"'{ConstructName}': writing system tag '{intent.WritingSystem}' is not known to this project.");
        var list = cache.LangProject.MorphologicalDataOA?.ProdRestrictOA ??
            throw new InvalidOperationException(
                $"'{ConstructName}': the project has no Exception Features list.");
        var feature = LexicalFormAuthoring.Resolve<ICmPossibility>(cache, intent.Target, ConstructName);
        if (!list.ReallyReallyAllPossibilities.Any(item => item.Guid == feature.Guid))
            throw new InvalidOperationException(
                $"'{ConstructName}': '{intent.Target.Value}' is not one of the project's exception features.");
        return (feature, list, ws, cache.WritingSystemFactory.GetStrFromWs(ws));
    }

    private static bool Same(string left, string right) => string.Equals(
        left.Normalize(NormalizationForm.FormD), right.Normalize(NormalizationForm.FormD), StringComparison.Ordinal);

    private static string Describe(ICmObject user) => user switch
    {
        IMoStemMsa msa when msa.Owner is ILexEntry entry => entry.HeadWord.Text,
        IMoMorphSynAnalysis msa when msa.Owner is ILexEntry entry => entry.HeadWord.Text,
        IPhSegmentRule rule => rule.Name.BestAnalysisAlternative.Text,
        _ => user.ShortName,
    };
}
