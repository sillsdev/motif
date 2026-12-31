using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SIL.Motif.Commands.Affected;

/// <summary>One word of the universe and where it is read.</summary>
/// <param name="Form">The word, NFD (a report writes it NFC).</param>
/// <param name="Sources">texts, corpus, non-word or operation, in that order.</param>
/// <param name="SourceIds">The ids of the registered Sources the word is read from; empty for a Text word.</param>
internal sealed record UniverseWord(string Form, IReadOnlyList<string> Sources, IReadOnlyList<string>? SourceIds = null);

/// <summary>The words one registered Source contributes to the universe.</summary>
/// <param name="Id">The Source id.</param>
/// <param name="Kind">corpus, or non-word for a list of non-words.</param>
/// <param name="Forms">Its words.</param>
internal sealed record SourceWords(string Id, string Kind, IEnumerable<string> Forms);

/// <summary>One word of the Affected Set.</summary>
/// <param name="Form">The word, NFD (a report writes it NFC).</param>
/// <param name="Sources">Where the word is read.</param>
/// <param name="Objects">The names of the marked queries that reach it.</param>
/// <param name="Fallback">Why the word is in the set without a marked answer; null when a query reached it.</param>
/// <param name="SourceIds">The ids of the registered Sources the word came from.</param>
internal sealed record AffectedRow(string Form, IReadOnlyList<string> Sources, IReadOnlyList<string> Objects, string? Fallback,
    IReadOnlyList<string>? SourceIds = null);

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
/// <param name="StoppedWords">Words a screen no left out that are in the set because their last Baseline parse was capped, timed out or out of memory.</param>
/// <param name="MarginWords">Words a screen no left out that are in the set only because their last Baseline parse used at least <see cref="BaselineBudget.Margin"/> of a limit.</param>
/// <param name="NoRowWords">Words a screen said no to that no saved Baseline parse could vouch for; they add nothing to the set.</param>
/// <param name="NoRowForms">The words <paramref name="NoRowWords"/> counts.</param>
/// <param name="WholeCorpusOperationId">The operation id that made the set unmarkable, or null.</param>
/// <param name="WholeCorpusDetail">Why that operation could not be marked, or null.</param>
internal sealed record AffectedSetResult(IReadOnlyList<AffectedRow> Rows, string? WholeCorpusReason,
    IReadOnlyList<MarkedFallback> Fallbacks, IReadOnlyList<OperationSummary> Operations, int StoppedWords = 0, int MarginWords = 0, int NoRowWords = 0,
    IReadOnlyList<string>? NoRowForms = null, string? WholeCorpusOperationId = null, string? WholeCorpusDetail = null);

/// <summary>Builds the universe of words and the Affected Set the marks and a screen make of it.</summary>
internal static class AffectedSet
{
    /// <summary>The sources a word is read from, as a row names them.</summary>
    public const string Texts = "texts", Corpus = "corpus", NonWord = "non-word", OperationSource = "operation";

    /// <summary>What a digest hashes: each word NFD as UTF-8 followed by a line feed, in ordinal order.</summary>
    public const string DigestNormalization = "sha256 over each form NFD, UTF-8, followed by LF, in ordinal order";

    /// <summary>The form as the set keys it: NFD (<see cref="SIL.Motif.Contract.Dispositions.WordTypeKey"/>), never empty.</summary>
    public static string Normalize(string form) => SIL.Motif.Contract.Dispositions.WordTypeKey.Of(form.Trim());

    /// <summary>Every word of the Texts and of the corpus, equal forms after NFC merged, in ordinal order.</summary>
    public static IReadOnlyList<UniverseWord> Universe(IEnumerable<string> textForms, IEnumerable<string> corpusForms) =>
        UniverseOf(textForms, corpusForms.Any() ? [new SourceWords("", Corpus, corpusForms)] : Array.Empty<SourceWords>());

