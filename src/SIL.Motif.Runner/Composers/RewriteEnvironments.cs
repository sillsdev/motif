using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Rewrites the literal segments of every phonological environment from one writing system's phoneme codes to the
/// default vernacular writing system's, once, after the phoneme codes are filled and the default is switched.
/// FieldWorks has no bulk answer: a person retypes each environment (<c>IPhEnvironment.StringRepresentation</c>).
/// This is a faster path over the same LibLCM object (ADR 0003), driven by the phonemes the way the parser reads them.
/// </summary>
/// <param name="From">The language tag whose phoneme codes the environments are written in.</param>
/// <param name="To">The language tag whose phoneme codes they become; it must be the default vernacular writing system.</param>
/// <param name="Drop">Literal codes of <paramref name="From"/> deleted from every environment during the rewrite, for a code that has no phonemic segment.</param>
public sealed record RewriteEnvironmentsIntent(string From, string To, IReadOnlyList<string>? Drop = null);

/// <summary>What one environment would do.</summary>
/// <param name="Environment">The environment.</param>
/// <param name="Old">The stored string.</param>
/// <param name="New">The rewritten string, or null when nothing is staged.</param>
/// <param name="Outcome"><c>rewritten</c>, <c>unchanged</c> (no literal is in the old writing system) or <c>refused</c>.</param>
/// <param name="Reason">Why it was refused: names the offending substring or phoneme.</param>
/// <param name="Dropped">How many dropped codes were deleted from this environment.</param>
public sealed record EnvironmentRewrite(CanonicalId Environment, string Old, string? New, string Outcome, string? Reason, int Dropped = 0);

/// <summary>The environment rewrites, and the writes for those that change.</summary>
/// <param name="Operations">One string write per rewritten environment.</param>
/// <param name="Environments">Every environment that holds a string, in project order.</param>
public sealed record RewriteEnvironmentsPlan(IReadOnlyList<OperationEnvelope> Operations, IReadOnlyList<EnvironmentRewrite> Environments)
{
    /// <summary>Environments with a literal still written in the old writing system, rewritten or refused.</summary>
    public int Unconverted => Environments.Count(item => item.Outcome != "unchanged");

    /// <summary>Environments that cannot be rewritten.</summary>
    public IEnumerable<EnvironmentRewrite> Refused => Environments.Where(item => item.Outcome == "refused");
}

/// <summary>Parses the closed JSON intent of the environment rewrite.</summary>
public static class RewriteEnvironmentsIntentParser
{
    /// <summary>Reads <c>from</c>, <c>to</c> and the optional <c>drop</c> list.</summary>
    public static RewriteEnvironmentsIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, "RewriteEnvironments", "from", "to", "drop");
        var from = VernacularWritingSystemPayload.Canonical(SoundSystemIntentParsing.Text(authored, "from"));
        var to = VernacularWritingSystemPayload.Canonical(SoundSystemIntentParsing.Text(authored, "to"));
        if (string.Equals(from, to, StringComparison.Ordinal))
            throw new ContractParseException("'RewriteEnvironments': 'from' and 'to' must be different writing systems.");
        var drop = new List<string>();
        if (authored.TryGetProperty("drop", out var listed))
        {
            if (listed.ValueKind != JsonValueKind.Array)
                throw new ContractParseException("'RewriteEnvironments': 'drop' must be an array of literal codes.");
            foreach (var item in listed.EnumerateArray())
            {
                var code = item.ValueKind == JsonValueKind.String ? item.GetString()!.Normalize(NormalizationForm.FormD).Trim() : "";
                if (code.Length == 0 || code.Any(char.IsWhiteSpace) || code.IndexOfAny(['#', '[', ']', '_', '/']) >= 0)
                    throw new ContractParseException("'RewriteEnvironments': each 'drop' entry must be one literal phoneme code, not empty and not notation.");
                if (!drop.Contains(code)) drop.Add(code);
            }
        }
        return new(from, to, drop);
    }
}

