using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Merges one phoneme into another, the FieldWorks way: a phoneme owns a list of codes (<c>PhPhoneme.CodesOS</c>), so one
/// phoneme with several codes is the ordinary shape and the parser's loader reads every one of them. Every code of the source,
/// in every writing system, is appended to the target's code list; a spelling the target already has in a writing system is
/// dropped there. Every use of the source (a natural class that lists it, a rule or affix process context that names it, an
/// inserted-phonemes step) then names the target, and the source is removed. An environment is text, and it stays valid because
/// the source's codes now belong to the target. Each refusal begins with a stable name.
/// </summary>
public static class MergePhonemeComposer
{
    /// <summary>Refusal name: the source and the target are the same phoneme.</summary>
    public const string Same = "phoneme-merge-same";

    /// <summary>Refusal name: the source has no written representation to move.</summary>
    public const string NothingToMove = "phoneme-merge-nothing-to-move";

    /// <summary>Refusal name: a representation of the source also belongs to a third phoneme or boundary.</summary>
    public const string CodeConflict = "phoneme-merge-code-conflict";

    /// <summary>Refusal name: an inserted-phonemes step would hold the target twice, which the step cannot.</summary>
    public const string InsertTwice = "phoneme-merge-insert-twice";

    /// <summary>Refusal name: the source is used in a way the merge cannot repoint.</summary>
    public const string Unsupported = "phoneme-merge-unsupported-use";

    /// <summary>The related-object kind that carries a rule the merged phoneme newly meets.</summary>
    public const string NewlyMetRuleKind = "newly-met-rule";

    /// <summary>The related-object kind that carries a rule the merge could not check (its reason is in Where).</summary>
    public const string UncheckedRuleKind = "unchecked-rule";

    /// <summary>The related-object kind that carries the codes the source gives the target.</summary>
    public const string CodesMovedKind = "codes-moved";

    /// <summary>The related-object kind that carries the codes dropped because the target already has them.</summary>
    public const string CodesDroppedKind = "codes-dropped";

    private sealed record CodePlan(IReadOnlyList<(int Ws, string Text)> Moved, IReadOnlyList<(int Ws, string Text)> Dropped);

    /// <summary>Composes the repointed uses, the source's removal and the codes added to the target.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, MergePhonemeIntent intent, Func<CanonicalId>? mintId = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var (source, target) = ResolvePair(cache, intent);
        var plans = Plan(cache, source, target);
        if (plans.Count == 0)
            throw new InvalidOperationException($"{NothingToMove}: the phoneme being merged has no written representation to move.");
        RequireNoConflict(cache, source, target, plans);

