using System.Text.Json;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Review;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Contract.Review;

public sealed class GrammarSizeDeltaCounterTests
{
    private static readonly JsonElement Empty = JsonDocument.Parse("{}").RootElement.Clone();
    private static readonly JsonElement Process = JsonDocument.Parse("{\"class\":\"MoAffixProcess\"}").RootElement.Clone();

    [Fact]
    public void ANewEntryCountsOnceAndItsOwnPartsAreNotCountedAgain()
    {
        var entry = Id();
        var delta = GrammarSizeDeltaCounter.Count([
            Create("lexical/lexDb/createEntries", entry), Child("lexical/lexEntry/createSenses", entry),
            Child("lexical/lexEntry/createMorphoSyntaxAnalyses", entry), Child("lexical/lexEntry/createLexemeForm", entry)]);
        Assert.Equal(1, delta.Entries);
        Assert.Equal(0, delta.Senses);
        Assert.Equal(0, delta.Msas);
        Assert.Equal(0, delta.Allomorphs);
        Assert.Equal(1, delta.ObjectsAdded);
    }

    [Fact]
    public void AVariantEntryCountsAsAVariantNotAnEntry()
    {
        var entry = Id();
        var delta = GrammarSizeDeltaCounter.Count([
            Create("lexical/lexDb/createEntries", entry), Child("lexical/lexEntry/createLexemeForm", entry),
            Child("lexical/lexEntry/createVariantRef", entry)]);
        Assert.Equal(0, delta.Entries);
        Assert.Equal(1, delta.Variants);
        Assert.Equal(1, delta.ObjectsAdded);
    }

    [Fact]
    public void AVariantEntryWithSeveralRefsCountsAsOneVariant()
    {
        var entry = Id();
        var delta = GrammarSizeDeltaCounter.Count([
            Create("lexical/lexDb/createEntries", entry), Child("lexical/lexEntry/createVariantRef", entry),
            Child("lexical/lexEntry/createVariantRef", entry)]);
        Assert.Equal(1, delta.Variants);
        Assert.Equal(1, delta.ObjectsAdded);
    }

    [Fact]
    public void HostsOfFeaturesThatAlreadyExistAreNotCounted()
    {
        var delta = GrammarSizeDeltaCounter.Count([Host("grammar/moStemMsa/addRefProdRestrict", Id(), Id())]);
        Assert.Equal(0, delta.ExceptionFeatureHosts);
    }

    [Fact]
    public void PartsAddedToAnExistingEntryEachCountAsObjects()
    {
        var existing = Id();
        var delta = GrammarSizeDeltaCounter.Count([
            Child("lexical/lexEntry/createMorphoSyntaxAnalyses", existing), Child("lexical/lexEntry/createAlternateForms", existing),
            Child("lexical/lexEntry/createAlternateForms", existing, Process)]);
        Assert.Equal(1, delta.Msas);
        Assert.Equal(1, delta.Allomorphs);
        Assert.Equal(1, delta.AffixProcesses);
        Assert.Equal(3, delta.ObjectsAdded);
    }

    [Fact]
    public void RulesEnvironmentsAndExceptionFeaturesWithTheirHostsAreCountedByKind()
    {
        var feature = Id();
        var host = Id();
        var delta = GrammarSizeDeltaCounter.Count([
            Create("grammar/phPhonData/createPhonRules", Id()), Create("grammar/phPhonData/createEnvironments", Id()),
            Create("lists/cmPossibilityList/createPossibilities", feature),
            Create("lists/cmPossibilityList/createPossibilities", Id()),
            Host("grammar/moStemMsa/addRefProdRestrict", host, feature),
            Host("grammar/moInflAffMsa/addRefFromProdRestrict", Id(), feature)]);
        Assert.Equal(1, delta.PhonologicalRules);
        Assert.Equal(1, delta.Environments);
        Assert.Equal(1, delta.ExceptionFeatures);
        Assert.Equal(2, delta.ExceptionFeatureHosts);
        Assert.Equal(1, delta.OtherObjects);
        Assert.Equal(4, delta.ObjectsAdded);
    }

    [Fact]
    public void AdhocProhibitionsSlotsTemplatesAndUnnamedCreatedObjectsAreCounted()
    {
        var rule = Id();
        var delta = GrammarSizeDeltaCounter.Count([
            Create("grammar/moMorphData/createAdhocProhibition", Id()),
            Create("grammar/moMorphData/createAdhocProhibition", Id()),
            Create("grammar/partOfSpeech/createAffixSlots", Id()),
            Create("grammar/partOfSpeech/createAffixTemplates", Id()),
            Create("grammar/moMorphData/createCompoundRule", Id()),
            Create("lexical/lexEntryInflType/create", Id()),
            Create("grammar/phPhonData/createPhonRules", rule),
            Child("grammar/phRegularRule/createRightHandSides", rule)]);
        Assert.Equal(2, delta.AdhocProhibitions);
        Assert.Equal(1, delta.Slots);
        Assert.Equal(1, delta.Templates);
        Assert.Equal(1, delta.PhonologicalRules);
        Assert.Equal(2, delta.OtherObjects);
        Assert.Equal(7, delta.ObjectsAdded);
    }

