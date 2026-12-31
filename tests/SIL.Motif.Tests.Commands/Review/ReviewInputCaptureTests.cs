using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Projection.Review;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

public sealed class ReviewInputCaptureTests
{
    [Fact]
    public async Task ConfiguredSetsJoinTouchedWordsByDefault()
    {
        var captured = await Capture([Set("controls", "reference", Member("one", "cat"))], ["dog"]);
        Assert.Equal(new[] { "cat", "dog" }, captured.Cases.Select(item => item.Word).Order().ToArray());
        Assert.Single(captured.Sets);
        Assert.Empty(captured.OmittedSetIds);
    }

    [Fact]
    public async Task ExplicitSubsetNamesOmittedSets()
    {
        var captured = await Capture([Set("a", "reference", Member("one", "cat")),
            Set("b", "regression", Member("two", "dog"))], [], ["a"]);
        Assert.Equal("b", Assert.Single(captured.OmittedSetIds));
        Assert.Equal("cat", Assert.Single(captured.Cases).Word);
    }

    [Fact]
    public async Task NoSetsIsExplicitAndDoesNotChangeOtherScopes()
    {
        var captured = await Capture([], ["dog"]);
        Assert.Empty(captured.Sets);
        Assert.Equal("dog", Assert.Single(captured.Cases).Word);
    }

    [Fact]
    public async Task WeightsAndCellsChangeMembershipDigest()
    {
        var first = Member("one", "cat") with { Token = new("occ", "text", null, 0, 1) };
        var second = first with { Token = first.Token! with { Weight = 2 } };
        var a = await Capture([Set("sample", "sampled-tokens", first)], []);
        var b = await Capture([Set("sample", "sampled-tokens", second)], []);
        Assert.NotEqual(a.Sets[0].MembershipDigest, b.Sets[0].MembershipDigest);
        var cell = Member("cell-case", "cat") with
        {
            Cell = new("cell", "lexeme", [new ReviewCellFeature("tense", "past")], "variant"),
        };
        var changedCell = cell with { Cell = cell.Cell! with { VariantId = "other" } };
        var c = await Capture([Set("cells", "paradigm-cells", cell)], []);
        var d = await Capture([Set("cells", "paradigm-cells", changedCell)], []);
        Assert.NotEqual(c.Sets[0].MembershipDigest, d.Sets[0].MembershipDigest);
    }

    [Fact]
    public async Task DisplayRenameDoesNotChangeNumericScope()
    {
        var first = Set("controls", "reference", Member("one", "cat"));
        var a = await Capture([first], []);
        var b = await Capture([first with { Name = "Renamed" }], []);
        Assert.Equal(a.ScopeDigest, b.ScopeDigest);
        Assert.Equal(a.Sets[0].MembershipDigest, b.Sets[0].MembershipDigest);
    }

    [Fact]
    public async Task ConflictingIdentityPartitionsCannotReuseOneParse()
    {
        var second = Member("two", "cat") with { WritingSystemId = "other" };
        var captured = await Capture([Set("a", "reference", Member("one", "cat"), second)], []);
        var partitions = ReviewInputCapture.Partitions(captured);
        Assert.Equal(2, partitions.Count);
        Assert.All(partitions, partition => Assert.Equal("cat", Assert.Single(partition.Words)));
        Assert.Equal(2, partitions.Select(partition => partition.WritingSystemId).Distinct().Count());
    }

    [Fact]
    public async Task OptionalWordformIdJoinsNativeCaseWithoutInflatingWork()
    {
        var identities = new[]
        {
            new ReviewProjectWordIdentity("cat", "qaa", "qaa", Guid.NewGuid().ToString("D"), "cat-key"),
            new ReviewProjectWordIdentity("dog", "qaa", "qaa", Guid.NewGuid().ToString("D"), "dog-key"),
        };
        var captured = await ReviewInputCapture.CaptureAsync("project", "proposal", null,
            [Set("a", "reference", Member("one", "cat"))], null, ["cat", "dog"], identities, [], []);
        Assert.Equal(2, captured.Cases.Count);
        Assert.Single(Assert.Single(captured.Cases, item => item.Word == "cat").Memberships);
    }

