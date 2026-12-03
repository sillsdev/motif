using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SIL.Motif.Commands.Affected;

/// <summary>One word of the universe and where it is read.</summary>
/// <param name="Form">The word, NFD.</param>
/// <param name="Sources">texts, corpus or operation, in that order.</param>
internal sealed record UniverseWord(string Form, IReadOnlyList<string> Sources);

/// <summary>One word of the Affected Set.</summary>
/// <param name="Form">The word, NFD.</param>
/// <param name="Sources">Where the word is read.</param>
/// <param name="Objects">The names of the marked queries that reach it.</param>
/// <param name="Fallback">Why the word is in the set without a marked answer; null when a query reached it.</param>
internal sealed record AffectedRow(string Form, IReadOnlyList<string> Sources, IReadOnlyList<string> Objects, string? Fallback);

/// <summary>What the marks make of one operation, with the words the set attributes to it.</summary>
/// <param name="Operation">The operation's id.</param>
/// <param name="Kind">The operation's kind.</param>
/// <param name="Disposition">marked, inert, direct-words or unmarkable.</param>
/// <param name="Reason">Why it is inert or unmarkable, or the fallback that covers it; null otherwise.</param>
/// <param name="Words">The words of the set that reach it, or null when the set is the whole corpus.</param>
internal sealed record OperationSummary(string Operation, string Kind, string Disposition, string? Reason, long? Words);

/// <summary>The Affected Set of one Proposal.</summary>
/// <param name="Rows">The words of the set in ordinal order.</param>
/// <param name="WholeCorpusReason">Why every word is in the set, or null when a screen bounded it.</param>
/// <param name="Fallbacks">The queries a screen refused.</param>
/// <param name="Operations">One summary per operation.</param>
internal sealed record AffectedSetResult(IReadOnlyList<AffectedRow> Rows, string? WholeCorpusReason,
    IReadOnlyList<MarkedFallback> Fallbacks, IReadOnlyList<OperationSummary> Operations);

/// <summary>Builds the universe of words and the Affected Set the marks and a screen make of it.</summary>
internal static class AffectedSet
{
    /// <summary>The sources a word is read from, as a row names them.</summary>
    public const string Texts = "texts", Corpus = "corpus", OperationSource = "operation";

    /// <summary>What a digest hashes: each word NFD as UTF-8 followed by a line feed, in ordinal order.</summary>
    public const string DigestNormalization = "sha256 over each form NFD, UTF-8, followed by LF, in ordinal order";

    /// <summary>The form as the set spells it: NFD, never empty.</summary>
    public static string Normalize(string form) => form.Trim().Normalize(NormalizationForm.FormD);

    /// <summary>Every word of the Texts and of the corpus, equal forms after NFD merged, in ordinal order.</summary>
    public static IReadOnlyList<UniverseWord> Universe(IEnumerable<string> textForms, IEnumerable<string> corpusForms)
    {
        var byForm = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        void Add(IEnumerable<string> forms, string source)
        {
            foreach (var raw in forms)
            {
                var form = Normalize(raw);
                if (form.Length == 0) continue;
                if (!byForm.TryGetValue(form, out var sources)) byForm[form] = sources = new SortedSet<string>(SourceOrder);
                sources.Add(source);
            }
        }
        Add(textForms, Texts);
        Add(corpusForms, Corpus);
        return [.. byForm.Select(pair => new UniverseWord(pair.Key, [.. pair.Value]))];
    }

    private static readonly IComparer<string> SourceOrder = Comparer<string>.Create((left, right) =>
        Array.IndexOf(new[] { Texts, Corpus, OperationSource }, left).CompareTo(Array.IndexOf(new[] { Texts, Corpus, OperationSource }, right)));

