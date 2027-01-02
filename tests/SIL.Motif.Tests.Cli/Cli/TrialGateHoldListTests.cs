using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>A held Trial's reason lists every kind of hold, and the list changes neither the verdict nor the exit code.</summary>
public sealed class TrialGateHoldListTests
{
    private const string Open = "1 approved or gold word(s) with no reading (report.openWords)";
    private const string Unjudged = "1 word(s) with no reading whose parse did not finish (named below)";
    private const string Held = "1 word(s) with a new second reading (report.heldWords)";
    private const string Doubled = "1 word(s) outside the approved words with a new double reading (report.doubledWords)";
    private const string Changed = "1 changed canary word(s) (named below)";
    private const string Uncomparable = "1 uncomparable canary word(s) (named below)";
    private const string Lost = "1 unexpected lost word(s) (report.gate.unexpectedLosses)";
    private const string Stopped = "1 stopped word(s) (report.gate.stoppedWords)";
    private const string NoRow = "2 word(s) with no saved Baseline parse (report.affected.noBaselineRow)";
    private const string NoText = "0 words in the Texts and corpus (report.affected.universeWords)";

    [Theory]
    [InlineData("", TrialGateState.Green, 0)]
    [InlineData("open", TrialGateState.Unmeasured, 10)]
    [InlineData("unjudged", TrialGateState.Unmeasured, 2)]
    [InlineData("held", TrialGateState.Unmeasured, 10)]
    [InlineData("doubled", TrialGateState.Unmeasured, 10)]
    [InlineData("open held doubled", TrialGateState.Unmeasured, 10)]
    [InlineData("changed", TrialGateState.Unmeasured, 2)]
    [InlineData("uncomparable", TrialGateState.Unmeasured, 2)]
    [InlineData("lost", TrialGateState.Loss, 6)]
    [InlineData("stopped", TrialGateState.Unmeasured, 2)]
    [InlineData("no row", TrialGateState.Unmeasured, 2)]
    [InlineData("no text", TrialGateState.Unmeasured, 2)]
    [InlineData("open held doubled unjudged changed uncomparable", TrialGateState.Unmeasured, 2)]
    [InlineData("lost open held doubled changed no row", TrialGateState.Loss, 6)]
    public void TheReasonListsEveryHoldAndTheVerdictAndExitCodeStayTheSame(string holds, TrialGateState state, int exit)
    {
        using var fixture = new SqliteProjectFixture();

        var gate = Gate(fixture.Project, Publish(fixture.Project, holds));

        Assert.Equal(state, gate.State);
        Assert.Equal(exit, global::SIL.Motif.Cli.Program.TrialGateExitCode(gate));
        if (state == TrialGateState.Green)
        {
            Assert.Null(gate.Reason);
            return;
        }
        Assert.StartsWith("Holds: ", gate.Reason, StringComparison.Ordinal);
        foreach (var (name, entry) in new[]
        {
            ("open", Open), ("unjudged", Unjudged), ("held", Held), ("doubled", Doubled), ("changed", Changed), ("uncomparable", Uncomparable),
            ("lost", Lost), ("stopped", Stopped), ("no row", NoRow), ("no text", NoText),
        })
            if (holds.Contains(name, StringComparison.Ordinal))
                Assert.Contains(entry, gate.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void SelectOpenRefusesAReportThatDoesNotSayWhichWordsAreOpenAndWritesNoneWhenThereAreNone()
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = Publish(fixture.Project, "");
        var file = Path.Combine(fixture.Root, "open.txt");
        var request = new ProposalTrialRequest(fixture.Project, proposal, Out: file, Select: "open");

        var none = ProposalTrialReads.Run(request, TestActors.Person);

        Assert.True(none.Succeeded, none.Refusal?.Message);
        Assert.Equal(0, JsonNode.Parse(none.Value!.Json)!["words"]!.GetValue<int>());
        File.Delete(file);
        ForgetOpenWords(fixture.Project, proposal);

        var unknown = ProposalTrialReads.Run(request, TestActors.Person);

        Assert.Equal("trial.open-words-not-recorded", unknown.Refusal?.Code);
        Assert.Contains("Run the Trial again", unknown.Refusal!.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(file));
        var summary = ProposalTrialReads.Run(new ProposalTrialRequest(fixture.Project, proposal), TestActors.Person);
        Assert.True(summary.Succeeded, summary.Refusal?.Message);
        Assert.Null(JsonNode.Parse(summary.Value!.Json)!["counts"]!["open"]);
    }

    private static TrialGate Gate(string project, string proposal)
    {
        var read = TrialReviewReads.ReadJobAfterWait(project, MotifProductVersion.CurrentText, proposal, "job/holds",
            TimeSpan.FromMinutes(1));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        return Assert.IsType<AvailableTrialResult>(read.Value).Gate!;
    }

    private static string Publish(string project, string holds)
    {
        bool Has(string name) => holds.Contains(name, StringComparison.Ordinal);
        var forms = new List<ProposalCompareExports.FormSpec> { new("kept", [1], [1]) };
        var gold = new List<string> { "kept" };
        var canary = new List<string>();
        void Gold(ProposalCompareExports.FormSpec form)
        {
            forms.Add(form);
            gold.Add(form.Form);
        }
        if (Has("open")) Gold(new("silent", [], []));
        if (Has("unjudged")) Gold(new("slow", [], []) { AfterCapped = true });
        if (Has("held")) forms.Add(new("twice", [1, 2], [1, 2, 3]));
        if (Has("doubled")) forms.Add(new("outside", [9], [9, 10]));
        if (Has("changed"))
        {
            forms.Add(new("moved", [4], [5]));
            canary.Add("moved");
        }
        if (Has("uncomparable"))
        {
            forms.Add(new("unsigned", [6], [6]) { AfterReadingWithoutSignature = true });
            canary.Add("unsigned");
        }
        if (Has("lost")) forms.Add(new("lost", [7], []));
        if (Has("stopped")) forms.Add(new("cut", [8], []) { Complete = false });
        TrialAffected? affected =
            Has("no row") ? ReviewAcceptanceFixture.SampleAffected with { NoBaselineRow = 2 }
            : Has("no text") ? ReviewAcceptanceFixture.SampleAffected with { UniverseWords = 0, NoBaselineRow = 0 }
            : null;
        var proposal = "";
        var result = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, located) =>
        {
            proposal = ProposalCompareExports.AddTrial(database, located, forms, jobId: "job/holds",
                canaryWords: canary.Count == 0 ? null : canary, affected: affected,
                freeze: inputs => inputs with
                {
                    Cases = [.. inputs.Cases.Select(planned =>
                        gold.Contains(planned.Word)
                            ? planned with { Memberships = [new ReviewMembership("gold", planned.Word, "regression", 1, null, null, [])] }
                        : planned.Word == "twice"
                            ? planned with
                            {
                                Assertions = [new ReviewAssertion("approved", "reading", null, ReferenceAuthority.Human,
                                    "actor", "1", true, false, true, [])],
                            }
                        : planned)],
                });
            ProposalCompareExports.RecordCurrentBaseline(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(result.Succeeded, result.Refusal?.Message);
        return proposal;
    }

    // As an earlier build saved it: the report has no open-word list at all.
    private static void ForgetOpenWords(string project, string proposal)
    {
        Gate(project, proposal);
        var result = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            using var connection = database.OpenConnection();
            using var select = connection.CreateCommand();
            select.CommandText = "SELECT ReportId, SummaryJson FROM ReviewReports;";
            var saved = new List<(string Id, string Json)>();
            using (var rows = select.ExecuteReader())
                while (rows.Read()) saved.Add((rows.GetString(0), rows.GetString(1)));
            foreach (var (id, json) in saved)
            {
                var report = JsonNode.Parse(json)!.AsObject();
                Assert.True(report.Remove("openWords"), json);
                var text = report.ToJsonString();
                using var update = connection.CreateCommand();
                update.CommandText = "UPDATE ReviewReports SET SummaryJson=$json,SummaryDigest=$hash WHERE ReportId=$id;";
                update.Parameters.AddWithValue("$json", text);
                update.Parameters.AddWithValue("$hash", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text))));
                update.Parameters.AddWithValue("$id", id);
                update.ExecuteNonQuery();
            }
            return CommandOutcome<string>.Success("");
        });
        Assert.True(result.Succeeded, result.Refusal?.Message);
    }
}
