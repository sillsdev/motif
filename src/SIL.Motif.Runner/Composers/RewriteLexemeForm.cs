using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>One entry whose lexeme form is rewritten in one writing system.</summary>
/// <param name="Entry">The lexical entry that owns the lexeme form.</param>
/// <param name="WritingSystem">The vernacular writing system of the alternative to rewrite.</param>
/// <param name="ExpectedForm">The form the entry holds now; a different current form fails the whole batch.</param>
/// <param name="NewForm">The form to write; null only when the batch folds stress marks.</param>
public sealed record LexemeFormRewrite(CanonicalId Entry, string WritingSystem, string ExpectedForm, string? NewForm);

/// <summary>A batch of lexeme form rewrites.</summary>
/// <param name="Rewrites">The entries to rewrite, each at most once per writing system.</param>
/// <param name="SetEmptyCitationForm">When true, an entry whose citation form is empty in that writing system gets the old lexeme form as its citation form.</param>
/// <param name="FoldStressMarks">When true, each new form is computed by LexemeFormFolding.Fold and no rewrite may carry one.</param>
/// <param name="Pattern">The pattern mode: a where expression, a writing system, a regex and its replacement; null when the batch lists its entries.</param>
public sealed record RewriteLexemeFormIntent(
    IReadOnlyList<LexemeFormRewrite> Rewrites, bool SetEmptyCitationForm, bool FoldStressMarks,
    LexemeFormPattern? Pattern = null);

/// <summary>A regular-expression rewrite over the entries a <c>query entries --where</c> expression selects.</summary>
/// <param name="Where">The <c>query entries --where</c> expression that selects the entries.</param>
/// <param name="WritingSystem">The vernacular writing system whose lexeme form is rewritten.</param>
/// <param name="Pattern">A .NET regular expression, matched against the form in NFC.</param>
/// <param name="Replacement">The .NET replacement text; may be empty and may use <c>$1</c> groups.</param>
public sealed record LexemeFormPattern(string Where, string WritingSystem, string Pattern, string Replacement);

/// <summary>A refusal of a rewrite-lexeme-form intent, with its stable code and the call that fixes it.</summary>
public sealed class RewriteLexemeFormRefusalException(string code, string message, string next)
    : ProposalRefusalException(code, FailureReason.InvalidArgument, message,
        new Dictionary<string, string>(StringComparer.Ordinal) { ["next"] = next });

/// <summary>Turns a <see cref="LexemeFormPattern"/> into explicit rewrites, each guarded by the form the entry holds now.</summary>
public static class LexemeFormPatternExpander
{
    /// <summary>The longest one regex match may run on one form.</summary>
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(2);

    private const string QueryNext = "motif query entries --project <fwdata> --select id,form@<ws> --where 'form@<ws> ~ \"<text>\"'";

    /// <summary>The regex, or a pattern-invalid refusal.</summary>
    public static Regex Compile(string pattern)
    {
        try { return new Regex(pattern.Normalize(NormalizationForm.FormC), RegexOptions.CultureInvariant, MatchTimeout); }
        catch (ArgumentException error)
        {
            throw new RewriteLexemeFormRefusalException(RefusalCodes.RewriteLexemeFormPatternInvalid,
                $"'RewriteLexemeForm': the pattern is not a valid .NET regular expression: {error.Message}",
                "Fix the pattern and stage again; a plain literal such as ' \\*\\* \\(w\\)$' needs its metacharacters escaped.");
        }
    }

