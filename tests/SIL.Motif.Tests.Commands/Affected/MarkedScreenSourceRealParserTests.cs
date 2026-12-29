using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Affected;

/// <summary>The marked screen run for real on a conformance grammar, on a grammar that ships with root guessing on.</summary>
[Collection(LcmCacheParallelCollections.Group0)]
public sealed class MarkedScreenSourceRealParserTests(PristineProjectFixture pristine)
{
    [RealParserFact]
    public void TheRealScreenAnswersMaybeAndNoOnAGuessingGrammar()
    {
        using var project = new ConformanceProject();
        using var cache = new FwDataProjectLoader().LoadScratchCopy(project.FwDataPath);
        var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(Guid.Parse("0562019d-9f0a-469c-a232-fea24ee87a24"));
        var marks = AffectedMarks.Compute([new OperationEnvelope(CanonicalId.Mint("op/"), "grammar/moForm/setForm",
            target: CanonicalId.FromGuid(entry.LexemeFormOA.Guid), after: JsonSerializer.SerializeToElement(new { ws = "x", text = "y" }))], cache, cache);
        var words = new[] { "k", "xk", "zzz" };
        var path = PanGlossExecutableLocator();

        using var invoker = new PanGlossInvoker(path);
        var copy = MachineScope.Scratch("SIL.Motif.MarkedScreen", Guid.NewGuid().ToString("N"));
        try
        {
            CopyDirectory(Path.GetDirectoryName(project.FwDataPath)!, copy);
            var file = Path.Combine(copy, Path.GetFileName(project.FwDataPath));
            const string Anchor = "&lt;AcceptUnspecifiedGraphemes&gt;";
            var text = File.ReadAllText(file);
            Assert.Contains(Anchor, text);
            File.WriteAllText(file, text.Replace(Anchor, "&lt;GuessRoots&gt;true&lt;/GuessRoots&gt;" + Anchor));
            Assert.Contains("&lt;GuessRoots&gt;true&lt;/GuessRoots&gt;", File.ReadAllText(file));
            var answered = new MarkedScreenSource(invoker).Screen(new MarkedScreenInput(file, file, marks, words, null), _ => { }, default);
            Assert.Null(answered.WholeCorpusReason);
            Assert.Equal("no", answered.Words.Single(word => word.Form == "zzz").Verdict);
            Assert.Equal("maybe", answered.Words.Single(word => word.Form == "k").Verdict);
            Assert.Equal([marks.Queries.Single().Name], answered.Words.Single(word => word.Form == "k").Objects);
        }
        finally { Directory.Delete(copy, recursive: true); }
    }

    [RealParserFact]
    public void TheRealScreenAnswersAnEnvironmentDeleteWithoutRefusingTheEnvironmentTheCompilerNeverKept()
    {
        const string used = "aaaaaaaa-0000-4000-8000-000000000001", unused = "aaaaaaaa-0000-4000-8000-000000000002";
        using var project = new ConformanceProject();
        var copy = MachineScope.Scratch("SIL.Motif.MarkedScreen", Guid.NewGuid().ToString("N"));
        try
        {
            CopyDirectory(Path.GetDirectoryName(project.FwDataPath)!, copy);
            var baseline = Path.Combine(copy, Path.GetFileName(project.FwDataPath));
            var original = File.ReadAllText(baseline).Replace("&lt;AcceptUnspecifiedGraphemes&gt;false&lt;/AcceptUnspecifiedGraphemes&gt;",
                "&lt;GuessRoots&gt;false&lt;/GuessRoots&gt;");
            var afterCopy = copy + "-after";
            CopyDirectory(copy, afterCopy);
            var after = Path.Combine(afterCopy, Path.GetFileName(project.FwDataPath));
            File.WriteAllText(after, original);
            File.WriteAllText(baseline, WithEnvironments(original, used, unused));
            using var before = new FwDataProjectLoader().LoadScratchCopy(baseline);
            using var afterCache = new FwDataProjectLoader().LoadScratchCopy(after);
            var allomorph = Guid.Parse("dad4fed7-93cb-46f8-b428-ef50ea86b4cf");
            OperationEnvelope Op(string kind, Guid target, object payload) => new(CanonicalId.Mint("op/"), kind,
                target: CanonicalId.FromGuid(target), after: JsonSerializer.SerializeToElement(payload));
            var marks = AffectedMarks.Compute([
                Op("grammar/phPhonData/deleteEnvironments", Guid.Parse(unused), new { }),
                Op("grammar/moStemAllomorph/removeRefPhoneEnv", allomorph, new { member = CanonicalId.FromGuid(Guid.Parse(used)).Value }),
                Op("grammar/phPhonData/deleteEnvironments", Guid.Parse(used), new { }),
            ], before, afterCache);

            Assert.Equal([OperationDisposition.Inert, OperationDisposition.Marked, OperationDisposition.Marked], marks.Operations.Select(op => op.Disposition));
            using var invoker = new PanGlossInvoker(PanGlossExecutableLocator());
            var answered = new MarkedScreenSource(invoker).Screen(new MarkedScreenInput(baseline, after, marks, ["k", "xk", "zzz"], null), _ => { }, default);

            Assert.Null(answered.WholeCorpusReason);
            Assert.Empty(answered.Fallbacks);
            Assert.Equal("maybe", answered.Words.Single(word => word.Form == "k").Verdict);
            Assert.Equal("no", answered.Words.Single(word => word.Form == "zzz").Verdict);
        }
        finally
        {
            Directory.Delete(copy, recursive: true);
            if (Directory.Exists(copy + "-after")) Directory.Delete(copy + "-after", recursive: true);
        }
    }

    [RealParserFact]
    public void TheRealScreenAnswersTwoAllomorphEnvironmentListEditsAsOneMergedEnvironmentsQuery()
    {
        const string kept = "aaaaaaaa-0000-4000-8000-000000000011", removed = "aaaaaaaa-0000-4000-8000-000000000012", added = "aaaaaaaa-0000-4000-8000-000000000013";
        string[] all = [kept, removed, added];
        using var project = new ConformanceProject();
        var copy = MachineScope.Scratch("SIL.Motif.MarkedScreen", Guid.NewGuid().ToString("N"));
        var afterCopy = copy + "-after";
        try
        {
            CopyDirectory(Path.GetDirectoryName(project.FwDataPath)!, copy);
            var baseline = Path.Combine(copy, Path.GetFileName(project.FwDataPath));
            var original = File.ReadAllText(baseline).Replace("&lt;AcceptUnspecifiedGraphemes&gt;false&lt;/AcceptUnspecifiedGraphemes&gt;",
                "&lt;GuessRoots&gt;false&lt;/GuessRoots&gt;");
            CopyDirectory(copy, afterCopy);
            var after = Path.Combine(afterCopy, Path.GetFileName(project.FwDataPath));
            File.WriteAllText(baseline, KeepEnvironmentsCompiled(WithEnvironments(original, all, [kept, removed]), all));
            File.WriteAllText(after, KeepEnvironmentsCompiled(WithEnvironments(original, all, [kept, added]), all));
            using var before = new FwDataProjectLoader().LoadScratchCopy(baseline);
            using var afterCache = new FwDataProjectLoader().LoadScratchCopy(after);
            var allomorph = Guid.Parse("dad4fed7-93cb-46f8-b428-ef50ea86b4cf");
            OperationEnvelope Op(string kind, string environment) => new(CanonicalId.Mint("op/"), kind,
                target: CanonicalId.FromGuid(allomorph), after: JsonSerializer.SerializeToElement(new { member = CanonicalId.FromGuid(Guid.Parse(environment)).Value }));
            var marks = AffectedMarks.Compute([Op("grammar/moStemAllomorph/removeRefPhoneEnv", removed), Op("grammar/moStemAllomorph/addRefPhoneEnv", added)],
                before, afterCache);

            var name = marks.Queries.Single().Name;
            Assert.EndsWith("/environments", name, StringComparison.Ordinal);
            Assert.All(marks.Operations, op => Assert.Equal(OperationDisposition.Marked, op.Disposition));
            using var invoker = new PanGlossInvoker(PanGlossExecutableLocator());
            var answered = new MarkedScreenSource(invoker).Screen(new MarkedScreenInput(baseline, after, marks, ["k", "xk", "zzz"], null), _ => { }, default);

            Assert.Null(answered.WholeCorpusReason);
            Assert.Empty(answered.Fallbacks);
            Assert.Equal("maybe", answered.Words.Single(word => word.Form == "k").Verdict);
            Assert.Equal([name], answered.Words.Single(word => word.Form == "k").Objects);
            Assert.Equal("no", answered.Words.Single(word => word.Form == "zzz").Verdict);
            var set = AffectedSet.Compute(AffectedSet.Universe(["k", "xk", "zzz"], []), marks, answered);
            Assert.Equal("maybe", answered.Words.Single(word => word.Form == "xk").Verdict);
            Assert.All(set.Operations, operation => Assert.Equal(2, operation.Words));
        }
        finally
        {
            Directory.Delete(copy, recursive: true);
            if (Directory.Exists(afterCopy)) Directory.Delete(afterCopy, recursive: true);
        }
    }

