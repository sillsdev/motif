using System.Collections.Immutable;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

public sealed partial class TrialReadingDeltaTests
{
    private static readonly ReadingFeatureValue Plural = new(ReadingFeatureRole.Inflection, [Id(7)], [Id(9)]);
    private static readonly ReadingFeatureValue Class5 = new(ReadingFeatureRole.Inflection, [Id(6)], [Id(5)]);

    // A stem followed by an affix of the given entry, MSA and allomorph numbers.
    private static ReadingSignature StemAffix(int stem, int affixEntry, int msa, int allomorph, params ReadingFeatureValue[] features) =>
        new([
            new ReadingMorpheme(Id(stem), Id(900001), [], ReadingSenseStatus.Resolved, Id(stem + 100), Id(stem + 200), null, true, null, []),
            new ReadingMorpheme(Id(affixEntry), Id(900002), [], ReadingSenseStatus.Resolved, Id(msa), Id(allomorph), null, false, null, [.. features]),
        ]);

    private static object Merge(int retired, int survivor) => new
    {
        operationId = CanonicalId.Mint("operation/").Value, kind = "lexical/lexEntry/merge", target = Id(retired),
        after = new { lexicon = Id(1), into = Id(survivor) },
    };

    private static string PublishMerge(string project, object[] operations, params ProposalCompareExports.FormSpec[] forms)
    {
        var id = "";
        var result = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, located) =>
        {
            id = ProposalCompareExports.AddTrial(database, located, forms, operations: operations);
            ProposalCompareExports.RecordCurrentBaseline(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(result.Succeeded, result.Refusal?.Message);
        return id;
    }

    private static ProposalCompareExports.FormSpec Swap(string word, ReadingSignature before, ReadingSignature after) =>
        new(word, [], []) { BeforeSignatures = [before], AfterSignatures = [after] };

    [Fact]
    public void ReadingsThatOnlyRenameTheRetiredEntryAreRemappedAndLeaveNoSwapNoManifestRow()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = PublishMerge(fixture.Project, [Merge(11, 12)],
            Swap("a", StemAffix(21, 11, 111, 211, Plural), StemAffix(21, 12, 112, 212, Plural)),
            Swap("b", StemAffix(22, 11, 111, 211, Plural), StemAffix(22, 12, 112, 212, Plural)),
            Swap("c", StemAffix(23, 11, 111, 211, Plural), StemAffix(23, 12, 112, 212, Plural)));
        var directory = Path.Combine(fixture.Root, "remap");

        var result = TrialReadingDelta.ReadAndWrite(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal), directory);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        var delta = result.Value!;
        Assert.Equal(3, delta.Counts.EntryMerged);
        Assert.Equal((0, 0, 0, 0, 0), (delta.Counts.Lost, delta.Counts.Gained, delta.Counts.Changed, delta.Counts.RetiredReadings, delta.Counts.AddedReadings));
        Assert.All(delta.Classes, item => Assert.Equal(0, item.Total));
        Assert.Empty(Rows(directory, "expect-retired.jsonl"));
        Assert.Empty(Rows(directory, "expect-added.jsonl"));
        Assert.Equal(0, delta.Manifests[0].Rows);
        Assert.Equal(3, System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(delta, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)))
            .RootElement.GetProperty("counts").GetProperty("entryMerged").GetInt64());
    }

    [Fact]
    public void ChainedMergesResolveToTheLastSurvivor()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = PublishMerge(fixture.Project, [Merge(11, 12), Merge(12, 13)],
            Swap("a", StemAffix(21, 11, 111, 211), StemAffix(21, 13, 113, 213)),
            Swap("b", StemAffix(22, 12, 112, 212), StemAffix(22, 13, 113, 213)));

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!;

        Assert.Equal(2, delta.Counts.EntryMerged);
        Assert.Equal((0, 0), (delta.Counts.RetiredReadings, delta.Counts.AddedReadings));
    }

    [Fact]
    public void ASurvivorMsaThatCarriesAnExtraFeatureIsAnEntryMergeRowGroupedByTheGainedFeature()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = PublishMerge(fixture.Project, [Merge(11, 12)],
            Swap("a", StemAffix(21, 11, 111, 211, Plural), StemAffix(21, 12, 112, 212, Plural, Class5)),
            Swap("b", StemAffix(22, 11, 111, 211, Plural), StemAffix(22, 12, 112, 212, Plural, Class5)),
            Swap("c", StemAffix(23, 11, 111, 211, Plural), StemAffix(23, 12, 112, 212, Plural)));
        var directory = Path.Combine(fixture.Root, "gain");

        var result = TrialReadingDelta.ReadAndWrite(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal), directory);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        var delta = result.Value!;
        Assert.Equal(1, delta.Counts.EntryMerged);
        foreach (var manifest in delta.Manifests)
        {
            Assert.Equal(2, manifest.Rows);
            Assert.Equal(2, manifest.ByMechanism.Single(item => item.Mechanism == "entry-merge").Rows);
            var group = Assert.Single(manifest.EntryMergeGroups);
            Assert.Equal($"+inflection {Id(6)}={Id(5)}", group.Change);
            Assert.Equal((2, 2, 2), (group.Rows, group.Readings, group.Words));
        }
        Assert.All(Rows(directory, "expect-retired.jsonl").Concat(Rows(directory, "expect-added.jsonl")),
            line => Assert.Contains("\"mechanism\": \"entry-merge\"", line, StringComparison.Ordinal));
    }

    [Fact]
    public void AnUnrelatedChangeInTheSameProposalStillShowsAndAMergedMorphemeThatAlsoChangesStemIsNotDropped()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = PublishMerge(fixture.Project, [Merge(11, 12)],
            Swap("same", StemAffix(21, 11, 111, 211), StemAffix(21, 12, 112, 212)),
            Swap("real", StemAffix(22, 31, 131, 231), StemAffix(22, 32, 132, 232)),
            Swap("stem", StemAffix(23, 11, 111, 211), StemAffix(24, 12, 112, 212)));

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!;

        Assert.Equal(1, delta.Counts.EntryMerged);
        Assert.Equal((2, 2), (delta.Counts.RetiredReadings, delta.Counts.AddedReadings));
        Assert.Equal(["real", "stem"], delta.Classes.Single(item => item.Class == "changed").Rows.Select(row => row.Word).Order());
    }

    [Fact]
    public void WithoutAMergeTheSameRenameStaysASwap()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = PublishMerge(fixture.Project, [],
            Swap("a", StemAffix(21, 11, 111, 211), StemAffix(21, 12, 112, 212)));

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!;

        Assert.Equal(0, delta.Counts.EntryMerged);
        Assert.Equal(1, delta.Counts.RetiredReadings);
    }
}