    [Fact]
    public async Task TouchedWordKeepsApprovedAssertionsWhenNamedMembershipHasNoReferences()
    {
        var wordform = Guid.NewGuid();
        var wordformId = SIL.Motif.Contract.Ids.CanonicalId.FromGuid(wordform).Value;
        var morphology = new ApprovedMorphology([]) { SourceWordformGuid = wordform.ToString("D") };
        var assertion = new ReviewAssertion("approved", "reading", morphology, ReferenceAuthority.Human,
            "person", "revision", true, false, true, []);
        var identity = new ReviewProjectWordIdentity("cat", "qaa", "qaa", wordformId, "word-key");
        var member = Member("one", "cat") with { WordformId = wordformId };
        var result = await ReviewInputCapture.CaptureAsync("project", "proposal", null,
            [Set("a", "reference", member)], null, ["cat"], [identity], [assertion], []);
        Assert.Equal("approved", Assert.Single(Assert.Single(result.Cases).Assertions).Id);
    }

    [Fact]
    public async Task ExplicitWordsOccurringInTheTextsAreCapturedAsAttested()
    {
        var identity = new ReviewProjectWordIdentity("cat", "qaa", "qaa",
            SIL.Motif.Contract.Ids.CanonicalId.FromGuid(Guid.NewGuid()).Value, "word-key");
        var result = await ReviewInputCapture.CaptureAsync("project", "proposal", null, [], null, [], [identity], [], [],
            explicitWords: ["cat", "dog"], corpusWords: new HashSet<string>(["Cat"], StringComparer.OrdinalIgnoreCase));
        Assert.True(Assert.Single(result.Cases, item => item.Word == "cat").Attested);
        Assert.False(Assert.Single(result.Cases, item => item.Word == "dog").Attested);
    }