    /// <summary>
    /// One rewrite per candidate entry whose lexeme form in the writing system the pattern changes. An entry without
    /// a lexeme form there, or one the pattern leaves as it is, is skipped; no match anywhere, or a match that
    /// leaves an empty form, is a refusal.
    /// </summary>
    public static IReadOnlyList<LexemeFormRewrite> Expand(LcmCache cache, LexemeFormPattern pattern, IEnumerable<CanonicalId> candidates)
    {
        var regex = Compile(pattern.Pattern);
        LexicalFormAuthoring.RequireWritingSystem(cache, pattern.WritingSystem, vernacular: true, "RewriteLexemeForm");
        var ws = cache.WritingSystemFactory.GetWsFromStr(pattern.WritingSystem);
        var replacement = pattern.Replacement.Normalize(NormalizationForm.FormC);
        var rewrites = new List<LexemeFormRewrite>();
        var blanked = new List<(CanonicalId Id, string Form)>();
        foreach (var id in candidates)
        {
            if (LexicalFormAuthoring.Resolve<ICmObject>(cache, id, "RewriteLexemeForm") is not ILexEntry entry) continue;
            var current = entry.LexemeFormOA?.Form.get_String(ws).Text;
            if (string.IsNullOrEmpty(current)) continue;
            string next;
            try { next = regex.Replace(current.Normalize(NormalizationForm.FormC), replacement).Normalize(NormalizationForm.FormC); }
            catch (RegexMatchTimeoutException)
            {
                throw new RewriteLexemeFormRefusalException(RefusalCodes.RewriteLexemeFormPatternTimeout,
                    $"'RewriteLexemeForm': the pattern ran longer than {MatchTimeout.TotalSeconds:0} seconds on the form '{current}' of entry '{id.Value}'; " +
                    "nothing was staged.",
                    "Simplify the pattern, for example anchor it and avoid nested repeats, and stage again.");
            }
            if (Same(current, next)) continue;
            if (string.IsNullOrWhiteSpace(next))
            {
                blanked.Add((id, current));
                continue;
            }
            rewrites.Add(new(id, pattern.WritingSystem, current, next));
        }
        if (blanked.Count > 0)
        {
            const int Shown = 10;
            var listed = string.Join("; ", blanked.Take(Shown).Select(item => $"'{item.Form}' ({item.Id.Value})"));
            throw new RewriteLexemeFormRefusalException(RefusalCodes.RewriteLexemeFormEmptyForm,
                $"'RewriteLexemeForm': the pattern would leave {blanked.Count} lexeme form(s) empty, so nothing was staged: {listed}" +
                (blanked.Count > Shown ? $"; and {blanked.Count - Shown} more." : "."),
                "Narrow the where or the pattern so every form keeps some text; read the selected forms with " +
                "motif query entries --project <fwdata> --where '<your where>' --select id,form@<ws> --out forms.tsv.");
        }
        if (rewrites.Count == 0)
            throw new RewriteLexemeFormRefusalException(RefusalCodes.RewriteLexemeFormPatternMatchesNothing,
                $"'RewriteLexemeForm': no entry the where selects has a '{pattern.WritingSystem}' lexeme form the pattern changes.",
                QueryNext);
        return rewrites;
    }

    private static bool Same(string a, string b) =>
        string.Equals(a.Normalize(NormalizationForm.FormD), b.Normalize(NormalizationForm.FormD), StringComparison.Ordinal);
}

/// <summary>
/// The legacy spelling fold: decompose to NFD, drop the listed combining marks, recompose to NFC.
/// Stripped code points: U+0300 COMBINING GRAVE ACCENT, U+0301 COMBINING ACUTE ACCENT, U+0302 COMBINING
/// CIRCUMFLEX ACCENT, U+0304 COMBINING MACRON and U+030C COMBINING CARON. Every other mark, such as the tilde U+0303
/// of a Cebuano n-tilde, is kept. Wolff uses grave for a following glottal stop, acute for quantity and caron for
/// exceptional stress. A fold loses those distinctions in parser forms; keeping a Citation Form alone cannot
/// make them available to morphology or phonology. Use explicit rewrites when grammar conditions on them (ADR 0015).
/// </summary>
public static class LexemeFormFolding
{
    /// <summary>The combining code points Fold removes.</summary>
    public static readonly IReadOnlyList<int> StrippedCodePoints = [0x0300, 0x0301, 0x0302, 0x0304, 0x030C];