    /// <summary>Every word of the Texts and of each registered Source, equal forms after NFC merged, each word naming its Sources.</summary>
    public static IReadOnlyList<UniverseWord> UniverseOf(IEnumerable<string> textForms, IReadOnlyList<SourceWords> sources)
    {
        var byForm = new SortedDictionary<string, (SortedSet<string> Kinds, SortedSet<string> Ids)>(StringComparer.Ordinal);
        void Add(IEnumerable<string> forms, string kind, string id)
        {
            foreach (var raw in forms)
            {
                var form = Normalize(raw);
                if (form.Length == 0) continue;
                if (!byForm.TryGetValue(form, out var entry)) byForm[form] = entry = (new SortedSet<string>(SourceOrder), new SortedSet<string>(StringComparer.Ordinal));
                entry.Kinds.Add(kind);
                if (id.Length > 0) entry.Ids.Add(id);
            }
        }
        Add(textForms, Texts, "");
        foreach (var source in sources) Add(source.Forms, source.Kind, source.Id);
        return [.. byForm.Select(pair => new UniverseWord(pair.Key, [.. pair.Value.Kinds], [.. pair.Value.Ids]))];
    }

    private static readonly string[] SourceKinds = [Texts, Corpus, NonWord, OperationSource];

    private static readonly IComparer<string> SourceOrder = Comparer<string>.Create((left, right) =>
        Array.IndexOf(SourceKinds, left).CompareTo(Array.IndexOf(SourceKinds, right)));

    /// <summary>The set: every word if a fallback applies, otherwise the words a query reaches, an undecided word and the words an operation names.</summary>
    /// <param name="universe">The words of the Texts and the corpus.</param>
    /// <param name="marks">The Proposal's marks.</param>
    /// <param name="screen">The screen's answer; null when the marks send no query.</param>
    /// <param name="baseline">Each word's last Baseline parse budget; a word the screen says no to is still in the set when it stopped or used its margin. Null or a missing word adds nothing.</param>
    /// <param name="lowercaseOf">The lowercase form a parse of a word also asks for, or null; the more conservative of the two forms' budgets answers. Null means no lowercase pass.</param>
    /// <param name="forcedWhole">A reason that makes every word of the universe the set whatever the marks and the screen say; null for none.</param>
    public static AffectedSetResult Compute(IReadOnlyList<UniverseWord> universe, AffectedMarks marks, MarkedScreenRun? screen,
        IReadOnlyDictionary<string, BaselineWordBudget>? baseline = null, Func<string, string?>? lowercaseOf = null, string? forcedWhole = null)
    {
        var stoppedWords = 0;
        var marginWords = 0;
        var noRowForms = new List<string>();
        var direct = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var operation in marks.Operations)
            foreach (var word in operation.Words.Select(Normalize).Where(word => word.Length > 0))
            {
                if (!direct.TryGetValue(word, out var by)) direct[word] = by = [];
                by.Add(operation.OperationId);
            }

        var fallbacks = screen?.Fallbacks ?? [];
        var firstUnmarkable = forcedWhole is null ? marks.Unmarkable.FirstOrDefault() : null;
        var whole = forcedWhole is not null ? forcedWhole
            : firstUnmarkable is not null
            ? $"{AffectedFallbacks.Unmarkable}:{firstUnmarkable.WholeCorpusKind ?? firstUnmarkable.Kind}"
            : screen?.WholeCorpusReason ?? (fallbacks.Count > 0 ? AffectedFallbacks.QueryRefused : null);

