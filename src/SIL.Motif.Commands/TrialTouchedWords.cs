using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Projection;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>One kind of object a Proposal edits that <c>--touched</c> cannot trace to words.</summary>
/// <param name="Kind">The LibLCM class of the object, or "not in Baseline" when the Baseline holds no such object.</param>
/// <param name="Count">How many of the Proposal's targets are of this kind.</param>
public sealed record UnexpandedTarget(string Kind, int Count);

/// <summary>
/// The attested words a Proposal's edits could affect: those whose stored Baseline analyses use an allomorph or
/// grammatical info the Proposal edits, retires or places an alternate beside. Every match is by exact id.
/// </summary>
/// <param name="Words">The matched words, in Baseline order, at most <see cref="TrialTouchedWords.Cap"/>.</param>
/// <param name="Matched">Every word that matched, before the cap.</param>
/// <param name="ObjectCount">How many of the Proposal's edited objects the match followed to words.</param>
public sealed record TouchedWords(IReadOnlyList<string> Words, int Matched, int ObjectCount)
{
    /// <summary>Targets the match could not follow to words, by kind; each is a way the touched set may be incomplete.</summary>
    public IReadOnlyList<UnexpandedTarget> Unexpanded { get; init; } = [];

    /// <summary>How many words the Baseline Assessment holds, which is every word the match could find.</summary>
    public int BaselineWords { get; init; }

    /// <summary>How many words the project's default Selection holds, or null when it is not known.</summary>
    public int? AttestedWords { get; init; }

    /// <summary>Each edited object and the words that use it, in the Proposal's order.</summary>
    public IReadOnlyList<TouchedObjectReport> Objects { get; init; } = [];

    /// <summary>The touched words as their own section, for the CLI's and the MCP tool's JSON.</summary>
    public TouchedReport Report() => new(Words.Count, Matched, AppliedCap, BaselineWords, AttestedWords, Objects)
        { NotTraced = TrialTouchedWords.NotTraced };

    /// <summary>The most words this Trial added: <see cref="TrialTouchedWords.Cap"/> when asked for, less when added by default.</summary>
    public int AppliedCap { get; init; } = TrialTouchedWords.Cap;

    /// <summary>Matched words left out because the cap was reached.</summary>
    public int NotAdded => Matched - Words.Count;

    /// <summary>The one-line account the CLI prints on stderr and the MCP tool returns as its next step.</summary>
    public string Describe()
    {
        var text = new System.Text.StringBuilder("touched: added " + Words.Count + " word(s) that use " + ObjectCount + " edited object(s)");
        if (NotAdded > 0) text.Append("; " + NotAdded + " more matched and were not added (cap " + AppliedCap + (AppliedCap < TrialTouchedWords.Cap ? "; --touched adds up to " + TrialTouchedWords.Cap : "") + ")");
        text.Append("; matched against " + BaselineWords + " Baseline word(s)");
        if (AttestedWords is { } attested && BaselineWords < attested) text.Append(" of " + attested + " attested");
        text.Append("; " + TrialTouchedWords.NotTraced);
        if (Unexpanded.Count > 0)
            text.Append("; not traced to words: " + string.Join(", ", Unexpanded.Select(target => target.Kind + " x" + target.Count)) +
                ". The touched set may be incomplete; add --words for words these affect");
        return text.ToString();
    }
}

/// <summary>Finds a Proposal's touched words from the stored Baseline Assessment and the Baseline's copy of the project.</summary>
public static class TrialTouchedWords
{
    /// <summary>The most touched words one Trial adds to its word list.</summary>
    public const int Cap = 500;

    /// <summary>The most touched words a Trial adds when it was not asked to: it is split across the edited objects.</summary>
    public const int DefaultCap = 100;

    /// <summary>What the match does not follow, stated wherever the touched words are reported.</summary>
    public const string NotTraced = "not followed: affix templates, a part of speech's own edits, exception (MPR) features, " +
        "and words a rule newly parses that no stored analysis covers";

