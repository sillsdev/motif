using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;

namespace SIL.Motif.Commands.Queries;

/// <summary>Derives tier (b) matching words and directional bias from a Proposal's operations.</summary>
internal static class WordBudgetChangeHints
{
    internal sealed record Hints(HashSet<string>? ChangedMatch, WordBudgetChangeBias Bias);

    internal static Hints Empty { get; } = new(null, WordBudgetChangeBias.None);

    internal static Hints From(
        IReadOnlyList<OperationEnvelope> operations,
        IReadOnlyList<string> candidateWords,
        LcmCache? before = null,
        LcmCache? after = null)
    {
        if (operations.Count == 0 || candidateWords.Count == 0) return Empty;

        var hasRuleOrRemoval = false;
        var hasAddedMorpheme = false;
        var needles = new HashSet<string>(StringComparer.Ordinal);

        foreach (var op in operations)
        {
            var kind = op.Kind;
            if (IsRuleOrRemoval(kind)) hasRuleOrRemoval = true;
            else if (IsAddedMorpheme(kind)) hasAddedMorpheme = true;

            if (op.After is { } afterElement)
                CollectPayloadStrings(afterElement, needles);
            CollectTargetForms(before, op.Target, needles);
            CollectTargetForms(after, op.Target, needles);
        }

        var bias = hasRuleOrRemoval ? WordBudgetChangeBias.ParsedFirst
            : hasAddedMorpheme ? WordBudgetChangeBias.UnparsedFirst
            : WordBudgetChangeBias.None;

        if (needles.Count == 0) return new Hints(null, bias);

        var needleKeys = needles
            .Select(NormalizeNeedle)
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (needleKeys.Length == 0) return new Hints(null, bias);

        var matched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var word in candidateWords)
        {
            var key = WordTypeKey.Of(word);
            foreach (var needle in needleKeys)
            {
                if (key.Contains(needle, StringComparison.Ordinal))
                {
                    matched.Add(word);
                    break;
                }
            }
        }

        return new Hints(matched.Count == 0 ? null : matched, bias);
    }

    internal static bool IsRuleOrRemoval(string kind)
    {
        var lower = kind.ToLowerInvariant();
        return lower.Contains("remove", StringComparison.Ordinal) ||
               lower.Contains("delete", StringComparison.Ordinal) ||
               lower.Contains("retire", StringComparison.Ordinal) ||
               lower.Contains("rule", StringComparison.Ordinal) ||
               lower.Contains("environment", StringComparison.Ordinal) ||
               lower.Contains("natural-class", StringComparison.Ordinal) ||
               lower.Contains("naturalclass", StringComparison.Ordinal) ||
               lower.Contains("metathesis", StringComparison.Ordinal) ||
               lower.Contains("prohibition", StringComparison.Ordinal);
    }

    internal static bool IsAddedMorpheme(string kind)
    {
        var lower = kind.ToLowerInvariant();
        return (lower.Contains("add", StringComparison.Ordinal) ||
                lower.Contains("create", StringComparison.Ordinal) ||
                lower.Contains("author", StringComparison.Ordinal) ||
                lower.Contains("insert", StringComparison.Ordinal)) &&
               (lower.Contains("morph", StringComparison.Ordinal) ||
                lower.Contains("allomorph", StringComparison.Ordinal) ||
                lower.Contains("affix", StringComparison.Ordinal) ||
                lower.Contains("entry", StringComparison.Ordinal) ||
                lower.Contains("lexeme", StringComparison.Ordinal) ||
                lower.Contains("stem", StringComparison.Ordinal));
    }

    private static string NormalizeNeedle(string raw)
    {
        var trimmed = raw.Trim().Trim('-', '=', '+', '~');
        return trimmed.Length == 0 ? string.Empty : WordTypeKey.Of(trimmed);
    }

    private static void CollectPayloadStrings(JsonElement element, HashSet<string> needles)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    var name = property.Name;
                    if (IsFormProperty(name))
                    {
                        if (property.Value.ValueKind == JsonValueKind.String &&
                            property.Value.GetString() is { Length: > 0 } value)
                        {
                            AddIfSurface(value, needles);
                        }
                        else if (property.Value.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var wsProp in property.Value.EnumerateObject())
                                if (wsProp.Value.ValueKind == JsonValueKind.String &&
                                    wsProp.Value.GetString() is { Length: > 0 } wsVal)
                                    AddIfSurface(wsVal, needles);
                        }
                        else if (property.Value.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in property.Value.EnumerateArray())
                                if (item.ValueKind == JsonValueKind.String &&
                                    item.GetString() is { Length: > 0 } arrVal)
                                    AddIfSurface(arrVal, needles);
                        }
                    }
                    else
                    {
                        CollectPayloadStrings(property.Value, needles);
                    }
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    CollectPayloadStrings(item, needles);
                break;
        }
    }

    private static bool IsFormProperty(string name) =>
        name.Equals("form", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("forms", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("lexemeForm", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("allomorphForm", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("surfaceForm", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("grapheme", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("phoneme", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("citationForm", StringComparison.OrdinalIgnoreCase);

    private static void AddIfSurface(string value, HashSet<string> needles)
    {
        var trimmed = value.Trim();
        if (trimmed.Length is 0 or > 64) return;
        // Skip GUIDs, canonical IDs, and slash/whitespace expressions.
        if (Guid.TryParse(trimmed, out _) || trimmed.Contains('/') || trimmed.Contains(' ')) return;
        needles.Add(trimmed);
    }

    private static void CollectTargetForms(LcmCache? cache, CanonicalId? target, HashSet<string> needles)
    {
        if (cache is null || target is null) return;
        if (!cache.ServiceLocator.ObjectRepository.TryGetObject(target.Value.ToGuid(), out var obj)) return;
        switch (obj)
        {
            case ILexEntry entry:
                if (entry.LexemeFormOA?.Form.BestVernacularAlternative.Text is { Length: > 0 } lex)
                    AddIfSurface(lex, needles);
                foreach (var allo in entry.AlternateFormsOS)
                    if (allo.Form.BestVernacularAlternative.Text is { Length: > 0 } form)
                        AddIfSurface(form, needles);
                break;
            case IMoForm moForm:
                if (moForm.Form.BestVernacularAlternative.Text is { Length: > 0 } mf)
                    AddIfSurface(mf, needles);
                break;
            case IPhPhoneme phoneme:
                foreach (var code in phoneme.CodesOS)
                    if (code.Representation.BestVernacularAlternative.Text is { Length: > 0 } c)
                        AddIfSurface(c, needles);
                break;
        }
    }
}