    [RealParserFact]
    public void TheRealScreenPutsTheWordOfAnExceptionFeatureEditInTheSet()
    {
        const string feature = "aaaaaaaa-0000-4000-8000-000000000011", msaId = "d71a9c35-5dd1-4659-997a-b3ad043e06f2";
        using var project = new ConformanceProject();
        var copy = MachineScope.Scratch("SIL.Motif.MarkedScreen", Guid.NewGuid().ToString("N"));
        var afterCopy = copy + "-after";
        try
        {
            CopyDirectory(Path.GetDirectoryName(project.FwDataPath)!, copy);
            var baseline = Path.Combine(copy, Path.GetFileName(project.FwDataPath));
            var original = File.ReadAllText(baseline).Replace("&lt;AcceptUnspecifiedGraphemes&gt;false&lt;/AcceptUnspecifiedGraphemes&gt;",
                "&lt;GuessRoots&gt;false&lt;/GuessRoots&gt;");
            string WithFeature(bool held)
            {
                var list = ReplaceFirst(original, "<ListVersion val=\"00000000-0000-0000-0000-000000000000\" />\n<PreventChoiceAboveLevel",
                    $"<ListVersion val=\"00000000-0000-0000-0000-000000000000\" />\n<Possibilities>\n<objsur guid=\"{feature}\" t=\"o\" />\n</Possibilities>\n<PreventChoiceAboveLevel");
                var withItem = ReplaceFirst(list, "<rt class=\"LexEntryType\"",
                    $"<rt class=\"CmPossibility\" guid=\"{feature}\" ownerguid=\"0c7bdc31-6b40-40c0-ae02-aadda35ad949\">\n<Name>\n<AUni ws=\"en\">Exc</AUni>\n</Name>\n</rt>\n<rt class=\"LexEntryType\"");
                return held ? ReplaceFirst(withItem, "<objsur guid=\"04c35e90-4538-4f94-921a-ee3e458910ac\" t=\"r\" />\n</PartOfSpeech>\n</rt>\n<rt class=\"MoMorphType\"",
                    $"<objsur guid=\"04c35e90-4538-4f94-921a-ee3e458910ac\" t=\"r\" />\n</PartOfSpeech>\n<ProdRestrict>\n<objsur guid=\"{feature}\" t=\"r\" />\n</ProdRestrict>\n</rt>\n<rt class=\"MoMorphType\"") : withItem;
            }
            CopyDirectory(copy, afterCopy);
            var after = Path.Combine(afterCopy, Path.GetFileName(project.FwDataPath));
            File.WriteAllText(baseline, WithFeature(held: true));
            File.WriteAllText(after, WithFeature(held: false));
            using var before = new FwDataProjectLoader().LoadScratchCopy(baseline);
            using var afterCache = new FwDataProjectLoader().LoadScratchCopy(after);
            var marks = AffectedMarks.Compute([new OperationEnvelope(CanonicalId.Mint("op/"), "grammar/moStemMsa/removeRefProdRestrict",
                target: CanonicalId.FromGuid(Guid.Parse(msaId)), after: JsonSerializer.SerializeToElement(new { member = CanonicalId.FromGuid(Guid.Parse(feature)).Value }))],
                before, afterCache);

            Assert.Contains(marks.Queries.Single().Before, item => item.Kind == "feature" && item.Id == feature);
            using var invoker = new PanGlossInvoker(PanGlossExecutableLocator());
            var answered = new MarkedScreenSource(invoker).Screen(new MarkedScreenInput(baseline, after, marks, ["k", "xk", "zzz"], null), _ => { }, default);

            Assert.Null(answered.WholeCorpusReason);
            Assert.Empty(answered.Fallbacks);
            Assert.Equal("maybe", answered.Words.Single(word => word.Form == "k").Verdict);
            Assert.Equal("no", answered.Words.Single(word => word.Form == "zzz").Verdict);
            var set = AffectedSet.Compute(AffectedSet.Universe(["k", "xk", "zzz"], []), marks, answered);
            Assert.Contains("k", set.Rows.Select(row => row.Form));
            Assert.DoesNotContain("zzz", set.Rows.Select(row => row.Form));
        }
        finally
        {
            Directory.Delete(copy, recursive: true);
            if (Directory.Exists(afterCopy)) Directory.Delete(afterCopy, recursive: true);
        }
    }

    [RealParserFact]
    public void TheRealScreenAnswersTemplateEditsWithoutRefusal()
    {
        var (nounId, verbId, otherId, slotId, templateId) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        using var before = SeedMarkedScreenGrammar(nounId, verbId, otherId, slotId, templateId, disabled: true, optional: false, moveNounUnderOther: false);
        using var after = SeedMarkedScreenGrammar(nounId, verbId, otherId, slotId, templateId, disabled: false, optional: false, moveNounUnderOther: false);
        var marks = AffectedMarks.Compute([new OperationEnvelope(CanonicalId.Mint("op/"), "grammar/moInflAffixTemplate/clearDisabled",
            target: CanonicalId.FromGuid(templateId), after: JsonSerializer.SerializeToElement(new { }))], before, after);

        Assert.Contains(marks.Queries.Single().Before, item => item == new MarkedObject("template", templateId.ToString("D"), true));
        Assert.Contains(marks.Queries.Single().After, item => item == new MarkedObject("template", templateId.ToString("D"), true));
        using var invoker = new PanGlossInvoker(PanGlossExecutableLocator());
        var answered = new MarkedScreenSource(invoker).Screen(
            new MarkedScreenInput(before.ProjectId.Path, after.ProjectId.Path, marks, ["bago", "pabago", "go", "zzz"], null), _ => { }, default);

        Assert.Null(answered.WholeCorpusReason);
        Assert.Empty(answered.Fallbacks);
        Assert.Equal("maybe", answered.Words.Single(word => word.Form == "bago").Verdict);
        Assert.Equal("maybe", answered.Words.Single(word => word.Form == "pabago").Verdict);
        Assert.Equal("no", answered.Words.Single(word => word.Form == "go").Verdict);
        Assert.Equal("no", answered.Words.Single(word => word.Form == "zzz").Verdict);
    }

    [RealParserFact]
    public void TheRealScreenAnswersSlotEditsWithoutRefusal()
    {
        var (nounId, verbId, otherId, slotId, templateId) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        using var before = SeedMarkedScreenGrammar(nounId, verbId, otherId, slotId, templateId, disabled: false, optional: false, moveNounUnderOther: false);
        using var after = SeedMarkedScreenGrammar(nounId, verbId, otherId, slotId, templateId, disabled: false, optional: true, moveNounUnderOther: false);
        var marks = AffectedMarks.Compute([new OperationEnvelope(CanonicalId.Mint("op/"), "grammar/moInflAffixSlot/setOptional",
            target: CanonicalId.FromGuid(slotId), after: JsonSerializer.SerializeToElement(new { value = true }))], before, after);

        Assert.Contains(marks.Queries.Single().Before, item => item == new MarkedObject("slot", slotId.ToString("D"), true));
        Assert.Contains(marks.Queries.Single().After, item => item == new MarkedObject("slot", slotId.ToString("D"), true));
        using var invoker = new PanGlossInvoker(PanGlossExecutableLocator());
        var answered = new MarkedScreenSource(invoker).Screen(
            new MarkedScreenInput(before.ProjectId.Path, after.ProjectId.Path, marks, ["bago", "pabago", "go", "zzz"], null), _ => { }, default);

        Assert.Null(answered.WholeCorpusReason);
        Assert.Empty(answered.Fallbacks);
        Assert.Equal("maybe", answered.Words.Single(word => word.Form == "bago").Verdict);
        Assert.Equal("maybe", answered.Words.Single(word => word.Form == "pabago").Verdict);
        Assert.Equal("no", answered.Words.Single(word => word.Form == "go").Verdict);
        Assert.Equal("no", answered.Words.Single(word => word.Form == "zzz").Verdict);
    }

    [RealParserFact]
    public void TheRealScreenAnswersCategoryEditsWithoutRefusal()
    {
        var (nounId, verbId, otherId, slotId, templateId) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        using var before = SeedMarkedScreenGrammar(nounId, verbId, otherId, slotId, templateId, disabled: false, optional: true, moveNounUnderOther: false);
        using var after = SeedMarkedScreenGrammar(nounId, verbId, otherId, slotId, templateId, disabled: false, optional: true, moveNounUnderOther: true);
        var listId = CanonicalId.FromGuid(before.LangProject.PartsOfSpeechOA.Guid).Value;
        var marks = AffectedMarks.Compute([new OperationEnvelope(CanonicalId.Mint("op/"), "grammar/partOfSpeech/moveToOwner",
            target: CanonicalId.FromGuid(nounId),
            after: JsonSerializer.SerializeToElement(new { fromOwner = listId, fromIsList = true, toOwner = CanonicalId.FromGuid(otherId).Value, toIsList = false }))],
            before, after);

        Assert.Contains(marks.Queries.Single().Before, item => item == new MarkedObject("category", nounId.ToString("D"), false));
        Assert.Contains(marks.Queries.Single().After, item => item == new MarkedObject("category", nounId.ToString("D"), false));
        using var invoker = new PanGlossInvoker(PanGlossExecutableLocator());
        var answered = new MarkedScreenSource(invoker).Screen(
            new MarkedScreenInput(before.ProjectId.Path, after.ProjectId.Path, marks, ["bago", "pabago", "go", "zzz"], null), _ => { }, default);

        Assert.Null(answered.WholeCorpusReason);
        Assert.Empty(answered.Fallbacks);
        Assert.Equal("maybe", answered.Words.Single(word => word.Form == "bago").Verdict);
        Assert.Equal("maybe", answered.Words.Single(word => word.Form == "pabago").Verdict);
        Assert.Equal("no", answered.Words.Single(word => word.Form == "go").Verdict);
        Assert.Equal("no", answered.Words.Single(word => word.Form == "zzz").Verdict);
    }