    private static CommandOutcome<TouchedWords> NoBaseline() => CommandOutcome<TouchedWords>.Refused(new Refusal(
        RefusalCodes.TrialTouchedNoBaseline, FailureReason.NotFound,
        "--touched reads the stored Baseline Assessment, and none matches the current Baseline. " +
        "Next: run `motif baseline capture --project <fwdata>` and `motif assess <fwdata>`, or leave --touched out."));

    /// <summary>Reads the stored Proposal by id, finalized when it is a draft.</summary>
    internal static Proposal LoadProposal(MotifDatabase database, string proposalId)
    {
        var repository = new ProposalRepository(database);
        var id = CanonicalId.Parse(ProposalCommands.NormalizeId(proposalId));
        var record = repository.Get(id);
        if (record.DraftName is null) (record, _) = repository.GetFinalized(id);
        return ProposalJsonParser.Parse(JobCommands.CanonicalProposalJson(record));
    }

    /// <summary>Resolves the touched words of <paramref name="proposalId"/>.</summary>
    public static CommandOutcome<TouchedWords> Resolve(string projectPath, string productVersion, string proposalId, int cap = Cap) =>
        ProjectStoreCommand.Run(projectPath, productVersion, (database, project) =>
        {
            Proposal proposal;
            try
            {
                proposal = LoadProposal(database, proposalId);
            }
            catch (Exception exception) when (exception is not ProjectWritingSystemsUnavailableException)
            {
                return CommandOutcome<TouchedWords>.Refused(ProposalCommands.ProposalLoadRefusal(exception));
            }
            var current = CurrentEvidenceQuery.ReadCurrentEvidence(database, project);
            if (!current.Succeeded) return CommandOutcome<TouchedWords>.Refused(current.Refusal!);
            var snapshot = current.Value!;
            if (snapshot.Assessment is not { } assessment || snapshot.Baseline is not { } baseline) return NoBaseline();
            using var reader = BaselineReadCache.Open(baseline.FwDataPath);
            return Find(proposal, assessment.Words, snapshot.Selection?.Selection.Words.Count, reader.Cache, cap);
        });

    /// <summary>The ids and segments one edited object reaches.</summary>
    internal sealed class Reach
    {
        /// <summary>Allomorphs the object is, or whose use of the object changes.</summary>
        public HashSet<Guid> Morphs { get; } = [];

        /// <summary>Grammatical infos (MSAs) the object is, or whose use of the object changes.</summary>
        public HashSet<Guid> Infos { get; } = [];

        /// <summary>The spellings of the phonemes a phonological rule reads; a rule has no id a reading stores.</summary>
        public HashSet<string> Segments { get; } = new(StringComparer.Ordinal);

        public bool IsEmpty => Morphs.Count + Infos.Count + Segments.Count == 0;
    }

