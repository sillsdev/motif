using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

/// <summary>Metathesis reordering is accepted while true identity-only mappings stay refused.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class AuthorAffixProcessMetathesisTests(PristineProjectFixture pristine)
{
    [Fact]
    public void ParserAcceptsMetathesisReorderingAndRefusesTrueIdentity()
    {
        var id = CanonicalId.Mint().Value;
        var metathesis = JsonSerializer.SerializeToElement(new
        {
            morphType = id,
            gloss = "META",
            analysisWs = "en",
            msa = new { kind = "unclassified", category = id },
            input = new object[]
            {
                new { name = "first", phoneme = id },
                new { name = "second", phoneme = id },
            },
            output = new object[]
            {
                new { copy = "second" },
                new { copy = "first" },
            },
        });
        var parsed = AuthorAffixProcessIntentParser.Parse(metathesis);
        Assert.Equal(["second", "first"], parsed.Output.Select(step => step.Copy));

        var identity = JsonSerializer.SerializeToElement(new
        {
            morphType = id,
            gloss = "IDENT",
            analysisWs = "en",
            msa = new { kind = "unclassified", category = id },
            input = new object[]
            {
                new { name = "first", phoneme = id },
                new { name = "second", phoneme = id },
            },
            output = new object[]
            {
                new { copy = "first" },
                new { copy = "second" },
            },
        });
        var failure = Assert.Throws<ContractParseException>(() => AuthorAffixProcessIntentParser.Parse(identity));
        Assert.Contains("identity-only", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SemanticValidatorAcceptsMetathesisAndRefusesTrueIdentity()
    {
        using var cache = pristine.NewScratch();
        IMoAffixProcess metathesis = null!;
        IMoAffixProcess identity = null!;

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var category = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(category);
            category.Name.set_String(cache.DefaultAnalWs, "Verb");

            var phonemeSet = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.FirstOrDefault();
            if (phonemeSet is null)
            {
                phonemeSet = cache.ServiceLocator.GetInstance<IPhPhonemeSetFactory>().Create();
                cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Add(phonemeSet);
            }
            var p1 = AddPhoneme(cache, phonemeSet, "t");
            var p2 = AddPhoneme(cache, phonemeSet, "a");

            metathesis = CreateProcess(cache, category, p1, p2, reverse: true);
            identity = CreateProcess(cache, category, p1, p2, reverse: false);
        });

        Assert.Null(Record.Exception(() => AffixProcessSemanticValidator.Validate(cache, metathesis)));
        var failure = Assert.Throws<InvalidOperationException>(
            () => AffixProcessSemanticValidator.Validate(cache, identity));
        Assert.Contains("identity-only", failure.Message, StringComparison.Ordinal);
    }

    private static IPhPhoneme AddPhoneme(LcmCache cache, IPhPhonemeSet set, string spelling)
    {
        var phone = cache.ServiceLocator.GetInstance<IPhPhonemeFactory>().Create();
        set.PhonemesOC.Add(phone);
        phone.CodesOS.Clear();
        var code = cache.ServiceLocator.GetInstance<IPhCodeFactory>().Create();
        phone.CodesOS.Add(code);
        code.Representation.set_String(cache.DefaultVernWs, spelling);
        return phone;
    }

    private static IMoAffixProcess CreateProcess(
        LcmCache cache, IPartOfSpeech category, IPhPhoneme p1, IPhPhoneme p2, bool reverse)
    {
        var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
        var process = cache.ServiceLocator.GetInstance<IMoAffixProcessFactory>().Create();
        entry.LexemeFormOA = process;
        process.IsAbstract = false;
        process.MorphTypeRA = cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>()
            .GetObject(MoMorphTypeTags.kguidMorphSuffix);
        var msa = cache.ServiceLocator.GetInstance<IMoUnclassifiedAffixMsaFactory>().Create();
        entry.MorphoSyntaxAnalysesOC.Add(msa);
        msa.PartOfSpeechRA = category;
        var sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
        entry.SensesOS.Add(sense);
        sense.MorphoSyntaxAnalysisRA = msa;
        sense.Gloss.set_String(cache.DefaultAnalWs, reverse ? "META" : "IDENT");

        var c1 = cache.ServiceLocator.GetInstance<IPhSimpleContextSegFactory>().Create();
        process.InputOS.Add(c1);
        c1.FeatureStructureRA = p1;
        var c2 = cache.ServiceLocator.GetInstance<IPhSimpleContextSegFactory>().Create();
        process.InputOS.Add(c2);
        c2.FeatureStructureRA = p2;
        var rest = cache.ServiceLocator.GetInstance<IPhVariableFactory>().Create();
        process.InputOS.Add(rest);

        var order = reverse ? new IPhContextOrVar[] { c2, c1, rest } : new IPhContextOrVar[] { c1, c2, rest };
        foreach (var part in order)
        {
            var copy = cache.ServiceLocator.GetInstance<IMoCopyFromInputFactory>().Create();
            process.OutputOS.Add(copy);
            copy.ContentRA = part;
        }
        return process;
    }
}
