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
public sealed partial class TrialSurfaceParityTests
{
    private static string Golden(string name, string call) => File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..",
        "tests", "SIL.Motif.Tests.Cli", "Golden", "trial-parity", "old", name, call + ".out")));

    [GeneratedRegex(@"^(sha256:[0-9a-f]+|[0-9a-f]{32,64}|revision-[A-Za-z0-9_-]+|review-report/.+|proposal/.+|job/.+|\d{4}-\d\d-\d\dT.+|motif://.+|[0-9a-f]{8}-[0-9a-f]{4}-.+|[A-Za-z0-9_-]{22})$")]
    private static partial Regex Volatile();

    private static readonly string[] TempRoots = [Path.GetTempPath(), Canonical(Path.GetTempPath())];

    // Resolves every symlink on the path, so macOS /var and /private/var compare equal.
    private static string Canonical(string path)
    {
        var resolved = Path.GetPathRoot(Path.GetFullPath(path)) ?? "";
        foreach (var part in Path.GetFullPath(path)[resolved.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            resolved = Path.Combine(resolved, part);
            if (new DirectoryInfo(resolved).ResolveLinkTarget(true) is { } target) resolved = target.FullName;
        }
        return resolved;
    }

    private static bool UnderTemp(string text) => Path.IsPathRooted(text)
        && TempRoots.Any(root => text.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase));

    // The next-step commands name flags the old surface had; the one read names its own.
    private static readonly string[] Commands = ["nextStep", "next", "traceTrial", "traceBaseline"];

    // A rows file's size follows the length of the temp path written into it, so it differs by OS.
    private static JsonNode? Mask(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.Select(pair => KeyValuePair.Create(pair.Key,
            Commands.Contains(pair.Key) && pair.Value is JsonValue or JsonArray ? JsonValue.Create("<command>")
                : pair.Key == "bytes" && obj.ContainsKey("sha256") ? JsonValue.Create("<size>") : Mask(pair.Value)))),
        JsonArray array => new JsonArray(array.Select(Mask).ToArray()),
        JsonValue value when value.TryGetValue<string>(out var text) && (Volatile().IsMatch(text) || UnderTemp(text)) => JsonValue.Create("<id>"),
        _ => node?.DeepClone(),
    };

    /// <summary>Every path where the two values differ, or where one holds a key the other lacks.</summary>
    internal static List<string> Differences(JsonNode? expected, JsonNode? actual, string path = "")
    {
        var found = new List<string>();
        if (expected is JsonObject left && actual is JsonObject right)
        {
            foreach (var key in left.Select(pair => pair.Key).Union(right.Select(pair => pair.Key)))
                if (!left.ContainsKey(key) || !right.ContainsKey(key)) found.Add(path + "/" + key);
                else found.AddRange(Differences(left[key], right[key], path + "/" + key));
        }
        else if (expected is JsonArray a && actual is JsonArray b)
        {
            if (a.Count != b.Count) found.Add(path + "[count]");
            for (var i = 0; i < Math.Min(a.Count, b.Count); i++) found.AddRange(Differences(a[i], b[i], path + "[" + i + "]"));
        }
        else if (!JsonNode.DeepEquals(expected, actual)) found.Add(path);
        return found;
    }

    private sealed record Run(string Project, string Proposal, string Report, string Job, string Scratch);

    private static async Task<(Run Fixture, Func<string[], Task<CliProcessResult>> Cli)> Start(string name = "plain", bool stored = true)
    {
        var fixture = new ReviewAcceptanceFixture();
        var result = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, located) =>
        {
            ProposalCompareExports.PublishExport(database, "job/acceptance", fixture.Proposal, TrialGateParityRecorder.Forms(name));
            if (stored)
                ProposalCompareExports.SaveProposal(database, fixture.Proposal,
                    JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(), proposalId = fixture.Proposal, operations = Array.Empty<object>() }));
            ProposalCompareExports.RecordCurrentBaseline(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(result.Succeeded, result.Refusal?.Message);
        var scratch = Directory.CreateDirectory(Path.Combine(fixture.Root, "parity")).FullName;
        var worker = Directory.CreateDirectory(Path.Combine(scratch, "worker")).FullName;
        await Task.CompletedTask;
        return (new Run(fixture.Project, fixture.Proposal, fixture.Report, "job/acceptance", scratch),
            argv => CliProcess.RunAsync(worker, null, true, argv));
    }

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

    private static string AfterDirectory(string name) => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..",
        "tests", "SIL.Motif.Tests.Cli", "Golden", "trial-parity", "after", name));

    private static JsonNode? TryParseWhole(string text)
    {
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return null; }
    }

    private static string Masked(string text)
    {
        if (text.TrimStart().StartsWith('{') && text.Contains('\n') && TryParseWhole(text) is { } whole)
            return Mask(whole)!.ToJsonString() + "\n";
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return string.Concat(lines.Select(line => Mask(JsonNode.Parse(line))!.ToJsonString(new JsonSerializerOptions { WriteIndented = false }) + "\n"));
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("many")]
    public async Task TheNewSurfacePrintsTheShapesTheRigReadsAndTheGoldensPinThem(string name)
    {
        var (run, cli) = await Start(name);
        var empty = Path.Combine(run.Scratch, "empty.jsonl");
        File.WriteAllText(empty, "");
        var gold = Path.Combine(run.Scratch, "gold.tsv");
        File.WriteAllText(gold, "twice0\tdeclared\ntwice1\tdeclared\n");
        string Out(string file) => Path.Combine(run.Scratch, file);
        string[] Base = ["proposal", "trial", "--project", run.Project, run.Proposal];
        var calls = new (string Call, string[] Argv, string[] Files)[]
        {
            ("out", [.. Base, "--report", run.Report, "--out", Out("rows.jsonl"), "--json"], ["rows.jsonl"]),
            ("out-report-only", [.. Base, "--report", run.Report, "--out", Out("report-only.jsonl"), "--select", "report", "--json"], ["report-only.jsonl"]),
            ("read", [.. Base, "--report", run.Report, "--json"], []),
            ("latest", [.. Base, "--latest", "--json"], []),
            ("check-job", [.. Base, "--job", run.Job, "--out", Out("check-rows.jsonl"), "--json", "--expect-retired", empty, "--max-doubled", "5",
                "--max-doubled-frac", "0.5", "--expect-gold-doubled", gold, "--write-receipt", Out("receipt-job.json")], ["check-rows.jsonl", "receipt-job.json"]),
            ("check-proposal", [.. Base, "--job", run.Job, "--out", Out("check-rows2.jsonl"), "--json", "--expect-retired", empty, "--expect-added", empty,
                "--keep-case", "--write-receipt", Out("receipt-proposal.json")], ["check-rows2.jsonl", "receipt-proposal.json"]),
            ("check-inline", [.. Base, "--job", run.Job, "--json", "--expect-retired", empty], []),
        };
        var update = Environment.GetEnvironmentVariable("MOTIF_UPDATE_GOLDEN") == "1";
        var directory = AfterDirectory(name);
        if (update) Directory.CreateDirectory(directory);
        foreach (var (call, argv, files) in calls)
        {
            var result = await cli(argv);
            var produced = new List<(string File, string Text)> { (call + ".out", result.Output), (call + ".exit", result.ExitCode + "\n") };
            foreach (var file in files.Where(file => File.Exists(Out(file)))) produced.Add((call + "." + file, File.ReadAllText(Out(file))));
            foreach (var (file, text) in produced)
            {
                var actual = file.EndsWith(".exit", StringComparison.Ordinal) ? text : Masked(text);
                var path = Path.Combine(directory, file);
                if (update) File.WriteAllText(path, actual);
                else Assert.Equal(File.ReadAllText(path), actual);
            }
            if (call != "check-job") continue;
            // Line 1 is the bare report, the last line the one whole check, stdout the verdict without lists.
            var lines = File.ReadAllLines(Out("check-rows.jsonl")).Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
            Assert.Equal("report", lines[0]["kind"]!.GetValue<string>());
            Assert.Null(lines[0]["row"]!["counts"]);
            Assert.Null(lines[0]["row"]!["expectations"]);
            Assert.Single(lines, line => line["kind"]!.GetValue<string>() == "check");
            Assert.Equal("check", lines[^1]["kind"]!.GetValue<string>());
            Assert.NotNull(lines[^1]["row"]!["expectations"]!["mismatches"]);
            var check = JsonNode.Parse(result.Output)!["check"]!.AsObject();
            Assert.NotNull(check["counts"]);
            Assert.Null(check["mismatches"]);
            Assert.Null(check["doubledWords"]);
        }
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
            read.CommandText = "SELECT InputJson FROM Jobs WHERE JobId IN ('job/donor','job/acceptance') ORDER BY JobId='job/donor' DESC;";
            var inputs = new List<string>();
            using (var reader = read.ExecuteReader()) while (reader.Read()) inputs.Add(reader.GetString(0));
            var merged = JsonNode.Parse(inputs[1])!.AsObject();
            merged["siblings"] = JsonNode.Parse(inputs[0])!["siblings"]!.DeepClone();
            using var write = connection.CreateCommand();
            write.CommandText = "UPDATE Jobs SET InputJson=$json WHERE JobId='job/acceptance';";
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
    public async Task AnOverBudgetCheckAnswerIsRefusedAndNeverCut()
    {
        var (run, cli) = await Start("many");
        var empty = Path.Combine(run.Scratch, "empty.jsonl");
        File.WriteAllText(empty, "");
        var result = await cli(["proposal", "trial", "--project", run.Project, run.Proposal, "--job", run.Job, "--json", "--expect-retired", empty]);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("trial.summary-over-budget", result.Output + result.Error);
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