/// <summary>
/// Reads one environment string the way the parser does, by phoneme code, and tells which writing system each literal
/// is in. The pieces other than literals (<c>[Class]</c>, <c>#</c>, <c>_</c>, the leading <c>/</c>) are kept as they are. A literal that
/// is no phoneme's code, or a notation the typed environment cannot hold (optional parentheses, a morpheme boundary), is
/// reported and never guessed. Reused by anything that must count environments still in an old writing system.
/// </summary>
public static class PhonemeEnvironmentSegmenter
{
    /// <summary>One piece of one side of an environment.</summary>
    /// <param name="Kind"><c>class</c>, <c>boundary</c>, <c>phoneme</c> or <c>unmatched</c>.</param>
    /// <param name="Text">The substring.</param>
    /// <param name="Phoneme">The phoneme a <c>phoneme</c> piece spells.</param>
    /// <param name="IsOld">Whether the matched code is in the old writing system only.</param>
    /// <param name="InOld">Whether the matched code is a code of the old writing system, even when the new one spells it the same.</param>
    public sealed record Piece(string Kind, string Text, IPhPhoneme? Phoneme = null, bool IsOld = false, bool InOld = false);

    /// <summary>The two sides of an environment, or why the string is not of the form <c>/ left _ right</c>.</summary>
    /// <param name="Left">Pieces of the left context.</param>
    /// <param name="Right">Pieces of the right context.</param>
    /// <param name="Error">Set when the string has no two sides.</param>
    public sealed record Segmentation(IReadOnlyList<Piece> Left, IReadOnlyList<Piece> Right, string? Error);

    /// <summary>A spelling's phoneme, with whether it is a code of the old writing system only.</summary>
    public sealed record CodeIndex(IReadOnlyDictionary<string, (IPhPhoneme? Phoneme, bool IsOld, bool InOld)> Codes);

    /// <summary>Indexes the first phoneme set's codes in both writing systems; a spelling two phonemes share maps to a null phoneme.</summary>
    public static CodeIndex Index(LcmCache cache, int oldWs, int newWs)
    {
        var codes = new Dictionary<string, (IPhPhoneme?, bool, bool)>(StringComparer.Ordinal);
        foreach (var phoneme in SoundSystemAuthoring.FirstSet(cache).PhonemesOC)
            foreach (var code in phoneme.CodesOS)
            {
                var oldSpelling = Spelling(code, oldWs);
                var newSpelling = Spelling(code, newWs);
                if (newSpelling is not null) Add(codes, newSpelling, phoneme, false, newSpelling == oldSpelling);
                if (oldSpelling is not null && oldSpelling != newSpelling) Add(codes, oldSpelling, phoneme, true, true);
            }
        return new(codes);
    }

    /// <summary>The first code of the phoneme in the writing system, or null.</summary>
    public static string? FirstCode(IPhPhoneme phoneme, int ws) =>
        phoneme.CodesOS.Select(code => Spelling(code, ws)).FirstOrDefault(code => code is not null);

    /// <summary>Whether any phoneme has the spelling as a code in the writing system.</summary>
    public static bool HasCode(LcmCache cache, int ws, string spelling) =>
        SoundSystemAuthoring.FirstSet(cache).PhonemesOC.SelectMany(phoneme => phoneme.CodesOS)
            .Any(code => string.Equals(Spelling(code, ws), spelling, StringComparison.Ordinal));

