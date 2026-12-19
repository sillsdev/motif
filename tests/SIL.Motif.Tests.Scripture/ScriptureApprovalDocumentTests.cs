using SIL.Motif.Runner.Operations;
using Xunit;

namespace SIL.Motif.Tests.Scripture;

public sealed class ScriptureApprovalDocumentTests
{
    private static readonly Guid A = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid B = Guid.Parse("22222222-2222-2222-2222-222222222222");

    [Fact]
    public void ADocumentKeepsLocationsInNumericOrderAndAnOccurrenceHasAtMostOneAnalysis()
    {
        var document = new ScriptureApprovalDocument();
        document.Set("MAT 5:10#1", new(B, "v10", "w", "s"));
        document.Set("MAT 5:3#10", new(A, "v3", "x", "s"));
        document.Set("MAT 5:3#2", new(A, "v3", "lamp", "s"));
        document.Set("MAT 5:3#2", new(B, "v3", "lamp", "s"));

        Assert.Equal(["MAT 5:3#2", "MAT 5:3#10", "MAT 5:10#1"], document.Approvals.Keys);
        Assert.Equal(B, document.Approvals["MAT 5:3#2"].Analysis);
        Assert.True(document.Remove("MAT 5:3#2"));
        Assert.False(document.Remove("MAT 5:3#2"));
    }

    private static readonly Guid Source = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid Ours = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid Theirs = Guid.Parse("55555555-5555-5555-5555-555555555555");