    [Fact]
    public void NewSizeFieldsOmitWhenZeroAndRoundTripWhenNonZero()
    {
        var zero = GrammarSizeDelta.None with { Entries = 1 };
        var zeroJson = JsonSerializer.Serialize(zero, ReviewJson.Options);
        using (var doc = JsonDocument.Parse(zeroJson))
        {
            Assert.False(doc.RootElement.TryGetProperty("adhocProhibitions", out _));
            Assert.False(doc.RootElement.TryGetProperty("slots", out _));
            Assert.False(doc.RootElement.TryGetProperty("templates", out _));
        }
        Assert.Equal(zero, JsonSerializer.Deserialize<GrammarSizeDelta>(zeroJson, ReviewJson.Options));

        var nonZero = GrammarSizeDelta.None with { AdhocProhibitions = 3, Slots = 2, Templates = 1 };
        var nonZeroJson = JsonSerializer.Serialize(nonZero, ReviewJson.Options);
        using (var doc = JsonDocument.Parse(nonZeroJson))
        {
            Assert.Equal(3, doc.RootElement.GetProperty("adhocProhibitions").GetInt64());
            Assert.Equal(2, doc.RootElement.GetProperty("slots").GetInt64());
            Assert.Equal(1, doc.RootElement.GetProperty("templates").GetInt64());
        }
        Assert.Equal(nonZero, JsonSerializer.Deserialize<GrammarSizeDelta>(nonZeroJson, ReviewJson.Options));
    }

    [Fact]
    public void NonGrammarCreateOperationsAreIgnored()
    {
        var delta = GrammarSizeDeltaCounter.Count([
            Create("guide/section/create", Id()),
            Create("guide/source/create", Id()),
            Create("guide/pattern/create", Id()),
            Create("styles/style/create", Id()),
            Create("scripture/source/create", Id()),
            Create("texts/langProject/createTexts", Id()),
            Create("analysis/langProject/createWordforms", Id()),
            Create("analysis/wfiWordform/createAnalyses", Id()),
            Create("system/rnResearchNbk/createRecords", Id()),
            Create("system/stText/createParagraphs", Id()),
            Create("custom/something/createWidget", Id())]);
        Assert.Equal(0, delta.OtherObjects);
        Assert.Equal(0, delta.ObjectsAdded);
        Assert.Equal(GrammarSizeDelta.None, delta);
    }

    [Fact]
    public void OperationsThatAddNoObjectAreIgnored()
    {
        var delta = GrammarSizeDeltaCounter.Count([Create("lexical/lexSense/setGloss", Id()), Create("lexical/lexEntry/removeSenses", Id())]);
        Assert.Equal(0, delta.ObjectsAdded);
        Assert.Equal(GrammarSizeDelta.None, delta);
    }

    [Fact]
    public void CountingCebScaleOperationsDoesLinearWork()
    {
        var operations = new List<OperationEnvelope>();
        var features = Enumerable.Range(0, 200).Select(_ => Id()).ToArray();
        foreach (var feature in features) operations.Add(Create("lists/cmPossibilityList/createPossibilities", feature));
        for (var i = 0; i < 20_000; i++)
        {
            var entry = Id();
            operations.Add(Create("lexical/lexDb/createEntries", entry));
            operations.Add(Child("lexical/lexEntry/createSenses", entry));
            operations.Add(Child("lexical/lexEntry/createLexemeForm", entry));
            operations.Add(Host("grammar/moStemMsa/addRefProdRestrict", Id(), features[i % features.Length]));
        }
        var reads = new ReadCounter();
        var (delta, allocated) = WorkBudget.Measure(() => GrammarSizeDeltaCounter.Count(new CountedList<OperationEnvelope>(operations, reads)));
        WorkBudget.AssertReads(reads, operations.Count, 1, "counting operations");
        Assert.Equal(20_000, delta.Entries);
        Assert.Equal(20_000, delta.ExceptionFeatureHosts);
        WorkBudget.AssertLinear(allocated, operations.Count, 1000, "counting operations");
    }

    private static CanonicalId Id() => CanonicalId.Mint("x/");
    private static OperationEnvelope Create(string kind, CanonicalId entity) =>
        new(Id(), kind, entityId: entity, after: Empty);
    private static OperationEnvelope Child(string kind, CanonicalId owner, JsonElement? after = null) =>
        new(Id(), kind, entityId: Id(), target: owner, after: after ?? Empty);
    private static OperationEnvelope Host(string kind, CanonicalId msa, CanonicalId feature) =>
        new(Id(), kind, target: msa, after: JsonDocument.Parse("{\"ref\":\"" + feature.Value + "\"}").RootElement.Clone());
}