        var builder = new SoundSystemAuthoring.Builder(mintId, "Authored by the MergePhoneme composer.");
        var repoints = new List<OperationEnvelope>();
        var sourceId = SoundSystemAuthoring.Id(source);
        var targetId = SoundSystemAuthoring.Id(target).Value;
        foreach (var user in PhonemeUsers.References(cache, source))
            foreach (var referrer in user.Referrers)
                switch (referrer)
                {
                    case IPhNCSegments naturalClass:
                        repoints.Add(builder.Add(PhNCSegmentsSegmentsOperationKinds.RemoveRefSegments,
                            SoundSystemAuthoring.Id(naturalClass), new { member = sourceId.Value }));
                        if (!naturalClass.SegmentsRC.Contains(target))
                            repoints.Add(builder.Add(PhNCSegmentsSegmentsOperationKinds.AddRefSegments,
                                SoundSystemAuthoring.Id(naturalClass), new { member = targetId }, requires: [repoints[^1]]));
                        break;
                    case IPhSimpleContextSeg context:
                        repoints.Add(builder.Add(PhSimpleContextSegFeatureStructureOperationKinds.SetFeatureStructure,
                            SoundSystemAuthoring.Id(context), new { @ref = targetId }));
                        break;
                    case IMoInsertPhones insert:
                        RepointInsert(builder, repoints, insert, source, target);
                        break;
                    default:
                        throw new InvalidOperationException(
                            $"{Unsupported}: a {referrer.ClassName} (id {SoundSystemAuthoring.Id(referrer).Value}) holds the phoneme, " +
                            "and the merge cannot repoint that kind of object. Change that use first.");
                }
        var removal = builder.Add(PhonemeDeleteOperationKinds.DeletePhonemes, sourceId, new { }, requires: repoints);
        var placement = SoundSystemAuthoring.Append(target.CodesOS);
        foreach (var plan in plans.Where(item => item.Moved.Count > 0))
        {
            var code = builder.Create(PhTerminalUnitCodesOperationKinds.Create, SoundSystemAuthoring.Id(target),
                placement: placement, requires: [removal]);
            foreach (var (ws, text) in plan.Moved)
                builder.Text(PhCodeRepresentationOperationKinds.SetRepresentation, code, cache, ws, text);
            placement = new Placement(code, null);
        }
        return builder.Operations;
    }

    /// <summary>Returns the uses the merge repoints and the codes it moves or drops.</summary>
    public static IReadOnlyList<ComposedRelatedObject> ReadAffectedUsers(LcmCache cache, MergePhonemeIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var (source, target) = ResolvePair(cache, intent);
        var sourceId = SoundSystemAuthoring.Id(source).Value;
        var users = PhonemeUsers.References(cache, source).Select(user => new ComposedRelatedObject(user.Kind, user.Id,
            user.Text + " - now names the merged phoneme"));
        var plans = Plan(cache, source, target);
        var moved = plans.SelectMany(plan => plan.Moved).Select(Show).ToArray();
        var dropped = plans.SelectMany(plan => plan.Dropped).Select(Show).ToArray();
        var codes = new List<ComposedRelatedObject>();
        if (moved.Length > 0)
            codes.Add(new(CodesMovedKind, sourceId, "codes added to the target", moved));
        if (dropped.Length > 0)
            codes.Add(new(CodesDroppedKind, sourceId, "codes the target already has in that writing system", dropped));
        var grown = NaturalClassMembershipChanges.Report(cache, PhonemeUsers.References(cache, source).SelectMany(user => user.Referrers)
            .OfType<IPhNCSegments>().Select(naturalClass => new NaturalClassMembershipChanges.Change(naturalClass,
                naturalClass.SegmentsRC.Where(member => member != source).Append(target).Distinct().ToArray())).ToArray());
        string Show((int Ws, string Text) item) => $"{cache.WritingSystemFactory.GetStrFromWs(item.Ws)}: {item.Text}";
        return users.Concat(codes).Concat(NewlyMetRules(cache, source, target)).Concat(grown).DistinctBy(user => (user.Kind, user.Id))
            .OrderBy(user => user.Kind, StringComparer.Ordinal).ThenBy(user => user.Id, StringComparer.Ordinal).ToArray();
    }

    // A code keeps the writing systems where the target has no equal spelling.
    private static List<CodePlan> Plan(LcmCache cache, IPhPhoneme source, IPhPhoneme target)
    {
        var seen = new HashSet<(int, string)>();
        foreach (var code in target.CodesOS)
            foreach (var ws in code.Representation.AvailableWritingSystemIds)
                if (code.Representation.get_String(ws)?.Text is { Length: > 0 } text) seen.Add((ws, PhonemeUsers.Key(text)));
        var plans = new List<CodePlan>();
        foreach (var code in source.CodesOS)
        {
            var moved = new List<(int, string)>();
            var dropped = new List<(int, string)>();
            foreach (var ws in code.Representation.AvailableWritingSystemIds.OrderBy(ws => ws == cache.DefaultVernWs ? 0 : 1).ThenBy(ws => ws))
                if (code.Representation.get_String(ws)?.Text is { } text && PhonemeUsers.Key(text).Length > 0)
                    (seen.Add((ws, PhonemeUsers.Key(text))) ? moved : dropped).Add((ws, text));
            if (moved.Count + dropped.Count > 0) plans.Add(new(moved, dropped));
        }
        return plans;
    }

    // Replaced in place, as LibLCM's ContentRS.Replace does, so the other entries keep their positions.
    private static void RepointInsert(SoundSystemAuthoring.Builder builder, List<OperationEnvelope> repoints,
        IMoInsertPhones insert, IPhPhoneme source, IPhPhoneme target)
    {
        if (insert.ContentRS.Any(item => item.Guid == target.Guid))
            throw new InvalidOperationException(
                $"{InsertTwice}: an affix process step (id {SoundSystemAuthoring.Id(insert).Value}) inserts both phonemes, so after the " +
                "merge it would insert the same phoneme twice, which the step cannot hold. Change that step first.");
        if (insert.ContentRS.Count(item => item.Guid == source.Guid) > 1)
            throw new InvalidOperationException(
                $"{Unsupported}: an affix process step (id {SoundSystemAuthoring.Id(insert).Value}) holds the phoneme more than once, " +
                "and the merge repoints one entry per step. Change that step first.");
        repoints.Add(builder.Add(MoInsertPhonesReplaceOperationKinds.ReplaceRefContent, SoundSystemAuthoring.Id(insert),
            new { member = SoundSystemAuthoring.Id(source).Value, with = SoundSystemAuthoring.Id(target).Value }));
    }

    /// <summary>Rules whose contexts match the target but never matched the source.</summary>
    private static IEnumerable<ComposedRelatedObject> NewlyMetRules(LcmCache cache, IPhPhoneme source, IPhPhoneme target)
    {
        foreach (var rule in cache.LangProject.PhonologicalDataOA.PhonRulesOS.OfType<IPhSegmentRule>())
        {
            var where = new List<string>();
            var uncheckedReasons = new List<string>();
            foreach (var context in rule.StrucDescOS)
                Collect("input", context);
            if (rule is IPhRegularRule regular)
                foreach (var rhs in regular.RightHandSidesOS)
                {
                    if (rhs.LeftContextOA is { } left) Collect("left environment", left);
                    if (rhs.RightContextOA is { } right) Collect("right environment", right);
                }
            if (where.Count > 0)
                yield return new ComposedRelatedObject(NewlyMetRuleKind, SoundSystemAuthoring.Id(rule).Value,
                    EditPhonemeComposer.Named(rule.Name.BestAnalysisAlternative.Text, rule.Guid), where.Distinct().ToArray());
            if (uncheckedReasons.Count > 0)
                yield return new ComposedRelatedObject(UncheckedRuleKind, SoundSystemAuthoring.Id(rule).Value,
                    EditPhonemeComposer.Named(rule.Name.BestAnalysisAlternative.Text, rule.Guid),
                    [string.Join("; ", uncheckedReasons.Distinct())]);

            void Collect(string place, IPhPhonContext context)
            {
                switch (context)
                {
                    case IPhSimpleContextSeg { FeatureStructureRA: { } phoneme } when phoneme.Guid == target.Guid:
                        where.Add($"{place}: the phoneme itself");
                        break;
                    case IPhSimpleContextNC { FeatureStructureRA: IPhNCSegments naturalClass }
                        when naturalClass.SegmentsRC.Contains(target) && !naturalClass.SegmentsRC.Contains(source):
                        where.Add($"{place}: natural class '{EditPhonemeComposer.Named(naturalClass.Name.BestAnalysisAlternative.Text, naturalClass.Guid)}'");
                        break;
                    case IPhSimpleContextNC { FeatureStructureRA: IPhNCFeatures naturalClass } classContext:
                        if (classContext.PlusConstrRS.Count > 0 || classContext.MinusConstrRS.Count > 0)
                        {
                            uncheckedReasons.Add("its input or an environment uses a feature-based natural class with alpha feature variable constraints");
                            break;
                        }
                        var targetMatches = NaturalClassMembershipChanges.MatchesFeatureClass(target, naturalClass);
                        var sourceMatches = NaturalClassMembershipChanges.MatchesFeatureClass(source, naturalClass);
                        if (targetMatches is null || sourceMatches is null)
                            uncheckedReasons.Add("its input or an environment uses a feature-based natural class with unsupported or incomplete feature specifications");
                        else if (targetMatches.Value && !sourceMatches.Value)
                            where.Add($"{place}: natural class '{EditPhonemeComposer.Named(naturalClass.Name.BestAnalysisAlternative.Text, naturalClass.Guid)}'");
                        break;
                    case IPhIterationContext { MemberRA: { } member }:
                        Collect(place, member);
                        break;
                    case IPhSequenceContext sequence:
                        foreach (var member in sequence.MembersRS) Collect(place, member);
                        break;
                }
            }
        }
    }

    private static (IPhPhoneme Source, IPhPhoneme Target) ResolvePair(LcmCache cache, MergePhonemeIntent intent)
    {
        var source = Resolve(cache, intent.Source, "source");
        var target = Resolve(cache, intent.Target, "target");
        if (source.Guid == target.Guid)
            throw new InvalidOperationException($"{Same}: a phoneme cannot be merged into itself.");
        return (source, target);
    }

    private static IPhPhoneme Resolve(LcmCache cache, CanonicalId id, string role)
    {
        var phoneme = ReferenceFieldLowering.Resolve<IPhPhoneme>(cache, id, "MergePhoneme");
        if (!SoundSystemAuthoring.FirstSet(cache).PhonemesOC.Contains(phoneme))
            throw new InvalidOperationException(
                $"{EditPhonemeComposer.NotInInventory}: the {role} is not a phoneme of the first phoneme set.");
        return phoneme;
    }

    private static void RequireNoConflict(LcmCache cache, IPhPhoneme source, IPhPhoneme target, IReadOnlyList<CodePlan> plans)
    {
        var moved = plans.SelectMany(plan => plan.Moved).Where(item => item.Ws == cache.DefaultVernWs)
            .Select(item => PhonemeUsers.Key(item.Text)).ToArray();
        var inventory = SoundSystemAuthoring.FirstSet(cache);
        foreach (var unit in inventory.PhonemesOC.Cast<IPhTerminalUnit>().Concat(inventory.BoundaryMarkersOC)
                     .Where(unit => unit.Guid != source.Guid && unit.Guid != target.Guid && unit.Guid != LangProjectTags.kguidPhRuleWordBdry))
            foreach (var spelling in unit.CodesOS.Select(code => EditPhonemeComposer.Spelling(cache, code)).OfType<string>()
                         .Where(moved.Contains))
            {
                var kind = unit is IPhPhoneme ? "phoneme" : "boundary marker";
                var owner = unit.Name.get_String(cache.DefaultVernWs)?.Text ?? unit.Name.BestAnalysisAlternative.Text;
                throw new InvalidOperationException(
                    $"{CodeConflict}: '{spelling}' is also a representation of {kind} '{owner}' " +
                    $"(id {SoundSystemAuthoring.Id(unit).Value}). A spelling can belong to one phoneme only; " +
                    "fix that spelling with compose-edit-phoneme first.");
            }
    }
}