    [RealParserFact]
    public void TheRealScreenReturnsAbsentWithoutRefusalForUncompiledSlotAndTemplate()
    {
        var (nounId, verbId, otherId, loadedSlotId, abstractSlotId, templateOnlySlotId, activeTemplateId, abstractTemplateId) = (
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        using var cache = pristine.NewScratch();
        RealParserProject.PrepareForParsing(cache, "p", "a", "b", "g", "o");
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var posFactory = services.GetInstance<IPartOfSpeechFactory>();
            var noun = posFactory.Create(nounId);
            var verb = posFactory.Create(verbId);
            var other = posFactory.Create(otherId);
            noun.Name.set_String(cache.DefaultAnalWs, "Noun");
            verb.Name.set_String(cache.DefaultAnalWs, "Verb");
            other.Name.set_String(cache.DefaultAnalWs, "Other");
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(noun);
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(verb);
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(other);

            var slotFactory = services.GetInstance<IMoInflAffixSlotFactory>();
            var loadedSlot = slotFactory.Create(loadedSlotId);
            var abstractSlot = slotFactory.Create(abstractSlotId);
            var templateOnlySlot = slotFactory.Create(templateOnlySlotId);
            noun.AffixSlotsOC.Add(loadedSlot);
            noun.AffixSlotsOC.Add(abstractSlot);
            noun.AffixSlotsOC.Add(templateOnlySlot);

            var templateFactory = services.GetInstance<IMoInflAffixTemplateFactory>();
            var activeTemplate = templateFactory.Create(activeTemplateId);
            noun.AffixTemplatesOS.Add(activeTemplate);
            activeTemplate.Final = true;
            activeTemplate.PrefixSlotsRS.Add(loadedSlot);
            activeTemplate.PrefixSlotsRS.Add(abstractSlot);

            var abstractTemplate = templateFactory.Create(abstractTemplateId);
            noun.AffixTemplatesOS.Add(abstractTemplate);
            abstractTemplate.PrefixSlotsRS.Add(templateOnlySlot);

            var types = services.GetInstance<IMoMorphTypeRepository>();
            var prefix = services.GetInstance<ILexEntryFactory>().Create(types.GetObject(MoMorphTypeTags.kguidMorphPrefix),
                TsStringUtils.MakeString("pa", cache.DefaultVernWs), "prefix", SandboxGenericMSA.Create(MsaType.kInfl, noun));
            ((IMoInflAffMsa)prefix.MorphoSyntaxAnalysesOC.Single()).SlotsRC.Add(loadedSlot);

            var abstractEntry = services.GetInstance<ILexEntryFactory>().Create();
            var abstractForm = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            abstractEntry.LexemeFormOA = abstractForm;
            abstractForm.MorphTypeRA = types.GetObject(MoMorphTypeTags.kguidMorphPrefix);
            abstractForm.IsAbstract = true;
            var abstractMsa = services.GetInstance<IMoInflAffMsaFactory>().Create();
            abstractEntry.MorphoSyntaxAnalysesOC.Add(abstractMsa);
            abstractMsa.PartOfSpeechRA = noun;
            abstractMsa.SlotsRC.Add(abstractSlot);
            abstractMsa.SlotsRC.Add(templateOnlySlot);

            services.GetInstance<ILexEntryFactory>().Create(types.GetObject(MoMorphTypeTags.kguidMorphStem),
                TsStringUtils.MakeString("bago", cache.DefaultVernWs), "stem", SandboxGenericMSA.Create(MsaType.kStem, noun));
            services.GetInstance<ILexEntryFactory>().Create(types.GetObject(MoMorphTypeTags.kguidMorphStem),
                TsStringUtils.MakeString("go", cache.DefaultVernWs), "verb", SandboxGenericMSA.Create(MsaType.kStem, verb));
        });
        new FwDataProjectLoader().SavePrivate(cache);

        var marks = AffectedMarks.Compute([
            new OperationEnvelope(CanonicalId.Mint("op/"), "grammar/moInflAffixSlot/setOptional",
                target: CanonicalId.FromGuid(abstractSlotId), after: JsonSerializer.SerializeToElement(new { value = true })),
            new OperationEnvelope(CanonicalId.Mint("op/"), "grammar/moInflAffixTemplate/setFinal",
                target: CanonicalId.FromGuid(abstractTemplateId), after: JsonSerializer.SerializeToElement(new { value = true })),
        ], cache, cache);

        Assert.Equal([new MarkedObject("slot", abstractSlotId.ToString("D"), true)], marks.Operations[0].Query!.Before);
        Assert.Equal([new MarkedObject("template", abstractTemplateId.ToString("D"), true)], marks.Operations[1].Query!.Before);
        using var invoker = new PanGlossInvoker(PanGlossExecutableLocator());
        var answered = new MarkedScreenSource(invoker).Screen(
            new MarkedScreenInput(cache.ProjectId.Path, cache.ProjectId.Path, marks, ["bago", "pabago", "go", "zzz"], null), _ => { }, default);

