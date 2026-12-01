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

/// <summary>HermitCrab applies a restriction to a parent class to its subclasses, and a default class rescues unclassed stems.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class InflectionClassParentParserTests(PristineProjectFixture pristine, ITestOutputHelper output)
{
    private static readonly string[] Letters = ["m", "a", "t", "k", "i", "n"];

    [RealParserFact]
    public async Task HermitCrabTakesTheParentRestrictionOnSubclassesAndOnlyUnclassedStemsNeedTheDefault()
    {
        using var cache = pristine.NewScratch();
        RealParserProject.PrepareForParsing(cache, Letters);
        var noun = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var x = AddInflectionClass(cache, noun, "X");
        var a = AddInflectionClass(cache, noun, "A");
        var parent = AddInflectionClass(cache, noun, "P");
        ApplyOps(cache, EditInflectionClassParentComposer.Build(cache, new(a, parent)));
        var names = new Dictionary<CanonicalId, string>(CanonicalId.ByGuid);
        names[AddStem(cache, "mama", noun, a).Form] = "mama";
        names[AddStem(cache, "tata", noun, x).Form] = "tata";
        names[AddStem(cache, "kiki", noun).Form] = "kiki";
        var (_, _, form) = AddInflectionalPrefix(cache, "ni", noun);
        names[form] = "ni-";
        ApplyOps(cache, EditAffixInflectionClassesComposer.Build(cache, new(form, [], [parent])));

        Assert.NotEmpty(await Parse(cache, output, names, "nimama"));
        Assert.Empty(await Parse(cache, output, names, "nitata"));
        Assert.Empty(await Parse(cache, output, names, "nikiki"));

        ApplyOps(cache, EditPartOfSpeechInflectionClassDefaultComposer.Build(cache, new(noun, null, a)));
        Assert.NotEmpty(await Parse(cache, output, names, "nikiki"));
        Assert.Empty(await Parse(cache, output, names, "nitata"));
    }
}
