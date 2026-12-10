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
          {"verb":"compose-author-phoneme","as":"b","intent":{"name":"b","representations":["b"],"features":[{"feature":"@voice","value":"@voice:values:plus"}]}},
          {"verb":"compose-author-phoneme","as":"p","intent":{"name":"p","representations":["p"],"features":[{"feature":"@voice","value":"@voice:values:minus"}]}},
          {"verb":"compose-author-natural-class","as":"voiced","intent":{"name":"voiced","abbreviation":"VCD","features":[{"feature":"@voice","value":"@voice:values:plus"}]}},
          {"verb":"compose-author-phonological-rule","intent":{"name":"after voiced","direction":"simultaneous",
            "input":[{"phoneme":"@b"}],"output":[{"phoneme":"@p"}],"left":[{"naturalClass":"@voiced"}],"right":[]}},
          {"verb":"compose-edit-phoneme-features","intent":{"target":"@p","set":[{"feature":"@voice","value":"@voice:values:plus"}]}}
        ]}
        """;

    [Fact]
    public void AFeatureEditOnAPhonemeMadeEarlierInTheBatchReportsTheRuleAndTheMembersBeforeAndAfter()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        Assert.True(ProposalCommands.New(new(path, Version, "feat", "Feature class")).Succeeded);

        var composed = ProposalCommands.ComposeBatch(new(path, Version, "feat", Batch));

        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        var related = composed.Value!.Intents[^1].RelatedObjects ?? [];
        var user = Assert.Single(related, item => item.Kind == NaturalClassMembershipChanges.ClassUserRuleKind);
        Assert.Matches(@"^uses class 'voiced': before \[b\], after \[(b p|p b)\]", Assert.Single(user.Where!));
    }
}
