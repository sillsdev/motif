using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli.Integration;

/// <summary>The one Trial read prints what the calls it replaced printed, field by field, on the fixtures the goldens were recorded from.</summary>
public sealed class TrialSurfaceParityTests : TrialSurfaceParityBase
{
    [Fact]
    public async Task TheNewSurfacePrintsTheShapesTheRigReadsAndTheGoldensPinThemOnPlain()
    {
        await NewSurfacePrintsTheShapes("plain");
    }

    [Fact]
    public async Task AnOverBudgetCheckAnswerIsRefusedAndNeverCut()
    {
        var (run, cli) = await Start("many");
        var empty = Path.Combine(run.Scratch, "empty.jsonl");
        File.WriteAllText(empty, "");
        var result = await cli(["proposal", "trial", "--project", run.Project, run.Proposal, "--job", run.Job, "--json", "--expect-retired", empty]);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("trial.summary-over-budget", result.Output + result.Error);
    }
}

/// <summary>More of the Trial surface parity checks, split from <see cref="TrialSurfaceParityTests"/> so they run beside it.</summary>
public sealed class TrialSurfaceParityPart2Tests : TrialSurfaceParityBase
{
    [Fact]
    public async Task TheNewSurfacePrintsTheShapesTheRigReadsAndTheGoldensPinThemOnMany()
    {
        await NewSurfacePrintsTheShapes("many");
    }

    [Fact]
    public async Task AJobOfAnotherProposalIsNotFoundWhenTheAnswerGoesToAFile()
    {
        var (run, cli) = await Start();
        var result = await cli(["proposal", "trial", "--project", run.Project, "proposal/other", "--job", run.Job, "--out", Path.Combine(run.Scratch, "foreign.jsonl"), "--json"]);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("difference.no-trial", result.Output + result.Error);
        Assert.False(File.Exists(Path.Combine(run.Scratch, "foreign.jsonl")));
    }
}

/// <summary>More of the Trial surface parity checks, split from <see cref="TrialSurfaceParityTests"/> so they run beside it.</summary>
public sealed class TrialSurfaceParityPart3Tests : TrialSurfaceParityBase
{
    [Fact]
    public async Task TheRowsFileCarriesTheReportTheWitnessesAndTheCheckTheOldCallsPrinted()
    {
        var (run, cli) = await Start("plain", stored: false);
        var empty = Path.Combine(run.Scratch, "empty.jsonl");
        File.WriteAllText(empty, "");
        var gold = Path.Combine(run.Scratch, "gold.tsv");
        File.WriteAllText(gold, "twice0\tdeclared\ntwice1\tdeclared\n");
        var rowsFile = Path.Combine(run.Scratch, "rows.jsonl");
        var called = await cli(["proposal", "trial", "--project", run.Project, run.Proposal, "--job", run.Job, "--out", rowsFile, "--json",
            "--expect-retired", empty, "--max-doubled", "5", "--max-doubled-frac", "0.5", "--expect-gold-doubled", gold]);
        Assert.Equal(6, called.ExitCode);
        var lines = File.ReadAllLines(rowsFile).Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();

        var oldReport = JsonNode.Parse(Golden("plain", "report-json"));
        Assert.Equal("report", lines[0]["kind"]!.GetValue<string>());
        Assert.Empty(Differences(Mask(oldReport), Mask(lines[0]["row"])));

        var oldWords = JsonNode.Parse(Golden("plain", "export-page"))!["page"]!["words"];
        var witnesses = new JsonArray(lines.Where(line => line["kind"]!.GetValue<string>() == "witness").Select(line => line["row"]!.DeepClone()).ToArray());
        Assert.Empty(Differences(Mask(oldWords), Mask(witnesses)));

        var oldCheck = JsonNode.Parse(Golden("plain", "check-job"))!.AsObject();
        foreach (var key in new[] { "classes", "manifests", "proposalRevision" }) oldCheck.Remove(key);
        var oldExpectations = oldCheck["expectations"]!.AsObject();
        oldExpectations.Remove("doubledSample");
        var check = lines[^1];
        Assert.Equal("check", check["kind"]!.GetValue<string>());
        var newCheck = check["row"]!.AsObject();
        var newExpectations = newCheck["expectations"]!.AsObject();
        Assert.Equal(["doubled"], newExpectations["doubledWords"]!.AsArray().Select(word => word!.GetValue<string>()).ToArray());
        foreach (var key in new[] { "doubledWords", "doubledDeclared", "doubledUndeclared" }) newExpectations.Remove(key);
        newCheck.Remove("proposalRevision");
        Assert.Empty(Differences(Mask(oldCheck), Mask(newCheck)));
    }

    [Fact]
    public void DroppingAKeyFromEitherSideIsSeenByTheComparison()
    {
        var report = JsonNode.Parse(Golden("plain", "report-json"))!;
        Assert.Empty(Differences(Mask(report), Mask(report)));
        var mutated = report.DeepClone().AsObject();
        mutated["report"]!["gate"]!.AsObject().Remove("reason");
        Assert.Equal(["/report/gate/reason"], Differences(Mask(report), Mask(mutated)));
        var shorter = report.DeepClone().AsObject();
        shorter["report"]!["stoppedWords"]!.AsArray().Clear();
        Assert.NotEmpty(Differences(Mask(report), Mask(shorter)));
    }

