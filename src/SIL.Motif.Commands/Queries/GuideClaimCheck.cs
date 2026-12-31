using SIL.Motif.Host;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Corpus;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// The part of the Guide check that tests the Guide's <c>motif-claim</c> blocks (ADR 0005, <c>guide check --claims</c>). A claim names a corpus-forms
/// block (its words) and a reading predicate (its <c>expect</c>). The words block runs once as written and once with the predicate added to its
/// <c>where</c>, so the evaluator that answers a block answers a claim, and each word of the block falls into one of five classes:
/// <list type="bullet">
/// <item><b>fits</b>: an approved reading exists, the grammar produces every approved reading and no other, and a parsed reading meets the predicate.</item>
/// <item><b>fits unverified</b>: a parsed reading meets the predicate but the approvals do not settle which reading that is (no approved reading, or an unapproved reading too). A candidate, never evidence: it does not count toward <c>support</c>.</item>
/// <item><b>does not fit</b>: an approved reading is produced and no parsed reading meets the predicate.</item>
/// <item><b>unknown, predicted</b>: no approved reading settles it, no parsed reading meets the predicate, and the stem the words pattern captures is itself a word of the corpus.</item>
/// <item><b>unknown</b>: any other word with no reading that meets the predicate.</item>
/// </list>
/// The record's Examples and Exceptions words and the claim's <c>never</c> forms are run as one small corpus against the same predicate. Nothing
/// here blocks or stores a result, and a parse index is built only when <c>buildIndex</c> is set.
/// </summary>
public static partial class GuideClaimCheck
{
    private const int WordLimit = 200_000;
    private const int FormLimit = 500;
    private const int Listed = 5;
    private const int OutsideLimit = 2_000;

    /// <summary>
    /// Runs (or lists as skipped) <paramref name="sources"/>; the runs come in Guide order and the findings follow them. <paramref name="approvedPath"/> is the
    /// <c>--approved</c> file; without it <paramref name="projectApproved"/> (the analyses the project holds, see <see cref="ApprovedAnalysisKey.Words"/>) settles which
    /// words are approved. <paramref name="atGrammar"/> is the grammar to read instead of each block's own (<c>--at</c>).
    /// </summary>
    public static (IReadOnlyList<GdrClaimRun> Runs, IReadOnlyList<GdrSyncFinding> Findings) Check(
        IReadOnlyList<GdrClaimSource> sources, string projectPath, bool run, TimeSpan timeout, Actor actor, string? parserPath, string? approvedPath, bool buildIndex = false,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? projectApproved = null, string? atGrammar = null) =>
        Check(sources, projectPath, run, timeout, actor, parserPath, approvedPath, buildIndex, null, projectApproved, atGrammar);

    /// <summary>The evaluator of a corpus-forms request; tests stand in a recorded parse for it.</summary>
    internal sealed record Seams(Func<CorpusFormsRequest, CancellationToken, CommandOutcome<CorpusFormsResponse>> Forms, MorphCatalog? Catalog = null);

