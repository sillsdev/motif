using System.Text;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Responses;
using SIL.TextEditing;
using SIL.TextEditing.Markdown;
using SIL.TextEditing.LCModel;

namespace SIL.Motif.Host.Gdr;

/// <summary>
/// What the latest stored Trial or Assessment row says about one word. <paramref name="Parsed"/> is whether it has an
/// analysis; <paramref name="Conclusive"/> is false for a timed-out, capped or skipped word, which settles nothing.
/// <paramref name="Analyses"/> lists the morpheme and rule ids of each analysis.
/// </summary>
public sealed record GdrExampleReading(string AssessmentId, bool Parsed, bool Conclusive, IReadOnlyList<IReadOnlyList<Guid>> Analyses);

/// <summary>Stored parse results for example words. Reads rows already in the store; it never parses.</summary>
public interface IGdrExampleEvidence
{
    /// <summary>The newest reading of each word that has one, keyed by the word as asked.</summary>
    IReadOnlyDictionary<string, GdrExampleReading> Read(IReadOnlyCollection<string> words);
}

/// <summary>A passed hypothesis's link to a Guide section, from the ledger (ADR 0011).</summary>
public sealed record GdrLedgerLink(string HypothesisId, string GdrId, string? Section);

/// <summary>One <c>motif-query</c> block of the Guide, with the section it sits in and the problems the block parser found in it.</summary>
/// <param name="Gdr">The section number of the record.</param>
/// <param name="Section">The heading it sits under; null before the first heading.</param>
/// <param name="Query">The block; null for a problem that belongs to no query block (a <c>motif-show</c> naming no query).</param>
/// <param name="Diagnostics">What the parser reported about this block.</param>
public sealed record GdrQueryBlockSource(string Gdr, string? Section, GuideQueryDefinition? Query, IReadOnlyList<GuideBlockDiagnostic> Diagnostics);

/// <summary>One <c>motif-claim</c> block of the Guide with the words its section lists under Examples and Exceptions.</summary>
/// <param name="Gdr">The section number of the record.</param>
/// <param name="Section">The heading it sits under; null before the first heading.</param>
/// <param name="Claim">The block.</param>
/// <param name="Words">The <c>motif-query</c> block its <c>words</c> key names, in the same section; null when there is none.</param>
/// <param name="Diagnostics">What the parser reported about this block.</param>
/// <param name="Examples">The vernacular words under the record's Examples headings.</param>
/// <param name="Exceptions">The vernacular words under the record's Exceptions headings.</param>
public sealed record GdrClaimSource(string Gdr, string? Section, GuideClaimDefinition Claim, GuideQueryDefinition? Words,
    IReadOnlyList<GuideBlockDiagnostic> Diagnostics, IReadOnlyList<string> Examples, IReadOnlyList<string> Exceptions,
    int SharedAmong = 0);

/// <summary>
/// The Guide check (ADR 0005). One pass over the grammar's rules and affix processes, one over the records' paragraphs
/// and runs, one batched read of example words: O(rules + sections + examples). It never opens a unit of work and never parses.
/// </summary>
public static class GdrSyncChecker
{
    private const int SubjectCap = 10;

    private static readonly string[] NegativeHeadings = ["false parses", "does not parse"];

    private static readonly char[] TrimmedPunctuation =
        ['.', ',', ';', ':', '!', '?', '(', ')', '[', ']', '{', '}', '"', '\'', '‘', '’', '“', '”', '/', '\\', '|', '<', '>'];

