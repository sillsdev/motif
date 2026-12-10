using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>Moving a part of speech under another, as FieldWorks' Categories list does by dragging it.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class PartOfSpeechParentTests(PristineProjectFixture pristine)
{
    private static IPartOfSpeech Sub(LcmCache cache, IPartOfSpeech parent, string name)
    {
        IPartOfSpeech child = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            child = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create();
            parent.SubPossibilitiesOS.Add(child);
            child.Name.set_String(cache.DefaultAnalWs, name);
        });
        return child;
    }

    private static string[] Warnings(SIL.Motif.Model.DryRun.DryRun dryRun) => dryRun.ExpectedEffects
        .Where(effect => effect.Field == "dryRunWarning").Select(effect => effect.After["warning"]).ToArray();

    [Fact]
    public void AMoveAppliesKeepsEverythingTheCategoryOwnsAndMovesBackToTheTopLevel()
    {
        using var cache = pristine.NewScratch();
        var verb = AddCategory(cache, "Verb");
        var noun = AddCategory(cache, "Noun");
        var moved = Get<IPartOfSpeech>(cache, noun);
        var kin = Sub(cache, moved, "Kin");
        var cls = AddInflectionClass(cache, noun, "G1");
        var (_, stem, _) = AddStem(cache, "baba", noun, cls);

        var operations = EditPartOfSpeechParentComposer.Build(cache, new(noun, verb));
        Assert.Equal(PartOfSpeechMoveOperationKinds.MoveToOwner, Assert.Single(operations).Kind);
        ApplyOps(cache, operations);

        Assert.Equal(verb.ToGuid(), moved.Owner.Guid);
        Assert.Equal(kin.Guid, Assert.Single(moved.SubPossibilitiesOS).Guid);
        Assert.Equal(cls.ToGuid(), Assert.Single(moved.InflectionClassesOC).Guid);
        Assert.Equal(noun.ToGuid(), Get<IMoStemMsa>(cache, stem).PartOfSpeechRA!.Guid);
        Assert.Equal(cls.ToGuid(), Get<IMoStemMsa>(cache, stem).InflectionClassRA!.Guid);

        ApplyOps(cache, EditPartOfSpeechParentComposer.Build(cache, new(noun, null)));
        Assert.Same(cache.LangProject.PartsOfSpeechOA, moved.Owner);
        Assert.Equal(kin.Guid, Assert.Single(moved.SubPossibilitiesOS).Guid);
    }

    [Fact]
    public void ACycleAndAnUnchangedParentAreRefusedWithCodes()
    {
        using var cache = pristine.NewScratch();
        var noun = AddCategory(cache, "Noun");
        var kin = Id(Sub(cache, Get<IPartOfSpeech>(cache, noun), "Kin"));
        var deep = Id(Sub(cache, Get<IPartOfSpeech>(cache, kin), "Deep"));

        foreach (var parent in new[] { noun, kin, deep })
            Assert.Equal(RefusalCodes.EditPartOfSpeechParentCycle, Assert.Throws<CategoryEditRefusalException>(
                () => EditPartOfSpeechParentComposer.Build(cache, new(noun, parent))).Code);
        Assert.Equal(RefusalCodes.EditPartOfSpeechParentSameParent, Assert.Throws<CategoryEditRefusalException>(
            () => EditPartOfSpeechParentComposer.Build(cache, new(kin, noun))).Code);
        Assert.Equal(RefusalCodes.EditPartOfSpeechParentSameParent, Assert.Throws<CategoryEditRefusalException>(
            () => EditPartOfSpeechParentComposer.Build(cache, new(noun, null))).Code);
    }

    [Fact]
    public void TheDryRunSaysWhatMovesWithTheCategoryAndWhatTheNewAncestorChangesForAffixes()
    {
        using var cache = pristine.NewScratch();
        var verb = AddCategory(cache, "Verb");
        var noun = AddCategory(cache, "Noun");
        var kin = Sub(cache, Get<IPartOfSpeech>(cache, noun), "Kin");
        AddInflectionClass(cache, noun, "G1");
        AddStem(cache, "baba", noun);
        AddInflectionalPrefix(cache, "ni", verb);

        var dryRun = ScratchDryRun.Of(cache, Proposal(EditPartOfSpeechParentComposer.Build(cache, new(noun, verb))));
        var warning = Assert.Single(Warnings(dryRun), text => text.StartsWith("Moving part of speech", StringComparison.Ordinal));

        Assert.Contains("Noun moves from the top level to Verb with its 1 subcategories, 1 inflection classes", warning, StringComparison.Ordinal);
        Assert.Contains("affix analyses of Verb start reaching Noun and its subcategories", warning, StringComparison.Ordinal);
        Assert.Contains("1 affix analyses", warning, StringComparison.Ordinal);
        Assert.Contains("keep their identity", warning, StringComparison.Ordinal);
        Assert.NotNull(kin);
    }

    [Fact]
    public void ADraftThatPutsACategoryUnderItsOwnChildAtApplyIsStillRefused()
    {
        using var cache = pristine.NewScratch();
        var noun = AddCategory(cache, "Noun");
        var kin = Sub(cache, Get<IPartOfSpeech>(cache, noun), "Kin");
        var stale = new OperationEnvelope(CanonicalId.Mint(), PartOfSpeechMoveOperationKinds.MoveToOwner, target: noun,
            after: JsonSerializer.SerializeToElement(new
            {
                fromOwner = Id(cache.LangProject.PartsOfSpeechOA).Value, fromIsList = true, toOwner = Id(kin).Value, toIsList = false,
            }), rationale: "x");
        Assert.Throws<InvalidOperationException>(() => { _ = ScratchDryRun.Of(cache, Proposal([stale])); });
    }

    [Fact]
    public void TheIntentIsClosedAndNeedsAParent()
    {
        Assert.Throws<ContractParseException>(() => EditPartOfSpeechParentIntentParser.Parse(
            JsonSerializer.SerializeToElement(new { partOfSpeech = "x" })));
        Assert.Throws<ContractParseException>(() => EditPartOfSpeechParentIntentParser.Parse(
            JsonSerializer.SerializeToElement(new { partOfSpeech = "x", parent = (string?)null, extra = 1 })));
    }
}
