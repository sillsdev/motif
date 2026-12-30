using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;

namespace SIL.Motif.Runner.Composers;

/// <summary>A named top-level match: one phoneme, one natural class, one boundary marker, or the remaining stem sequence.</summary>
public sealed record AffixProcessInputPart(string Name, CanonicalId? Phoneme = null,
    CanonicalId? NaturalClass = null, bool Remaining = false, CanonicalId? BoundaryMarker = null);

/// <summary>
/// One realization step: copy a named input part, insert a nonempty phoneme sequence, insert one segment of a natural
/// class (<see cref="InsertClass"/>, FieldWorks' MoInsertNC), or copy a named non-remaining input part with the features
/// of a feature class overlaid (<see cref="Modify"/> with <see cref="ModifyFeatures"/>, MoModifyFromInput).
/// </summary>
public sealed record AffixProcessOutputStep(string? Copy = null, IReadOnlyList<CanonicalId>? Insert = null,
    CanonicalId? InsertClass = null, string? Modify = null, CanonicalId? ModifyFeatures = null);

/// <summary>One new affix entry with an ordered flat stem pattern and a realization that may omit (delete) leading input parts.</summary>
public sealed record AuthorAffixProcessIntent(CanonicalId MorphType, string Gloss, string AnalysisWritingSystem,
    LexicalEntryMsa Msa, IReadOnlyList<AffixProcessInputPart> Input, IReadOnlyList<AffixProcessOutputStep> Output,
    string? Definition = null, string? Form = null, string? FormWritingSystem = null);

/// <summary>Parses the closed named-part affix-process intent, including the typed authoring limits.</summary>
public static class AuthorAffixProcessIntentParser
{
    public static AuthorAffixProcessIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, "AuthorAffixProcess",
            "morphType", "gloss", "analysisWs", "msa", "definition", "form", "formWs", "input", "output");
        var input = ParseInput(authored);
        var output = ParseOutput(authored);
        var result = new AuthorAffixProcessIntent(SoundSystemIntentParsing.Id(authored, "morphType"),
            SoundSystemIntentParsing.Text(authored, "gloss"), SoundSystemIntentParsing.Text(authored, "analysisWs"),
            AuthorLexicalEntryIntentParser.ParseMsa(authored, "AuthorAffixProcess"), input, output,
            authored.TryGetProperty("definition", out _) ? SoundSystemIntentParsing.Text(authored, "definition") : null,
            authored.TryGetProperty("form", out _) ? SoundSystemIntentParsing.Text(authored, "form") : null,
            authored.TryGetProperty("formWs", out _) ? SoundSystemIntentParsing.Text(authored, "formWs") : null);
        try { AffixProcessIntentShape.Validate(result); }
        catch (InvalidOperationException exception) { throw new ContractParseException(exception.Message); }
        return result;
    }

    internal static AffixProcessInputPart[] ParseInput(JsonElement authored)
    {
        return SoundSystemIntentParsing.Array(authored, "input").Select(part =>
        {
            SoundSystemIntentParsing.Object(part, "affix input", "name", "phoneme", "naturalClass", "boundaryMarker", "remaining");
            if (part.TryGetProperty("remaining", out var remaining) && remaining.ValueKind != JsonValueKind.True)
                throw new ContractParseException("An input's remaining value must be true.");
            return new AffixProcessInputPart(SoundSystemIntentParsing.Text(part, "name"),
                part.TryGetProperty("phoneme", out _) ? SoundSystemIntentParsing.Id(part, "phoneme") : null,
                part.TryGetProperty("naturalClass", out _) ? SoundSystemIntentParsing.Id(part, "naturalClass") : null,
                part.TryGetProperty("remaining", out _),
                part.TryGetProperty("boundaryMarker", out _) ? SoundSystemIntentParsing.Id(part, "boundaryMarker") : null);
        }).ToArray();
    }

    internal static AffixProcessOutputStep[] ParseOutput(JsonElement authored)
    {
        return SoundSystemIntentParsing.Array(authored, "output").Select(step =>
        {
            SoundSystemIntentParsing.Object(step, "affix output", "copy", "insert", "insertClass", "modify", "features");
            return new AffixProcessOutputStep(
                step.TryGetProperty("copy", out _) ? SoundSystemIntentParsing.Text(step, "copy") : null,
                step.TryGetProperty("insert", out _) ? SoundSystemIntentParsing.Array(step, "insert").Select(phone =>
                    phone.ValueKind == JsonValueKind.String && CanonicalId.TryParse(phone.GetString(), out var id)
                        ? id : throw new ContractParseException("Inserted phonemes must be canonical identity strings.")).ToArray() : null,
                step.TryGetProperty("insertClass", out _) ? SoundSystemIntentParsing.Id(step, "insertClass") : null,
                step.TryGetProperty("modify", out _) ? SoundSystemIntentParsing.Text(step, "modify") : null,
                step.TryGetProperty("features", out _) ? SoundSystemIntentParsing.Id(step, "features") : null);
        }).ToArray();
    }
}

