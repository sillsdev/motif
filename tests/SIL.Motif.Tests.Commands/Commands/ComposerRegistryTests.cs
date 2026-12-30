using SIL.Motif.Commands;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Trait("MotifTestLevel", "Unit")]
public sealed class ComposerRegistryTests
{
    [Fact]
    public void TheRegistryHoldsAllComposersAsTypedDefinitions()
    {
        var verbs = ProposalCommands.DraftComposers.Keys;
        Assert.NotEmpty(ProposalCommands.DraftComposers);
        Assert.Equal(ComposerDefinitions.All.Count, ProposalCommands.DraftComposers.Count);
        Assert.Contains("compose-author-feature-value", verbs);
        Assert.Contains("compose-author-phoneme", verbs);
        Assert.Contains("compose-author-text", verbs);
        Assert.Contains("compose-edit-analysis-decision", verbs);
        Assert.Equal("AuthorFeatureValue", ProposalCommands.DraftComposers["compose-author-feature-value"].Composer);
        Assert.Equal(verbs.Count(), verbs.Distinct(StringComparer.Ordinal).Count());
        Assert.All(ProposalCommands.DraftComposers, pair =>
        {
            Assert.Equal(pair.Key, pair.Value.Verb);
            Assert.Contains(pair.Value, ComposerDefinitions.All);
            Assert.NotNull(pair.Value.Shape);
            Assert.NotNull(pair.Value.Exposure);
        });
    }

    [Fact]
    public void TwoTypedDefinitionsOfOneVerbThrowAtConstruction()
    {
        var definition = new AuthorFeatureValueDefinition();
        Assert.Throws<InvalidOperationException>(() => ComposerRegistry.Build([definition, definition]));
    }

    [Theory]
    [InlineData("compose-author-feature-value", "motif_add_feature_value")]
    [InlineData("compose-edit-natural-class", "motif_edit_natural_class")]
    [InlineData("compose-author-affix-slot", "motif_add_affix_slot")]
    public void TheToolNameFollowsTheVerb(string verb, string tool) =>
        Assert.Equal(tool, SIL.Motif.Commands.Catalog.ComposerDescriptor.ToolNameFor(verb));

    [Fact]
    public void AVerbOutsideTheNamingRuleNeedsAnExplicitToolName() =>
        Assert.Throws<InvalidOperationException>(() =>
            SIL.Motif.Commands.Catalog.ComposerDescriptor.ToolNameFor("order-allomorphs"));
}