    [Fact]
    public void ABlobRoundTripsInLocationOrderWithClearsAndSettleRecords()
    {
        var blob = new ScriptureApprovalBlob(Source, "MAT 5", Ours);
        blob.Set(new("MAT 5:10#1", null, "0000000a", [new(Theirs, "0000000b")]));
        blob.Set(new("MAT 5:3#2", new(A, "v3", "lamp", "s"), "0000000c", []));

        var text = blob.Serialize();

        Assert.Equal("motif-approvals\t1\nsource\t33333333-3333-3333-3333-333333333333\npassage\tMAT 5\n" +
            "installation\t44444444-4444-4444-4444-444444444444\n" +
            "MAT 5:3#2\t11111111-1111-1111-1111-111111111111\tv3\tlamp\ts\t0000000c\t\n" +
            "MAT 5:10#1\t\t\t\t\t0000000a\t55555555555555555555555555555555:0000000b", text);
        var read = ScriptureApprovalBlob.Parse(text);
        Assert.Equal((Source, "MAT 5", Ours), (read.Source, read.Passage, read.Installation));
        Assert.Equal(blob.Entries.Keys, read.Entries.Keys);
        Assert.All(blob.Entries, pair => Assert.True(pair.Value.SaysTheSame(read.Entries[pair.Key])));
        Assert.Equal(text, read.Serialize());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not approvals")]
    [InlineData("motif-approvals\t2\nsource\t33333333-3333-3333-3333-333333333333\npassage\tMAT 5\ninstallation\t44444444-4444-4444-4444-444444444444")]
    [InlineData("motif-approvals\t1\nsource\tnope\npassage\tMAT 5\ninstallation\t44444444-4444-4444-4444-444444444444")]
    [InlineData("motif-approvals\t1\nsource\t33333333-3333-3333-3333-333333333333\npassage\tMAT\ninstallation\t44444444-4444-4444-4444-444444444444")]
    [InlineData("motif-approvals\t1\nsource\t33333333-3333-3333-3333-333333333333\npassage\tMAT 5\ninstallation\t44444444-4444-4444-4444-444444444444\nMAT 6:1#1\t\t\t\t\tx\t")]
    [InlineData("motif-approvals\t1\nsource\t33333333-3333-3333-3333-333333333333\npassage\tMAT 5\ninstallation\t44444444-4444-4444-4444-444444444444\nMAT 5:1#1\tnope\tv\tw\ts\tx\t")]
    [InlineData("motif-approvals\t1\nsource\t33333333-3333-3333-3333-333333333333\npassage\tMAT 5\ninstallation\t44444444-4444-4444-4444-444444444444\nMAT 5:1#1\t\t\t\t\t\t")]
    [InlineData("motif-approvals\t1\nsource\t33333333-3333-3333-3333-333333333333\npassage\tMAT 5\ninstallation\t44444444-4444-4444-4444-444444444444\nMAT 5:1#1\t\t\t\t\tx\tbad")]
    public void TextThatIsNotABlobIsAFormatErrorNeverNothing(string? text) =>
        Assert.Throws<FormatException>(() => ScriptureApprovalBlob.Parse(text));

    [Fact]
    public void AnEntryNamedByAnySettleRecordAtItsOccurrenceNoLongerStands()
    {
        var ours = new ScriptureApprovalBlob(Source, "MAT 5", Ours);
        var theirs = new ScriptureApprovalBlob(Source, "MAT 5", Theirs);
        theirs.Set(new("MAT 5:3#2", new(A, "v", "w", "s"), "t1", []));
        ours.Set(new("MAT 5:3#2", new(B, "v", "w", "s"), "o1", []));

        Assert.Equal(2, ScriptureApprovalBlob.Standing([ours, theirs], "MAT 5:3#2").Count);

        ours.Set(new("MAT 5:3#2", new(B, "v", "w", "s"), "o2", [new(Theirs, "t1")]));
        Assert.Equal(Ours, Assert.Single(ScriptureApprovalBlob.Standing([ours, theirs], "MAT 5:3#2")).Installation);

        // A later approval by the overruled installation has a new stamp, so it stands again beside the settled one.
        theirs.Set(new("MAT 5:3#2", new(A, "v", "w", "s"), "t2", []));
        Assert.Equal(2, ScriptureApprovalBlob.Standing([ours, theirs], "MAT 5:3#2").Count);
        Assert.Empty(ScriptureApprovalBlob.Standing([ours, theirs], "MAT 5:4#1"));
    }

    [Theory]
    [InlineData("MAT 5:3#2", true)]
    [InlineData("1CO 13:4#10", true)]
    [InlineData("MAT 5:3", false)]
    [InlineData("mat 5:3#2", false)]
    [InlineData("MAT 5:3#x", false)]
    [InlineData(null, false)]
    public void AnchorsHaveOneShape(string? anchor, bool expected) =>
        Assert.Equal(expected, ScriptureApprovalDocument.IsAnchor(anchor));

    [Fact]
    public void PassageAndVerseAreReadFromTheLocation()
    {
        Assert.Equal("MAT 5", ScriptureApprovalDocument.PassageOf("MAT 5:3#2"));
        Assert.Equal("MAT 5:3", ScriptureApprovalDocument.VerseOf("MAT 5:3#2"));
        Assert.Throws<FormatException>(() => ScriptureApprovalDocument.PassageOf("MAT 5"));
    }

    [Fact]
    public void AnApprovalsItemGuidIsStableAndDiffersBySourcePassageAndInstallation()
    {
        var item = ScriptureApprovalFields.ItemGuid(Source, "MAT 5", Ours);

        Assert.Equal(item, ScriptureApprovalFields.ItemGuid(Source, "MAT 5", Ours));
        Assert.NotEqual(item, ScriptureApprovalFields.ItemGuid(Source, "MAT 5", Theirs));
        Assert.NotEqual(item, ScriptureApprovalFields.ItemGuid(Source, "MAT 6", Ours));
        Assert.NotEqual(item, ScriptureApprovalFields.ItemGuid(Guid.NewGuid(), "MAT 5", Ours));
    }

    private static readonly Guid Third = Guid.Parse("66666666-6666-6666-6666-666666666666");

    [Fact]
    public void ASettledConflictReopensOnlyForALaterDifferentApproval()
    {
        var ours = new ScriptureApprovalBlob(Source, "MAT 5", Ours);
        var theirs = new ScriptureApprovalBlob(Source, "MAT 5", Theirs);
        ours.Set(new("MAT 5:3#2", new(A, "v1", "lamp", "sA"), "o1", []));
        theirs.Set(new("MAT 5:3#2", new(B, "v1", "lamp", "sB"), "t1", []));
        Assert.Equal(2, ScriptureApprovalBlob.Standing([ours, theirs], "MAT 5:3#2").Select(h => h.Entry.Approval!.Analysis).Distinct().Count());

        // Settling with B overrules theirs' t1; keeping their old entry stays settled.
        ours.Set(new("MAT 5:3#2", new(B, "v1", "lamp", "sB"), "o2", [new(Theirs, "t1")]));
        var settled = Assert.Single(ScriptureApprovalBlob.Standing([ours, theirs], "MAT 5:3#2"));
        Assert.Equal((Ours, B), (settled.Installation, settled.Entry.Approval!.Analysis));

        // A later different approval from theirs gets a fresh stamp, reopening the conflict.
        theirs.Set(new("MAT 5:3#2", new(A, "v1", "lamp", "sA"), "t2", []));
        var reopened = ScriptureApprovalBlob.Standing([ours, theirs], "MAT 5:3#2");
        Assert.Equal(2, reopened.Count);
        Assert.Equal([Ours, Theirs], reopened.Select(h => h.Installation));
    }

    [Fact]
    public void AnEntryThatArrivesAfterTheClearThatOverruledItStaysOverruledAndApprovingAgainStillHolds()
    {
        var ours = new ScriptureApprovalBlob(Source, "MAT 5", Ours);
        var theirs = new ScriptureApprovalBlob(Source, "MAT 5", Theirs);
        ours.Set(new("MAT 5:3#2", new(A, "v1", "lamp", "sA"), "o1", []));
        theirs.Set(new("MAT 5:3#2", new(B, "v1", "lamp", "sB"), "t1", []));
        var settled = new ScriptureApprovalBlob(Source, "MAT 5", Ours);
        settled.Set(new("MAT 5:3#2", new(A, "v1", "lamp", "sA"), "o2", [new(Theirs, "t1")]));

        // A clear issued while theirs is absent, then merged with settled (which carries the same t1 mark and o2).
        var cleared = new ScriptureApprovalBlob(Source, "MAT 5", Ours);
        cleared.Set(new("MAT 5:3#2", null, "o3", [new(Ours, "o2"), new(Theirs, "t1")]));

        Assert.Empty(ScriptureApprovalBlob.Standing([cleared, theirs], "MAT 5:3#2")
            .Select(h => h.Entry.Approval).OfType<ScriptureApproval>());

        // A chain of overrules still honours the inner mark even when the entry holding it is itself overruled.
        var third = new ScriptureApprovalBlob(Source, "MAT 5", Third);
        third.Set(new("MAT 5:3#2", null, "x1", [new(Ours, "o3")]));
        Assert.Empty(ScriptureApprovalBlob.Standing([cleared, theirs, third], "MAT 5:3#2")
            .Select(h => h.Entry.Approval).OfType<ScriptureApproval>());

        // Approving again with a new stamp stands again.
        var again = new ScriptureApprovalBlob(Source, "MAT 5", Ours);
        again.Set(new("MAT 5:3#2", new(A, "v1", "lamp", "sA"), "o4", [new(Theirs, "t1"), new(Third, "x1")]));
        var standing = Assert.Single(ScriptureApprovalBlob.Standing([again, theirs, third], "MAT 5:3#2"));
        Assert.Equal(A, standing.Entry.Approval!.Analysis);
    }

    [Fact]
    public void DocumentEvidenceIsDedupedOrderedAndRejectsEmptyOrConflictingApprovals()
    {
        var document = new ScriptureApprovalDocument();
        var oldText = new ScriptureApproval(A, "v1", "lamp", "sA");
        var newText = new ScriptureApproval(A, "v2", "lamp", "sA");
        var other = new ScriptureApproval(B, "v2", "lamp", "sB");

        document.SetEvidence("MAT 5:3#2", [newText, oldText, newText]);

        Assert.Equal([oldText, newText], document.Evidence["MAT 5:3#2"]);
        Assert.Equal(oldText, document.Approvals["MAT 5:3#2"]);
        Assert.Throws<ArgumentException>(() => document.SetEvidence("MAT 5:3#2", []));
        Assert.Throws<ArgumentException>(() => document.SetEvidence("MAT 5:3#2", [oldText, other]));
        Assert.Throws<FormatException>(() => document.SetEvidence("MAT 5:3", [oldText]));
        Assert.True(document.Remove("MAT 5:3#2"));
        Assert.False(document.Evidence.ContainsKey("MAT 5:3#2"));
    }

    [Fact]
    public void BlobRejectsWrongPassageAndControlCharactersAndAcceptsCrLfWithBlankLines()
    {
        var blob = new ScriptureApprovalBlob(Source, "MAT 5", Ours);
        Assert.Throws<FormatException>(() => blob.Set(new("MAT 6:1#1", null, "s1", [])));
        Assert.Throws<FormatException>(() => new ScriptureApprovalBlob(Source, "MAT", Ours));

        var bad = new ScriptureApprovalBlob(Source, "MAT 5", Ours);
        bad.Set(new("MAT 5:1#1", new(A, "v1", "la\tmp", "s"), "s1", []));
        Assert.Throws<FormatException>(() => bad.Serialize());
        bad.Set(new("MAT 5:1#1", new(A, "v1", "la\nmp", "s"), "s1", []));
        Assert.Throws<FormatException>(() => bad.Serialize());
        Assert.True(bad.Remove("MAT 5:1#1"));
        Assert.False(bad.Remove("MAT 5:1#1"));

        var valid = new ScriptureApprovalBlob(Source, "MAT 5", Ours);
        valid.Set(new("MAT 5:1#1", new(A, "v1", "lamp", "s"), "s1", []));
        var crlf = valid.Serialize().Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n\r\n";
        var parsed = ScriptureApprovalBlob.Parse(crlf);
        Assert.Single(parsed.Entries);
        Assert.True(valid.Entries["MAT 5:1#1"].SaysTheSame(parsed.Entries["MAT 5:1#1"] with { Stamp = "other" }));
        Assert.False(valid.Entries["MAT 5:1#1"].SaysTheSame(parsed.Entries["MAT 5:1#1"] with
            { Overrules = [new(Theirs, "t1")] }));
    }

    [Theory]
    [InlineData("MAT 5", true)]
    [InlineData("1CO 13", true)]
    [InlineData("MAT", false)]
    [InlineData("mat 5", false)]
    [InlineData("MAT 5:1", false)]
    [InlineData(null, false)]
    public void PassagesHaveOneShape(string? passage, bool expected) =>
        Assert.Equal(expected, ScriptureApprovalDocument.IsPassage(passage));

    [Fact]
    public void LocationOrderComparesBookChapterVerseAndWordNumerically()
    {
        string[] input = ["ROM 1:1#1", "MAT 10:1#1", "MAT 2:10#1", "MAT 2:2#10", "MAT 2:2#2", "not-an-anchor"];
        var ordered = input.Order(ScriptureApprovalDocument.LocationOrder).ToArray();
        Assert.Equal(["MAT 2:2#2", "MAT 2:2#10", "MAT 2:10#1", "MAT 10:1#1", "ROM 1:1#1", "not-an-anchor"], ordered);
    }

    [Fact]
    public void BlobParseRejectsWrongColumnCountAndMalformedMarks()
    {
        const string header = "motif-approvals\t1\nsource\t33333333-3333-3333-3333-333333333333\npassage\tMAT 5\ninstallation\t44444444-4444-4444-4444-444444444444\n";
        Assert.Throws<FormatException>(() => ScriptureApprovalBlob.Parse(header + "MAT 5:1#1\ttoo\tfew"));
        Assert.Throws<FormatException>(() => ScriptureApprovalBlob.Parse(header + "MAT 5:1#1\t\t\t\t\ts1\tnotguid:x"));
        Assert.Throws<FormatException>(() => ScriptureApprovalBlob.Parse(header + "MAT 5:1#1\t\t\t\t\ts1\t55555555555555555555555555555555:"));
        Assert.Throws<FormatException>(() => ScriptureApprovalBlob.Parse(header + "MAT 5:1#1\t\t\t\t\ts1\t:x"));
    }

    [Fact]
    public void FingerprintIsEmptyForEmptyTextAndStableOtherwise()
    {
        Assert.Equal("", ScriptureApprovalDocument.Fingerprint(""));
        var first = ScriptureApprovalDocument.Fingerprint("The lamp keeps watch.");
        Assert.Equal(32, first.Length);
        Assert.Equal(first, ScriptureApprovalDocument.Fingerprint("The lamp keeps watch."));
        Assert.NotEqual(first, ScriptureApprovalDocument.Fingerprint("The lamp now keeps watch."));
    }
}
