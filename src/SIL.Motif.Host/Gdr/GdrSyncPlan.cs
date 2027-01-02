using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Host.Gdr;

/// <summary>
/// A Guide check read from a project (<see cref="GdrSyncChecker.Read"/>) whose example words are not judged yet. It
/// holds no project object, so it can be judged after the project is closed.
/// </summary>
public sealed class GdrSyncPlan
{
    internal sealed record Example(string Word, string WritingSystem, Guid[][] Cited);

    internal sealed record ExampleGroup(string Gdr, string? Section, bool MustNotParse, IReadOnlyList<Example> Examples);

    private enum Verdict { Parses, DoesNotParse, NotMeasured }

    private readonly LowercasePass _casing;
    private readonly IReadOnlyDictionary<string, string> _spellings;
    private readonly IReadOnlyList<ExampleGroup> _groups;
    private readonly IReadOnlyList<GdrSyncFinding> _findings;
    private readonly int _examplesAt;
    private readonly IReadOnlyList<GdrCoverageKind> _coverage;
    private readonly int _records;
    private readonly int _sections;
    private readonly int _links;

    internal GdrSyncPlan(LowercasePass casing, IReadOnlyDictionary<string, string> spellings,
        IReadOnlyList<ExampleGroup> groups, IReadOnlyList<GdrSyncFinding> findings, int examplesAt,
        IReadOnlyList<GdrCoverageKind> coverage, int records, int sections, int links) =>
        (_casing, _spellings, _groups, _findings, _examplesAt, _coverage, _records, _sections, _links) =
        (casing, spellings, groups, findings, examplesAt, coverage, records, sections, links);

    /// <summary>The writing system a parse of no stated writing system was made in.</summary>
    public string DefaultWritingSystem => _casing.WritingSystemId ?? "";

    /// <summary>Appends extra findings and coverage after the example-word findings.</summary>
    internal GdrSyncPlan WithExtras(IReadOnlyList<GdrSyncFinding> findings, IReadOnlyList<GdrCoverageKind> coverage) =>
        new(_casing, _spellings, _groups, [.. _findings, .. findings], _examplesAt,
            [.. _coverage, .. coverage], _records, _sections, _links);

    /// <summary>
    /// The words (including lowercase variants) this plan will ask <see cref="IGdrExampleEvidence"/> for, grouped by
    /// writing system.
    /// </summary>
    public IReadOnlyDictionary<string, string[]> AskedByWritingSystem() =>
        _groups.SelectMany(group => group.Examples).GroupBy(example => example.WritingSystem)
            .ToDictionary(system => system.Key, system => system.Select(example => _spellings[example.Word])
                .SelectMany(form => _casing.LowercaseOf(form) is { } lower ? [form, lower] : new[] { form })
                .Distinct(StringComparer.Ordinal).ToArray());