    /// <summary>Returns the form without the listed combining marks, in NFC.</summary>
    public static string Fold(string form)
    {
        ArgumentNullException.ThrowIfNull(form);
        var decomposed = form.Normalize(NormalizationForm.FormD);
        var kept = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
            if (!StrippedCodePoints.Contains(ch)) kept.Append(ch);
        return kept.ToString().Normalize(NormalizationForm.FormC);
    }
}

/// <summary>Parses a closed batch of lexeme form rewrites.</summary>
public static class RewriteLexemeFormIntentParser
{
    private const string Construct = "RewriteLexemeForm";

    public static RewriteLexemeFormIntent Parse(JsonElement input)
    {
        SoundSystemIntentParsing.Object(input, Construct, "entries", "setEmptyCitationForm", "foldStressMarks",
            "where", "writingSystem", "pattern", "replacement");
        var setCitation = OptionalFlag(input, "setEmptyCitationForm");
        var fold = OptionalFlag(input, "foldStressMarks");
        var hasEntries = input.TryGetProperty("entries", out _);
        var hasWhere = input.TryGetProperty("where", out _);
        if (hasEntries == hasWhere)
            throw new RewriteLexemeFormRefusalException(RefusalCodes.RewriteLexemeFormChooseOne,
                $"'{Construct}': give exactly one of 'entries' (an explicit list) or 'where' (with 'writingSystem', 'pattern' and 'replacement'); " +
                (hasEntries ? "both were given." : "neither was given."),
                "Repeat the call with either {\"entries\":[...]} or {\"where\":\"...\",\"writingSystem\":\"...\",\"pattern\":\"...\",\"replacement\":\"...\"}.");
        if (hasWhere)
        {
            if (fold) throw new ContractParseException($"'{Construct}': 'foldStressMarks' works on an explicit 'entries' list, not with 'where'.");
            var where = SoundSystemIntentParsing.Text(input, "where");
            if (string.IsNullOrWhiteSpace(where)) throw new ContractParseException($"'{Construct}': 'where' must not be blank.");
            var pattern = SoundSystemIntentParsing.Text(input, "pattern");
            if (pattern.Length == 0) throw new ContractParseException($"'{Construct}': 'pattern' must not be empty.");
            LexemeFormPatternExpander.Compile(pattern);
            return new([], setCitation, false, new(where, SoundSystemIntentParsing.Text(input, "writingSystem"), pattern,
                SoundSystemIntentParsing.Text(input, "replacement")));
        }
        foreach (var name in new[] { "writingSystem", "pattern", "replacement" })
            if (input.TryGetProperty(name, out _))
                throw new ContractParseException($"'{Construct}': '{name}' belongs to 'where'; an 'entries' list names its writing system on each item.");
        var rewrites = new List<LexemeFormRewrite>();
        foreach (var item in SoundSystemIntentParsing.Array(input, "entries"))
        {
            SoundSystemIntentParsing.Object(item, "entries item", "entryGuid", "writingSystem", "expectedForm", "newForm");
            string? newForm = null;
            if (item.TryGetProperty("newForm", out _)) newForm = SoundSystemIntentParsing.Text(item, "newForm");
            if (fold && newForm is not null)
                throw new ContractParseException($"'{Construct}': 'newForm' must be omitted when 'foldStressMarks' is true.");
            if (!fold && newForm is null)
                throw new ContractParseException($"'{Construct}': 'newForm' is required unless 'foldStressMarks' is true.");
            rewrites.Add(new(LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Id(item, "entryGuid")),
                SoundSystemIntentParsing.Text(item, "writingSystem"),
                SoundSystemIntentParsing.Text(item, "expectedForm"), newForm));
        }
        if (rewrites.Count == 0) throw new ContractParseException($"'{Construct}': 'entries' must not be empty.");
        return new(rewrites, setCitation, fold);
    }

    private static bool OptionalFlag(JsonElement input, string name)
    {
        if (!input.TryGetProperty(name, out var value)) return false;
        return value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : throw new ContractParseException($"'{Construct}': '{name}' must be a Boolean.");
    }
}

