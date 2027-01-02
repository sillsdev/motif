using System.Globalization;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

public sealed class TrialFastRefreshTests
{
    private readonly IDisposable? _parser = FakeParser.WhenNonePinned();

    private static ProposalCompareExports.FormSpec Word(string word, int[] before, int[] after) =>
        new(word, before, after, "ws");

    private static void DeclareSets(string project, string[] goldWords, string[] negativeWords)
    {
        var located = new SIL.Motif.Contract.Projects.ProjectLocator(project, Path.GetFileNameWithoutExtension(project));
        var directory = Path.GetDirectoryName(project)!;
        var toml = "[gate]\nword-sets = [\"gold\", \"negatives\"]\n" +
            "[[review-word-set]]\nid = \"gold\"\nname = \"gold\"\nrole = \"regression\"\nmanifest = \"gold.jsonl\"\n" +
            "[[review-word-set]]\nid = \"negatives\"\nname = \"negatives\"\nrole = \"negative\"\nmanifest = \"negatives.jsonl\"\n";
        File.WriteAllLines(Path.Combine(directory, "gold.jsonl"),
            new[] { "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}" }
                .Concat(goldWords.Select((word, index) =>
                    "{\"caseId\":\"g" + index + "\",\"word\":\"" + word +
                    "\",\"writingSystemId\":\"ws\",\"source\":{\"citation\":\"s\"},\"expectationRefs\":[]}")));
        File.WriteAllLines(Path.Combine(directory, "negatives.jsonl"),
            new[] { "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}" }
                .Concat(negativeWords.Select((word, index) =>
                    "{\"caseId\":\"n" + index + "\",\"word\":\"" + word +
                    "\",\"writingSystemId\":\"ws\",\"source\":{\"citation\":\"s\"},\"expectationRefs\":[]}")));
        File.WriteAllText(SIL.Motif.Host.Config.ProjectConfigurationReader.PathFor(located), toml);
    }

    private static string SetupTrial(string project, out string jobId)
    {
        DeclareSets(project, ["goldlost", "unchanged0"], ["negkeep"]);
        var forms = new List<ProposalCompareExports.FormSpec>
        {
            Word("goldlost", [1, 2], [1]),
            Word("doubled", [3], [3, 4]),
            Word("openword", [], []),
            Word("negkeep", [], []),
        };
        for (var i = 0; i < 200; i++)
            forms.Add(Word("unchanged" + i, [10 + (i % 5)], [10 + (i % 5)]));

        var proposal = "";
        jobId = "job/fast";
        var createdJobId = jobId;
        var setup = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, located) =>
        {
            proposal = ProposalCompareExports.AddTrial(database, located, forms, jobId: createdJobId,
                freeze: inputs =>
                {
                    var withSets = inputs with
                    {
                        Cases = [.. inputs.Cases.Select(planned => planned.Word switch
                        {
                            "goldlost" or "openword" or "unchanged0" =>
                                planned with { Memberships = [new ReviewMembership("gold", planned.Word, "regression", 1, null, null, [])] },
                            "negkeep" =>
                                planned with { Memberships = [new ReviewMembership("negatives", planned.Word, "negative", 1, null, null, [])] },
                            _ => planned,
                        })],
                        Sets =
                        [
                            new ReviewSetBinding("gold", "gold", "regression", "m", "e", "s", []),
                            new ReviewSetBinding("negatives", "negatives", "negative", "m", "e", "s", []),
                        ],
                    };
                    var configuration = new ProjectConfigurationReader().Read(located);
                    return withSets with { DeclaredGate = DeclaredTrialGatePolicy.Capture(configuration, withSets) };
                });
            ProposalCompareExports.RecordCurrentBaseline(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message);
        return proposal;
    }