        Assert.Null(answered.WholeCorpusReason);
        Assert.Empty(answered.Fallbacks);
        Assert.All(answered.Words, word => Assert.Equal("no", word.Verdict));
    }

    [RealParserFact]
    public void TheRealScreenAnswersTemplateSlotAddRemoveAndInflTypeOnlySlotWithoutRefusal()
    {
        var (nounId, verbId, otherId, slotId, templateId) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (secondSlotId, inflTypeSlotId) = (Guid.NewGuid(), Guid.NewGuid());
        LcmCache SeedWithExtras(bool attachSecond)
        {
            var cache = SeedMarkedScreenGrammar(nounId, verbId, otherId, slotId, templateId,
                disabled: false, optional: true, moveNounUnderOther: false);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var services = cache.ServiceLocator;
                var noun = services.GetInstance<IPartOfSpeechRepository>().GetObject(nounId);
                var template = services.GetInstance<IMoInflAffixTemplateRepository>().GetObject(templateId);
                var slotFactory = services.GetInstance<IMoInflAffixSlotFactory>();
                var secondSlot = slotFactory.Create(secondSlotId);
                secondSlot.Optional = true;
                noun.AffixSlotsOC.Add(secondSlot);
                if (attachSecond) template.PrefixSlotsRS.Add(secondSlot);

                var types = services.GetInstance<IMoMorphTypeRepository>();
                var secondPrefix = services.GetInstance<ILexEntryFactory>().Create(types.GetObject(MoMorphTypeTags.kguidMorphPrefix),
                    TsStringUtils.MakeString("pa", cache.DefaultVernWs), "prefix2", SandboxGenericMSA.Create(MsaType.kInfl, noun));
                ((IMoInflAffMsa)secondPrefix.MorphoSyntaxAnalysesOC.Single()).SlotsRC.Add(secondSlot);

                var inflTypeSlot = slotFactory.Create(inflTypeSlotId);
                noun.AffixSlotsOC.Add(inflTypeSlot);
                template.PrefixSlotsRS.Add(inflTypeSlot);
                var inflType = services.GetInstance<ILexEntryInflTypeFactory>().Create();
                cache.LangProject.LexDbOA.VariantEntryTypesOA.PossibilitiesOS.Add(inflType);
                inflType.SlotsRC.Add(inflTypeSlot);
            });
            new FwDataProjectLoader().SavePrivate(cache);
            return cache;
        }

        using var before = SeedWithExtras(attachSecond: false);
        using var after = SeedWithExtras(attachSecond: true);
        var marks = AffectedMarks.Compute([
            new OperationEnvelope(CanonicalId.Mint("op/"), "grammar/moInflAffixTemplate/addRefPrefixSlots",
                target: CanonicalId.FromGuid(templateId), after: JsonSerializer.SerializeToElement(new { member = CanonicalId.FromGuid(secondSlotId).Value })),
            new OperationEnvelope(CanonicalId.Mint("op/"), "grammar/moInflAffixSlot/setOptional",
                target: CanonicalId.FromGuid(inflTypeSlotId), after: JsonSerializer.SerializeToElement(new { value = true })),
        ], before, after);

        Assert.All(marks.Operations, op =>
        {
            Assert.Equal([new MarkedObject("template", templateId.ToString("D"), true)], op.Query!.Before);
            Assert.Equal([new MarkedObject("template", templateId.ToString("D"), true)], op.Query!.After);
        });
        using var invoker = new PanGlossInvoker(PanGlossExecutableLocator());
        var answered = new MarkedScreenSource(invoker).Screen(
            new MarkedScreenInput(before.ProjectId.Path, after.ProjectId.Path, marks, ["bago", "pabago", "go", "zzz"], null), _ => { }, default);

        Assert.Null(answered.WholeCorpusReason);
        Assert.Empty(answered.Fallbacks);
        Assert.Equal("maybe", answered.Words.Single(word => word.Form == "bago").Verdict);
        Assert.Equal("maybe", answered.Words.Single(word => word.Form == "pabago").Verdict);
        Assert.Equal("no", answered.Words.Single(word => word.Form == "go").Verdict);
        Assert.Equal("no", answered.Words.Single(word => word.Form == "zzz").Verdict);
    }

    [RealParserFact]
    public void TheRealScreenWarmCacheDirReusesCompiledLayersWithIdenticalRows()
    {
        var (nounId, verbId, otherId, slotId, templateId) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        using var before = SeedMarkedScreenGrammar(nounId, verbId, otherId, slotId, templateId, disabled: false, optional: false, moveNounUnderOther: false);
        using var after = SeedMarkedScreenGrammar(nounId, verbId, otherId, slotId, templateId, disabled: false, optional: true, moveNounUnderOther: false);
        var marks = AffectedMarks.Compute([new OperationEnvelope(CanonicalId.Mint("op/"), "grammar/moInflAffixSlot/setOptional",
            target: CanonicalId.FromGuid(slotId), after: JsonSerializer.SerializeToElement(new { value = true }))], before, after);
        using var temp = TestTempDirectory.Create("motif-screen-warm-cache-");
        var cacheDir = temp.Combine("cache");
        var words = new[] { "bago", "pabago", "go", "zzz" };
        using var invoker = new PanGlossInvoker(PanGlossExecutableLocator());

        var cold = new MarkedScreenSource(invoker, cacheDir: cacheDir).Screen(
            new MarkedScreenInput(before.ProjectId.Path, after.ProjectId.Path, marks, words, null), _ => { }, default);
        Assert.Null(cold.WholeCorpusReason);
        Assert.Empty(cold.Fallbacks);
        Assert.True(Directory.Exists(cacheDir));
        Assert.NotEmpty(Directory.EnumerateFiles(cacheDir, "*", SearchOption.AllDirectories));

        var warm = new MarkedScreenSource(invoker, cacheDir: cacheDir).Screen(
            new MarkedScreenInput(before.ProjectId.Path, after.ProjectId.Path, marks, words, null), _ => { }, default);
        Assert.Null(warm.WholeCorpusReason);
        Assert.Empty(warm.Fallbacks);
        Assert.Equal(cold.Words.Select(w => (w.Form, w.Verdict, w.Objects)), warm.Words.Select(w => (w.Form, w.Verdict, w.Objects)));
    }

    private LcmCache SeedMarkedScreenGrammar(Guid nounId, Guid verbId, Guid otherId, Guid slotId, Guid templateId,
        bool disabled, bool optional, bool moveNounUnderOther)
    {
        var cache = pristine.NewScratch();
        RealParserProject.PrepareForParsing(cache, "p", "a", "b", "g", "o");
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var posFactory = services.GetInstance<IPartOfSpeechFactory>();
            var noun = posFactory.Create(nounId);
            var verb = posFactory.Create(verbId);
            var other = posFactory.Create(otherId);
            noun.Name.set_String(cache.DefaultAnalWs, "Noun");
            verb.Name.set_String(cache.DefaultAnalWs, "Verb");
            other.Name.set_String(cache.DefaultAnalWs, "Other");
            var list = cache.LangProject.PartsOfSpeechOA.PossibilitiesOS;
            list.Add(verb);
            list.Add(other);
            if (moveNounUnderOther) other.SubPossibilitiesOS.Add(noun);
            else list.Add(noun);

            var slot = services.GetInstance<IMoInflAffixSlotFactory>().Create(slotId);
            noun.AffixSlotsOC.Add(slot);
            slot.Name.set_String(cache.DefaultAnalWs, "S1");
            slot.Optional = optional;

            var template = services.GetInstance<IMoInflAffixTemplateFactory>().Create(templateId);
            noun.AffixTemplatesOS.Add(template);
            template.Name.set_String(cache.DefaultAnalWs, "T1");
            template.Disabled = disabled;
            template.Final = true;
            template.PrefixSlotsRS.Add(slot);

            var types = services.GetInstance<IMoMorphTypeRepository>();
            var prefix = services.GetInstance<ILexEntryFactory>().Create(types.GetObject(MoMorphTypeTags.kguidMorphPrefix),
                TsStringUtils.MakeString("pa", cache.DefaultVernWs), "prefix", SandboxGenericMSA.Create(MsaType.kInfl, noun));
            ((IMoInflAffMsa)prefix.MorphoSyntaxAnalysesOC.Single()).SlotsRC.Add(slot);
            services.GetInstance<ILexEntryFactory>().Create(types.GetObject(MoMorphTypeTags.kguidMorphStem),
                TsStringUtils.MakeString("bago", cache.DefaultVernWs), "stem", SandboxGenericMSA.Create(MsaType.kStem, noun));
            services.GetInstance<ILexEntryFactory>().Create(types.GetObject(MoMorphTypeTags.kguidMorphStem),
                TsStringUtils.MakeString("go", cache.DefaultVernWs), "verb", SandboxGenericMSA.Create(MsaType.kStem, verb));
        });
        new FwDataProjectLoader().SavePrivate(cache);
        return cache;
    }

    // Environments under the phonological data; the allomorph k lists those in phoneEnv.
    private static string WithEnvironments(string fwdata, string used, string unused) => WithEnvironments(fwdata, [used, unused], [used]);

    private static string WithEnvironments(string fwdata, string[] environments, string[] phoneEnv)
    {
        static string Environment(string id) => $"<rt class=\"PhEnvironment\" guid=\"{id}\" ownerguid=\"1f637ce9-c00a-42ea-8575-e047ae3d40e2\">\n" +
            "<StringRepresentation>\n<Str>\n<Run ws=\"en\">/ _</Run>\n</Str>\n</StringRepresentation>\n</rt>\n";
        var list = string.Concat(environments.Select(id => $"<objsur guid=\"{id}\" t=\"o\" />\n"));
        var phonData = ReplaceFirst(fwdata, "<PhonRuleFeats>", $"<Environments>\n{list}</Environments>\n<PhonRuleFeats>");
        var withObjects = ReplaceFirst(phonData, "<rt class=\"LexEntryType\"", string.Concat(environments.Select(Environment)) + "<rt class=\"LexEntryType\"");
        var refs = string.Concat(phoneEnv.Select(id => $"<objsur guid=\"{id}\" t=\"r\" />\n"));
        return ReplaceFirst(withObjects, "<IsAbstract val=\"False\" />\n<MorphType>\n<objsur guid=\"d7f713e8-e8cf-11d3-9764-00c04f186933\" t=\"r\" />\n</MorphType>\n</rt>\n<rt class=\"LexSense\" guid=\"db2caacc",
            $"<IsAbstract val=\"False\" />\n<MorphType>\n<objsur guid=\"d7f713e8-e8cf-11d3-9764-00c04f186933\" t=\"r\" />\n</MorphType>\n<PhoneEnv>\n{refs}</PhoneEnv>\n</rt>\n<rt class=\"LexSense\" guid=\"db2caacc");
    }

    [RealParserFact]
    public void TheRealScreenSelectsAWordThatParsedOnlyThroughARetiredTemplate()
    {
        using var cache = pristine.NewScratch();
        RealParserProject.PrepareForParsing(cache, "t", "u", "b", "a", "n", "o");
        var ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        var vern = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        Proposal Apply(IReadOnlyList<OperationEnvelope> operations)
        {
            var proposal = new Proposal(new Dictionary<string, string> { ["lists"] = "1.0", ["lexical"] = "1.0", ["grammar"] = "1.0" },
                CanonicalId.Mint(), null, operations);
            ProposalApplier.Apply(cache, proposal, ScratchDryRun.Of(cache, proposal).Anchor, "screen", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
            return proposal;
        }
        CanonicalId Created(IReadOnlyList<OperationEnvelope> operations, string kind) =>
            Apply(operations).Operations.Single(operation => operation.Kind == kind).EntityId!.Value;
        CanonicalId Category(string name) => Created(AuthorPartOfSpeechComposer.Build(cache,
            new AuthorPartOfSpeechIntent(name, ws, name[..1])), CmPossibilityListPossibilitiesOperationKinds.Create);
        void Entry(string form, Guid morphType, LexicalEntryMsa msa) => Apply(AuthorLexicalEntryComposer.Build(cache,
            new AuthorLexicalEntryIntent(form, vern, CanonicalId.FromGuid(morphType), form, ws, msa)));
        var verb = Category("Verb");
        var noun = Category("Noun");
        var slot = Created(AuthorAffixSlotComposer.Build(cache, new AuthorAffixSlotIntent(verb, "PAST", ws, false)),
            PartOfSpeechAffixSlotsOperationKinds.Create);
        var template = Created(AuthorAffixTemplateComposer.Build(cache,
            new AuthorAffixTemplateIntent(verb, "T", ws, [], [slot], true)), PartOfSpeechAffixTemplatesOperationKinds.Create);
        Entry("tub", MoMorphTypeTags.kguidMorphStem, new LexicalEntryMsa(LexicalEntryMsaKind.Stem, verb));
        Entry("ban", MoMorphTypeTags.kguidMorphStem, new LexicalEntryMsa(LexicalEntryMsaKind.Stem, noun));
        Entry("o", MoMorphTypeTags.kguidMorphSuffix, new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, verb, Slots: [slot]));
        new FwDataProjectLoader().SavePrivate(cache);

        var root = MachineScope.Scratch("SIL.Motif.MarkedScreen", Guid.NewGuid().ToString("N"));
        var beforeCopy = root + "-before";
        try
        {
            CopyDirectory(Path.GetDirectoryName(cache.ProjectId.Path)!, beforeCopy);
            var baseline = Path.Combine(beforeCopy, Path.GetFileName(cache.ProjectId.Path));
            var retire = RetireAffixTemplateComposer.Build(cache, new RetireAffixTemplateIntent(template));
            Apply(retire);
            new FwDataProjectLoader().SavePrivate(cache);
            var after = cache.ProjectId.Path;
            using var before = new FwDataProjectLoader().LoadScratchCopy(baseline);
            var marks = AffectedMarks.Compute(retire, before, cache);

            using var invoker = new PanGlossInvoker(PanGlossExecutableLocator());
            string[] words = ["tubo", "ban"];
            var answered = new MarkedScreenSource(invoker).Screen(new MarkedScreenInput(baseline, after, marks, words, null), _ => { }, default);

            Assert.Null(answered.WholeCorpusReason);
            Assert.Empty(answered.Fallbacks);
            Assert.Equal("maybe", answered.Words.Single(word => word.Form == "tubo").Verdict);
            Assert.Equal("no", answered.Words.Single(word => word.Form == "ban").Verdict);
            Assert.NotEmpty(Analyses(invoker, baseline, "tubo"));
            Assert.Empty(Analyses(invoker, after, "tubo"));
        }
        finally
        {
            if (Directory.Exists(beforeCopy)) Directory.Delete(beforeCopy, recursive: true);
        }
    }

    [RealParserFact]
    public void EveryWordANewConditionedEntryVariantOrAffixChangesIsInTheSetAndTheEnvironmentsOtherUsersAreNot()
    {
        using var cache = pristine.NewScratch();
        RealParserProject.PrepareForParsing(cache, "t", "u", "b", "a", "n", "o", "k", "i", "d", "m");
        var ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        var vern = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        Proposal Apply(IReadOnlyList<OperationEnvelope> operations)
        {
            var proposal = new Proposal(new Dictionary<string, string> { ["lists"] = "1.0", ["lexical"] = "1.0", ["grammar"] = "1.0" },
                CanonicalId.Mint(), null, operations);
            ProposalApplier.Apply(cache, proposal, ScratchDryRun.Of(cache, proposal).Anchor, "screen", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
            return proposal;
        }
        CanonicalId Created(IReadOnlyList<OperationEnvelope> operations, string kind) =>
            Apply(operations).Operations.First(operation => operation.Kind == kind).EntityId!.Value;
        var verb = Created(AuthorPartOfSpeechComposer.Build(cache, new AuthorPartOfSpeechIntent("Verb", ws, "V")),
            CmPossibilityListPossibilitiesOperationKinds.Create);
        var slot = Created(AuthorAffixSlotComposer.Build(cache, new AuthorAffixSlotIntent(verb, "PAST", ws, true)),
            PartOfSpeechAffixSlotsOperationKinds.Create);
        Apply(AuthorAffixTemplateComposer.Build(cache, new AuthorAffixTemplateIntent(verb, "T", ws, [], [slot], true)));
        var beforeO = Guid.NewGuid();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var environment = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create(beforeO);
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
            environment.StringRepresentation = TsStringUtils.MakeString("/ _ o", cache.DefaultVernWs);
        });
        IReadOnlyList<CanonicalId> conditioned = [CanonicalId.FromGuid(beforeO)];
        IReadOnlyList<OperationEnvelope> Entry(string form, Guid morphType, LexicalEntryMsa msa, IReadOnlyList<CanonicalId>? environments = null) =>
            AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(form, vern, CanonicalId.FromGuid(morphType), form, ws, msa,
                Environments: environments));
        var stem = new LexicalEntryMsa(LexicalEntryMsaKind.Stem, verb);
        var main = Apply(Entry("tub", MoMorphTypeTags.kguidMorphStem, stem))
            .Operations.Single(operation => operation.Kind == LexDbEntriesOperationKinds.Create).EntityId!.Value;
        // The other user of the environment, which no change here touches.
        Apply(Entry("kinkin", MoMorphTypeTags.kguidMorphStem, stem, conditioned));
        Apply(Entry("o", MoMorphTypeTags.kguidMorphSuffix, new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, verb, Slots: [slot])));
        var afterN = Guid.NewGuid();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var environment = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create(afterN);
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
            environment.StringRepresentation = TsStringUtils.MakeString("/ n _", cache.DefaultVernWs);
        });
        IReadOnlyList<CanonicalId> followsN = [CanonicalId.FromGuid(afterN)];
        var inflectional = new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, verb, Slots: [slot]);
        Apply(Entry("don", MoMorphTypeTags.kguidMorphStem, stem));
        // The other user of the second environment, on an affix.
        Apply(Entry("u", MoMorphTypeTags.kguidMorphSuffix, inflectional, followsN));
        new FwDataProjectLoader().SavePrivate(cache);

        var beforeCopy = MachineScope.Scratch("SIL.Motif.MarkedScreen", Guid.NewGuid().ToString("N"));
        try
        {
            CopyDirectory(Path.GetDirectoryName(cache.ProjectId.Path)!, beforeCopy);
            var baseline = Path.Combine(beforeCopy, Path.GetFileName(cache.ProjectId.Path));
            var operations = new List<OperationEnvelope>();
            var added = Apply(Entry("ban", MoMorphTypeTags.kguidMorphStem, stem, conditioned));
            operations.AddRange(added.Operations);
            var newEntry = added.Operations.Single(operation => operation.Kind == LexDbEntriesOperationKinds.Create).EntityId!.Value;
            operations.AddRange(Apply(AuthorAlternateFormComposer.Build(cache, new AuthorAlternateFormIntent(newEntry, "bam", vern,
                CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem), conditioned))).Operations);
            var variantType = CanonicalId.FromGuid(cache.LangProject.LexDbOA.VariantEntryTypesOA.PossibilitiesOS
                .First(type => type is not ILexEntryInflType).Guid);
            operations.AddRange(Apply(AuthorVariantEntryComposer.Build(cache, new AuthorVariantEntryIntent(main, variantType, "dub", vern,
                CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem), conditioned))).Operations);
            operations.AddRange(Apply(Entry("a", MoMorphTypeTags.kguidMorphSuffix,
                new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, verb, Slots: [slot]))).Operations);
            operations.AddRange(Apply(Entry("i", MoMorphTypeTags.kguidMorphSuffix, inflectional, followsN)).Operations);
            new FwDataProjectLoader().SavePrivate(cache);
            var after = cache.ProjectId.Path;
            using var before = new FwDataProjectLoader().LoadScratchCopy(baseline);
            var marks = AffectedMarks.Compute(operations, before, cache);

            using var invoker = new PanGlossInvoker(PanGlossExecutableLocator());
            string[] words = ["tub", "tubo", "tuba", "kinkin", "kinkino", "kinkina", "ban", "bano", "bam", "bamo", "dub", "dubo", "duba", "nab",
                "don", "donu", "doni", "tubi"];
            var answered = new MarkedScreenSource(invoker).Screen(new MarkedScreenInput(baseline, after, marks, words, null), _ => { }, default);
            var set = AffectedSet.Compute(AffectedSet.Universe(words, []), marks, answered).Rows.Select(row => row.Form).ToHashSet();

            string Readings(string path, string word) =>
                string.Join("\n", Analyses(invoker, path, word).Select(analysis => JsonSerializer.Serialize(analysis)).Order(StringComparer.Ordinal));
            var changed = words.Where(word => Readings(baseline, word) != Readings(after, word)).ToArray();
            Assert.Null(answered.WholeCorpusReason);
            Assert.Empty(answered.Fallbacks);
            Assert.Superset(new HashSet<string> { "bano", "bamo", "dubo", "tuba", "doni" }, changed.ToHashSet());
            Assert.Subset(set, changed.ToHashSet());
            // Words of the two environments' other users, which keep their readings.
            Assert.Empty(set.Intersect(["kinkino", "donu"]));
        }
        finally
        {
            if (Directory.Exists(beforeCopy)) Directory.Delete(beforeCopy, recursive: true);
        }
    }

    [RealParserFact]
    public void EveryWordAnEnvironmentRewriteChangesIsInTheSetAndTheClassesOtherUsersAreNot()
    {
        using var cache = pristine.NewScratch();
        RealParserProject.PrepareForParsing(cache, "t", "a", "o", "i", "u", "n");
        var ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        var vern = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        IReadOnlyList<OperationEnvelope> Apply(IReadOnlyList<OperationEnvelope> operations)
        {
            var proposal = new Proposal(new Dictionary<string, string> { ["lists"] = "1.0", ["lexical"] = "1.0", ["grammar"] = "1.0" },
                CanonicalId.Mint(), null, operations);
            ProposalApplier.Apply(cache, proposal, ScratchDryRun.Of(cache, proposal).Anchor, "screen", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
            return operations;
        }
        CanonicalId Created(IReadOnlyList<OperationEnvelope> operations, string kind) =>
            Apply(operations).First(operation => operation.Kind == kind).EntityId!.Value;
        CanonicalId Phoneme(string letter) => CanonicalId.FromGuid(cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC
            .First(phoneme => phoneme.Name.get_String(cache.DefaultVernWs).Text == letter).Guid);
        CanonicalId Class(string abbreviation, string letter) => Created(AuthorNaturalClassComposer.Build(cache,
            new AuthorNaturalClassIntent(abbreviation, abbreviation, [Phoneme(letter)])), PhPhonDataNaturalClassesOperationKinds.Create);
        var vowel = Class("V", "a");
        var nasal = Class("N", "n");
        CanonicalId Environment(string name, CanonicalId naturalClass) => Created(AuthorEnvironmentComposer.Build(cache,
            new AuthorEnvironmentIntent(name, [new EnvironmentContext(NaturalClass: naturalClass)], [])), PhPhonDataEnvironmentsOperationKinds.Create);
        var rewritten = Environment("rewritten", vowel);
        var untouched = Environment("untouched", vowel);
        var verb = Created(AuthorPartOfSpeechComposer.Build(cache, new AuthorPartOfSpeechIntent("Verb", ws, "V")),
            CmPossibilityListPossibilitiesOperationKinds.Create);
        var slot = Created(AuthorAffixSlotComposer.Build(cache, new AuthorAffixSlotIntent(verb, "PAST", ws, true)),
            PartOfSpeechAffixSlotsOperationKinds.Create);
        Apply(AuthorAffixTemplateComposer.Build(cache, new AuthorAffixTemplateIntent(verb, "T", ws, [], [slot], true)));
        void Entry(string form, Guid morphType, LexicalEntryMsa msa, params CanonicalId[] environments) =>
            Apply(AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(form, vern, CanonicalId.FromGuid(morphType), form, ws,
                msa, Environments: environments.Length == 0 ? null : environments)));
        var stem = new LexicalEntryMsa(LexicalEntryMsaKind.Stem, verb);
        var suffix = new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, verb, Slots: [slot]);
        Entry("ta", MoMorphTypeTags.kguidMorphStem, stem);
        Entry("tan", MoMorphTypeTags.kguidMorphStem, stem);
        Entry("i", MoMorphTypeTags.kguidMorphSuffix, suffix, rewritten);
        // The other user of the vowel class, which no change here touches.
        Entry("u", MoMorphTypeTags.kguidMorphSuffix, suffix, untouched);
        new FwDataProjectLoader().SavePrivate(cache);

        var beforeCopy = MachineScope.Scratch("SIL.Motif.MarkedScreen", Guid.NewGuid().ToString("N"));
        try
        {
            CopyDirectory(Path.GetDirectoryName(cache.ProjectId.Path)!, beforeCopy);
            var baseline = Path.Combine(beforeCopy, Path.GetFileName(cache.ProjectId.Path));
            var environment = cache.ServiceLocator.GetInstance<IPhEnvironmentRepository>().GetObject(rewritten.ToGuid());
            var operations = Apply(EditEnvironmentComposer.Build(cache, new EditEnvironmentIntent(rewritten,
                environment.StringRepresentation.Text, [new EnvironmentContext(NaturalClass: nasal)], [])));
            new FwDataProjectLoader().SavePrivate(cache);
            var after = cache.ProjectId.Path;
            using var before = new FwDataProjectLoader().LoadScratchCopy(baseline);
            var marks = AffectedMarks.Compute(operations, before, cache);

            using var invoker = new PanGlossInvoker(PanGlossExecutableLocator());
            string[] words = ["ta", "tan", "tai", "tani", "tau", "tanu"];
            var answered = new MarkedScreenSource(invoker).Screen(new MarkedScreenInput(baseline, after, marks, words, null), _ => { }, default);
            var set = AffectedSet.Compute(AffectedSet.Universe(words, []), marks, answered).Rows.Select(row => row.Form).ToHashSet();

            string Readings(string path, string word) =>
                string.Join("\n", Analyses(invoker, path, word).Select(analysis => JsonSerializer.Serialize(analysis)).Order(StringComparer.Ordinal));
            var changed = words.Where(word => Readings(baseline, word) != Readings(after, word)).ToArray();
            Assert.Null(answered.WholeCorpusReason);
            Assert.Equal(["tai", "tani"], changed);
            Assert.Subset(set, changed.ToHashSet());
            Assert.Empty(set.Intersect(["tau", "tanu"]));
        }
        finally
        {
            if (Directory.Exists(beforeCopy)) Directory.Delete(beforeCopy, recursive: true);
        }
    }

    [RealParserFact]
    public void EveryWordARuleContextMovedToAnotherClassChangesIsInTheSetOfTheRuleAlone()
    {
        using var cache = pristine.NewScratch();
        RealParserProject.PrepareForParsing(cache, "t", "a", "o", "i", "u", "n");
        var ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        var vern = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        IReadOnlyList<OperationEnvelope> Apply(IReadOnlyList<OperationEnvelope> operations)
        {
            var proposal = new Proposal(new Dictionary<string, string> { ["lists"] = "1.0", ["lexical"] = "1.0", ["grammar"] = "1.0" },
                CanonicalId.Mint(), null, operations);
            ProposalApplier.Apply(cache, proposal, ScratchDryRun.Of(cache, proposal).Anchor, "screen", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
            return operations;
        }
        CanonicalId Created(IReadOnlyList<OperationEnvelope> operations, string kind) =>
            Apply(operations).First(operation => operation.Kind == kind).EntityId!.Value;
        CanonicalId Phoneme(string letter) => CanonicalId.FromGuid(cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC
            .First(phoneme => phoneme.Name.get_String(cache.DefaultVernWs).Text == letter).Guid);
        CanonicalId Class(string abbreviation, string letter) => Created(AuthorNaturalClassComposer.Build(cache,
            new AuthorNaturalClassIntent(abbreviation, abbreviation, [Phoneme(letter)])), PhPhonDataNaturalClassesOperationKinds.Create);
        var first = Class("A", "a");
        var second = Class("I", "i");
        Apply(AuthorPhonologicalRuleComposer.Build(cache, new AuthorPhonologicalRuleIntent("t after A",
            PhonologicalRuleDirection.LeftToRightIterative, [new PhonologicalRuleItem(Phoneme("t"))],
            [new PhonologicalRuleItem(Phoneme("n"))], [new EnvironmentContext(NaturalClass: first)], [])));
        var verb = Created(AuthorPartOfSpeechComposer.Build(cache, new AuthorPartOfSpeechIntent("Verb", ws, "V")),
            CmPossibilityListPossibilitiesOperationKinds.Create);
        foreach (var form in new[] { "at", "it", "ta" })
            Apply(AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(form, vern,
                CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem), form, ws, new LexicalEntryMsa(LexicalEntryMsaKind.Stem, verb))));
        new FwDataProjectLoader().SavePrivate(cache);

        var beforeCopy = MachineScope.Scratch("SIL.Motif.MarkedScreen", Guid.NewGuid().ToString("N"));
        try
        {
            CopyDirectory(Path.GetDirectoryName(cache.ProjectId.Path)!, beforeCopy);
            var baseline = Path.Combine(beforeCopy, Path.GetFileName(cache.ProjectId.Path));
            var rule = (IPhRegularRule)cache.LangProject.PhonologicalDataOA.PhonRulesOS.Single();
            var context = rule.RightHandSidesOS[0].LeftContextOA;
            var operations = Apply([new OperationEnvelope(CanonicalId.Mint(),
                PhSimpleContextNCFeatureStructureOperationKinds.SetFeatureStructure,
                target: CanonicalId.FromGuid(context.Guid),
                after: JsonSerializer.SerializeToElement(new { @ref = second.Value }))]);
            new FwDataProjectLoader().SavePrivate(cache);
            var after = cache.ProjectId.Path;
            using var before = new FwDataProjectLoader().LoadScratchCopy(baseline);
            var marks = AffectedMarks.Compute(operations, before, cache);

            using var invoker = new PanGlossInvoker(PanGlossExecutableLocator());
            string[] words = ["at", "an", "it", "in", "ta"];
            var answered = new MarkedScreenSource(invoker).Screen(new MarkedScreenInput(baseline, after, marks, words, null), _ => { }, default);
            var set = AffectedSet.Compute(AffectedSet.Universe(words, []), marks, answered).Rows.Select(row => row.Form).ToHashSet();

            string Readings(string path, string word) =>
                string.Join("\n", Analyses(invoker, path, word).Select(analysis => JsonSerializer.Serialize(analysis)).Order(StringComparer.Ordinal));
            var changed = words.Where(word => Readings(baseline, word) != Readings(after, word)).ToArray();
            Assert.Equal(["phon-rule"], marks.Queries.SelectMany(query => query.Before.Concat(query.After))
                .Select(item => item.Kind).Distinct());
            Assert.Null(answered.WholeCorpusReason);
            Assert.Equal(["at", "an", "it", "in"], changed);
            Assert.Subset(set, changed.ToHashSet());
        }
        finally
        {
            if (Directory.Exists(beforeCopy)) Directory.Delete(beforeCopy, recursive: true);
        }
    }

    public enum SlotChange
    {
        FirstAffix,
        LastAffixDeleted,
        LastAffixLeavesSlot,
        AffixGainsSlot,
        SlotAndAffixCreatedTogether,
        SlotBecomesObligatory,
    }

    // The template either loads already through another slot, or only through the slot that changes.
    [RealParserTheory]
    [InlineData(SlotChange.FirstAffix, true)]
    [InlineData(SlotChange.FirstAffix, false)]
    [InlineData(SlotChange.LastAffixDeleted, true)]
    [InlineData(SlotChange.LastAffixDeleted, false)]
    [InlineData(SlotChange.LastAffixLeavesSlot, true)]
    [InlineData(SlotChange.LastAffixLeavesSlot, false)]
    [InlineData(SlotChange.AffixGainsSlot, true)]
    [InlineData(SlotChange.AffixGainsSlot, false)]
    [InlineData(SlotChange.SlotAndAffixCreatedTogether, true)]
    [InlineData(SlotChange.SlotAndAffixCreatedTogether, false)]
    [InlineData(SlotChange.SlotBecomesObligatory, true)]
    [InlineData(SlotChange.SlotBecomesObligatory, false)]
    public void EveryWordAChangeToAnObligatorySlotChangesIsInTheSet(SlotChange change, bool templateHasAnotherSlot)
    {
        using var cache = pristine.NewScratch();
        RealParserProject.PrepareForParsing(cache, "t", "u", "b", "a", "n", "o");
        var ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        var vern = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        Proposal Apply(IReadOnlyList<OperationEnvelope> operations)
        {
            var proposal = new Proposal(new Dictionary<string, string> { ["lists"] = "1.0", ["lexical"] = "1.0", ["grammar"] = "1.0" },
                CanonicalId.Mint(), null, operations);
            ProposalApplier.Apply(cache, proposal, ScratchDryRun.Of(cache, proposal).Anchor, "screen", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
            return proposal;
        }
        CanonicalId Created(IReadOnlyList<OperationEnvelope> operations, string kind) =>
            Apply(operations).Operations.First(operation => operation.Kind == kind).EntityId!.Value;
        CanonicalId Category(string name) => Created(AuthorPartOfSpeechComposer.Build(cache,
            new AuthorPartOfSpeechIntent(name, ws, name[..1])), CmPossibilityListPossibilitiesOperationKinds.Create);
        IReadOnlyList<OperationEnvelope> Entry(string form, Guid morphType, LexicalEntryMsa msa) => AuthorLexicalEntryComposer.Build(cache,
            new AuthorLexicalEntryIntent(form, vern, CanonicalId.FromGuid(morphType), form, ws, msa));
        var verb = Category("Verb");
        var noun = Category("Noun");
        CanonicalId Slot(string name, bool optional) => Created(AuthorAffixSlotComposer.Build(cache,
            new AuthorAffixSlotIntent(verb, name, ws, optional)), PartOfSpeechAffixSlotsOperationKinds.Create);
        LexicalEntryMsa Inflectional(params CanonicalId[] slots) => new(LexicalEntryMsaKind.Inflectional, verb, Slots: slots);
        Apply(Entry("tub", MoMorphTypeTags.kguidMorphStem, new LexicalEntryMsa(LexicalEntryMsaKind.Stem, verb)));
        Apply(Entry("ban", MoMorphTypeTags.kguidMorphStem, new LexicalEntryMsa(LexicalEntryMsaKind.Stem, noun)));

        var slots = new List<CanonicalId>();
        if (templateHasAnotherSlot)
        {
            slots.Add(Slot("PAST", false));
            Apply(Entry("o", MoMorphTypeTags.kguidMorphSuffix, Inflectional(slots[0])));
        }
        var createdTogether = change == SlotChange.SlotAndAffixCreatedTogether;
        CanonicalId number = default;
        if (!createdTogether)
        {
            number = Slot("NUM", change == SlotChange.SlotBecomesObligatory);
            slots.Add(number);
        }
        var template = Created(AuthorAffixTemplateComposer.Build(cache,
            new AuthorAffixTemplateIntent(verb, "T", ws, [], slots, true)), PartOfSpeechAffixTemplatesOperationKinds.Create);
        CanonicalId affixEntry = default;
        if (change is SlotChange.LastAffixDeleted or SlotChange.LastAffixLeavesSlot or SlotChange.SlotBecomesObligatory)
            affixEntry = Created(Entry("a", MoMorphTypeTags.kguidMorphSuffix, Inflectional(number)), LexDbEntriesOperationKinds.Create);
        else if (change == SlotChange.AffixGainsSlot)
            affixEntry = Created(Entry("a", MoMorphTypeTags.kguidMorphSuffix, Inflectional()), LexDbEntriesOperationKinds.Create);
        new FwDataProjectLoader().SavePrivate(cache);

        CanonicalId Msa() => CanonicalId.FromGuid(cache.ServiceLocator.GetInstance<ILexEntryRepository>()
            .GetObject(affixEntry.ToGuid()).MorphoSyntaxAnalysesOC.Single().Guid);
        OperationEnvelope On(string kind, CanonicalId target, object payload) =>
            new(CanonicalId.Mint(), kind, target: target, after: JsonSerializer.SerializeToElement(payload));

        var beforeCopy = MachineScope.Scratch("SIL.Motif.MarkedScreen", Guid.NewGuid().ToString("N"));
        try
        {
            CopyDirectory(Path.GetDirectoryName(cache.ProjectId.Path)!, beforeCopy);
            var baseline = Path.Combine(beforeCopy, Path.GetFileName(cache.ProjectId.Path));
            var operations = new List<OperationEnvelope>();
            void Change(IReadOnlyList<OperationEnvelope> next) => operations.AddRange(Apply(next).Operations);
            switch (change)
            {
                case SlotChange.FirstAffix:
                    Change(Entry("a", MoMorphTypeTags.kguidMorphSuffix, Inflectional(number)));
                    break;
                case SlotChange.LastAffixDeleted:
                    Change(DeleteLexicalEntryComposer.Build(cache, new DeleteLexicalEntryIntent(affixEntry)));
                    break;
                case SlotChange.LastAffixLeavesSlot:
                    Change([On(MoInflAffMsaSlotsOperationKinds.RemoveRefSlots, Msa(), new { member = number.Value })]);
                    break;
                case SlotChange.AffixGainsSlot:
                    Change([On(MoInflAffMsaSlotsOperationKinds.AddRefSlots, Msa(), new { member = number.Value })]);
                    break;
                case SlotChange.SlotAndAffixCreatedTogether:
                    var slot = AuthorAffixSlotComposer.Build(cache, new AuthorAffixSlotIntent(verb, "NUM", ws, false));
                    Change(slot);
                    number = slot.First(operation => operation.Kind == PartOfSpeechAffixSlotsOperationKinds.Create).EntityId!.Value;
                    Change([new(CanonicalId.Mint(), MoInflAffixTemplateSuffixSlotsOperationKinds.AddRefSuffixSlots, target: template,
                        after: JsonSerializer.SerializeToElement(new { member = number.Value }),
                        placement: templateHasAnotherSlot ? new Placement(slots[0], null) : null)]);
                    Change(Entry("a", MoMorphTypeTags.kguidMorphSuffix, Inflectional(number)));
                    break;
                case SlotChange.SlotBecomesObligatory:
                    Change([On(MoInflAffixSlotOptionalOperationKinds.SetOptional, number, new { value = false })]);
                    break;
            }
            new FwDataProjectLoader().SavePrivate(cache);
            var after = cache.ProjectId.Path;
            using var before = new FwDataProjectLoader().LoadScratchCopy(baseline);
            var marks = AffectedMarks.Compute(operations, before, cache);

            using var invoker = new PanGlossInvoker(PanGlossExecutableLocator());
            string[] words = ["tub", "tubo", "tuba", "tuboa", "ban"];
            var answered = new MarkedScreenSource(invoker).Screen(new MarkedScreenInput(baseline, after, marks, words, null), _ => { }, default);
            var set = AffectedSet.Compute(AffectedSet.Universe(words, []), marks, answered).Rows.Select(row => row.Form).ToHashSet();

            string Readings(string path, string word) =>
                string.Join("\n", Analyses(invoker, path, word).Select(analysis => JsonSerializer.Serialize(analysis)).Order(StringComparer.Ordinal));
            var changed = words.Where(word => Readings(baseline, word) != Readings(after, word)).ToHashSet();
            Assert.Null(answered.WholeCorpusReason);
            Assert.Empty(answered.Fallbacks);
            Assert.NotEmpty(changed);
            Assert.True(changed.IsSubsetOf(set), $"changed [{string.Join(' ', changed)}] set [{string.Join(' ', set)}]");
            Assert.False(set.Contains("ban"), "the noun keeps its readings");
        }
        finally
        {
            if (Directory.Exists(beforeCopy)) Directory.Delete(beforeCopy, recursive: true);
        }
    }

    [RealParserTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void EveryWordGivingAnInfixItsPositionChangesIsInTheSet(bool templateHasAnotherSlot)
    {
        using var cache = pristine.NewScratch();
        RealParserProject.PrepareForParsing(cache, "t", "u", "b", "a", "n", "o");
        var ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        var vern = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        Proposal Apply(IReadOnlyList<OperationEnvelope> operations)
        {
            var proposal = new Proposal(new Dictionary<string, string> { ["lists"] = "1.0", ["lexical"] = "1.0", ["grammar"] = "1.0" },
                CanonicalId.Mint(), null, operations);
            ProposalApplier.Apply(cache, proposal, ScratchDryRun.Of(cache, proposal).Anchor, "screen", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
            return proposal;
        }
        CanonicalId Created(IReadOnlyList<OperationEnvelope> operations, string kind) =>
            Apply(operations).Operations.First(operation => operation.Kind == kind).EntityId!.Value;
        CanonicalId Category(string name) => Created(AuthorPartOfSpeechComposer.Build(cache,
            new AuthorPartOfSpeechIntent(name, ws, name[..1])), CmPossibilityListPossibilitiesOperationKinds.Create);
        IReadOnlyList<OperationEnvelope> Entry(string form, Guid morphType, LexicalEntryMsa msa) => AuthorLexicalEntryComposer.Build(cache,
            new AuthorLexicalEntryIntent(form, vern, CanonicalId.FromGuid(morphType), form, ws, msa));
        var verb = Category("Verb");
        var noun = Category("Noun");
        CanonicalId Slot(string name, bool optional) => Created(AuthorAffixSlotComposer.Build(cache,
            new AuthorAffixSlotIntent(verb, name, ws, optional)), PartOfSpeechAffixSlotsOperationKinds.Create);
        LexicalEntryMsa Inflectional(params CanonicalId[] slots) => new(LexicalEntryMsaKind.Inflectional, verb, Slots: slots);
        Apply(Entry("tub", MoMorphTypeTags.kguidMorphStem, new LexicalEntryMsa(LexicalEntryMsaKind.Stem, verb)));
        Apply(Entry("ban", MoMorphTypeTags.kguidMorphStem, new LexicalEntryMsa(LexicalEntryMsaKind.Stem, noun)));

        var slots = new List<CanonicalId>();
        if (templateHasAnotherSlot)
        {
            slots.Add(Slot("PAST", false));
            Apply(Entry("o", MoMorphTypeTags.kguidMorphSuffix, Inflectional(slots[0])));
        }
        var number = Slot("NUM", false);
        slots.Add(number);
        Created(AuthorAffixTemplateComposer.Build(cache,
            new AuthorAffixTemplateIntent(verb, "T", ws, [], slots, true)), PartOfSpeechAffixTemplatesOperationKinds.Create);
        var infixEntry = Created(Entry("a", MoMorphTypeTags.kguidMorphInfix, Inflectional(number)), LexDbEntriesOperationKinds.Create);
        var envId = Guid.NewGuid();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var env = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create(envId);
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(env);
            env.StringRepresentation = TsStringUtils.MakeString("/ t _", cache.DefaultVernWs);
        });
        new FwDataProjectLoader().SavePrivate(cache);

        var formId = CanonicalId.FromGuid(cache.ServiceLocator.GetInstance<ILexEntryRepository>()
            .GetObject(infixEntry.ToGuid()).LexemeFormOA.Guid);
        var beforeCopy = MachineScope.Scratch("SIL.Motif.MarkedScreen", Guid.NewGuid().ToString("N"));
        try
        {
            CopyDirectory(Path.GetDirectoryName(cache.ProjectId.Path)!, beforeCopy);
            var baseline = Path.Combine(beforeCopy, Path.GetFileName(cache.ProjectId.Path));
            var operations = Apply([new(CanonicalId.Mint(), MoAffixAllomorphPositionOperationKinds.AddRefPosition,
                target: formId, after: JsonSerializer.SerializeToElement(new { member = CanonicalId.FromGuid(envId).Value }))]).Operations;
            new FwDataProjectLoader().SavePrivate(cache);
            var after = cache.ProjectId.Path;
            using var before = new FwDataProjectLoader().LoadScratchCopy(baseline);
            var marks = AffectedMarks.Compute(operations, before, cache);

            using var invoker = new PanGlossInvoker(PanGlossExecutableLocator());
            string[] words = ["tub", "taub", "tubo", "taubo", "ban"];
            var answered = new MarkedScreenSource(invoker).Screen(new MarkedScreenInput(baseline, after, marks, words, null), _ => { }, default);
            var set = AffectedSet.Compute(AffectedSet.Universe(words, []), marks, answered).Rows.Select(row => row.Form).ToHashSet();

            string Readings(string path, string word) =>
                string.Join("\n", Analyses(invoker, path, word).Select(analysis => JsonSerializer.Serialize(analysis)).Order(StringComparer.Ordinal));
            var changed = words.Where(word => Readings(baseline, word) != Readings(after, word)).ToHashSet();
            Assert.Null(answered.WholeCorpusReason);
            Assert.Empty(answered.Fallbacks);
            Assert.NotEmpty(changed);
            Assert.True(changed.IsSubsetOf(set), $"changed [{string.Join(' ', changed)}] set [{string.Join(' ', set)}]");
            Assert.False(set.Contains("ban"), "the noun keeps its readings");
        }
        finally
        {
            if (Directory.Exists(beforeCopy)) Directory.Delete(beforeCopy, recursive: true);
        }
    }

    [RealParserTheory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void EveryWordAddingTheFirstAffixToAnOptionalSlotChangesIsInTheSet(bool final, bool templateHasAnotherSlot)
    {
        using var cache = pristine.NewScratch();
        RealParserProject.PrepareForParsing(cache, "t", "u", "b", "a", "n", "o");
        var ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        var vern = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        Proposal Apply(IReadOnlyList<OperationEnvelope> operations)
        {
            var proposal = new Proposal(new Dictionary<string, string> { ["lists"] = "1.0", ["lexical"] = "1.0", ["grammar"] = "1.0" },
                CanonicalId.Mint(), null, operations);
            ProposalApplier.Apply(cache, proposal, ScratchDryRun.Of(cache, proposal).Anchor, "screen", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
            return proposal;
        }
        CanonicalId Created(IReadOnlyList<OperationEnvelope> operations, string kind) =>
            Apply(operations).Operations.First(operation => operation.Kind == kind).EntityId!.Value;
        CanonicalId Category(string name) => Created(AuthorPartOfSpeechComposer.Build(cache,
            new AuthorPartOfSpeechIntent(name, ws, name[..1])), CmPossibilityListPossibilitiesOperationKinds.Create);
        IReadOnlyList<OperationEnvelope> Entry(string form, Guid morphType, LexicalEntryMsa msa) => AuthorLexicalEntryComposer.Build(cache,
            new AuthorLexicalEntryIntent(form, vern, CanonicalId.FromGuid(morphType), form, ws, msa));
        var verb = Category("Verb");
        var noun = Category("Noun");
        CanonicalId Slot(string name, bool optional) => Created(AuthorAffixSlotComposer.Build(cache,
            new AuthorAffixSlotIntent(verb, name, ws, optional)), PartOfSpeechAffixSlotsOperationKinds.Create);
        LexicalEntryMsa Inflectional(params CanonicalId[] slots) => new(LexicalEntryMsaKind.Inflectional, verb, Slots: slots);
        Apply(Entry("tub", MoMorphTypeTags.kguidMorphStem, new LexicalEntryMsa(LexicalEntryMsaKind.Stem, verb)));
        Apply(Entry("ban", MoMorphTypeTags.kguidMorphStem, new LexicalEntryMsa(LexicalEntryMsaKind.Stem, noun)));

        var slots = new List<CanonicalId>();
        if (templateHasAnotherSlot)
        {
            slots.Add(Slot("PAST", false));
            Apply(Entry("o", MoMorphTypeTags.kguidMorphSuffix, Inflectional(slots[0])));
        }
        var number = Slot("NUM", true);
        slots.Add(number);
        Created(AuthorAffixTemplateComposer.Build(cache,
            new AuthorAffixTemplateIntent(verb, "T", ws, [], slots, final)), PartOfSpeechAffixTemplatesOperationKinds.Create);
        new FwDataProjectLoader().SavePrivate(cache);

        var beforeCopy = MachineScope.Scratch("SIL.Motif.MarkedScreen", Guid.NewGuid().ToString("N"));
        try
        {
            CopyDirectory(Path.GetDirectoryName(cache.ProjectId.Path)!, beforeCopy);
            var baseline = Path.Combine(beforeCopy, Path.GetFileName(cache.ProjectId.Path));
            var operations = Apply(Entry("a", MoMorphTypeTags.kguidMorphSuffix, Inflectional(number))).Operations;
            new FwDataProjectLoader().SavePrivate(cache);
            var after = cache.ProjectId.Path;
            using var before = new FwDataProjectLoader().LoadScratchCopy(baseline);
            var marks = AffectedMarks.Compute(operations, before, cache);

            using var invoker = new PanGlossInvoker(PanGlossExecutableLocator());
            string[] words = ["tub", "tubo", "tuba", "tuboa", "ban"];
            var answered = new MarkedScreenSource(invoker).Screen(new MarkedScreenInput(baseline, after, marks, words, null), _ => { }, default);
            var set = AffectedSet.Compute(AffectedSet.Universe(words, []), marks, answered).Rows.Select(row => row.Form).ToHashSet();

            string Readings(string path, string word) =>
                string.Join("\n", Analyses(invoker, path, word).Select(analysis => JsonSerializer.Serialize(analysis)).Order(StringComparer.Ordinal));
            var changed = words.Where(word => Readings(baseline, word) != Readings(after, word)).ToHashSet();
            Assert.Null(answered.WholeCorpusReason);
            Assert.Empty(answered.Fallbacks);
            if (!final && !templateHasAnotherSlot) Assert.NotEmpty(changed);
            Assert.True(changed.IsSubsetOf(set), $"changed [{string.Join(' ', changed)}] set [{string.Join(' ', set)}]");
            Assert.False(set.Contains("ban"), "the noun keeps its readings");
        }
        finally
        {
            if (Directory.Exists(beforeCopy)) Directory.Delete(beforeCopy, recursive: true);
        }
    }

    private static IReadOnlyList<object> Analyses(PanGlossInvoker invoker, string path, string word)
    {
        var outcome = new PanGlossTracer(invoker).TraceAsync(path, word, CancellationToken.None).GetAwaiter().GetResult();
        return Assert.IsType<PanGlossTraceOutcome.Completed>(outcome).Document!.Analyses.Cast<object>().ToList();
    }

    private static string KeepEnvironmentsCompiled(string fwdata, string[] environments) => ReplaceFirst(fwdata,
        "<objsur guid=\"d7f713db-e8cf-11d3-9764-00c04f186933\" t=\"r\" />\n</MorphType>\n</rt>\n<rt class=\"LexEntryInflType\" guid=\"01d4fbc1",
        "<objsur guid=\"d7f713db-e8cf-11d3-9764-00c04f186933\" t=\"r\" />\n</MorphType>\n<PhoneEnv>\n" +
        string.Concat(environments.Select(id => $"<objsur guid=\"{id}\" t=\"r\" />\n")) +
        "</PhoneEnv>\n</rt>\n<rt class=\"LexEntryInflType\" guid=\"01d4fbc1");

    private static string ReplaceFirst(string text, string anchor, string replacement)
    {
        var at = text.IndexOf(anchor, StringComparison.Ordinal);
        Assert.True(at >= 0, "fixture anchor not found: " + anchor);
        return text[..at] + replacement + text[(at + anchor.Length)..];
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (var directory in Directory.GetDirectories(from)) CopyDirectory(directory, Path.Combine(to, Path.GetFileName(directory)));
    }

    private static string PanGlossExecutableLocator() =>
        SIL.Motif.Host.Parser.PanGlossExecutable.TryLocate() ?? throw new InvalidOperationException("PanGloss is not staged.");
}
