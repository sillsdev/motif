using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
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
public sealed record RewriteEnvironmentsIntent(string From, string To);

/// <summary>What one environment would do.</summary>
/// <param name="Environment">The environment.</param>
/// <param name="Old">The stored string.</param>
/// <param name="New">The rewritten string, or null when nothing is staged.</param>
/// <param name="Outcome"><c>rewritten</c>, <c>unchanged</c> (no literal is in the old writing system) or <c>refused</c>.</param>
/// <param name="Reason">Why it was refused: names the offending substring or phoneme.</param>
public sealed record EnvironmentRewrite(CanonicalId Environment, string Old, string? New, string Outcome, string? Reason);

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
    /// <summary>Reads <c>from</c> and <c>to</c>.</summary>
    public static RewriteEnvironmentsIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, "RewriteEnvironments", "from", "to");
        var from = VernacularWritingSystemPayload.Canonical(SoundSystemIntentParsing.Text(authored, "from"));
        var to = VernacularWritingSystemPayload.Canonical(SoundSystemIntentParsing.Text(authored, "to"));
        if (string.Equals(from, to, StringComparison.Ordinal))
            throw new ContractParseException("'RewriteEnvironments': 'from' and 'to' must be different writing systems.");
        return new(from, to);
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
    public sealed record Piece(string Kind, string Text, IPhPhoneme? Phoneme = null, bool IsOld = false);

    /// <summary>The two sides of an environment, or why the string is not of the form <c>/ left _ right</c>.</summary>
    /// <param name="Left">Pieces of the left context.</param>
    /// <param name="Right">Pieces of the right context.</param>
    /// <param name="Error">Set when the string has no two sides.</param>
    public sealed record Segmentation(IReadOnlyList<Piece> Left, IReadOnlyList<Piece> Right, string? Error);

    /// <summary>A spelling's phoneme, with whether it is a code of the old writing system only.</summary>
    public sealed record CodeIndex(IReadOnlyDictionary<string, (IPhPhoneme? Phoneme, bool IsOld)> Codes);

    /// <summary>Indexes the first phoneme set's codes in both writing systems; a spelling two phonemes share maps to a null phoneme.</summary>
    public static CodeIndex Index(LcmCache cache, int oldWs, int newWs)
    {
        var codes = new Dictionary<string, (IPhPhoneme?, bool)>(StringComparer.Ordinal);
        foreach (var phoneme in SoundSystemAuthoring.FirstSet(cache).PhonemesOC)
            foreach (var code in phoneme.CodesOS)
            {
                var oldSpelling = Spelling(code, oldWs);
                var newSpelling = Spelling(code, newWs);
                if (newSpelling is not null) Add(codes, newSpelling, phoneme, false);
                if (oldSpelling is not null && oldSpelling != newSpelling) Add(codes, oldSpelling, phoneme, true);
            }
        return new(codes);
    }

    /// <summary>The first code of the phoneme in the writing system, or null.</summary>
    public static string? FirstCode(IPhPhoneme phoneme, int ws) =>
        phoneme.CodesOS.Select(code => Spelling(code, ws)).FirstOrDefault(code => code is not null);

    private static string? Spelling(IPhCode code, int ws)
    {
        var text = code.Representation.get_String(ws)?.Text?.Replace("◌", string.Empty).Normalize(NormalizationForm.FormD);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static void Add(Dictionary<string, (IPhPhoneme?, bool)> codes, string spelling, IPhPhoneme phoneme, bool isOld)
    {
        if (codes.TryGetValue(spelling, out var held) && (held.Item1 is null || held.Item1 != phoneme)) codes[spelling] = (null, isOld);
        else codes[spelling] = (phoneme, isOld);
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
                var (phoneme, isOld) = index.Codes[code];
                pieces.Add(phoneme is null ? new("unmatched", code) : new("phoneme", code, phoneme, isOld));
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
            if (failure is null)
            {
                var bad = all.FirstOrDefault(piece => piece.Kind == "unmatched");
                if (bad is not null) failure = $"holds '{bad.Text}', which is not a code of any phoneme in '{intent.From}' or '{intent.To}', a [class] or '#' (optional parentheses and '+' cannot be rewritten)";
            }
            if (failure is null && !all.Any(piece => piece is { Kind: "phoneme", IsOld: true }))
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
                    results.Add(new(id, current, pattern, "rewritten", null));
                    continue;
                }
                catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException)
                {
                    failure = $"cannot be rewritten ({exception.Message})";
                }
            }
            results.Add(new(id, current, null, "refused", $"environment {id.Value} {failure}"));
        }
        return new(builder.Operations, results);
    }

    /// <summary>Builds the writes, or throws one refusal that lists every environment that cannot be rewritten.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, RewriteEnvironmentsIntent intent)
    {
        var plan = Plan(cache, intent);
        var refused = plan.Refused.ToArray();
        if (refused.Length > 0)
            throw new InvalidOperationException($"{Refused}: {refused.Length} environment(s) cannot be rewritten without guessing: " +
                string.Join("; ", refused.Take(20).Select(item => item.Reason)) + (refused.Length > 20 ? "; ..." : "") + ". Nothing is staged.");
        return plan.Operations;
    }

    private static List<EnvironmentContext> Contexts(IReadOnlyList<PhonemeEnvironmentSegmenter.Piece> pieces, IEnumerable<IPhNaturalClass> classes)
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
