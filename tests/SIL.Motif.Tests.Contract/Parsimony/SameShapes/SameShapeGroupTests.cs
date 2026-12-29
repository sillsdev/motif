using System.Text.Json;
using SIL.Motif.Contract.Parsimony.SameShapes;
using Xunit;

namespace SIL.Motif.Tests.Contract.Parsimony.SameShapes;

public sealed class SameShapeGroupTests
{
    private static AddedObjectShape Variant(string id, string main, string variant, string type = "free",
        string[]? env = null, string[]? feat = null) =>
        new(id, type, env ?? ["env1"], feat ?? [], StringCorrespondence.Of(main, variant));

    private static List<AddedObjectShape> FinalVowelLoss(int n) =>
        [.. Enumerable.Range(0, n).Select(i => Variant($"v{i}", "kata" + i + "a", "kata" + i + "-"))];

    [Theory]
    [InlineData("angka", "angk", "V>@final")]
    [InlineData("ayri", "ayr", "V>@final")]
    [InlineData("radiyu", "radyu", "V>@medial")]
    [InlineData("sustansiya", "sustansya", "V>@medial")]
    [InlineData("angka", "angk-", "V>@final+hyphen")]
    public void CorrespondenceWritesVowelsAsV(string main, string variant, string key) =>
        Assert.Equal(key, StringCorrespondence.Of(main, variant).Key);

    [Fact]
    public void FourOfOneShapeAreNoGroupAndFiveAre()
    {
        Assert.Empty(SameShapeGroups.Find(FinalVowelLoss(4)));
        Assert.Equal(5, Assert.Single(SameShapeGroups.Find(FinalVowelLoss(5))).Count);
    }

    [Fact]
    public void DifferentEnvironmentFeatureOrVariantTypeSplitsTheGroup()
    {
        var mixed = FinalVowelLoss(3);
        mixed.AddRange(Enumerable.Range(0, 3).Select(i => Variant($"e{i}", "bata", "bat-", env: ["env2"])));
        mixed.AddRange(Enumerable.Range(0, 3).Select(i => Variant($"f{i}", "bata", "bat-", feat: ["f1"])));
        mixed.AddRange(Enumerable.Range(0, 3).Select(i => Variant($"t{i}", "bata", "bat-", type: "spelling")));
        Assert.Empty(SameShapeGroups.Find(mixed));
    }

    [Fact]
    public void IntentsAreReadFromAPlanShape()
    {
        var forms = new Dictionary<string, string> { ["m1"] = "angka", ["m2"] = "ayri", ["e1"] = "kuha" };
        var intents = new[] { "angk", "ayr", "angk" }.Select((form, i) => JsonDocument.Parse(
            $$$"""{"verb":"compose-author-variant-entry","intent":{"component":"m{{{i % 2 + 1}}}","variantType":"T","form":"{{{form}}}","environments":["E"]}}""")
            .RootElement).ToList();
        intents.Add(JsonDocument.Parse("""{"verb":"compose-make-variant-of","intent":{"entry":"e1","component":"m1","variantType":"T"}}""").RootElement);
        intents.Add(JsonDocument.Parse("""{"verb":"compose-other","intent":{}}""").RootElement);
        var shapes = VariantIntentShapes.FromIntents(intents, id => forms.GetValueOrDefault(id));
        Assert.Equal(4, shapes.Count);
        Assert.Equal(3, shapes.Count(s => s.Correspondence.Key == "V>@final" && s.EnvironmentIds.Count == 1));
    }
}