    /// <summary>
    /// The example words (and their lowercase variants) for which <paramref name="evidence"/> does not yet settle a
    /// verdict.
    /// </summary>
    public IReadOnlyList<string> UnmeasuredWords(IGdrExampleEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        var asked = AskedByWritingSystem();
        var bySystem = asked.ToDictionary(system => system.Key, system => evidence.Read(system.Value, system.Key));
        var missing = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in _groups)
            foreach (var example in group.Examples)
            {
                var form = _spellings[example.Word];
                var side = bySystem[example.WritingSystem];
                if (Read(side, form).Verdict != Verdict.NotMeasured) continue;
                if (seen.Add(form)) missing.Add(form);
                if (_casing.LowercaseOf(form) is { } lower && seen.Add(lower)) missing.Add(lower);
            }
        return missing;
    }

    /// <summary>
    /// The check, with each example word judged by <paramref name="evidence"/>. A Trial passes its candidate's results
    /// there and its Baseline's as <paramref name="before"/>, so a word the change breaks is told apart from one that
    /// did not parse before either.
    /// </summary>
    public GdrCheckResponse Judge(IGdrExampleEvidence evidence, IGdrExampleEvidence? before = null,
        string? unmeasuredSubject = null, string? unmeasuredReason = null)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        var asked = AskedByWritingSystem();
        var afterBySystem = asked.ToDictionary(system => system.Key, system => evidence.Read(system.Value, system.Key));
        var earlierBySystem = before is null ? null
            : asked.ToDictionary(system => system.Key, system => before.Read(system.Value, system.Key));
        var found = new List<GdrSyncFinding>();
        var checkedWords = new HashSet<string>(StringComparer.Ordinal);
        var assessments = new List<string>();
        foreach (var group in _groups)
        {
            var notParsing = new List<string>();
            var stops = new List<string>();
            var neverDid = new List<string>();
            var notBefore = new List<string>();
            var changed = new List<string>();
            var nowParses = new List<string>();
            var unverified = new List<string>();
            foreach (var example in group.Examples)
            {
                var word = example.Word;
                var (verdict, reading) = Read(afterBySystem[example.WritingSystem], _spellings[word]);
                if (verdict == Verdict.NotMeasured)
                {
                    unverified.Add(word);
                    continue;
                }
                checkedWords.Add(word);
                if (!assessments.Contains(reading!.AssessmentId)) assessments.Add(reading.AssessmentId);
                if (group.MustNotParse)
                {
                    if (verdict == Verdict.Parses) nowParses.Add(word);
                }
                else if (verdict == Verdict.Parses)
                {
                    if (!UsesCited(example.Cited, reading.Analyses)) changed.Add(word);
                }
                else if (earlierBySystem is null) notParsing.Add(word);
                else
                {
                    var was = Read(earlierBySystem[example.WritingSystem], _spellings[word]).Verdict;
                    (was == Verdict.Parses ? stops : was == Verdict.DoesNotParse ? neverDid : notBefore).Add(word);
                }
            }
            void Add(string code, List<string> words, string tail) =>
                GdrSyncChecker.Add(found, code, words, group.Gdr, group.Section, tail);
            Add(GdrSyncCodes.ExampleNotParsing, notParsing,
                "example word(s) no longer parse. Re-read them from the grammar and fix the rule or the example. " +
                "If a form is intentionally ungrammatical, prefix it with '*' (e.g. *form) or list it under 'False parses' or 'Does not parse' instead of 'Examples'. " +
                "Wrap a stored shape in slashes (/form/) to skip surface-word testing.");
            Add(GdrSyncCodes.ExampleStopsParsing, stops,
                "example word(s) stop parsing with this change. Fix the change, or the example if the grammar is now right.");
            Add(GdrSyncCodes.ExampleNotParsing, neverDid,
                "example word(s) do not parse with this change and did not parse before it either. " +
                "If a form is intentionally ungrammatical, prefix it with '*' (e.g. *form) or list it under 'False parses' or 'Does not parse' instead of 'Examples'. " +
                "Wrap a stored shape in slashes (/form/) to skip surface-word testing.");
            Add(GdrSyncCodes.ExampleNotParsing, notBefore,
                "example word(s) do not parse with this change; the Baseline did not measure them. " +
                "If a form is intentionally ungrammatical, prefix it with '*' (e.g. *form) or list it under 'False parses' or 'Does not parse' instead of 'Examples'. " +
                "Wrap a stored shape in slashes (/form/) to skip surface-word testing.");
            Add(GdrSyncCodes.ExampleAnalysisChanged, changed,
                "example word(s) parse, but no analysis uses the morphemes the example row cites. Update the row or the grammar.");
            Add(GdrSyncCodes.ExampleNowParses, nowParses,
                "word(s) listed as not parsing now parse. Update the section or the rule that lets them through.");
            Add(GdrSyncCodes.ExampleUnverified, unverified, before is not null
                ? "example word(s) were not measured by this Trial: not among its words, or the parser stopped before an answer."
                : unmeasuredReason is not null
                    ? $"example word(s) were not measured on {unmeasuredSubject ?? "this grammar"}: {unmeasuredReason}"
                    : unmeasuredSubject is null
                        ? "example word(s) were not measured: no parse of them by this Baseline's grammar. Run " +
                          "'assess <project> --words <file>' on them; nothing was parsed."
                        : $"example word(s) were not measured: no parse of them by {unmeasuredSubject}.");
        }
        var findings = _findings.ToList();
        findings.InsertRange(_examplesAt, found);
        var counts = new GdrSyncCounts(_records, _sections, _links, _spellings.Count, checkedWords.Count, assessments);
        return new GdrCheckResponse(true, GdrSyncChecker.InSync(findings), _coverage, findings, counts)
            { NotMeasured = GdrSyncChecker.NotMeasured(findings) };
    }

    // A word does not parse only when its own search and its lowercase form's both finished without an analysis.
    private (Verdict Verdict, GdrExampleReading? Reading) Read(IReadOnlyDictionary<string, GdrExampleReading> side,
        string word)
    {
        var (own, lowered) = _casing.AnswersFor(word,
            form => side.GetValueOrDefault(form) is { Conclusive: true } reading ? reading : null, reading => reading.Parsed);
        if (own is { Parsed: true }) return (Verdict.Parses, own);
        if (lowered is { Parsed: true }) return (Verdict.Parses, lowered);
        return own is null || (lowered is null && _casing.LowercaseOf(word) is not null)
            ? (Verdict.NotMeasured, null)
            : (Verdict.DoesNotParse, own);
    }

    private static bool UsesCited(Guid[][] claims, IReadOnlyList<IReadOnlyList<Guid>> analyses) =>
        claims.Length == 0 || analyses.Any(analysis => claims.All(claim => claim.Any(analysis.Contains)));
}
