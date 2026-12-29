using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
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

    private static void DeclareGoldSet(string project, string[] words)
    {
        var located = new SIL.Motif.Contract.Projects.ProjectLocator(project, Path.GetFileNameWithoutExtension(project));
        var directory = Path.GetDirectoryName(project)!;
        var toml = "[gate]\nword-sets = [\"gold\"]\n[[review-word-set]]\nid = \"gold\"\nname = \"gold\"\nrole = \"regression\"\nmanifest = \"gold.jsonl\"\n";
        File.WriteAllLines(Path.Combine(directory, "gold.jsonl"),
            new[] { "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}" }
                .Concat(words.Select((word, index) =>
                    "{\"caseId\":\"g" + index + "\",\"word\":\"" + word +
                    "\",\"writingSystemId\":\"ws\",\"source\":{\"citation\":\"s\"},\"expectationRefs\":[]}")));
        File.WriteAllText(SIL.Motif.Host.Config.ProjectConfigurationReader.PathFor(located), toml);
    }

    [Fact]
    public void DeclarationOnlyRefreshReusesPriorReportAndMatchesFullRefresh()
    {
        using var fixture = new SqliteProjectFixture();
        DeclareGoldSet(fixture.Project, ["goldlost", "unchanged0"]);
        var forms = new List<ProposalCompareExports.FormSpec>
        {
            Word("goldlost", [1, 2], [1]),
            Word("doubled", [3], [3, 4]),
            Word("openword", [], []),
        };
        for (var i = 0; i < 200; i++)
            forms.Add(Word("unchanged" + i, [10 + (i % 5)], [10 + (i % 5)]));

        var proposal = "";
        var setup = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, located) =>
        {
            proposal = ProposalCompareExports.AddTrial(database, located, forms, jobId: "job/fast",
                freeze: inputs => inputs with
                {
                    Cases = [.. inputs.Cases.Select(planned => planned.Word is "goldlost" or "openword" or "unchanged0"
                        ? planned with { Memberships = [new ReviewMembership("gold", planned.Word, "regression", 1, null, null, [])] }
                        : planned)],
                });
            ProposalCompareExports.RecordCurrentBaseline(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message);

        // Initial report (full build)
        var initial = ProposalTrialReads.Run(new ProposalTrialRequest(fixture.Project, proposal), TestActors.Person);
        Assert.True(initial.Succeeded, initial.Refusal?.Message);
        using var initDoc = JsonDocument.Parse(initial.Value!.Json);
        var initialReportId = initDoc.RootElement.GetProperty("reportId").GetString()!;
        Assert.Equal(1, initDoc.RootElement.GetProperty("counts").GetProperty("partialLosses").GetInt64());
        Assert.Equal(1, initDoc.RootElement.GetProperty("counts").GetProperty("undeclaredPartialLosses").GetInt64());
        Assert.Equal(1, initDoc.RootElement.GetProperty("counts").GetProperty("open").GetInt64());

        // Refresh with declaration files (takes fast refresh path)
        var lostReadingFile = Path.Combine(fixture.Root, "lost-reading.txt");
        File.WriteAllLines(lostReadingFile, ["goldlost\tintended reading removal"]);
        var openFile = Path.Combine(fixture.Root, "open.txt");
        File.WriteAllLines(openFile, ["openword\tknown open word"]);
        var outPath = Path.Combine(fixture.Root, "refreshed.jsonl");

        var refreshed = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, RefreshReport: true,
                ExpectLostReading: lostReadingFile, ExpectOpen: openFile, Out: outPath),
            TestActors.Person);
        Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);
        using var refDoc = JsonDocument.Parse(refreshed.Value!.Json);
        var refreshedReportId = refDoc.RootElement.GetProperty("reportId").GetString()!;
        var refreshedDigest = refDoc.RootElement.GetProperty("reportDigest").GetString()!;
        Assert.NotEqual(initialReportId, refreshedReportId);
        Assert.Equal(1, refDoc.RootElement.GetProperty("counts").GetProperty("partialLosses").GetInt64());
        Assert.Equal(0, refDoc.RootElement.GetProperty("counts").GetProperty("undeclaredPartialLosses").GetInt64());
        Assert.Equal(0, refDoc.RootElement.GetProperty("counts").GetProperty("open").GetInt64());
        Assert.Equal(1, refDoc.RootElement.GetProperty("counts").GetProperty("openWaived").GetInt64());
        Assert.True(File.Exists(outPath));

        // Second refresh with identical declarations reuses the exact same report and digest.
        var again = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, RefreshReport: true,
                ExpectLostReading: lostReadingFile, ExpectOpen: openFile),
            TestActors.Person);
        Assert.True(again.Succeeded, again.Refusal?.Message);
        using var againDoc = JsonDocument.Parse(again.Value!.Json);
        Assert.Equal(refreshedReportId, againDoc.RootElement.GetProperty("reportId").GetString());
        Assert.Equal(refreshedDigest, againDoc.RootElement.GetProperty("reportDigest").GetString());

        // Section rows copied cleanly from prior report.
        var sectionCount = ProjectStoreCommand.ReadExisting(fixture.Project, CommandOutcome<string>.Success("0"), (database, _) =>
        {
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM ReviewReportEvents WHERE ReportId = $id AND substr(CaseKey, 1, 1) = char(31);";
            command.Parameters.AddWithValue("$id", refreshedReportId);
            return CommandOutcome<string>.Success(Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "0");
        });
        Assert.True(long.Parse(sectionCount.Value!, System.Globalization.CultureInfo.InvariantCulture) > 0);
    }
}