    private static string? Spelling(IPhCode code, int ws)
    {
        var text = code.Representation.get_String(ws)?.Text?.Replace("◌", string.Empty).Normalize(NormalizationForm.FormD);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static void Add(Dictionary<string, (IPhPhoneme?, bool, bool)> codes, string spelling, IPhPhoneme phoneme, bool isOld, bool inOld)
    {
        if (codes.TryGetValue(spelling, out var held) && (held.Item1 is null || held.Item1 != phoneme)) codes[spelling] = (null, isOld, inOld || held.Item3);
        else codes[spelling] = (phoneme, isOld, inOld);
    }

    /// <summary>Splits a stored string into its two sides and pieces.</summary>
    public static Segmentation Segment(LcmCache cache, string environment, CodeIndex index)
    {
        var text = environment.Normalize(NormalizationForm.FormD).Trim();
        var parts = text.StartsWith('/') ? text[1..].Split('_') : [];
        if (parts.Length != 2) return new([], [], "is not of the form '/ left _ right'");
        return new(Side(cache, parts[0], index), Side(cache, parts[1], index), null);
    }

    private static List<Piece> Side(LcmCache cache, string side, CodeIndex index)
    {
        var pieces = new List<Piece>();
        var ordered = index.Codes.Keys.OrderByDescending(code => code.Length).ToArray();
        var text = side.Trim();
        for (var at = 0; at < text.Length;)
        {
            if (char.IsWhiteSpace(text[at])) { at++; continue; }
            if (text[at] == '#') { pieces.Add(new("boundary", "#")); at++; continue; }
            if (text[at] == '[')
            {
                var end = text.IndexOf(']', at + 1);
                var stop = end < 0 ? text.Length : end + 1;
                pieces.Add(new(end < 0 ? "unmatched" : "class", text[at..stop]));
                at = stop;
                continue;
            }
            var code = ordered.FirstOrDefault(candidate => string.CompareOrdinal(text, at, candidate, 0, candidate.Length) == 0);
            if (code is not null)
            {
                var (phoneme, isOld, inOld) = index.Codes[code];
                pieces.Add(phoneme is null ? new("unmatched", code) : new("phoneme", code, phoneme, isOld, inOld));
                at += code.Length;
                continue;
            }
            var start = at++;
            while (at < text.Length && text[at] is not ('#' or '[') && !char.IsWhiteSpace(text[at]) &&
                   !ordered.Any(candidate => string.CompareOrdinal(text, at, candidate, 0, candidate.Length) == 0)) at++;
            pieces.Add(new("unmatched", text[start..at]));
        }
        return pieces;
    }
}

/// <summary>
/// Plans the environment rewrite. Each refusal names the environment and the substring or phoneme at fault, and one refusal
/// stops the whole composition so no environment is half converted. Phonological rules and affix processes need nothing:
/// their contexts and inserted segments reference phoneme objects, not strings.
/// </summary>
public static class RewriteEnvironmentsComposer
{
    private const string Construct = "RewriteEnvironments";

    /// <summary>Refusal name: an environment cannot be rewritten without guessing.</summary>
    public const string Refused = "environment-rewrite-refused";

    /// <summary>Refusal name: the target writing system is not the default vernacular one.</summary>
    public const string NotDefault = "environment-rewrite-not-default";

    /// <summary>Refusal name: a code to drop is no phoneme's code in the old writing system.</summary>
    public const string UnknownDrop = "environment-drop-unknown-code";

    /// <summary>The refusal reason for an environment whose side would be left empty by the drop.</summary>
    public const string EmptyContext = "dropping leaves an empty context";