    /// <summary>
    /// Follows each of the Proposal's targets through <paramref name="cache"/> to the allomorph, grammatical-info and
    /// segment sets it reaches, then matches <paramref name="words"/> (null when no Baseline Assessment matches)
    /// against them.
    /// </summary>
    internal static CommandOutcome<TouchedWords> Find(Proposal proposal, IReadOnlyList<AssessmentWordResult>? words,
        int? attestedWords, LcmCache? cache, int cap = Cap)
    {
        if (words is null) return NoBaseline();
        var targets = new List<(Guid Id, string? Kind, string? Name, Reach Reach)>();
        var unexpanded = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var id in TouchedIds(proposal))
        {
            var reach = new Reach();
            var kind = Expand(cache!, id, reach);
            if (kind is not null) unexpanded[kind] = unexpanded.GetValueOrDefault(kind) + 1;
            var name = kind == "not in Baseline" ? null : cache!.ServiceLocator.ObjectRepository.GetObject(id).ShortName;
            targets.Add((id, kind, name, reach));
        }
        var kinds = unexpanded.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new UnexpandedTarget(pair.Key, pair.Value)).ToArray();
        if (targets.All(target => target.Reach.IsEmpty))
            return CommandOutcome<TouchedWords>.Refused(new Refusal(RefusalCodes.TrialTouchedNoObjects,
                FailureReason.NotFound,
                "The Proposal edits no object that the Baseline's readings use, so no attested word is touched" +
                (kinds.Length == 0 ? "" : " (not traced to words: " + string.Join(", ", kinds.Select(target => target.Kind + " x" + target.Count)) + ")") +
                ". Next: name the words to measure with --words and leave --touched out."));
        var owned = new List<(Guid Id, string? Kind, string? Name, string[] Words)>();
        foreach (var (id, kind, name, reach) in targets)
            owned.Add((id, kind, name, reach.IsEmpty ? [] : Match(words, reach)));
        var all = owned.SelectMany(own => own.Words).ToHashSet(StringComparer.Ordinal);
        // Past the cap, the objects take turns, so the first edited object cannot fill the list alone.
        var chosen = new HashSet<string>(StringComparer.Ordinal);
        for (var round = 0; chosen.Count < Math.Min(cap, all.Count) && owned.Any(own => own.Words.Length > round); round++)
            foreach (var own in owned)
                if (round < own.Words.Length && chosen.Count < cap) chosen.Add(own.Words[round]);
        var objects = owned.Select(own => new TouchedObjectReport(CanonicalId.FromGuid(own.Id).Value,
            own.Kind ?? cache!.ServiceLocator.ObjectRepository.GetObject(own.Id).ClassName, own.Name, own.Kind is null,
            own.Words.Length, own.Words.Take(ExampleCap).ToArray(), own.Words.Count(word => !chosen.Contains(word)))).ToArray();
        var union = words.Select(word => word.Word).Distinct(StringComparer.Ordinal).Where(chosen.Contains).ToArray();
        return CommandOutcome<TouchedWords>.Success(new TouchedWords(union, all.Count, targets.Count(target => target.Kind is null))
        { Unexpanded = kinds, BaselineWords = words.Count, AttestedWords = attestedWords, Objects = objects, AppliedCap = cap });
    }

    /// <summary>The most example words one edited object lists.</summary>
    public const int ExampleCap = 10;

    /// <summary>The words with a non-Disapproved stored analysis that uses what <paramref name="reach"/> names, in order, once each.</summary>
    internal static string[] Match(IEnumerable<AssessmentWordResult> words, Reach reach) =>
        [.. words.Where(word => word.StoredAnalyses
            .Where(analysis => analysis.StoredAnalysisOpinion != ReadingGrade.Disapproved)
            .SelectMany(analysis => analysis.Morphs).Any(morph =>
                Has(reach.Morphs, morph.AllomorphId) || Has(reach.Infos, morph.GrammaticalInfoId) || ReadsSegment(reach.Segments, morph.Form)))
            .Select(word => word.Word).Distinct(StringComparer.Ordinal)];

    private static bool ReadsSegment(HashSet<string> segments, string? form) =>
        segments.Count > 0 && form is { Length: > 0 } &&
        segments.Any(segment => form.Normalize(System.Text.NormalizationForm.FormC).Contains(segment, StringComparison.Ordinal));

    /// <summary>The caller's words first and in their order, then the touched words not already among them.</summary>
    internal static string[] Merge(IEnumerable<string> callerWords, IEnumerable<string> touched) =>
        [.. callerWords.Concat(touched).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// The existing objects the operations name: each target, the owner a create adds to, and the neighbours an
    /// ordering is placed against. A newly proposed object is not in the Baseline, so it names nothing here.
    /// </summary>
    internal static IReadOnlyList<Guid> TouchedIds(Proposal proposal) =>
        [.. proposal.Operations.SelectMany(OperationIds).Distinct()];

    /// <summary>The existing objects one operation names: its target, placement neighbours and the owner a create adds to.</summary>
    internal static IReadOnlyList<Guid> OperationIds(OperationEnvelope operation)
    {
        var ids = new List<Guid>();
        void Add(CanonicalId? id) { if (id is { } value) ids.Add(value.ToGuid()); }
        Add(operation.Target);
        Add(operation.Placement?.After);
        Add(operation.Placement?.Before);
        if (operation.After is { ValueKind: JsonValueKind.Object } after &&
            after.TryGetProperty("owner", out var owner) && owner.ValueKind == JsonValueKind.String &&
            CanonicalId.TryParse(owner.GetString()!, out var ownerId))
            Add(ownerId);
        return ids.Distinct().ToArray();
    }

    private static bool Has(HashSet<Guid> ids, string? text) => text is not null && Guid.TryParse(text, out var id) && ids.Contains(id);

    /// <summary>
    /// Adds what the object reaches to <paramref name="reach"/>; returns the object's kind when it cannot be followed to
    /// words. The mapping is Hermit Crab's own, as FieldWorks' HCLoader reads it (ADR 0037), with a stored reading's
    /// morph naming the allomorph and the MSA: an inflection class and its subclasses are MPR features on the stem MSA
    /// (HCLoader.cs:746, GetInflClass 2674), on allomorphs (1106, 1164) and on a derivational MSA's from and to sides
    /// (996-1004); a slot is the MSA's SlotsRC (938, 1031); a feature is a feature structure owned by an MSA
    /// (758, 982, 990, 1037); a phonological rule applies on the stratum to any word whose shape its segments match
    /// (LoadRewriteRule 2052, LoadPatternNode 2367), so it reaches the words whose morph forms spell those segments.
    /// </summary>
    internal static string? Expand(LcmCache cache, Guid id, Reach reach)
    {
        if (!cache.ServiceLocator.ObjectRepository.TryGetObject(id, out var found)) return "not in Baseline";
        switch (found)
        {
            case ILexEntry entry: AddEntry(entry, reach); return null;
            case ILexSense sense:
                if (sense.MorphoSyntaxAnalysisRA is { } msa) reach.Infos.Add(msa.Guid);
                return null;
            case IMoForm form: reach.Morphs.Add(form.Guid); return null;
            case IMoMorphSynAnalysis analysis: reach.Infos.Add(analysis.Guid); return null;
            case IPhEnvironment environment:
                foreach (var form in environment.ReferringObjects.OfType<IMoForm>()) reach.Morphs.Add(form.Guid);
                return null;
            case IMoInflClass inflClass: AddInflClass(cache, inflClass, reach); return null;
            case IMoInflAffixSlot slot:
                foreach (var affix in slot.ReferringObjects.OfType<IMoInflAffMsa>()) reach.Infos.Add(affix.Guid);
                return null;
            case IFsFeatDefn or IFsSymFeatVal: return AddFeature(found, reach) ? null : found.ClassName;
            case IPhSegmentRule rule: return AddRule(cache, rule, reach) ? null : found.ClassName;
            default: return found.ClassName;
        }
    }

    private static void AddEntry(ILexEntry entry, Reach reach)
    {
        if (entry.LexemeFormOA is { } lexeme) reach.Morphs.Add(lexeme.Guid);
        foreach (var alternate in entry.AlternateFormsOS) reach.Morphs.Add(alternate.Guid);
        foreach (var msa in entry.MorphoSyntaxAnalysesOC) reach.Infos.Add(msa.Guid);
    }

    // A referenced class stands for its subclasses too (LoadAllInflClasses), so ancestors count.
    private static void AddInflClass(LcmCache cache, IMoInflClass edited, Reach reach)
    {
        var classes = new HashSet<IMoInflClass>();
        void Down(IMoInflClass inflClass)
        {
            if (!classes.Add(inflClass)) return;
            foreach (var subclass in inflClass.SubclassesOC) Down(subclass);
        }
        Down(edited);
        for (var parent = edited.Owner as IMoInflClass; parent is not null; parent = parent.Owner as IMoInflClass) classes.Add(parent);
        foreach (var inflClass in classes)
            foreach (var referrer in inflClass.ReferringObjects)
            {
                if (referrer is IMoMorphSynAnalysis analysis) reach.Infos.Add(analysis.Guid);
                else if (referrer is IMoForm form) reach.Morphs.Add(form.Guid);
            }
        foreach (var stem in cache.ServiceLocator.GetInstance<IMoStemMsaRepository>().AllInstances()
            .Where(stem => stem.InflectionClassRA is null))
        {
            var pos = stem.PartOfSpeechRA;
            while (pos is not null && pos.DefaultInflectionClassRA is null) pos = pos.Owner as IPartOfSpeech;
            if (pos?.DefaultInflectionClassRA is { } fallback && classes.Contains(fallback)) reach.Infos.Add(stem.Guid);
        }
    }

    // Only a feature structure an MSA owns reaches a reading; a phoneme's features do not.
    private static bool AddFeature(ICmObject feature, Reach reach)
    {
        var before = reach.Infos.Count;
        foreach (var referrer in feature.ReferringObjects)
            if (referrer.OwnerOfClass<IMoMorphSynAnalysis>() is { } owner) reach.Infos.Add(owner.Guid);
        return reach.Infos.Count > before;
    }

    private static bool AddRule(LcmCache cache, IPhSegmentRule rule, Reach reach)
    {
        var contexts = new List<IPhPhonContext>();
        var input = new List<IPhPhonContext>();
        switch (rule)
        {
            case IPhRegularRule regular:
                input.AddRange(regular.StrucDescOS);
                foreach (var side in regular.RightHandSidesOS)
                {
                    if (side.LeftContextOA is { } left) contexts.Add(left);
                    if (side.RightContextOA is { } right) contexts.Add(right);
                }
                break;
            case IPhMetathesisRule metathesis:
                input.AddRange(metathesis.StrucDescOS);
                break;
        }
        // A rule that reads nothing it rewrites (an epenthesis) fires on its environment instead.
        var read = input.Count > 0 ? input : contexts;
        var phonemes = new HashSet<IPhPhoneme>();
        foreach (var context in read) CollectPhonemes(cache, context, phonemes);
        foreach (var phoneme in phonemes)
            foreach (var code in phoneme.CodesOS)
                if (WritingSystemTextReader.First(cache, code.Representation).Text is { Length: > 0 } text)
                    reach.Segments.Add(text.Normalize(System.Text.NormalizationForm.FormC));
        return reach.Segments.Count > 0;
    }

    private static void CollectPhonemes(LcmCache cache, IPhPhonContext context, HashSet<IPhPhoneme> phonemes)
    {
        switch (context)
        {
            case IPhSequenceContext sequence:
                foreach (var member in sequence.MembersRS) CollectPhonemes(cache, member, phonemes);
                break;
            case IPhIterationContext iteration:
                if (iteration.MemberRA is { } repeated) CollectPhonemes(cache, repeated, phonemes);
                break;
            case IPhSimpleContextSeg { FeatureStructureRA: { } phoneme }:
                phonemes.Add(phoneme);
                break;
            case IPhSimpleContextNC { FeatureStructureRA: { } naturalClass }:
                if (naturalClass is IPhNCSegments segments)
                    foreach (var phoneme in segments.SegmentsRC) phonemes.Add(phoneme);
                else if (naturalClass is IPhNCFeatures features)
                    foreach (var set in cache.LangProject.PhonologicalDataOA.PhonemeSetsOS)
                        foreach (var phoneme in set.PhonemesOC.Where(candidate => HasFeatures(candidate.FeaturesOA, features.FeaturesOA)))
                            phonemes.Add(phoneme);
                break;
        }
    }

    private static bool HasFeatures(IFsFeatStruc? have, IFsFeatStruc? want) =>
        want is null || want.FeatureSpecsOC.OfType<IFsClosedValue>().All(spec =>
            have is not null && have.FeatureSpecsOC.OfType<IFsClosedValue>().Any(candidate =>
                candidate.FeatureRA == spec.FeatureRA && candidate.ValueRA == spec.ValueRA));
}