    [Fact]
    public async Task AGreenCheckWritesItsReceiptAndTheGoldensPinTheGreenShapes()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var published = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, project) =>
        {
            ProposalCompareExports.PublishExport(database, "job/acceptance", fixture.Proposal,
                [new("lost", [], []) { BeforeSignatures = [TrialGateParityRecorder.Sig(1)], AfterSignatures = [] },
                    new("same", [], []) { BeforeSignatures = [TrialGateParityRecorder.Sig(8)], AfterSignatures = [TrialGateParityRecorder.Sig(8)] }]);
            ProposalCompareExports.SaveProposal(database, fixture.Proposal,
                JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(), proposalId = fixture.Proposal, operations = Array.Empty<object>() }));
            var donor = ProposalCompareExports.AddTrial(database, project, [new("same", [], []) { BeforeSignatures = [TrialGateParityRecorder.Sig(8)], AfterSignatures = [TrialGateParityRecorder.Sig(8)] }],
                jobId: "job/donor", siblings: ["same"]);
            Assert.NotNull(donor);
            using var connection = database.OpenConnection();
            using var read = connection.CreateCommand();
            read.CommandText = "SELECT InputJson FROM JobPayloads WHERE JobId IN ('job/donor','job/acceptance') ORDER BY JobId='job/donor' DESC;";
            var inputs = new List<string>();
            using (var reader = read.ExecuteReader()) while (reader.Read()) inputs.Add(reader.GetString(0));
            var merged = JsonNode.Parse(inputs[1])!.AsObject();
            merged["siblings"] = JsonNode.Parse(inputs[0])!["siblings"]!.DeepClone();
            using var write = connection.CreateCommand();
            write.CommandText = "UPDATE JobPayloads SET InputJson=$json WHERE JobId='job/acceptance';";
            write.Parameters.AddWithValue("$json", merged.ToJsonString());
            write.ExecuteNonQuery();
            ProposalCompareExports.RecordCurrentBaseline(database, project);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(published.Succeeded, published.Refusal?.Message);
        var proposal = fixture.Proposal;
        var scratch = Directory.CreateDirectory(Path.Combine(fixture.Root, "green")).FullName;
        var worker = Directory.CreateDirectory(Path.Combine(scratch, "worker")).FullName;
        var manifests = Path.Combine(scratch, "manifests");
        var written = await CliProcess.RunAsync(worker, null, false, "query", "readings", "--project", fixture.Project,
            "--in", "trial:job/acceptance", "--at", "trial:job/acceptance", "--vs", "baseline", "--out", manifests, "--format", "manifests", "--json");
        Assert.True(written.ExitCode == 0, written.Error);
        var rows = Path.Combine(scratch, "green-rows.jsonl");
        var receipt = Path.Combine(scratch, "receipt.json");
        var result = await CliProcess.RunAsync(worker, null, false, "proposal", "trial", "--project", fixture.Project, proposal, "--job", "job/acceptance", "--out", rows, "--json",
            "--expect-retired", Path.Combine(manifests, "expect-retired.jsonl"), "--write-receipt", receipt);
        Assert.True(result.ExitCode == 0, result.Error);
        Assert.True(File.Exists(receipt));
        var lines = File.ReadAllLines(rows).Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
        Assert.Equal("green", lines[^1]["row"]!["expectations"]!["state"]!.GetValue<string>());
        Assert.Equal(Path.GetFullPath(receipt), JsonNode.Parse(result.Output)!["check"]!["receipt"]!["path"]!.GetValue<string>());
        var update = Environment.GetEnvironmentVariable("MOTIF_UPDATE_GOLDEN") == "1";
        var directory = AfterDirectory("green");
        if (update) Directory.CreateDirectory(directory);
        foreach (var (file, text) in new[] { ("check-green.out", result.Output), ("check-green.exit", "0\n"), ("check-green.rows.jsonl", File.ReadAllText(rows)),
                     ("check-green.receipt.json", File.ReadAllText(receipt)) })
        {
            var actual = file.EndsWith(".exit", StringComparison.Ordinal) ? text : Masked(text);
            var path = Path.Combine(directory, file);
            if (update) File.WriteAllText(path, actual);
            else Assert.Equal(File.ReadAllText(path), actual);
        }
    }

    [Fact]
    public async Task MaxDoubledFracCountsOnlyTheDoubledWordsNobodyDeclared()
    {
        var (run, cli) = await Start();
        var empty = Path.Combine(run.Scratch, "empty.jsonl");
        File.WriteAllText(empty, "");
        string[] Call(params string[] more) => ["proposal", "trial", "--project", run.Project, run.Proposal, "--job", run.Job, "--json",
            "--expect-retired", empty, "--max-doubled-frac", "0.1", .. more];
        var first = await cli(Call("--out", Path.Combine(run.Scratch, "first.jsonl")));
        Assert.Equal(6, first.ExitCode);
        var undeclared = JsonNode.Parse(first.Output)!["check"]!.AsObject();
        Assert.True(undeclared["doubledOverCap"]!.GetValue<bool>());
        var word = File.ReadAllLines(Path.Combine(run.Scratch, "first.jsonl")).Select(line => JsonNode.Parse(line)!.AsObject())
            .Last(line => line["kind"]!.GetValue<string>() == "check")["row"]!["expectations"]!["doubledWords"]![0]!.GetValue<string>();
        var gold = Path.Combine(run.Scratch, "declared.tsv");
        File.WriteAllText(gold, word + "\tdeclared\n");
        var second = await cli(Call("--expect-gold-doubled", gold, "--out", Path.Combine(run.Scratch, "second.jsonl")));
        var declared = JsonNode.Parse(second.Output)!["check"]!.AsObject();
        Assert.False(declared["doubledOverCap"]!.GetValue<bool>());
        Assert.Equal(0, declared["doubledUndeclared"]!.GetValue<int>());
        Assert.Equal(1, declared["doubledDeclared"]!.GetValue<int>());
    }
}
