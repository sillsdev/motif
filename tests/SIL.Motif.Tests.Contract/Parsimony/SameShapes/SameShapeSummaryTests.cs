using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Parsimony.SameShapes;
using SIL.Motif.Contract.Review;
using Xunit;

namespace SIL.Motif.Tests.Contract.Parsimony.SameShapes;

public sealed class SameShapeSummaryTests
{
    private static List<AddedObjectShape> Shapes(int n) =>
        [.. Enumerable.Range(0, n).Select(i =>
            new AddedObjectShape($"v{i}", "free", ["e"], [], StringCorrespondence.Of("kata" + i + "a", "kata" + i + "-")))];

    [Fact]
    public void FiveSameShapeVariantsAreOneGroupAndFourAreNone()
    {
        Assert.Equal(5, Assert.Single(SameShapeSummary.Create(Shapes(5)).Groups).Count);
        Assert.Empty(SameShapeSummary.Create(Shapes(4)).Groups);
    }

    [Fact]
    public void AStoredSummaryWithMembersThisOneDroppedStillReads()
    {
        const string stored = """
            {"threshold":5,"shapesEvaluated":5,"optedIn":false,"hold":false,
             "groups":[{"shapeKey":"s","count":5,"sampleObjectIds":["a"],"attemptRecorded":false}]}
            """;
        var summary = JsonSerializer.Deserialize<SameShapeSummary>(stored, ReviewJson.Options)!;
        Assert.Equal("s", Assert.Single(summary.Groups).ShapeKey);
    }

    [Theory]
    [InlineData("alternation-family", ParsimonyGroupKind.AlternationFamily)]
    [InlineData("allomorph-duplicate-forms", ParsimonyGroupKind.AllomorphDuplicateForms)]
    [InlineData("exception-feature", ParsimonyGroupKind.ExceptionFeature)]
    [InlineData("duplicate-entries", ParsimonyGroupKind.DuplicateEntries)]
    [InlineData("tag-polarity", ParsimonyGroupKind.TagPolarity)]
    [InlineData("variant-same-shape", ParsimonyGroupKind.VariantSameShape)]
    public void GroupKindNamesWrittenBeforeTheNewKindsStillReadAndTheNewOnesRoundTrip(string name, ParsimonyGroupKind kind)
    {
        // New kinds are appended with explicit names, so an older report's text and ordinals are unchanged.
        Assert.Equal(kind, JsonSerializer.Deserialize<ParsimonyGroupKind>($"\"{name}\"", MotifJson.CreateOptions()));
        Assert.Equal($"\"{name}\"", JsonSerializer.Serialize(kind, MotifJson.CreateOptions()));
        Assert.True((int)ParsimonyGroupKind.DuplicateEntries < (int)ParsimonyGroupKind.TagPolarity);
    }
}
