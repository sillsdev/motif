using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Affected;

/// <summary>Pins the marks each family of operation sends to a marked screen, and the operations that send none.</summary>
[Collection(LcmCacheParallelCollections.Group0)]
public sealed class AffectedMarksTests(PristineProjectFixture pristine)
{
    private static string Id(Guid guid) => CanonicalId.FromGuid(guid).Value;

    private static OperationEnvelope Op(string kind, Guid? target = null, Guid? entity = null, object? after = null) => new(
        CanonicalId.Mint("op/"), kind, entityId: entity is { } created ? CanonicalId.FromGuid(created) : null,
        target: target is { } existing ? CanonicalId.FromGuid(existing) : null,
        after: after is null ? null : JsonSerializer.SerializeToElement(after));

    private static void Edit(LcmCache cache, Action change) => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, change);

    private static OperationMarks Single(AffectedMarks marks) => Assert.Single(marks.Operations);

    private static IEnumerable<(string Kind, string? Id, bool Absent)> Flat(IReadOnlyList<MarkedObject> objects) =>
        objects.Select(item => (item.Kind, item.Id, item.MayBeAbsent));

    // The documented order of a query's objects: wire kind, then id text, both ordinal.
    private static IEnumerable<(string Kind, string? Id, bool Absent)> Sorted(params (string Kind, string? Id, bool Absent)[] expected) =>
        expected.OrderBy(item => item.Kind, StringComparer.Ordinal).ThenBy(item => item.Id, StringComparer.Ordinal);

    private IMoStemMsa StemMsa(LcmCache cache, Guid entry) =>
        cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(entry).MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().First();

    [Fact]
    public void EveryOperationKindInTheCatalogHasARuleAndEveryInertOrUnmarkableOneSaysWhy()
    {
        OperationRegistryBootstrap.Initialize();
        var kinds = OperationHandlerRegistry.RegisteredKinds.Order(StringComparer.Ordinal).ToArray();
        Assert.True(kinds.Length > 100);
        Assert.DoesNotContain(kinds, kind => MarkRules.For(kind) is null);
        Assert.DoesNotContain(kinds, kind => MarkRules.For(kind) is { Family: MarkFamily.Inert or MarkFamily.Unmarkable, Reason: null or "" });
        // A rule for a class no kind has is a rule that rotted.
        var classes = kinds.Select(kind => string.Join('/', kind.Split('/').Take(2))).ToHashSet(StringComparer.Ordinal);
        var stale = MarkRules.ClassKeys.Where(key => !classes.Contains(key)).ToArray();
        Assert.True(stale.Length == 0, "rules for classes with no operation kind: " + string.Join(", ", stale));
        var staleKinds = MarkRules.KindKeys.Where(key => !kinds.Contains(key)).ToArray();
        Assert.True(staleKinds.Length == 0, "rules for kinds the catalog no longer has: " + string.Join(", ", staleKinds));
    }

    [Fact]
    public void AKindWithNoRuleIsUnmarkableAndNamesTheKind()
    {
        using var cache = pristine.NewScratch();
        var marks = Single(AffectedMarks.Compute([Op("newgroup/newClass/setSomething", pristine.Seed.FirstEntryId)], cache, cache));
        Assert.Equal(OperationDisposition.Unmarkable, marks.Disposition);
        Assert.Contains("newgroup/newClass/setSomething", marks.Reason);
        Assert.Null(marks.Query);
    }

    [Fact]
    public void ACreatedEntryMarksItsRootAfterAndItsRootMayBeAbsentBefore()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        ILexEntry entry = null!;
        IMoInflAffMsa affix = null!;
        Edit(after, () =>
        {
            entry = after.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(after.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create());
            affix = after.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(affix);
        });
        var lexDb = after.LangProject.LexDbOA.Guid;

        var marks = Single(AffectedMarks.Compute([Op("lexical/lexDb/createEntries", lexDb, entry.Guid)], before, after));

        Assert.Equal(OperationDisposition.Marked, marks.Disposition);
        Assert.Equal(Sorted(("affix", affix.Guid.ToString("D"), true), ("root", entry.Guid.ToString("D"), true)), Flat(marks.Query!.Before));
        Assert.Equal(Sorted(("affix", affix.Guid.ToString("D"), false), ("root", entry.Guid.ToString("D"), false)), Flat(marks.Query!.After));
    }

    [Fact]
    public void ADeletedEntryMarksItsRootBeforeAndItsRootMayBeAbsentAfter()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        Edit(after, () => after.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.SecondEntryId).Delete());

        var marks = Single(AffectedMarks.Compute([Op("lexical/lexEntry/remove", pristine.Seed.SecondEntryId)], before, after));

        var second = pristine.Seed.SecondEntryId.ToString("D");
        Assert.Contains(("root", second, false), Flat(marks.Query!.Before));
        Assert.Contains(("root", second, true), Flat(marks.Query!.After));
    }

    [Fact]
    public void AMergeMarksBothEntriesOnBothSides()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        Edit(after, () => after.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.SecondEntryId).Delete());

        var merge = Op("lexical/lexEntry/merge", pristine.Seed.SecondEntryId, after: new { into = Id(pristine.Seed.FirstEntryId) });
        var marks = Single(AffectedMarks.Compute([merge], before, after));

        var (first, second) = (pristine.Seed.FirstEntryId.ToString("D"), pristine.Seed.SecondEntryId.ToString("D"));
        Assert.Equal(Sorted(("root", first, false), ("root", second, false)), Flat(marks.Query!.Before));
        Assert.Equal(Sorted(("root", first, false), ("root", second, true)), Flat(marks.Query!.After));
    }

    [Fact]
    public void AnAllomorphEditMarksItsOwnerAndNeverTheAllomorph()
    {
        using var cache = pristine.NewScratch();
        var marks = Single(AffectedMarks.Compute([Op("grammar/moForm/setForm", pristine.Seed.FirstLexemeFormId, after: new { ws = "x", text = "y" })], cache, cache));

        var query = marks.Query!;
        Assert.Equal(Sorted(("root", pristine.Seed.FirstEntryId.ToString("D"), false)), Flat(query.Before));
        Assert.DoesNotContain(pristine.Seed.FirstLexemeFormId.ToString("D"), query.Before.Concat(query.After).Select(item => item.Id));
    }

    [Fact]
    public void ADeletedProhibitionMarksBothOfItsMorphs()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        IMoMorphAdhocProhib prohibition = null!;
        Edit(before, () =>
        {
            prohibition = before.ServiceLocator.GetInstance<IMoMorphAdhocProhibFactory>().Create();
            before.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(prohibition);
            prohibition.FirstMorphemeRA = StemMsa(before, pristine.Seed.FirstEntryId);
            prohibition.RestOfMorphsRS.Add(StemMsa(before, pristine.Seed.SecondEntryId));
        });

        var marks = Single(AffectedMarks.Compute([Op("grammar/moAdhocProhib/delete", prohibition.Guid)], before, after));

        var (first, second) = (pristine.Seed.FirstEntryId.ToString("D"), pristine.Seed.SecondEntryId.ToString("D"));
        Assert.Equal(Sorted(("root", first, false), ("root", second, false)), Flat(marks.Query!.Before));
        Assert.Equal(Sorted(("root", first, true), ("root", second, true)), Flat(marks.Query!.After));
    }

    [Fact]
    public void AnEnvironmentEditMarksTheEnvironmentAloneAndNotTheEntriesOfTheFormsThatUseIt()
    {
        using var cache = pristine.NewScratch();
        IPhEnvironment environment = null!;
        Edit(cache, () =>
        {
            environment = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
            ((IMoStemAllomorph)cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId).LexemeFormOA).PhoneEnvRC.Add(environment);
        });

        var marks = Single(AffectedMarks.Compute([Op("grammar/phEnvironment/setStringRepresentation", environment.Guid, after: new { ws = "x", text = "/ a _" })], cache, cache));

        Assert.Equal(Sorted(("environment", environment.Guid.ToString("D"), false)), Flat(marks.Query!.Before));
    }

    // An unchanged object stays in a query when it is the only route to changed words.
    [Fact]
    public void AnAddedProhibitionMarksItsUnchangedStems()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        IMoMorphAdhocProhib prohibition = null!;
        Edit(after, () =>
        {
            prohibition = after.ServiceLocator.GetInstance<IMoMorphAdhocProhibFactory>().Create();
            after.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(prohibition);
            prohibition.FirstMorphemeRA = StemMsa(after, pristine.Seed.FirstEntryId);
            prohibition.RestOfMorphsRS.Add(StemMsa(after, pristine.Seed.SecondEntryId));
        });

        var marks = Single(AffectedMarks.Compute([Op("grammar/moMorphData/createAdhocProhibition",
            after.LangProject.MorphologicalDataOA.Guid, prohibition.Guid)], before, after));

        var (first, second) = (pristine.Seed.FirstEntryId.ToString("D"), pristine.Seed.SecondEntryId.ToString("D"));
        Assert.Equal(Sorted(("root", first, false), ("root", second, false)), Flat(marks.Query!.After));
    }

    [Fact]
    public void AnEnvironmentListEditKeepsTheEnvironmentThatIsTheSameOnBothSides()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (kept, shared) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var cache in new[] { before, after })
            Edit(cache, () =>
            {
                FirstLexeme(cache).PhoneEnvRC.Add(NewEnvironment(cache, kept));
                NewEnvironment(cache, shared);
            });
        Edit(after, () => FirstLexeme(after).PhoneEnvRC.Add(
            after.ServiceLocator.GetInstance<IPhEnvironmentRepository>().GetObject(shared)));

        var marks = EnvironmentListEdit(before, after, "addRefPhoneEnv", shared);

        Assert.Equal(Sorted(("environment", shared.ToString("D"), false)), Flat(marks.Query!.After));
    }

    private OperationMarks EnvironmentEditNamingAClass(Action<LcmCache, IPhNCSegments> changeAfter)
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (classId, environmentId) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var cache in new[] { before, after })
            Edit(cache, () =>
            {
                var naturalClass = cache.ServiceLocator.GetInstance<IPhNCSegmentsFactory>().Create(classId);
                cache.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(naturalClass);
                naturalClass.Abbreviation.SetAnalysisDefaultWritingSystem("V");
                var environment = NewEnvironment(cache, environmentId);
                environment.StringRepresentation = TsStringUtils.MakeString("/ _ [V]", cache.DefaultAnalWs);
                FirstLexeme(cache).PhoneEnvRC.Add(environment);
            });
        Edit(after, () => changeAfter(after, after.ServiceLocator.GetInstance<IPhNCSegmentsRepository>().GetObject(classId)));

        return Single(AffectedMarks.Compute([Op("grammar/phEnvironment/setStringRepresentation", environmentId,
            after: new { text = "/ _ [V]", right = new[] { new { naturalClass = Id(classId) } } })], before, after));
    }

    [Fact]
    public void AnEnvironmentEditLeavesOutTheUnchangedNaturalClassItNames()
    {
        var marks = EnvironmentEditNamingAClass((_, _) => { });

        Assert.Equal(["environment"], marks.Query!.Before.Concat(marks.Query.After).Select(item => item.Kind).Distinct());
    }

    [Fact]
    public void AnEnvironmentEditKeepsTheNaturalClassWhoseLabelChanged()
    {
        var marks = EnvironmentEditNamingAClass((_, naturalClass) => naturalClass.Abbreviation.SetAnalysisDefaultWritingSystem("W"));

        Assert.Contains(marks.Query!.After, item => item.Kind == "natural-class");
    }

    [Fact]
    public void AnEnvironmentEditKeepsTheNaturalClassWhoseMembersChanged()
    {
        var marks = EnvironmentEditNamingAClass((cache, naturalClass) =>
        {
            var services = cache.ServiceLocator;
            var phonemes = services.GetInstance<IPhPhonemeSetFactory>().Create();
            cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Add(phonemes);
            var phoneme = services.GetInstance<IPhPhonemeFactory>().Create();
            phonemes.PhonemesOC.Add(phoneme);
            naturalClass.SegmentsRC.Add(phoneme);
        });

        Assert.Contains(marks.Query!.After, item => item.Kind == "natural-class");
    }

    [Fact]
    public void WhereOneEnvironmentEditKeepsItsClassTheOthersKeepTheirsSoNoEnvironmentQueryIsSplitOff()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (kept, renamed) = ((Class: Guid.NewGuid(), Environment: Guid.NewGuid()), (Class: Guid.NewGuid(), Environment: Guid.NewGuid()));
        foreach (var cache in new[] { before, after })
            Edit(cache, () =>
            {
                foreach (var ((classId, environmentId), label) in new[] { (kept, "V"), (renamed, "W") })
                {
                    var naturalClass = cache.ServiceLocator.GetInstance<IPhNCSegmentsFactory>().Create(classId);
                    cache.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(naturalClass);
                    naturalClass.Abbreviation.SetAnalysisDefaultWritingSystem(label);
                    var environment = NewEnvironment(cache, environmentId);
                    environment.StringRepresentation = TsStringUtils.MakeString($"/ _ [{label}]", cache.DefaultAnalWs);
                    FirstLexeme(cache).PhoneEnvRC.Add(environment);
                }
            });
        Edit(after, () => after.ServiceLocator.GetInstance<IPhNCSegmentsRepository>().GetObject(renamed.Class)
            .Abbreviation.SetAnalysisDefaultWritingSystem("X"));
        OperationEnvelope Rewrite((Guid Class, Guid Environment) edit, string label) =>
            Op("grammar/phEnvironment/setStringRepresentation", edit.Environment,
                after: new { text = $"/ _ [{label}]", right = new[] { new { naturalClass = Id(edit.Class) } } });

        var marks = AffectedMarks.Compute([Rewrite(kept, "V"), Rewrite(renamed, "W")], before, after);

        Assert.All(marks.Operations, operation => Assert.Contains(operation.Query!.After, item => item.Kind == "natural-class"));
    }

    private IMoStemAllomorph FirstLexeme(LcmCache cache) =>
        (IMoStemAllomorph)cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId).LexemeFormOA;

    private static IPhEnvironment NewEnvironment(LcmCache cache, Guid guid)
    {
        var environment = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create(guid);
        cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
        return environment;
    }

    private OperationMarks EnvironmentListEdit(LcmCache before, LcmCache after, string verb, Guid environment) =>
        Single(AffectedMarks.Compute([Op("grammar/moStemAllomorph/" + verb, pristine.Seed.FirstLexemeFormId, after: new { member = Id(environment) })], before, after));

    [Fact]
    public void AddingAnEnvironmentToAnAllomorphThatKeepsOthersMarksTheEnvironmentAlone()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (kept, added) = (Guid.NewGuid(), Guid.NewGuid());
        Edit(before, () => FirstLexeme(before).PhoneEnvRC.Add(NewEnvironment(before, kept)));
        Edit(after, () =>
        {
            FirstLexeme(after).PhoneEnvRC.Add(NewEnvironment(after, kept));
            FirstLexeme(after).PhoneEnvRC.Add(NewEnvironment(after, added));
        });

        var marks = EnvironmentListEdit(before, after, "addRefPhoneEnv", added);

        Assert.Equal(Sorted(("environment", added.ToString("D"), true)), Flat(marks.Query!.Before));
        Assert.Equal(Sorted(("environment", added.ToString("D"), false)), Flat(marks.Query!.After));
    }

    [Fact]
    public void RemovingAnEnvironmentFromAnAllomorphThatKeepsOthersMarksTheEnvironmentAlone()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (kept, removed) = (Guid.NewGuid(), Guid.NewGuid());
        Edit(before, () =>
        {
            FirstLexeme(before).PhoneEnvRC.Add(NewEnvironment(before, kept));
            FirstLexeme(before).PhoneEnvRC.Add(NewEnvironment(before, removed));
        });
        Edit(after, () =>
        {
            FirstLexeme(after).PhoneEnvRC.Add(NewEnvironment(after, kept));
            NewEnvironment(after, removed);
        });

        var marks = EnvironmentListEdit(before, after, "removeRefPhoneEnv", removed);

        Assert.Equal(Sorted(("environment", removed.ToString("D"), false)), Flat(marks.Query!.Before));
        Assert.Equal(Sorted(("environment", removed.ToString("D"), false)), Flat(marks.Query!.After));
    }

    [Fact]
    public void AnEnvironmentListEditThatLeavesTheAllomorphUnconditionedKeepsTheEntryMark()
    {
        // Before: no environment, so the allomorph applied everywhere; no environment mark covers that change.
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var added = Guid.NewGuid();
        Edit(after, () => FirstLexeme(after).PhoneEnvRC.Add(NewEnvironment(after, added)));
        var gained = EnvironmentListEdit(before, after, "addRefPhoneEnv", added);
        Assert.Equal(Sorted(("environment", added.ToString("D"), true), ("root", pristine.Seed.FirstEntryId.ToString("D"), false)), Flat(gained.Query!.Before));

        // After: the last environment is removed.
        var last = Guid.NewGuid();
        Edit(before, () => FirstLexeme(before).PhoneEnvRC.Add(NewEnvironment(before, last)));
        Edit(after, () => NewEnvironment(after, last));
        Edit(after, () => FirstLexeme(after).PhoneEnvRC.Clear());
        var lost = EnvironmentListEdit(before, after, "removeRefPhoneEnv", last);
        Assert.Contains(("root", pristine.Seed.FirstEntryId.ToString("D"), false), Flat(lost.Query!.After));
    }

    [Fact]
    public void AnEnvironmentListEditNamingAnEnvironmentNeitherGrammarHoldsKeepsTheEntryMark()
    {
        using var cache = pristine.NewScratch();
        Edit(cache, () => FirstLexeme(cache).PhoneEnvRC.Add(NewEnvironment(cache, Guid.NewGuid())));

        var marks = EnvironmentListEdit(cache, cache, "addRefPhoneEnv", Guid.NewGuid());

        Assert.Contains(("root", pristine.Seed.FirstEntryId.ToString("D"), false), Flat(marks.Query!.Before));
    }

    [Fact]
    public void AnEnvironmentListEditOnAnAllomorphOfAVariantEntryKeepsTheEntryMark()
    {
        using var cache = pristine.NewScratch();
        var (kept, added) = (Guid.NewGuid(), Guid.NewGuid());
        Edit(cache, () =>
        {
            FirstLexeme(cache).PhoneEnvRC.Add(NewEnvironment(cache, kept));
            FirstLexeme(cache).PhoneEnvRC.Add(NewEnvironment(cache, added));
            var reference = cache.ServiceLocator.GetInstance<ILexEntryRefFactory>().Create();
            cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId).EntryRefsOS.Add(reference);
            reference.RefType = LexEntryRefTags.krtVariant;
            reference.ComponentLexemesRS.Add(cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.SecondEntryId));
        });

        var marks = EnvironmentListEdit(cache, cache, "addRefPhoneEnv", added);

        Assert.Contains(("root", pristine.Seed.FirstEntryId.ToString("D"), false), Flat(marks.Query!.Before));
    }

    [Fact]
    public void AnAllomorphFormEditAlongsideAnEnvironmentListEditStillMarksTheEntry()
    {
        using var cache = pristine.NewScratch();
        var (kept, added) = (Guid.NewGuid(), Guid.NewGuid());
        Edit(cache, () =>
        {
            FirstLexeme(cache).PhoneEnvRC.Add(NewEnvironment(cache, kept));
            FirstLexeme(cache).PhoneEnvRC.Add(NewEnvironment(cache, added));
        });

        var marks = AffectedMarks.Compute([
            Op("grammar/moStemAllomorph/addRefPhoneEnv", pristine.Seed.FirstLexemeFormId, after: new { member = Id(added) }),
            Op("grammar/moForm/setForm", pristine.Seed.FirstLexemeFormId, after: new { ws = "x", text = "y" })], cache, cache);

        Assert.Equal(2, marks.Operations.Count);
        Assert.DoesNotContain(marks.Operations[0].Query!.Before, item => item.Kind == "root");
        Assert.Contains(marks.Operations[1].Query!.Before, item => item.Kind == "root");
    }

    private static ILexEntry NewStem(LcmCache cache, bool withMsa = true)
    {
        var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
        entry.LexemeFormOA = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
        if (withMsa) entry.MorphoSyntaxAnalysesOC.Add(cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create());
        return entry;
    }

    private static void AddVariantRef(ILexEntry variant, ILexEntry main)
    {
        var reference = variant.Cache.ServiceLocator.GetInstance<ILexEntryRefFactory>().Create();
        variant.EntryRefsOS.Add(reference);
        reference.RefType = LexEntryRefTags.krtVariant;
        reference.ComponentLexemesRS.Add(main);
    }

    private OperationMarks NewFormLink(LcmCache before, LcmCache after, IMoForm form, Guid environment, string verb = "addRefPhoneEnv") =>
        Single(AffectedMarks.Compute([Op("grammar/" + (form is IMoStemAllomorph ? "moStemAllomorph/" : "moAffixAllomorph/") + verb,
            form.Guid, after: new { member = Id(environment) })], before, after));

    [Theory]
    [InlineData("addRefPhoneEnv")]
    [InlineData("removeRefPhoneEnv")]
    public void AnEnvironmentLinkOnAFormOfANewEntryMarksTheNewEntryAlone(string verb)
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var environment = Guid.NewGuid();
        ILexEntry entry = null!;
        IMoStemAllomorph alternate = null!;
        Edit(before, () => FirstLexeme(before).PhoneEnvRC.Add(NewEnvironment(before, environment)));
        Edit(after, () =>
        {
            FirstLexeme(after).PhoneEnvRC.Add(NewEnvironment(after, environment));
            entry = NewStem(after);
            alternate = after.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.AlternateFormsOS.Add(alternate);
        });

        foreach (var form in new[] { entry.LexemeFormOA, alternate })
        {
            var marks = NewFormLink(before, after, form, environment, verb);
            Assert.Equal(Sorted(("root", entry.Guid.ToString("D"), false)), Flat(marks.Query!.After));
            Assert.Equal(Sorted(("root", entry.Guid.ToString("D"), true)), Flat(marks.Query!.Before));
        }
    }

    [Theory]
    [InlineData("grammar/moAffixAllomorph/addRefPhoneEnv")]
    [InlineData("grammar/moAffixAllomorph/removeRefPhoneEnv")]
    [InlineData("grammar/moAffixAllomorph/addRefPosition")]
    public void AnEnvironmentLinkOnTheFormOfANewAffixMarksTheNewAffixAlone(string kind)
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var environment = Guid.NewGuid();
        IMoAffixAllomorph form = null!;
        IMoInflAffMsa msa = null!;
        Edit(before, () => FirstLexeme(before).PhoneEnvRC.Add(NewEnvironment(before, environment)));
        Edit(after, () =>
        {
            FirstLexeme(after).PhoneEnvRC.Add(NewEnvironment(after, environment));
            (form, msa) = NewAffix(after);
        });

        var marks = Single(AffectedMarks.Compute([Op(kind, form.Guid, after: new { member = Id(environment) })], before, after));

        Assert.Equal(Sorted(("affix", msa.Guid.ToString("D"), false)), Flat(marks.Query!.After));
    }

    private static (IMoAffixAllomorph Form, IMoInflAffMsa Msa) NewAffix(LcmCache cache)
    {
        var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
        var form = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
        entry.LexemeFormOA = form;
        var msa = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
        entry.MorphoSyntaxAnalysesOC.Add(msa);
        return (form, msa);
    }

    [Fact]
    public void AnEnvironmentLinkOnTheFormOfANewVariantMarksTheMainEntryAlone()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var environment = Guid.NewGuid();
        ILexEntry variant = null!;
        Edit(before, () => NewEnvironment(before, environment));
        Edit(after, () =>
        {
            NewEnvironment(after, environment);
            variant = NewStem(after, withMsa: false);
            AddVariantRef(variant, after.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId));
        });

        var marks = NewFormLink(before, after, variant.LexemeFormOA, environment);

        Assert.Equal(Sorted(("root", pristine.Seed.FirstEntryId.ToString("D"), false)), Flat(marks.Query!.After));
    }

    [Theory]
    [InlineData("existing entry")]
    [InlineData("new entry with no grammatical info")]
    [InlineData("form moved to a new entry")]
    [InlineData("inflectional variant")]
    [InlineData("variant of an affix")]
    [InlineData("clitic")]
    public void AnEnvironmentLinkANewEntryDoesNotCoverStillMarksTheEnvironment(string shape)
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var environment = Guid.NewGuid();
        IMoForm form = null!;
        Edit(before, () => NewEnvironment(before, environment));
        Edit(after, () =>
        {
            NewEnvironment(after, environment);
            var first = after.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
            switch (shape)
            {
                case "existing entry":
                    form = after.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
                    first.AlternateFormsOS.Add(form);
                    break;
                case "new entry with no grammatical info":
                    form = NewStem(after, withMsa: false).LexemeFormOA;
                    break;
                case "form moved to a new entry":
                    var entry = NewStem(after);
                    form = first.LexemeFormOA;
                    entry.AlternateFormsOS.Add(form);
                    break;
                case "variant of an affix":
                    var (affixForm, _) = NewAffix(after);
                    var affixVariant = NewStem(after, withMsa: false);
                    AddVariantRef(affixVariant, (ILexEntry)affixForm.Owner);
                    form = affixVariant.LexemeFormOA;
                    break;
                case "clitic":
                    form = NewStem(after).LexemeFormOA;
                    form.MorphTypeRA = after.ServiceLocator.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphEnclitic);
                    break;
                default:
                    var variant = NewStem(after, withMsa: false);
                    AddVariantRef(variant, first);
                    var type = after.ServiceLocator.GetInstance<ILexEntryInflTypeFactory>().Create();
                    after.LangProject.LexDbOA.VariantEntryTypesOA.PossibilitiesOS.Add(type);
                    variant.EntryRefsOS[0].VariantEntryTypesRS.Add(type);
                    form = variant.LexemeFormOA;
                    break;
            }
        });

        var marks = NewFormLink(before, after, form, environment);

        Assert.Contains(marks.Query!.After, item => item.Kind == "environment" && item.Id == environment.ToString("D"));
    }

    [Fact]
    public void CreatingOrEditingTheEnvironmentStillMarksItBesideTheNewEntrysOwnMark()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var environment = Guid.NewGuid();
        ILexEntry entry = null!;
        Edit(after, () =>
        {
            var created = NewEnvironment(after, environment);
            entry = NewStem(after);
            ((IMoStemAllomorph)entry.LexemeFormOA).PhoneEnvRC.Add(created);
        });

        var marks = AffectedMarks.Compute([
            Op("grammar/phPhonData/createEnvironments", after.LangProject.PhonologicalDataOA.Guid, environment),
            Op("grammar/phEnvironment/setStringRepresentation", environment, after: new { ws = "x", text = "/ a _" }),
            Op("grammar/moStemAllomorph/addRefPhoneEnv", entry.LexemeFormOA.Guid, after: new { member = Id(environment) })], before, after);

        Assert.All(marks.Operations.Take(2), operation =>
            Assert.Contains(operation.Query!.After, item => item.Kind == "environment" && item.Id == environment.ToString("D")));
        Assert.DoesNotContain(marks.Operations[2].Query!.After, item => item.Kind == "environment");
    }

    [Fact]
    public void ADeletedEnvironmentNothingUsesIsInertAndSendsNoQuery()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        IPhEnvironment environment = null!;
        Edit(before, () =>
        {
            environment = before.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            before.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
        });

        var marks = Single(AffectedMarks.Compute([Op(UnusedObjectDeleteOperationKinds.DeleteEnvironment, environment.Guid, after: new { })], before, after));

        Assert.Equal(OperationDisposition.Inert, marks.Disposition);
        Assert.Null(marks.Query);
    }

    [Fact]
    public void ADeletedNaturalClassNothingUsesIsInertAndSendsNoQuery()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        IPhNaturalClass naturalClass = null!;
        Edit(before, () =>
        {
            naturalClass = before.ServiceLocator.GetInstance<IPhNCSegmentsFactory>().Create();
            before.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(naturalClass);
        });

        var marks = Single(AffectedMarks.Compute([Op(UnusedObjectDeleteOperationKinds.DeleteNaturalClass, naturalClass.Guid, after: new { })], before, after));

        Assert.Equal(OperationDisposition.Inert, marks.Disposition);
        Assert.Null(marks.Query);
    }

    [Fact]
    public void AnEnvironmentAnAllomorphStillUsesInTheBaselineStaysFirmBeforeItsDelete()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        IPhEnvironment environment = null!;
        Edit(before, () =>
        {
            environment = before.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            before.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
            ((IMoStemAllomorph)before.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId).LexemeFormOA).PhoneEnvRC.Add(environment);
        });

        var marks = Single(AffectedMarks.Compute([Op(UnusedObjectDeleteOperationKinds.DeleteEnvironment, environment.Guid, after: new { })], before, after));

        Assert.Equal(Sorted(("environment", environment.Guid.ToString("D"), false)), Flat(marks.Query!.Before));
    }

    [Fact]
    public void ANewPooledContextIsInertAndSendsNoQuery()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        IPhSimpleContextNC created = null!;
        Edit(after, () =>
        {
            created = after.ServiceLocator.GetInstance<IPhSimpleContextNCFactory>().Create();
            after.LangProject.PhonologicalDataOA.ContextsOS.Add(created);
        });

        var marks = Single(AffectedMarks.Compute([Op("grammar/phPhonData/createContexts", after.LangProject.PhonologicalDataOA.Guid, created.Guid)], before, after));

        Assert.Equal(OperationDisposition.Inert, marks.Disposition);
        Assert.Null(marks.Query);
    }

    [Fact]
    public void AnEditedPooledContextMarksTheEnvironmentThatUsesIt()
    {
        using var cache = pristine.NewScratch();
        IPhSimpleContextNC context = null!;
        IPhEnvironment environment = null!;
        Edit(cache, () =>
        {
            context = cache.ServiceLocator.GetInstance<IPhSimpleContextNCFactory>().Create();
            cache.LangProject.PhonologicalDataOA.ContextsOS.Add(context);
            environment = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
            environment.LeftContextRA = context;
            ((IMoStemAllomorph)cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId).LexemeFormOA).PhoneEnvRC.Add(environment);
        });

        var marks = Single(AffectedMarks.Compute([Op("grammar/phSimpleContextNC/setPlusConstr", context.Guid, after: new { })], cache, cache));

        Assert.Equal(Sorted(("environment", environment.Guid.ToString("D"), false), ("root", pristine.Seed.FirstEntryId.ToString("D"), false)),
            Flat(marks.Query!.Before));
    }

    [Fact]
    public void AnEditedPooledContextNothingUsesIsInert()
    {
        using var cache = pristine.NewScratch();
        IPhSimpleContextNC context = null!;
        Edit(cache, () =>
        {
            context = cache.ServiceLocator.GetInstance<IPhSimpleContextNCFactory>().Create();
            cache.LangProject.PhonologicalDataOA.ContextsOS.Add(context);
        });

        var marks = Single(AffectedMarks.Compute([Op("grammar/phSimpleContextNC/setPlusConstr", context.Guid, after: new { })], cache, cache));

        Assert.Equal(OperationDisposition.Inert, marks.Disposition);
    }

    private IPhNaturalClass VowelClassOnlyAnEnvironmentStringNames(LcmCache cache)
    {
        var naturalClass = cache.ServiceLocator.GetInstance<IPhNCSegmentsFactory>().Create();
        cache.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(naturalClass);
        naturalClass.Abbreviation.SetAnalysisDefaultWritingSystem("V");
        var environment = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
        cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
        environment.StringRepresentation = TsStringUtils.MakeString("/ _ [V]", cache.DefaultAnalWs);
        ((IMoStemAllomorph)cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId).LexemeFormOA).PhoneEnvRC.Add(environment);
        return naturalClass;
    }

    [Theory]
    [InlineData("grammar/phNCSegments/addRefSegments")]
    [InlineData("grammar/phNaturalClass/setAbbreviation")]
    public void ANaturalClassOnlyAnEnvironmentStringNamesIsMarkedWhenItChanges(string kind)
    {
        using var cache = pristine.NewScratch();
        IPhNaturalClass naturalClass = null!;
        Edit(cache, () => naturalClass = VowelClassOnlyAnEnvironmentStringNames(cache));

        var marks = Single(AffectedMarks.Compute([Op(kind, naturalClass.Guid, after: new { })], cache, cache));

        Assert.Equal(OperationDisposition.Marked, marks.Disposition);
        Assert.Contains(marks.Query!.Before, item => item.Kind == "natural-class");
    }

    [Fact]
    public void AnAffixProcessInputContextEditMarksTheEntry()
    {
        using var cache = pristine.NewScratch();
        IPhSimpleContextNC input = null!;
        Edit(cache, () =>
        {
            var naturalClass = cache.ServiceLocator.GetInstance<IPhNCSegmentsFactory>().Create();
            cache.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(naturalClass);
            var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.SecondEntryId);
            var allomorph = cache.ServiceLocator.GetInstance<IMoAffixProcessFactory>().Create();
            entry.AlternateFormsOS.Add(allomorph);
            input = cache.ServiceLocator.GetInstance<IPhSimpleContextNCFactory>().Create();
            allomorph.InputOS.Add(input);
            input.FeatureStructureRA = naturalClass;
            var copy = cache.ServiceLocator.GetInstance<IMoCopyFromInputFactory>().Create();
            allomorph.OutputOS.Add(copy);
            copy.ContentRA = input;
        });

        var marks = Single(AffectedMarks.Compute([Op("grammar/phSimpleContextNC/addRefPlusConstr", input.Guid, after: new { })], cache, cache));

        Assert.Equal(OperationDisposition.Marked, marks.Disposition);
        Assert.Contains(marks.Query!.Before, item => item.Id == pristine.Seed.SecondEntryId.ToString("D"));
    }

    [Fact]
    public void APooledContextARuleSequenceMembersMarksTheRule()
    {
        using var cache = pristine.NewScratch();
        IPhSimpleContextNC pooled = null!;
        IPhRegularRule rule = null!;
        Edit(cache, () =>
        {
            pooled = cache.ServiceLocator.GetInstance<IPhSimpleContextNCFactory>().Create();
            cache.LangProject.PhonologicalDataOA.ContextsOS.Add(pooled);
            rule = cache.ServiceLocator.GetInstance<IPhRegularRuleFactory>().Create();
            cache.LangProject.PhonologicalDataOA.PhonRulesOS.Add(rule);
            var sequence = cache.ServiceLocator.GetInstance<IPhSequenceContextFactory>().Create();
            var side = cache.ServiceLocator.GetInstance<IPhSegRuleRHSFactory>().Create();
            rule.RightHandSidesOS.Add(side);
            side.LeftContextOA = sequence;
            sequence.MembersRS.Add(pooled);
        });

        var marks = Single(AffectedMarks.Compute([Op("grammar/phSimpleContextNC/setPlusConstr", pooled.Guid, after: new { })], cache, cache));

        Assert.Equal(OperationDisposition.Marked, marks.Disposition);
        Assert.Contains(marks.Query!.Before, item => item.Kind == "phon-rule" && item.Id == rule.Guid.ToString("D"));
    }

    [Fact]
    public void APooledContextANestedPooledSequenceHoldsMarksTheEnvironment()
    {
        using var cache = pristine.NewScratch();
        IPhSimpleContextNC inner = null!;
        IPhEnvironment environment = null!;
        Edit(cache, () =>
        {
            inner = cache.ServiceLocator.GetInstance<IPhSimpleContextNCFactory>().Create();
            cache.LangProject.PhonologicalDataOA.ContextsOS.Add(inner);
            var outer = cache.ServiceLocator.GetInstance<IPhSequenceContextFactory>().Create();
            cache.LangProject.PhonologicalDataOA.ContextsOS.Add(outer);
            outer.MembersRS.Add(inner);
            environment = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
            environment.LeftContextRA = outer;
            ((IMoStemAllomorph)cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId).LexemeFormOA).PhoneEnvRC.Add(environment);
        });

        var marks = Single(AffectedMarks.Compute([Op("grammar/phSimpleContextNC/setPlusConstr", inner.Guid, after: new { })], cache, cache));

        Assert.Contains(marks.Query!.Before, item => item.Kind == "environment" && item.Id == environment.Guid.ToString("D"));
    }

    private IMoAffixAllomorph NewAffixAllomorph(LcmCache cache, int environments, out Guid[] ids)
    {
        var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
        var allomorph = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
        entry.AlternateFormsOS.Add(allomorph);
        ids = [.. Enumerable.Range(0, environments).Select(_ => Guid.NewGuid())];
        foreach (var id in ids) allomorph.PhoneEnvRC.Add(NewEnvironment(cache, id));
        return allomorph;
    }

    [Fact]
    public void BothAffixAllomorphKindStringsNarrowAnEnvironmentListEdit()
    {
        using var cache = pristine.NewScratch();
        IMoAffixAllomorph allomorph = null!;
        Guid[] ids = [];
        Edit(cache, () => allomorph = NewAffixAllomorph(cache, 2, out ids));

        foreach (var verb in new[] { "addRefPhoneEnv", "removeRefPhoneEnv" })
        {
            var marks = Single(AffectedMarks.Compute([Op("grammar/moAffixAllomorph/" + verb, allomorph.Guid, after: new { member = Id(ids[0]) })], cache, cache));
            Assert.Equal(Sorted(("environment", ids[0].ToString("D"), false)), Flat(marks.Query!.Before));
        }
    }

    [Fact]
    public void AnInfixAllomorphKeepsTheEntryMarkForAnEnvironmentListEdit()
    {
        using var cache = pristine.NewScratch();
        IMoAffixAllomorph allomorph = null!;
        Guid[] ids = [];
        Edit(cache, () =>
        {
            allomorph = NewAffixAllomorph(cache, 2, out ids);
            allomorph.PositionRS.Add(NewEnvironment(cache, Guid.NewGuid()));
        });

        var marks = Single(AffectedMarks.Compute([Op("grammar/moAffixAllomorph/addRefPhoneEnv", allomorph.Guid, after: new { member = Id(ids[0]) })], cache, cache));

        Assert.Contains(marks.Query!.Before, item => item.Kind != "environment");
    }

    [Fact]
    public void AnAllomorphMissingOnOneSideKeepsTheEntryMarkForAnEnvironmentListEdit()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        IMoAffixAllomorph allomorph = null!;
        Guid[] ids = [];
        Edit(after, () => allomorph = NewAffixAllomorph(after, 2, out ids));

        var marks = Single(AffectedMarks.Compute([Op("grammar/moAffixAllomorph/addRefPhoneEnv", allomorph.Guid, after: new { member = Id(ids[0]) })], before, after));

        Assert.Contains(marks.Query!.After, item => item.Kind != "environment");
    }

    [Fact]
    public void AnAllomorphOfAVariantComponentEntryKeepsTheEntryMarkForAnEnvironmentListEdit()
    {
        using var cache = pristine.NewScratch();
        var (kept, added) = (Guid.NewGuid(), Guid.NewGuid());
        Edit(cache, () =>
        {
            FirstLexeme(cache).PhoneEnvRC.Add(NewEnvironment(cache, kept));
            FirstLexeme(cache).PhoneEnvRC.Add(NewEnvironment(cache, added));
            var variant = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.SecondEntryId);
            var reference = cache.ServiceLocator.GetInstance<ILexEntryRefFactory>().Create();
            variant.EntryRefsOS.Add(reference);
            reference.RefType = LexEntryRefTags.krtVariant;
            reference.ComponentLexemesRS.Add(cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId));
        });

        var marks = EnvironmentListEdit(cache, cache, "addRefPhoneEnv", added);

        Assert.Contains(("root", pristine.Seed.FirstEntryId.ToString("D"), false), Flat(marks.Query!.Before));
    }

    [Fact]
    public void TwoEnvironmentAddsOnOneAllomorphGoOutAsOneQuery()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (kept, first, second) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        Edit(before, () => FirstLexeme(before).PhoneEnvRC.Add(NewEnvironment(before, kept)));
        Edit(after, () =>
        {
            foreach (var id in new[] { kept, first, second }) FirstLexeme(after).PhoneEnvRC.Add(NewEnvironment(after, id));
        });

        var marks = AffectedMarks.Compute([
            Op("grammar/moStemAllomorph/addRefPhoneEnv", pristine.Seed.FirstLexemeFormId, after: new { member = Id(first) }),
            Op("grammar/moStemAllomorph/addRefPhoneEnv", pristine.Seed.FirstLexemeFormId, after: new { member = Id(second) })], before, after);

        var query = Assert.Single(marks.Queries);
        Assert.Equal(Sorted(("environment", first.ToString("D"), false), ("environment", second.ToString("D"), false)), Flat(query.After));
        Assert.All(query.Before, item => Assert.True(item.MayBeAbsent));
    }

    [Fact]
    public void TwoEnvironmentRemovesOnOneAllomorphGoOutAsOneQuery()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (kept, first, second) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        Edit(before, () =>
        {
            foreach (var id in new[] { kept, first, second }) FirstLexeme(before).PhoneEnvRC.Add(NewEnvironment(before, id));
        });
        Edit(after, () =>
        {
            FirstLexeme(after).PhoneEnvRC.Add(NewEnvironment(after, kept));
            NewEnvironment(after, first);
            NewEnvironment(after, second);
        });

        var marks = AffectedMarks.Compute([
            Op("grammar/moStemAllomorph/removeRefPhoneEnv", pristine.Seed.FirstLexemeFormId, after: new { member = Id(first) }),
            Op("grammar/moStemAllomorph/removeRefPhoneEnv", pristine.Seed.FirstLexemeFormId, after: new { member = Id(second) })], before, after);

        var query = Assert.Single(marks.Queries);
        Assert.Equal(Sorted(("environment", first.ToString("D"), false), ("environment", second.ToString("D"), false)), Flat(query.Before));
    }

    [Fact]
    public void AnEnvironmentEditAndAnAddOnTheSameAllomorphGoOutAsOneQuery()
    {
        using var cache = pristine.NewScratch();
        var (kept, added) = (Guid.NewGuid(), Guid.NewGuid());
        Edit(cache, () =>
        {
            FirstLexeme(cache).PhoneEnvRC.Add(NewEnvironment(cache, kept));
            FirstLexeme(cache).PhoneEnvRC.Add(NewEnvironment(cache, added));
        });

        var marks = AffectedMarks.Compute([
            Op("grammar/phEnvironment/setStringRepresentation", kept, after: new { ws = "x", text = "/ a _" }),
            Op("grammar/moStemAllomorph/addRefPhoneEnv", pristine.Seed.FirstLexemeFormId, after: new { member = Id(added) })], cache, cache);

        var query = Assert.Single(marks.Queries);
        Assert.Equal(Sorted(("environment", kept.ToString("D"), false), ("environment", added.ToString("D"), false)), Flat(query.Before));
        Assert.All(marks.Operations, operation => Assert.Equal(OperationDisposition.Marked, operation.Disposition));
    }

    [Fact]
    public void EnvironmentMarksFromTwoEntriesShareOneQueryAndTheShapeOfSwhF4HoldsFiveEnvironments()
    {
        using var cache = pristine.NewScratch();
        var ids = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
        Edit(cache, () =>
        {
            var second = (IMoStemAllomorph)cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.SecondEntryId).LexemeFormOA;
            foreach (var (id, index) in ids.Select((id, index) => (id, index)))
            {
                var environment = NewEnvironment(cache, id);
                (index < 3 ? FirstLexeme(cache) : second).PhoneEnvRC.Add(environment);
            }
        });

        var marks = AffectedMarks.Compute([.. ids.Select(id => Op("grammar/phEnvironment/setStringRepresentation", id, after: new { ws = "x", text = "/ a _" }))], cache, cache);

        var query = Assert.Single(marks.Queries);
        Assert.Equal(ids.Select(id => id.ToString("D")).Order(StringComparer.Ordinal), query.Before.Select(item => item.Id!));
        Assert.All(query.Before, item => Assert.Equal("environment", item.Kind));
    }

    [Fact]
    public void AnInflectionClassMarksItsSubclassesAncestorsReferrersAndThePartOfSpeechDefault()
    {
        using var cache = pristine.NewScratch();
        IMoInflClass parent = null!, child = null!;
        Edit(cache, () =>
        {
            var factory = cache.ServiceLocator.GetInstance<IMoInflClassFactory>();
            var pos = cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
            parent = factory.Create();
            pos.InflectionClassesOC.Add(parent);
            child = factory.Create();
            parent.SubclassesOC.Add(child);
            StemMsa(cache, pristine.Seed.FirstEntryId).InflectionClassRA = child;
            pos.DefaultInflectionClassRA = child;
        });

        var marks = Single(AffectedMarks.Compute([Op("grammar/moInflClass/moveToOwner", child.Guid)], cache, cache));

        // The first entry names the class; the second has none, so the part of speech's default reaches it.
        Assert.Equal(Sorted(("root", pristine.Seed.FirstEntryId.ToString("D"), false), ("root", pristine.Seed.SecondEntryId.ToString("D"), false)),
            Flat(marks.Query!.Before).Where(item => item.Kind != "feature"));
        Assert.Equal(Sorted(("feature", child.Guid.ToString("D"), true), ("feature", parent.Guid.ToString("D"), true)),
            Flat(marks.Query.Before).Where(item => item.Kind == "feature").OrderBy(item => item.Id, StringComparer.Ordinal));
    }

    [Fact]
    public void ADeletedInflectionClassMarksEveryBaselineReferrerOfItAndItsAncestors()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        IMoInflClass parent = null!, child = null!;
        Edit(before, () =>
        {
            var factory = before.ServiceLocator.GetInstance<IMoInflClassFactory>();
            var pos = before.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
            parent = factory.Create();
            pos.InflectionClassesOC.Add(parent);
            child = factory.Create();
            parent.SubclassesOC.Add(child);
            // A stem MSA, an allomorph and the part of speech default each reach the class.
            StemMsa(before, pristine.Seed.FirstEntryId).InflectionClassRA = child;
            var allomorph = before.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
            before.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.SecondEntryId).AlternateFormsOS.Add(allomorph);
            allomorph.InflectionClassesRC.Add(child);
            pos.DefaultInflectionClassRA = child;
        });

        var marks = Single(AffectedMarks.Compute([Op(UnusedObjectDeleteOperationKinds.DeleteInflectionClass, child.Guid, after: new { })], before, after));

        var (first, second) = (pristine.Seed.FirstEntryId.ToString("D"), pristine.Seed.SecondEntryId.ToString("D"));
        Assert.Equal(OperationDisposition.Marked, marks.Disposition);
        Assert.Equal(Sorted(("root", first, false), ("root", second, false)), Flat(marks.Query!.Before).Where(item => item.Kind != "feature"));
        Assert.Equal(Sorted(("root", first, true), ("root", second, true)), Flat(marks.Query!.After).Where(item => item.Kind != "feature"));
        Assert.Equal(2, marks.Query.After.Count(item => item.Kind == "feature" && item.MayBeAbsent));
    }

    [Fact]
    public void ANewInflectionClassNothingUsesIsInertAndSendsNoQuery()
    {
        using var cache = pristine.NewScratch();
        IMoInflClass created = null!;
        Edit(cache, () =>
        {
            created = cache.ServiceLocator.GetInstance<IMoInflClassFactory>().Create();
            cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId).InflectionClassesOC.Add(created);
        });

        var marks = Single(AffectedMarks.Compute([Op("grammar/partOfSpeech/createInflectionClasses", pristine.Seed.PartOfSpeechId, created.Guid)], cache, cache));

        Assert.Equal(OperationDisposition.Inert, marks.Disposition);
        Assert.NotEmpty(marks.Reason!);
        Assert.Null(marks.Query);
    }

    [Fact]
    public void ASlotEditMarksTheSlotWhenBackedByAnMsaAndActiveTemplatesWhenBackedOnlyByInflType()
    {
        using var cache = pristine.NewScratch();
        IMoInflAffixSlot msaSlot = null!;
        IMoInflAffixSlot inflTypeSlot = null!;
        IMoInflAffixSlot emptyTemplateInflTypeSlot = null!;
        IMoInflAffixTemplate activeTemplate = null!;
        IMoInflAffixTemplate emptyTemplate = null!;
        Edit(cache, () =>
        {
            var pos = cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
            var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.SecondEntryId);
            var slotFactory = cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>();
            var templateFactory = cache.ServiceLocator.GetInstance<IMoInflAffixTemplateFactory>();
            var inflTypeFactory = cache.ServiceLocator.GetInstance<ILexEntryInflTypeFactory>();

            msaSlot = slotFactory.Create();
            pos.AffixSlotsOC.Add(msaSlot);
            inflTypeSlot = slotFactory.Create();
            pos.AffixSlotsOC.Add(inflTypeSlot);
            emptyTemplateInflTypeSlot = slotFactory.Create();
            pos.AffixSlotsOC.Add(emptyTemplateInflTypeSlot);

            activeTemplate = templateFactory.Create();
            pos.AffixTemplatesOS.Add(activeTemplate);
            activeTemplate.SuffixSlotsRS.Add(msaSlot);
            activeTemplate.SuffixSlotsRS.Add(inflTypeSlot);

            emptyTemplate = templateFactory.Create();
            pos.AffixTemplatesOS.Add(emptyTemplate);
            emptyTemplate.SuffixSlotsRS.Add(emptyTemplateInflTypeSlot);

            var affix = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(affix);
            affix.SlotsRC.Add(msaSlot);

            var inflType = inflTypeFactory.Create();
            cache.LangProject.LexDbOA.VariantEntryTypesOA.PossibilitiesOS.Add(inflType);
            inflType.SlotsRC.Add(inflTypeSlot);
            inflType.SlotsRC.Add(emptyTemplateInflTypeSlot);
        });

        var marks = AffectedMarks.Compute([
            Op("grammar/moInflAffixSlot/setOptional", msaSlot.Guid, after: new { value = true }),
            Op("grammar/moInflAffixSlot/clearOptional", msaSlot.Guid, after: new { }),
            Op("grammar/moInflAffixSlot/setOptional", inflTypeSlot.Guid, after: new { value = true }),
            Op("grammar/moInflAffixSlot/clearOptional", inflTypeSlot.Guid, after: new { }),
            Op("grammar/moInflAffixSlot/setOptional", emptyTemplateInflTypeSlot.Guid, after: new { value = true }),
        ], cache, cache);

        Assert.Equal(5, marks.Operations.Count);
        foreach (var op in marks.Operations.Take(2))
        {
            Assert.Equal(OperationDisposition.Marked, op.Disposition);
            Assert.Null(op.WholeCorpusKind);
            Assert.Equal(Sorted(("slot", msaSlot.Guid.ToString("D"), true)), Flat(op.Query!.Before));
            Assert.Equal(Sorted(("slot", msaSlot.Guid.ToString("D"), true)), Flat(op.Query!.After));
        }
        foreach (var op in marks.Operations.Skip(2).Take(2))
        {
            Assert.Equal(OperationDisposition.Marked, op.Disposition);
            Assert.Null(op.WholeCorpusKind);
            Assert.Equal(Sorted(("template", activeTemplate.Guid.ToString("D"), true)), Flat(op.Query!.Before));
            Assert.Equal(Sorted(("template", activeTemplate.Guid.ToString("D"), true)), Flat(op.Query!.After));
        }
        Assert.Equal(OperationDisposition.Inert, marks.Operations[4].Disposition);
        Assert.Null(marks.Operations[4].Query);
    }

    [Theory]
    [InlineData(0, false, false, true)]
    [InlineData(0, true, false, true)]
    [InlineData(0, true, true, false)]
    [InlineData(1, false, false, false)]
    public void OnlyTheFirstAffixOfAnObligatoryOrSoloNonFinalOptionalSlotMarksItsTemplates(
        int affixesBefore, bool optional, bool final, bool marksTemplate)
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (slotId, templateId) = (Guid.NewGuid(), Guid.NewGuid());
        Guid Build(LcmCache cache, int affixes)
        {
            var added = Guid.Empty;
            Edit(cache, () =>
            {
                var services = cache.ServiceLocator;
                var pos = services.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
                var slot = services.GetInstance<IMoInflAffixSlotFactory>().Create(slotId);
                pos.AffixSlotsOC.Add(slot);
                slot.Optional = optional;
                var template = services.GetInstance<IMoInflAffixTemplateFactory>().Create(templateId);
                pos.AffixTemplatesOS.Add(template);
                template.Final = final;
                template.SuffixSlotsRS.Add(slot);
                var suffix = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphSuffix);
                for (var index = 0; index < affixes; index++)
                {
                    var entry = services.GetInstance<ILexEntryFactory>().Create(suffix,
                        TsStringUtils.MakeString("a", cache.DefaultVernWs), "suffix", SandboxGenericMSA.Create(MsaType.kInfl, pos));
                    var msa = (IMoInflAffMsa)entry.MorphoSyntaxAnalysesOC.Single();
                    msa.SlotsRC.Add(slot);
                    added = msa.Guid;
                }
            });
            return added;
        }
        Build(before, affixesBefore);
        var msaId = Build(after, affixesBefore + 1);

        var marks = Single(AffectedMarks.Compute(
            [Op("grammar/moInflAffMsa/addRefSlots", msaId, after: new { member = Id(slotId) })], before, after));

        var query = marks.Query!;
        Assert.Equal(marksTemplate, query.Before.Concat(query.After).Any(item => item.Kind == "template" && item.Id == templateId.ToString("D")));
        // The template is the same on both sides, yet it is the only route to the words a slot's first affix adds.
        if (marksTemplate) Assert.Contains(query.After, item => item.Kind == "template" && item.Id == templateId.ToString("D"));
    }

    [Fact]
    public void SettingAFeatureAndValueOnAnAffixMarksOnlyThatAffixWhileDirectFeatureEditsKeepFeatureMarks()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (featureId, valueId, targetMsaId, bystanderMsaId, toFsId, newSpecId) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        void Build(LcmCache cache, bool withSpec)
        {
            var feature = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create(featureId);
            cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(feature);
            var symVal = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create(valueId);
            feature.ValuesOC.Add(symVal);

            var targetMsa = cache.ServiceLocator.GetInstance<IMoDerivAffMsaFactory>().Create(targetMsaId);
            cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId).MorphoSyntaxAnalysesOC.Add(targetMsa);
            var toFs = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create(toFsId);
            targetMsa.ToMsFeaturesOA = toFs;
            if (withSpec)
            {
                var spec = cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create(newSpecId);
                toFs.FeatureSpecsOC.Add(spec);
                spec.FeatureRA = feature;
                spec.ValueRA = symVal;
            }

            var bystanderMsa = cache.ServiceLocator.GetInstance<IMoDerivAffMsaFactory>().Create(bystanderMsaId);
            cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.SecondEntryId).MorphoSyntaxAnalysesOC.Add(bystanderMsa);
            var bystanderFs = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            bystanderMsa.FromMsFeaturesOA = bystanderFs;
            var bystanderSpec = cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create();
            bystanderFs.FeatureSpecsOC.Add(bystanderSpec);
            bystanderSpec.FeatureRA = feature;
            bystanderSpec.ValueRA = symVal;
        }
        Edit(before, () => Build(before, withSpec: false));
        Edit(after, () => Build(after, withSpec: true));

        var marks = AffectedMarks.Compute([
            Op("grammar/fsFeatStruc/createFeatureSpecs", toFsId, newSpecId, new { }),
            Op("grammar/fsFeatureSpecification/setFeature", newSpecId, after: new { @ref = Id(featureId) }),
            Op("grammar/fsClosedValue/setValue", newSpecId, after: new { @ref = Id(valueId) }),
        ], before, after);

        Assert.Equal(3, marks.Operations.Count);
        Assert.Equal(Sorted(("affix", targetMsaId.ToString("D"), false)), Flat(marks.Operations[0].Query!.Before));
        Assert.Equal(Sorted(("affix", targetMsaId.ToString("D"), false)), Flat(marks.Operations[0].Query!.After));
        foreach (var op in marks.Operations.Skip(1))
        {
            Assert.Equal(OperationDisposition.Marked, op.Disposition);
            Assert.Equal(Sorted(("affix", targetMsaId.ToString("D"), true)), Flat(op.Query!.Before));
            Assert.Equal(Sorted(("affix", targetMsaId.ToString("D"), false)), Flat(op.Query!.After));
        }

        // Direct edits to the feature definition or symbolic value still emit MarkKind.Feature and its referrers.
        var directDefn = Single(AffectedMarks.Compute([Op("grammar/fsFeatDefn/setAbbreviation", featureId, after: new { ws = "x", text = "obj" })], after, after));
        Assert.Equal(Sorted(
            ("affix", targetMsaId.ToString("D"), false),
            ("affix", bystanderMsaId.ToString("D"), false),
            ("feature", featureId.ToString("D"), false)), Flat(directDefn.Query!.Before));

        var directVal = Single(AffectedMarks.Compute([Op("grammar/fsSymFeatVal/setAbbreviation", valueId, after: new { ws = "x", text = "takes" })], after, after));
        Assert.Equal(Sorted(
            ("affix", targetMsaId.ToString("D"), false),
            ("affix", bystanderMsaId.ToString("D"), false),
            ("feature", valueId.ToString("D"), false)), Flat(directVal.Query!.Before));
    }

    private static (IMoInflAffixTemplate Template, IMoInflAffixSlot PopulatedSlot, IMoInflAffixSlot SecondSlot, IMoInflAffMsa FirstAffix, IMoInflAffMsa SecondAffix)
        SeedTemplateWithTwoPopulatedSlots(LcmCache cache, Guid posId, Guid entryId, Guid templateId, Guid firstSlotId, Guid secondSlotId,
            Guid firstAffixId, Guid secondAffixId, bool disabled = false, bool final = false, bool firstOptional = true, bool secondOptional = true,
            bool attachFirst = true, bool attachSecond = true, bool prefix = false)
    {
        var pos = cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(posId);
        var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(entryId);
        var slotFactory = cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>();
        var affixFactory = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>();

        var firstSlot = slotFactory.Create(firstSlotId);
        firstSlot.Optional = firstOptional;
        pos.AffixSlotsOC.Add(firstSlot);
        var firstAffix = affixFactory.Create(firstAffixId);
        entry.MorphoSyntaxAnalysesOC.Add(firstAffix);
        firstAffix.SlotsRC.Add(firstSlot);

        var secondSlot = slotFactory.Create(secondSlotId);
        secondSlot.Optional = secondOptional;
        pos.AffixSlotsOC.Add(secondSlot);
        var secondAffix = affixFactory.Create(secondAffixId);
        entry.MorphoSyntaxAnalysesOC.Add(secondAffix);
        secondAffix.SlotsRC.Add(secondSlot);

        var template = cache.ServiceLocator.GetInstance<IMoInflAffixTemplateFactory>().Create(templateId);
        template.Disabled = disabled;
        template.Final = final;
        pos.AffixTemplatesOS.Add(template);
        var list = prefix ? template.PrefixSlotsRS : template.SuffixSlotsRS;
        if (attachFirst) list.Add(firstSlot);
        if (attachSecond) list.Add(secondSlot);
        return (template, firstSlot, secondSlot, firstAffix, secondAffix);
    }

    [Fact]
    public void UsedPartOfSpeechDisplayMetadataInflectableFeaturesAndTemplateOrderAreInert()
    {
        using var cache = pristine.NewScratch();
        var (templateId, slotId, otherSlotId, affixId, otherAffixId) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var featId = Guid.NewGuid();
        Edit(cache, () =>
        {
            SeedTemplateWithTwoPopulatedSlots(cache, pristine.Seed.PartOfSpeechId, pristine.Seed.SecondEntryId,
                templateId, slotId, otherSlotId, affixId, otherAffixId);
            var feat = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create(featId);
            cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(feat);
        });

        var marks = AffectedMarks.Compute([
            Op("grammar/partOfSpeech/setName", pristine.Seed.PartOfSpeechId, after: new { ws = "x", text = "Verb" }),
            Op("grammar/partOfSpeech/clearName", pristine.Seed.PartOfSpeechId, after: new { ws = "x" }),
            Op("grammar/partOfSpeech/setAbbreviation", pristine.Seed.PartOfSpeechId, after: new { ws = "x", text = "V" }),
            Op("grammar/partOfSpeech/clearAbbreviation", pristine.Seed.PartOfSpeechId, after: new { ws = "x" }),
            Op("grammar/partOfSpeech/addRefInflectableFeats", pristine.Seed.PartOfSpeechId, after: new { member = Id(featId) }),
            Op("grammar/partOfSpeech/removeRefInflectableFeats", pristine.Seed.PartOfSpeechId, after: new { member = Id(featId) }),
            Op("grammar/partOfSpeech/moveAffixTemplates", pristine.Seed.PartOfSpeechId, after: new { member = Id(templateId) }),
        ], cache, cache);

        Assert.Equal(7, marks.Operations.Count);
        Assert.All(marks.Operations, op =>
        {
            Assert.Equal(OperationDisposition.Inert, op.Disposition);
            Assert.NotEmpty(op.Reason!);
            Assert.Null(op.Query);
        });
    }

    [Fact]
    public void UnusedSlotsAndInactiveOrEmptyTemplatesAreInertAcrossAllEditKinds()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (unusedSlotId, createdSlotId, emptySlotInActiveId, activeTemplateId, disabledTemplateId, emptyTemplateId, createdTemplateId,
            activeSlotId, activeAffixId, disabledSlotId, disabledAffixId, unusedPosId) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var otherUnusedPosId = Guid.NewGuid();
        Guid posListId = Guid.Empty;

        void Build(LcmCache cache, bool isAfter)
        {
            posListId = cache.LangProject.PartsOfSpeechOA.Guid;
            var pos = cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
            var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.SecondEntryId);
            var slotFactory = cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>();
            var templateFactory = cache.ServiceLocator.GetInstance<IMoInflAffixTemplateFactory>();
            var affixFactory = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>();

            if (!isAfter) pos.AffixSlotsOC.Add(slotFactory.Create(unusedSlotId));
            else pos.AffixSlotsOC.Add(slotFactory.Create(createdSlotId));

            var emptySlotInActive = slotFactory.Create(emptySlotInActiveId);
            pos.AffixSlotsOC.Add(emptySlotInActive);

            var activeSlot = slotFactory.Create(activeSlotId);
            pos.AffixSlotsOC.Add(activeSlot);
            var activeAffix = affixFactory.Create(activeAffixId);
            entry.MorphoSyntaxAnalysesOC.Add(activeAffix);
            activeAffix.SlotsRC.Add(activeSlot);

            var activeTemplate = templateFactory.Create(activeTemplateId);
            pos.AffixTemplatesOS.Add(activeTemplate);
            activeTemplate.SuffixSlotsRS.Add(activeSlot);
            activeTemplate.SuffixSlotsRS.Add(emptySlotInActive);

            var disabledSlot = slotFactory.Create(disabledSlotId);
            pos.AffixSlotsOC.Add(disabledSlot);
            var disabledAffix = affixFactory.Create(disabledAffixId);
            entry.MorphoSyntaxAnalysesOC.Add(disabledAffix);
            disabledAffix.SlotsRC.Add(disabledSlot);

            var disabledTemplate = templateFactory.Create(disabledTemplateId);
            disabledTemplate.Disabled = true;
            pos.AffixTemplatesOS.Add(disabledTemplate);
            disabledTemplate.SuffixSlotsRS.Add(disabledSlot);

            var emptyTemplate = templateFactory.Create(emptyTemplateId);
            pos.AffixTemplatesOS.Add(emptyTemplate);
            emptyTemplate.PrefixSlotsRS.Add(emptySlotInActive);
            if (isAfter) pos.AffixTemplatesOS.Add(templateFactory.Create(createdTemplateId));

            var unusedPos = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create(unusedPosId);
            var otherUnusedPos = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create(otherUnusedPosId);
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(otherUnusedPos);
            if (isAfter) otherUnusedPos.SubPossibilitiesOS.Add(unusedPos);
            else cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(unusedPos);
        }

        Edit(before, () => Build(before, isAfter: false));
        Edit(after, () => Build(after, isAfter: true));

        var marks = AffectedMarks.Compute([
            Op("grammar/partOfSpeech/createAffixSlots", pristine.Seed.PartOfSpeechId, createdSlotId),
            Op("grammar/partOfSpeech/deleteAffixSlots", unusedSlotId, after: new { }),
            Op("grammar/partOfSpeech/createAffixTemplates", pristine.Seed.PartOfSpeechId, createdTemplateId),
            Op("grammar/moInflAffixTemplate/setDisabled", emptyTemplateId, after: new { value = true }),
            Op("grammar/moInflAffixTemplate/clearDisabled", emptyTemplateId, after: new { }),
            Op("grammar/moInflAffixTemplate/setFinal", emptyTemplateId, after: new { value = true }),
            Op("grammar/moInflAffixTemplate/setFinal", disabledTemplateId, after: new { value = true }),
            Op("grammar/moInflAffixSlot/setOptional", emptySlotInActiveId, after: new { value = true }),
            Op("grammar/moInflAffixSlot/setOptional", disabledSlotId, after: new { value = true }),
            Op("grammar/moInflAffixTemplate/addRefSuffixSlots", activeTemplateId, after: new { member = Id(emptySlotInActiveId) }),
            Op("grammar/moInflAffixTemplate/removeRefSuffixSlots", activeTemplateId, after: new { member = Id(emptySlotInActiveId) }),
            Op("grammar/moInflAffixTemplate/moveSuffixSlots", activeTemplateId, after: new { member = Id(emptySlotInActiveId) }),
            Op("grammar/moInflAffixTemplate/addRefSuffixSlots", disabledTemplateId, after: new { member = Id(disabledSlotId) }),
            Op("grammar/moInflAffixTemplate/removeRefSuffixSlots", disabledTemplateId, after: new { member = Id(disabledSlotId) }),
            Op("grammar/moInflAffixTemplate/moveSuffixSlots", disabledTemplateId, after: new { member = Id(disabledSlotId) }),
            Op("grammar/partOfSpeech/moveToOwner", unusedPosId,
                after: new { fromOwner = Id(posListId), fromIsList = true, toOwner = Id(otherUnusedPosId), toIsList = false }),
        ], before, after);

        Assert.Equal(16, marks.Operations.Count);
        Assert.All(marks.Operations, op =>
        {
            Assert.Equal(OperationDisposition.Inert, op.Disposition);
            Assert.NotEmpty(op.Reason!);
            Assert.Null(op.Query);
        });
    }

    [Fact]
    public void ARetiredActiveTemplateIsMarkedBeforeAndMayBeAbsentAfter()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (templateId, slotId, otherSlotId, affixId, otherAffixId) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        foreach (var cache in new[] { before, after })
            Edit(cache, () => SeedTemplateWithTwoPopulatedSlots(cache, pristine.Seed.PartOfSpeechId, pristine.Seed.SecondEntryId,
                templateId, slotId, otherSlotId, affixId, otherAffixId, final: true, firstOptional: true,
                attachFirst: true, attachSecond: true, prefix: false));
        Edit(after, () => after.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(templateId).Delete());

        var marks = AffectedMarks.Compute([Op("grammar/partOfSpeech/deleteAffixTemplates", templateId, after: new { })], before, after);

        var query = Single(marks).Query!;
        Assert.Equal(Sorted(("template", templateId.ToString("D"), true)), Flat(query.Before));
        Assert.Equal(Sorted(("template", templateId.ToString("D"), true)), Flat(query.After));
    }

    [Theory]
    [InlineData(false, "addRefSuffixSlots")]
    [InlineData(false, "removeRefSuffixSlots")]
    [InlineData(true, "addRefPrefixSlots")]
    [InlineData(true, "removeRefPrefixSlots")]
    public void AddingOrRemovingAPopulatedOptionalSlotOnAnActiveTemplateMarksTheTemplate(bool prefix, string verb)
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (templateId, slotId, otherSlotId, affixId, otherAffixId) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var isAdd = verb.StartsWith("addRef", StringComparison.Ordinal);

        Edit(before, () => SeedTemplateWithTwoPopulatedSlots(before, pristine.Seed.PartOfSpeechId, pristine.Seed.SecondEntryId,
            templateId, slotId, otherSlotId, affixId, otherAffixId, final: true, firstOptional: true,
            attachFirst: !isAdd, attachSecond: true, prefix: prefix));
        Edit(after, () => SeedTemplateWithTwoPopulatedSlots(after, pristine.Seed.PartOfSpeechId, pristine.Seed.SecondEntryId,
            templateId, slotId, otherSlotId, affixId, otherAffixId, final: true, firstOptional: true,
            attachFirst: isAdd, attachSecond: true, prefix: prefix));

        var marks = Single(AffectedMarks.Compute([Op("grammar/moInflAffixTemplate/" + verb, templateId, after: new { member = Id(slotId) })], before, after));

        Assert.Equal(OperationDisposition.Marked, marks.Disposition);
        Assert.Null(marks.WholeCorpusKind);
        var expected = Sorted(("template", templateId.ToString("D"), true));
        Assert.Equal(expected, Flat(marks.Query!.Before));
        Assert.Equal(expected, Flat(marks.Query!.After));
    }

    [Theory]
    [InlineData(false, true, false, "moveSuffixSlots")]
    [InlineData(false, true, true, "moveSuffixSlots")]
    [InlineData(false, false, true, "moveSuffixSlots")]
    [InlineData(true, true, false, "movePrefixSlots")]
    public void MovingAPopulatedSlotInAnEnabledTemplateMarksOnlyItsAffixesAndRequiredInflTypes(bool prefix, bool optional, bool withInflType, string verb)
    {
        using var cache = pristine.NewScratch();
        var (templateId, slotId, otherSlotId, affixId, otherAffixId, inflTypeId) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        Edit(cache, () =>
        {
            var (_, slot, _, _, _) = SeedTemplateWithTwoPopulatedSlots(cache, pristine.Seed.PartOfSpeechId, pristine.Seed.SecondEntryId,
                templateId, slotId, otherSlotId, affixId, otherAffixId, firstOptional: optional, prefix: prefix);
            if (withInflType)
            {
                var inflType = cache.ServiceLocator.GetInstance<ILexEntryInflTypeFactory>().Create(inflTypeId);
                cache.LangProject.LexDbOA.VariantEntryTypesOA.PossibilitiesOS.Add(inflType);
                inflType.SlotsRC.Add(slot);
            }
        });

        var marks = Single(AffectedMarks.Compute([Op("grammar/moInflAffixTemplate/" + verb, templateId, after: new { member = Id(slotId) })], cache, cache));

        Assert.Equal(OperationDisposition.Marked, marks.Disposition);
        var expected = withInflType && !optional
            ? Sorted(("affix", affixId.ToString("D"), false), ("affix", inflTypeId.ToString("D"), false))
            : Sorted(("affix", affixId.ToString("D"), false));
        Assert.Equal(expected, Flat(marks.Query!.Before));
        Assert.Equal(expected, Flat(marks.Query!.After));
    }

    [Fact]
    public void StructuralTemplateSlotAndUsedPosChangesEmitTemplateSlotAndCategoryMarks()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (templateId, slotId, otherSlotId, affixId, otherAffixId,
            requiredTemplateId, requiredSlotId, requiredOtherSlotId, requiredAffixId, requiredOtherAffixId,
            finalOnlyTemplateId, finalOnlySlotId, finalOnlyAffixId, emptyOtherSlotId,
            activatingTemplateId, activatingSlotId, activatingAffixId,
            createdActiveTemplateId, createdActiveSlotId, createdActiveAffixId,
            setDisabledTemplateId, setDisabledSlotId, setDisabledAffixId,
            clearDisabledTemplateId, clearDisabledSlotId, clearDisabledAffixId,
            subPosParentId, subPosChildId, subPosTargetId) = (
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        Guid posListId = Guid.Empty;

        void Build(LcmCache cache, bool isAfter)
        {
            posListId = cache.LangProject.PartsOfSpeechOA.Guid;
            var pos = cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
            var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.SecondEntryId);
            var posFactory = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>();
            var slotFactory = cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>();
            var templateFactory = cache.ServiceLocator.GetInstance<IMoInflAffixTemplateFactory>();
            var affixFactory = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>();

            // Required slot added to a template that also has another populated slot.
            SeedTemplateWithTwoPopulatedSlots(cache, pristine.Seed.PartOfSpeechId, pristine.Seed.SecondEntryId,
                requiredTemplateId, requiredSlotId, requiredOtherSlotId, requiredAffixId, requiredOtherAffixId,
                firstOptional: false, attachFirst: isAfter, attachSecond: true);

            // Required slot removed from a template that also has another populated slot.
            SeedTemplateWithTwoPopulatedSlots(cache, pristine.Seed.PartOfSpeechId, pristine.Seed.SecondEntryId,
                templateId, slotId, otherSlotId, affixId, otherAffixId,
                firstOptional: false, attachFirst: !isAfter, attachSecond: true);

            // Final template losing its last populated slot (only an empty slot remains).
            var emptyOther = slotFactory.Create(emptyOtherSlotId);
            pos.AffixSlotsOC.Add(emptyOther);
            var finalOnlySlot = slotFactory.Create(finalOnlySlotId);
            finalOnlySlot.Optional = true;
            pos.AffixSlotsOC.Add(finalOnlySlot);
            var finalOnlyAffix = affixFactory.Create(finalOnlyAffixId);
            entry.MorphoSyntaxAnalysesOC.Add(finalOnlyAffix);
            finalOnlyAffix.SlotsRC.Add(finalOnlySlot);
            var finalOnlyTemplate = templateFactory.Create(finalOnlyTemplateId);
            finalOnlyTemplate.Final = true;
            pos.AffixTemplatesOS.Add(finalOnlyTemplate);
            finalOnlyTemplate.SuffixSlotsRS.Add(emptyOther);
            if (!isAfter) finalOnlyTemplate.SuffixSlotsRS.Add(finalOnlySlot);

            // Empty template gaining its first populated optional slot (activates template).
            var activatingSlot = slotFactory.Create(activatingSlotId);
            activatingSlot.Optional = true;
            pos.AffixSlotsOC.Add(activatingSlot);
            var activatingAffix = affixFactory.Create(activatingAffixId);
            entry.MorphoSyntaxAnalysesOC.Add(activatingAffix);
            activatingAffix.SlotsRC.Add(activatingSlot);
            var activatingTemplate = templateFactory.Create(activatingTemplateId);
            pos.AffixTemplatesOS.Add(activatingTemplate);
            if (isAfter) activatingTemplate.PrefixSlotsRS.Add(activatingSlot);

            // Active template created on after with a populated slot.
            if (isAfter)
            {
                var createdSlot = slotFactory.Create(createdActiveSlotId);
                pos.AffixSlotsOC.Add(createdSlot);
                var createdAffix = affixFactory.Create(createdActiveAffixId);
                entry.MorphoSyntaxAnalysesOC.Add(createdAffix);
                createdAffix.SlotsRC.Add(createdSlot);
                var createdTemplate = templateFactory.Create(createdActiveTemplateId);
                pos.AffixTemplatesOS.Add(createdTemplate);
                createdTemplate.SuffixSlotsRS.Add(createdSlot);
            }

            // Active template toggling Disabled off/on.
            var setDisabledSlot = slotFactory.Create(setDisabledSlotId);
            pos.AffixSlotsOC.Add(setDisabledSlot);
            var setDisabledAffix = affixFactory.Create(setDisabledAffixId);
            entry.MorphoSyntaxAnalysesOC.Add(setDisabledAffix);
            setDisabledAffix.SlotsRC.Add(setDisabledSlot);
            var setDisabledTemplate = templateFactory.Create(setDisabledTemplateId);
            setDisabledTemplate.Disabled = isAfter;
            pos.AffixTemplatesOS.Add(setDisabledTemplate);
            setDisabledTemplate.SuffixSlotsRS.Add(setDisabledSlot);

            var clearDisabledSlot = slotFactory.Create(clearDisabledSlotId);
            pos.AffixSlotsOC.Add(clearDisabledSlot);
            var clearDisabledAffix = affixFactory.Create(clearDisabledAffixId);
            entry.MorphoSyntaxAnalysesOC.Add(clearDisabledAffix);
            clearDisabledAffix.SlotsRC.Add(clearDisabledSlot);
            var clearDisabledTemplate = templateFactory.Create(clearDisabledTemplateId);
            clearDisabledTemplate.Disabled = !isAfter;
            pos.AffixTemplatesOS.Add(clearDisabledTemplate);
            clearDisabledTemplate.SuffixSlotsRS.Add(clearDisabledSlot);

            // Unused parent POS with a used descendant sub-POS moved under another POS.
            var subPosParent = posFactory.Create(subPosParentId);
            var subPosChild = posFactory.Create(subPosChildId);
            var subPosTarget = posFactory.Create(subPosTargetId);
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(subPosTarget);
            if (isAfter) subPosTarget.SubPossibilitiesOS.Add(subPosParent);
            else cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(subPosParent);
            subPosParent.SubPossibilitiesOS.Add(subPosChild);
            var subStem = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(subStem);
            subStem.PartOfSpeechRA = subPosChild;
        }

        Edit(before, () => Build(before, isAfter: false));
        Edit(after, () => Build(after, isAfter: true));

        var marks = AffectedMarks.Compute([
            Op("grammar/moInflAffixTemplate/addRefSuffixSlots", requiredTemplateId, after: new { member = Id(requiredSlotId) }),
            Op("grammar/moInflAffixTemplate/removeRefSuffixSlots", templateId, after: new { member = Id(slotId) }),
            Op("grammar/moInflAffixTemplate/removeRefSuffixSlots", finalOnlyTemplateId, after: new { member = Id(finalOnlySlotId) }),
            Op("grammar/moInflAffixTemplate/addRefPrefixSlots", activatingTemplateId, after: new { member = Id(activatingSlotId) }),
            Op("grammar/moInflAffixTemplate/moveSuffixSlots", clearDisabledTemplateId, after: new { member = Id(clearDisabledSlotId) }),
            Op("grammar/partOfSpeech/createAffixTemplates", pristine.Seed.PartOfSpeechId, createdActiveTemplateId),
            Op("grammar/moInflAffixTemplate/setDisabled", setDisabledTemplateId, after: new { value = true }),
            Op("grammar/moInflAffixTemplate/clearDisabled", clearDisabledTemplateId, after: new { }),
            Op("grammar/moInflAffixTemplate/setFinal", finalOnlyTemplateId, after: new { value = true }),
            Op("grammar/moInflAffixSlot/setOptional", finalOnlySlotId, after: new { value = false }),
            Op("grammar/partOfSpeech/moveToOwner", subPosParentId,
                after: new { fromOwner = Id(posListId), fromIsList = true, toOwner = Id(subPosTargetId), toIsList = false }),
        ], before, after);

        Assert.Equal(11, marks.Operations.Count);
        Assert.All(marks.Operations, op =>
        {
            Assert.Equal(OperationDisposition.Marked, op.Disposition);
            Assert.Null(op.WholeCorpusKind);
            Assert.NotNull(op.Query);
        });
        Assert.Equal(Sorted(("template", requiredTemplateId.ToString("D"), true)), Flat(marks.Operations[0].Query!.Before));
        Assert.Equal(Sorted(("template", requiredTemplateId.ToString("D"), true)), Flat(marks.Operations[0].Query!.After));
        Assert.Equal(Sorted(("template", templateId.ToString("D"), true)), Flat(marks.Operations[1].Query!.Before));
        Assert.Equal(Sorted(("template", templateId.ToString("D"), true)), Flat(marks.Operations[1].Query!.After));
        Assert.Equal(Sorted(("template", finalOnlyTemplateId.ToString("D"), true)), Flat(marks.Operations[2].Query!.Before));
        Assert.Equal(Sorted(("template", finalOnlyTemplateId.ToString("D"), true)), Flat(marks.Operations[2].Query!.After));
        Assert.Equal(Sorted(("template", activatingTemplateId.ToString("D"), true)), Flat(marks.Operations[3].Query!.Before));
        Assert.Equal(Sorted(("template", activatingTemplateId.ToString("D"), true)), Flat(marks.Operations[3].Query!.After));
        Assert.Equal(Sorted(("template", clearDisabledTemplateId.ToString("D"), true)), Flat(marks.Operations[4].Query!.Before));
        Assert.Equal(Sorted(("template", clearDisabledTemplateId.ToString("D"), true)), Flat(marks.Operations[4].Query!.After));
        Assert.Equal(Sorted(("template", createdActiveTemplateId.ToString("D"), true)), Flat(marks.Operations[5].Query!.Before));
        Assert.Equal(Sorted(("template", createdActiveTemplateId.ToString("D"), true)), Flat(marks.Operations[5].Query!.After));
        Assert.Equal(Sorted(("template", setDisabledTemplateId.ToString("D"), true)), Flat(marks.Operations[6].Query!.Before));
        Assert.Equal(Sorted(("template", setDisabledTemplateId.ToString("D"), true)), Flat(marks.Operations[6].Query!.After));
        Assert.Equal(Sorted(("template", clearDisabledTemplateId.ToString("D"), true)), Flat(marks.Operations[7].Query!.Before));
        Assert.Equal(Sorted(("template", clearDisabledTemplateId.ToString("D"), true)), Flat(marks.Operations[7].Query!.After));
        Assert.Equal(Sorted(("template", finalOnlyTemplateId.ToString("D"), true)), Flat(marks.Operations[8].Query!.Before));
        Assert.Equal(Sorted(("template", finalOnlyTemplateId.ToString("D"), true)), Flat(marks.Operations[8].Query!.After));
        Assert.Equal(Sorted(("slot", finalOnlySlotId.ToString("D"), true)), Flat(marks.Operations[9].Query!.Before));
        Assert.Equal(Sorted(("slot", finalOnlySlotId.ToString("D"), true)), Flat(marks.Operations[9].Query!.After));
        Assert.Equal(Sorted(("category", subPosParentId.ToString("D"), false)), Flat(marks.Operations[10].Query!.Before));
        Assert.Equal(Sorted(("category", subPosParentId.ToString("D"), false)), Flat(marks.Operations[10].Query!.After));
    }

    [Fact]
    public void ActiveTemplateDeleteMoveFinalAndPosMoveVariantsEmitExactMarks()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (deletedTemplateId, deletedSlotId, deletedAffixId,
            movedTemplateId, movedSlotId, movedAffixId,
            finalTemplateId, finalSlotId, finalAffixId,
            otherPosId, phonPosId, alloPosId) = (
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        Guid posListId = Guid.Empty;

        void Build(LcmCache cache, bool isAfter)
        {
            posListId = cache.LangProject.PartsOfSpeechOA.Guid;
            var pos = cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
            var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.SecondEntryId);
            var posFactory = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>();
            var slotFactory = cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>();
            var templateFactory = cache.ServiceLocator.GetInstance<IMoInflAffixTemplateFactory>();
            var affixFactory = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>();

            var otherPos = posFactory.Create(otherPosId);
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(otherPos);

            if (!isAfter)
            {
                var deletedSlot = slotFactory.Create(deletedSlotId);
                pos.AffixSlotsOC.Add(deletedSlot);
                var deletedAffix = affixFactory.Create(deletedAffixId);
                entry.MorphoSyntaxAnalysesOC.Add(deletedAffix);
                deletedAffix.SlotsRC.Add(deletedSlot);
                var deletedTemplate = templateFactory.Create(deletedTemplateId);
                pos.AffixTemplatesOS.Add(deletedTemplate);
                deletedTemplate.SuffixSlotsRS.Add(deletedSlot);
            }

            var movedSlot = slotFactory.Create(movedSlotId);
            pos.AffixSlotsOC.Add(movedSlot);
            var movedAffix = affixFactory.Create(movedAffixId);
            entry.MorphoSyntaxAnalysesOC.Add(movedAffix);
            movedAffix.SlotsRC.Add(movedSlot);
            var movedTemplate = templateFactory.Create(movedTemplateId);
            (isAfter ? otherPos : pos).AffixTemplatesOS.Add(movedTemplate);
            movedTemplate.SuffixSlotsRS.Add(movedSlot);

            var finalSlot = slotFactory.Create(finalSlotId);
            pos.AffixSlotsOC.Add(finalSlot);
            var finalAffix = affixFactory.Create(finalAffixId);
            entry.MorphoSyntaxAnalysesOC.Add(finalAffix);
            finalAffix.SlotsRC.Add(finalSlot);
            var finalTemplate = templateFactory.Create(finalTemplateId);
            finalTemplate.Final = isAfter;
            pos.AffixTemplatesOS.Add(finalTemplate);
            finalTemplate.SuffixSlotsRS.Add(finalSlot);

            // POS referenced only by IPhSegRuleRHS or IMoAffixAllomorph.
            var phonPos = posFactory.Create(phonPosId);
            var alloPos = posFactory.Create(alloPosId);
            if (isAfter)
            {
                otherPos.SubPossibilitiesOS.Add(phonPos);
                otherPos.SubPossibilitiesOS.Add(alloPos);
            }
            else
            {
                cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(phonPos);
                cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(alloPos);
            }
            var rule = cache.ServiceLocator.GetInstance<IPhRegularRuleFactory>().Create();
            cache.LangProject.PhonologicalDataOA.PhonRulesOS.Add(rule);
            var rhs = cache.ServiceLocator.GetInstance<IPhSegRuleRHSFactory>().Create();
            rule.RightHandSidesOS.Add(rhs);
            rhs.InputPOSesRC.Add(phonPos);

            var affixAllomorph = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
            entry.AlternateFormsOS.Add(affixAllomorph);
            affixAllomorph.MsEnvPartOfSpeechRA = alloPos;
        }

        Edit(before, () => Build(before, isAfter: false));
        Edit(after, () => Build(after, isAfter: true));

        var marks = AffectedMarks.Compute([
            Op("grammar/moInflAffixTemplate/delete", deletedTemplateId, after: new { }),
            Op("grammar/moInflAffixTemplate/moveToOwner", movedTemplateId,
                after: new { fromOwner = Id(pristine.Seed.PartOfSpeechId), toOwner = Id(otherPosId) }),
            Op("grammar/moInflAffixTemplate/setFinal", finalTemplateId, after: new { value = true }),
            Op("grammar/moInflAffixTemplate/clearFinal", finalTemplateId, after: new { }),
            Op("grammar/partOfSpeech/moveToOwner", pristine.Seed.PartOfSpeechId,
                after: new { fromOwner = Id(posListId), fromIsList = true, toOwner = Id(otherPosId), toIsList = false }),
            Op("grammar/partOfSpeech/moveToOwner", phonPosId,
                after: new { fromOwner = Id(posListId), fromIsList = true, toOwner = Id(otherPosId), toIsList = false }),
            Op("grammar/partOfSpeech/moveToOwner", alloPosId,
                after: new { fromOwner = Id(posListId), fromIsList = true, toOwner = Id(otherPosId), toIsList = false }),
        ], before, after);

        Assert.Equal(7, marks.Operations.Count);
        Assert.All(marks.Operations, op => Assert.Equal(OperationDisposition.Marked, op.Disposition));
        Assert.Equal(Sorted(("template", deletedTemplateId.ToString("D"), true)), Flat(marks.Operations[0].Query!.Before));
        Assert.Equal(Sorted(("template", deletedTemplateId.ToString("D"), true)), Flat(marks.Operations[0].Query!.After));
        Assert.Equal(Sorted(("template", movedTemplateId.ToString("D"), true)), Flat(marks.Operations[1].Query!.Before));
        Assert.Equal(Sorted(("template", movedTemplateId.ToString("D"), true)), Flat(marks.Operations[1].Query!.After));
        Assert.Equal(Sorted(("template", finalTemplateId.ToString("D"), true)), Flat(marks.Operations[2].Query!.Before));
        Assert.Equal(Sorted(("template", finalTemplateId.ToString("D"), true)), Flat(marks.Operations[2].Query!.After));
        Assert.Equal(Sorted(("template", finalTemplateId.ToString("D"), true)), Flat(marks.Operations[3].Query!.Before));
        Assert.Equal(Sorted(("template", finalTemplateId.ToString("D"), true)), Flat(marks.Operations[3].Query!.After));
        Assert.Equal(Sorted(("category", pristine.Seed.PartOfSpeechId.ToString("D"), false)), Flat(marks.Operations[4].Query!.Before));
        Assert.Equal(Sorted(("category", pristine.Seed.PartOfSpeechId.ToString("D"), false)), Flat(marks.Operations[4].Query!.After));
        Assert.Equal(Sorted(("category", phonPosId.ToString("D"), false)), Flat(marks.Operations[5].Query!.Before));
        Assert.Equal(Sorted(("category", phonPosId.ToString("D"), false)), Flat(marks.Operations[5].Query!.After));
        Assert.Equal(Sorted(("category", alloPosId.ToString("D"), false)), Flat(marks.Operations[6].Query!.Before));
        Assert.Equal(Sorted(("category", alloPosId.ToString("D"), false)), Flat(marks.Operations[6].Query!.After));
    }

    [Fact]
    public void SlotAndTemplateBackedOnlyByUncompilableMsaEmitMayBeAbsentTrue()
    {
        using var cache = pristine.NewScratch();
        IMoInflAffixSlot abstractSlot = null!;
        IMoInflAffixTemplate abstractTemplate = null!;
        Edit(cache, () =>
        {
            var pos = cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
            var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.SecondEntryId);
            var slotFactory = cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>();
            var templateFactory = cache.ServiceLocator.GetInstance<IMoInflAffixTemplateFactory>();
            var affixFactory = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>();

            // Entry whose only allomorph is abstract: LibLCM holds the MSA, while PanGloss drops its rules.
            var abstractEntry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var abstractForm = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
            abstractEntry.LexemeFormOA = abstractForm;
            abstractForm.IsAbstract = true;
            var abstractMsa = affixFactory.Create();
            abstractEntry.MorphoSyntaxAnalysesOC.Add(abstractMsa);

            var loadedSlot = slotFactory.Create();
            pos.AffixSlotsOC.Add(loadedSlot);
            var loadedMsa = affixFactory.Create();
            entry.MorphoSyntaxAnalysesOC.Add(loadedMsa);
            loadedMsa.SlotsRC.Add(loadedSlot);

            abstractSlot = slotFactory.Create();
            pos.AffixSlotsOC.Add(abstractSlot);
            abstractMsa.SlotsRC.Add(abstractSlot);

            var activeTemplate = templateFactory.Create();
            pos.AffixTemplatesOS.Add(activeTemplate);
            activeTemplate.SuffixSlotsRS.Add(loadedSlot);
            activeTemplate.SuffixSlotsRS.Add(abstractSlot);

            var templateOnlySlot = slotFactory.Create();
            pos.AffixSlotsOC.Add(templateOnlySlot);
            abstractMsa.SlotsRC.Add(templateOnlySlot);
            abstractTemplate = templateFactory.Create();
            pos.AffixTemplatesOS.Add(abstractTemplate);
            abstractTemplate.SuffixSlotsRS.Add(templateOnlySlot);
        });

        var marks = AffectedMarks.Compute([
            Op("grammar/moInflAffixSlot/setOptional", abstractSlot.Guid, after: new { value = true }),
            Op("grammar/moInflAffixTemplate/setFinal", abstractTemplate.Guid, after: new { value = true }),
        ], cache, cache);

        Assert.Equal(2, marks.Operations.Count);
        Assert.Equal(Sorted(("slot", abstractSlot.Guid.ToString("D"), true)), Flat(marks.Operations[0].Query!.Before));
        Assert.Equal(Sorted(("slot", abstractSlot.Guid.ToString("D"), true)), Flat(marks.Operations[0].Query!.After));
        Assert.Equal(Sorted(("template", abstractTemplate.Guid.ToString("D"), true)), Flat(marks.Operations[1].Query!.Before));
        Assert.Equal(Sorted(("template", abstractTemplate.Guid.ToString("D"), true)), Flat(marks.Operations[1].Query!.After));
    }

    [Fact]
    public void GivingAnInfixWithNoPositionItsPositionMarksTheObligatorySlotTemplate()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var sGuid = Guid.NewGuid();
        var tGuid = Guid.NewGuid();
        var eGuid = Guid.NewGuid();
        var fGuid = Guid.NewGuid();
        var mGuid = Guid.NewGuid();
        var pGuid = Guid.NewGuid();
        foreach (var (cache, withPosition) in new[] { (before, false), (after, true) })
        {
            Edit(cache, () =>
            {
                var pos = cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
                var slot = cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create(sGuid);
                pos.AffixSlotsOC.Add(slot);
                slot.Optional = false;
                var template = cache.ServiceLocator.GetInstance<IMoInflAffixTemplateFactory>().Create(tGuid);
                pos.AffixTemplatesOS.Add(template);
                template.SuffixSlotsRS.Add(slot);

                var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create(eGuid);
                var form = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create(fGuid);
                entry.LexemeFormOA = form;
                form.MorphTypeRA = cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>()
                    .GetObject(MoMorphTypeTags.kguidMorphInfix);
                form.Form.set_String(cache.DefaultVernWs, "in");
                var msa = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create(mGuid);
                entry.MorphoSyntaxAnalysesOC.Add(msa);
                msa.SlotsRC.Add(slot);

                if (withPosition)
                {
                    var env = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create(pGuid);
                    cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(env);
                    env.StringRepresentation = TsStringUtils.MakeString("/ # _", cache.DefaultVernWs);
                    form.PositionRS.Add(env);
                }
            });
        }

        var templates = ObjectMarks.TemplatesOfSlotsStartingOrStoppingToLoad([fGuid], before, after);
        Assert.Equal([tGuid], templates);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    public void TheFirstAffixOfAnOptionalSlotMarksOnlyASoloNonFinalTemplate(bool final, bool hasOtherLoadedSlot, bool expected)
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var slotId = Guid.NewGuid();
        var otherSlotId = Guid.NewGuid();
        var templateId = Guid.NewGuid();
        var entryId = Guid.NewGuid();
        var otherEntryId = Guid.NewGuid();
        foreach (var (cache, hasNewAffix) in new[] { (before, false), (after, true) })
        {
            Edit(cache, () =>
            {
                var pos = cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
                var template = cache.ServiceLocator.GetInstance<IMoInflAffixTemplateFactory>().Create(templateId);
                pos.AffixTemplatesOS.Add(template);
                template.Final = final;
                if (hasOtherLoadedSlot)
                {
                    var otherSlot = cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create(otherSlotId);
                    pos.AffixSlotsOC.Add(otherSlot);
                    otherSlot.Optional = false;
                    template.SuffixSlotsRS.Add(otherSlot);
                    var otherEntry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create(otherEntryId);
                    var otherForm = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
                    otherEntry.LexemeFormOA = otherForm;
                    otherForm.MorphTypeRA = cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>()
                        .GetObject(MoMorphTypeTags.kguidMorphSuffix);
                    otherForm.Form.set_String(cache.DefaultVernWs, "o");
                    var otherMsa = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
                    otherEntry.MorphoSyntaxAnalysesOC.Add(otherMsa);
                    otherMsa.SlotsRC.Add(otherSlot);
                }
                var slot = cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create(slotId);
                pos.AffixSlotsOC.Add(slot);
                slot.Optional = true;
                template.SuffixSlotsRS.Add(slot);
                if (hasNewAffix)
                {
                    var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create(entryId);
                    var form = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
                    entry.LexemeFormOA = form;
                    form.MorphTypeRA = cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>()
                        .GetObject(MoMorphTypeTags.kguidMorphSuffix);
                    form.Form.set_String(cache.DefaultVernWs, "a");
                    var msa = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
                    entry.MorphoSyntaxAnalysesOC.Add(msa);
                    msa.SlotsRC.Add(slot);
                }
            });
        }

        var templates = ObjectMarks.TemplatesOfSlotsStartingOrStoppingToLoad([entryId], before, after);
        if (expected) Assert.Equal([templateId], templates);
        else Assert.Empty(templates);
    }

    [Fact]
    public void APhonologicalRuleMarksTheRuleAndTheDefaultCompoundingSettingIsUnmarkable()
    {
        using var cache = pristine.NewScratch();
        IPhRegularRule rule = null!;
        Edit(cache, () =>
        {
            rule = cache.ServiceLocator.GetInstance<IPhRegularRuleFactory>().Create();
            cache.LangProject.PhonologicalDataOA.PhonRulesOS.Add(rule);
        });

        var marks = AffectedMarks.Compute([Op("grammar/phSegmentRule/setDisabled", rule.Guid, after: new { value = true }),
            Op("grammar/moMorphData/setNoDefaultCompounding", cache.LangProject.MorphologicalDataOA.Guid, after: new { value = true })], cache, cache);

        Assert.Equal(Sorted(("phon-rule", rule.Guid.ToString("D"), false)), Flat(marks.Operations[0].Query!.Before));
        Assert.Equal(OperationDisposition.Unmarkable, marks.Operations[1].Disposition);
        Assert.Null(marks.Operations[1].Query);
        JsonAssert.LacksMember(marks.QueriesJson(after: false), "id", null);
    }

    [Theory]
    [InlineData("grammar/moMorphData/setMaxRoots")]
    [InlineData("grammar/moMorphData/setCompoundRuleMaxApps")]
    public void AStemsPerWordOrRuleRepeatChangeIsUnmarkableSoTheWholeCorpusIsReparsed(string kind)
    {
        using var cache = pristine.NewScratch();

        var marks = AffectedMarks.Compute([Op(kind, cache.LangProject.MorphologicalDataOA.Guid,
            after: new { value = 3, rule = CanonicalId.FromGuid(Guid.NewGuid()).Value, maxApps = 2 })], cache, cache);

        var operation = Assert.Single(marks.Operations);
        Assert.Equal(OperationDisposition.Unmarkable, operation.Disposition);
        Assert.Null(operation.Query);
    }

    [Fact]
    public void AnAlphabetEditIsUnmarkableAndSendsNoQuery()
    {
        using var cache = pristine.NewScratch();
        var marks = AffectedMarks.Compute([Op("grammar/phPhoneme/createFeatures", Guid.NewGuid(), Guid.NewGuid()),
            Op("writingSystems/langProject/setDefaultVernacular", cache.LangProject.Guid, after: new { ws = "x" })], cache, cache);

        Assert.All(marks.Operations, op =>
        {
            Assert.Equal(OperationDisposition.Unmarkable, op.Disposition);
            Assert.Contains("alphabet", op.Reason);
            Assert.Null(op.Query);
        });
        Assert.Equal(2, marks.Unmarkable.Count());
        Assert.Empty(marks.Queries);
    }

    [Fact]
    public void InertOperationsSendNoQueryAndEachSaysWhy()
    {
        using var cache = pristine.NewScratch();
        var marks = AffectedMarks.Compute([
            Op("lexical/lexSense/setGloss", pristine.Seed.FirstSenseId, after: new { ws = "x", text = "y" }),
            Op("lexical/lexEntry/setCitationForm", pristine.Seed.FirstEntryId, after: new { ws = "x", text = "y" }),
            Op("lexical/lexExampleSentence/moveToSense", Guid.NewGuid()),
            Op("texts/segment/setNotes", Guid.NewGuid()),
            Op("project/langProject/appendDescription", cache.LangProject.Guid),
            Op("grammar/moInflAffixSlot/setName", Guid.NewGuid(), after: new { ws = "x", text = "y" }),
        ], cache, cache);

        Assert.All(marks.Operations, op =>
        {
            Assert.Equal(OperationDisposition.Inert, op.Disposition);
            Assert.NotEmpty(op.Reason!);
            Assert.Null(op.Query);
        });
        Assert.Empty(marks.Queries);
        Assert.Equal("[]", marks.QueriesJson(after: false));
        Assert.Equal(6, marks.Inert.Count());
    }

    [Fact]
    public void NoQueryHasAnEmptyObjectList()
    {
        using var cache = pristine.NewScratch();
        var marks = AffectedMarks.Compute([
            Op("lexical/lexEntry/setDoNotUseForParsing", pristine.Seed.FirstEntryId, after: new { value = true }),
            Op("lexical/lexSense/setMorphoSyntaxAnalysis", pristine.Seed.FirstSenseId, after: new { value = Id(StemMsa(cache, pristine.Seed.SecondEntryId).Guid) }),
        ], cache, cache);

        Assert.NotEmpty(marks.Queries);
        Assert.All(marks.Queries, query =>
        {
            Assert.NotEmpty(query.Before);
            Assert.NotEmpty(query.After);
            Assert.Contains("/", query.Name);
        });
        Assert.Equal(marks.Queries.Count(), marks.Queries.Select(query => query.Name).Distinct().Count());
    }

    [Fact]
    public void AnEntrySkippedForParsingIsMarkedMayBeAbsentOnTheSideThatSkipsIt()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        Edit(after, () => after.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId).DoNotUseForParsing = true);

        var marks = Single(AffectedMarks.Compute([Op("lexical/lexEntry/setDoNotUseForParsing", pristine.Seed.FirstEntryId, after: new { value = true })], before, after));

        var first = pristine.Seed.FirstEntryId.ToString("D");
        Assert.Equal(Sorted(("root", first, false)), Flat(marks.Query!.Before));
        Assert.Equal(Sorted(("root", first, true)), Flat(marks.Query!.After));
    }

    [Fact]
    public void WordsAProposalNamesJoinWithoutAScreen()
    {
        using var cache = pristine.NewScratch();
        IWfiWordform wordform = null!;
        Edit(cache, () => wordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(
            SIL.LCModel.Core.Text.TsStringUtils.MakeString("sita", cache.DefaultVernWs)));

        var marks = Single(AffectedMarks.Compute([Op("analysis/wfiWordform/setSpellingStatus", wordform.Guid, after: new { value = 2 })], cache, cache));

        Assert.Equal(OperationDisposition.DirectWords, marks.Disposition);
        Assert.Equal(["sita"], marks.Words);
        Assert.Null(marks.Query);
    }

    [Fact]
    public void EveryObjectANewEntryAddsIsTheCreatedEntityOrOwnedByOne()
    {
        var category = Id(pristine.Seed.PartOfSpeechId);
        var path = pristine.CopyProjectFile();
        string vernacular, analysis;
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(path))
        {
            vernacular = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
            analysis = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        }
        Assert.True(ProposalCommands.New(new(path, "0.1.0", "marks", "Synthetic"), TestActors.Person).Succeeded);
        var composed = ProposalCommands.ComposeBatch(new(path, "0.1.0", "marks", JsonSerializer.Serialize(new
        {
            intents = new object[]
            {
                new { verb = "compose-author-lexical-entry", intent = new { form = "kaun", formWs = vernacular,
                    morphType = Id(SIL.LCModel.MoMorphTypeTags.kguidMorphStem), gloss = "eat", analysisWs = analysis,
                    msa = new { kind = "stem", category } } },
            },
        })), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        Proposal proposal;
        using (var database = ProjectMotifDatabase.Open(path))
            proposal = ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(
                ProposalCommands.DeserializeDraft(new ProposalRepository(database).GetDraft("marks").ProposalJson!)));

        var created = proposal.Operations.Where(op => op.EntityId is not null).Select(op => op.EntityId!.Value.ToGuid()).ToHashSet();
        var runs = new List<HashSet<Guid>>();
        AffectedMarks marks = null!;
        for (var run = 0; run < 2; run++)
        {
            using var baseline = new FwDataProjectLoader().LoadScratchCopy(path);
            using var scratch = DryRunScratch.Adopt(new FwDataProjectLoader().LoadScratchCopy(path), "marks");
            ProposalDryRunner.Run(scratch, proposal);
            var after = scratch.PeekCache();
            var known = baseline.ServiceLocator.ObjectRepository.AllInstances().Select(obj => obj.Guid).ToHashSet();
            var added = after.ServiceLocator.ObjectRepository.AllInstances().Where(obj => !known.Contains(obj.Guid)).ToArray();
            Assert.NotEmpty(added);
            Assert.All(added, obj =>
            {
                var owned = false;
                for (var step = obj; step is not null && !owned; step = step.Owner) owned = created.Contains(step.Guid);
                Assert.True(owned, obj.ClassName + " " + obj.Guid + " is new in the after copy and no operation created or owns it");
            });
            runs.Add(added.Select(obj => obj.Guid).ToHashSet());
            if (run == 0) marks = AffectedMarks.Compute(proposal.Operations, baseline, after);
        }

        // Rebuilding the after copy gives every new object the same GUID.
        Assert.Equal(runs[0].Order(), runs[1].Order());
        Assert.NotEmpty(marks.Queries);
        Assert.Empty(marks.Unmarkable);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFinalSoloOptionalTemplateIsMarkedOnlyWhenASiblingNonFinalTemplateIsActive(bool withNonFinalSibling)
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        Guid slotId = Guid.Empty;
        Guid finalTemplateId = Guid.Empty;
        Guid affixId = Guid.Empty;
        Edit(before, () =>
        {
            var pos = before.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
            var slot = before.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create();
            pos.AffixSlotsOC.Add(slot);
            slot.Optional = true;
            slotId = slot.Guid;

            var finalTemplate = before.ServiceLocator.GetInstance<IMoInflAffixTemplateFactory>().Create();
            pos.AffixTemplatesOS.Add(finalTemplate);
            finalTemplate.Final = true;
            finalTemplate.SuffixSlotsRS.Add(slot);
            finalTemplateId = finalTemplate.Guid;

            if (withNonFinalSibling)
            {
                var siblingSlot = before.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create();
                pos.AffixSlotsOC.Add(siblingSlot);
                var siblingTemplate = before.ServiceLocator.GetInstance<IMoInflAffixTemplateFactory>().Create();
                pos.AffixTemplatesOS.Add(siblingTemplate);
                siblingTemplate.Final = false;
                siblingTemplate.SuffixSlotsRS.Add(siblingSlot);
                var siblingEntry = before.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
                var siblingMsa = before.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
                siblingEntry.MorphoSyntaxAnalysesOC.Add(siblingMsa);
                siblingMsa.PartOfSpeechRA = pos;
                siblingMsa.SlotsRC.Add(siblingSlot);
                var siblingForm = before.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
                siblingEntry.LexemeFormOA = siblingForm;
                siblingForm.MorphTypeRA = before.ServiceLocator.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphSuffix);
                siblingForm.Form.VernacularDefaultWritingSystem = SIL.LCModel.Core.Text.TsStringUtils.MakeString("-ta", before.DefaultVernWs);
            }
        });
        Edit(after, () =>
        {
            var pos = after.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
            var slot = after.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create(slotId);
            pos.AffixSlotsOC.Add(slot);
            slot.Optional = true;

            var finalTemplate = after.ServiceLocator.GetInstance<IMoInflAffixTemplateFactory>().Create(finalTemplateId);
            pos.AffixTemplatesOS.Add(finalTemplate);
            finalTemplate.Final = true;
            finalTemplate.SuffixSlotsRS.Add(slot);

            if (withNonFinalSibling)
            {
                var siblingSlot = after.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create();
                pos.AffixSlotsOC.Add(siblingSlot);
                var siblingTemplate = after.ServiceLocator.GetInstance<IMoInflAffixTemplateFactory>().Create();
                pos.AffixTemplatesOS.Add(siblingTemplate);
                siblingTemplate.Final = false;
                siblingTemplate.SuffixSlotsRS.Add(siblingSlot);
                var siblingEntry = after.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
                var siblingMsa = after.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
                siblingEntry.MorphoSyntaxAnalysesOC.Add(siblingMsa);
                siblingMsa.PartOfSpeechRA = pos;
                siblingMsa.SlotsRC.Add(siblingSlot);
                var siblingForm = after.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
                siblingEntry.LexemeFormOA = siblingForm;
                siblingForm.MorphTypeRA = after.ServiceLocator.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphSuffix);
                siblingForm.Form.VernacularDefaultWritingSystem = SIL.LCModel.Core.Text.TsStringUtils.MakeString("-ta", after.DefaultVernWs);
            }

            var entry = after.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var msa = after.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(msa);
            msa.PartOfSpeechRA = pos;
            msa.SlotsRC.Add(slot);
            var form = after.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
            entry.LexemeFormOA = form;
            form.MorphTypeRA = after.ServiceLocator.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphSuffix);
            form.Form.VernacularDefaultWritingSystem = SIL.LCModel.Core.Text.TsStringUtils.MakeString("-k", after.DefaultVernWs);
            affixId = entry.Guid;
        });

        var marks = Single(AffectedMarks.Compute([Op("lexical/lexEntry/create", affixId, after: new { })], before, after));
        var marksFinalTemplate = marks.Query!.Before.Concat(marks.Query.After)
            .Any(item => item.Kind == "template" && item.Id == finalTemplateId.ToString("D"));
        Assert.Equal(withNonFinalSibling, marksFinalTemplate);
    }

    [Theory]
    [InlineData("whitespace")]
    [InlineData("bracket-no-env")]
    [InlineData("bracket-mixed")]
    [InlineData("infix-empty-env")]
    [InlineData("infix-whitespace")]
    [InlineData("half-circumfix")]
    [InlineData("non-rule-type")]
    public void NonLoadableAffixFormsDoNotKeepANonFinalSoloOptionalTemplateMarkedAsLoaded(string shape)
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        Guid slotId = Guid.Empty;
        Guid templateId = Guid.Empty;
        Guid addedId = Guid.Empty;

        void SeedBase(LcmCache cache, bool withNewLoadable)
        {
            var pos = cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
            var slotFactory = cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>();
            var slot = slotId == Guid.Empty ? slotFactory.Create() : slotFactory.Create(slotId);
            pos.AffixSlotsOC.Add(slot);
            slotId = slot.Guid;
            slot.Optional = true;

            var templateFactory = cache.ServiceLocator.GetInstance<IMoInflAffixTemplateFactory>();
            var template = templateId == Guid.Empty ? templateFactory.Create() : templateFactory.Create(templateId);
            pos.AffixTemplatesOS.Add(template);
            templateId = template.Guid;
            template.Final = false;
            template.SuffixSlotsRS.Add(slot);

            var existing = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var existingMsa = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
            existing.MorphoSyntaxAnalysesOC.Add(existingMsa);
            existingMsa.PartOfSpeechRA = pos;
            existingMsa.SlotsRC.Add(slot);
            var morphTypes = cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>();
            var form = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
            existing.LexemeFormOA = form;
            switch (shape)
            {
                case "whitespace":
                    form.MorphTypeRA = morphTypes.GetObject(MoMorphTypeTags.kguidMorphSuffix);
                    form.Form.VernacularDefaultWritingSystem = SIL.LCModel.Core.Text.TsStringUtils.MakeString("   ", cache.DefaultVernWs);
                    break;
                case "bracket-no-env":
                    form.MorphTypeRA = morphTypes.GetObject(MoMorphTypeTags.kguidMorphSuffix);
                    form.Form.VernacularDefaultWritingSystem = SIL.LCModel.Core.Text.TsStringUtils.MakeString("[C^1]", cache.DefaultVernWs);
                    break;
                case "bracket-mixed":
                    form.MorphTypeRA = morphTypes.GetObject(MoMorphTypeTags.kguidMorphSuffix);
                    form.Form.VernacularDefaultWritingSystem = SIL.LCModel.Core.Text.TsStringUtils.MakeString("[...][C^1]", cache.DefaultVernWs);
                    break;
                case "infix-empty-env":
                    form.MorphTypeRA = morphTypes.GetObject(MoMorphTypeTags.kguidMorphInfix);
                    form.Form.VernacularDefaultWritingSystem = SIL.LCModel.Core.Text.TsStringUtils.MakeString("in", cache.DefaultVernWs);
                    var emptyEnv = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
                    cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(emptyEnv);
                    emptyEnv.StringRepresentation = SIL.LCModel.Core.Text.TsStringUtils.MakeString("   ", cache.DefaultAnalWs);
                    form.PositionRS.Add(emptyEnv);
                    break;
                case "infix-whitespace":
                    form.MorphTypeRA = morphTypes.GetObject(MoMorphTypeTags.kguidMorphInfix);
                    form.Form.VernacularDefaultWritingSystem = SIL.LCModel.Core.Text.TsStringUtils.MakeString("  \u25CC ", cache.DefaultVernWs);
                    var validEnv = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
                    cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(validEnv);
                    validEnv.StringRepresentation = SIL.LCModel.Core.Text.TsStringUtils.MakeString("/ _ #", cache.DefaultAnalWs);
                    form.PositionRS.Add(validEnv);
                    break;
                case "half-circumfix":
                    form.MorphTypeRA = morphTypes.GetObject(MoMorphTypeTags.kguidMorphCircumfix);
                    form.Form.VernacularDefaultWritingSystem = SIL.LCModel.Core.Text.TsStringUtils.MakeString("pre-suf", cache.DefaultVernWs);
                    var prefixOnly = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
                    existing.AlternateFormsOS.Add(prefixOnly);
                    prefixOnly.MorphTypeRA = morphTypes.GetObject(MoMorphTypeTags.kguidMorphPrefix);
                    prefixOnly.Form.VernacularDefaultWritingSystem = SIL.LCModel.Core.Text.TsStringUtils.MakeString("pre", cache.DefaultVernWs);
                    break;
                case "non-rule-type":
                    form.MorphTypeRA = morphTypes.GetObject(MoMorphTypeTags.kguidMorphParticle);
                    form.Form.VernacularDefaultWritingSystem = SIL.LCModel.Core.Text.TsStringUtils.MakeString("pa", cache.DefaultVernWs);
                    break;
            }

            if (withNewLoadable)
            {
                var added = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
                var msa = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
                added.MorphoSyntaxAnalysesOC.Add(msa);
                msa.PartOfSpeechRA = pos;
                msa.SlotsRC.Add(slot);
                var addedForm = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
                added.LexemeFormOA = addedForm;
                addedForm.MorphTypeRA = morphTypes.GetObject(MoMorphTypeTags.kguidMorphSuffix);
                addedForm.Form.VernacularDefaultWritingSystem = SIL.LCModel.Core.Text.TsStringUtils.MakeString("-k", cache.DefaultVernWs);
                addedId = added.Guid;
            }
        }

        Edit(before, () => SeedBase(before, withNewLoadable: false));
        Edit(after, () => SeedBase(after, withNewLoadable: true));

        var marks = Single(AffectedMarks.Compute([Op("lexical/lexEntry/create", addedId, after: new { })], before, after));
        Assert.Contains(marks.Query!.Before.Concat(marks.Query.After),
            item => item.Kind == "template" && item.Id == templateId.ToString("D"));
    }

    [Theory]
    [InlineData("PhNCSegments")]
    [InlineData("PhNCFeatures")]
    public void ANewUnusedNaturalClassIsInertAndLeavesTheAffectedSetEmpty(string concreteClass)
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        IPhNaturalClass created = null!;
        Edit(after, () =>
        {
            created = concreteClass == "PhNCSegments"
                ? after.ServiceLocator.GetInstance<IPhNCSegmentsFactory>().Create()
                : after.ServiceLocator.GetInstance<IPhNCFeaturesFactory>().Create();
            after.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(created);
        });

        var marks = AffectedMarks.Compute(
            [Op("grammar/phPhonData/createNaturalClasses", after.LangProject.PhonologicalDataOA.Guid, created.Guid, new { @class = concreteClass })],
            before, after);
        var op = Single(marks);
        var set = AffectedSet.Compute(AffectedSet.Universe(["alpha", "beta"], []), marks, null);

        Assert.Equal(OperationDisposition.Inert, op.Disposition);
        Assert.Null(op.Query);
        Assert.Null(set.WholeCorpusReason);
        Assert.Empty(set.Rows);
    }

    [Fact]
    public void ANewNaturalClassUsedByAnEnvironmentInTheSameDraftIsMarked()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        IPhNaturalClass created = null!;
        IPhEnvironment environment = null!;
        Edit(after, () =>
        {
            created = after.ServiceLocator.GetInstance<IPhNCSegmentsFactory>().Create();
            after.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(created);
            created.Abbreviation.SetAnalysisDefaultWritingSystem("V");
            environment = after.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            after.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
            environment.StringRepresentation = TsStringUtils.MakeString("/ _ [V]", after.DefaultAnalWs);
            ((IMoStemAllomorph)after.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId).LexemeFormOA).PhoneEnvRC.Add(environment);
        });

        var marks = Single(AffectedMarks.Compute(
            [Op("grammar/phPhonData/createNaturalClasses", after.LangProject.PhonologicalDataOA.Guid, created.Guid, new { @class = "PhNCSegments" })],
            before, after));

        Assert.Equal(OperationDisposition.Marked, marks.Disposition);
        Assert.Contains(marks.Query!.After, item => item.Kind == "natural-class" && item.Id == created.Guid.ToString("D"));
    }

    [Fact]
    public void ANewNaturalClassOnlyAPooledContextRefersToDoesNotBecomeUnmarkable()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        IPhNaturalClass created = null!;
        Edit(after, () =>
        {
            created = after.ServiceLocator.GetInstance<IPhNCSegmentsFactory>().Create();
            after.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(created);
            var pooled = after.ServiceLocator.GetInstance<IPhSimpleContextNCFactory>().Create();
            after.LangProject.PhonologicalDataOA.ContextsOS.Add(pooled);
            pooled.FeatureStructureRA = created;
        });

        var marks = Single(AffectedMarks.Compute(
            [Op("grammar/phPhonData/createNaturalClasses", after.LangProject.PhonologicalDataOA.Guid, created.Guid, new { @class = "PhNCSegments" })],
            before, after));

        Assert.NotEqual(OperationDisposition.Unmarkable, marks.Disposition);
    }

    [Theory]
    [InlineData("grammar/fsFeatureSystem/createFeatures")]
    [InlineData("grammar/fsClosedFeature/createValues")]
    [InlineData("grammar/fsFeatureSystem/createTypes")]
    public void ANewUnusedFeatureValueOrTypeIsInertAndLeavesTheAffectedSetEmpty(string kind)
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        Guid targetId = Guid.Empty;
        Guid entityId = Guid.Empty;
        Edit(after, () =>
        {
            var system = after.LangProject.MsFeatureSystemOA;
            if (kind == "grammar/fsFeatureSystem/createTypes")
            {
                var type = after.ServiceLocator.GetInstance<IFsFeatStrucTypeFactory>().Create();
                system.TypesOC.Add(type);
                (targetId, entityId) = (system.Guid, type.Guid);
                return;
            }
            var feature = after.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
            system.FeaturesOC.Add(feature);
            if (kind == "grammar/fsFeatureSystem/createFeatures")
            {
                (targetId, entityId) = (system.Guid, feature.Guid);
                return;
            }
            var value = after.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
            feature.ValuesOC.Add(value);
            (targetId, entityId) = (feature.Guid, value.Guid);
        });

        var marks = AffectedMarks.Compute([Op(kind, targetId, entityId, new { })], before, after);
        var op = Single(marks);
        var set = AffectedSet.Compute(AffectedSet.Universe(["alpha", "beta"], []), marks, null);

        Assert.Equal(OperationDisposition.Inert, op.Disposition);
        Assert.Null(op.Query);
        Assert.Null(set.WholeCorpusReason);
        Assert.Empty(set.Rows);
    }

    [Fact]
    public void SafeAddSenseReusingExistingMsaEmitsZeroMarksWhileUnsafeSenseAndNewMsaStillEmitMarks()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var existingEntryId = pristine.Seed.FirstEntryId;
        var existingMsaId = StemMsa(before, existingEntryId).Guid;
        var safeSenseId = Guid.NewGuid();

        Edit(after, () =>
        {
            var entry = after.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(existingEntryId);
            var sense = after.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
            sense.Gloss.SetAnalysisDefaultWritingSystem("extra");
            sense.MorphoSyntaxAnalysisRA = after.ServiceLocator.GetInstance<IMoStemMsaRepository>().GetObject(existingMsaId);
        });

        var safeOps = new[]
        {
            Op(LexEntrySensesOperationKinds.Create, existingEntryId, safeSenseId, new { }),
            Op(LexicalSenseOperationKinds.SetGloss, safeSenseId, after: new { ws = "en", text = "extra" }),
            Op(LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis, safeSenseId,
                after: new { @ref = Id(existingMsaId) }),
        };
        var safeMarks = AffectedMarks.Compute(safeOps, before, after);
        Assert.Empty(safeMarks.Queries);
        Assert.Empty(safeMarks.Unmarkable);
        Assert.All(safeMarks.Operations, op => Assert.Equal(OperationDisposition.Inert, op.Disposition));

        // Unsafe: senseless entry with EntryRefsOS must still emit a mark.
        Guid variantId = Guid.Empty;
        Edit(before, () =>
        {
            var variant = before.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var entryRef = before.ServiceLocator.GetInstance<ILexEntryRefFactory>().Create();
            variant.EntryRefsOS.Add(entryRef);
            entryRef.RefType = LexEntryRefTags.krtVariant;
            entryRef.ComponentLexemesRS.Add(before.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(existingEntryId));
            variantId = variant.Guid;
        });
        Edit(after, () =>
        {
            var variant = after.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var entryRef = after.ServiceLocator.GetInstance<ILexEntryRefFactory>().Create();
            variant.EntryRefsOS.Add(entryRef);
            entryRef.RefType = LexEntryRefTags.krtVariant;
            entryRef.ComponentLexemesRS.Add(after.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(existingEntryId));
            variant.SensesOS.Add(after.ServiceLocator.GetInstance<ILexSenseFactory>().Create());
        });
        var variantMarks = AffectedMarks.Compute([Op(LexEntrySensesOperationKinds.Create, variantId, Guid.NewGuid(), new { })], before, after);
        Assert.NotEmpty(variantMarks.Queries);

        // Unsafe: new sense assigned a NEW MSA created in the same batch (not present in before) must still emit marks.
        Guid newMsaId = Guid.Empty;
        Edit(after, () =>
        {
            var entry = after.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(existingEntryId);
            var msa = after.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(msa);
            newMsaId = msa.Guid;
            var s = after.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(s);
            s.MorphoSyntaxAnalysisRA = msa;
        });
        var newSense2 = Guid.NewGuid();
        var newMsaMarks = AffectedMarks.Compute(
        [
            Op("lexical/lexEntry/createMorphoSyntaxAnalyses", existingEntryId, newMsaId, new { @class = "MoStemMsa" }),
            Op(LexEntrySensesOperationKinds.Create, existingEntryId, newSense2, new { }),
            Op(LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis, newSense2,
                after: new { @ref = Id(newMsaId) }),
        ], before, after);
        Assert.NotEmpty(newMsaMarks.Queries);
    }

    [Fact]
    public void NewSenseReusingUnusedEqualSiblingMsaUnderMergeMsasEmitsMarks()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var entryId = pristine.Seed.FirstEntryId;
        Guid unusedEqualMsaId = Guid.Empty;
        void SeedSibling(LcmCache cache)
        {
            Edit(cache, () =>
            {
                cache.LangProject.MorphologicalDataOA.ParserParameters =
                    "<ParserParameters><HC><MergeMSAs>true</MergeMSAs></HC></ParserParameters>";
                var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(entryId);
                var existing = entry.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().First();
                var sibling = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(sibling);
                sibling.PartOfSpeechRA = existing.PartOfSpeechRA;
                unusedEqualMsaId = sibling.Guid;
            });
        }
        SeedSibling(before);
        var beforeSibling = unusedEqualMsaId;
        Edit(after, () =>
        {
            after.LangProject.MorphologicalDataOA.ParserParameters =
                "<ParserParameters><HC><MergeMSAs>true</MergeMSAs></HC></ParserParameters>";
            var entry = after.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(entryId);
            var existing = entry.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().First();
            var sibling = after.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create(beforeSibling);
            entry.MorphoSyntaxAnalysesOC.Add(sibling);
            sibling.PartOfSpeechRA = existing.PartOfSpeechRA;
            var s = after.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(s);
            s.MorphoSyntaxAnalysisRA = sibling;
        });

        var newSenseId = Guid.NewGuid();
        var marks = AffectedMarks.Compute(
        [
            Op(LexEntrySensesOperationKinds.Create, entryId, newSenseId, new { }),
            Op(LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis, newSenseId,
                after: new { @ref = Id(beforeSibling) }),
        ], before, after);
        Assert.NotEmpty(marks.Queries);
    }
}