internal static class AffixProcessIntentShape
{
    internal static void Validate(AuthorAffixProcessIntent intent)
    {
        if (string.IsNullOrWhiteSpace(intent.Gloss))
            throw new InvalidOperationException("An affix process needs a nonblank gloss.");
        if (string.IsNullOrWhiteSpace(intent.AnalysisWritingSystem))
            throw new InvalidOperationException("An affix process needs a nonblank analysis writing system.");
        if (intent.Definition is not null && string.IsNullOrWhiteSpace(intent.Definition))
            throw new InvalidOperationException("An affix process definition must be nonblank when present.");
        if ((intent.Form is null) != (intent.FormWritingSystem is null))
            throw new InvalidOperationException("An affix process form needs both 'form' and 'formWs', or neither.");
        if (intent.Form is not null && string.IsNullOrWhiteSpace(intent.Form))
            throw new InvalidOperationException("An affix process form must be nonblank when present.");
        if (intent.Msa is null || intent.Msa.Kind == LexicalEntryMsaKind.Stem || !Enum.IsDefined(intent.Msa.Kind))
            throw new InvalidOperationException("An affix process needs affix grammatical info.");
        ValidatePattern(intent.Input, intent.Output);
    }

    /// <summary>Checks the stem pattern and realization alone, as an entry-less allomorph states them.</summary>
    internal static void ValidatePattern(IReadOnlyList<AffixProcessInputPart> input, IReadOnlyList<AffixProcessOutputStep> output)
    {
        if (input is null || input.Count is < 1 or > 16)
            throw new InvalidOperationException("A process needs between 1 and 16 input parts.");
        if (output is null || output.Count is < 1 or > 64)
            throw new InvalidOperationException("A process needs between 1 and 64 logical output steps.");
        var copies = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < input.Count; index++)
        {
            var part = input[index];
            if (part is null || string.IsNullOrWhiteSpace(part.Name) || !copies.TryAdd(part.Name, 0))
                throw new InvalidOperationException("Input part names must be nonblank and unique.");
            if ((part.Phoneme is null ? 0 : 1) + (part.NaturalClass is null ? 0 : 1) +
                (part.BoundaryMarker is null ? 0 : 1) + (part.Remaining ? 1 : 0) != 1)
                throw new InvalidOperationException("An input part needs exactly one phoneme, natural class, boundary marker or remaining stem.");
        }
        var expanded = 0;
        var inserts = false;
        foreach (var step in output)
        {
            if (step is null || (step.Copy is null ? 0 : 1) + (step.Insert is null ? 0 : 1) +
                (step.InsertClass is null ? 0 : 1) + (step.Modify is null ? 0 : 1) != 1)
                throw new InvalidOperationException("An output step needs exactly one copy, insertion, class insertion or modification.");
            if ((step.Modify is null) != (step.ModifyFeatures is null))
                throw new InvalidOperationException("A modification needs both 'modify' (an input part) and 'features' (a feature class).");
            if (step.Copy is { } name)
            {
                if (!copies.ContainsKey(name)) throw new InvalidOperationException($"Unknown input part '{name}'.");
                copies[name]++;
                expanded++;
            }
            else if (step.Modify is { } modified)
            {
                if (!copies.ContainsKey(modified)) throw new InvalidOperationException($"Unknown input part '{modified}'.");
                // Editor shape: AffixRuleFormulaControl.IsIndexCurrent.
                if (input.Any(part => part.Name == modified && part.Remaining))
                    throw new InvalidOperationException(
                        "A remaining-stem part can be copied but not modified; FieldWorks's affix editor does not offer it.");
                copies[modified]++;
                expanded++;
                inserts = true;
            }
            else if (step.InsertClass is not null)
            {
                expanded++;
                inserts = true;
            }
            else
            {
                if (step.Insert!.Count is < 1 or > 64)
                    throw new InvalidOperationException("An insertion needs between 1 and 64 phonemes.");
                expanded += step.Insert.Count;
                inserts = true;
            }
        }
        if (expanded > 256) throw new InvalidOperationException("A process supports at most 256 expanded output mappings.");
        if (input.Any(part => part.Remaining && copies[part.Name] == 0))
            throw new InvalidOperationException("Every remaining-stem part must be copied at least once; omitting one deletes stem material.");
        if (copies.Values.All(count => count == 0))
            throw new InvalidOperationException("An output that copies no input part deletes the whole stem.");
        if (!inserts && IsIdentityOrder(input, output))
            throw new InvalidOperationException("An identity-only realization is not an affix process.");
    }

    private static bool IsIdentityOrder(
        IReadOnlyList<AffixProcessInputPart> input, IReadOnlyList<AffixProcessOutputStep> output) =>
        output.Count == input.Count &&
        Enumerable.Range(0, input.Count).All(index => output[index].Copy == input[index].Name);
}