        var rows = new SortedDictionary<string, AffectedRow>(StringComparer.Ordinal);
        if (whole is not null)
        {
            foreach (var word in universe) rows[word.Form] = new AffectedRow(word.Form, word.Sources, [], whole, word.SourceIds);
        }
        else if (screen is not null)
        {
            var answers = screen.Words.ToDictionary(word => word.Form, StringComparer.Ordinal);
            foreach (var word in universe)
            {
                if (answers.TryGetValue(word.Form, out var answer) && answer.Verdict == "no")
                {
                    // A named word keeps its object, no budget label. The budget is read once per word.
                    if (baseline is not null && !direct.ContainsKey(word.Form))
                    {
                        var budget = BudgetOf(baseline, word.Form, lowercaseOf);
                        if (budget is null) noRowForms.Add(word.Form);
                        else if (budget.Reason is { } why)
                        {
                            rows[word.Form] = new AffectedRow(word.Form, word.Sources, [], why, word.SourceIds);
                            if (budget.Stopped is not null) stoppedWords++; else marginWords++;
                        }
                    }
                    continue;
                }
                if (answer is { Verdict: "maybe" })
                    rows[word.Form] = new AffectedRow(word.Form, word.Sources, [.. answer.Objects.Order(StringComparer.Ordinal)], null, word.SourceIds);
                else
                    rows[word.Form] = new AffectedRow(word.Form, word.Sources, [],
                        $"{AffectedFallbacks.Undecided}:{answer?.Reason ?? "no-row"}", word.SourceIds);
            }
        }

        Dictionary<string, UniverseWord>? byForm = null;
        foreach (var (form, operations) in direct)
        {
            var objects = operations.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (rows.TryGetValue(form, out var existing))
                rows[form] = existing with { Objects = [.. existing.Objects.Concat(objects).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)] };
            else
            {
                if (byForm is null)
                {
                    byForm = new Dictionary<string, UniverseWord>(StringComparer.Ordinal);
                    // The first of two equal forms answers for both.
                    foreach (var word in universe) byForm.TryAdd(word.Form, word);
                }
                var known = byForm.GetValueOrDefault(form);
                rows[form] = new AffectedRow(form, known?.Sources ?? [OperationSource], objects, null, known?.SourceIds);
            }
        }

        // One pass counts the rows naming each object, so an operation is a lookup, not a scan.
        var objectCounts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var row in rows.Values)
            foreach (var name in row.Objects.Count < 2 ? row.Objects : row.Objects.Distinct(StringComparer.Ordinal))
                objectCounts[name] = objectCounts.GetValueOrDefault(name) + 1;

        return new AffectedSetResult([.. rows.Values], whole, fallbacks, [.. marks.Operations.Select(operation => Summarize(operation, objectCounts, whole, fallbacks))],
            stoppedWords, marginWords, noRowForms.Count, noRowForms, firstUnmarkable?.OperationId, firstUnmarkable?.Reason);
    }

    private static BaselineWordBudget? BudgetOf(IReadOnlyDictionary<string, BaselineWordBudget> baseline, string form, Func<string, string?>? lowercaseOf)
    {
        baseline.TryGetValue(form, out var own);
        BaselineWordBudget? lower = null;
        if (lowercaseOf?.Invoke(form) is { } lowered) baseline.TryGetValue(Normalize(lowered), out lower);
        return BaselineWordBudget.MostConservative(own, lower);
    }

    private static OperationSummary Summarize(
        OperationMarks operation, IReadOnlyDictionary<string, long> objectCounts, string? whole, IReadOnlyList<MarkedFallback> fallbacks)
    {
        var disposition = operation.Disposition switch
        {
            OperationDisposition.Marked => "marked",
            OperationDisposition.Inert => "inert",
            OperationDisposition.DirectWords => "direct-words",
            _ => "unmarkable",
        };
        if (operation is { Disposition: OperationDisposition.Marked, Query: { } marked } &&
            fallbacks.FirstOrDefault(f => f.Query == marked.Name && f.Code == AffectedFallbacks.NonHeadRestriction) is { } restricted)
            return new OperationSummary(operation.OperationId, operation.Kind, "unmarkable", restricted.Code, null);
        if (whole is not null && operation.Disposition != OperationDisposition.Inert)
            return new OperationSummary(operation.OperationId, operation.Kind, disposition, operation.Reason ?? whole, null);
        long? words = operation.Disposition switch
        {
            OperationDisposition.Marked => operation.Query is { } query ? objectCounts.GetValueOrDefault(query.Name) : 0,
            OperationDisposition.DirectWords => objectCounts.GetValueOrDefault(operation.OperationId),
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
