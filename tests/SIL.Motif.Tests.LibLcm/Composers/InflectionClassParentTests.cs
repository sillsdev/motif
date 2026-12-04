using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;
using static SIL.Motif.Tests.Composers.AffixTestSupport;
using static SIL.Motif.Tests.Composers.RealParserReadings;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// "All classes except X" in FieldWorks terms: X stays top-level, the other classes become subclasses of one parent, an
/// affix is restricted to the parent, and a default class under the parent keeps unclassed stems.
/// </summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class InflectionClassParentTests(PristineProjectFixture pristine)
{
    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    [Fact]
    public void MovingClassesUnderAParentLowersToSubclassesAndKeepsStemsAndSubclasses()
    {
        using var cache = pristine.NewScratch();
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var x = AddInflectionClass(cache, category, "X");
        var a = AddInflectionClass(cache, category, "A");
        var b = AddInflectionClass(cache, category, "B");
        var parent = AddInflectionClass(cache, category, "P");
        var stem = AddStem(cache, "mama", category, a);

        var operations = EditInflectionClassParentComposer.Build(cache, new(a, parent));
        Assert.Equal(MoInflClassMoveOperationKinds.MoveToOwner, Assert.Single(operations).Kind);
        ApplyOps(cache, operations);
        ApplyOps(cache, EditInflectionClassParentComposer.Build(cache, new(b, parent)));

        var p = Get<IMoInflClass>(cache, parent);
        Assert.Equivalent(new[] { a.ToGuid(), b.ToGuid() }, p.SubclassesOC.Select(c => c.Guid).ToArray());
        Assert.Equal(category.ToGuid(), Get<IMoInflClass>(cache, x).Owner.Guid);
        Assert.Equal(p.Guid, Get<IMoInflClass>(cache, a).Owner.Guid);
        Assert.Equal(a.ToGuid(), Get<IMoStemMsa>(cache, stem.Msa).InflectionClassRA.Guid);

        // A parent moves with its subclasses, never under itself or its own subclass, and back to the top level.
        Assert.Throws<InvalidOperationException>(() => EditInflectionClassParentComposer.Build(cache, new(parent, a)));
        Assert.Throws<InvalidOperationException>(() => EditInflectionClassParentComposer.Build(cache, new(parent, parent)));
        Assert.Throws<InvalidOperationException>(() => EditInflectionClassParentComposer.Build(cache, new(a, parent)));
        ApplyOps(cache, EditInflectionClassParentComposer.Build(cache, new(parent, x)));
        Assert.Equal(2, Get<IMoInflClass>(cache, parent).SubclassesOC.Count);
        ApplyOps(cache, EditInflectionClassParentComposer.Build(cache, new(a, null)));
        Assert.Equal(category.ToGuid(), Get<IMoInflClass>(cache, a).Owner.Guid);
    }

    [Fact]
    public void ExcludeIsRefusedNamingTheRecipeAndThePage()
    {
        var affix = Json(new { target = "x", expectedInflectionClasses = Array.Empty<string>(), exclude = new[] { "y" } });
        var failure = Assert.Throws<ContractParseException>(() => EditAffixInflectionClassesIntentParser.Parse(affix));
        Assert.Contains("compose-edit-inflection-class-parent", failure.Message, StringComparison.Ordinal);
        Assert.Contains("default class", failure.Message, StringComparison.Ordinal);
        Assert.Contains("docs/parser-help/workflow/inflection-classes-all-except.md", failure.Message, StringComparison.Ordinal);
        var parent = Json(new { @class = "x", parent = (string?)null, excludeClasses = true });
        Assert.Contains("compose-edit-affix-inflection-classes",
            Assert.Throws<ContractParseException>(() => EditInflectionClassParentIntentParser.Parse(parent)).Message,
            StringComparison.Ordinal);
    }

    private static IEnumerable<string> Warnings(SIL.Motif.Model.DryRun.DryRun dryRun) => dryRun.ExpectedEffects
        .Where(effect => effect.Field == "dryRunWarning").Select(effect => effect.After["warning"]);

    [Fact]
    public void RestrictingAnAffixWarnsAboutUnclassedStemsUnlessADefaultIsSetOrInherited()
    {
        using var cache = pristine.NewScratch();
        var noun = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            Get<IPartOfSpeech>(cache, noun).Name.set_String(cache.DefaultAnalWs, "Noun"));
        var cls = AddInflectionClass(cache, noun, "P");
        var existing = cache.ServiceLocator.GetInstance<IMoStemMsaRepository>().AllInstances()
            .Where(stem => stem.InflectionClassRA is null && stem.Owner is ILexEntry && stem.PartOfSpeechRA is { } pos &&
                LexicalFormAuthoring.InCategoryOrAncestor(Get<IPartOfSpeech>(cache, noun), pos))
            .Select(stem => stem.Owner.Guid).Distinct().Count();
        AddStem(cache, "mama", noun, cls);
        AddStem(cache, "tata", noun);
        AddStem(cache, "kiki", noun);
        var (_, _, form) = AddInflectionalPrefix(cache, "ni", noun);
        var restrict = EditAffixInflectionClassesComposer.Build(cache, new(form, [], [cls]));

        var warning = Assert.Single(Warnings(ScratchDryRun.Of(cache, Proposal(restrict))));
        Assert.StartsWith($"{existing + 2} unclassed stems of Noun cannot take ni", warning, StringComparison.Ordinal);
        Assert.Contains("default inflection class", warning, StringComparison.Ordinal);

        // With a default on the category the same Draft is clean.
        ApplyOps(cache, EditPartOfSpeechInflectionClassDefaultComposer.Build(cache, new(noun, null, cls)));
        Assert.Empty(Warnings(ScratchDryRun.Of(cache, Proposal(restrict))));

        // Clearing it brings the warning back.
        ApplyOps(cache, EditPartOfSpeechInflectionClassDefaultComposer.Build(cache, new(noun, cls, null)));
        Assert.Single(Warnings(ScratchDryRun.Of(cache, Proposal(restrict))));
    }

    private static string[] ReachWarnings(SIL.Motif.Model.DryRun.DryRun dryRun) =>
        Warnings(dryRun).Where(text => text.Contains("changes class reach", StringComparison.Ordinal)).ToArray();

    [Fact]
    public void ReparentingNamesTheAllomorphAndTheDerivationalFromClassWhoseReachChanges()
    {
        using var cache = pristine.NewScratch();
        var noun = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var parent = AddInflectionClass(cache, noun, "P");
        var moved = AddInflectionClass(cache, noun, "C");
        var unrelated = AddInflectionClass(cache, noun, "Z");
        var (_, _, ni) = AddInflectionalPrefix(cache, "ni", noun);
        var (_, _, ku) = AddInflectionalPrefix(cache, "ku", noun);
        ApplyOps(cache, EditAffixInflectionClassesComposer.Build(cache, new(ni, [], [parent])));
        ApplyOps(cache, EditAffixInflectionClassesComposer.Build(cache, new(ku, [], [unrelated])));
        var (derivation, _, _) = AddInflectionalPrefix(cache, "mu", noun);
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var entry = Get<ILexEntry>(cache, derivation);
            var msa = cache.ServiceLocator.GetInstance<IMoDerivAffMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(msa);
            msa.FromInflectionClassRA = Get<IMoInflClass>(cache, parent);
        });

        var warnings = ReachWarnings(ScratchDryRun.Of(cache,
            Proposal(EditInflectionClassParentComposer.Build(cache, new(moved, parent)))));

        var allomorphs = Assert.Single(warnings, text => text.Contains("allomorph restriction(s)", StringComparison.Ordinal));
        Assert.Contains("gain C and its 0 subclasses", allomorphs, StringComparison.Ordinal);
        Assert.Contains("allomorph ni", allomorphs, StringComparison.Ordinal);
        Assert.Contains("(restricted to P)", allomorphs, StringComparison.Ordinal);
        Assert.DoesNotContain("ku", allomorphs, StringComparison.Ordinal);
        var from = Assert.Single(warnings, text => text.Contains("derivational from-class restriction(s)", StringComparison.Ordinal));
        Assert.Contains("derivational affix", from, StringComparison.Ordinal);
        Assert.Contains("(from class P)", from, StringComparison.Ordinal);
        Assert.DoesNotContain("restricted to Z", string.Join("\n", warnings), StringComparison.Ordinal);
    }

    [Fact]
    public void ReparentingToTheTopLevelNamesWhatTheMovedSubtreeLeavesAndAnUnrelatedClassIsSilent()
    {
        using var cache = pristine.NewScratch();
        var noun = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var parent = AddInflectionClass(cache, noun, "P");
        var moved = AddInflectionClass(cache, noun, "C");
        var unrelated = AddInflectionClass(cache, noun, "Z");
        ApplyOps(cache, EditInflectionClassParentComposer.Build(cache, new(moved, parent)));
        var (_, _, ni) = AddInflectionalPrefix(cache, "ni", noun);
        ApplyOps(cache, EditAffixInflectionClassesComposer.Build(cache, new(ni, [], [unrelated])));
        var stem = AddStem(cache, "mama", noun, moved);

        // Only an affix restricted to Z exists, and Z is on neither owner chain: nothing to name.
        Assert.Empty(ReachWarnings(ScratchDryRun.Of(cache, Proposal(EditInflectionClassParentComposer.Build(cache, new(moved, null))))));

        var (_, _, ku) = AddInflectionalPrefix(cache, "ku", noun);
        ApplyOps(cache, EditAffixInflectionClassesComposer.Build(cache, new(ku, [], [parent])));
        var warnings = ReachWarnings(ScratchDryRun.Of(cache, Proposal(EditInflectionClassParentComposer.Build(cache, new(moved, null)))));
        Assert.Contains(warnings, text => text.Contains("allomorph restriction(s) lose C", StringComparison.Ordinal) &&
            text.Contains("allomorph ku", StringComparison.Ordinal) && text.Contains("(restricted to P)", StringComparison.Ordinal));
        Assert.Contains(warnings, text => text.Contains("stem class(es) are no longer reached by affixes restricted to P", StringComparison.Ordinal) &&
            text.Contains($"stem mama (class C) [{stem.Msa.Value}]", StringComparison.Ordinal));
    }

    [Fact]
    public void ReparentingNamesAPhonologicalRuleFeatureAndACompoundRuleOutputClass()
    {
        using var cache = pristine.NewScratch();
        var noun = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var parent = AddInflectionClass(cache, noun, "P");
        var moved = AddInflectionClass(cache, noun, "C");
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var phonology = cache.LangProject.PhonologicalDataOA;
            phonology.PhonRuleFeatsOA ??= cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
            var feat = cache.ServiceLocator.GetInstance<IPhPhonRuleFeatFactory>().Create();
            phonology.PhonRuleFeatsOA.PossibilitiesOS.Add(feat);
            feat.Name.set_String(cache.DefaultAnalWs, "classP");
            feat.ItemRA = Get<IMoInflClass>(cache, parent);
            var rule = cache.ServiceLocator.GetInstance<IMoEndoCompoundFactory>().Create();
            cache.LangProject.MorphologicalDataOA.CompoundRulesOS.Add(rule);
            rule.Name.set_String(cache.DefaultAnalWs, "N-N");
            var output = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
            rule.OverridingMsaOA = output;
            output.InflectionClassRA = Get<IMoInflClass>(cache, moved);
        });

        var warnings = ReachWarnings(ScratchDryRun.Of(cache,
            Proposal(EditInflectionClassParentComposer.Build(cache, new(moved, parent)))));

        Assert.Contains(warnings, text => text.Contains("phonological rule feature(s) gain C", StringComparison.Ordinal) &&
            text.Contains("phonological rule feature classP (names class P)", StringComparison.Ordinal));
        Assert.Contains(warnings, text => text.Contains("compound rule N-N output (class C)", StringComparison.Ordinal));
    }

    [Fact]
    public void AClassMovedOutOfAClassThatAlsoLeavesIsJudgedAgainstTheOriginalChain()
    {
        using var cache = pristine.NewScratch();
        var noun = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var x = AddInflectionClass(cache, noun, "X");
        var b = AddInflectionClass(cache, noun, "B");
        var a = AddInflectionClass(cache, noun, "A");
        ApplyOps(cache, EditInflectionClassParentComposer.Build(cache, new(b, x)));
        ApplyOps(cache, EditInflectionClassParentComposer.Build(cache, new(a, b)));
        AddStem(cache, "mama", noun, a);
        var (_, _, ni) = AddInflectionalPrefix(cache, "ni", noun);
        ApplyOps(cache, EditAffixInflectionClassesComposer.Build(cache, new(ni, [], [x])));

        var operations = EditInflectionClassParentComposer.Build(cache, new(b, null))
            .Concat(EditInflectionClassParentComposer.Build(cache, new(a, null))).ToArray();
        var warnings = ReachWarnings(ScratchDryRun.Of(cache, Proposal(operations)));

        Assert.Contains(warnings, text => text.Contains("stem class(es) are no longer reached by affixes restricted to", StringComparison.Ordinal) &&
            text.Contains("stem mama (class A)", StringComparison.Ordinal));
    }

    [Fact]
    public void ADraftThatMovesAClassAndDeletesItsUnusedSubclassStillListsTheReachChange()
    {
        using var cache = pristine.NewScratch();
        var noun = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var parent = AddInflectionClass(cache, noun, "P");
        var moved = AddInflectionClass(cache, noun, "C");
        var leaf = AddInflectionClass(cache, noun, "D");
        ApplyOps(cache, EditInflectionClassParentComposer.Build(cache, new(leaf, moved)));
        var (_, _, ni) = AddInflectionalPrefix(cache, "ni", noun);
        ApplyOps(cache, EditAffixInflectionClassesComposer.Build(cache, new(ni, [], [parent])));

        var operations = EditInflectionClassParentComposer.Build(cache, new(moved, parent))
            .Concat(DeleteUnusedObjectsComposer.BuildInflectionClass(cache, new(leaf, "D"))).ToArray();
        var warnings = ReachWarnings(ScratchDryRun.Of(cache, Proposal(operations)));

        Assert.Contains(warnings, text => text.Contains("allomorph restriction(s) gain C", StringComparison.Ordinal) &&
            text.Contains("allomorph ni", StringComparison.Ordinal));
    }

    [Fact]
    public void ADefaultOutsideTheRestrictedClassesStillWarnsAndNamesIt()
    {
        using var cache = pristine.NewScratch();
        var noun = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            Get<IPartOfSpeech>(cache, noun).Name.set_String(cache.DefaultAnalWs, "Noun"));
        var parent = AddInflectionClass(cache, noun, "P");
        var x = AddInflectionClass(cache, noun, "X");
        var child = AddInflectionClass(cache, noun, "A");
        ApplyOps(cache, EditInflectionClassParentComposer.Build(cache, new(child, parent)));
        AddStem(cache, "tata", noun);
        var (_, _, form) = AddInflectionalPrefix(cache, "ni", noun);
        var restrict = EditAffixInflectionClassesComposer.Build(cache, new(form, [], [parent]));

        // A default under P (here a subclass) is within the restriction: no warning.
        ApplyOps(cache, EditPartOfSpeechInflectionClassDefaultComposer.Build(cache, new(noun, null, child)));
        Assert.Empty(Warnings(ScratchDryRun.Of(cache, Proposal(restrict))));

        // A default that is the top-level X is outside P: the Tamil trap.
        ApplyOps(cache, EditPartOfSpeechInflectionClassDefaultComposer.Build(cache, new(noun, child, x)));
        var warning = Assert.Single(Warnings(ScratchDryRun.Of(cache, Proposal(restrict))));
        Assert.Contains("default class X of Noun is outside P", warning, StringComparison.Ordinal);
        Assert.Contains("unclassed stems cannot take ni", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void AnInheritedParentCategoryDefaultClearsTheWarning()
    {
        using var cache = pristine.NewScratch();
        var parentPos = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        IPartOfSpeech child = null!;
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            child = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create();
            Get<IPartOfSpeech>(cache, parentPos).SubPossibilitiesOS.Add(child);
            child.Name.set_String(cache.DefaultAnalWs, "child");
        });
        var childId = Id(child);
        var cls = AddInflectionClass(cache, parentPos, "P");
        AddStem(cache, "tata", childId);
        var (_, _, form) = AddInflectionalPrefix(cache, "ni", childId);
        var restrict = EditAffixInflectionClassesComposer.Build(cache, new(form, [], [cls]));
        Assert.Single(Warnings(ScratchDryRun.Of(cache, Proposal(restrict))));

        ApplyOps(cache, EditPartOfSpeechInflectionClassDefaultComposer.Build(cache, new(parentPos, null, cls)));
        Assert.Empty(Warnings(ScratchDryRun.Of(cache, Proposal(restrict))));
    }
}