    [Fact]
    public void FastRefreshMatchesFullRefreshAcrossDigestCountsGateAndAllUnchangedDeclaredSets()
    {
        using var fastFixture = new SqliteProjectFixture();
        var fastProposal = SetupTrial(fastFixture.Project, out _);

        var fastInitial = ProposalTrialReads.Run(new ProposalTrialRequest(fastFixture.Project, fastProposal), TestActors.Person);
        Assert.True(fastInitial.Succeeded, fastInitial.Refusal?.Message);
        using var fastInitDoc = JsonDocument.Parse(fastInitial.Value!.Json);
        var initialReportId = fastInitDoc.RootElement.GetProperty("reportId").GetString()!;
        Assert.Equal(1, fastInitDoc.RootElement.GetProperty("counts").GetProperty("partialLosses").GetInt64());
        Assert.Equal(1, fastInitDoc.RootElement.GetProperty("counts").GetProperty("undeclaredPartialLosses").GetInt64());
        Assert.Equal(1, fastInitDoc.RootElement.GetProperty("counts").GetProperty("open").GetInt64());

        // Seed a trace row on the prior report to confirm section copying excludes \u001ftrace:* rows.
        ProjectStoreCommand.Run<string>(fastFixture.Project, MotifProductVersion.CurrentText, (database, _) =>
        {
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO ReviewReportEvents (ReportId, CaseKey, Ordinal, FactsJson, PayloadHash) VALUES ($id, $key, 0, '{}', NULL);";
            command.Parameters.AddWithValue("$id", initialReportId);
            command.Parameters.AddWithValue("$key", "\u001ftrace:old");
            command.ExecuteNonQuery();
            return CommandOutcome<string>.Success("");
        });

        var fastLost = Path.Combine(fastFixture.Root, "lost-reading.txt");
        File.WriteAllLines(fastLost, ["goldlost\tintended reading removal"]);
        var fastOpen = Path.Combine(fastFixture.Root, "open.txt");
        File.WriteAllLines(fastOpen, ["openword\tknown open word"]);
        var fastLoss = Path.Combine(fastFixture.Root, "loss.txt");
        File.WriteAllLines(fastLoss, ["unchanged0"]);
        var fastOut = Path.Combine(fastFixture.Root, "refreshed.jsonl");

        var fastRefreshed = ProposalTrialReads.Run(
            new ProposalTrialRequest(fastFixture.Project, fastProposal, RefreshReport: true,
                ExpectLostReading: fastLost, ExpectOpen: fastOpen, ExpectLoss: fastLoss, Out: fastOut),
            TestActors.Person);
        Assert.True(fastRefreshed.Succeeded, fastRefreshed.Refusal?.Message);

        using var fastDoc = JsonDocument.Parse(fastRefreshed.Value!.Json);
        var refreshedReportId = fastDoc.RootElement.GetProperty("reportId").GetString()!;
        var refreshedDigest = fastDoc.RootElement.GetProperty("reportDigest").GetString()!;

        Assert.NotEqual(initialReportId, refreshedReportId);
        Assert.DoesNotContain("rejects every word", fastDoc.RootElement.GetProperty("gate").GetProperty("reason").GetString() ?? "", StringComparison.Ordinal);
        Assert.Equal(1, fastDoc.RootElement.GetProperty("counts").GetProperty("partialLosses").GetInt64());
        Assert.Equal(0, fastDoc.RootElement.GetProperty("counts").GetProperty("undeclaredPartialLosses").GetInt64());
        Assert.Equal(0, fastDoc.RootElement.GetProperty("counts").GetProperty("open").GetInt64());
        Assert.Equal(1, fastDoc.RootElement.GetProperty("counts").GetProperty("openWaived").GetInt64());
        Assert.True(File.Exists(fastOut));

        // Same fixture with DisableFastRefreshForTests=true must produce the exact same reportDigest.
        ProposalTrialAnswer fullSameFixture;
        var previousDisableSame = TrialReviewPublisher.DisableFastRefreshForTests.Value;
        TrialReviewPublisher.DisableFastRefreshForTests.Value = true;
        try
        {
            var fullCheck = ProposalTrialReads.Run(
                new ProposalTrialRequest(fastFixture.Project, fastProposal, RefreshReport: true,
                    ExpectLostReading: fastLost, ExpectOpen: fastOpen, ExpectLoss: fastLoss),
                TestActors.Person);
            Assert.True(fullCheck.Succeeded, fullCheck.Refusal?.Message);
            fullSameFixture = fullCheck.Value!;
        }
        finally
        {
            TrialReviewPublisher.DisableFastRefreshForTests.Value = previousDisableSame;
        }
        using var fullSameDoc = JsonDocument.Parse(fullSameFixture.Json);
        Assert.Equal(refreshedReportId, fullSameDoc.RootElement.GetProperty("reportId").GetString());
        Assert.Equal(refreshedDigest, fullSameDoc.RootElement.GetProperty("reportDigest").GetString());

        // Independent full publish on a fresh store must match counts and gate (not a deduped row).
        using var fullFixture = new SqliteProjectFixture();
        var fullProposal = SetupTrial(fullFixture.Project, out _);
        var fullLost = Path.Combine(fullFixture.Root, "lost-reading.txt");
        File.WriteAllLines(fullLost, ["goldlost\tintended reading removal"]);
        var fullOpen = Path.Combine(fullFixture.Root, "open.txt");
        File.WriteAllLines(fullOpen, ["openword\tknown open word"]);
        var fullLoss = Path.Combine(fullFixture.Root, "loss.txt");
        File.WriteAllLines(fullLoss, ["unchanged0"]);
        ProposalTrialAnswer fullIndependent;
        var previousDisableInd = TrialReviewPublisher.DisableFastRefreshForTests.Value;
        TrialReviewPublisher.DisableFastRefreshForTests.Value = true;
        try
        {
            var fullInit = ProposalTrialReads.Run(new ProposalTrialRequest(fullFixture.Project, fullProposal), TestActors.Person);
            Assert.True(fullInit.Succeeded, fullInit.Refusal?.Message);
            var fullRef = ProposalTrialReads.Run(
                new ProposalTrialRequest(fullFixture.Project, fullProposal, RefreshReport: true,
                    ExpectLostReading: fullLost, ExpectOpen: fullOpen, ExpectLoss: fullLoss),
                TestActors.Person);
            Assert.True(fullRef.Succeeded, fullRef.Refusal?.Message);
            fullIndependent = fullRef.Value!;
        }
        finally
        {
            TrialReviewPublisher.DisableFastRefreshForTests.Value = previousDisableInd;
        }
        using var fullIndDoc = JsonDocument.Parse(fullIndependent.Json);
        Assert.Equal(fullIndDoc.RootElement.GetProperty("counts").GetRawText(), fastDoc.RootElement.GetProperty("counts").GetRawText());
        Assert.Equal(fullIndDoc.RootElement.GetProperty("gate").GetRawText(), fastDoc.RootElement.GetProperty("gate").GetRawText());

        // Section rows copied cleanly; trace rows excluded; unchanged explicit case keeps ReadingsAvailable.
        var check = ProjectStoreCommand.ReadExisting(fastFixture.Project, CommandOutcome<string>.Success(""), (database, _) =>
        {
            using var connection = database.OpenConnection();
            using var secCmd = connection.CreateCommand();
            secCmd.CommandText = "SELECT COUNT(*) FROM ReviewReportEvents WHERE ReportId = $id AND substr(CaseKey, 1, 9) = char(31) || 'section:';";
            secCmd.Parameters.AddWithValue("$id", refreshedReportId);
            var sections = Convert.ToInt64(secCmd.ExecuteScalar(), CultureInfo.InvariantCulture);

            using var traceCmd = connection.CreateCommand();
            traceCmd.CommandText = "SELECT COUNT(*) FROM ReviewReportEvents WHERE ReportId = $id AND substr(CaseKey, 1, 7) = char(31) || 'trace:';";
            traceCmd.Parameters.AddWithValue("$id", refreshedReportId);
            var traces = Convert.ToInt64(traceCmd.ExecuteScalar(), CultureInfo.InvariantCulture);

            using var explicitCmd = connection.CreateCommand();
            explicitCmd.CommandText = "SELECT FactsJson FROM ReviewReportCases WHERE ReportId = $id AND Word = 'unchanged0';";
            explicitCmd.Parameters.AddWithValue("$id", refreshedReportId);
            var facts = (string?)explicitCmd.ExecuteScalar();
            return CommandOutcome<string>.Success($"{sections}|{traces}|{facts}");
        });
        var parts = check.Value!.Split('|', 3);
        Assert.True(long.Parse(parts[0], CultureInfo.InvariantCulture) > 0);
        Assert.Equal(0, long.Parse(parts[1], CultureInfo.InvariantCulture));
        using var factsDoc = JsonDocument.Parse(parts[2]);
        Assert.True(factsDoc.RootElement.GetProperty("readingsAvailable").GetBoolean());
        Assert.Equal(1, factsDoc.RootElement.GetProperty("beforeReadings").GetInt64());
        Assert.Equal(1, factsDoc.RootElement.GetProperty("afterReadings").GetInt64());
    }

