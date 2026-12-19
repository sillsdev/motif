using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Affected;

/// <summary>
/// One edit of each kind the cascade relaxes, with a word whose parse changes: the word must be in the Affected Set, or the
/// set must fall back to the whole corpus. The screen is a stand-in that answers maybe for a word when a marked object of a
/// side is among the objects that side's parse of the word passes through.
/// </summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class AffectedSixKindsTests(PristineProjectFixture pristine)
{
    private static string Id(Guid guid) => CanonicalId.FromGuid(guid).Value;

    private static OperationEnvelope Op(string kind, Guid? target = null, Guid? entity = null, object? after = null) => new(
        CanonicalId.Mint("op/"), kind, entityId: entity is { } created ? CanonicalId.FromGuid(created) : null,
        target: target is { } existing ? CanonicalId.FromGuid(existing) : null,
        after: after is null ? null : JsonSerializer.SerializeToElement(after));

    private static void Edit(LcmCache cache, Action change) => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, change);

    // What a word's parse passes through on each grammar: the entry, affix, rule and feature ids it reads.
    private sealed record Parse(string Form, Guid[] Before, Guid[] After);

    private static AffectedSetResult SetOf(AffectedMarks marks, params Parse[] parses)
    {
        bool Reaches(IReadOnlyList<MarkedObject> objects, Guid[] path) =>
            objects.Any(item => item.Id is not null && path.Contains(Guid.Parse(item.Id)));
        var words = parses.Select(parse =>
        {
            var reached = marks.Queries.Where(query => Reaches(query.Before, parse.Before) || Reaches(query.After, parse.After)).Select(query => query.Name).ToArray();
            return new MarkedWord(parse.Form, reached.Length > 0 ? "maybe" : "no", reached, null);
        }).ToArray();
        var universe = AffectedSet.Universe(parses.Select(parse => parse.Form), []);
        return AffectedSet.Compute(universe, marks, new MarkedScreenRun(words, [], null, "fake", 0));
    }

    private static string[] Forms(AffectedSetResult set) => [.. set.Rows.Select(row => row.Form)];

    private IMoStemMsa StemMsa(LcmCache cache, Guid entry) =>
        cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(entry).MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().First();

    private ILexEntry Entry(LcmCache cache, Guid entry) => cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(entry);

    private IPartOfSpeech Pos(LcmCache cache) => cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);

    private static IMoDerivAffMsa NewDerivAffix(LcmCache cache, ILexEntry owner, Guid id)
    {
        var msa = cache.ServiceLocator.GetInstance<IMoDerivAffMsaFactory>().Create(id);
        owner.MorphoSyntaxAnalysesOC.Add(msa);
        return msa;
    }

    [Fact]
    public void AnAdHocProhibitionAddedBetweenAStemAndAnAffixSelectsAWordThatHeldBoth()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (affixId, prohibitionId) = (Guid.NewGuid(), Guid.NewGuid());
        Edit(before, () => NewDerivAffix(before, Entry(before, pristine.Seed.SecondEntryId), affixId));
        Edit(after, () =>
        {
            var affix = NewDerivAffix(after, Entry(after, pristine.Seed.SecondEntryId), affixId);
            var prohibition = after.ServiceLocator.GetInstance<IMoMorphAdhocProhibFactory>().Create(prohibitionId);
            after.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(prohibition);
            prohibition.FirstMorphemeRA = StemMsa(after, pristine.Seed.FirstEntryId);
            prohibition.RestOfMorphsRS.Add(affix);
        });

        var marks = AffectedMarks.Compute([Op("grammar/moMorphData/createAdhocCoProhibitions", after.LangProject.MorphologicalDataOA.Guid, prohibitionId)], before, after);
        var set = SetOf(marks,
            new Parse("stem-affix", [pristine.Seed.FirstEntryId, affixId], []),
            new Parse("bystander", [pristine.Seed.SecondEntryId], [pristine.Seed.SecondEntryId]));

        Assert.Null(set.WholeCorpusReason);
        Assert.Equal(["stem-affix"], Forms(set));
    }

    [Fact]
    public void AnAdHocProhibitionDeletedBetweenTwoAllomorphsSelectsAWordOnlyTheAfterGrammarParses()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var prohibitionId = Guid.NewGuid();
        Edit(before, () =>
        {
            var prohibition = before.ServiceLocator.GetInstance<IMoAlloAdhocProhibFactory>().Create(prohibitionId);
            before.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(prohibition);
            prohibition.FirstAllomorphRA = Entry(before, pristine.Seed.FirstEntryId).LexemeFormOA;
            prohibition.RestOfAllosRS.Add(Entry(before, pristine.Seed.SecondEntryId).LexemeFormOA);
        });

        var marks = AffectedMarks.Compute([Op("grammar/moAdhocProhib/delete", prohibitionId)], before, after);
        var set = SetOf(marks, new Parse("both", [], [pristine.Seed.FirstEntryId, pristine.Seed.SecondEntryId]));

        Assert.Equal(["both"], Forms(set));
    }

    [Fact]
    public void AStemNameDeletedSelectsTheWordsOfTheEntryThatCarriesItAndOfTheAffixThatRequiresIt()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (nameId, affixId) = (Guid.NewGuid(), Guid.NewGuid());
        Edit(before, () =>
        {
            var name = before.ServiceLocator.GetInstance<IMoStemNameFactory>().Create(nameId);
            Pos(before).StemNamesOC.Add(name);
            ((IMoStemAllomorph)Entry(before, pristine.Seed.FirstEntryId).LexemeFormOA).StemNameRA = name;
            NewDerivAffix(before, Entry(before, pristine.Seed.SecondEntryId), affixId).FromStemNameRA = name;
        });
        Edit(after, () => NewDerivAffix(after, Entry(after, pristine.Seed.SecondEntryId), affixId));

        var marks = AffectedMarks.Compute([Op("grammar/moStemName/delete", nameId)], before, after);
        var set = SetOf(marks,
            new Parse("named-root", [pristine.Seed.FirstEntryId], [pristine.Seed.FirstEntryId]),
            new Parse("requiring-affix", [affixId], [affixId]),
            new Parse("bystander", [Guid.NewGuid()], [Guid.NewGuid()]));

        Assert.Null(set.WholeCorpusReason);
        Assert.Equal(["named-root", "requiring-affix"], Forms(set));
    }

    [Fact]
    public void AnExceptionFeatureSwappedOnAStemSelectsTheStemWordsAndTheWordsOfAnAffixThatTestsEitherFeature()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (oldId, newId, affixId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        void Build(LcmCache cache, bool swapped)
        {
            var list = cache.LangProject.MorphologicalDataOA.ProdRestrictOA;
            var factory = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>();
            var (old, current) = (factory.Create(oldId), factory.Create(newId));
            list.PossibilitiesOS.Add(old);
            list.PossibilitiesOS.Add(current);
            var stem = StemMsa(cache, pristine.Seed.FirstEntryId);
            stem.ProdRestrictRC.Add(swapped ? current : old);
            NewDerivAffix(cache, Entry(cache, pristine.Seed.SecondEntryId), affixId).FromProdRestrictRC.Add(old);
        }
        Edit(before, () => Build(before, false));
        Edit(after, () => Build(after, true));

        var marks = AffectedMarks.Compute([Op("grammar/moStemMsa/replaceRefProdRestrict", StemMsa(before, pristine.Seed.FirstEntryId).Guid,
            after: new { old = Id(oldId), @new = Id(newId) })], before, after);
        // The affix holds neither the stem nor a mark of its own: only the feature ids reach it.
        var set = SetOf(marks,
            new Parse("stem", [pristine.Seed.FirstEntryId], [pristine.Seed.FirstEntryId]),
            new Parse("tester-of-old", [affixId, oldId], [affixId, oldId]),
            new Parse("tester-of-new", [affixId, newId], [affixId, newId]),
            new Parse("bystander", [Guid.NewGuid()], [Guid.NewGuid()]));

        var query = Assert.Single(marks.Queries);
        foreach (var side in new[] { query.Before, query.After })
        {
            Assert.Contains(side, item => item.Kind == "feature" && item.Id == oldId.ToString("D"));
            Assert.Contains(side, item => item.Kind == "feature" && item.Id == newId.ToString("D"));
        }
        Assert.Equal(["stem", "tester-of-new", "tester-of-old"], Forms(set));
    }

    [Fact]
    public void AnExceptionFeatureDeletedSelectsTheWordsOfEveryHolderAndTesterOfIt()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var featureId = Guid.NewGuid();
        Edit(before, () =>
        {
            var feature = before.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create(featureId);
            before.LangProject.MorphologicalDataOA.ProdRestrictOA.PossibilitiesOS.Add(feature);
            StemMsa(before, pristine.Seed.FirstEntryId).ProdRestrictRC.Add(feature);
        });

        var marks = AffectedMarks.Compute([Op("lists/cmPossibility/delete", featureId)], before, after);
        var set = SetOf(marks, new Parse("holder", [pristine.Seed.FirstEntryId], [pristine.Seed.FirstEntryId]));

        Assert.Equal(["holder"], Forms(set));
    }

    [Fact]
    public void AnInflectionClassMovedUnderAnotherParentSelectsTheWordsOfItsDescendantsAndOfTheAffixOfTheOldParent()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (parentId, newParentId, childId, grandchildId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        void Build(LcmCache cache, bool moved)
        {
            var factory = cache.ServiceLocator.GetInstance<IMoInflClassFactory>();
            var pos = Pos(cache);
            var (parent, newParent, child, grandchild) = (factory.Create(parentId), factory.Create(newParentId), factory.Create(childId), factory.Create(grandchildId));
            pos.InflectionClassesOC.Add(parent);
            pos.InflectionClassesOC.Add(newParent);
            (moved ? newParent : parent).SubclassesOC.Add(child);
            child.SubclassesOC.Add(grandchild);
            StemMsa(cache, pristine.Seed.FirstEntryId).InflectionClassRA = grandchild;
            var allomorph = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
            Entry(cache, pristine.Seed.SecondEntryId).AlternateFormsOS.Add(allomorph);
            allomorph.InflectionClassesRC.Add(parent);
        }
        Edit(before, () => Build(before, false));
        Edit(after, () => Build(after, true));

        var marks = AffectedMarks.Compute([Op("grammar/moInflClass/moveToOwner", childId, after: new { owner = Id(newParentId) })], before, after);
        // The old parent's affix is a referrer on the Baseline only.
        var set = SetOf(marks,
            new Parse("grandchild-stem", [pristine.Seed.FirstEntryId], [pristine.Seed.FirstEntryId]),
            new Parse("old-parent-affix", [pristine.Seed.SecondEntryId], []),
            new Parse("class-bit", [grandchildId], [grandchildId]),
            new Parse("bystander", [Guid.NewGuid()], [Guid.NewGuid()]));

        var query = Assert.Single(marks.Queries);
        foreach (var side in new[] { query.Before, query.After })
            foreach (var id in new[] { parentId, newParentId, childId, grandchildId })
                Assert.Contains(side, item => item.Kind == "feature" && item.Id == id.ToString("D"));
        Assert.Equal(["class-bit", "grandchild-stem", "old-parent-affix"], Forms(set));
    }

    [Fact]
    public void AnAffixRequiredCategoryChangedSelectsTheAffixWords()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var affixId = Guid.NewGuid();
        Edit(before, () => NewDerivAffix(before, Entry(before, pristine.Seed.SecondEntryId), affixId).FromPartOfSpeechRA = Pos(before));
        Edit(after, () => NewDerivAffix(after, Entry(after, pristine.Seed.SecondEntryId), affixId));

        var marks = AffectedMarks.Compute([Op("grammar/moDerivAffMsa/setFromPartOfSpeech", affixId, after: new { value = (string?)null })], before, after);
        var set = SetOf(marks, new Parse("affixed", [], [affixId]), new Parse("bystander", [pristine.Seed.SecondEntryId], [pristine.Seed.SecondEntryId]));

        Assert.Null(set.WholeCorpusReason);
        Assert.Equal(["affixed"], Forms(set));
    }

    [Fact]
    public void ACompoundNonHeadCategoryRelaxedSelectsAWordOnlyTheAfterGrammarParses()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (ruleId, nonHeadId) = (Guid.NewGuid(), Guid.NewGuid());
        void Build(LcmCache cache, bool relaxed)
        {
            var rule = cache.ServiceLocator.GetInstance<IMoEndoCompoundFactory>().Create(ruleId);
            cache.LangProject.MorphologicalDataOA.CompoundRulesOS.Add(rule);
            var nonHead = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create(nonHeadId);
            rule.RightMsaOA = nonHead;
            if (!relaxed) nonHead.PartOfSpeechRA = Pos(cache);
        }
        Edit(before, () => Build(before, false));
        Edit(after, () => Build(after, true));

        var marks = AffectedMarks.Compute([Op("grammar/moStemMsa/setPartOfSpeech", nonHeadId, after: new { value = (string?)null })], before, after);
        var set = SetOf(marks, new Parse("sunwalk", [], [ruleId]), new Parse("bystander", [Guid.NewGuid()], [Guid.NewGuid()]));

        Assert.Equal(["sunwalk"], Forms(set));
    }

    private static void PopulateTemplate(LcmCache cache, IMoInflAffixTemplate template, ILexEntry owner, Guid? slotId = null)
    {
        var pos = cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(owner.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().FirstOrDefault()?.PartOfSpeechRA?.Guid ?? template.Owner.Guid);
        var slot = slotId is { } id
            ? cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create(id)
            : cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create();
        pos.AffixSlotsOC.Add(slot);
        template.SuffixSlotsRS.Add(slot);
        var affix = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
        owner.MorphoSyntaxAnalysesOC.Add(affix);
        affix.SlotsRC.Add(slot);
    }

    [Fact]
    public void AnEditOfAPartOfSpeechAnAnalysisUsesMarksTheCategory()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var otherId = Guid.NewGuid();
        Guid listId = Guid.Empty;
        Edit(before, () =>
        {
            listId = before.LangProject.PartsOfSpeechOA.Guid;
            before.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(before.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create(otherId));
        });
        Edit(after, () =>
        {
            var other = after.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create(otherId);
            after.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(other);
            other.SubPossibilitiesOS.Add(Pos(after));
        });

        var marks = AffectedMarks.Compute([Op("grammar/partOfSpeech/moveToOwner", pristine.Seed.PartOfSpeechId,
            after: new { fromOwner = Id(listId), fromIsList = true, toOwner = Id(otherId), toIsList = false })], before, after);
        var set = SetOf(marks,
            new Parse("in-category", [pristine.Seed.PartOfSpeechId], [pristine.Seed.PartOfSpeechId]),
            new Parse("other", [Guid.NewGuid()], [Guid.NewGuid()]));

        var op = Assert.Single(marks.Operations);
        Assert.Equal(OperationDisposition.Marked, op.Disposition);
        Assert.Null(set.WholeCorpusReason);
        Assert.Equal(["in-category"], Forms(set));
        Assert.Contains(op.Query!.Before, item => item == new MarkedObject("category", pristine.Seed.PartOfSpeechId.ToString("D"), false));
        Assert.Contains(op.Query!.After, item => item == new MarkedObject("category", pristine.Seed.PartOfSpeechId.ToString("D"), false));
    }

    [Fact]
    public void AnAffixTemplateCreatedUnderAPartOfSpeechMarksTheTemplate()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var templateId = Guid.NewGuid();
        Edit(after, () =>
        {
            var template = after.ServiceLocator.GetInstance<IMoInflAffixTemplateFactory>().Create(templateId);
            Pos(after).AffixTemplatesOS.Add(template);
            PopulateTemplate(after, template, Entry(after, pristine.Seed.SecondEntryId));
        });

        var marks = AffectedMarks.Compute([Op("grammar/partOfSpeech/createAffixTemplates", pristine.Seed.PartOfSpeechId, templateId)], before, after);
        var set = SetOf(marks,
            new Parse("bare-stem", [], [templateId]),
            new Parse("bystander", [Guid.NewGuid()], [Guid.NewGuid()]));

        var op = Assert.Single(marks.Operations);
        Assert.Equal(OperationDisposition.Marked, op.Disposition);
        Assert.Null(set.WholeCorpusReason);
        Assert.Equal(["bare-stem"], Forms(set));
        Assert.Contains(op.Query!.Before, item => item == new MarkedObject("template", templateId.ToString("D"), true));
        Assert.Contains(op.Query!.After, item => item == new MarkedObject("template", templateId.ToString("D"), true));
    }

    [Fact]
    public void AnAffixTemplateMovedToAnotherPartOfSpeechMarksTheTemplate()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (templateId, otherId, slotId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        void Build(LcmCache cache, bool moved)
        {
            var other = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create(otherId);
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(other);
            var template = cache.ServiceLocator.GetInstance<IMoInflAffixTemplateFactory>().Create(templateId);
            (moved ? other : Pos(cache)).AffixTemplatesOS.Add(template);
            PopulateTemplate(cache, template, Entry(cache, pristine.Seed.SecondEntryId), slotId);
        }
        Edit(before, () => Build(before, false));
        Edit(after, () => Build(after, true));

        var marks = AffectedMarks.Compute([Op("grammar/moInflAffixTemplate/moveToOwner", templateId,
            after: new { fromOwner = Id(pristine.Seed.PartOfSpeechId), toOwner = Id(otherId) })], before, after);
        var set = SetOf(marks,
            new Parse("bare-stem", [templateId], []),
            new Parse("new-stem", [], [templateId]),
            new Parse("bystander", [Guid.NewGuid()], [Guid.NewGuid()]));

        var op = Assert.Single(marks.Operations);
        Assert.Equal(OperationDisposition.Marked, op.Disposition);
        Assert.Null(set.WholeCorpusReason);
        Assert.Equal(["bare-stem", "new-stem"], Forms(set));
        Assert.Equal([new MarkedObject("template", templateId.ToString("D"), true)], op.Query!.Before);
        Assert.Equal([new MarkedObject("template", templateId.ToString("D"), true)], op.Query!.After);
    }

    [Fact]
    public void AnEditOfAnAffixTemplateInTheSamePartOfSpeechMarksTheTemplate()
    {
        using var cache = pristine.NewScratch();
        var templateId = Guid.NewGuid();
        Edit(cache, () =>
        {
            var template = cache.ServiceLocator.GetInstance<IMoInflAffixTemplateFactory>().Create(templateId);
            Pos(cache).AffixTemplatesOS.Add(template);
            PopulateTemplate(cache, template, Entry(cache, pristine.Seed.SecondEntryId));
        });

        var marks = AffectedMarks.Compute([Op("grammar/moInflAffixTemplate/setFinal", templateId, after: new { value = true })], cache, cache);
        var set = SetOf(marks,
            new Parse("bare-stem", [templateId], [templateId]),
            new Parse("bystander", [Guid.NewGuid()], [Guid.NewGuid()]));

        var op = Assert.Single(marks.Operations);
        Assert.Equal(OperationDisposition.Marked, op.Disposition);
        Assert.Null(op.WholeCorpusKind);
        Assert.Null(set.WholeCorpusReason);
        Assert.Equal(["bare-stem"], Forms(set));
    }
}