    /// <summary>The set: every word if a fallback applies, otherwise the words a query reaches, an undecided word and the words an operation names.</summary>
    /// <param name="universe">The words of the Texts and the corpus.</param>
    /// <param name="marks">The Proposal's marks.</param>
    /// <param name="screen">The screen's answer; null when the marks send no query.</param>
    public static AffectedSetResult Compute(IReadOnlyList<UniverseWord> universe, AffectedMarks marks, MarkedScreenRun? screen)
    {
        var direct = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var operation in marks.Operations)
            foreach (var word in operation.Words.Select(Normalize).Where(word => word.Length > 0))
            {
                if (!direct.TryGetValue(word, out var by)) direct[word] = by = [];
                by.Add(operation.OperationId);
            }

        var fallbacks = screen?.Fallbacks ?? [];
        var whole = marks.Unmarkable.FirstOrDefault() is { } unmarkable
            ? $"{AffectedFallbacks.Unmarkable}:{unmarkable.Kind}"
            : screen?.WholeCorpusReason ?? (fallbacks.Count > 0 ? AffectedFallbacks.QueryRefused : null);

        var rows = new SortedDictionary<string, AffectedRow>(StringComparer.Ordinal);
        if (whole is not null)
        {
            foreach (var word in universe) rows[word.Form] = new AffectedRow(word.Form, word.Sources, [], whole);
        }
        else if (screen is not null)
        {
            var answers = screen.Words.ToDictionary(word => word.Form, StringComparer.Ordinal);
            foreach (var word in universe)
            {
                if (answers.TryGetValue(word.Form, out var answer) && answer.Verdict == "no") continue;
                if (answer is { Verdict: "maybe" })
                    rows[word.Form] = new AffectedRow(word.Form, word.Sources, [.. answer.Objects.Order(StringComparer.Ordinal)], null);
                else
                    rows[word.Form] = new AffectedRow(word.Form, word.Sources, [],
                        $"{AffectedFallbacks.Undecided}:{answer?.Reason ?? "no-row"}");
            }
        }

        foreach (var (form, operations) in direct)
        {
            var objects = operations.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (rows.TryGetValue(form, out var existing))
                rows[form] = existing with { Objects = [.. existing.Objects.Concat(objects).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)] };
            else
            {
                var known = universe.FirstOrDefault(word => word.Form == form);
                rows[form] = new AffectedRow(form, known?.Sources ?? [OperationSource], objects, null);
            }
        }

        return new AffectedSetResult([.. rows.Values], whole, fallbacks, [.. marks.Operations.Select(operation => Summarize(operation, rows.Values, whole))]);
    }

    private static OperationSummary Summarize(OperationMarks operation, IEnumerable<AffectedRow> rows, string? whole)
    {
        var disposition = operation.Disposition switch
        {
            OperationDisposition.Marked => "marked",
            OperationDisposition.Inert => "inert",
            OperationDisposition.DirectWords => "direct-words",
            _ => "unmarkable",
        };
        if (whole is not null && operation.Disposition != OperationDisposition.Inert)
            return new OperationSummary(operation.OperationId, operation.Kind, disposition, operation.Reason ?? whole, null);
        long? words = operation.Disposition switch
        {
            OperationDisposition.Marked => rows.Count(row => row.Objects.Any(name => name.StartsWith(operation.OperationId + "/", StringComparison.Ordinal))),
            OperationDisposition.DirectWords => rows.Count(row => row.Objects.Contains(operation.OperationId, StringComparer.Ordinal)),
            _ => 0,
        };
        return new OperationSummary(operation.OperationId, operation.Kind, disposition, operation.Reason, words);
    }

    /// <summary>The digest of the set: <see cref="DigestNormalization"/>, as <c>sha256:</c> and 64 hex digits.</summary>
    public static string Digest(IEnumerable<string> forms)
    {
        var text = new StringBuilder();
        foreach (var form in forms.Select(Normalize).Order(StringComparer.Ordinal)) text.Append(form).Append('\n');
        return "sha256:" + Convert.ToHexString(SHA256.HashData(new UTF8Encoding(false).GetBytes(text.ToString()))).ToLowerInvariant();
    }

    /// <summary>The rows' count as text for a notice or estimate line.</summary>
    public static string Count(long count) => count.ToString(CultureInfo.InvariantCulture);
}
