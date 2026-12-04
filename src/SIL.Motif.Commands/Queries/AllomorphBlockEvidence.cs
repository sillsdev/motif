using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Names the two allomorphs of a disjunctive-allomorph stop. PanGloss records both, as structural keys and source form guids;
/// the form text, environments and order in the entry come from the project when it can be read, and are left out when not.
/// </summary>
internal static class AllomorphBlockEvidence
{
    private const string Rule = "HermitCrab tries an entry's allomorphs in order and uses the first that fits.";

    /// <summary>Reads the <c>allomorphBlocked</c> operand of a stop, or null when the stop carries another kind of evidence.</summary>
    internal static TraceAllomorphBlock? Build(JsonElement? payload, Func<string, TraceAllomorphName?>? resolve)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } value ||
            !value.TryGetProperty("kind", out var kind) || kind.GetString() != "allomorphBlocked" ||
            !value.TryGetProperty("failedObject", out var blockedElement) || !value.TryGetProperty("blocker", out var blockerElement))
            return null;
        var blocked = Name(blockedElement, resolve);
        var blocker = Name(blockerElement, resolve);
        return new TraceAllomorphBlock(blocked, blocker,
            $"allomorph {Describe(blocked, false)} was not tried because the earlier allomorph {Describe(blocker, true)} matched; {Rule}");
    }

    private static TraceAllomorphName Name(JsonElement element, Func<string, TraceAllomorphName?>? resolve)
    {
        var key = element.TryGetProperty("id", out var id) ? id.GetString() : null;
        string? guid = null;
        if (element.TryGetProperty("sourceFormIds", out var forms) && forms.ValueKind == JsonValueKind.Array)
            guid = forms.EnumerateArray().Where(form => form.ValueKind == JsonValueKind.String).Select(form => form.GetString()).FirstOrDefault();
        var found = guid is null ? null : resolve?.Invoke(guid);
        return (found ?? new TraceAllomorphName(null, null, null, [], null, null)) with { Key = key, FormGuid = guid };
    }

    private static string Describe(TraceAllomorphName name, bool withOrder)
    {
        if (name.Form is null) return name.Key ?? "(unnamed)";
        var environments = name.Environments.Count == 0 ? "env none" : "env " + string.Join(" or ", name.Environments);
        var order = withOrder && name.Order is { } number ? $", number {number} of {name.OfAllomorphs} in its entry" : "";
        return $"{name.Form} ({environments}{order})";
    }

    /// <summary>The lines shown under the stop: each allomorph's form, guid and environments, the blocker's order, then the sentence.</summary>
    internal static IEnumerable<string> Lines(TraceAllomorphBlock block)
    {
        yield return "Blocked allomorph: " + Line(block.Blocked);
        yield return "Blocking allomorph, which took precedence: " + Line(block.Blocker);
        yield return "In plain words: " + block.Sentence;
    }

    private static string Line(TraceAllomorphName name) =>
        $"form {name.Form ?? "(not read from the project)"}, guid {name.FormGuid ?? "(none recorded)"}, " +
        "environments " + (name.Form is null ? "(not read)" : name.Environments.Count == 0 ? "none" : string.Join(" or ", name.Environments)) +
        (name.Order is { } order ? $", number {order} of {name.OfAllomorphs} in its entry" : "") +
        (name.Key is { } key ? $", PanGloss key {key}" : "");

    /// <summary>The form, its environments and its place in the entry's load order (alternate forms, then the lexeme form).</summary>
    internal static TraceAllomorphName? Resolve(ICmObjectRepository repository, string guid)
    {
        if (!Guid.TryParse(guid, out var id) || !repository.TryGetObject(id, out var found) ||
            found is not IMoForm { Owner: ILexEntry entry } form) return null;
        var forms = entry.AlternateFormsOS.Concat(entry.LexemeFormOA is { } lexeme ? [lexeme] : []).ToList();
        var index = forms.FindIndex(item => item.Guid == form.Guid);
        var environments = form switch
        {
            IMoAffixAllomorph affix => affix.PhoneEnvRC.Concat(affix.PositionRS),
            IMoStemAllomorph stem => stem.PhoneEnvRC,
            _ => [],
        };
        return new TraceAllomorphName(null, null, form.Form.VernacularDefaultWritingSystem.Text,
            [.. environments.Select(environment => environment.StringRepresentation?.Text ?? environment.Guid.ToString("D"))],
            index < 0 ? null : index + 1, forms.Count);
    }
}