    [Fact]
    public async Task NamedMembershipDoesNotHideAmbiguousTouchedWord()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var identities = new[]
        {
            new ReviewProjectWordIdentity("cat", "qaa", "qaa", SIL.Motif.Contract.Ids.CanonicalId.FromGuid(first).Value, "first-key"),
            new ReviewProjectWordIdentity("cat", "qab", "qab", SIL.Motif.Contract.Ids.CanonicalId.FromGuid(second).Value, "second-key"),
        };
        ReviewAssertion Approved(string id, Guid wordform) => new(id, id,
            new ApprovedMorphology([]) { SourceWordformGuid = wordform.ToString("D") },
            ReferenceAuthority.Human, "person", "revision", true, false, true, []);
        var result = await ReviewInputCapture.CaptureAsync("project", "proposal", null,
            [Set("a", "reference", Member("one", "cat") with { WritingSystemId = "qac" })], null,
            ["cat"], identities, [Approved("first", first), Approved("second", second)], []);
        Assert.Equal(new[] { "qaa", "qab", "qac" }, result.Cases.Select(item => item.WritingSystemId).Order().ToArray());
        Assert.Equal("first", Assert.Single(Assert.Single(result.Cases, item => item.WordKey == "first-key").Assertions).Id);
        Assert.Equal("second", Assert.Single(Assert.Single(result.Cases, item => item.WordKey == "second-key").Assertions).Id);
    }

    [Fact]
    public async Task ContextualNegativesRemainDistinctAndUnavailableToAnUnqualifiedParse()
    {
        var member = Member("one", "cat") with { ExpectationRefs = ["n1", "n2"] };
        var first = new ReviewAssertion("n1", "", null, ReferenceAuthority.Human,
            "person", "revision", false, true, true, []);
        var second = first with { Id = "n2" };
        var captured = await ReviewInputCapture.CaptureAsync("project", "proposal", null,
            [Set("a", "negative", member)], null, [], [], [],
            [new("one", "cat", "qaa", "before", null, first),
             new("one", "cat", "qaa", "after", null, second)]);
        var assertions = Assert.Single(captured.Cases).Assertions;
        Assert.Equal(new[] { "before", "after" }, assertions.Select(item => item.Context).ToArray());
        Assert.All(assertions, item => Assert.False(item.Eligible));
        var result = SIL.Motif.Worker.Runtime.Review.ReviewCaseClassifier.Compare(new(
            "case", "word", "cat", "qaa", null, null, assertions, Assert.Single(captured.Cases).Memberships)
            { IdentityAvailable = true });
        Assert.Contains("negative-context-unavailable", result.Limitations);
        Assert.Equal(new[] { "n1", "n2" }, result.Before.UnknownExpectationIds);
        Assert.False(result.NewlyAcceptedNegative);
        var accumulator = new SIL.Motif.Worker.Runtime.Review.ReviewSummaryAccumulator(captured.Sets);
        accumulator.Add(result);
        Assert.Contains("negative-context-unavailable", accumulator.Snapshot().Limitations);
    }

    [Fact]
    public async Task TouchedSpellingInMultipleWritingSystemsKeepsEveryIdentity()
    {
        var identities = new[] { new ReviewProjectWordIdentity("cat", "qaa", "qaa", "wordform/a", "key/a"),
            new ReviewProjectWordIdentity("cat", "qab", "qab", "wordform/b", "key/b") };
        var captured = await ReviewInputCapture.CaptureAsync("project", "proposal", null, [], null,
            ["cat"], identities, [], []);
        Assert.Equal(new[] { "key/a", "key/b" }, captured.Cases.Select(item => item.WordKey).Order().ToArray());
        Assert.Equal(2, ReviewInputCapture.Partitions(captured).Count);
    }

    [Fact]
    public async Task AWordAGateSetAndTheTextsBothHoldIsCountedOnce()
    {
        // Two wordforms share a spelling, so the set member names neither and freezes a case of its own.
        var identities = new[] { new ReviewProjectWordIdentity("cat", "qaa", "qaa", "wordform/a", "key/a"),
            new ReviewProjectWordIdentity("cat", "qaa", "qaa", "wordform/b", "key/b") };
        var captured = await ReviewInputCapture.CaptureAsync("project", "proposal", null,
            [Set("gate", "regression", Member("one", "cat"))], null, ["cat"], identities, [], []);
        Assert.Equal(3, captured.Cases.Count);
        var accumulator = new SIL.Motif.Worker.Runtime.Review.ReviewSummaryAccumulator(captured.Sets, captured.Cases);
        var before = new SIL.Motif.Contract.Review.ReviewCaseSideFacts(
            SIL.Motif.Contract.Review.Completion.Complete, false, [], [], [], []);
        foreach (var item in captured.Cases)
            accumulator.Add(new(item.CaseKey, item.WordKey, item.Word, item.WritingSystemId, false, false, false, [], [],
                item.Memberships, []) { Before = before, After = before with { Parsed = true } });
        var facts = accumulator.Snapshot();
        Assert.Equal(1, facts.Words);
        Assert.Equal(0, facts.WordBefore.Numerator);
        Assert.Equal(1, facts.WordAfter.Numerator);
        Assert.Equal(1, facts.WordAfter.Denominator);
        Assert.Equal(1, facts.AttestedGained + facts.GeneratedGained);
        Assert.Equal(3, Assert.Single(facts.Sections, section => section.Section == "wordforms").Total);
    }

    [Fact]
    public async Task ACaseWithNoWritingSystemIsTheSameWordAsTheOnlyOneSpelledSo()
    {
        // A negative probe of a spelling two wordforms share names no writing system.
        var identities = new[] { new ReviewProjectWordIdentity("cat", "qaa", "qaa", "wordform/a", "key/a") };
        var captured = await ReviewInputCapture.CaptureAsync("project", "proposal", null,
            [Set("probes", "negative", Member("one", "cat") with { WritingSystemId = "" })], null,
            ["cat"], identities, [], []);
        Assert.Equal(2, captured.Cases.Count);
        var accumulator = new SIL.Motif.Worker.Runtime.Review.ReviewSummaryAccumulator(captured.Sets, captured.Cases);
        var side = new SIL.Motif.Contract.Review.ReviewCaseSideFacts(
            SIL.Motif.Contract.Review.Completion.Complete, true, [], [], [], []);
        foreach (var item in captured.Cases)
            accumulator.Add(new(item.CaseKey, item.WordKey, item.Word, item.WritingSystemId, false, false, false, [], [],
                item.Memberships, []) { Before = side, After = side });
        Assert.Equal(1, accumulator.Snapshot().Words);
    }

    [Fact]
    public async Task AWordInTwoWritingSystemsIsCountedTwice()
    {
        var identities = new[] { new ReviewProjectWordIdentity("cat", "qaa", "qaa", "wordform/a", "key/a"),
            new ReviewProjectWordIdentity("cat", "qab", "qab", "wordform/b", "key/b") };
        var captured = await ReviewInputCapture.CaptureAsync("project", "proposal", null, [], null,
            ["cat"], identities, [], []);
        var accumulator = new SIL.Motif.Worker.Runtime.Review.ReviewSummaryAccumulator(captured.Sets, captured.Cases);
        var side = new SIL.Motif.Contract.Review.ReviewCaseSideFacts(
            SIL.Motif.Contract.Review.Completion.Complete, true, [], [], [], []);
        foreach (var item in captured.Cases)
            accumulator.Add(new(item.CaseKey, item.WordKey, item.Word, item.WritingSystemId, false, false, false, [], [],
                item.Memberships, []) { Before = side, After = side });
        Assert.Equal(2, accumulator.Snapshot().Words);
    }

    [Fact]
    public async Task FrozenExpectationsSurviveSourceAndOpinionEdits()
    {
        var wordform = Guid.NewGuid();
        var wordformId = SIL.Motif.Contract.Ids.CanonicalId.FromGuid(wordform).Value;
        var forms = new List<string> { "cat" };
        var refs = new List<string> { "analysis" };
        var morphology = new ApprovedMorphology([new(Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), null, forms)])
        { SourceWordformGuid = wordform.ToString("D") };
        var assertion = new ReviewAssertion("analysis", "reading", morphology, ReferenceAuthority.Human,
            "person", "revision", true, false, true, refs);
        var identity = new ReviewProjectWordIdentity("cat", "qaa", "qaa", wordformId, "word-key");
        var member = Member("one", "cat") with { WordformId = wordformId, ExpectationRefs = refs };
        var captured = await ReviewInputCapture.CaptureAsync("project", "proposal", null,
            [Set("a", "reference", member)], null, [], [identity], [assertion], []);

        forms[0] = "changed";
        refs[0] = "changed";
        var frozen = Assert.Single(Assert.Single(captured.Cases).Assertions);
        Assert.Equal("cat", Assert.Single(Assert.Single(frozen.Morphology!.Morphs).Forms));
        Assert.Equal("analysis", Assert.Single(frozen.SourceRefs));
        Assert.Equal("analysis", Assert.Single(Assert.Single(captured.Cases).Memberships).ExpectationIds[0]);
    }

    [Fact]
    public async Task ManagedArtifactRetainsSourceBytesAndRejectsTampering()
    {
        var root = MachineScope.Scratch(nameof(ReviewInputCaptureTests), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var database = MotifDatabase.OpenOwned(Path.Combine(root, "project.db"),
                new ProjectLocator(Path.Combine(root, "project.fwdata"), "project"),
                MotifSchema.CurrentSchema, new Version(1, 0));
            var inputs = await Capture([Set("a", "reference", Member("one", "cat"))], []);
            var source = new byte[] { 1, 2, 3 };
            var reference = ReviewInputArtifacts.Store(database, new(inputs, new Dictionary<string, byte[]> { ["a"] = source }));
            source[0] = 9;
            Assert.Equal(new byte[] { 1, 2, 3 }, ReviewInputArtifacts.Read(database, reference).Sources["a"]);
            var path = Path.Combine(database.FullPath + ".review-inputs", reference.Sha256 + ".json");
            File.AppendAllText(path, " ");
            Assert.Throws<InvalidOperationException>(() => ReviewInputArtifacts.Read(database, reference));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void CandidateCannotConfirmItsOwnReference()
    {
        var id = SIL.Motif.Contract.Ids.CanonicalId.Mint("proposal/");
        var other = SIL.Motif.Contract.Ids.CanonicalId.Mint("proposal/");
        ReviewSourceDecision[] decisions =
        [
            new(Guid.NewGuid(), Guid.NewGuid(), true, id.Value, "revision", "operation"),
            new(Guid.NewGuid(), Guid.NewGuid(), true, other.Value, "revision", "other-operation"),
        ];
        var retained = Assert.Single(ReviewTrialCapture.ExcludingCandidate(decisions, id.Value));
        Assert.Equal(other.Value, retained.ProposalId);
    }

    [Fact]
    public async Task CapturedInputsWithProjectIdentitiesRoundTripIdenticallyThroughCompactStore()
    {
        var root = MachineScope.Scratch(nameof(ReviewInputCaptureTests), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var database = MotifDatabase.OpenOwned(Path.Combine(root, "project.db"),
                new ProjectLocator(Path.Combine(root, "project.fwdata"), "project"),
                MotifSchema.CurrentSchema, new Version(1, 0));
            var wf1 = Guid.NewGuid();
            var wf2 = Guid.NewGuid();
            var wf3 = Guid.NewGuid();
            string MakeWordKey(string ws, Guid g) => "sha256:" + Convert.ToHexStringLower(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(ws + "\0" + g.ToString("D"))));
            var wf1Id = SIL.Motif.Contract.Ids.CanonicalId.FromGuid(wf1).Value;
            var wf2Id = SIL.Motif.Contract.Ids.CanonicalId.FromGuid(wf2).Value;
            var wf3Id = SIL.Motif.Contract.Ids.CanonicalId.FromGuid(wf3).Value;
            var identities = new[]
            {
                new ReviewProjectWordIdentity("cat", "qaa", "qaa", wf1Id, MakeWordKey("qaa", wf1)),
                new ReviewProjectWordIdentity("cat", "qab", "qab", wf2Id, MakeWordKey("qab", wf2)),
                new ReviewProjectWordIdentity("dog", "qaa", "qaa", wf3Id, MakeWordKey("qaa", wf3)),
            };
            var assertion = new ReviewAssertion("a1", "r1",
                new ApprovedMorphology([]) { SourceWordformGuid = wf1.ToString("D") },
                ReferenceAuthority.Human, "person", "rev", true, false, true, ["ref"]);
            var set = Set("controls", "reference",
                Member("c1", "cat") with { WordformId = wf1Id, ExpectationRefs = ["a1"] },
                Member("c2", "unresolved-member"));
            var captured = await ReviewInputCapture.CaptureAsync("project", "proposal", "sha256:parser",
                [set], null, ["cat", "dog", "extra-touched"], identities, [assertion], [],
                explicitWords: ["dog", "extra-explicit"], corpusWords: new HashSet<string>(["cat"], StringComparer.OrdinalIgnoreCase));
            var artifact = new ReviewInputArtifact(captured, new Dictionary<string, byte[]> { ["controls"] = [1, 2, 3] });

            var reference = ReviewInputArtifacts.Store(database, artifact);
            var loaded = ReviewInputArtifacts.Read(database, reference);
            var options = SIL.Motif.Contract.MotifJson.CreateOptions();
            Assert.Equal(
                System.Text.Json.JsonSerializer.Serialize(captured, options),
                System.Text.Json.JsonSerializer.Serialize(loaded.Inputs, options));
            Assert.Single(Directory.GetFiles(Path.Combine(database.FullPath + ".review-inputs", "catalogs"), "*.gz"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ALargeCaptureReadsEachInputOnceAndKeepsItsAssociations()
    {
        var small = await CountedCapture(500);
        var large = await CountedCapture(2_000);

        const string step = "Capturing review inputs, reading the ";
        const string lookAt = "ReviewInputCapture.CaptureAsync in src/SIL.Motif.Commands/Review/ReviewInputCapture.cs";
        Assert.Multiple(
            () => WorkBudget.AssertReadGrowth(small.Identities, 500, large.Identities, 2_000, step + "word identities", lookAt: lookAt),
            () => WorkBudget.AssertReadGrowth(small.Assertions, 500, large.Assertions, 2_000, step + "assertions", lookAt: lookAt),
            () => WorkBudget.AssertReadGrowth(small.Negatives, 500, large.Negatives, 2_000, step + "negative expectations", lookAt: lookAt));
    }

    private static async Task<(ReadCounter Identities, ReadCounter Assertions, ReadCounter Negatives)> CountedCapture(int count)
    {
        var identities = new List<ReviewProjectWordIdentity>(count);
        var assertions = new List<ReviewAssertion>(count);
        var negatives = new List<ReviewNegativeExpectation>(count / 3);
        var members = new List<ReviewWordSetMember>(count / 2);
        var touched = new List<string>(count);
        string? sampledWord = null;
        string? sampledAssertionId = null;
        string? sampledNegativeId = null;

        for (var i = 0; i < count; i++)
        {
            var word = $"w{i}";
            var wfGuid = new Guid(i + 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1);
            var wfId = SIL.Motif.Contract.Ids.CanonicalId.FromGuid(wfGuid).Value;
            identities.Add(new ReviewProjectWordIdentity(word, "qaa", "qaa", wfId, $"key/{i}"));
            touched.Add(word);
            var assertion = new ReviewAssertion($"a{i}", $"r{i}",
                new ApprovedMorphology([]) { SourceWordformGuid = wfGuid.ToString("D") },
                ReferenceAuthority.Human, "person", $"rev{i}", true, false, true, [$"ref{i}"]);
            assertions.Add(assertion);
            if (i % 2 == 0)
            {
                var expectRefs = i % 6 == 0 ? new[] { $"a{i}", $"n{i}" } : new[] { $"ref{i}" };
                members.Add(Member($"c{i}", word) with { WordformId = wfId, ExpectationRefs = expectRefs });
            }
            if (i % 3 == 0)
            {
                var negAssertion = new ReviewAssertion($"n{i}", "", null, ReferenceAuthority.Human,
                    "person", $"nrev{i}", false, true, true, []);
                negatives.Add(new($"c{i}", word, "qaa", "before", null, negAssertion));
                if (i == 6)
                {
                    sampledWord = word;
                    sampledAssertionId = $"a{i}";
                    sampledNegativeId = $"n{i}";
                }
            }
        }

        var reads = (Identities: new ReadCounter(), Assertions: new ReadCounter(), Negatives: new ReadCounter());
        // The capture runs on its own thread so the deadline can end a hung run; the counts are the proof of speed.
        var captured = await Wait.Bound(
            Task.Run(() => ReviewInputCapture.CaptureAsync("project", "proposal", "sha256:parser",
                [Set("gate", "reference", members.ToArray())], null, touched,
                new CountedList<ReviewProjectWordIdentity>(identities, reads.Identities),
                new CountedList<ReviewAssertion>(assertions, reads.Assertions),
                new CountedList<ReviewNegativeExpectation>(negatives, reads.Negatives))),
            "large ReviewInputCapture.CaptureAsync", TimeSpan.FromMinutes(2));

        Assert.Equal(count, captured.Cases.Count);
        var sampled = Assert.Single(captured.Cases, item => item.Word == sampledWord);
        Assert.Contains(sampled.Assertions, item => item.Id == sampledAssertionId && item.Eligible);
        Assert.Contains(sampled.Assertions, item => item.Id == sampledNegativeId && !item.Eligible && item.Context == "before");
        return reads;
    }

    private static Task<SIL.Motif.Contract.Review.FrozenReviewInputs> Capture(
        IReadOnlyList<ReviewCaptureSet> sets, IReadOnlyList<string> touched, IReadOnlyList<string>? chosen = null) =>
        ReviewInputCapture.CaptureAsync("project", "proposal", null, sets, chosen, touched, [], [], []);

    private static ReviewCaptureSet Set(string id, string role, params ReviewWordSetMember[] members) =>
        new(id, id, role, "source", members);

    private static ReviewWordSetMember Member(string id, string word) =>
        new(id, word, "qaa", null, new("citation", null), [], null, null);
}
