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
/// Edits the name, abbreviation and description of one existing inflection class (<c>MoInflClass</c>) in place.
/// The class keeps its identity, parent, subclasses and every stem, affix and rule reference.
/// </summary>
/// <param name="Target">Canonical id of the inflection class (<c>MoInflClass</c>).</param>
/// <param name="WritingSystem">Writing system tag for <paramref name="ExpectedName"/> and any edited text fields.</param>
/// <param name="ExpectedName">The class's current name in <paramref name="WritingSystem"/>, guarding against stale edits.</param>
/// <param name="Name">New name, or null to keep the current name.</param>
/// <param name="Abbreviation">New abbreviation, empty string to clear it, or null to keep the current value.</param>
/// <param name="Description">New plain-text description, empty string to clear it, or null to keep the current value.</param>
public sealed record EditInflectionClassIntent(
    CanonicalId Target,
    string WritingSystem,
    string ExpectedName,
    string? Name = null,
    string? Abbreviation = null,
    string? Description = null);

/// <summary>Parses the closed JSON intent for editing one inflection class's text fields.</summary>
public static class EditInflectionClassIntentParser
{
    private const string ConstructName = "EditInflectionClass";

    /// <summary>Reads the target, writing system, expected name, and at least one of name, abbreviation or description.</summary>
    public static EditInflectionClassIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, ConstructName, "target", "ws", "expectedName", "name",
            "abbreviation", "description");
        var hasName = authored.TryGetProperty("name", out _);
        var hasAbbreviation = authored.TryGetProperty("abbreviation", out _);
        var hasDescription = authored.TryGetProperty("description", out _);
        if (!hasName && !hasAbbreviation && !hasDescription)
            throw new ContractParseException(
                $"'{ConstructName}': give at least one of 'name', 'abbreviation' or 'description'.");
        return new EditInflectionClassIntent(
            SoundSystemIntentParsing.Id(authored, "target"),
            SoundSystemIntentParsing.Text(authored, "ws"),
            SoundSystemIntentParsing.Text(authored, "expectedName"),
            hasName ? SoundSystemIntentParsing.Text(authored, "name") : null,
            hasAbbreviation ? SoundSystemIntentParsing.Text(authored, "abbreviation") : null,
            hasDescription ? SoundSystemIntentParsing.Text(authored, "description") : null);
    }
}

/// <summary>
/// Lowers one <see cref="EditInflectionClassIntent"/> into text edits on an existing <c>MoInflClass</c> while keeping
/// its identity, hierarchy and every reference to it unchanged.
/// </summary>
public static class EditInflectionClassComposer
{
    private const string ConstructName = "EditInflectionClass";
    private const string Rationale = "Authored by the EditInflectionClass composer.";

    /// <summary>Builds only the operations whose fields actually change, without mutating the caller's project.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(
        LcmCache cache, EditInflectionClassIntent intent, Func<CanonicalId>? mintId = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var (inflClass, category, ws, wsTag) = Resolve(cache, intent);
        var currentName = inflClass.Name.get_String(ws)?.Text ?? string.Empty;
        if (!Same(currentName, intent.ExpectedName))
            throw new InvalidOperationException(
                $"'{ConstructName}': inflection class '{intent.Target.Value}' is named '{currentName}' in '{wsTag}', " +
                $"not the expected '{intent.ExpectedName}'.");
        if (intent.Name is null && intent.Abbreviation is null && intent.Description is null)
            throw new InvalidOperationException(
                $"'{ConstructName}': give at least one of 'name', 'abbreviation' or 'description'.");

        var builder = new SoundSystemAuthoring.Builder(mintId, Rationale);
        if (intent.Name is { } rawName)
        {
            SoundSystemAuthoring.RequireName(rawName);
            var newName = rawName.Trim().Normalize(NormalizationForm.FormD);
            var clash = InflectionAuthoring.Classes(category).FirstOrDefault(existing =>
                existing.Guid != inflClass.Guid &&
                string.Equals(existing.Name.get_String(ws)?.Text?.Normalize(NormalizationForm.FormD), newName,
                    StringComparison.Ordinal));
            if (clash is not null)
                throw new InvalidOperationException(
                    $"'{ConstructName}': another inflection class in the same part of speech is already named '{rawName.Trim()}' " +
                    $"('{CanonicalId.FromGuid(clash.Guid).Value}').");
            if (!Same(currentName, newName))
                builder.Text(MoInflClassNameOperationKinds.SetName, intent.Target, cache, ws, newName);
        }