    /// <summary>As the public overload; <paramref name="seams"/> stand in for the evaluator in tests.</summary>
    internal static (IReadOnlyList<GdrClaimRun> Runs, IReadOnlyList<GdrSyncFinding> Findings) Check(
        IReadOnlyList<GdrClaimSource> sources, string projectPath, bool run, TimeSpan timeout, Actor actor, string? parserPath, string? approvedPath, bool buildIndex, Seams? seams,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? projectApproved = null, string? atGrammar = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(projectPath);
        ArgumentNullException.ThrowIfNull(actor);
        var runs = new List<GdrClaimRun>();
        var findings = new List<GdrSyncFinding>();
        var noted = new HashSet<string>();
        foreach (var source in sources)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var claim = source.Claim;
            var place = Place(source.Gdr, source.Section);
            GdrClaimRun Made(string status, string? code, string message, long? words = null, bool? complete = null, long[]? classes = null,
                int neverChecked = 0, IReadOnlyList<string>? neverAccepted = null, string? approvals = null, Outside? outside = null, long? tokens = null)
            {
                classes ??= [0, 0, 0, 0, 0];
                var supported = words is null ? (bool?)null : classes[0] >= claim.Support;
                return new GdrClaimRun(claim.Id, source.Gdr, source.Section, status, code, message, words, complete, classes[0], classes[1], classes[2], classes[3],
                    classes[4], claim.Support, supported, neverChecked, neverAccepted ?? [], Math.Round(clock.Elapsed.TotalMilliseconds, 1), approvals,
                    outside?.NotChecked is null ? outside?.Count : null, outside?.Examples, outside?.NotChecked is null ? outside?.Complete : null, outside?.NotChecked, tokens);
            }
            GdrSyncFinding Finding(string code, string message, IReadOnlyList<string>? subjects = null, int? count = null) =>
                new(code, $"{place}, claim {(claim.Id.Length == 0 ? "(no id)" : claim.Id)}: {message}", source.Gdr, source.Section, null,
                    count ?? subjects?.Count ?? 1, [.. (subjects ?? [claim.Id]).Take(Listed)]);

            if (source.SharedAmong > 1 && noted.Add(source.Gdr))
                findings.Add(Finding(GdrSyncCodes.ClaimNotRun, $"Examples not tested: {source.SharedAmong} claims; list words in each claim."));
            if (source.Diagnostics.Count > 0)
            {
                foreach (var diagnostic in source.Diagnostics)
                    findings.Add(Finding(GdrSyncCodes.ClaimInvalid, $"{diagnostic.Message} (line {diagnostic.Line}). Fix the block; it is advisory and nothing was blocked."));
                runs.Add(Made(GdrQueryBlockStatus.Refused, GdrSyncCodes.ClaimInvalid, source.Diagnostics[0].Message));
                continue;
            }
            if (!run)
            {
                runs.Add(Made(GdrQueryBlockStatus.Skipped, null, "not run (--no-run)"));
                continue;
            }
            var outcome = Evaluate(source, projectPath, timeout, actor, parserPath, approvedPath, buildIndex, seams, projectApproved, atGrammar);
            if (outcome.Failure is { } failure)
            {
                runs.Add(Made(failure.Status, failure.Code, failure.Message));
                findings.Add(Finding(failure.Status == GdrQueryBlockStatus.Refused && failure.Code == GdrSyncCodes.ClaimInvalid ? GdrSyncCodes.ClaimInvalid : GdrSyncCodes.ClaimNotRun,
                    (failure.Code is { } c && c != GdrSyncCodes.ClaimInvalid ? c + ": " : "") + failure.Message));
                continue;
            }
            var counts = outcome.Counts!;
            var headline = $"words {counts.Words}: fits {counts.Fits}, fits unverified {counts.FitsUnverified}, does not fit {counts.DoesNotFit}, " +
                $"unknown predicted {counts.UnknownPredicted}, unknown {counts.Unknown}; support {(counts.Fits >= claim.Support ? "met" : "not met")} ({counts.Fits} of {claim.Support})" +
                (outcome.NeverChecked > 0 ? $"; never: {outcome.NeverAccepted.Count} of {outcome.NeverChecked} accepted" : "") +
                $"; approvals: {outcome.Approvals}" +
                (outcome.Outside is { NotChecked: { } why } ? $"; outside: not checked ({why})" : outcome.Outside is { } found ? $"; outside: {(found.Complete ? "" : "at least ")}{found.Count} approved word(s) not in {claim.Words} fit" +
                    (found.Examples.Count > 0 ? $" ({string.Join(", ", found.Examples)})" : "") : "") +
                (counts.Complete ? "" : "; the parse is incomplete, so the counts are lower bounds");
            runs.Add(Made(GdrQueryBlockStatus.Ok, null, headline, counts.Words, counts.Complete,
                [counts.Fits, counts.FitsUnverified, counts.DoesNotFit, counts.UnknownPredicted, counts.Unknown], outcome.NeverChecked, outcome.NeverAccepted, outcome.Approvals, outcome.Outside, counts.Tokens));
            if (outcome.Unverifiable is { } unverifiable)
                findings.Add(Finding(GdrSyncCodes.ClaimNotRun, unverifiable + " Nothing was counted against the claim."));
            if (outcome.UnlistedDoesNotFit.Count > 0)
                findings.Add(Finding(GdrSyncCodes.ClaimDoesNotFit,
                    $"{outcome.UnlistedDoesNotFit.Count} approved word(s) of {claim.Words} do not fit the claim and no Exceptions line lists them. List each under Exceptions, or change the claim or its pattern.",
                    outcome.UnlistedDoesNotFit, outcome.UnlistedDoesNotFit.Count));
            if (outcome.ExamplesNotFitting.Count > 0)
                findings.Add(Finding(GdrSyncCodes.ClaimExampleMismatch,
                    $"{outcome.ExamplesNotFitting.Count} word(s) under Examples do not fit the claim. Fix the example or the claim.", outcome.ExamplesNotFitting, outcome.ExamplesNotFitting.Count));
            if (outcome.ExceptionsFitting.Count > 0)
                findings.Add(Finding(GdrSyncCodes.ClaimExampleMismatch,
                    $"{outcome.ExceptionsFitting.Count} word(s) under Exceptions fit the claim, so they are not exceptions. Fix the Exceptions line or the claim.", outcome.ExceptionsFitting, outcome.ExceptionsFitting.Count));
            if (outcome.NeverAccepted.Count > 0)
                findings.Add(Finding(GdrSyncCodes.ClaimNeverAccepted,
                    $"{outcome.NeverAccepted.Count} of {outcome.NeverChecked} form(s) the claim says must never fit do fit it. The claim overgeneralises or its condition is wrong.",
                    outcome.NeverAccepted, outcome.NeverAccepted.Count));
        }
        return (runs, findings);
    }

    internal sealed record Failure(string Status, string? Code, string Message);

    private sealed record Counts(long Words, long Fits, long FitsUnverified, long DoesNotFit, long UnknownPredicted, long Unknown, bool Complete, long Tokens = 0);

    private sealed record Outside(long Count, IReadOnlyList<string> Examples, bool Complete, string? NotChecked = null);

    private sealed record Evaluated(Failure? Failure, Counts? Counts, IReadOnlyList<string> UnlistedDoesNotFit, IReadOnlyList<string> ExamplesNotFitting,
        IReadOnlyList<string> ExceptionsFitting, int NeverChecked, IReadOnlyList<string> NeverAccepted, string? Unverifiable = null, string? Approvals = null,
        Outside? Outside = null);

    private static Evaluated Failed(string status, string? code, string message) =>
        new(new Failure(status, code, message), null, [], [], [], 0, []);

    private static Evaluated Evaluate(GdrClaimSource source, string projectPath, TimeSpan timeout, Actor actor, string? parserPath, string? approvedPath, bool buildIndex, Seams? seams,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? projectApproved, string? atGrammar)
    {
        var claim = source.Claim;
        if (source.Words is not { } words) return Failed(GdrQueryBlockStatus.Refused, GdrSyncCodes.ClaimInvalid, $"No query has the id \"{claim.Words}\".");
        if (!QueryRunLine.TryParseRun(words.Run, out var line, out var refusal))
            return Failed(GdrQueryBlockStatus.Refused, refusal.Code, refusal.Message);
        if (line.Corpus is not { GroupBy: null } corpus)
            return Failed(GdrQueryBlockStatus.Refused, GdrSyncCodes.ClaimInvalid, $"The query \"{claim.Words}\" is not a motif query words line without --group-by.");
        if (corpus.Where is not { Length: > 0 } wordsWhere)
            return Failed(GdrQueryBlockStatus.Refused, GdrSyncCodes.ClaimInvalid, $"The query \"{claim.Words}\" needs a where expression of its own to say which words the claim speaks of.");
        var baseDirectory = GuideEvidenceRunner.BaseDirectoryOf(projectPath);
        if (!CorpusRunLine.TryResolve(corpus, baseDirectory, out var request, out var outside))
            return Failed(GdrQueryBlockStatus.Refused, outside.Code, outside.Message);
        var approved = approvedPath is null ? null : MachineScope.FullPath(approvedPath);
        if (approved is not null && !File.Exists(approved))
            return Failed(GdrQueryBlockStatus.Refused, GdrSyncCodes.ClaimInvalid, "The --approved file does not exist.");
        if (atGrammar is not null)
            request = request with { At = "file:" + atGrammar, ProjectPath = string.IsNullOrWhiteSpace(request.ProjectPath) ? request.ProjectPath : atGrammar };
        var held = approved is null && projectApproved is { Count: > 0 } ? projectApproved : null;
        var approvals = approved is not null ? "file" : held is not null ? "project" : "none";
        // The claim is about this project, so its words are split as this project splits them.
        request = request with { SplitAs = projectPath };
        // A verdict over a part of the words would be wrong either way, so a claim parses all of them.
        request = request with { Limit = WordLimit, Sum = "tokens", MaxWords = SIL.Motif.Contract.Assess.MaxWordsLimit.All.ToArgument() };

        // The fitting query below reads the same parse of every word, so one index serves both.
        var all = Run(request with { Approved = approved, ApprovedAnalyses = held, ParseAllWords = true }, timeout, actor, parserPath, buildIndex, seams, claim.Words, out var allFailure);
        if (all is null) return Failed(allFailure!.Status, allFailure.Code, allFailure.Message);
        var fitting = Run(request with { Where = $"({wordsWhere}) and ({claim.Expect})" }, timeout, actor, parserPath, buildIndex, seams, claim.Words + " + expect", out var fitFailure);
        var noneFit = fitting is null && fitFailure!.Code == RefusalCodes.QuerySeqItemUnknown && Positive(claim.Expect);
        if (fitting is null && !noneFit) return Failed(fitFailure!.Status, fitFailure.Code, fitFailure.Message);
        if (noneFit && Typo(claim.Expect, request, projectPath, seams) is { } typo) return Failed(GdrQueryBlockStatus.Refused, typo.Code, typo.Message);

        var fits = (fitting?.Rows ?? []).Select(row => Nfc(row.Form)).ToHashSet(StringComparer.Ordinal);
        var settled = (all.Approved?.Words ?? []).GroupBy(word => Nfc(word.Word), StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var complete = all.Rows.Count >= all.Matched && (fitting is null || fitting.Rows.Count >= fitting.Matched && fitting.ReadingsInfo?.Complete != false) && all.ReadingsInfo?.Complete != false &&
            all.Approved?.Complete != false;
        var corpusForms = StemSource(request, wordsWhere);
        long fit = 0, unverified = 0, doesNot = 0, predicted = 0, unknown = 0;
        var unlisted = new List<string>();
        var exceptions = source.Exceptions.Select(Nfc).ToHashSet(StringComparer.Ordinal);
        foreach (var row in all.Rows)
        {
            var form = Nfc(row.Form);
            settled.TryGetValue(form, out var judged);
            if (fits.Contains(form))
            {
                if (judged is { Kept.Count: > 0, AllApprovedKept: true, NoExtras: true }) fit++;
                else unverified++;
            }
            else if (judged is { Kept.Count: > 0 })
            {
                doesNot++;
                if (!exceptions.Contains(form)) unlisted.Add(row.Form);
            }
            else if (corpusForms?.Stem(form) is { } stem && corpusForms.Known(stem)) predicted++;
            else unknown++;
        }

        var forms = source.Examples.Concat(source.Exceptions).Concat(claim.Never).Select(Nfc).Where(form => form.Length > 0).Distinct(StringComparer.Ordinal).Take(FormLimit).ToArray();
        var examplesNot = new List<string>();
        var exceptionsFit = new List<string>();
        var neverAccepted = new List<string>();
        string? unverifiable = null;
        var neverForms = claim.Never.Select(Nfc).Where(form => form.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        if (forms.Length > 0)
        {
            using var folder = ScratchCopies.Lend("guide-claim");
            var listFile = Path.Combine(folder.Path, "forms.tsv");
            File.WriteAllText(listFile, string.Concat(forms.Select(form => form + "\t1\n")), new UTF8Encoding(false));
            var tried = Run(request with { CorpusPath = listFile, Where = claim.Expect, Sum = null, Limit = FormLimit }, timeout, actor, parserPath, buildIndex, seams,
                "the Examples, Exceptions and never forms", out var triedFailure);
            if (tried is null && triedFailure!.Code != RefusalCodes.QuerySeqItemUnknown) return Failed(triedFailure.Status, triedFailure.Code, triedFailure.Message);
            // A positive predicate over a morph no listed form has means none fits; under not or or that cannot be told.
            if (tried is null && !Positive(claim.Expect)) unverifiable = "the Examples, Exceptions and never forms could not be tested: a morph the expect names is absent from their readings.";
            else if (tried is null && !ListedParseComplete(request with { CorpusPath = listFile }, timeout, actor, parserPath, buildIndex, seams, claim.Expect))
                unverifiable = "the Examples, Exceptions and never forms could not be tested: their parse is incomplete.";
            else if (tried is not null && !ParseComplete(tried)) unverifiable = "the Examples, Exceptions and never forms could not be tested: their parse is incomplete.";
            else
            {
                var triedFit = (tried?.Rows ?? []).Select(row => Nfc(row.Form)).ToHashSet(StringComparer.Ordinal);
                examplesNot.AddRange(source.Examples.Where(form => !triedFit.Contains(Nfc(form))));
                exceptionsFit.AddRange(source.Exceptions.Where(form => triedFit.Contains(Nfc(form))));
                neverAccepted.AddRange(neverForms.Where(triedFit.Contains));
            }
        }
        var outsideFound = OutsideCheck(request, claim, all, approved, held, timeout, actor, parserPath, buildIndex, seams, complete);
        return new Evaluated(null, new Counts(all.Rows.Count, fit, unverified, doesNot, predicted, unknown, complete, all.Totals?.Tokens ?? all.Rows.Sum(row => row.Tokens)), unlisted, examplesNot.Distinct().ToArray(), exceptionsFit.Distinct().ToArray(),
            unverifiable is null ? neverForms.Length : 0, neverAccepted, unverifiable, approvals, outsideFound);
    }

    // The reverse check: approved words outside the words block, tried as a small corpus of their own.
    private static Outside? OutsideCheck(CorpusFormsRequest request, GuideClaimDefinition claim, CorpusFormsResponse all, string? approvedFile,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? held, TimeSpan timeout, Actor actor, string? parserPath, bool buildIndex, Seams? seams, bool wordsComplete)
    {
        IEnumerable<string> approvedWords;
        if (held is not null) approvedWords = held.Keys;
        else if (approvedFile is not null)
        {
            try { approvedWords = ApprovedReadingsFile.Read(approvedFile, request.FoldCase).Words.Keys; }
            catch (QueryRefusalException refusal) { return new Outside(0, [], false, refusal.Message); }
        }
        else return null;
        var inWords = all.Rows.Select(row => Nfc(row.Form)).ToHashSet(StringComparer.Ordinal);
        var outsideWords = approvedWords.Select(Nfc).Where(word => word.Length > 0 && !inWords.Contains(word)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (outsideWords.Length == 0) return new Outside(0, [], wordsComplete);
        var tried = outsideWords.Take(OutsideLimit).ToArray();
        using var folder = ScratchCopies.Lend("guide-claim-outside");
        var listFile = Path.Combine(folder.Path, "outside.tsv");
        File.WriteAllText(listFile, string.Concat(tried.Select(form => form + "\t1\n")), new UTF8Encoding(false));
        var response = Run(request with { CorpusPath = listFile, Where = claim.Expect, Sum = null, Limit = OutsideLimit, Approved = approvedFile, ApprovedAnalyses = held },
            timeout, actor, parserPath, buildIndex, seams, "the approved words outside " + claim.Words, out var failure);
        var truncated = outsideWords.Length > tried.Length;
        if (response is null)
            return failure!.Code == RefusalCodes.QuerySeqItemUnknown && Positive(claim.Expect) ? new Outside(0, [], wordsComplete && !truncated) : new Outside(0, [], false, failure.Message);
        var settled = (response.Approved?.Words ?? []).GroupBy(word => Nfc(word.Word), StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var fitting = response.Rows.Select(row => row.Form).Where(form => settled.TryGetValue(Nfc(form), out var judged) && judged is { Kept.Count: > 0, AllApprovedKept: true, NoExtras: true })
            .Order(StringComparer.Ordinal).ToArray();
        return new Outside(fitting.Length, [.. fitting.Take(Listed)], wordsComplete && !truncated && ParseComplete(response) && response.Approved?.Complete != false);
    }

    internal static CorpusFormsResponse? Run(CorpusFormsRequest request, TimeSpan timeout, Actor actor, string? parserPath, bool buildIndex, Seams? seams, string what, out Failure? failure)
    {
        failure = null;
        using var cancellation = new CancellationTokenSource();
        var work = Task.Run(() => seams?.Forms(request, cancellation.Token) ??
            CorpusQueryCommand.Forms(request, actor, parserPath, cancellation.Token, allowIndexBuild: buildIndex), CancellationToken.None);
        try
        {
            if (!work.Wait(timeout))
            {
                cancellation.Cancel();
                failure = new Failure(GdrQueryBlockStatus.Failed, null, $"timed out after {timeout.TotalSeconds:0.#} s (--timeout) running {what}");
                return null;
            }
        }
        catch (AggregateException exception)
        {
            var cause = exception.GetBaseException();
            failure = new Failure(GdrQueryBlockStatus.Failed, null, cause.GetType().Name + ": " + cause.Message);
            return null;
        }
        var outcome = work.Result;
        if (outcome.Succeeded && outcome.Value is { } response) return response;
        var refused = outcome.Refusal;
        failure = refused?.Code == RefusalCodes.QueryParseIndexCold
            ? new Failure(GdrQueryBlockStatus.NotBuilt, refused.Code, $"{what}: the parse index is not built; run motif guide check --claims --build")
            : new Failure(GdrQueryBlockStatus.Refused, refused?.Code, $"{what}: {refused?.Message ?? "the query gave no answer."}");
        return null;
    }

    // The words pattern's (?<stem>...) group, read back over the corpus's own words.
    private sealed record Stems(Regex Pattern, HashSet<string> Corpus)
    {
        public string? Stem(string form)
        {
            var match = Pattern.Match(form);
            return match.Success && match.Groups["stem"] is { Success: true, Length: > 0 } group ? group.Value : null;
        }

        public bool Known(string stem) => Corpus.Contains(stem);
    }

    private static Stems? StemSource(CorpusFormsRequest request, string where)
    {
        var pattern = PatternRegex.Matches(where).Select(match => match.Groups["double"].Success ? match.Groups["double"].Value : match.Groups["single"].Value)
            .FirstOrDefault(text => text.Contains("(?<stem>", StringComparison.Ordinal));
        if (pattern is null) return null;
        try
        {
            var regex = new Regex(Nfc(pattern.Replace("\\\"", "\"", StringComparison.Ordinal)), RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            var list = CorpusWordList.LoadMany(CorpusWordList.SplitSources(request.CorpusPath!.Replace('\n', ',')),
                FieldWorksWordSplitter.For(request.SplitAs ?? request.ProjectPath, new CorpusOptions(request.FoldCase)), out _);
            return new Stems(regex, list.Words.Select(word => Nfc(word.Form)).ToHashSet(StringComparer.Ordinal));
        }
        catch (Exception exception) when (exception is ArgumentException or CorpusFormatException or IOException or RegexMatchTimeoutException) { return null; }
    }

    private static readonly Regex PatternRegex = new("""form\s*~\s*(?:"(?<double>(?:[^"\\]|\\.)*)"|'(?<single>[^']*)')""", RegexOptions.CultureInvariant);

    // A negated probe is refused as incomplete first, so the refusal that returns tells whether the parse is whole.
    private static bool ListedParseComplete(CorpusFormsRequest request, TimeSpan timeout, Actor actor, string? parserPath, bool buildIndex, Seams? seams, string expect)
    {
        var probe = Run(request with { Where = $"not ({expect})", Sum = null, Limit = FormLimit }, timeout, actor, parserPath, buildIndex, seams, "the listed forms", out var failure);
        return probe is null ? failure?.Code == RefusalCodes.QuerySeqItemUnknown : ParseComplete(probe);
    }

    private static bool ParseComplete(CorpusFormsResponse? response) =>
        response is not null && response.ReadingsInfo?.Complete != false && response.Rows.Count >= response.Matched;

    private static Failure? Typo(string expect, CorpusFormsRequest request, string projectPath, Seams? seams)
    {
        if (!QueryExprText.TryParse(expect, out var expr, out _)) return null;
        var catalog = seams?.Catalog ?? MorphCatalog.Load(request.ProjectPath ?? projectPath, QueryState.FilePathOf(request.At) ?? request.GrammarPath, out _);
        if (catalog is null) return null;
        foreach (var item in MorphSeqSupport.ItemsOf(expr).Where(item => item.Kind == "class" && !catalog.Names(item)))
        {
            var refusal = MorphSeqRefusals.ItemUnknown(item, true).Refusal;
            return new Failure(GdrQueryBlockStatus.Refused, refusal.Code, refusal.Message);
        }
        return null;
    }

    private static bool Positive(string expect) => !NegatingWord.IsMatch(expect);

    private static readonly Regex NegatingWord = new(@"\b(not|or)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static string Nfc(string text) => text.Normalize(NormalizationForm.FormC);

    private static string Place(string gdr, string? section) => string.IsNullOrEmpty(section) ? gdr : $"{gdr}, {section}";
}