    /// <summary>Plans the writes without changing the project.</summary>
    public static RewriteEnvironmentsPlan Plan(LcmCache cache, RewriteEnvironmentsIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        LexicalFormAuthoring.RequireWritingSystem(cache, intent.From, vernacular: true, Construct);
        LexicalFormAuthoring.RequireWritingSystem(cache, intent.To, vernacular: true, Construct);
        var oldWs = cache.WritingSystemFactory.GetWsFromStr(intent.From);
        var newWs = cache.WritingSystemFactory.GetWsFromStr(intent.To);
        if (newWs != cache.DefaultVernWs)
            throw new InvalidOperationException(
                $"{NotDefault}: '{intent.To}' is not the default vernacular writing system, and an environment string is stored in the " +
                "default one; fill the phoneme codes, make it the default with compose-set-default-vernacular earlier in the same Draft (or Apply it), then rewrite.");
        var drop = intent.Drop ?? [];
        foreach (var code in drop)
            if (!PhonemeEnvironmentSegmenter.HasCode(cache, oldWs, code))
                throw new InvalidOperationException(
                    $"{UnknownDrop}: '{code}' is not a code of any phoneme in '{intent.From}', so it cannot be dropped; " +
                    "drop only a code a phoneme has there.");
        var index = PhonemeEnvironmentSegmenter.Index(cache, oldWs, newWs);
        var builder = new SoundSystemAuthoring.Builder(null,
            $"Rewrites the literal segments of each environment from the `{intent.From}` codes to the `{intent.To}` codes, " +
            "phoneme by phoneme; the environment keeps its identity and its old string is in the effect.");
        var classes = cache.LangProject.PhonologicalDataOA.NaturalClassesOS;
        var results = new List<EnvironmentRewrite>();

        foreach (var environment in cache.LangProject.PhonologicalDataOA.EnvironmentsOS)
        {
            var current = environment.StringRepresentation?.Text;
            if (string.IsNullOrWhiteSpace(current)) continue;
            var id = SoundSystemAuthoring.Id(environment);
            var segmented = PhonemeEnvironmentSegmenter.Segment(cache, current, index);
            string? failure = segmented.Error is { } error ? $"'{current}' {error}" : null;
            var all = segmented.Left.Concat(segmented.Right).ToArray();
            var dropped = 0;
            if (failure is null && drop.Count > 0)
            {
                bool Dropped(PhonemeEnvironmentSegmenter.Piece piece) => piece is { Kind: "phoneme", InOld: true } && drop.Contains(piece.Text);
                var emptied = new List<string>();
                IReadOnlyList<PhonemeEnvironmentSegmenter.Piece> Keep(IReadOnlyList<PhonemeEnvironmentSegmenter.Piece> side, string name)
                {
                    var kept = side.Where(piece => !Dropped(piece)).ToArray();
                    dropped += side.Count - kept.Length;
                    if (kept.Length < side.Count && !kept.Any(piece => piece.Kind is "phoneme" or "class" or "unmatched")) emptied.Add(name);
                    return kept;
                }
                segmented = new(Keep(segmented.Left, "left"), Keep(segmented.Right, "right"), null);
                var unmatched = all.FirstOrDefault(piece => piece.Kind == "unmatched");
                all = segmented.Left.Concat(segmented.Right).Concat(unmatched is null ? [] : [unmatched]).ToArray();
                if (emptied.Count > 0 && unmatched is null)
                    failure = $"{EmptyContext}: the {string.Join(" and ", emptied)} side of '{current}' has nothing but boundaries left once " +
                              string.Join(", ", drop.Select(code => $"'{code}'")) + " is dropped; no context is guessed";
            }
            if (failure is null)
            {
                var bad = all.FirstOrDefault(piece => piece.Kind == "unmatched");
                if (bad is not null) failure = $"holds '{bad.Text}', which is not a code of any phoneme in '{intent.From}' or '{intent.To}', a [class] or '#' (optional parentheses and '+' cannot be rewritten)";
            }
            if (failure is null)
            {
                var carried = all.FirstOrDefault(piece => piece is { Kind: "phoneme", IsOld: false, InOld: true } && InForeignScript(cache, piece.Text, newWs));
                if (carried is not null)
                    failure = $"holds '{carried.Text}', a code of phoneme {UnusedObjects.Describe(carried.Phoneme!)} that is spelled the same in '{intent.From}' and " +
                              $"'{intent.To}' but is not written in the script of '{intent.To}', so it would stay in the old script; give that phoneme a '{intent.To}' code " +
                              $"that differs, or pass it in drop, or retire it";
            }
            if (failure is null && dropped == 0 && !all.Any(piece => piece is { Kind: "phoneme", IsOld: true }))
            {
                results.Add(new(id, current, null, "unchanged", null));
                continue;
            }
            if (failure is null)
            {
                var bare = all.FirstOrDefault(piece => piece is { Kind: "phoneme", IsOld: true } &&
                    PhonemeEnvironmentSegmenter.FirstCode(piece.Phoneme!, newWs) is null);
                if (bare is not null)
                    failure = $"holds '{bare.Text}', a code of phoneme {UnusedObjects.Describe(bare.Phoneme!)} that has no code in '{intent.To}'; " +
                              "no code is invented, so give that phoneme a code there or retire it and the environment";
            }
            if (failure is null)
            {
                try
                {
                    var left = Contexts(segmented.Left, classes);
                    var right = Contexts(segmented.Right, classes);
                    AuthorEnvironmentComposer.RequireWordBoundaryOnly(left);
                    AuthorEnvironmentComposer.RequireWordBoundaryOnly(right);
                    var pattern = AuthorEnvironmentComposer.RenderPattern(cache, left, right);
                    builder.Add(PhEnvironmentStringRepresentationOperationKinds.Set, id, new
                    {
                        ws = cache.WritingSystemFactory.GetStrFromWs(newWs), text = pattern,
                        left = AuthorEnvironmentComposer.ContextPayload(left), right = AuthorEnvironmentComposer.ContextPayload(right),
                    });
                    results.Add(new(id, current, pattern, "rewritten", null, dropped));
                    continue;
                }
                catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException)
                {
                    failure = $"cannot be rewritten ({exception.Message})";
                }
            }
            results.Add(new(id, current, null, "refused", $"environment {id.Value} {failure}", dropped));
        }
        return new(builder.Operations, results);
    }

