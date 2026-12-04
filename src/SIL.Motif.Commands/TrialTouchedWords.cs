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

/// <summary>Follows the objects a Proposal edits to the allomorphs, grammatical infos and segments they reach.</summary>
public static class TrialTouchedWords
{
    /// <summary>Reads the stored Proposal by id, finalized when it is a draft.</summary>
    internal static Proposal LoadProposal(MotifDatabase database, string proposalId)
    {
        var repository = new ProposalRepository(database);
        var id = CanonicalId.Parse(ProposalCommands.NormalizeId(proposalId));
        var record = repository.Get(id);
        if (record.DraftName is null) (record, _) = repository.GetFinalized(id);
        return ProposalJsonParser.Parse(JobCommands.CanonicalProposalJson(record));
    }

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
