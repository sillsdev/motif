using SIL.Motif.Commands;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>The feature-edit membership report reaches the compose response, including for ids made earlier in the same batch.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class FeatureClassMembershipComposeTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";

    private const string Batch = """
        {"intents":[
          {"verb":"compose-author-phonological-feature","as":"voice","intent":{"name":"voice","values":[{"name":"plus"},{"name":"minus"}]}},
          {"verb":"compose-author-phonological-feature","as":"nasal","intent":{"name":"nasal","values":[{"name":"plus"},{"name":"minus"}]}},
          {"verb":"compose-author-phoneme","as":"b","intent":{"name":"b","representations":["b"],"features":[{"feature":"@voice","value":"@voice:values:plus"}]}},
          {"verb":"compose-author-phoneme","as":"a","intent":{"name":"a","representations":["a"]}},
          {"verb":"compose-author-phoneme","as":"p","intent":{"name":"p","representations":["p"],"features":[{"feature":"@voice","value":"@voice:values:minus"}]}},
          {"verb":"compose-author-natural-class","as":"voiced","intent":{"name":"voiced","abbreviation":"VCD","features":[{"feature":"@voice","value":"@voice:values:plus"}]}},
          {"verb":"compose-author-phonological-rule","intent":{"name":"devoice","direction":"simultaneous",
            "input":[{"naturalClass":"@voiced"}],"output":[{"change":[{"feature":"@voice","value":"@voice:values:minus"}]}],"left":[],"right":[{"boundary":"morpheme"}]}},
          {"verb":"compose-edit-natural-class-features","intent":{"target":"@voiced","set":[{"feature":"@nasal","value":"@nasal:values:plus"}]}}
        ]}
        """;

    [Fact]
    public void AFeatureEditOnAClassMadeEarlierInTheBatchReportsTheRuleAndTheMembersBeforeAndAfter()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        Assert.True(ProposalCommands.New(new(path, Version, "feat", "Feature class"), TestActors.Person).Succeeded);

        var composed = ProposalCommands.ComposeBatch(new(path, Version, "feat", Batch), TestActors.Person);

        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        var related = composed.Value!.Intents[^1].RelatedObjects ?? [];
        var user = Assert.Single(related, item => item.Kind == NaturalClassMembershipChanges.ClassUserRuleKind);
        var line = Assert.Single(user.Where!);
        Assert.StartsWith("uses class 'voiced': before [b], after []; underspecified after [", line);
        Assert.Contains("b (nasal)", line);
    }
}