    // ICU UScriptCode values for the script subtags a phonemic writing system is likely to declare.
    private static readonly Dictionary<string, int> ScriptCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Arab"] = 2, ["Cyrl"] = 8, ["Deva"] = 10, ["Grek"] = 14, ["Latn"] = 25, ["Taml"] = 35,
    };

    // Letters or marks outside the target's script subtag; no subtag or an unlisted one, no judgement.
    private static bool InForeignScript(LcmCache cache, string code, int newWs)
    {
        var tag = cache.WritingSystemFactory.GetStrFromWs(newWs);
        var subtag = tag.Split('-').Skip(1).FirstOrDefault(part => part.Length == 4 && char.IsLetter(part[0]));
        if (subtag is null || !ScriptCodes.TryGetValue(subtag, out var target)) return false;
        foreach (var rune in code.EnumerateRunes())
        {
            var script = Icu.Character.GetIntPropertyValue(rune.Value, Icu.Character.UProperty.SCRIPT);
            if (script is 0 or 1) continue;
            if (script != target) return true;
        }
        return false;
    }

    /// <summary>Builds the writes, or throws one refusal that lists every environment that cannot be rewritten.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, RewriteEnvironmentsIntent intent)
    {
        var plan = Plan(cache, intent);
        var refused = plan.Refused.ToArray();
        if (refused.Length > 0)
            throw new EnvironmentRewriteRefusal(refused);
        return plan.Operations;
    }

    /// <summary>The environments a drop changed, with the count of codes removed from each, for the compose response.</summary>
    public static IReadOnlyList<ComposedRelatedObject> DropCounts(LcmCache cache, RewriteEnvironmentsIntent intent) =>
        Plan(cache, intent).Environments.Where(item => item.Dropped > 0 && item.Outcome == "rewritten")
            .Select(item => new ComposedRelatedObject("environment-drops", item.Environment.Value,
                $"dropped {item.Dropped} code(s)", [item.Old, item.New!])).ToArray();

    internal static List<EnvironmentContext> Contexts(IReadOnlyList<PhonemeEnvironmentSegmenter.Piece> pieces, IEnumerable<IPhNaturalClass> classes)
    {
        var contexts = new List<EnvironmentContext>();
        foreach (var piece in pieces)
            switch (piece.Kind)
            {
                case "boundary": contexts.Add(new(Boundary: "word")); break;
                case "phoneme": contexts.Add(new(Phoneme: SoundSystemAuthoring.Id(piece.Phoneme!))); break;
                default:
                    var abbreviation = piece.Text[1..^1].Trim();
                    var matches = classes.Where(n => n.Abbreviation.BestAnalysisAlternative.Text == abbreviation).ToArray();
                    if (matches.Length != 1)
                        throw new InvalidOperationException($"'{piece.Text}' names '{abbreviation}', which is not exactly one natural class");
                    contexts.Add(new(NaturalClass: SoundSystemAuthoring.Id(matches[0])));
                    break;
            }
        return contexts;
    }
}

/// <summary>
/// The refusal for environments that cannot be rewritten. The message names the count and the first few; the facts carry
/// every environment (id, text, reason) as JSON under <c>environments</c>, which the failure envelope writes as <c>detail.environments[]</c>.
/// </summary>
public sealed class EnvironmentRewriteRefusal : ProposalRefusalException
{
    private const int Named = 3;

    /// <summary>The most environments the detail lists; <c>environmentCount</c> and <c>environmentsTruncated</c> say when more were refused.</summary>
    public const int ListedLimit = 1000;

    internal EnvironmentRewriteRefusal(IReadOnlyList<EnvironmentRewrite> refused)
        : base("draft.invalid", FailureReason.InvalidArgument, Describe(refused), FactsOf(refused))
    {
    }

    private static string Describe(IReadOnlyList<EnvironmentRewrite> refused) =>
        $"{RewriteEnvironmentsComposer.Refused}: {refused.Count} environment(s) cannot be rewritten without guessing" +
        (refused.Count > Named ? $"; the first {Named}: " : ": ") +
        string.Join("; ", refused.Take(Named).Select(item => item.Reason)) +
        (refused.Count > Named ? $"; every one of the {refused.Count} is in detail.environments" : "") + ". Nothing is staged.";

    private static Dictionary<string, string> FactsOf(IReadOnlyList<EnvironmentRewrite> refused) => new(StringComparer.Ordinal)
    {
        ["environmentCount"] = refused.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["environmentsTruncated"] = (refused.Count > ListedLimit) ? "true" : "false",
        ["environments"] = JsonSerializer.Serialize(refused.Take(ListedLimit).Select(item => new { id = item.Environment.Value, text = item.Old, reason = item.Reason })),
    };
}