    /// <summary>
    /// The <c>motif-query</c> blocks of every section, in Guide order, each with the block parser's problems. It reads text only: nothing
    /// is run. A <c>motif-show</c> problem with no query block comes back as a source with no query.
    /// </summary>
    public static IReadOnlyList<GdrQueryBlockSource> ReadQueryBlocks(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var vernacular = cache.ServiceLocator.WritingSystems.VernacularWritingSystems.Select(ws => ws.Handle).ToHashSet();
        var sources = new List<GdrQueryBlockSource>();
        foreach (var record in GdrReader.ReadStructure(cache))
            foreach (var section in Sections(record, vernacular))
            {
                if (!section.Texts.Any(text => text.Contains("```", StringComparison.Ordinal))) continue;
                var blocks = GuideQueryBlocks.Parse(string.Join("\n", section.Texts));
                var place = section.Title.Length == 0 ? null : section.Title;
                foreach (var query in blocks.Queries)
                    sources.Add(new GdrQueryBlockSource(section.Gdr, place, query, [.. blocks.Diagnostics.Where(d => d.Span == query.Span)]));
                var orphans = blocks.Diagnostics.Where(d => !blocks.Queries.Any(query => query.Span == d.Span) && !blocks.Claims.Any(claim => claim.Span == d.Span)).ToArray();
                if (orphans.Length > 0) sources.Add(new GdrQueryBlockSource(section.Gdr, place, null, orphans));
            }
        return sources;
    }

    /// <summary>The Frame the Guide holds, read from text only; null when the Guide has no Frame part.</summary>
    public static GuideFrame? ReadFrame(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        return GdrReader.FrameParagraphs(cache) is { } paragraphs ? GuideFrame.Parse(paragraphs) : null;
    }

    /// <summary>
    /// The <c>motif-claim</c> blocks of every section, in Guide order, each with the block parser's problems and the words its record lists
    /// under Examples and Exceptions. It reads text only: nothing is run.
    /// </summary>
    public static IReadOnlyList<GdrClaimSource> ReadClaimBlocks(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var vernacular = cache.ServiceLocator.WritingSystems.VernacularWritingSystems.Select(ws => ws.Handle).ToHashSet();
        var sources = new List<GdrClaimSource>();
        foreach (var record in GdrReader.ReadStructure(cache))
        {
            var sections = Sections(record, vernacular).ToList();
            string[] WordsUnder(string heading) => [.. sections.Where(section => Normal(section.Title).StartsWith(heading, StringComparison.Ordinal))
                .SelectMany(section => section.Paragraphs).SelectMany(paragraph => paragraph.Words).Distinct(StringComparer.Ordinal)];
            var examples = WordsUnder("examples");
            var exceptions = WordsUnder("exceptions");
            var parsed = sections.Where(section => section.Texts.Any(text => text.Contains("```", StringComparison.Ordinal)))
                .Select(section => (Section: section, Blocks: GuideQueryBlocks.Parse(string.Join("\n", section.Texts)))).ToList();
            var inRecord = parsed.Sum(item => item.Blocks.Claims.Count);
            foreach (var (section, blocks) in parsed)
            {
                var place = section.Title.Length == 0 ? null : section.Title;
                var shared = inRecord == 1;
                foreach (var claim in blocks.Claims)
                    sources.Add(new GdrClaimSource(section.Gdr, place, claim, blocks.Queries.FirstOrDefault(query => query.Id == claim.Words),
                        [.. blocks.Diagnostics.Where(d => d.Span == claim.Span)], shared ? examples : [], shared ? exceptions : [],
                        shared ? 0 : inRecord));
            }
        }
        return sources;
    }

    /// <summary>
    /// Each Guide record's key, as a claim or a finding names it (its section number, or its title when it has none), with its title, in Guide order.
    /// It reads text only.
    /// </summary>
    public static IReadOnlyList<(string Gdr, string Title)> ReadRecordKeys(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        return [.. GdrReader.ReadStructure(cache).Select(record => (record.Label, record.Title))];
    }

    /// <summary>
    /// Each Guide record's key, its id and how many judgement calls its Discussion records under a Decisions heading (<see cref="GuideDecisions"/>),
    /// in Guide order. It reads text only.
    /// </summary>
    public static IReadOnlyList<(string Gdr, Guid Id, int Decisions)> ReadDecisions(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        return [.. GdrReader.ReadStructure(cache).Select(record => (record.Label, record.Guid,
            GuideDecisions.Count(record.Paragraphs.Select(paragraph => ((string?)paragraph.StyleName, paragraph.Contents.Text ?? "")))))];
    }