        if (intent.Abbreviation is { } rawAbbreviation)
        {
            var currentAbbreviation = inflClass.Abbreviation.get_String(ws)?.Text ?? string.Empty;
            var newAbbreviation = rawAbbreviation.Trim().Normalize(NormalizationForm.FormD);
            if (!Same(currentAbbreviation, newAbbreviation))
            {
                if (newAbbreviation.Length == 0)
                    builder.Add(MoInflClassAbbreviationOperationKinds.ClearAbbreviation, intent.Target,
                        new { ws = wsTag });
                else
                    builder.Text(MoInflClassAbbreviationOperationKinds.SetAbbreviation, intent.Target, cache, ws,
                        newAbbreviation);
            }
        }

        if (intent.Description is { } rawDescription)
        {
            var currentDescription = inflClass.Description.get_String(ws);
            var currentText = currentDescription?.Text ?? string.Empty;
            var trimmed = rawDescription.Trim();
            var newDescription = trimmed.Normalize(NormalizationForm.FormD);
            if (!Same(currentText, newDescription))
            {
                var runs = newDescription.Length == 0
                    ? Array.Empty<TextRun>()
                    : [new TextRun(trimmed, wsTag)];
                var payload = new TextRichStringPayload(
                    "MoInflClass.Description",
                    wsTag,
                    runs,
                    new TextRichStringExpected(currentText, TextRichStringHandler.Digest(currentDescription, cache)));
                builder.Add(TextRichStringOperationKinds.Set, intent.Target, payload.ToJson());
            }
        }

        return builder.Operations;
    }

    /// <summary>Returns the stems, affixes, categories and rules that reference the inflection class, which stay unchanged.</summary>
    public static IReadOnlyList<ComposedRelatedObject> ReadAffectedUsers(LcmCache cache, EditInflectionClassIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var (inflClass, _, _, _) = Resolve(cache, intent);
        return inflClass.ReferringObjects
            .Where(user => user.Guid != inflClass.Guid)
            .DistinctBy(user => user.Guid)
            .Select(user => new ComposedRelatedObject(
                user.ClassName,
                CanonicalId.FromGuid(user.Guid).Value,
                Describe(user)))
            .OrderBy(item => item.Kind, StringComparer.Ordinal)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToArray();
    }

    private static (IMoInflClass InflClass, IPartOfSpeech Category, int Ws, string WsTag) Resolve(
        LcmCache cache, EditInflectionClassIntent intent)
    {
        var ws = InflectionAuthoring.WritingSystem(cache, intent.WritingSystem);
        var inflClass = LexicalFormAuthoring.Resolve<IMoInflClass>(cache, intent.Target, ConstructName);
        var category = InflectionAuthoring.OwningCategory(inflClass)
            ?? throw new InvalidOperationException($"'{ConstructName}': '{intent.Target.Value}' has no owning part of speech.");
        if (!cache.LangProject.PartsOfSpeechOA.ReallyReallyAllPossibilities.Contains(category))
            throw new InvalidOperationException($"'{ConstructName}': the class's owning category does not belong to this project.");
        return (inflClass, category, ws, cache.WritingSystemFactory.GetStrFromWs(ws));
    }

    private static bool Same(string left, string right) => string.Equals(
        left.Normalize(NormalizationForm.FormD), right.Normalize(NormalizationForm.FormD), StringComparison.Ordinal);

    private static string Describe(ICmObject user) => user switch
    {
        IMoMorphSynAnalysis msa when msa.Owner is ILexEntry entry => entry.HeadWord.Text,
        IPartOfSpeech pos => pos.Name.BestAnalysisAlternative.Text,
        _ => user.ShortName,
    };
}
