using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Review;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Texts;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class MeaningLossTests(PristineProjectFixture pristine)
{
    private static string Id(int number) => CanonicalId.FromGuid(new Guid(number, 42, 0, new byte[8])).Value;

    private static ReadingSignature Sig(string entryId, string? senseId, params string[] candidates)
    {
        var status = senseId is not null ? ReadingSenseStatus.Resolved
            : candidates.Length > 1 ? ReadingSenseStatus.Ambiguous
            : ReadingSenseStatus.Unresolved;
        return new ReadingSignature([new ReadingMorpheme(entryId, senseId, [.. candidates], status, null, null, null, true, null, [])]);
    }

    private static ProjectTextSummary Text(string title, params (string Word, int Count)[] words) =>
        new(Guid.NewGuid(), title, words.Length, words.Sum(w => w.Count),
            words.ToDictionary(w => w.Word, w => w.Count, StringComparer.Ordinal));

    [Fact]
    public void SplitGlossPartsSplitsOnSeparatorsTrimsNormalizesAndSkipsPlaceholders()
    {
        var parts = MeaningLossFinder.SplitGlossParts(" about, in order to ; About / *** / \u0065\u0301t\u00e9 ");
        Assert.Equal([("about", "about"), ("in order to", "in order to"), ("\u00e9t\u00e9", "\u00e9t\u00e9")], parts);
        Assert.Empty(MeaningLossFinder.SplitGlossParts("***"));
        Assert.Empty(MeaningLossFinder.SplitGlossParts("   "));
        Assert.Empty(MeaningLossFinder.SplitGlossParts(null));
    }

    [Fact]
    public void PureGlossAdditionOrUnchangedProposalReturnsNullAndOmitsFromJson()
    {
        var senseId = Id(1);
        var effects = new[]
        {
            new ExpectedEffect(CanonicalId.Parse(senseId), SnapshotFields.LexSenseGloss,
                new Dictionary<string, string> { ["en"] = "right" },
                new Dictionary<string, string> { ["en"] = "right, claim" }),
        };
        var extracted = MeaningLossFinder.Extract(effects);
        Assert.False(extracted.HasAnyChange);
        Assert.Null(MeaningLossFinder.Analyze(
            extracted, [Text("T1", ("hakk", 5))], null,
            _ => [Sig(Id(10), senseId)], _ => ([Sig(Id(10), senseId)], true),
            _ => new HashSet<(string, string)>(), true, 25, 10));

        var report = EmptyGreenReport(null);
        var json = JsonSerializer.Serialize<TrialReviewResult>(new AvailableTrialResult(report), ReviewJson.Options);
        Assert.DoesNotContain("meaningLosses", json, StringComparison.Ordinal);
        AssertPublishedSchema(json);
    }

    [Fact]
    public void GlossEditWithZeroReadingChangesFlagsTurkishHakNowhereElseAndKeepsGateGreen()
    {
        var entryId = Id(100);
        var senseId = Id(101);
        var effects = new[]
        {
            new ExpectedEffect(CanonicalId.Parse(senseId), SnapshotFields.LexSenseGloss,
                new Dictionary<string, string> { ["en"] = "about, right" },
                new Dictionary<string, string> { ["en"] = "right" }),
        };
        var extracted = MeaningLossFinder.Extract(effects);
        Assert.True(extracted.HasAnyChange);
        Assert.False(extracted.HasStructuralRemoval);

        var sig = Sig(entryId, senseId);
        var summary = MeaningLossFinder.Analyze(
            extracted,
            [Text("News", ("hakkındaki", 126))],
            null,
            _ => [sig],
            _ => ([sig], true),
            id => id == senseId ? new HashSet<(string, string)> { ("en", "right") } : new HashSet<(string, string)>(),
            readingsAvailable: true,
            MeaningLossSummary.TrialChangesKept,
            MeaningLossSummary.TrialWordsKept);

        Assert.NotNull(summary);
        Assert.Equal(1, summary.TotalChanges);
        Assert.Equal(1, summary.TotalWords);
        Assert.Equal(126, summary.TotalUses);
        Assert.Equal(1, summary.NowhereElseWords);
        Assert.Equal(126, summary.NowhereElseUses);
        var word = Assert.Single(summary.Changes[0].Words);
        Assert.Equal("hakkındaki", word.Word);
        Assert.Equal(126, word.Uses);
        Assert.True(word.NowhereElse);
        Assert.True(word.AfterMeasured);
        Assert.Equal(1, word.AfterReadingCount);
        Assert.Equal([new MeaningLossGlossPart("en", "about")], word.Dropped);
        Assert.Equal([new MeaningLossText("News", 126)], word.Texts);

        // Strictly informational: ReportView stays Green with 0 decisions and valid schema.
        var report = EmptyGreenReport(summary);
        var gate = TrialGateEvaluation.GateOf(new AvailableTrialResult(report), [], new TrialGateEvaluation.GateWords([], []));
        Assert.Equal(TrialGateState.Green, gate.State);
        Assert.Empty(gate.Holds ?? []);
        var json = JsonSerializer.Serialize<TrialReviewResult>(new AvailableTrialResult(report), ReviewJson.Options);
        AssertPublishedSchema(json);

        var page = TrialPage.Of(
            MachineScope.UniqueScratch("motif-no-proj-") + ".fwdata",
            new AvailableTrialResult(report with { Gate = gate }),
            new AlertRead(new ReadingAlertTable.Result(
                new ReadingAlerts(new ReadingAlertSummary(0, 0, new Dictionary<string, long>(), 0, 0, 0, 0.01), []),
                new Dictionary<string, string>()), null),
            new ApplyVerdict.Answer(null),
            TestActors.Person)!;
        Assert.Equal("Nothing needs you.", (string)page["heading"]!);
        Assert.Empty(page["decisions"]!.AsArray());
        var changesText = string.Join("\n", page["changes"]!.AsArray().Select(n => (string)n!));
        Assert.Contains("Sense gloss dropped (\"about\")", changesText, StringComparison.Ordinal);
        Assert.Contains("hakkındaki", changesText, StringComparison.Ordinal);
        Assert.Contains("nowhere else", changesText, StringComparison.Ordinal);
        Assert.True(TrialPage.Lines(page).Count() <= 25);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(page.ToJsonString()) <= 8192);
    }

    [Fact]
    public void CompoundGlossSplitFlagsDroppedPartAndChecksSameWritingSystemOnly()
    {
        // Icelandic kraftaverk case + non-English analysis WS ("is").
        var entryId = Id(200);
        var senseId = Id(201);
        var otherSenseId = Id(202);
        var effects = new[]
        {
            new ExpectedEffect(CanonicalId.Parse(senseId), SnapshotFields.LexSenseGloss,
                new Dictionary<string, string> { ["is"] = "kraftaverk; undur / furða", ["en"] = "miracle" },
                new Dictionary<string, string> { ["is"] = "kraftaverk", ["en"] = "miracle" }),
        };
        var extracted = MeaningLossFinder.Extract(effects);
        Assert.Equal(["furða", "undur"], extracted.Targets[0].Dropped.Select(p => p.Display).Order(StringComparer.Ordinal));
        Assert.All(extracted.Targets[0].Dropped, p => Assert.Equal("is", p.Ws));

        var sig = Sig(entryId, senseId);
        var altEnOnly = Sig(Id(210), otherSenseId);
        var summary = MeaningLossFinder.Analyze(
            extracted,
            [Text("Saga", ("kraftaverkið", 8))],
            null,
            _ => [sig],
            _ => ([sig, altEnOnly], true),
            // Alt sense has "undur" only in "en", NOT in "is" -> still nowhereElse in "is"!
            id => id == senseId ? new HashSet<(string, string)> { ("is", "kraftaverk"), ("en", "miracle") }
                : id == otherSenseId ? new HashSet<(string, string)> { ("en", "undur") }
                : new HashSet<(string, string)>(),
            readingsAvailable: true,
            25, 10);

        Assert.NotNull(summary);
        var word = Assert.Single(summary.Changes[0].Words);
        Assert.True(word.NowhereElse);
        Assert.Equal(["undur", "furða"], word.Dropped.Select(p => p.Text));
    }

    [Fact]
    public void RemovedSenseAndEntryDistinguishNowhereElseUsingSenseCandidatesAndPrioritizeOrdering()
    {
        var eRemoved = Id(300);
        var sRemoved = Id(301);
        var sAlt = Id(302);
        var sBoth = Id(303);
        var preview = JsonSerializer.SerializeToElement(new
        {
            deletedSense = new { id = sRemoved, entry = "kaon" },
            deletedSenses = new[]
            {
                new { id = sRemoved, gloss = new Dictionary<string, string> { ["en"] = "eat, dine" } },
            },
        });
        var effects = new[]
        {
            new ExpectedEffect(CanonicalId.Parse(eRemoved), SnapshotFields.LexEntrySenses,
                new Dictionary<string, string>(), new Dictionary<string, string>(), preview),
        };
        var extracted = MeaningLossFinder.Extract(effects);
        Assert.True(extracted.HasStructuralRemoval);

        var sigRemoved = Sig(eRemoved, sRemoved);
        var sigAmbig = Sig(eRemoved, null, sRemoved, sAlt);
        var sigAltOnly = Sig(Id(310), sAlt);
        var sigBoth = Sig(Id(311), sBoth);

        var texts = new[]
        {
            Text("Story A", ("many-supplied", 100), ("rare-nowhere", 2), ("mid-nowhere", 10)),
            Text("Story B", ("mid-nowhere", 5)),
        };
        var exampleCounts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["mid-nowhere"] = 3,
            ["example-only"] = 1,
        };

        var summary = MeaningLossFinder.Analyze(
            extracted,
            texts,
            exampleCounts,
            word => word switch
            {
                "many-supplied" => [sigRemoved, sigBoth],
                "mid-nowhere" => [sigAmbig],
                "rare-nowhere" => [sigRemoved],
                "example-only" => [sigRemoved],
                _ => null,
            },
            word => word switch
            {
                "many-supplied" => ([sigBoth], true),
                // Ambiguous sense loses sRemoved leaving sAlt which only supplies "eat", NOT "dine".
                "mid-nowhere" => ([sigAltOnly], true),
                "rare-nowhere" => ([], true),
                "example-only" => (MeaningLossFinder.FilterSurviving([sigRemoved], extracted.RemovedSenseIds, extracted.RemovedEntryIds), false),
                _ => (null, false),
            },
            id => id == sAlt ? new HashSet<(string, string)> { ("en", "eat") }
                : id == sBoth ? new HashSet<(string, string)> { ("en", "eat"), ("en", "dine") }
                : new HashSet<(string, string)>(),
            readingsAvailable: true,
            25, 10);

        Assert.NotNull(summary);
        var change = Assert.Single(summary.Changes);
        Assert.Equal(MeaningLossKind.RemovedSense, change.Kind);
        Assert.Equal("kaon", change.Headword);
        Assert.Equal(4, change.TotalWords);
        Assert.Equal(3, change.NowhereElseWords);
        // NowhereElse words come first, ordered most-used-first; supplied-elsewhere follows even with more uses.
        Assert.Equal(["mid-nowhere", "rare-nowhere", "example-only", "many-supplied"],
            change.Words.Select(w => w.Word));
        Assert.Equal(18, change.Words[0].Uses);
        Assert.Equal([new MeaningLossText("Story A", 10), new MeaningLossText("Story B", 5),
            new MeaningLossText(MeaningLossSummary.DictionaryExamplesLabel, 3)], change.Words[0].Texts);
        Assert.Equal([new MeaningLossGlossPart("en", "dine")], change.Words[0].Dropped);
        Assert.False(change.Words[2].AfterMeasured);
        Assert.Equal([new MeaningLossText(MeaningLossSummary.DictionaryExamplesLabel, 1)], change.Words[2].Texts);
        Assert.False(change.Words[3].NowhereElse);
        Assert.Empty(change.Words[3].Dropped);
    }

    [Fact]
    public void RemovedEntryPerSenseDroppedPartsMatchOnlyTheSenseAWordReadThrough()
    {
        var eId = Id(400);
        var s1 = Id(401);
        var s2 = Id(402);
        var preview = JsonSerializer.SerializeToElement(new
        {
            deletedEntry = new
            {
                id = eId,
                headword = "run",
                senses = new[]
                {
                    new { id = s1, gloss = new Dictionary<string, string> { ["en"] = "sprint" } },
                    new { id = s2, gloss = new Dictionary<string, string> { ["en"] = "operate" } },
                },
            },
        });
        var effects = new[]
        {
            new ExpectedEffect(CanonicalId.Parse(Id(499)), SnapshotFields.LexDbEntries,
                new Dictionary<string, string>(), new Dictionary<string, string>(), preview),
        };
        var extracted = MeaningLossFinder.Extract(effects);
        var summary = MeaningLossFinder.Analyze(
            extracted,
            [Text("T1", ("w1", 5), ("w2", 3))],
            null,
            w => w == "w1" ? [Sig(eId, s1)] : [Sig(eId, null)],
            _ => ([], true),
            _ => new HashSet<(string, string)>(),
            true, 25, 10);

        Assert.NotNull(summary);
        var change = Assert.Single(summary.Changes);
        Assert.Equal(MeaningLossKind.RemovedEntry, change.Kind);
        // w1 read through s1 only -> only "sprint" dropped. w2 had unresolved sense -> both dropped.
        Assert.Equal(["sprint"], change.Words.Single(w => w.Word == "w1").Dropped.Select(p => p.Text));
        Assert.Equal(["sprint", "operate"], change.Words.Single(w => w.Word == "w2").Dropped.Select(p => p.Text));
    }

    [Fact]
    public void MissingSavedReadingsReportsReadingsAvailableFalseInsteadOfZeroWords()
    {
        var effects = new[]
        {
            new ExpectedEffect(CanonicalId.Parse(Id(501)), SnapshotFields.LexSenseGloss,
                new Dictionary<string, string> { ["en"] = "old" },
                new Dictionary<string, string> { ["en"] = "new" }),
        };
        var summary = MeaningLossFinder.Analyze(
            MeaningLossFinder.Extract(effects),
            [Text("T1", ("w1", 10))],
            null,
            _ => null,
            _ => (null, false),
            _ => new HashSet<(string, string)>(),
            readingsAvailable: false,
            25, 10);

        Assert.NotNull(summary);
        Assert.False(summary.ReadingsAvailable);
        Assert.Null(summary.TotalUses);
        Assert.NotNull(summary.SourceNote);
        Assert.Single(summary.Changes);
        Assert.Empty(summary.Changes[0].Words);
    }

    [Fact]
    public void TrialPageHandlesZeroWordMeaningLossLineInsideOneScreen()
    {
        var ml = new MeaningLossSummary(
            [new MeaningLossChange(MeaningLossKind.GlossEdited, Id(601), Id(600), "unused",
                [new MeaningLossGlossPart("en", "gone")], 0, 0, 0, 0, [])],
            1, 0, 0, 0, 0, 0, true);
        var report = EmptyGreenReport(ml);
        var page = TrialPage.Of(
            MachineScope.UniqueScratch("motif-no-proj-") + ".fwdata",
            new AvailableTrialResult(report),
            new AlertRead(new ReadingAlertTable.Result(
                new ReadingAlerts(new ReadingAlertSummary(0, 0, new Dictionary<string, long>(), 0, 0, 0, 0.01), []),
                new Dictionary<string, string>()), null),
            new ApplyVerdict.Answer(null),
            TestActors.Person)!;
        var changes = page["changes"]!.AsArray().Select(n => (string)n!).ToArray();
        Assert.Contains(changes, line => line.Contains("0 words in project Texts or dictionary examples", StringComparison.Ordinal));
        Assert.True(TrialPage.Lines(page).Count() <= 25);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(page.ToJsonString()) <= 8192);
    }

    [Fact]
    public void TrialPagePointsToFullReportNotJsonWhenMoreMeaningChangesExist()
    {
        var ml = new MeaningLossSummary(
            [
                new MeaningLossChange(MeaningLossKind.GlossEdited, Id(611), Id(610), "one",
                    [new MeaningLossGlossPart("en", "a")], 0, 0, 0, 0, []),
                new MeaningLossChange(MeaningLossKind.GlossEdited, Id(612), Id(610), "two",
                    [new MeaningLossGlossPart("en", "b")], 0, 0, 0, 0, []),
            ],
            2, 0, 0, 0, 0, 0, true);
        var report = EmptyGreenReport(ml);
        var page = TrialPage.Of(
            MachineScope.UniqueScratch("motif-no-proj-") + ".fwdata",
            new AvailableTrialResult(report),
            new AlertRead(new ReadingAlertTable.Result(
                new ReadingAlerts(new ReadingAlertSummary(0, 0, new Dictionary<string, long>(), 0, 0, 0, 0.01), []),
                new Dictionary<string, string>()), null),
            new ApplyVerdict.Answer(null),
            TestActors.Person)!;
        var changes = string.Join("\n", page["changes"]!.AsArray().Select(n => (string)n!));
        Assert.Contains("--out <file.jsonl> --select report", changes, StringComparison.Ordinal);
        Assert.DoesNotContain("--json", changes, StringComparison.Ordinal);
    }

    [Fact]
    public void ForcedSenseMergeJoinsGlossesUnlessSubsequentEditDropsAPart()
    {
        using var cache = pristine.NewScratch();
        string mergedId = "", intoId = "", survivorAfter = "";
        var analWs = cache.ServiceLocator.WritingSystems.DefaultAnalysisWritingSystem.Id;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var survivor = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            var merged = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(survivor);
            entry.SensesOS.Add(merged);
            survivor.Gloss.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("right", cache.DefaultAnalWs));
            merged.Gloss.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("about", cache.DefaultAnalWs));
            intoId = CanonicalId.FromGuid(survivor.Guid).Value;
            mergedId = CanonicalId.FromGuid(merged.Guid).Value;
            survivor.MergeObject(merged, true);
            survivorAfter = survivor.Gloss.get_String(cache.DefaultAnalWs)?.Text ?? "";
        });

        Assert.Equal("right; about", survivorAfter);
        var preview = JsonSerializer.SerializeToElement(new
        {
            mergedSense = new { id = mergedId, entry = "hak", gloss = new Dictionary<string, string> { [analWs] = "about" } },
            intoSense = new { id = intoId, entry = "hak", gloss = new Dictionary<string, string> { [analWs] = "right" } },
            duplicate = false,
            forced = true,
        });
        var mergeOnly = new[]
        {
            new ExpectedEffect(CanonicalId.Parse(Id(699)), SnapshotFields.LexEntrySenses,
                new Dictionary<string, string>(), new Dictionary<string, string>(), preview),
        };
        // Without a gloss-dropping overlay, LibLCM keeps both gloss parts joined with "; " (no false positive).
        Assert.Empty(MeaningLossFinder.Extract(mergeOnly, beforeCache: null, afterCache: null).Targets);
        Assert.Empty(MeaningLossFinder.Extract(mergeOnly, beforeCache: null, afterCache: cache).Targets);

        // When a subsequent setGloss drops "about" from the survivor, TrialReviewPublisher catches it via overlay.
        var mergeAndEdit = new[]
        {
            mergeOnly[0],
            new ExpectedEffect(CanonicalId.Parse(intoId), SnapshotFields.LexSenseGloss,
                new Dictionary<string, string> { [analWs] = "right; about" },
                new Dictionary<string, string> { [analWs] = "right" }),
        };
        var extracted = MeaningLossFinder.Extract(mergeAndEdit, beforeCache: null, afterCache: null);
        Assert.Contains(extracted.Targets, t => t.TargetId == mergedId && t.Dropped.Any(p => p.Display == "about"));
        Assert.Contains(extracted.Targets, t => t.TargetId == intoId && t.Dropped.Any(p => p.Display == "about"));
    }

    [Fact]
    public async Task TrialReviewPublisherComputesMeaningLossesAndFastRefreshPreservesThem()
    {
        var root = MachineScope.UniqueScratch("motif-ml-pub-");
        Directory.CreateDirectory(root);
        try
        {
            using var cache = pristine.NewScratch();
            string entryId = "", senseId = "";
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
                var sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                sense.Gloss.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("about, right", cache.DefaultAnalWs));
                var ex = cache.ServiceLocator.GetInstance<ILexExampleSentenceFactory>().Create();
                sense.ExamplesOS.Add(ex);
                ex.Example.set_String(cache.DefaultVernWs, TsStringUtils.MakeString("hakex", cache.DefaultVernWs));
                entryId = CanonicalId.FromGuid(entry.Guid).Value;
                senseId = CanonicalId.FromGuid(sense.Guid).Value;
            });
            new FwDataProjectLoader().SavePrivate(cache);
            var fwdata = cache.ProjectId.Path;
            var analWs = cache.ServiceLocator.WritingSystems.DefaultAnalysisWritingSystem.Id;

            using var database = MotifDatabase.OpenOwned(Path.Combine(root, "project.db"),
                new ProjectLocator(fwdata, "project"), MotifSchema.CurrentSchema, new Version(1, 0));
            var proposal = CanonicalId.Mint("proposal/").Value;
            using (var connection = database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($id, $digest, 'proposed');";
                command.Parameters.AddWithValue("$id", proposal);
                command.Parameters.AddWithValue("$digest", "sha256:" + new string('0', 64));
                command.ExecuteNonQuery();
            }

            var proposalJson = JsonSerializer.Serialize(new
            {
                contractVersions = new Dictionary<string, string> { ["lexical"] = "1.0" },
                proposalId = proposal,
                operations = new[]
                {
                    new
                    {
                        operationId = CanonicalId.Mint("op/").Value,
                        kind = "lexical/lexSense/setGloss",
                        entityId = senseId,
                        target = senseId,
                        after = new { ws = analWs, text = "right" },
                    },
                },
            }, MotifJson.CreateOptions());
            var proposalContent = Contract.Parsing.ProposalJsonParser.Parse(proposalJson);
            var intentDigest = IntentDigest.Compute(proposalContent);
            using (var connection = database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE Proposals SET CurrentIntentDigest = $digest WHERE ProposalId = $id;";
                command.Parameters.AddWithValue("$digest", intentDigest);
                command.Parameters.AddWithValue("$id", proposal);
                command.ExecuteNonQuery();
            }

            var effects = new[]
            {
                new ExpectedEffect(CanonicalId.Parse(senseId), SnapshotFields.LexSenseGloss,
                    new Dictionary<string, string> { [analWs] = "about, right" },
                    new Dictionary<string, string> { [analWs] = "right" }),
            };
            var anchor = new BoundDryRunAnchor(intentDigest, "sha256:fp", "sha256:ef", "1.0", "1.0", "v1", "2026-01-01T00:00:00Z");
            var dryRunJson = PublishedDryRunCodec.WritePublished(new DryRun(intentDigest, "note", effects, "sha256:ef", anchor));

            var digest = "sha256:" + new string('a', 64);
            var baseline = new BaselineToken("project", digest, "v1", "2026-01-01T00:00:00Z", digest);
            var planned = new List<ReviewPlannedCase> { new("c/0", "k/0", "hakex", "ws", null, [], []) };
            var inputs = new FrozenReviewInputs("project", proposal, "scope", "manifest", null, [], [], planned);
            var reference = ReviewInputArtifacts.Store(database,
                new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>()) { Baseline = baseline, BaselineFile = fwdata });

            var sig = Sig(entryId, senseId);
            var ev = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "hakex", 0, false, false, false,
                [new ParseAnalysis([new ParseMorph(null, null, null, null)]) { Signature = sig, MorphemeAcceptance = [ReadingAcceptance.LexiconBacked] }], [])
            { SchemaVersion = ParseMorphEvidence.SchemaVersion };
            var beforeAssessment = "assessment/" + Guid.NewGuid().ToString("N");
            var afterAssessment = "assessment/" + Guid.NewGuid().ToString("N");
            var repo = new AssessmentRepository(database);
            repo.Record(new NewAssessmentRecord(beforeAssessment, null, null, "pangloss", "Coverage", "{}",
                "scope", new AssessmentSubject.Words(SIL.Motif.Host.Corpus.Selection.Create("scope", ["hakex"]), "none", "1"),
                JsonSerializer.Serialize(baseline, MotifJson.CreateOptions()), null, null, "grammar", null, null, null,
                new AssessmentRecordMaterial.Words([new AssessedWord("hakex", "analysed", []) { Morphology = ev }], null)));
            repo.Record(new NewAssessmentRecord(afterAssessment, null, null, "pangloss", "Coverage", "{}",
                "scope", new AssessmentSubject.Words(SIL.Motif.Host.Corpus.Selection.Create("scope", ["hakex"]), "none", "1"),
                JsonSerializer.Serialize(baseline, MotifJson.CreateOptions()), null, null, "grammar", null, null, null,
                new AssessmentRecordMaterial.Words([new AssessedWord("hakex", "analysed", []) { Morphology = ev }], null)));

            var input = new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null, ReviewInputs: reference)
            {
                ReviewBaselines = [new ReviewBaselinePartition("ws", ["c/0"], [beforeAssessment])],
            };
            new JobRepository(database).RecordInterrupted("job/ml-pub", "project", "trial",
                JsonSerializer.Serialize(input, MotifJson.CreateOptions()),
                JsonSerializer.Serialize(new
                {
                    assessmentIds = new[] { afterAssessment },
                    reviewAfter = new[] { new ReviewAfterPartition("ws", ["c/0"], [afterAssessment]) },
                }, MotifJson.CreateOptions()),
                "2026-01-01T00:00:00Z", JobStatus.Failed);
            using (var connection = database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE JobPayloads SET DryRunJson = $dryrun WHERE JobId = $id; UPDATE Jobs SET DryRunPublished = 1 WHERE JobId = $id;";
                command.Parameters.AddWithValue("$dryrun", dryRunJson);
                command.Parameters.AddWithValue("$id", "job/ml-pub");
                command.ExecuteNonQuery();
            }

            var publisher = new TrialReviewPublisher(database);
            var firstId = await publisher.PublishAsync(new ReviewPublishRequest("job/ml-pub"), CancellationToken.None);
            var reports = new ReviewReportRepository(database);
            var first = reports.ReadManifest(firstId)!.Summary;
            Assert.Equal("review-v13", first.Pins.AlgorithmVersion);
            Assert.Equal(TrialGateState.Green, first.Gate!.State);
            Assert.NotNull(first.MeaningLosses);
            Assert.True(first.MeaningLosses.ReadingsAvailable);
            var word = Assert.Single(first.MeaningLosses.Changes[0].Words);
            Assert.Equal("hakex", word.Word);
            Assert.True(word.NowhereElse);
            Assert.Equal([new MeaningLossText(MeaningLossSummary.DictionaryExamplesLabel, 1)], word.Texts);
            AssertPublishedSchema(JsonSerializer.Serialize<TrialReviewResult>(new AvailableTrialResult(first), ReviewJson.Options));

            // Fast refresh (with BaselineFile deleted so fastRefresh path runs!) must preserve MeaningLosses.
            var copyPath = Path.Combine(root, "gone-baseline.fwdata");
            File.Copy(fwdata, copyPath);
            var refFast = ReviewInputArtifacts.Store(database,
                new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>()) { Baseline = baseline, BaselineFile = copyPath });
            var inputFast = input with { ReviewInputs = refFast };
            new JobRepository(database).RecordInterrupted("job/ml-fast", "project", "trial",
                JsonSerializer.Serialize(inputFast, MotifJson.CreateOptions()),
                JsonSerializer.Serialize(new
                {
                    assessmentIds = new[] { afterAssessment },
                    reviewAfter = new[] { new ReviewAfterPartition("ws", ["c/0"], [afterAssessment]) },
                }, MotifJson.CreateOptions()),
                "2026-01-01T00:00:00Z", JobStatus.Failed);
            using (var connection = database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE JobPayloads SET DryRunJson = $dryrun WHERE JobId = $id; UPDATE Jobs SET DryRunPublished = 1 WHERE JobId = $id;";
                command.Parameters.AddWithValue("$dryrun", dryRunJson);
                command.Parameters.AddWithValue("$id", "job/ml-fast");
                command.ExecuteNonQuery();
            }
            var pub1 = await publisher.PublishAsync(new ReviewPublishRequest("job/ml-fast"), CancellationToken.None);
            File.Delete(copyPath);
            var pub2 = await publisher.PublishAsync(
                new ReviewPublishRequest("job/ml-fast", DeclaredBy: "person:tester", ExpectedWork: "fast refresh check"),
                CancellationToken.None);
            var afterFast = reports.ReadManifest(pub2)!.Summary;
            Assert.NotEqual(pub1, pub2);
            Assert.NotNull(afterFast.MeaningLosses);
            Assert.Equal(reports.ReadManifest(pub1)!.Summary.MeaningLosses!.Changes[0].Words[0].Word,
                afterFast.MeaningLosses.Changes[0].Words[0].Word);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static ReportView EmptyGreenReport(MeaningLossSummary? meaningLosses) =>
        new("motif.proposal-review-report", 1, "r1", "d1", DetailLevel.Summary,
            new ReportPins("p", "prop", null, "intent", null, [], "j",
                new BaselineToken("p", "sha256:" + new string('a', 64), "v1", "2026-01-01T00:00:00Z", "sha256:" + new string('b', 64)),
                new CandidatePin("c", null, null), null, [], 0, null, null, new WarningCheckPins(null, null), [], "m", "review-v11"),
            new Freshness(FreshnessRelation.Current, []),
            new ReviewSummary("No red flags means only 'not bad', never 'good'.", [],
                new IncompleteSummary("Incomplete", 0, 0, new IncompleteSide(0, 0, []), new IncompleteSide(0, 0, []), [], 0),
                new WordformSummary(1, new Coverage(1, 1, 0, 0, 100.0, CoveragePrecision.Exact, []), new Coverage(1, 1, 0, 0, 100.0, CoveragePrecision.Exact, []), 0, 0),
                new ApprovedSummary(0, 0, 0, 0, 0),
                new CoverageSummary(0, new Coverage(0, 0, 0, 0, null, CoveragePrecision.Exact, []), new Coverage(0, 0, 0, 0, null, CoveragePrecision.Exact, []), null),
                new CoverageSummary(0, new Coverage(0, 0, 0, 0, null, CoveragePrecision.Exact, []), new Coverage(0, 0, 0, 0, null, CoveragePrecision.Exact, []), null),
                [], new NegativeSummary(0, 0, 0, 0), new ParserWorkChange(),
                new WarningSummary(0, 0, 0), [], new EffectsSummary(null, false), []),
            [.. Enum.GetValues<ReviewFlagId>().Select(id => new FlagEvidence(id, EvidenceState.Complete, [], 0))],
            [], DetailAvailability.Available, [], null, null, null, [])
        {
            Gate = new TrialGate(TrialGateState.Green, "Green.", 0, [], [], []),
            ChangeFacts = new TrialChangeFacts([], []),
            MeaningLosses = meaningLosses,
        };

    private static readonly Lazy<Json.Schema.JsonSchema> ReportSchema = new(() =>
    {
        using var stream = typeof(ReportView).Assembly.GetManifestResourceStream(
            "SIL.Motif.Contract.Schemas.proposal-review-report.schema.json")!;
        return Json.Schema.JsonSchema.FromText(
            new StreamReader(stream).ReadToEnd(),
            new Json.Schema.BuildOptions { SchemaRegistry = new Json.Schema.SchemaRegistry() });
    });

    private static void AssertPublishedSchema(string json)
    {
        using var document = JsonDocument.Parse(json);
        var result = ReportSchema.Value
            .Evaluate(document.RootElement, new Json.Schema.EvaluationOptions { OutputFormat = Json.Schema.OutputFormat.List });
        Assert.True(result.IsValid, string.Join("; ", (result.Details ?? []).Where(detail => !detail.IsValid && detail.Errors is not null)
            .Select(detail => detail.InstanceLocation + " " + detail.EvaluationPath + " " + string.Join(",", detail.Errors!.Values))));
    }
}
