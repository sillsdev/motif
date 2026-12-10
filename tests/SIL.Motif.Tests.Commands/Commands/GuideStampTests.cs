using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>The two stamps stored in an ambiguity pattern's block: their algorithm is project data, so these tests pin it.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class GuideStampTests(PristineProjectFixture pristine)
{
    [Fact]
    public void TheTaggedHashOfAFixedTextIsPinned()
    {
        // SHA-256 of "abc" begins ba7816bf8f01cfea; a change here is a changed algorithm and needs a new tag.
        Assert.Equal("c1:ba7816bf8f01cfea", GuideClaimStamp.Tagged("abc"));
    }

    [Fact]
    public void TheFoldDropsCaseSpacingAndPunctuationButKeepsMarksAndSupplementaryLetters()
    {
        Assert.Equal("helloworld1", GuideClaimStamp.Fold("Hello,  World 1!"));
        Assert.NotEqual(GuideClaimStamp.Fold("கி"), GuideClaimStamp.Fold("கு"));
        Assert.Equal("கி", GuideClaimStamp.Fold("கி"));
        Assert.Equal("a\U00010428", GuideClaimStamp.Fold("A \U00010400"));
    }

    [Fact]
    public void AClaimStampFollowsHeadingLevelsAndFixesItsFormat()
    {
        using var cache = pristine.NewScratch();
        SeededGdrs.Seed(cache);
        Styles(cache);
        var section = Section(cache, "GDR-2");
        string Stamp(params (string Text, string? Style)[] lines) { Set(cache, section, lines); return GuideClaimStamp.Of(section); }

        var baseline = Stamp(("How it works", "Heading 2"), ("alpha", null), ("Sub", "Heading 3"), ("beta", null), ("Examples", "Heading 2"), ("gamma", null));
        Assert.Matches("^c1:[0-9a-f]{16}$", baseline);

        // Text under a sub-heading is part of the claim; text under the next same-level heading is not.
        Assert.NotEqual(baseline, Stamp(("How it works", "Heading 2"), ("alpha", null), ("Sub", "Heading 3"), ("beta changed", null), ("Examples", "Heading 2"), ("gamma", null)));
        Assert.Equal(baseline, Stamp(("How it works", "Heading 2"), ("alpha", null), ("Sub", "Heading 3"), ("beta", null), ("Examples", "Heading 2"), ("gamma changed", null)));
        Assert.NotEqual(baseline, Stamp(("How it works", "Heading 2"), ("alpha changed", null), ("Sub", "Heading 3"), ("beta", null), ("Examples", "Heading 2"), ("gamma", null)));

        // Case, spacing and punctuation do not change it.
        Assert.Equal(baseline, Stamp(("How it works", "Heading 2"), ("Alpha!", null), ("Sub", "Heading 3"), ("  BETA. ", null), ("Examples", "Heading 2"), ("gamma", null)));

        // A Tamil vowel sign (Mc) and a character outside the BMP each change it.
        var tamilI = Stamp(("How it works", "Heading 2"), ("கி", null));
        Assert.NotEqual(tamilI, Stamp(("How it works", "Heading 2"), ("கு", null)));
        var plain = Stamp(("How it works", "Heading 2"), ("a", null));
        Assert.NotEqual(plain, Stamp(("How it works", "Heading 2"), ("a\U00010428", null)));

        // The whole format for a fixed section: the heading and the paragraph folded, joined by newlines, tagged.
        Assert.Equal("c1:1004395e5ce1b48c", Stamp(("How it works", "Heading 2"), ("Vowel harmony: affixes harmonize.", null)));
    }

    [Fact]
    public void AMorphemeStampChangesWithFeaturesGlossAndClassAndNotWithOtherEdits()
    {
        using var cache = pristine.NewScratch();
        IMoStemMsa first = null!, second = null!;
        ILexEntry entry = null!;
        ILexSense sense = null!;
        IPartOfSpeech pos = null!;
        IFsClosedFeature number = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var analysis = cache.DefaultAnalWs;
            entry = services.GetInstance<ILexEntryFactory>().Create();
            var allomorph = services.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = allomorph;
            allomorph.Form.set_String(cache.DefaultVernWs, "tt");
            first = services.GetInstance<IMoStemMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(first);
            sense = services.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
            sense.MorphoSyntaxAnalysisRA = first;
            sense.Gloss.set_String(analysis, "water");
            var other = services.GetInstance<ILexEntryFactory>().Create();
            second = services.GetInstance<IMoStemMsaFactory>().Create();
            other.MorphoSyntaxAnalysesOC.Add(second);
            var list = cache.LangProject.PartsOfSpeechOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            pos = services.GetInstance<IPartOfSpeechFactory>().Create(Guid.NewGuid(), list);
            var system = cache.LangProject.MsFeatureSystemOA ??= services.GetInstance<IFsFeatureSystemFactory>().Create();
            number = services.GetInstance<IFsClosedFeatureFactory>().Create();
            system.FeaturesOC.Add(number);
            number.Abbreviation.set_String(analysis, "num");
            foreach (var value in new[] { "singular", "plural" })
            {
                var symbolic = services.GetInstance<IFsSymFeatValFactory>().Create();
                number.ValuesOC.Add(symbolic);
                symbolic.Name.set_String(analysis, value);
                symbolic.Abbreviation.set_String(analysis, value[..2]);
            }
        });
        static string Of(params IMoMorphSynAnalysis[] msas) => GuideMorphemeStamp.Of(msas, GuideMorphemeStamp.GlossWritingSystems(msas));
        string Stamp() => Of(first);
        void Edit(Action edit) => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, edit);

        var baseline = Stamp();
        Assert.Matches("^c1:[0-9a-f]{16}$", baseline);
        Assert.Equal(Of(first, second), Of(second, first, second));

        // Edits that are not about the analysis leave it alone.
        Edit(() => entry.LexemeFormOA.Form.set_String(cache.DefaultVernWs, "changed form"));
        Assert.Equal(baseline, Stamp());

        Edit(() => sense.Gloss.set_String(cache.DefaultAnalWs, "river"));
        var glossed = Stamp();
        Assert.NotEqual(baseline, glossed);

        Edit(() =>
        {
            var inflClass = cache.ServiceLocator.GetInstance<IMoInflClassFactory>().Create();
            pos.InflectionClassesOC.Add(inflClass);
            first.InflectionClassRA = inflClass;
        });
        var classed = Stamp();
        Assert.NotEqual(glossed, classed);

        Edit(() =>
        {
            first.MsFeaturesOA = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            Specify(first.MsFeaturesOA, number, "singular");
        });
        var singular = Stamp();
        Assert.NotEqual(classed, singular);

        Edit(() => ((IFsClosedValue)first.MsFeaturesOA.FeatureSpecsOC.Single()).ValueRA = number.ValuesOC.Single(value => value.Name.get_String(cache.DefaultAnalWs).Text == "plural"));
        Assert.NotEqual(singular, Stamp());

        void Specify(IFsFeatStruc structure, IFsClosedFeature feature, string name)
        {
            var spec = cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create();
            structure.FeatureSpecsOC.Add(spec);
            spec.FeatureRA = feature;
            spec.ValueRA = feature.ValuesOC.Single(value => value.Name.get_String(cache.DefaultAnalWs).Text == name);
        }
    }

    private static ICmPossibility Section(LcmCache cache, string number) =>
        cache.ServiceLocator.GetInstance<ICmPossibilityRepository>().AllInstances()
            .Single(item => item.Abbreviation.get_String(cache.DefaultAnalWs).Text == number);

    private static void Styles(LcmCache cache) => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
    {
        foreach (var name in new[] { "Heading 2", "Heading 3" })
        {
            if (cache.LangProject.StylesOC.Any(style => style.Name == name)) continue;
            var style = cache.ServiceLocator.GetInstance<IStStyleFactory>().Create();
            cache.LangProject.StylesOC.Add(style);
            style.Name = name;
            style.Type = StyleType.kstParagraph;
        }
    });

    private static void Set(LcmCache cache, ICmPossibility section, (string Text, string? Style)[] lines) =>
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            section.DiscussionOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            foreach (var (text, style) in lines)
            {
                var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
                section.DiscussionOA.ParagraphsOS.Add(paragraph);
                paragraph.Contents = TsStringUtils.MakeString(text, cache.DefaultAnalWs);
                if (style is not null) paragraph.StyleName = style;
            }
        });
}
