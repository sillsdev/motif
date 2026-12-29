using SIL.Motif.Tests.TestFixtures;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Grammar;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class GrammarProgressLaunchTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-25T10:45:00Z");

    private readonly string _root = MachineScope.Scratch("SIL.Motif.GrammarProgressLaunchTests", Guid.NewGuid().ToString("N"));

    public GrammarProgressLaunchTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private OverviewMeasuresFixture Fixture() => new(_root, new Dictionary<string, int> { ["a"] = 3 });

    // An Apply writes a Receipt and sets the status applied.
    private static void Applied(OverviewMeasuresFixture fixture, CanonicalId proposal, string appliedUtc, string receiptJson = "{}")
    {
        using var connection = fixture.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Proposals (ProposalId, Status) VALUES ($id, 'applied');
            INSERT INTO Receipts (ReceiptId, ProposalId, IntentDigest, ReceiptJson, RecordedUtc) VALUES ($receipt, $id, $digest, $json, $utc);
            """;
        command.Parameters.AddWithValue("$id", proposal.Value);
        command.Parameters.AddWithValue("$receipt", "receipt/" + Guid.NewGuid().ToString("N"));
        command.Parameters.AddWithValue("$digest", "sha256:" + new string('b', 64));
        command.Parameters.AddWithValue("$json", receiptJson);
        command.Parameters.AddWithValue("$utc", appliedUtc);
        command.ExecuteNonQuery();
    }

    private static void TrialJob(OverviewMeasuresFixture fixture, CanonicalId proposal, string createdUtc)
    {
        using var after = JsonDocument.Parse("""{"ws":"en","text":"x"}""");
        var draft = new DraftDocument
        {
            ProposalId = proposal.Value,
            ContractVersions = new Dictionary<string, string>(StringComparer.Ordinal) { ["lexical"] = "1.0" },
            Operations =
            [
                new DraftOperation
                {
                    OperationId = CanonicalId.Mint("operation/").Value,
                    Kind = "lexical/lexSense/setGloss",
                    Target = CanonicalId.Mint("lexSense/").Value,
                    After = after.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal),
                },
            ],
        };
        var input = JsonSerializer.Serialize(new
        {
            proposal = StoredProposalRevision.Content(fixture.Database, ProposalCommands.BuildProposalJson(draft)),
            scope = (string?)null,
            words = new[] { "cat" },
            allWords = false,
            baselineAssessmentIds = (string[]?)null,
            limits = (object?)null,
        }, SIL.Motif.Contract.MotifJson.CreateOptions());
        new JobRepository(fixture.Database).Create("job/" + Guid.NewGuid().ToString("N"), ProjectWorkspaceKey.Compute(fixture.Project),
            TrialJobHandler.TrialKind, input, createdUtc);
    }

    private static GrammarProgressMeasure Launch(OverviewMeasuresFixture fixture) =>
        GrammarProgressCommand.Run(new GrammarProgressRequest(fixture.FwDataPath), Now, (_, _, _) => new StructureDebt(0, 0, 0, 0, 0, 0, 0, 0, 0, 0))
            .Value!.Measures.Single(m => m.Id == "13");

    [Fact]
    public void LaunchToAppliedIsTheMedianFromTheFirstTrialJobAndIgnoresJobsMadeAfterTheApply()
    {
        using var fixture = Fixture();
        var (first, second, third, bare) = (CanonicalId.Mint("proposal/"), CanonicalId.Mint("proposal/"), CanonicalId.Mint("proposal/"), CanonicalId.Mint("proposal/"));
        Applied(fixture, first, "2026-09-24T12:00:00Z");
        TrialJob(fixture, first, "2026-09-24T10:00:00Z");
        Applied(fixture, second, "2026-09-24T13:00:00Z");
        TrialJob(fixture, second, "2026-09-24T12:30:00Z");
        TrialJob(fixture, second, "2026-09-24T14:00:00Z");
        Applied(fixture, third, "2026-09-24T18:00:00Z");
        TrialJob(fixture, third, "2026-09-24T14:00:00Z");
        Applied(fixture, bare, "2026-09-24T19:00:00Z");

        var measure = Launch(fixture);

        Assert.Equal(GrammarProgressStatus.Current, measure.Status);
        var value = measure.Value!.Value;
        Assert.Equal((4, 3), (value.GetProperty("applied").GetInt32(), value.GetProperty("withLaunch").GetInt32()));
        Assert.Equal(7200d, value.GetProperty("medianSeconds").GetDouble());
        Assert.Equal(2d, value.GetProperty("medianHours").GetDouble());
    }

    [Fact]
    public void LaunchToAppliedIsUnavailableWhenNoReceiptKeptAFirstTrialTimeAndNoJobRemains()
    {
        using var fixture = Fixture();
        Applied(fixture, CanonicalId.Mint("proposal/"), "2026-09-24T12:00:00Z");
        Applied(fixture, CanonicalId.Mint("proposal/"), "2026-09-24T13:00:00Z");

        var measure = Launch(fixture);

        Assert.Equal(GrammarProgressStatus.Unavailable, measure.Status);
        Assert.Null(measure.Value);
        Assert.Contains("None of the last 2 applied Proposals has a first-Trial time", measure.Reason);
    }

    [Fact]
    public void LaunchToAppliedReadsTheReceiptsFirstTrialTimeAfterApplyReleasedTheTrialJobs()
    {
        using var fixture = Fixture();
        Applied(fixture, CanonicalId.Mint("proposal/"), "2026-09-24T12:00:00Z", """{"firstTrialUtc":"2026-09-24T10:00:00Z"}""");
        Applied(fixture, CanonicalId.Mint("proposal/"), "2026-09-24T18:00:00Z", """{"firstTrialUtc":"2026-09-24T14:00:00Z"}""");

        var measure = Launch(fixture);

        Assert.Equal(GrammarProgressStatus.Current, measure.Status);
        var value = measure.Value!.Value;
        Assert.Equal((2, 2), (value.GetProperty("applied").GetInt32(), value.GetProperty("withLaunch").GetInt32()));
        Assert.Equal(10800d, value.GetProperty("medianSeconds").GetDouble());
    }
}
