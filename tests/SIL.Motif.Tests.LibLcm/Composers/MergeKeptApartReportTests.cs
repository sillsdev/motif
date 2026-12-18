using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Projection;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// An entry merge whose forms differ in morph type keeps them apart; the concise Dry Run and a validate-only
/// <c>compose-batch</c> both say so, where only the detailed effects used to (sillsdev/motif#1111).
/// </summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class MergeKeptApartReportTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";

    private static (CanonicalId Entry, CanonicalId Form) AddAffix(LcmCache cache, string form, CanonicalId category, Guid morphType)
    {
        var proposal = ApplyOps(cache, AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(form,
            Vern(cache), MorphType(morphType), form, Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, category))));
        return (Created(proposal, LexDbEntriesOperationKinds.Create),
            Created(proposal, LexEntryLexemeFormOperationKinds.CreateLexemeForm));
    }

    [Fact]
    public void ADryRunOfAMergeAcrossMorphTypesWarnsAndCountsTheKeptApartPair()
    {
        using var cache = pristine.NewScratch();
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var prefix = AddAffix(cache, "an", category, MoMorphTypeTags.kguidMorphPrefix);
        var suffix = AddAffix(cache, "an", category, MoMorphTypeTags.kguidMorphSuffix);

        var proposal = Proposal(MergeLexicalEntriesComposer.Build(cache, new(suffix.Entry, prefix.Entry)));
        var projection = DryRunProjectionBuilder.Build("p", ScratchDryRun.Of(cache, proposal), proposal);

        var warning = Assert.Single(projection.Warnings, text => text.StartsWith(DryRunWarningMarkers.KeptApart, StringComparison.Ordinal));
        Assert.Contains("MorphType", warning, StringComparison.Ordinal);
        var summary = projection.EffectsSummary;
        Assert.True(summary.WarningCount >= 1);
        var kept = Assert.IsType<KeptApartSummary>(summary.KeptApart);
        Assert.Equal(1, kept.Count);
        var pair = Assert.Single(kept.Pairs);
        Assert.Equal("an", pair.Text);
        Assert.Contains("MorphType", pair.Differ);
        Assert.Equal(suffix.Entry.Value, pair.MergedEntry);
        Assert.Equal(prefix.Entry.Value, pair.IntoEntry);
        Assert.Equal(new[] { prefix.Form.Value, suffix.Form.Value }.Order(StringComparer.Ordinal), pair.Forms.Order(StringComparer.Ordinal));
        var json = ProjectionJson.ToNode(projection)!["effectsSummary"]!["keptApart"]!;
        Assert.Equal(1, json["count"]!.GetValue<int>());
    }

    [Fact]
    public void ADryRunOfAMergeOfTrueDuplicatesSaysNothingAboutKeptApart()
    {
        using var cache = pristine.NewScratch();
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var first = AddAffix(cache, "an", category, MoMorphTypeTags.kguidMorphPrefix);
        var second = AddAffix(cache, "an", category, MoMorphTypeTags.kguidMorphPrefix);

        var proposal = Proposal(MergeLexicalEntriesComposer.Build(cache, new(second.Entry, first.Entry)));
        var projection = DryRunProjectionBuilder.Build("p", ScratchDryRun.Of(cache, proposal), proposal);

        Assert.Null(projection.EffectsSummary.KeptApart);
        Assert.DoesNotContain(projection.Warnings, text => text.StartsWith(DryRunWarningMarkers.KeptApart, StringComparison.Ordinal));
    }

    [Fact]
    public void TheBaselineNoteNamesAtMostFiveTargetsAndCountsTheRest()
    {
        using var cache = pristine.NewScratch();
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var first = AddAffix(cache, "an", category, MoMorphTypeTags.kguidMorphPrefix);
        var second = AddAffix(cache, "an", category, MoMorphTypeTags.kguidMorphPrefix);
        var third = AddAffix(cache, "an", category, MoMorphTypeTags.kguidMorphPrefix);

        var proposal = Proposal([.. MergeLexicalEntriesComposer.Build(cache, new(second.Entry, first.Entry)),
            .. MergeLexicalEntriesComposer.Build(cache, new(third.Entry, first.Entry))]);
        var note = ScratchDryRun.Of(cache, proposal).BaselineNote;

        var ids = note[(note.IndexOf("object(s): ", StringComparison.Ordinal) + "object(s): ".Length)..];
        Assert.True(System.Text.RegularExpressions.Regex.IsMatch(ids, @"^([A-Za-z0-9_-]{22}, ){4}[A-Za-z0-9_-]{22}, and \d+ more\)\.$"), note);
    }

    [Fact]
    public void TwoMergesGiveTwoWarningsAndEachNamesAtMostThreePairs()
    {
        using var cache = pristine.NewScratch();
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var prefixAn = AddAffix(cache, "an", category, MoMorphTypeTags.kguidMorphPrefix);
        var suffixAn = AddAffix(cache, "an", category, MoMorphTypeTags.kguidMorphSuffix);
        var prefixBo = AddAffix(cache, "bo", category, MoMorphTypeTags.kguidMorphPrefix);
        var suffixBo = AddAffix(cache, "bo", category, MoMorphTypeTags.kguidMorphSuffix);

        var proposal = Proposal([.. MergeLexicalEntriesComposer.Build(cache, new(suffixAn.Entry, prefixAn.Entry)),
            .. MergeLexicalEntriesComposer.Build(cache, new(suffixBo.Entry, prefixBo.Entry))]);
        var projection = DryRunProjectionBuilder.Build("p", ScratchDryRun.Of(cache, proposal), proposal);

        Assert.Equal(2, projection.Warnings.Count(text => text.StartsWith(DryRunWarningMarkers.KeptApart, StringComparison.Ordinal)));
        Assert.Equal(2, projection.EffectsSummary.KeptApart!.Count);
        var many = Enumerable.Range(0, 5).Select(index => new KeptApartPair("m", "h", "i", "h", "t" + index, ["a", "b"], ["MorphType"])).ToArray();
        var text = KeptApartPair.DescribeAll(many);
        Assert.Contains("keeps 5 form pair(s)", text, StringComparison.Ordinal);
        Assert.Contains("and 2 more", text, StringComparison.Ordinal);
        Assert.DoesNotContain("'t3'", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AValidateOnlyBatchOfAMergeAcrossMorphTypesRaisesTheKeptApartAdvisory()
    {
        string path;
        CanonicalId prefixEntry, suffixEntry;
        using (var cache = pristine.NewScratch())
        {
            var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
            prefixEntry = AddAffix(cache, "an", category, MoMorphTypeTags.kguidMorphPrefix).Entry;
            suffixEntry = AddAffix(cache, "an", category, MoMorphTypeTags.kguidMorphSuffix).Entry;
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }
        Assert.True(ProposalCommands.New(new(path, Version, "merges", "Merge across morph types"), TestActors.Person).Succeeded);

        var intents = JsonSerializer.Serialize(new
        {
            intents = new[]
            {
                new { verb = "compose-merge-lexical-entries", intent = new { entry = suffixEntry.Value, into = prefixEntry.Value } },
            },
        });
        var outcome = ProposalCommands.ComposeBatch(new(path, Version, "merges", intents, null, true), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.True(outcome.Value!.Validated);
        var advisory = Assert.Single(outcome.Value.Advisories!, item => item.Code == ComposeAdvisoryCodes.KeptApart);
        Assert.Equal([0], advisory.Intents);
        Assert.Contains("MorphType", advisory.Message, StringComparison.Ordinal);
        Assert.Contains("1 form pair(s)", advisory.Message, StringComparison.Ordinal);
    }
}