    [Fact]
    public void CopySectionsPreservesRowsWhenSupersedeRunsUnderTightBudget()
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = SetupTrial(fixture.Project, out var jobId);

        var initial = ProposalTrialReads.Run(new ProposalTrialRequest(fixture.Project, proposal), TestActors.Person);
        Assert.True(initial.Succeeded, initial.Refusal?.Message);
        using var initDoc = JsonDocument.Parse(initial.Value!.Json);
        var sourceReportId = initDoc.RootElement.GetProperty("reportId").GetString()!;

        var outcome = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, _) =>
        {
            var repo = new ReviewReportRepository(database, detailBudget: 100);
            var manifest = repo.ReadManifest(new ReviewReportId(sourceReportId))!;
            var pub = new ReviewReportPublication(
                manifest.Summary.Pins.ProjectKey, proposal, jobId, "sha256:" + new string('a', 64),
                manifest.Summary, manifest.InputReferences, EstimatedDetailBytes: 500)
            {
                CombinedFrom = new LatestReport(sourceReportId),
                CopySectionsFromReportId = sourceReportId,
                IsDeltaIndexed = true,
                Provenance = manifest.Provenance,
            };
            var newId = repo.PublishAsync(pub, EmptyCases()).GetAwaiter().GetResult();
            return CommandOutcome<string>.Success(newId.Value);
        });
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var published = outcome.Value!;

        var counts = ProjectStoreCommand.ReadExisting(fixture.Project, CommandOutcome<string>.Success(""), (database, _) =>
        {
            using var connection = database.OpenConnection();
            using var newCmd = connection.CreateCommand();
            newCmd.CommandText = "SELECT COUNT(*) FROM ReviewReportEvents WHERE ReportId = $id AND substr(CaseKey, 1, 9) = char(31) || 'section:';";
            newCmd.Parameters.AddWithValue("$id", published);
            var newSections = Convert.ToInt64(newCmd.ExecuteScalar(), CultureInfo.InvariantCulture);

            using var oldCmd = connection.CreateCommand();
            oldCmd.CommandText = "SELECT DetailAvailable FROM ReviewReports WHERE ReportId = $id;";
            oldCmd.Parameters.AddWithValue("$id", sourceReportId);
            var oldAvailable = Convert.ToInt64(oldCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            return CommandOutcome<string>.Success($"{newSections}|{oldAvailable}");
        });
        var split = counts.Value!.Split('|');
        Assert.True(long.Parse(split[0], CultureInfo.InvariantCulture) > 0);
        Assert.Equal(0, long.Parse(split[1], CultureInfo.InvariantCulture));
    }

    [Fact]
    public void IdenticalRefreshRecomputesReportsPublishedUnderOlderAlgorithm()
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = SetupTrial(fixture.Project, out var jobId);

        var previous = TrialReviewPublisher.AlgorithmForTests.Value;
        TrialReviewPublisher.AlgorithmForTests.Value = "review-v7";
        string oldReportId;
        try
        {
            var old = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, _) =>
                CommandOutcome<string>.Success(new TrialReviewPublisher(database)
                    .PublishAsync(new ReviewPublishRequest(jobId)).GetAwaiter().GetResult().Value));
            Assert.True(old.Succeeded, old.Refusal?.Message);
            oldReportId = old.Value!;
        }
        finally
        {
            TrialReviewPublisher.AlgorithmForTests.Value = previous;
        }
        var oldVersion = ProjectStoreCommand.ReadExisting(fixture.Project, CommandOutcome<string>.Success(""), (database, _) =>
            CommandOutcome<string>.Success(new ReviewReportRepository(database).ReadPins(new ReviewReportId(oldReportId))?.AlgorithmVersion ?? ""));
        Assert.Equal("review-v7", oldVersion.Value);

        var refreshed = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, RefreshReport: true), TestActors.Person);
        Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);
        using var newDoc = JsonDocument.Parse(refreshed.Value!.Json);
        var newReportId = newDoc.RootElement.GetProperty("reportId").GetString()!;
        Assert.NotEqual(oldReportId, newReportId);
        var read = ProjectStoreCommand.ReadExisting(fixture.Project, CommandOutcome<string>.Success(""), (database, _) =>
            CommandOutcome<string>.Success(new ReviewReportRepository(database).ReadPins(new ReviewReportId(newReportId))?.AlgorithmVersion ?? ""));
        Assert.Equal("review-v13", read.Value);
    }

    [Fact]
    public void FastRefreshPreservesDeclaredGateSetWithRejectedBothAndUnchangedCompleteMember()
    {
        using var fixture = new SqliteProjectFixture();
        DeclareSets(fixture.Project, ["openword"], ["rejboth", "negcomplete"]);
        var forms = new List<ProposalCompareExports.FormSpec>
        {
            Word("openword", [], []),
            new("rejboth", [], [], "ws") { BeforeRejected = true, AfterRejected = true },
            Word("negcomplete", [], []),
        };
        var proposal = "";
        var setup = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, located) =>
        {
            proposal = ProposalCompareExports.AddTrial(database, located, forms, jobId: "job/rejboth",
                freeze: inputs =>
                {
                    var withSets = inputs with
                    {
                        Cases = [.. inputs.Cases.Select(planned => planned.Word switch
                        {
                            "openword" => planned with { Memberships = [new ReviewMembership("gold", planned.Word, "regression", 1, null, null, [])] },
                            "rejboth" or "negcomplete" => planned with { Memberships = [new ReviewMembership("negatives", planned.Word, "negative", 1, null, null, [])] },
                            _ => planned,
                        })],
                        Sets =
                        [
                            new ReviewSetBinding("gold", "gold", "regression", "m", "e", "s", []),
                            new ReviewSetBinding("negatives", "negatives", "negative", "m", "e", "s", []),
                        ],
                    };
                    var configuration = new ProjectConfigurationReader().Read(located);
                    return withSets with { DeclaredGate = DeclaredTrialGatePolicy.Capture(configuration, withSets) };
                });
            ProposalCompareExports.RecordCurrentBaseline(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message);

        var initial = ProposalTrialReads.Run(new ProposalTrialRequest(fixture.Project, proposal), TestActors.Person);
        Assert.True(initial.Succeeded, initial.Refusal?.Message);
        using var initDoc = JsonDocument.Parse(initial.Value!.Json);
        Assert.DoesNotContain("rejects every word", initDoc.RootElement.GetProperty("gate").GetProperty("reason").GetString() ?? "", StringComparison.Ordinal);

        var openFile = Path.Combine(fixture.Root, "open.txt");
        File.WriteAllLines(openFile, ["openword\tknown open word"]);
        var refreshed = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, RefreshReport: true, ExpectOpen: openFile),
            TestActors.Person);
        Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);
        using var refDoc = JsonDocument.Parse(refreshed.Value!.Json);
        Assert.Equal("green", refDoc.RootElement.GetProperty("gate").GetProperty("state").GetString());
        Assert.DoesNotContain("rejects every word", refDoc.RootElement.GetProperty("gate").GetProperty("reason").GetString() ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public void ParseReuseCountsAndRefusalReasonSurviveFastAndFullRefreshWithinSummaryBudget()
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = SetupTrial(fixture.Project, out _);
        var beforeReuse = new SideReuseCounts(12, 8) { ReuseRefusedReason = "parser version changed" };
        var afterReuse = new SideReuseCounts(15, 5) { ReuseRefusedReason = "only 1 sampled word finished" };

        ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, _) =>
        {
            using var connection = database.OpenConnection();
            using var read = connection.CreateCommand();
            read.CommandText = "SELECT j.JobId, p.InputJson, j.ResultJson FROM Jobs j JOIN JobPayloads p ON p.JobId = j.JobId WHERE j.Kind = 'trial' LIMIT 1;";
            using var reader = read.ExecuteReader();
            Assert.True(reader.Read());
            var jobId = reader.GetString(0);
            var inputJson = System.Text.Json.Nodes.JsonNode.Parse(reader.GetString(1))!.AsObject();
            inputJson["reviewBeforeReuse"] = System.Text.Json.JsonSerializer.SerializeToNode(beforeReuse, ReviewJson.Options);
            var resultJson = System.Text.Json.Nodes.JsonNode.Parse(reader.GetString(2))!.AsObject();
            resultJson["reviewAfterReuse"] = System.Text.Json.JsonSerializer.SerializeToNode(afterReuse, ReviewJson.Options);
            reader.Close();

            using var updateInput = connection.CreateCommand();
            updateInput.CommandText = "UPDATE JobPayloads SET InputJson = $in WHERE JobId = $id;";
            updateInput.Parameters.AddWithValue("$in", inputJson.ToJsonString());
            updateInput.Parameters.AddWithValue("$id", jobId);
            updateInput.ExecuteNonQuery();

            using var updateResult = connection.CreateCommand();
            updateResult.CommandText = "UPDATE Jobs SET ResultJson = $out WHERE JobId = $id;";
            updateResult.Parameters.AddWithValue("$out", resultJson.ToJsonString());
            updateResult.Parameters.AddWithValue("$id", jobId);
            updateResult.ExecuteNonQuery();
            return CommandOutcome<string>.Success("");
        });

        static void AssertReuse(string json)
        {
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(json) <= 8192,
                $"Compact summary exceeded 8 KB budget ({System.Text.Encoding.UTF8.GetByteCount(json)} bytes).");
            using var doc = JsonDocument.Parse(json);
            var reuse = doc.RootElement.GetProperty("parseReuse");
            Assert.Equal(12, reuse.GetProperty("before").GetProperty("reusedWords").GetInt32());
            Assert.Equal(8, reuse.GetProperty("before").GetProperty("parsedWords").GetInt32());
            Assert.Equal("parser version changed", reuse.GetProperty("before").GetProperty("reuseRefusedReason").GetString());
            Assert.Equal(15, reuse.GetProperty("after").GetProperty("reusedWords").GetInt32());
            Assert.Equal(5, reuse.GetProperty("after").GetProperty("parsedWords").GetInt32());
            Assert.Equal("only 1 sampled word finished", reuse.GetProperty("after").GetProperty("reuseRefusedReason").GetString());
        }

        // Initial publish (forces rebuild since we mutated job rows after SetupTrial).
        var previousDisable = TrialReviewPublisher.DisableFastRefreshForTests.Value;
        TrialReviewPublisher.DisableFastRefreshForTests.Value = true;
        try
        {
            var initial = ProposalTrialReads.Run(new ProposalTrialRequest(fixture.Project, proposal, RefreshReport: true),
                TestActors.Person);
            Assert.True(initial.Succeeded, initial.Refusal?.Message);
            AssertReuse(initial.Value!.Json);
        }
        finally
        {
            TrialReviewPublisher.DisableFastRefreshForTests.Value = previousDisable;
        }

        // Fast refresh with an expectation declaration preserves parseReuse.
        var openFile = Path.Combine(fixture.Root, "open-reuse.txt");
        File.WriteAllLines(openFile, ["openword\tknown open word"]);
        var fastRefreshed = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, RefreshReport: true, ExpectOpen: openFile),
            TestActors.Person);
        Assert.True(fastRefreshed.Succeeded, fastRefreshed.Refusal?.Message);
        AssertReuse(fastRefreshed.Value!.Json);

        // Full refresh also preserves parseReuse from the persisted job records.
        TrialReviewPublisher.DisableFastRefreshForTests.Value = true;
        try
        {
            var fullRefreshed = ProposalTrialReads.Run(
                new ProposalTrialRequest(fixture.Project, proposal, RefreshReport: true, ExpectOpen: openFile),
                TestActors.Person);
            Assert.True(fullRefreshed.Succeeded, fullRefreshed.Refusal?.Message);
            AssertReuse(fullRefreshed.Value!.Json);
        }
        finally
        {
            TrialReviewPublisher.DisableFastRefreshForTests.Value = previousDisable;
        }
    }

    private static async IAsyncEnumerable<ReviewCaseDelta> EmptyCases()
    {
        await Task.CompletedTask;
        yield break;
    }
}
