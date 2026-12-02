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

    // A stem followed by an affix of the given entry, sense, MSA and allomorph numbers.
    private static ReadingSignature StemAffix(int stem, int affixEntry, int sense, int msa, int allomorph, params ReadingFeatureValue[] features) =>
        new([
            new ReadingMorpheme(Id(stem), Id(900001), [], ReadingSenseStatus.Resolved, Id(stem + 100), Id(stem + 200), null, true, null, []),
            new ReadingMorpheme(Id(affixEntry), Id(sense), [], ReadingSenseStatus.Resolved, Id(msa), Id(allomorph), null, false, null, [.. features]),
        ]);

    private static object Merge(int retired, int survivor) => new
    {
        operationId = CanonicalId.Mint("operation/").Value, kind = "lexical/lexEntry/merge", target = Id(retired),
        after = new { lexicon = Id(1), into = Id(survivor) },
    };

    // What the merge recorded: each absorbed sense, MSA and allomorph with its survivor.
    private static System.Text.Json.JsonElement Recorded(int retired, int survivor, (int From, int To)[]? msas = null, (int From, int To)[]? allomorphs = null)
    {
        Dictionary<string, string> Table((int From, int To)[]? pairs) => (pairs ?? []).ToDictionary(pair => Id(pair.From), pair => Id(pair.To));
        return System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            entry = Id(retired), into = Id(survivor), msas = Table(msas), allomorphs = Table(allomorphs),
        });
    }

    private static string PublishMerge(string project, object[] operations, System.Text.Json.JsonElement[]? recorded,
        params ProposalCompareExports.FormSpec[] forms) => PublishMerge(project, operations, recorded, null, forms);

    private static string PublishMerge(string project, object[] operations, System.Text.Json.JsonElement[]? recorded,
        string[]? gain, params ProposalCompareExports.FormSpec[] forms)
    {
        var id = "";
        var result = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, located) =>
        {
            id = ProposalCompareExports.AddTrial(database, located, forms, operations: operations, entryMerges: recorded, expectedGain: gain);
            ProposalCompareExports.RecordCurrentBaseline(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(result.Succeeded, result.Refusal?.Message);
        return id;
    }

    private static ProposalCompareExports.FormSpec Swap(string word, ReadingSignature before, ReadingSignature after) =>
        new(word, [], []) { BeforeSignatures = [before], AfterSignatures = [after] };

    // A merge that renames the entry and absorbs its MSA and allomorph.
    private static System.Text.Json.JsonElement[] AbsorbAll() =>
        [Recorded(11, 12, [(111, 112)], [(211, 212)])];

    [Fact]
    public void AGainTargetWhoseReadingOnlyWasRenamedByAnEntryMergeStaysAlreadyParsed()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = PublishMerge(fixture.Project, [Merge(11, 12)], AbsorbAll(), ["a", "fresh"],
            Swap("a", StemAffix(21, 11, 900002, 111, 211, Plural), StemAffix(21, 12, 900002, 112, 212, Plural)),
            Swap("fresh", StemAffix(24, 11, 900002, 111, 211, Plural), StemAffix(24, 11, 900002, 111, 211, Plural)) with { BeforeSignatures = [], AfterSignatures = [StemAffix(24, 12, 900002, 112, 212, Plural)] });

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!;

        Assert.Equal([new GainTarget("a", "already parsed"), new GainTarget("fresh", "gained")], delta.GainTargets);
    }

    [Fact]
    public void ReadingsThatOnlyRenameRecordedMergeIdsAreRemappedListedAndLeaveNoSwapNoManifestRow()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = PublishMerge(fixture.Project, [Merge(11, 12)], AbsorbAll(),
            Swap("a", StemAffix(21, 11, 900002, 111, 211, Plural), StemAffix(21, 12, 900002, 112, 212, Plural)),
            Swap("b", StemAffix(22, 11, 900002, 111, 211, Plural), StemAffix(22, 12, 900002, 112, 212, Plural)),
            Swap("c", StemAffix(23, 11, 900002, 111, 211, Plural), StemAffix(23, 12, 900002, 112, 212, Plural)));
        var directory = Path.Combine(fixture.Root, "remap");

        var result = TrialReadingDelta.ReadAndWrite(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal), directory);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        var delta = result.Value!;
        Assert.Equal(3, delta.Counts.EntryMerged);
        Assert.Equal((0, 0, 0, 0, 0), (delta.Counts.Lost, delta.Counts.Gained, delta.Counts.Changed, delta.Counts.RetiredReadings, delta.Counts.AddedReadings));
        Assert.All(delta.Classes, item => Assert.Equal(0, item.Total));
        Assert.Empty(Rows(directory, "expect-retired.jsonl"));
        Assert.Empty(Rows(directory, "expect-added.jsonl"));
        var remapped = Rows(directory, "remapped.jsonl");
        Assert.Equal(3, remapped.Length);
        Assert.All(remapped, line => Assert.Contains("\"retired\":", line, StringComparison.Ordinal));
        Assert.Equal((3L, 3L), (delta.Remapped!.Rows, delta.Remapped.Readings));
        Assert.StartsWith("sha256:", delta.Remapped.Digest, StringComparison.Ordinal);
        Assert.Equal(3, System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(delta, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)))
            .RootElement.GetProperty("counts").GetProperty("entryMerged").GetInt64());
    }

    [Fact]
    public void ChainedMergesResolveToTheLastSurvivor()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = PublishMerge(fixture.Project, [Merge(11, 12), Merge(12, 13)],
            [Recorded(11, 12, [(111, 112)], [(211, 212)]), Recorded(12, 13, [(112, 113)], [(212, 213)])],
            Swap("a", StemAffix(21, 11, 900002, 111, 211), StemAffix(21, 13, 900002, 113, 213)),
            Swap("b", StemAffix(22, 12, 900002, 112, 212), StemAffix(22, 13, 900002, 113, 213)));

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!;

        Assert.Equal(2, delta.Counts.EntryMerged);
        Assert.Equal((0, 0), (delta.Counts.RetiredReadings, delta.Counts.AddedReadings));
    }

    private static ReadingSignature AmbiguousAffix(int stem, int affixEntry, int[] senses, int msa, int allomorph) =>
        new([
            new ReadingMorpheme(Id(stem), Id(900001), [], ReadingSenseStatus.Resolved, Id(stem + 100), Id(stem + 200), null, true, null, []),
            new ReadingMorpheme(Id(affixEntry), null, [.. senses.Select(Id)], ReadingSenseStatus.Ambiguous, Id(msa), Id(allomorph), null, false, null, []),
        ]);

    [Fact]
    public void TrueDuplicatesThatLeaveTheSurvivorMsaWithTwoSensesAreKeptAsEntryMergeRowsGroupedBySense()
    {
        using var fixture = new ReviewAcceptanceFixture();
        // X (111) is absorbed into Y (112); sense 900002 moves, so Y lists it beside 900012.
        var proposal = PublishMerge(fixture.Project, [Merge(11, 12)], AbsorbAll(),
            Swap("a", StemAffix(21, 11, 900002, 111, 211), AmbiguousAffix(21, 12, [900002, 900012], 112, 212)),
            Swap("b", StemAffix(22, 11, 900002, 111, 211), AmbiguousAffix(22, 12, [900002, 900012], 112, 212)));
        var directory = Path.Combine(fixture.Root, "dup");

        var delta = TrialReadingDelta.ReadAndWrite(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal), directory).Value!;

        Assert.Equal(0, delta.Counts.EntryMerged);
        Assert.Equal((2, 2), (delta.Counts.RetiredReadings, delta.Counts.AddedReadings));
        foreach (var manifest in delta.Manifests)
        {
            Assert.Equal(2, manifest.ByMechanism.Single(item => item.Mechanism == "entry-merge").Rows);
            var group = Assert.Single(manifest.EntryMergeGroups);
            Assert.Equal($"sense now ambiguous between {Id(900002)} and {Id(900012)}", group.Change);
            Assert.Equal((2, 2, 2), (group.Rows, group.Readings, group.Words));
        }
        Assert.All(Rows(directory, "expect-added.jsonl"), line => Assert.Contains("\"mechanism\": \"entry-merge\"", line, StringComparison.Ordinal));
    }

    private static object SenseMerge(int retired, int survivor, int owner) => new
    {
        operationId = CanonicalId.Mint("operation/").Value, kind = "lexical/lexSense/merge", target = Id(retired),
        after = new { owner = Id(owner), topLevel = true, into = Id(survivor), force = false },
    };

    private static System.Text.Json.JsonElement RecordedSense(int entry, int retired, int survivor) =>
        System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            entry = Id(entry), into = Id(entry), msas = new Dictionary<string, string>(),
            allomorphs = new Dictionary<string, string>(), senses = new Dictionary<string, string> { [Id(retired)] = Id(survivor) },
        });

    [Fact]
    public void MergingTheDuplicateSensesInTheSameProposalLeavesNoEntryMergeGroupAndDropsTheRenames()
    {
        using var fixture = new ReviewAcceptanceFixture();
        // X (11) is absorbed into Y (12) and its sense 900002 into Y's sense 900012, so the Reading is only renamed.
        var proposal = PublishMerge(fixture.Project, [Merge(11, 12), SenseMerge(900002, 900012, 12)],
            [.. AbsorbAll(), RecordedSense(12, 900002, 900012)],
            Swap("a", StemAffix(21, 11, 900002, 111, 211), StemAffix(21, 12, 900012, 112, 212)),
            Swap("b", StemAffix(22, 11, 900002, 111, 211), StemAffix(22, 12, 900012, 112, 212)));
        var directory = Path.Combine(fixture.Root, "senses");

        var delta = TrialReadingDelta.ReadAndWrite(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal), directory).Value!;

        Assert.Equal(2, delta.Counts.EntryMerged);
        Assert.Equal((0, 0), (delta.Counts.RetiredReadings, delta.Counts.AddedReadings));
        Assert.All(delta.Manifests, manifest => Assert.Empty(manifest.EntryMergeGroups));
        Assert.Equal(2, Rows(directory, "remapped.jsonl").Length);
    }

    [Fact]
    public void AForcedSenseMergeRecordsNoPairSoItsChangedRowsStay()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = PublishMerge(fixture.Project, [SenseMerge(900002, 900012, 12)],
            [Recorded(12, 12)],
            Swap("a", AmbiguousAffix(21, 12, [900002, 900012], 112, 212), StemAffix(21, 12, 900012, 112, 212)));

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!;

        Assert.Equal(0, delta.Counts.EntryMerged);
        Assert.Equal((1, 1), (delta.Counts.RetiredReadings, delta.Counts.AddedReadings));
    }

    [Fact]
    public void ASenseOnlyProposalNeverLabelsAKeptRowEntryMerge()
    {
        using var fixture = new ReviewAcceptanceFixture();
        // S 900002 merges into 900012 while the Proposal also adds 900013 under the same analysis.
        var proposal = PublishMerge(fixture.Project, [SenseMerge(900002, 900012, 12)],
            [RecordedSense(12, 900002, 900012)],
            Swap("a", StemAffix(21, 12, 900002, 112, 212), AmbiguousAffix(21, 12, [900012, 900013], 112, 212)));
        var directory = Path.Combine(fixture.Root, "senseonly");

        var delta = TrialReadingDelta.ReadAndWrite(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal), directory).Value!;

        Assert.Equal((1, 1), (delta.Counts.RetiredReadings, delta.Counts.AddedReadings));
        Assert.All(delta.Manifests, manifest => Assert.Empty(manifest.EntryMergeGroups));
        Assert.All(Rows(directory, "expect-added.jsonl"), line => Assert.DoesNotContain("entry-merge", line, StringComparison.Ordinal));
    }

    [Fact]
    public void ASenseMergeThatLeavesTheAnalysisUnrecordedStillShowsTheChange()
    {
        using var fixture = new ReviewAcceptanceFixture();
        // Analyses 111 and 112 differ and no analysis pair is recorded, so the Reading is a change.
        var proposal = PublishMerge(fixture.Project, [SenseMerge(900002, 900012, 12)],
            [RecordedSense(12, 900002, 900012)],
            Swap("a", StemAffix(21, 12, 900002, 111, 211), StemAffix(21, 12, 900012, 112, 212)));

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!;

        Assert.Equal(0, delta.Counts.EntryMerged);
        Assert.Equal((1, 1), (delta.Counts.RetiredReadings, delta.Counts.AddedReadings));
    }

    [Fact]
    public void AnAmbiguousReadingWhoseCandidatesAreMergedBecomesTheResolvedSense()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = PublishMerge(fixture.Project, [SenseMerge(900002, 900012, 12)],
            [RecordedSense(12, 900002, 900012)],
            Swap("a", AmbiguousAffix(21, 12, [900002, 900012], 112, 212), StemAffix(21, 12, 900012, 112, 212)));

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!;

        Assert.Equal(1, delta.Counts.EntryMerged);
        Assert.Equal((0, 0), (delta.Counts.RetiredReadings, delta.Counts.AddedReadings));
    }

    [Fact]
    public void AFeatureDifferenceOnAMergedMorphemeIsNeverAnEntryMergeRow()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = PublishMerge(fixture.Project, [Merge(11, 12)], AbsorbAll(),
            Swap("a", StemAffix(21, 11, 900002, 111, 211, Plural), StemAffix(21, 12, 900002, 112, 212, Plural, Class5)));
        var directory = Path.Combine(fixture.Root, "feature");

        var delta = TrialReadingDelta.ReadAndWrite(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal), directory).Value!;

        Assert.Equal(0, delta.Counts.EntryMerged);
        Assert.Equal((1, 1), (delta.Counts.RetiredReadings, delta.Counts.AddedReadings));
        Assert.All(delta.Manifests, manifest => Assert.Empty(manifest.EntryMergeGroups));
        Assert.All(Rows(directory, "expect-added.jsonl"), line => Assert.DoesNotContain("entry-merge", line, StringComparison.Ordinal));
    }

    [Fact]
    public void AnUnrelatedChangeInTheSameProposalStillShowsAndAMergedMorphemeThatAlsoChangesStemIsNotDropped()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = PublishMerge(fixture.Project, [Merge(11, 12)], AbsorbAll(),
            Swap("same", StemAffix(21, 11, 900002, 111, 211), StemAffix(21, 12, 900002, 112, 212)),
            Swap("real", StemAffix(22, 31, 900031, 131, 231), StemAffix(22, 32, 900031, 132, 232)),
            Swap("stem", StemAffix(23, 11, 900002, 111, 211), StemAffix(24, 12, 900002, 112, 212)));

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!;

        Assert.Equal(1, delta.Counts.EntryMerged);
        Assert.Equal((2, 2), (delta.Counts.RetiredReadings, delta.Counts.AddedReadings));
        Assert.Equal(["real", "stem"], delta.Classes.Single(item => item.Class == "changed").Rows.Select(row => row.Word).Order());
    }

    [Fact]
    public void ASlotRetargetOnTheMergedEntryInTheSameProposalIsNeverDroppedNorCalledAnEntryMerge()
    {
        using var fixture = new ReviewAcceptanceFixture();
        // The merge absorbs MSA 111 into 112; the Proposal also retargets the sense to MSA 150.
        var proposal = PublishMerge(fixture.Project, [Merge(11, 12)], AbsorbAll(),
            Swap("a", StemAffix(21, 11, 900002, 111, 211, Plural), StemAffix(21, 12, 900002, 150, 212, Plural)));
        var directory = Path.Combine(fixture.Root, "retarget");

        var delta = TrialReadingDelta.ReadAndWrite(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal), directory).Value!;

        Assert.Equal(0, delta.Counts.EntryMerged);
        Assert.Equal((1, 1), (delta.Counts.RetiredReadings, delta.Counts.AddedReadings));
        Assert.Empty(Rows(directory, "remapped.jsonl"));
        Assert.All(Rows(directory, "expect-retired.jsonl").Concat(Rows(directory, "expect-added.jsonl")),
            line => Assert.Contains("\"mechanism\": \"msa-retarget\"", line, StringComparison.Ordinal));
    }

    [Fact]
    public void AnAllomorphChangeOnTheMergedEntryInTheSameProposalIsNeverDropped()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = PublishMerge(fixture.Project, [Merge(11, 12)], AbsorbAll(),
            Swap("a", StemAffix(21, 11, 900002, 111, 211), StemAffix(21, 12, 900002, 112, 250)));
        var directory = Path.Combine(fixture.Root, "allomorph");

        var delta = TrialReadingDelta.ReadAndWrite(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal), directory).Value!;

        Assert.Equal(0, delta.Counts.EntryMerged);
        Assert.Equal((1, 1), (delta.Counts.RetiredReadings, delta.Counts.AddedReadings));
        Assert.All(Rows(directory, "expect-retired.jsonl").Concat(Rows(directory, "expect-added.jsonl")),
            line => Assert.Contains("\"mechanism\": \"allomorph-change\"", line, StringComparison.Ordinal));
    }

    [Fact]
    public void ATrialWithNoRecordedMergeDropsNothingAndReportsTheLimitation()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = PublishMerge(fixture.Project, [Merge(11, 12)], null,
            Swap("a", StemAffix(21, 11, 900002, 111, 211), StemAffix(21, 12, 900002, 112, 212)));

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!;

        Assert.Equal(0, delta.Counts.EntryMerged);
        Assert.Equal((1, 1), (delta.Counts.RetiredReadings, delta.Counts.AddedReadings));
        Assert.Contains("entry-merges-unrecorded", delta.Limitations);
    }

    [Fact]
    public void DeletingAnEntryAndReslottingASurvivorDropsNothingBecauseNoMergeWasRecorded()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var remove = new { operationId = CanonicalId.Mint("operation/").Value, kind = "lexical/lexEntry/remove", target = Id(11) };
        var reslot = new { operationId = CanonicalId.Mint("operation/").Value, kind = "grammar/moInflAffMsa/addRefSlots", target = Id(112) };
        var proposal = PublishMerge(fixture.Project, [remove, reslot], [],
            Swap("a", StemAffix(21, 11, 900002, 111, 211), StemAffix(21, 12, 900002, 112, 212)));
        var directory = Path.Combine(fixture.Root, "delete");

        var delta = TrialReadingDelta.ReadAndWrite(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal), directory).Value!;

        Assert.Equal(0, delta.Counts.EntryMerged);
        Assert.Equal((1, 1), (delta.Counts.RetiredReadings, delta.Counts.AddedReadings));
        Assert.Empty(Rows(directory, "remapped.jsonl"));
        Assert.All(Rows(directory, "expect-retired.jsonl"), line => Assert.Contains("\"mechanism\": \"reanalysis\"", line, StringComparison.Ordinal));
    }

    [Fact]
    public void WithoutAMergeTheSameRenameStaysASwap()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = PublishMerge(fixture.Project, [], null,
            Swap("a", StemAffix(21, 11, 900002, 111, 211), StemAffix(21, 12, 900002, 112, 212)));

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!;

        Assert.Equal(0, delta.Counts.EntryMerged);
        Assert.Equal(1, delta.Counts.RetiredReadings);
        Assert.DoesNotContain("entry-merges-unrecorded", delta.Limitations);
    }
}