/// <summary>
/// Rewrites existing entries' lexeme forms with the existing <c>grammar/moForm/setForm</c> operation, and may keep
/// the old spelling as a citation form with <c>lexical/lexEntry/setCitationForm</c>. One pass, linear in the batch:
/// every entry is checked against its current form before any operation is returned, so one stale form fails all.
/// </summary>
public static class RewriteLexemeFormComposer
{
    private const string Construct = "RewriteLexemeForm";

    /// <summary>The rationale each operation carries; a Draft still needs its own Rationale to finalize.</summary>
    public const string OperationRationale =
        "Authored by the RewriteLexemeForm composer: the entry retains the requested parser form; " +
        "any citation form set keeps the earlier spelling.";

    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, RewriteLexemeFormIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var checkedSystems = new Dictionary<string, int>(StringComparer.Ordinal);
        var seen = new HashSet<(CanonicalId, string)>();
        var operations = new List<OperationEnvelope>();
        foreach (var rewrite in intent.Rewrites)
        {
            if (!checkedSystems.TryGetValue(rewrite.WritingSystem, out var ws))
            {
                LexicalFormAuthoring.RequireWritingSystem(cache, rewrite.WritingSystem, vernacular: true, Construct);
                ws = checkedSystems[rewrite.WritingSystem] = cache.WritingSystemFactory.GetWsFromStr(rewrite.WritingSystem);
            }
            var entryId = rewrite.Entry.Value;
            if (!seen.Add((rewrite.Entry, rewrite.WritingSystem)))
                throw new InvalidOperationException($"'{Construct}': entry '{entryId}' appears twice for '{rewrite.WritingSystem}'.");
            var entry = LexicalFormAuthoring.Resolve<ICmObject>(cache, rewrite.Entry, Construct) as ILexEntry
                ?? throw new InvalidOperationException($"'{Construct}': '{entryId}' is not a lexical entry.");
            var form = entry.LexemeFormOA
                ?? throw new InvalidOperationException($"'{Construct}': entry '{entryId}' has no lexeme form.");
            var current = form.Form.get_String(ws).Text ?? string.Empty;
            if (!Same(current, rewrite.ExpectedForm))
                throw new InvalidOperationException(
                    $"'{Construct}': entry '{entryId}' holds lexeme form '{current}' in '{rewrite.WritingSystem}', " +
                    $"not the expected '{rewrite.ExpectedForm}'.");
            var newForm = intent.FoldStressMarks ? LexemeFormFolding.Fold(rewrite.ExpectedForm) : rewrite.NewForm!;
            if (string.IsNullOrWhiteSpace(newForm))
                throw new InvalidOperationException($"'{Construct}': the new form for entry '{entryId}' must not be blank.");
            if (Same(current, newForm)) continue;
            if (intent.SetEmptyCitationForm && string.IsNullOrEmpty(entry.CitationForm.get_String(ws).Text))
                operations.Add(new(CanonicalId.Mint(), LexEntryCitationFormOperationKinds.SetCitationForm,
                    target: rewrite.Entry,
                    after: JsonSerializer.SerializeToElement(new { ws = rewrite.WritingSystem, text = current.Normalize(NormalizationForm.FormC) }),
                    rationale: OperationRationale));
            operations.Add(new(CanonicalId.Mint(), MoFormFormOperationKinds.SetForm,
                target: CanonicalId.FromGuid(form.Guid),
                after: JsonSerializer.SerializeToElement(new { ws = rewrite.WritingSystem, text = newForm.Normalize(NormalizationForm.FormC) }),
                rationale: OperationRationale));
        }
        return operations;
    }

    private static bool Same(string a, string b) =>
        string.Equals(a.Normalize(NormalizationForm.FormD), b.Normalize(NormalizationForm.FormD), StringComparison.Ordinal);
}
