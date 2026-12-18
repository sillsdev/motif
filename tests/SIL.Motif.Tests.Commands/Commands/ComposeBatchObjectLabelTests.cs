using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// One batch names an inflection class, a slot, a template, an inflection feature and a feature value by
/// <c>as</c> and <c>@label</c>, as the compose-batch help shows.
/// </summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class ComposeBatchObjectLabelTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";
    private const string DraftName = "object-labels";

    [Fact]
    public void ABatchReachesAClassASlotATemplateAFeatureAndItsValueByLabel()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        var vernacular = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        var analysis = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId).Value;
        cache.Dispose();
        Assert.True(ProposalCommands.New(new(path, Version, DraftName, "Object labels"), TestActors.Person).Succeeded);

        var batch = ProposalCommands.ComposeBatch(new(path, Version, DraftName, JsonSerializer.Serialize(new
        {
            intents = new object[]
            {
                new { verb = "compose-author-inflection-class", @as = "c1",
                      intent = new { category, name = "Class One", ws = analysis } },
                new { verb = "compose-author-inflection-class", @as = "c2",
                      intent = new { category, name = "Class Two", ws = analysis, parent = "@c1" } },
                new { verb = "compose-author-affix-slot", @as = "s1",
                      intent = new { category, name = "Number slot", ws = analysis, optional = false } },
                new { verb = "compose-author-affix-template", @as = "t1",
                      intent = new { category, name = "Noun template", ws = analysis,
                                     prefixSlots = Array.Empty<string>(), suffixSlots = new[] { "@s1" }, final = true } },
                new { verb = "compose-author-inflection-feature", @as = "f",
                      intent = new { name = "Number", ws = analysis, abbreviation = "num",
                                     values = new object[] { new { name = "One" }, new { name = "Two" } } } },
                new { verb = "compose-author-lexical-entry", @as = "e",
                      intent = new { form = "m", formWs = vernacular,
                                     morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value,
                                     gloss = "stem", analysisWs = analysis, msa = new { kind = "stem", category } } },
                new { verb = "compose-edit-stem-inflection-class",
                      intent = new { target = "@e:msa", expectedInflectionClass = (string?)null, inflectionClass = "@c1" } },
                new { verb = "compose-author-feature-structure", @as = "fs", intent = new { msa = "@e:msa" } },
                new { verb = "compose-author-feature-value",
                      intent = new { featStruc = "@fs", feature = "@f", value = "@f:values:One" } },
            },
        })), TestActors.Person);
        Assert.True(batch.Succeeded, batch.Refusal?.Message);

        var draft = DraftJson(path);

        // Slot label inside a template, class label as parent and as a stem's class.
        var slot = batch.Value!.Intents.Single(i => i.Verb == "compose-author-affix-slot").Operations
            .Single(o => o.EntityId is not null).EntityId!;
        Assert.Contains(slot, draft, StringComparison.Ordinal);
        var firstClass = batch.Value.Intents.First(i => i.Verb == "compose-author-inflection-class").Operations
            .Single(o => o.EntityId is not null).EntityId!;
        Assert.True(CountOf(draft, firstClass) >= 3, "the class id appears in its create, a parent link and a stem edit");
        var feature = batch.Value.Intents.Single(i => i.Verb == "compose-author-inflection-feature").Operations
            .First(o => o.EntityId is not null).EntityId!;
        Assert.Contains(feature, draft, StringComparison.Ordinal);
    }

    [Fact]
    public void ACopyAssignmentsFromLabelNamingASlotStagedEarlierInTheBatchIsResolved()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        var analysis = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId).Value;
        cache.Dispose();
        Assert.True(ProposalCommands.New(new(path, Version, DraftName, "Copy by label"), TestActors.Person).Succeeded);

        var batch = ProposalCommands.ComposeBatch(new(path, Version, DraftName, JsonSerializer.Serialize(new
        {
            intents = new object[]
            {
                new { verb = "compose-author-affix-slot", @as = "s1",
                      intent = new { category, name = "Number slot", ws = analysis, optional = true } },
                new { verb = "compose-author-affix-slot", @as = "s2",
                      intent = new { category, name = "Number twin", ws = analysis, optional = false, copyAssignmentsFrom = "@s1" } },
            },
        })), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
    }

    private static int CountOf(string text, string needle) =>
        (text.Length - text.Replace(needle, string.Empty, StringComparison.Ordinal).Length) / needle.Length;

    private static string DraftJson(string path)
    {
        var result = ProjectStoreCommand.Run(path, Version, (database, _) =>
            CommandOutcome<string>.Success(new ProposalRepository(database).GetDraft(DraftName).ProposalJson!));
        Assert.True(result.Succeeded, result.Refusal?.Message);
        return result.Value!;
    }
}
