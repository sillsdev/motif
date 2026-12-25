using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli.Integration;

/// <summary>What the split TrialSurfaceParityTests classes share; it holds no test.</summary>
public abstract partial class TrialSurfaceParityBase
{
    protected static string Golden(string name, string call) => File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..",
        "tests", "SIL.Motif.Tests.Cli", "Golden", "trial-parity", "old", name, call + ".out")));

    [GeneratedRegex(@"^(sha256:[0-9a-f]+|[0-9a-f]{32,64}|revision-[A-Za-z0-9_-]+|review-report/.+|proposal/.+|job/.+|\d{4}-\d\d-\d\dT.+|motif://.+|[0-9a-f]{8}-[0-9a-f]{4}-.+|[A-Za-z0-9_-]{22})$")]
    protected static partial Regex Volatile();

    protected static readonly string[] TempRoots = [MachineScope.TempRoot, Canonical(MachineScope.TempRoot)];

    // Resolves every symlink on the path, so macOS /var and /private/var compare equal.
    protected static string Canonical(string path)
    {
        var resolved = Path.GetPathRoot(Path.GetFullPath(path)) ?? "";
        foreach (var part in Path.GetFullPath(path)[resolved.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            resolved = Path.Combine(resolved, part);
            if (new DirectoryInfo(resolved).ResolveLinkTarget(true) is { } target) resolved = target.FullName;
        }
        return resolved;
    }

    protected static bool UnderTemp(string text) => Path.IsPathRooted(text)
        && TempRoots.Any(root => text.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase));

    // The next-step commands name flags the old surface had; the one read names its own.
    protected static readonly string[] Commands = ["nextStep", "next", "traceTrial", "traceBaseline"];

    // A rows file's size follows its temp path's length; a build's names differ by checkout and configuration.
    protected static JsonNode? Mask(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.Select(pair => KeyValuePair.Create(pair.Key,
            Commands.Contains(pair.Key) && pair.Value is JsonValue or JsonArray ? JsonValue.Create("<command>")
                : pair.Value is JsonObject build && build.ContainsKey("motifVersion") ? JsonValue.Create("<build>")
                : pair.Key == "bytes" && obj.ContainsKey("sha256") ? JsonValue.Create("<size>") : Mask(pair.Value)))),
        JsonArray array => new JsonArray(array.Select(Mask).ToArray()),
        JsonValue value when value.TryGetValue<string>(out var text) && (Volatile().IsMatch(text) || UnderTemp(text)) => JsonValue.Create("<id>"),
        _ => node?.DeepClone(),
    };

    /// <summary>Every path where the two values differ, or where one holds a key the other lacks.</summary>
    protected static List<string> Differences(JsonNode? expected, JsonNode? actual, string path = "")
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

    protected internal sealed record Run(string Project, string Proposal, string Report, string Job, string Scratch);

    protected static async Task<(Run Fixture, Func<string[], Task<CliProcessResult>> Cli)> Start(string name = "plain", bool stored = true)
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
            argv => CliInProcess.RunAsync(worker, null, true, argv));
    }

    protected static string AfterDirectory(string name) => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..",
        "tests", "SIL.Motif.Tests.Cli", "Golden", "trial-parity", "after", name));

    protected static JsonNode? TryParseWhole(string text)
    {
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return null; }
    }

    private static readonly JsonSerializerOptions CompactJson = new() { WriteIndented = false };

    protected static string Masked(string text)
    {
        if (text.TrimStart().StartsWith('{') && text.Contains('\n') && TryParseWhole(text) is { } whole)
            return Mask(whole)!.ToJsonString() + "\n";
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return string.Concat(lines.Select(line => Mask(JsonNode.Parse(line))!.ToJsonString(CompactJson) + "\n"));
    }

    protected static async Task NewSurfacePrintsTheShapes(string name, string? only = null)
    {
        var (run, cli) = await Start(name);
        await NewSurfacePrintsTheShapes(name, run, cli, only);
    }

    protected static async Task NewSurfacePrintsTheShapes(string name, Run run, Func<string[], Task<CliProcessResult>> cli, string? only = null)
    {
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
        if (only is not null) Assert.Contains(calls, item => item.Call == only);
        var update = Environment.GetEnvironmentVariable("MOTIF_UPDATE_GOLDEN") == "1";
        var directory = AfterDirectory(name);
        if (update) Directory.CreateDirectory(directory);
        foreach (var (call, argv, files) in calls.Where(item => only is null || item.Call == only))
        {
            var result = await cli(argv);
            // The many fixture's whole inline answer is over budget, so it is refused and never cut.
            if (name == "many" && call == "check-inline")
                Assert.Contains("trial.summary-over-budget", result.Output + result.Error);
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
            // A check with no --select writes the one whole check and no word rows; stdout holds the verdict without lists.
            var line = JsonNode.Parse(Assert.Single(File.ReadAllLines(Out("check-rows.jsonl"))))!;
            Assert.Equal("check", line["kind"]!.GetValue<string>());
            Assert.NotNull(line["row"]!["expectations"]!["mismatches"]);
            Assert.Equal("check", JsonNode.Parse(result.Output)!["written"]!.GetValue<string>());
            var check = JsonNode.Parse(result.Output)!["check"]!.AsObject();
            Assert.NotNull(check["counts"]);
            Assert.Null(check["mismatches"]);
            Assert.Null(check["doubledWords"]);
        }
    }

}
