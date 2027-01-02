using SIL.Motif.Tests.TestFixtures;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using SIL.Motif.Contract.Review;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Jobs;
using Xunit;

namespace SIL.Motif.Tests.Contract.Review;

public sealed class ReviewReportExpandedTests
{
    [Fact]
    public void RetirementRowsAndAttestationRoundTripStrictlyAndMatchTheSchema()
    {
        var signature = new SIL.Motif.Contract.HandAnalysis.ReadingSignature(
            SIL.Motif.Tests.TestFixtures.ReadingSignatureFixture.NativeFacts(true));
        var losses = new TrialLosses([], [], [new TrialLostReading("w", "c", signature.Id, false, false, [])
            { Signature = signature, Count = 2, RemainingReadingCount = 1 }])
        { RetirementAttestation = new TrialRetirementAttestation("sha256:r", true, ["w"], 1, 2, 1, []) { NextCursor = "cDI" } };
        var json = JsonSerializer.Serialize(losses, ReviewJson.Options);
        AssertSchema(json, "TrialLosses");
        var back = JsonSerializer.Deserialize<TrialLosses>(json, ReviewJson.Options)!;
        Assert.Equal(signature, back.NewlyLostReadings.Single().Signature);
        Assert.Equal(2, back.NewlyLostReadings.Single().Count);
        Assert.True(back.RetirementAttestation!.Complete);
        Assert.Equal(1, back.RetirementAttestation.RowCount);
        Assert.Equal("cDI", back.RetirementAttestation.NextCursor);
        var extra = JsonNode.Parse(json)!.AsObject();
        extra["retirementAttestation"]!["extra"] = 1;
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<TrialLosses>(extra.ToJsonString(), ReviewJson.Options));
        var bare = JsonSerializer.Serialize(new TrialLosses([], [], []), ReviewJson.Options);
        Assert.DoesNotContain("retirementAttestation", bare);
        Assert.DoesNotContain("partialLosses", bare);
        AssertSchema(bare, "TrialLosses");
    }

    [Fact]
    public void PartialLossesRoundTripStrictlyAndMatchTheSchema()
    {
        var losses = new TrialLosses([], [], [])
        {
            PartialLosses = new TrialPartialLosses(25, 23)
            {
                AllomorphOnly = new TrialAllomorphOnlyChanges(2,
                    [new AllomorphChangeGroup("e1", "m1", "a1", "a2", 2, "word")]),
                SenseReduced = new TrialSenseReducedChanges(1,
                    [new SenseReducedGroup("e2", "m2", ["s3"], 1, "stem")]),
            },
        };
        var json = JsonSerializer.Serialize(losses, ReviewJson.Options);
        AssertSchema(json, "TrialLosses");
        var back = JsonSerializer.Deserialize<TrialLosses>(json, ReviewJson.Options)!;
        Assert.Equal(25, back.PartialLosses!.WordCount);
        Assert.Equal(23, back.PartialLosses.UndeclaredWordCount);
        Assert.Equal("a2", Assert.Single(back.PartialLosses.AllomorphOnly!.Changes).NewAllomorphId);
        Assert.Equal(["s3"], Assert.Single(back.PartialLosses.SenseReduced!.Changes).RemovedSenseIds);

        var extra = JsonNode.Parse(json)!.AsObject();
        extra["partialLosses"]!["extra"] = 1;
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<TrialLosses>(extra.ToJsonString(), ReviewJson.Options));
        var extraAllo = JsonNode.Parse(json)!.AsObject();
        extraAllo["partialLosses"]!["allomorphOnly"]!["changes"]![0]!["extra"] = 1;
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<TrialLosses>(extraAllo.ToJsonString(), ReviewJson.Options));
        var extraSense = JsonNode.Parse(json)!.AsObject();
        extraSense["partialLosses"]!["senseReduced"]!["changes"]![0]!["extra"] = 1;
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<TrialLosses>(extraSense.ToJsonString(), ReviewJson.Options));

        var bare = JsonSerializer.Serialize(new TrialPartialLosses(2, 1), ReviewJson.Options);
        Assert.DoesNotContain("allomorphOnly", bare);
        Assert.DoesNotContain("senseReduced", bare);

        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(new TrialPartialLosses(-1, 0), ReviewJson.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(new TrialPartialLosses(1, 2), ReviewJson.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(
            new TrialAllomorphOnlyChanges(-1, []), ReviewJson.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(
            new AllomorphChangeGroup("e", "m", "a", "b", -1, "w"), ReviewJson.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(
            new TrialSenseReducedChanges(-1, []), ReviewJson.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(
            new SenseReducedGroup("e", "m", ["s"], -1, "w"), ReviewJson.Options));
    }

    [Fact]
    public void WarningSummaryAddedRoundTripsStrictlyAndMatchesTheSchema()
    {
        var bare = new WarningSummary(0, 0, 0);
        var bareJson = JsonSerializer.Serialize(bare, ReviewJson.Options);
        Assert.False(JsonNode.Parse(bareJson)!.AsObject().ContainsKey("added"));
        AssertSchema(bareJson, "WarningSummary");

        var summary = new WarningSummary(1, 0, 0)
        {
            Added = [new NewWarning("rule.skip", "warning", "Skipped rule", ["obj-1"])],
        };
        var json = JsonSerializer.Serialize(summary, ReviewJson.Options);
        AssertSchema(json, "WarningSummary");
        var back = JsonSerializer.Deserialize<WarningSummary>(json, ReviewJson.Options)!;
        var item = Assert.Single(back.Added!);
        Assert.Equal("rule.skip", item.Code);
        Assert.Equal("warning", item.Severity);
        Assert.Equal("Skipped rule", item.Description);
        Assert.Equal(["obj-1"], item.SubjectIds);

        var extra = JsonNode.Parse(json)!.AsObject();
        extra["added"]![0]!["extra"] = 1;
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<WarningSummary>(extra.ToJsonString(), ReviewJson.Options));
    }

    [Fact]
    public void ParseReuseSummaryRoundTripsStrictlyAndMatchesTheSchema()
    {
        var bare = new ParseReuseSummary();
        var bareJson = JsonSerializer.Serialize(bare, ReviewJson.Options);
        Assert.Equal("{}", bareJson);
        AssertSchema(bareJson, "ParseReuseSummary");

        var summary = new ParseReuseSummary(
            Before: new SideReuseCounts(120, 30) { ReuseRefusedReason = "parser version changed" },
            After: new SideReuseCounts(90, 60));
        var json = JsonSerializer.Serialize(summary, ReviewJson.Options);
        AssertSchema(json, "ParseReuseSummary");
        var back = JsonSerializer.Deserialize<ParseReuseSummary>(json, ReviewJson.Options)!;
        Assert.Equal(120, back.Before!.ReusedWords);
        Assert.Equal(30, back.Before.ParsedWords);
        Assert.Equal("parser version changed", back.Before.ReuseRefusedReason);
        Assert.Equal(90, back.After!.ReusedWords);
        Assert.Equal(60, back.After.ParsedWords);
        Assert.Null(back.After.ReuseRefusedReason);

        var extra = JsonNode.Parse(json)!.AsObject();
        extra["before"]!["extra"] = 1;
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ParseReuseSummary>(extra.ToJsonString(), ReviewJson.Options));
    }

    [Fact]
    public void RetirementRowCountsRequireASignatureAndRejectInvalidValues()
    {
        var signature = new SIL.Motif.Contract.HandAnalysis.ReadingSignature(
            SIL.Motif.Tests.TestFixtures.ReadingSignatureFixture.NativeFacts(true));
        foreach (var row in new[]
        {
            new TrialLostReading("w", "c", "r", false, false, []) { Count = 1 },
            new TrialLostReading("w", "c", "r", false, false, []) { Signature = signature },
            new TrialLostReading("w", "c", "r", false, false, []) { Signature = signature, Count = 0, RemainingReadingCount = 0 },
            new TrialLostReading("w", "c", "r", false, false, []) { Signature = signature, Count = 1, RemainingReadingCount = -1 },
        })
            Assert.Throws<JsonException>(() => JsonSerializer.Serialize(row, ReviewJson.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(
            new TrialRetirementAttestation("d", true, ["w"], -1, 0, 0, []), ReviewJson.Options));
        foreach (var attestation in new[]
        {
            new TrialRetirementAttestation("d", true, ["w"], 0, 0, -1, []),
        })
            Assert.Throws<JsonException>(() => JsonSerializer.Serialize(attestation, ReviewJson.Options));
    }

    [Fact]
    public void TheSchemaTellsAGateNotToSumAssertionRowsAndSignatureRows()
    {
        var description = ReadSchema()["$defs"]!["TrialLostReading"]!["description"]!.GetValue<string>();
        Assert.Contains("must not sum across the two kinds", description);
    }

    [Fact]
    public void EveryRowKindRoundTripsStrictly()
    {
        Type[] types = [typeof(WordRow), typeof(TokenRow), typeof(CellRow), typeof(DiagnosticRow),
            typeof(FindingRow), typeof(EffectRow), typeof(EvidenceRow), typeof(ReadingRow),
            typeof(ExpectationRow), typeof(SourceRow), typeof(SetRow)];
        foreach (var type in types)
        {
            var row = (ReviewRow)Create(type);
            if (row is WordRow word)
                row = word with { SamplePositions = [(TokenRow)Create(typeof(TokenRow))], SamplePositionsTotal = 1 };
            var json = JsonSerializer.Serialize(row, ReviewJson.Options);
            Assert.Equal(type, JsonSerializer.Deserialize<ReviewRow>(json, ReviewJson.Options)!.GetType());
            var invalid = JsonNode.Parse(json)!.AsObject();
            invalid["extra"] = 1;
            // A word row passes over a member it no longer has, so an older saved report still reads.
            if (type != typeof(WordRow))
                Assert.Throws<JsonException>(
                    () => JsonSerializer.Deserialize<ReviewRow>(invalid.ToJsonString(), ReviewJson.Options));
            AssertSchema(json, "ReviewRow");
        }
    }

    [Fact]
    public void UnavailableReadingIdentityRoundTripsWithAnExplicitNullDigest()
    {
        ReviewRow row = new ReadingRow(null, Side.Before, IdentityState.Unavailable,
            [new Morph("form", "msa", [], "", "")], true, [], []);
        var json = JsonSerializer.Serialize(row, ReviewJson.Options);
        var fields = JsonNode.Parse(json)!.AsObject();
        Assert.True(fields.ContainsKey("identityDigest"));
        Assert.Null(fields["identityDigest"]);
        Assert.Equal("unavailable", fields["identityState"]!.GetValue<string>());
        Assert.Equal(IdentityState.Unavailable,
            Assert.IsType<ReadingRow>(JsonSerializer.Deserialize<ReviewRow>(json, ReviewJson.Options)).IdentityState);
        AssertSchema(json, "ReadingRow");
    }

    [Fact]
    public void AffectedPositionCountsMatchTheSchema()
    {
        var group = new CauseGroup("no-parse", 1, "words", [], 1,
            new ReadTarget(TargetKind.Resource, "detail", "motif://detail", null, null)) { SamplePositionsTotal = 6 };
        AssertSchema(JsonSerializer.Serialize(group, ReviewJson.Options), "CauseGroup");
    }

    [Theory]
    [InlineData(IdentityState.Exact)]
    [InlineData(IdentityState.Guessed)]
    public void SchemaAndRuntimeRequireADigestForKnownReadingIdentity(IdentityState state)
    {
        ReviewRow row = new ReadingRow("digest", Side.Before, state, [], true, [], []);
        var fields = JsonSerializer.SerializeToNode(row, ReviewJson.Options)!.AsObject();
        AssertSchema(fields.ToJsonString(), "ReadingRow");
        fields["identityDigest"] = null;
        var invalid = fields.ToJsonString();
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ReviewRow>(invalid, ReviewJson.Options));
        AssertSchema(invalid, "ReadingRow", expectedValid: false);
    }

    [Fact]
    public void EveryFlagFactsKindRoundTripsStrictly()
    {
        Type[] types = [typeof(NewWordFacts), typeof(ReadingLossFacts), typeof(NegativeFacts),
            typeof(ParserWorkChange), typeof(NewFindingFacts)];
        foreach (var type in types)
        {
            var facts = (FlagFacts)Create(type);
            var json = JsonSerializer.Serialize(facts, ReviewJson.Options);
            Assert.Equal(type, JsonSerializer.Deserialize<FlagFacts>(json, ReviewJson.Options)!.GetType());
            AssertSchema(json, "FlagFacts");
        }
    }

    [Fact]
    public void EveryResultStateValidatesAgainstSchema()
    {
        var report = CreateReport();
        TrialReviewResult[] values =
        [
            new NoTrialResult("p", []), new PendingTrialResult("p", "j", "running", null, []),
            new AppliedTrialResult("p", null, null, null, "n", []),
            new AppliedTrialResult("p", "2026-11-19T10:00:00Z", "r", new KeptTrial("j", "Current", null, "green", null), "n", []),
            new TrialJobResult("p", "j", JobStatus.Cancelled, null, null),
            new TrialJobResult("p", "j", JobStatus.Completed, report.ReportId, report.ReportDigest),
            new AvailableTrialResult(report),
        ];
        foreach (var value in values)
        {
            var json = JsonSerializer.Serialize(value, ReviewJson.Options);
            Assert.Equal(value.GetType(), JsonSerializer.Deserialize<TrialReviewResult>(json, ReviewJson.Options)!.GetType());
            AssertSchema(json, "TrialReviewResult");
        }
    }

    [Fact]
    public void BaselineTokenRequiresEveryFieldAndRejectsUnknownFields()
    {
        var json = JsonSerializer.Serialize<TrialReviewResult>(new AvailableTrialResult(CreateReport()), ReviewJson.Options);
        var node = JsonNode.Parse(json)!.AsObject();
        var baseline = node["report"]!["pins"]!["baselineToken"]!.AsObject();
        baseline.Remove("capturedHostSessionId");
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<TrialReviewResult>(node.ToJsonString(), ReviewJson.Options));
        baseline["capturedHostSessionId"] = null;
        baseline["unknown"] = 1;
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<TrialReviewResult>(node.ToJsonString(), ReviewJson.Options));
    }

    [Fact]
    public void ExistingRefusalEnvelopeValidatesAgainstSchema()
    {
        AssertSchema("{\"ok\":false,\"code\":\"invalid\",\"reason\":\"InvalidArgument\",\"retrySafe\":false,\"message\":\"Invalid selector\",\"facts\":{},\"next\":\"Fix the selector\"}", "RefusalEnvelope");
        AssertSchema("{\"ok\":false,\"code\":\"job.wait-timeout\",\"reason\":\"Busy\",\"retrySafe\":true,\"jobId\":\"job/1\",\"message\":\"Timed out\",\"facts\":{\"jobId\":\"job/1\"},\"next\":\"Wait again\"}", "RefusalEnvelope");
    }

    [Fact]
    public void EveryJsonSerializedReportViewPropertyIsDeclaredInTheSchema()
    {
        var options = new JsonSerializerOptions(ReviewJson.Options)
        {
            TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
        };
        var typeInfo = options.GetTypeInfo(typeof(ReportView));
        var expected = typeInfo.Properties
            // An ignored property stays in the contract with no getter.
            .Where(property => !property.IsExtensionData && property.Get is not null)
            .Select(property => property.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var actual = ReadSchema()["$defs"]!["ReportView"]!["properties"]!.AsObject()
            .Select(item => item.Key)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var missing = expected.Except(actual, StringComparer.Ordinal).ToArray();
        var extra = actual.Except(expected, StringComparer.Ordinal).ToArray();
        Assert.True(missing.Length == 0 && extra.Length == 0,
            $"ReportView schema mismatch. Missing: [{string.Join(", ", missing)}]. Extra: [{string.Join(", ", extra)}].");
    }

    [Fact]
    public void ReportViewWithCountedChangesValidatesAgainstSchema()
    {
        IReadOnlyList<IReadOnlyList<TrialMorphemeIds>> readings = [[new TrialMorphemeIds("entry", null)]];
        var group = new TrialWordGroup(1, null, [new TrialChangeWord("word", 2, readings, [])]);
        var report = CreateReport() with
        {
            ChangeFacts = new TrialChangeFacts(
                [.. Enum.GetValues<TrialChangeKind>().Select(kind => new TrialKindCount(kind, group, 0))],
                [new TrialQuestionWords(TrialHoldKind.LostGoldReadings, group)])
            { Incomplete = true },
        };

        AssertSchema(JsonSerializer.Serialize(report, ReviewJson.Options), "ReportView");
    }

    [Fact]
    public void ReportViewWithAllOptionalMetadataFieldsValidatesAgainstSchema()
    {
        var report = CreateReport() with
        {
            GuideSections = new SIL.Motif.Contract.Responses.GuideSectionsAffected(
                1, [new SIL.Motif.Contract.Responses.AffectedGuideSection("s1", "GDR-1", "Rules", "links-changed-object", 3, 1)]),
            Reaffirmations = new SIL.Motif.Contract.Responses.GuideReaffirmations(
                1, [new SIL.Motif.Contract.Responses.GuideReaffirmation("p1", "alice", "kept")]),
            Sample = "working-set",
            SampleWords = 42,
            WordListDigest = "sha256:" + new string('c', 64),
            Affected = new SIL.Motif.Contract.Responses.TrialAffected(
                "auto", "affected", 10, 100, "sha256:" + new string('d', 64), null,
                [new SIL.Motif.Contract.Responses.TrialAffectedFallback("q1", "before", "code")],
                new SIL.Motif.Contract.Responses.TrialAffectedMarks(1, 1, 0),
                new SIL.Motif.Contract.Responses.TrialAffectedScreen("pangloss", 0.5))
            {
                BudgetWords = 1,
                NoBaselineRow = 0,
                RepairedBaselineRows = 0,
                GateWords = 2,
                ScreenCost = new SIL.Motif.Contract.Responses.TrialScreenCost("screened", "ok", 10.0, 1.0),
                WholeCorpusOperationId = "op-1",
                WholeCorpusDetail = "example unmarkable reason",
            },
            Canary = new SIL.Motif.Contract.Responses.TrialCanary(5, 12345L, "sha256:" + new string('e', 64))
            {
                Requested = 5,
            },
            DeclaredCappedButParsed = ["word"],
            GainTargets = [new GainTarget("word", GainTargets.Gained)],
            HermitCrabDrops = new SIL.Motif.Contract.Responses.HermitCrabDrops(
                [new SIL.Motif.Contract.Responses.HermitCrabDroppedForm("entry", "Ana", "Ana", false, "A")], 1)
            {
                Omitted = 2,
            },
            ApprovedMatches = new ApprovedAnalysisSummary(
                new ApprovedAuthorityTotals(10, 4, 8, 9, 10, 10, 10, 1.5, 1.6, 2,
                    [new ApprovedMatchMismatch("beta", 30, 1, 2, true)]),
                new ApprovedAuthorityTotals(2, 1, 2, 2, 2, 2, 2, 1.0, 1.0, 0, [])),
            Unsegmentable = new SIL.Motif.Contract.Parsing.UnsegmentableAuditSummary(0, 2, 0, 5, 2, 0,
                [new SIL.Motif.Contract.Parsing.UnsegmentableCause("- (U+002D)",
                    SIL.Motif.Contract.Parsing.UnsegmentableKind.MissingGrapheme, 2, 5, ["a-b"])]),
            ChangeFacts = new TrialChangeFacts([], [])
            {
                SurfaceEchoes = new SIL.Motif.Contract.Diagnostics.SurfaceEchoSummary(
                    20, 3, 1, 0, 2, 2, 15, 100, 4, 19, true,
                    [new SIL.Motif.Contract.Diagnostics.SurfaceEchoExample("e1", "s1", "geavah", "geavah", false,
                        SIL.Motif.Contract.Diagnostics.SurfaceEchoKind.ExactForm, 12)]),
                NeverFiredAllomorphs = new NeverFiredAllomorphsSummary(2, 1, 10,
                    [
                        new NeverFiredAllomorph("lcm:00000000000000000000000000000001", "ga", "ka", ["/ w _ po #"]),
                        new NeverFiredAllomorph("lcm:00000000000000000000000000000002", null, null, []),
                    ])
                {
                    Incomplete = true,
                },
            },
        };
        var json = JsonSerializer.Serialize(report, ReviewJson.Options);
        AssertSchema(json, "ReportView");
        var back = JsonSerializer.Deserialize<ReportView>(json, ReviewJson.Options)!;
        Assert.Equal("working-set", back.Sample);
        Assert.Equal(42, back.SampleWords);
        Assert.Equal(GainTargets.Gained, Assert.Single(back.GainTargets!).Status);
        Assert.Equal(8, back.ApprovedMatches!.Person!.AfterExactMatched);
        Assert.Equal(2, back.Unsegmentable!.AfterWordTypes);
        Assert.Equal(4, back.ChangeFacts!.SurfaceEchoes!.NewlyReadEchoWords);
        Assert.True(back.ChangeFacts!.NeverFiredAllomorphs!.Incomplete);
        Assert.Equal("ga", back.ChangeFacts!.NeverFiredAllomorphs!.NeverFired[0].Form);
        Assert.Null(back.ChangeFacts!.NeverFiredAllomorphs!.NeverFired[1].Form);
        Assert.Null(back.ChangeFacts!.NeverFiredAllomorphs!.NeverFired[1].EntryHeadword);
    }

    [Fact]
    public void SchemaKeepsTheSpecifiedSummaryAndRowFields()
    {
        var expected = new Dictionary<string, string>
        {
            ["ReportView"] = "schema schemaVersion reportId reportDigest detail pins freshness summary flagEvidence limitations detailAvailability sections page word trace links stoppedWords stoppedWordsTotal stoppedRefusedWords stoppedDeclarableWords stoppedDepthWords gate losses regressions heldWords declaredGate lossDeclarations laterDeclarations judgedUtc droppedGrammar hermitCrabDrops guideSections reaffirmations sample sampleWords wordListDigest affected canary build heldWaivedWords doubledWords splitListedWords expectedSplitListedReason unusedSplitListedReason patternExcused patternExcusedTotal openWords openWaivedWords declaredOpenButRead expectedCappedWords expectedWorkReason unusedWorkReason declaredCappedButParsed gainTargets changeFacts meaningLosses approvedMatches unsegmentable",
            ["ReviewSummary"] = "notice flags incomplete wordforms approved sampledTokens paradigmCells controls negatives parserWork parseCost parseReuse warnings parsimony effects sectionCounts gains ruleAttempts",
            ["FlagFact"] = "id text wordCount readingCount evidenceState sectionIds sampleEventIds facts",
            ["ParserWorkChange"] = "kind wordsCompared wordsWithIncrease workBefore workAfter ratio limitRatio overLimit leftOut grammarLoadedInPart largestIncreases",
            ["WordRow"] = "rowKind caseKey wordKey word writingSystemId before after flagIds causes setIds membershipsTotal expectationsTotal attribution links samplePositions samplePositionsTotal otherCases",
            ["WordCase"] = "caseKey before after flagIds setIds links",
            ["TokenRow"] = "rowKind caseId wordKey occurrenceId weight sourceLocator before after links",
            ["CellRow"] = "rowKind setId cellId lexemeId features variantCount before after links",
            ["DiagnosticRow"] = "rowKind eventId diagnosticKey code change severity beforeSeverity subjectIds description attribution links",
            ["FindingRow"] = "rowKind eventId measureId findingId change group unit tier disposition evidenceDigest links",
            ["EffectRow"] = "rowKind operationId summary detail",
            ["EvidenceRow"] = "rowKind id kind pins limitations",
            ["ReadingRow"] = "rowKind identityDigest side identityState morphs occurrences observed expectationIds sourceRefs signature splitOfListedEntry",
            ["ExpectationRow"] = "rowKind id assertion reference actorId revisionId readingIdentityDigest context sourceRefs before after",
            ["TraceNode"] = "id parentId kind label reasonCode objectRefs children detailTruncated",
            ["SourceRow"] = "rowKind id citation locator excerpt excerptComplete actorId",
            ["SetRow"] = "rowKind id name role membershipDigest expectationDigest memberships words expectations links",
        };
        var definitions = ReadSchema()["$defs"]!;
        foreach (var (name, names) in expected)
        {
            var properties = definitions[name]!["properties"]!.AsObject().Select(item => item.Key).Order();
            Assert.Equal(names.Split(' ').Order(), properties);
        }
    }

    [Fact]
    public void EveryPublicEnumRejectsNumericAndUnknownValues()
    {
        var types = typeof(ReviewFlagId).Assembly.GetTypes()
            .Where(type => type.Namespace == typeof(ReviewFlagId).Namespace && type.IsEnum);
        foreach (var type in types)
        {
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("0", type, ReviewJson.Options));
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("\"not-a-value\"", type, ReviewJson.Options));
        }
    }

    [Fact]
    public void SelectorsAreValidatedBeforeWork()
    {
        var read = new ReviewReadRequest("project", "proposal");
        Assert.Null(read.Validate());
        Assert.Throws<ArgumentException>(() => new ReviewReportId(" "));
        Assert.NotNull((read with { ReportId = " " }).Validate());
        Assert.Equal(DetailLevel.Summary, read.EffectiveDetail);
        Assert.Equal(DetailLevel.Failures, (read with { Section = "warnings" }).EffectiveDetail);
        Assert.Equal(DetailLevel.Full, (read with { Case = "case" }).EffectiveDetail);
        Assert.NotNull((read with { JobId = "job", ReportId = "report" }).Validate());
        Assert.NotNull((read with { Word = "word", Case = "case" }).Validate());
        Assert.NotNull((read with { Trace = true }).Validate());
        Assert.NotNull((read with { Word = "word", Detail = DetailLevel.Summary }).Validate());
        Assert.NotNull((read with { Cursor = "cursor" }).Validate());
        Assert.NotNull((read with { Detail = DetailLevel.Full, Limit = 201 }).Validate());
        Assert.Null((read with { Word = "word", Trace = true, Filter = "all" }).Validate());
    }

    [Fact]
    public void PublicContractHasNoVerdictAuthorizationOrRawCostFields()
    {
        var schema = ReadSchema();
        string[] forbidden = ["verdict", "passed", "blocked", "score", "acceptable", "canApply", "reportClean", "elapsedMs", "baselineWork", "trialWork"];
        foreach (var definition in schema["$defs"]!.AsObject())
        {
            var properties = definition.Value?["properties"] as JsonObject;
            if (properties is null) continue;
            foreach (var key in forbidden) Assert.False(properties.ContainsKey(key), $"{definition.Key}.{key}");
        }
    }

    [Fact]
    public void AReportWrittenWithoutGainsReadsWithNullGains()
    {
        var report = CreateReport();
        Assert.Null(report.Summary.Gains);
        var json = JsonSerializer.Serialize(report, ReviewJson.Options);
        JsonAssert.LacksKey(json, "gains");
        Assert.Null(JsonSerializer.Deserialize<ReportView>(json, ReviewJson.Options)!.Summary.Gains);
        var withGains = report with { Summary = report.Summary with
            { Gains = GainSummary.Create(1, 2, GrammarSizeDelta.None, GainGatePolicy.Default, false) } };
        var round = JsonSerializer.Deserialize<ReportView>(JsonSerializer.Serialize(withGains, ReviewJson.Options), ReviewJson.Options)!;
        Assert.Equal(withGains.Summary.Gains, round.Summary.Gains);
    }

    [Fact]
    public void AReportWrittenWithoutSameShapesReadsWithNullAndOneWithThemRoundTrips()
    {
        var report = CreateReport();
        var json = JsonSerializer.Serialize(report, ReviewJson.Options);
        JsonAssert.LacksKey(json, "ruleAttempts");
        Assert.Null(JsonSerializer.Deserialize<ReportView>(json, ReviewJson.Options)!.Summary.SameShapes);
        var summary = new SameShapeSummary(5, 7, [new SameShapeGroupRow("shape", 6, ["a", "b"])]);
        var with = report with { Summary = report.Summary with { SameShapes = summary } };
        var round = JsonSerializer.Deserialize<ReportView>(JsonSerializer.Serialize(with, ReviewJson.Options), ReviewJson.Options)!;
        Assert.Equal("shape", Assert.Single(round.Summary.SameShapes!.Groups).ShapeKey);
        Assert.Contains("\"ruleAttempts\"", JsonSerializer.Serialize(with, ReviewJson.Options));
    }

    [Fact]
    public void AReportWrittenWithoutGdrSyncReadsWithNullAndOneWithItRoundTrips()
    {
        var report = CreateReport();
        var json = JsonSerializer.Serialize(report, ReviewJson.Options);
        JsonAssert.LacksKey(json, "gdrSync");
        Assert.Null(JsonSerializer.Deserialize<ReportView>(json, ReviewJson.Options)!.Summary.GdrSync);
        var finding = new SIL.Motif.Contract.Responses.GdrSyncFinding("guide.no-records", "none", null, null, null, 0, []);
        var check = new SIL.Motif.Contract.Responses.GdrCheckResponse(true, false, [], [finding],
            new SIL.Motif.Contract.Responses.GdrSyncCounts(0, 0, 0, 0, 0, []));
        var with = report with { Summary = report.Summary with { GdrSync = check } };
        var round = JsonSerializer.Deserialize<ReportView>(JsonSerializer.Serialize(with, ReviewJson.Options), ReviewJson.Options)!;
        Assert.Equal("guide.no-records", Assert.Single(round.Summary.GdrSync!.Findings).Code);
    }

    [Fact]
    public void WordformSummaryWithDeclaredOnlyValidatesAgainstSchemaAndRejectsInvalidCounts()
    {
        var report = CreateReport();
        var with = report with
        {
            Summary = report.Summary with
            {
                Wordforms = report.Summary.Wordforms with
                {
                    DeclaredOnly = new DeclaredOnlySummary(10, 9, 10),
                },
            },
        };
        var json = JsonSerializer.Serialize(with, ReviewJson.Options);
        AssertSchema(json, "ReportView");
        var round = JsonSerializer.Deserialize<ReportView>(json, ReviewJson.Options)!;
        Assert.Equal(new DeclaredOnlySummary(10, 9, 10), round.Summary.Wordforms.DeclaredOnly);

        var without = JsonSerializer.Serialize(report, ReviewJson.Options);
        Assert.DoesNotContain("declaredOnly", without);

        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(
            new DeclaredOnlySummary(2, 3, 2), ReviewJson.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<DeclaredOnlySummary>(
            """{"count":2,"beforeParsed":2,"afterParsed":3}""", ReviewJson.Options));
    }

    internal static ReportView CreateReport()
    {
        var report = (ReportView)Create(typeof(ReportView));
        return report with
        {
            Schema = "motif.proposal-review-report", SchemaVersion = 1,
            Summary = report.Summary with
            {
                Notice = "No red flags means only 'not bad', never 'good'.",
                Incomplete = report.Summary.Incomplete with { Label = "Incomplete" },
            },
            FlagEvidence = Enum.GetValues<ReviewFlagId>()
                .Select(id => new FlagEvidence(id, EvidenceState.Unavailable, [], 0)).ToArray(),
        };
    }

    private static object Create(Type type)
    {
        if (type == typeof(BaselineToken)) return new BaselineToken("project", "sha256:" + new string('a', 64), "v1",
            "2026-01-01T00:00:00Z", "sha256:" + new string('b', 64));
        if (type == typeof(string)) return "test";
        if (type == typeof(long)) return 1L;
        if (type == typeof(int)) return 1;
        if (type == typeof(double)) return 1d;
        if (type == typeof(bool)) return false;
        if (type.IsEnum) return Enum.GetValues(type).GetValue(0)!;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
            return Array.CreateInstance(type.GetGenericArguments()[0], 0);
        if (type == typeof(ReadTarget)) return new ReadTarget(TargetKind.Resource, "test", "motif://test", null, null);
        if (type == typeof(EvidencePin)) return Create(typeof(SetEvidencePin));
        if (type == typeof(FlagFacts)) return new ParserWorkChange();
        if (type == typeof(ParserWorkChange)) return new ParserWorkChange();
        if (type == typeof(ReadingRow)) return new ReadingRow("test", Side.Before, IdentityState.Exact, [], true, [], []);
        var constructor = type.GetConstructors().Single();
        return constructor.Invoke(constructor.GetParameters().Select(p =>
            Nullable.GetUnderlyingType(p.ParameterType) is not null ||
            new NullabilityInfoContext().Create(p).ReadState == NullabilityState.Nullable
                ? null : Create(p.ParameterType)).ToArray());
    }

    private static JsonObject ReadSchema()
    {
        using var stream = typeof(ReportView).Assembly.GetManifestResourceStream(
            "SIL.Motif.Contract.Schemas.proposal-review-report.schema.json")!;
        return JsonNode.Parse(stream)!.AsObject();
    }

    private static void AssertSchema(string json, string definition, bool expectedValid = true)
    {
        var schema = ReadSchema();
        schema["$id"] = "https://example.test/review-schema/" + Guid.NewGuid();
        schema["$ref"] = "#/$defs/" + definition;
        using var doc = JsonDocument.Parse(json);
        var result = JsonSchema.FromText(schema.ToJsonString()).Evaluate(doc.RootElement);
        Assert.True(result.IsValid == expectedValid, result.ToString());
    }
}