    /// <summary>The ids of every object a Guide paragraph links to. It reads text only.</summary>
    public static IReadOnlySet<Guid> LinkedObjects(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var vernacular = cache.ServiceLocator.WritingSystems.VernacularWritingSystems.Select(ws => ws.Handle).ToHashSet();
        return GdrReader.ReadStructure(cache).SelectMany(record => Sections(record, vernacular))
            .SelectMany(section => section.Paragraphs).SelectMany(paragraph => paragraph.Links).ToHashSet();
    }

    /// <summary>Whether a Guide link names <paramref name="item"/> or an object that owns it, as the Guide check counts coverage.</summary>
    public static bool IsLinked(ICmObject item, IReadOnlySet<Guid> linked)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(linked);
        return IsCovered(item, linked);
    }

    /// <summary>Whether a finding code is advisory-only and does not mark the Guide out of sync.</summary>
    public static bool IsAdvisoryOnly(string code) =>
        code is GdrSyncCodes.FrameMissing or GdrSyncCodes.FrameSlotConflict
            or GdrSyncCodes.SoundRuleNoSource or GdrSyncCodes.SoundsPartNotFirst
            or GdrSyncCodes.SectionStale;

    /// <summary>Checks the records of <paramref name="cache"/>.</summary>
    public static GdrCheckResponse Check(LcmCache cache, IGdrExampleEvidence evidence, IReadOnlyList<GdrLedgerLink> ledger)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(ledger);
        var findings = new List<GdrSyncFinding>();
        var records = GdrReader.ReadStructure(cache);
        var vernacular = cache.ServiceLocator.WritingSystems.VernacularWritingSystems.Select(ws => ws.Handle).ToHashSet();
        var repository = cache.ServiceLocator.ObjectRepository;

        var sections = new List<Section>();
        foreach (var record in records) sections.AddRange(Sections(record, vernacular));
        var linked = new HashSet<Guid>();
        var linkCount = 0;
        foreach (var guid in sections.SelectMany(section => section.Paragraphs).SelectMany(paragraph => paragraph.Links))
        {
            linkCount++;
            linked.Add(guid);
        }

        // (b) a link whose object is gone.
        foreach (var group in sections.GroupBy(section => (section.Gdr, section.Title)))
        {
            var missing = group.SelectMany(section => section.Paragraphs).SelectMany(paragraph => paragraph.Links)
                .Where(guid => !repository.TryGetObject(guid, out _)).Distinct().ToArray();
            if (missing.Length == 0) continue;
            findings.Add(new GdrSyncFinding(GdrSyncCodes.CitesMissingObject,
                $"{Place(group.Key.Gdr, group.Key.Title)} cites {missing.Length} object(s) that are no longer in the project. " +
                "Remove the link or point it at the object that replaced it.",
                group.Key.Gdr, group.Key.Title.Length == 0 ? null : group.Key.Title, null, missing.Length,
                missing.Take(SubjectCap).Select(guid => guid.ToString("D")).ToArray()));
        }

        // The ledger's own links: a passed hypothesis names a Guide section and heading that must still exist.
        foreach (var link in ledger)
        {
            var record = records.FirstOrDefault(candidate => string.Equals(candidate.Abbreviation, link.GdrId, StringComparison.OrdinalIgnoreCase));
            if (record is not null && (string.IsNullOrWhiteSpace(link.Section) ||
                SectionExists(record, sections.Where(section => section.Gdr == record.Label), link.Section!))) continue;
            findings.Add(new GdrSyncFinding(GdrSyncCodes.LedgerLinkMissing, record is null
                ? $"{link.HypothesisId} names {link.GdrId}, which the project does not hold. Link the hypothesis to a record that exists."
                : $"{link.HypothesisId} names section '{link.Section}' of {record.Label}, which has no such heading. Add the section or relink.",
                record?.Label ?? link.GdrId, record is null ? null : link.Section, null, 1, [link.HypothesisId]));
        }

        // (a) a rule or affix process no record links, directly or through its owner.
        var coverage = new List<GdrCoverageKind>();
        var anyUncovered = false;
        foreach (var kind in Subjects(cache).GroupBy(subject => subject.Kind))
        {
            var all = kind.ToArray();
            var uncovered = all.Where(subject => !IsCovered(subject.Object, linked)).ToArray();
            coverage.Add(new GdrCoverageKind(kind.Key, all.Length, all.Length - uncovered.Length));
            if (uncovered.Length == 0) continue;
            anyUncovered = true;
            findings.Add(new GdrSyncFinding(GdrSyncCodes.ObjectUncovered,
                $"{uncovered.Length} of {all.Length} {Plural(kind.Key)} have no Guide section. Add a section that links them, " +
                "or link them from the section that already describes them.",
                null, null, kind.Key, uncovered.Length, uncovered.Take(SubjectCap).Select(subject => subject.Name).ToArray()));
        }
        if (anyUncovered && records.Count == 0)
            findings.Insert(0, new GdrSyncFinding(GdrSyncCodes.NoRecords,
                "The project has no Grammar Guide list, so no rule has a section. Create the first with 'guide add --title <text>', apply it, then capture a Baseline (ADR 0005).",
                null, null, null, 0, []));

        AddInterlinear(findings, sections, cache);

        // (c) examples against the stored rows.
        var examples = sections.Where(section => section.Expectation != Expectation.None)
            .SelectMany(section => section.Paragraphs.SelectMany(paragraph => paragraph.Words.Select(word => (section, paragraph, word))))
            .ToArray();
        var distinct = examples.Select(example => example.word).Distinct(StringComparer.Ordinal).ToArray();
        var readings = distinct.Length == 0 ? new Dictionary<string, GdrExampleReading>() : evidence.Read(distinct);
        var checkedWords = new HashSet<string>(StringComparer.Ordinal);
        var assessments = new List<string>();
        foreach (var group in examples.GroupBy(example => (example.section.Gdr, example.section.Title, example.section.Expectation)))
        {
            var notParsing = new List<string>();
            var changed = new List<string>();
            var nowParses = new List<string>();
            var unverified = new List<string>();
            foreach (var (_, paragraph, word) in group.DistinctBy(example => (example.word, example.paragraph)))
            {
                if (!readings.TryGetValue(word, out var reading) || !reading.Conclusive)
                {
                    unverified.Add(word);
                    continue;
                }
                checkedWords.Add(word);
                if (!assessments.Contains(reading.AssessmentId)) assessments.Add(reading.AssessmentId);
                if (group.Key.Expectation == Expectation.Parses)
                {
                    if (!reading.Parsed) notParsing.Add(word);
                    else if (!UsesCited(repository, paragraph.Links, reading.Analyses)) changed.Add(word);
                }
                else if (reading.Parsed) nowParses.Add(word);
            }
            var section = group.Key.Title.Length == 0 ? null : group.Key.Title;
            Add(findings, GdrSyncCodes.ExampleNotParsing, notParsing, group.Key.Gdr, section,
                "example word(s) no longer parse. Re-read them from the grammar and fix the rule or the example.");
            Add(findings, GdrSyncCodes.ExampleAnalysisChanged, changed, group.Key.Gdr, section,
                "example word(s) parse, but no analysis uses the morphemes the example row cites. Update the row or the grammar.");
            Add(findings, GdrSyncCodes.ExampleNowParses, nowParses, group.Key.Gdr, section,
                "word(s) listed as not parsing now parse. Update the section or the rule that lets them through.");
            Add(findings, GdrSyncCodes.ExampleUnverified, unverified, group.Key.Gdr, section,
                "example word(s) have no conclusive Trial or Assessment row. Include them in the next Trial's words; nothing was parsed.");
        }

        if (GdrReader.UsesOldListName(cache))
            findings.Insert(0, new GdrSyncFinding(GdrSyncCodes.ListOldName,
                $"The list is still named '{GdrReader.OldListName}'. Motif reads it, but rename it to '{GdrReader.ListName}' in FieldWorks (Lists > rename).",
                null, null, null, 0, []));

        AddSoundRuleSourceAdvice(findings, cache, records);
        AddSoundsPartOrderAdvice(findings, cache);

        var counts = new GdrSyncCounts(records.Count, sections.Count(section => section.Title.Length > 0), linkCount,
            distinct.Length, checkedWords.Count, assessments);
        return new GdrCheckResponse(true, findings.All(finding => IsAdvisoryOnly(finding.Code)), coverage, findings, counts);
    }

    private const string OurOwnAnalysisMarker = "our own analysis";

    private static void AddSoundRuleSourceAdvice(List<GdrSyncFinding> findings, LcmCache cache, IReadOnlyList<GdrStructure> records)
    {
        var phonRules = cache.LangProject.PhonologicalDataOA?.PhonRulesOS?
            .ToDictionary(rule => rule.Guid, rule => Name(cache, rule.Name, "unnamed rule"));
        if (phonRules is null || phonRules.Count == 0 || records.Count == 0) return;

        var cited = GdrSourceReader.Citations(cache).Select(item => item.Section).ToHashSet();
        foreach (var record in records)
        {
            var linkedRules = new List<string>();
            var seen = new HashSet<Guid>();
            var saysOwnAnalysis = false;
            foreach (var paragraph in record.Paragraphs)
            {
                var text = paragraph.Contents.Text ?? "";
                if (!saysOwnAnalysis && text.Contains(OurOwnAnalysisMarker, StringComparison.OrdinalIgnoreCase))
                    saysOwnAnalysis = true;
                for (var run = 0; run < paragraph.Contents.RunCount; run++)
                {
                    var data = paragraph.Contents.get_Properties(run).GetStrPropValue((int)FwTextPropType.ktptObjData);
                    if (string.IsNullOrEmpty(data) || DefaultObjectMapper.Instance.Describe(data) is not { Guid: { } guid } link ||
                        link.Kind == MarkdownObjectKind.Picture || !phonRules.TryGetValue(guid, out var ruleName) || !seen.Add(guid))
                        continue;
                    linkedRules.Add(ruleName);
                }
            }
            if (linkedRules.Count == 0 || cited.Contains(record.Guid) || saysOwnAnalysis) continue;
            var shown = linkedRules.Take(SubjectCap).ToArray();
            var names = string.Join(", ", shown) + (linkedRules.Count > SubjectCap ? ", ..." : "");
            findings.Add(new GdrSyncFinding(GdrSyncCodes.SoundRuleNoSource,
                $"{record.Label}: {linkedRules.Count} phonological rule(s) ({names}) have no typed source and do not say \"{OurOwnAnalysisMarker}\". " +
                $"Link a source with 'guide source link', or write \"{OurOwnAnalysisMarker}\" with the reason.",
                record.Label, null, null, linkedRules.Count, shown));
        }
    }

    private static void AddSoundsPartOrderAdvice(List<GdrSyncFinding> findings, LcmCache cache)
    {
        if (GdrReader.FirstPartTitle(cache) is not { Length: > 0 } firstPart || IsSoundsPart(firstPart)) return;
        findings.Add(new GdrSyncFinding(GdrSyncCodes.SoundsPartNotFirst,
            $"The first Guide part is '{firstPart}', not the sounds part ('Sounds and spelling'). Move Sounds and spelling first.",
            null, firstPart, null, 1, [firstPart]));
    }

    private static bool IsSoundsPart(string title) =>
        title.Contains("sound", StringComparison.OrdinalIgnoreCase) ||
        title.Contains("orthograph", StringComparison.OrdinalIgnoreCase) ||
        title.Contains("phonolog", StringComparison.OrdinalIgnoreCase);

    // Interlinear blocks (ADR 0005): morphemes the lexicon lacks, and lines that do not pair up.
    private static void AddInterlinear(List<GdrSyncFinding> findings, List<Section> sections, LcmCache cache)
    {
        var parsed = sections.Select(section => (section, result: GuideInterlinear.ParseStored(section.Texts))).Where(item => item.result.Blocks.Count > 0 || item.result.Diagnostics.Count > 0).ToArray();
        if (parsed.Length == 0) return;
        HashSet<string>? lexicon = null;
        foreach (var group in parsed.GroupBy(item => (item.section.Gdr, item.section.Title)))
        {
            var section = group.Key.Title.Length == 0 ? null : group.Key.Title;
            var unknown = new List<string>();
            var misaligned = new List<string>();
            foreach (var (_, result) in group)
            {
                foreach (var diagnostic in result.Diagnostics)
                    misaligned.Add($"{diagnostic.Message}");
                foreach (var block in result.Blocks)
                    foreach (var column in block.Columns)
                        foreach (var piece in column.MorphemePieces)
                        {
                            lexicon ??= LexiconForms(cache);
                            if (!lexicon.Contains(LexiconKey(piece)) && !unknown.Contains(piece)) unknown.Add(piece);
                        }
            }
            Add(findings, GdrSyncCodes.InterlinearUnknownMorpheme, unknown, group.Key.Gdr, section,
                "interlinear morpheme(s) match no form in the lexicon. Add the entry or allomorph, or correct the example.");
            Add(findings, GdrSyncCodes.InterlinearMisaligned, misaligned, group.Key.Gdr, section,
                "interlinear problem(s): the lines do not pair up token for token and morpheme for gloss. Fix the example.");
        }
    }

    private static HashSet<string> LexiconForms(LcmCache cache)
    {
        var forms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var form in cache.ServiceLocator.GetInstance<IMoFormRepository>().AllInstances())
            foreach (var ws in form.Form.AvailableWritingSystemIds)
                if (form.Form.get_String(ws).Text is { Length: > 0 } text) forms.Add(LexiconKey(text));
        return forms;
    }

    private static string LexiconKey(string text) =>
        TextNormalizer.Normalize(text.Trim('-', '=', '~', '*', ' '), NormalizationForm.FormC).ToLowerInvariant();

    private static void Add(List<GdrSyncFinding> findings, string code, List<string> words, string gdr, string? section, string tail)
    {
        if (words.Count == 0) return;
        findings.Add(new GdrSyncFinding(code, $"{Place(gdr, section)}: {words.Count} {tail}", gdr, section, null, words.Count,
            words.Take(SubjectCap).ToArray()));
    }

    private static string Place(string gdr, string? section) => string.IsNullOrEmpty(section) ? gdr : $"{gdr}, {section}";

    private static string Plural(string kind) => kind.EndsWith('s') ? kind : kind + "s";

    private static bool SectionExists(GdrStructure record, IEnumerable<Section> sections, string wanted)
    {
        var name = Normal(wanted);
        return name == Normal(record.Title) || name == "abstract" || sections.Any(section => Normal(section.Title) == name);
    }

    private static string Normal(string text) => text.Trim().TrimEnd(':').Trim().ToLowerInvariant();

    // Only cited morphemes are claims a stored row can test; rules and categories leave no id in an analysis.
    private static bool UsesCited(ICmObjectRepository repository, IReadOnlyList<Guid> links, IReadOnlyList<IReadOnlyList<Guid>> analyses)
    {
        var claims = new List<Guid[]>();
        foreach (var guid in links.Distinct())
        {
            if (!repository.TryGetObject(guid, out var item)) continue;
            switch (item)
            {
                case ILexEntry entry: claims.Add(EntryIds(entry)); break;
                case IMoForm form when form.Owner is ILexEntry owner: claims.Add([form.Guid, owner.Guid]); break;
                case IMoMorphSynAnalysis msa when msa.Owner is ILexEntry owner: claims.Add([msa.Guid, owner.Guid]); break;
                case ILexSense sense: claims.Add(SenseIds(sense)); break;
            }
        }
        return claims.Count == 0 || analyses.Any(analysis => claims.All(claim => claim.Any(analysis.Contains)));
    }

    private static Guid[] SenseIds(ILexSense sense)
    {
        var ids = new List<Guid> { sense.Guid, sense.Entry.Guid };
        if (sense.MorphoSyntaxAnalysisRA is { } msa)
        {
            ids.Add(msa.Guid);
        }
        else
        {
            if (sense.Entry.LexemeFormOA is { } lexeme) ids.Add(lexeme.Guid);
            foreach (var alternate in sense.Entry.AlternateFormsOS) ids.Add(alternate.Guid);
        }
        return [.. ids];
    }

    private static Guid[] EntryIds(ILexEntry entry)
    {
        var ids = new List<Guid> { entry.Guid };
        if (entry.LexemeFormOA is { } lexeme) ids.Add(lexeme.Guid);
        foreach (var alternate in entry.AlternateFormsOS) ids.Add(alternate.Guid);
        foreach (var msa in entry.MorphoSyntaxAnalysesOC) ids.Add(msa.Guid);
        foreach (var sense in entry.AllSenses) ids.Add(sense.Guid);
        return [.. ids];
    }

    // A link to an owner covers what it owns: an entry its processes, a category its templates.
    private static bool IsCovered(ICmObject item, IReadOnlySet<Guid> linked)
    {
        for (var at = item; at is not null; at = at.Owner)
        {
            if (linked.Contains(at.Guid)) return true;
            if (at is ICmPossibilityList or ILangProject) return false;
        }
        return false;
    }

    private enum Expectation { None, Parses, DoesNotParse }

    private sealed record Section(string Gdr, string Title, Expectation Expectation, IReadOnlyList<Paragraph> Paragraphs,
        IReadOnlyList<string> Texts);

    private sealed record Paragraph(IReadOnlyList<Guid> Links, IReadOnlyList<string> Words);

    private static IEnumerable<Section> Sections(GdrStructure record, HashSet<int> vernacular)
    {
        var title = "";
        var expectation = Expectation.None;
        var exceptions = false;
        var current = new List<Paragraph>();
        var texts = new List<string>();
        var started = false;
        // A saved table is computed, not authored: example claims and interlinear lines never read it (ADR 0005).
        var saved = GdrSavedTables.TableIndexes(record.Paragraphs.Select(p => p.Contents.Text ?? "").ToArray(),
            record.Paragraphs.Select(p => p.StyleName).ToArray());
        var index = -1;
        foreach (var paragraph in record.Paragraphs)
        {
            if (saved.Contains(++index)) continue;
            if (HeadingLevel(paragraph.StyleName) > 0)
            {
                if (started || current.Count > 0) yield return new Section(record.Label, title, expectation, current, texts);
                title = paragraph.Contents.Text?.Trim() ?? "";
                var key = Normal(title);
                expectation = key.StartsWith("examples", StringComparison.Ordinal) ? Expectation.Parses
                    : NegativeHeadings.Contains(key) ? Expectation.DoesNotParse : Expectation.None;
                exceptions = key.StartsWith("exceptions", StringComparison.Ordinal);
                current = [];
                texts = [];
                started = true;
                continue;
            }
            texts.Add(paragraph.Contents.Text ?? "");
            var morphemeLine = (paragraph.Contents.Text ?? "").StartsWith("morphemes:", StringComparison.OrdinalIgnoreCase) &&
                texts.Count > 1 && texts[^2].StartsWith("word:", StringComparison.OrdinalIgnoreCase);
            current.Add(Read(paragraph.Contents, vernacular, (expectation != Expectation.None || exceptions) && !morphemeLine));
        }
        if (started || current.Count > 0) yield return new Section(record.Label, title, expectation, current, texts);
    }

    // "Heading N" is the SIL.TextEditing Markdown reader default and the name a new FieldWorks project has.
    internal static int HeadingLevel(string? style) =>
        style is not null && style.StartsWith("Heading ", StringComparison.OrdinalIgnoreCase) && int.TryParse(style.AsSpan(8), out var level)
            ? level : 0;

    private static Paragraph Read(ITsString contents, HashSet<int> vernacular, bool wantWords)
    {
        var links = new List<Guid>();
        var words = new List<string>();
        for (var run = 0; run < contents.RunCount; run++)
        {
            var props = contents.get_Properties(run);
            var data = props.GetStrPropValue((int)FwTextPropType.ktptObjData);
            if (!string.IsNullOrEmpty(data) && DefaultObjectMapper.Instance.Describe(data) is { Guid: { } guid } link &&
                link.Kind != MarkdownObjectKind.Picture)
                links.Add(guid);
            if (!wantWords) continue;
            if (!vernacular.Contains(props.GetIntPropValues((int)FwTextPropType.ktptWs, out _))) continue;
            words.AddRange(Tokens(contents.get_RunText(run)));
        }
        return new Paragraph(links, words);
    }

    private static IEnumerable<string> Tokens(string text)
    {
        foreach (var raw in text.Split([' ', '\t', '\r', '\n', ' ', '￼'], StringSplitOptions.RemoveEmptyEntries))
        {
            var word = raw.Trim(TrimmedPunctuation);
            // A leading or trailing hyphen or equals sign marks a morpheme, not a word to parse.
            if (word.Length == 0 || word[0] is '-' or '=' or '*' or '~' || word[^1] is '-' or '=' or '~') continue;
            yield return word;
        }
    }

    private sealed record Subject(string Kind, ICmObject Object, string Name);

    private static IEnumerable<Subject> Subjects(LcmCache cache)
    {
        var project = cache.LangProject;
        foreach (var rule in project.PhonologicalDataOA?.PhonRulesOS ?? Enumerable.Empty<IPhSegmentRule>())
            yield return new Subject("Phonological rule", rule, Name(cache, rule.Name, "unnamed rule"));
        var morphology = project.MorphologicalDataOA;
        foreach (var rule in morphology?.CompoundRulesOS ?? Enumerable.Empty<IMoCompoundRule>())
            yield return new Subject("Compound rule", rule, Name(cache, rule.Name, "unnamed compound rule"));
        var number = 0;
        foreach (var rule in morphology?.AdhocCoProhibitionsOC ?? Enumerable.Empty<IMoAdhocProhib>())
            yield return new Subject("Ad hoc rule", rule, $"Ad hoc rule {++number}");
        foreach (var feature in morphology?.ProdRestrictOA?.ReallyReallyAllPossibilities ?? Enumerable.Empty<ICmPossibility>())
            yield return new Subject("Exception feature", feature, Name(cache, feature.Name, "unnamed exception feature"));
        foreach (var category in Categories(project.PartsOfSpeechOA?.PossibilitiesOS ?? Enumerable.Empty<ICmPossibility>()))
        {
            var label = Name(cache, category.Name, "unnamed category");
            foreach (var template in category.AffixTemplatesOS)
                yield return new Subject("Affix template", template, $"{Name(cache, template.Name, "unnamed template")} ({label})");
            foreach (var stem in category.StemNamesOC)
                yield return new Subject("Stem name", stem, $"{Name(cache, stem.Name, "unnamed stem name")} ({label})");
            foreach (var inflection in category.InflectionClassesOC.SelectMany(InflectionClasses))
                yield return new Subject("Inflection class", inflection, $"{Name(cache, inflection.Name, "unnamed class")} ({label})");
        }
        foreach (var process in cache.ServiceLocator.GetInstance<IMoFormRepository>().AllInstances().OfType<IMoAffixProcess>())
            yield return new Subject("Affix process", process, process.Owner is ILexEntry entry
                ? $"{Name(cache, process.Form, entry.ShortName ?? "unnamed process")} ({entry.ShortName})"
                : Name(cache, process.Form, "unnamed process"));
    }

    private static IEnumerable<IMoInflClass> InflectionClasses(IMoInflClass item) =>
        new[] { item }.Concat(item.SubclassesOC.SelectMany(InflectionClasses));

    private static IEnumerable<IPartOfSpeech> Categories(IEnumerable<ICmPossibility> items)
    {
        foreach (var category in items.OfType<IPartOfSpeech>())
        {
            yield return category;
            foreach (var child in Categories(category.SubPossibilitiesOS)) yield return child;
        }
    }

    private static string Name(LcmCache cache, IMultiAccessorBase text, string fallback)
    {
        foreach (var ws in new[] { cache.DefaultAnalWs, cache.DefaultVernWs }.Concat(text.AvailableWritingSystemIds))
        {
            var value = text.get_String(ws).Text;
            if (!string.IsNullOrEmpty(value)) return value;
        }
        return fallback;
    }
}
