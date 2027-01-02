using System.Text;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Texts;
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

/// <summary>Parse results for example words that already exist. It never parses.</summary>
public interface IGdrExampleEvidence
{
    /// <summary>
    /// The reading of each word of one writing system that has one, keyed by the word as asked.
    /// </summary>
    IReadOnlyDictionary<string, GdrExampleReading> Read(IReadOnlyCollection<string> words, string writingSystem);
}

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

    private static readonly char[] TrimmedNonSlashPunctuation =
        ['.', ',', ';', ':', '!', '?', '(', ')', '[', ']', '{', '}', '"', '\'', '‘', '’', '“', '”', '\\', '|', '<', '>'];

    private static readonly char[] TrimmedPunctuation = [.. TrimmedNonSlashPunctuation, '/'];

    /// <summary>
    /// The <c>motif-query</c> blocks of every section, in Guide order, each with the block parser's problems. It reads text only: nothing
    /// is run. A <c>motif-show</c> problem with no query block comes back as a source with no query.
    /// </summary>
    public static IReadOnlyList<GdrQueryBlockSource> ReadQueryBlocks(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var vernacular = Vernacular(cache);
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
        var vernacular = Vernacular(cache);
        var sources = new List<GdrClaimSource>();
        foreach (var record in GdrReader.ReadStructure(cache))
        {
            var sections = Sections(record, vernacular).ToList();
            string[] WordsUnder(string heading) => [.. sections.Where(section => Normal(section.Title).StartsWith(heading, StringComparison.Ordinal))
                .SelectMany(section => section.Paragraphs).SelectMany(paragraph => paragraph.Words)
                .Where(word => heading != "examples" || !word.Refused)
                .Select(word => word.Text)
                .Distinct(StringComparer.Ordinal)];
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
        var vernacular = Vernacular(cache);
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
            or GdrSyncCodes.SectionStale or GdrSyncCodes.AdhocLinkMemberMismatch;

    /// <summary>Whether a finding code says something could not be measured, rather than that the Guide is wrong.</summary>
    public static bool IsNotMeasured(string code) =>
        code is GdrSyncCodes.ExampleUnverified or GdrSyncCodes.QueryNotBuilt or GdrSyncCodes.QueryFailed
            or GdrSyncCodes.ClaimNotRun;

    /// <summary>False when a finding says the Guide is wrong, null when one says it was not measured, else true.</summary>
    public static bool? InSync(IReadOnlyList<GdrSyncFinding> findings) =>
        findings.Any(finding => !IsAdvisoryOnly(finding.Code) && !IsNotMeasured(finding.Code)) ? false
        : findings.Any(finding => IsNotMeasured(finding.Code)) ? null : true;

    /// <summary>What <paramref name="findings"/> say was not measured, each with the command that measures it.</summary>
    public static IReadOnlyList<GdrNotMeasured> NotMeasured(IReadOnlyList<GdrSyncFinding> findings)
    {
        var missing = new List<GdrNotMeasured>();
        void Add(string code, Func<IReadOnlyList<GdrSyncFinding>, string> what, string command)
        {
            var found = findings.Where(finding => finding.Code == code).ToArray();
            if (found.Length > 0) missing.Add(new GdrNotMeasured(what(found), command));
        }
        Add(GdrSyncCodes.ExampleUnverified, found => $"{found.Sum(finding => finding.Count)} example word(s) have no saved " +
            "reading of this grammar.", "motif assess <fwdata> --words <file>");
        Add(GdrSyncCodes.QueryNotBuilt, found => $"{found.Count} query block(s) need a parse index that is not built.",
            "motif guide check --project <fwdata> --build");
        Add(GdrSyncCodes.QueryFailed, found => $"{found.Count} query block(s) failed or ran out of time.",
            "motif guide check --project <fwdata> --timeout <seconds>");
        Add(GdrSyncCodes.ClaimNotRun, found => $"{found.Count} claim finding(s) say a claim was not run.",
            "motif guide check --project <fwdata> --claims");
        return missing;
    }

    /// <summary>Checks the records of <paramref name="cache"/>.</summary>
    public static GdrCheckResponse Check(LcmCache cache, IGdrExampleEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        return Read(cache).Judge(evidence);
    }

    /// <summary>
    /// Reads the complete Guide check (links, coverage, interlinear, examples, Frame, and stale-section
    /// advice) shared by <c>guide check --no-run</c> and Trial <c>gdrSync</c>. Given a database,
    /// stale sections include applied Receipts plus any <paramref name="pending"/> Trial Proposals.
    /// </summary>
    public static GdrSyncPlan ReadFull(LcmCache cache, Store.MotifDatabase? database = null,
        IReadOnlyList<GdrStaleSectionAdvice.PendingProposal>? pending = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var plan = Read(cache);
        var frame = GuideFrameCheck.Check(cache);
        var stale = database is null ? [] : GdrStaleSectionAdvice.Findings(cache, database, pending);
        return plan.WithExtras([.. frame.Findings, .. stale], frame.Coverage);
    }

    /// <summary>
    /// Everything the check takes from the project, so the example words can be judged after it is closed: by the
    /// candidate parse of a Trial, which starts once the scratch project is gone.
    /// </summary>
    public static GdrSyncPlan Read(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var findings = new List<GdrSyncFinding>();
        var records = GdrReader.ReadStructure(cache);
        var vernacular = Vernacular(cache);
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
            findings.Add(MissingObjectFinding(group.Key.Gdr, group.Key.Title, missing));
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

        // (c) examples: what the project says about them; their parse results are judged later.
        var examples = sections.Where(section => section.Expectation != Expectation.None)
            .SelectMany(section => section.Paragraphs.SelectMany(paragraph => paragraph.Words.Select(word => (section, paragraph, word))))
            .ToArray();
        var casing = LowercasePass.ForCache(cache);
        var spellings = ScriptWordIndex.Read(cache);
        // A word with no default spelling keeps its own, so it reads as not measured.
        var forms = examples.Select(example => example.word.Text).Distinct(StringComparer.Ordinal).ToDictionary(word => word,
            word => (spellings.Apply([word.Normalize(NormalizationForm.FormD)]).Words.FirstOrDefault() ?? word),
            StringComparer.Ordinal);
        var groups = examples.GroupBy(example => (example.section.Gdr, example.section.Title,
                MustNotParse: example.section.Expectation == Expectation.DoesNotParse || example.word.Refused))
            .Select(group => new GdrSyncPlan.ExampleGroup(group.Key.Gdr,
                group.Key.Title.Length == 0 ? null : group.Key.Title, group.Key.MustNotParse,
                [.. group.DistinctBy(example => (example.word, example.paragraph))
                    .Select(example => new GdrSyncPlan.Example(example.word.Text, example.word.WritingSystem,
                        CitedIds(repository, example.paragraph.Links)))]))
            .ToArray();
        var beforeExamples = findings.Count;

        if (GdrReader.UsesOldListName(cache))
        {
            beforeExamples++;
            findings.Insert(0, new GdrSyncFinding(GdrSyncCodes.ListOldName,
                $"The list is still named '{GdrReader.OldListName}'. Motif reads it, but rename it to '{GdrReader.ListName}' in FieldWorks (Lists > rename).",
                null, null, null, 0, []));
        }

        AddSoundRuleSourceAdvice(findings, cache, records);
        AddSoundsPartOrderAdvice(findings, cache);
        AddAdhocLinkMemberAdvice(findings, sections, cache);

        return new GdrSyncPlan(casing, forms, groups, findings, beforeExamples, coverage, records.Count,
            sections.Count(section => section.Title.Length > 0), linkCount);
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

    private static readonly char[] LinkWhitespaceSeparators =
        [' ', '\t', '\r', '\n', '\u00A0', '\uFFFC', '+', ',', ';', ':', '(', ')', '[', ']', '{', '}', '"', '“', '”', '—', '–', '|', '<', '>', '…', '!', '?'];

    private static readonly char[] LinkTokenSeparators =
        [' ', '\t', '\r', '\n', '\u00A0', '\uFFFC', '+', '/', '\\', ',', ';', ':', '(', ')', '[', ']', '{', '}', '"', '\'', '‘', '’', '“', '”', '—', '–', '|', '<', '>', '…', '.', '!', '?'];

    private static void AddAdhocLinkMemberAdvice(List<GdrSyncFinding> findings, List<Section> sections, LcmCache cache)
    {
        var repository = cache.ServiceLocator.ObjectRepository;
        var memberCache = new Dictionary<Guid, (HashSet<string> Names, string[] Labels)>();
        foreach (var group in sections.GroupBy(section => (section.Gdr, section.Title)))
        {
            var section = group.Key.Title.Length == 0 ? null : group.Key.Title;
            var mismatches = new List<string>();
            foreach (var item in group)
                foreach (var paragraph in item.Paragraphs)
                    foreach (var link in paragraph.LinkRefs)
                    {
                        if (!repository.TryGetObject(link.Guid, out var obj) || obj is not IMoAdhocProhib prohibition)
                            continue;
                        var text = link.Text.Trim();
                        if (text.Length == 0 || text.All(ch => ch == '\uFFFC' || char.IsWhiteSpace(ch))) continue;
                        if (!memberCache.TryGetValue(prohibition.Guid, out var members))
                            memberCache[prohibition.Guid] = members = AdhocMemberNames(cache, prohibition);
                        if (members.Names.Count == 0 || LinkNamesAnyMember(text, members.Names)) continue;
                        var memberList = string.Join(", ", members.Labels.Take(5)) + (members.Labels.Length > 5 ? ", ..." : "");
                        var entry = $"{text} (members: {memberList})";
                        if (!mismatches.Contains(entry, StringComparer.Ordinal)) mismatches.Add(entry);
                    }
            if (mismatches.Count == 0) continue;
            var shown = mismatches.Take(SubjectCap).ToArray();
            var preview = string.Join("; ", shown);
            findings.Add(new GdrSyncFinding(
                GdrSyncCodes.AdhocLinkMemberMismatch,
                $"{Place(group.Key.Gdr, section)}: {mismatches.Count} link(s) to ad hoc rule(s) name none of the rule's members ({preview}). " +
                "Check that each link opens the ad hoc rule described.",
                group.Key.Gdr, section, "Ad hoc rule", mismatches.Count, shown));
        }
    }

    private static (HashSet<string> Names, string[] Labels) AdhocMemberNames(LcmCache cache, IMoAdhocProhib prohibition)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var labels = new List<string>();
        void CollectMembers(IMoAdhocProhib current)
        {
            switch (current)
            {
                case IMoAlloAdhocProhib allomorphs:
                    if (allomorphs.FirstAllomorphRA is { } firstAllo) AddMember(firstAllo);
                    foreach (var allo in allomorphs.RestOfAllosRS) AddMember(allo);
                    break;
                case IMoMorphAdhocProhib morphemes:
                    if (morphemes.FirstMorphemeRA is { } firstMorph) AddMember(firstMorph);
                    foreach (var morph in morphemes.RestOfMorphsRS) AddMember(morph);
                    break;
                case IMoAdhocProhibGr group:
                    foreach (var nested in group.MembersOC) CollectMembers(nested);
                    break;
            }
        }
        void AddName(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            var normalized = NormalizeMemberToken(raw);
            if (normalized.Length > 0) names.Add(normalized);
        }
        void AddAllWs(IMultiAccessorBase? field)
        {
            if (field is null) return;
            foreach (var ws in field.AvailableWritingSystemIds)
                AddName(field.get_String(ws).Text);
        }
        void AddMember(ICmObject member)
        {
            string? label = null;
            switch (member)
            {
                case IMoForm form:
                    AddAllWs(form.Form);
                    label = Name(cache, form.Form, form.Owner is ILexEntry e ? e.HeadWord?.Text ?? "" : "");
                    if (form.Owner is ILexEntry formOwner)
                    {
                        AddName(formOwner.HeadWord?.Text);
                        AddAllWs(formOwner.CitationForm);
                        foreach (var sense in formOwner.AllSenses) AddAllWs(sense.Gloss);
                    }
                    break;
                case IMoMorphSynAnalysis msa:
                    if (msa.Owner is ILexEntry msaOwner)
                    {
                        AddName(msaOwner.HeadWord?.Text);
                        AddAllWs(msaOwner.CitationForm);
                        AddAllWs(msaOwner.LexemeFormOA?.Form);
                        foreach (var alt in msaOwner.AlternateFormsOS) AddAllWs(alt.Form);
                        var linkedSenses = msaOwner.AllSenses.Where(sense => sense.MorphoSyntaxAnalysisRA?.Guid == msa.Guid).ToArray();
                        foreach (var sense in linkedSenses.Length > 0 ? (IEnumerable<ILexSense>)linkedSenses : msaOwner.AllSenses) AddAllWs(sense.Gloss);
                        label = msaOwner.HeadWord?.Text ?? Name(cache, msaOwner.LexemeFormOA?.Form ?? msaOwner.CitationForm, "");
                    }
                    break;
                case ILexEntry entry:
                    AddName(entry.HeadWord?.Text);
                    AddAllWs(entry.CitationForm);
                    AddAllWs(entry.LexemeFormOA?.Form);
                    foreach (var alt in entry.AlternateFormsOS) AddAllWs(alt.Form);
                    foreach (var sense in entry.AllSenses) AddAllWs(sense.Gloss);
                    label = entry.HeadWord?.Text;
                    break;
            }
            if (!string.IsNullOrWhiteSpace(label) && !labels.Contains(label, StringComparer.Ordinal))
                labels.Add(label);
        }
        CollectMembers(prohibition);
        return (names, [.. labels]);
    }

    private static string NormalizeMemberToken(string text) =>
        TextNormalizer.Normalize(text.Trim(), NormalizationForm.FormC)
            .Trim('-', '=', '~', '*', ' ')
            .Trim(TrimmedPunctuation)
            .Trim('-', '=', '~', '*', ' ')
            .ToLowerInvariant();

    private static bool LinkNamesAnyMember(string linkText, HashSet<string> memberNames)
    {
        var normalized = TextNormalizer.Normalize(linkText, NormalizationForm.FormC).ToLowerInvariant();
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        // Keep whole whitespace-delimited tokens so internal punctuation (e.g. ng'al, 3.SG, go/come) stays intact.
        foreach (var raw in normalized.Split(LinkWhitespaceSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            var whole = raw.Trim('-', '=', '~', '*', ' ').Trim(TrimmedPunctuation).Trim('-', '=', '~', '*', ' ');
            if (whole.Length > 0) tokens.Add(whole);
        }
        foreach (var raw in normalized.Split(LinkTokenSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            var token = raw.Trim('-', '=', '~', '*');
            if (token.Length == 0) continue;
            tokens.Add(token);
            foreach (var piece in token.Split(['-', '=', '~'], StringSplitOptions.RemoveEmptyEntries))
                if (piece.Length > 0) tokens.Add(piece);
        }
        foreach (var member in memberNames)
        {
            if (tokens.Contains(member)) return true;
            if (member.Contains(' ', StringComparison.Ordinal) && ContainsPhrase(normalized, member))
                return true;
        }
        return false;
    }

    private static bool ContainsPhrase(string haystack, string phrase)
    {
        var index = 0;
        while ((index = haystack.IndexOf(phrase, index, StringComparison.Ordinal)) >= 0)
        {
            var startOk = index == 0 || !char.IsLetterOrDigit(haystack[index - 1]);
            var end = index + phrase.Length;
            var endOk = end == haystack.Length || !char.IsLetterOrDigit(haystack[end]);
            if (startOk && endOk) return true;
            index += 1;
        }
        return false;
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

    internal static void Add(List<GdrSyncFinding> findings, string code, List<string> words, string gdr, string? section, string tail)
    {
        if (words.Count == 0) return;
        findings.Add(new GdrSyncFinding(code, $"{Place(gdr, section)}: {words.Count} {tail}", gdr, section, null, words.Count,
            words.Take(SubjectCap).ToArray()));
    }

    /// <summary>
    /// Checks <paramref name="paragraphs"/> of a single Guide record for links whose target object does not satisfy
    /// <paramref name="exists"/>, returning the same <see cref="GdrSyncCodes.CitesMissingObject"/> findings as <see cref="Read"/>.
    /// </summary>
    public static IReadOnlyList<GdrSyncFinding> MissingObjectFindings(
        string gdr,
        IEnumerable<(string? Style, string Text, IEnumerable<string?> ObjData)> paragraphs,
        Func<Guid, bool> exists)
    {
        ArgumentNullException.ThrowIfNull(gdr);
        ArgumentNullException.ThrowIfNull(paragraphs);
        ArgumentNullException.ThrowIfNull(exists);
        var list = paragraphs.ToList();
        var saved = GdrSavedTables.TableIndexes(list.Select(p => p.Text).ToArray(), list.Select(p => p.Style).ToArray());
        var sectionTitle = "";
        var grouped = new List<(string Section, List<Guid> Links)>();
        var current = new List<Guid>();
        void Flush()
        {
            if (current.Count > 0) grouped.Add((sectionTitle, current));
            current = [];
        }
        for (var i = 0; i < list.Count; i++)
        {
            if (saved.Contains(i)) continue;
            var paragraph = list[i];
            if (HeadingLevel(paragraph.Style) > 0)
            {
                Flush();
                sectionTitle = paragraph.Text.Trim();
                continue;
            }
            foreach (var data in paragraph.ObjData)
            {
                if (!string.IsNullOrEmpty(data) && DefaultObjectMapper.Instance.Describe(data) is { Guid: { } guid } link &&
                    link.Kind != MarkdownObjectKind.Picture)
                    current.Add(guid);
            }
        }
        Flush();
        var findings = new List<GdrSyncFinding>();
        foreach (var group in grouped.GroupBy(item => item.Section, StringComparer.Ordinal))
        {
            var missing = group.SelectMany(item => item.Links).Where(guid => !exists(guid)).Distinct().ToArray();
            if (missing.Length == 0) continue;
            findings.Add(MissingObjectFinding(gdr, group.Key, missing));
        }
        return findings;
    }

    /// <summary>Formats a <see cref="GdrSyncCodes.CitesMissingObject"/> finding as a single warning line naming code, section, and GUIDs.</summary>
    public static string FormatMissingObjectWarning(GdrSyncFinding finding)
    {
        ArgumentNullException.ThrowIfNull(finding);
        var suffix = finding.Count > finding.Subjects.Count ? ", ..." : "";
        var guids = finding.Subjects.Count > 0 ? $" ({string.Join(", ", finding.Subjects)}{suffix})" : "";
        return $"{finding.Code}: {finding.Message}{guids}";
    }

    private static GdrSyncFinding MissingObjectFinding(string gdr, string section, Guid[] missing) =>
        new(GdrSyncCodes.CitesMissingObject,
            $"{Place(gdr, section)} cites {missing.Length} object(s) that are no longer in the project. " +
            "Remove the link or point it at the object that replaced it.",
            gdr, section.Length == 0 ? null : section, null, missing.Length,
            missing.Take(SubjectCap).Select(guid => guid.ToString("D")).ToArray());

    private static string Place(string gdr, string? section) => string.IsNullOrEmpty(section) ? gdr : $"{gdr}, {section}";

    private static string Plural(string kind) => kind.EndsWith('s') ? kind : kind + "s";

    private static string Normal(string text) => text.Trim().TrimEnd(':').Trim().ToLowerInvariant();

    // Only cited morphemes are claims a parse row can test; rules and categories leave no id in an analysis.
    private static Guid[][] CitedIds(ICmObjectRepository repository, IReadOnlyList<Guid> links)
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
        return [.. claims];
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

    private sealed record LinkRef(Guid Guid, string Text);

    private sealed record Paragraph(IReadOnlyList<Guid> Links, IReadOnlyList<LinkRef> LinkRefs, IReadOnlyList<ExampleWord> Words);

    private sealed record ExampleWord(string Text, string WritingSystem, bool Refused = false);

    private static Dictionary<int, string> Vernacular(LcmCache cache) =>
        cache.ServiceLocator.WritingSystems.VernacularWritingSystems.ToDictionary(ws => ws.Handle, ws => ws.Id);

    private static IEnumerable<Section> Sections(GdrStructure record, Dictionary<int, string> vernacular)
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

    private static Paragraph Read(ITsString contents, Dictionary<int, string> vernacular, bool wantWords)
    {
        var links = new List<Guid>();
        var linkRefs = new List<LinkRef>();
        var words = new List<ExampleWord>();
        Guid? activeLink = null;
        StringBuilder? activeText = null;
        void FlushLink()
        {
            if (activeLink is { } guid && activeText is not null)
                linkRefs.Add(new LinkRef(guid, activeText.ToString()));
            activeLink = null;
            activeText = null;
        }
        for (var run = 0; run < contents.RunCount; run++)
        {
            var props = contents.get_Properties(run);
            var data = props.GetStrPropValue((int)FwTextPropType.ktptObjData);
            var runText = contents.get_RunText(run) ?? "";
            if (!string.IsNullOrEmpty(data) && DefaultObjectMapper.Instance.Describe(data) is { Guid: { } guid } link &&
                link.Kind != MarkdownObjectKind.Picture)
            {
                links.Add(guid);
                if (activeLink == guid && activeText is not null) activeText.Append(runText);
                else
                {
                    FlushLink();
                    activeLink = guid;
                    activeText = new StringBuilder(runText);
                }
            }
            else FlushLink();
            if (!wantWords) continue;
            if (!vernacular.TryGetValue(props.GetIntPropValues((int)FwTextPropType.ktptWs, out _), out var system)) continue;
            var prevText = run > 0 ? contents.get_RunText(run - 1) ?? "" : "";
            var nextText = run + 1 < contents.RunCount ? contents.get_RunText(run + 1) ?? "" : "";
            if (IsWrappedInSlashes(prevText, runText, nextText)) continue;
            var leadingRefused = HasLeadingRefusedMark(prevText, runText);
            var first = true;
            foreach (var (word, refused) in Tokens(runText))
            {
                words.Add(new ExampleWord(word, system, refused || (first && leadingRefused)));
                first = false;
            }
        }
        FlushLink();
        return new Paragraph(links, linkRefs, words);
    }

    private static bool HasLeadingRefusedMark(string prevText, string runText) =>
        runText.Length > 0 && !char.IsWhiteSpace(runText[0]) &&
        prevText.EndsWith('*') &&
        (prevText.Length == 1 || (prevText[^2] != '*' && !char.IsLetterOrDigit(prevText[^2])));

    private static bool IsWrappedInSlashes(string prevText, string runText, string nextText) =>
        runText.Length > 0 && !char.IsWhiteSpace(runText[0]) && !char.IsWhiteSpace(runText[^1]) &&
        prevText.EndsWith('/') && (prevText.Length == 1 || !char.IsLetterOrDigit(prevText[^2])) &&
        nextText.StartsWith('/') && (nextText.Length == 1 || !char.IsLetterOrDigit(nextText[1]));

    private static IEnumerable<(string Word, bool Refused)> Tokens(string text)
    {
        foreach (var raw in text.Split([' ', '\t', '\r', '\n', ' ', '￼'], StringSplitOptions.RemoveEmptyEntries))
        {
            var outer = raw.Trim(TrimmedNonSlashPunctuation);
            // /form/ marks a stored shape (underlying form), not a surface word to parse.
            if (outer.Length >= 2 && outer[0] == '/' && outer[^1] == '/') continue;

            var word = outer.Trim('/');
            if (word.Length == 0) continue;

            // A leading '*' marks an inline refused (ungrammatical) form, tested as negative even under Examples.
            var refused = false;
            if (word[0] == '*')
            {
                if (word.Length == 1 || word[1] == '*') continue;
                refused = true;
                word = word[1..];
            }

            // A leading or trailing hyphen, equals sign, or tilde marks a morpheme or alternant, not a word to parse.
            if (word.Length == 0 || word[0] is '-' or '=' or '~' || word[^1] is '-' or '=' or '~') continue;
            yield return (word, refused);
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
