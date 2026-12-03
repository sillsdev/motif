using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli.Integration;

/// <summary>
/// Records what every Trial call the lane gate makes prints, so the surface before and after a change can be compared field by field.
/// It does nothing unless MOTIF_TRIAL_PARITY_ROOT names a folder; MOTIF_TRIAL_PARITY_LABEL names the run (old or new) and
/// MOTIF_TRIAL_PARITY_CLI the binary to run. Fixtures are built once and kept in the folder, so both runs read the same Trial.
/// </summary>
public sealed class TrialGateParityRecorder
{
    internal static ReadingSignature Sig(int number, bool ambiguous = false)
    {
        static string Id(int value) => CanonicalId.FromGuid(new Guid(value, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8])).Value;
        return new([new ReadingMorpheme(Id(number), ambiguous ? null : Id(900001), ambiguous ? [Id(900001), Id(900002)] : [],
            ambiguous ? ReadingSenseStatus.Ambiguous : ReadingSenseStatus.Resolved, Id(number + 100), Id(number + 200), null, true, null,
            [new ReadingFeatureValue(ReadingFeatureRole.Inflection, [Id(7)], [Id(9), Id(8)])])]);
    }

    private static ProposalCompareExports.FormSpec Form(string form, int[] before, int[] after, bool sense = false) =>
        new(form, [], []) { BeforeSignatures = [.. before.Select(n => Sig(n))], AfterSignatures = [.. after.Select(n => Sig(n, sense))] };

    internal static IEnumerable<ProposalCompareExports.FormSpec> Forms(string name)
    {
        yield return Form("lost", [1], []);
        yield return Form("gained", [], [2]);
        yield return Form("changed", [3], [4]);
        yield return Form("doubled", [5], [5, 6]);
        yield return Form("partial", [7, 7], [7]);
        yield return Form("same", [8], [8]);
        yield return Form("sensed", [9], [9], sense: true);
        if (name == "many")
            for (var i = 0; i < 70; i++)
            {
                yield return Form("swap" + i, [100 + i], [200 + i]);
                if (i < 30) yield return Form("twice" + i, [300 + i], [300 + i, 400 + i]);
            }
    }

    private static void Build(string root, string name)
    {
        var fixture = new ReviewAcceptanceFixture();
        var result = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, located) =>
        {
            ProposalCompareExports.PublishExport(database, "job/acceptance", fixture.Proposal, Forms(name));
            ProposalCompareExports.RecordCurrentBaseline(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(result.Succeeded, result.Refusal?.Message);
        File.WriteAllText(Path.Combine(root, name + ".json"), JsonSerializer.Serialize(new
        { project = fixture.Project, proposal = fixture.Proposal, report = fixture.Report, job = "job/acceptance", root = fixture.Root }));
    }

    [Fact]
    public async Task RecordEveryCallTheGateMakes()
    {
        var root = Environment.GetEnvironmentVariable("MOTIF_TRIAL_PARITY_ROOT");
        if (string.IsNullOrEmpty(root)) return;
        var label = Environment.GetEnvironmentVariable("MOTIF_TRIAL_PARITY_LABEL") ?? "old";
        Directory.CreateDirectory(root);
        foreach (var name in new[] { "plain", "many" })
        {
            if (!File.Exists(Path.Combine(root, name + ".json"))) Build(root, name);
            using var info = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, name + ".json")));
            string P(string key) => info.RootElement.GetProperty(key).GetString()!;
            var output = Directory.CreateDirectory(Path.Combine(root, label, name)).FullName;
            var scratch = Directory.CreateDirectory(Path.Combine(output, "files")).FullName;
            var empty = Path.Combine(scratch, "empty.jsonl");
            File.WriteAllText(empty, "");
            var gold = Path.Combine(scratch, "gold.tsv");
            File.WriteAllText(gold, "twice0\tdeclared\ntwice1\tdeclared\n");
            var worker = Directory.CreateDirectory(Path.Combine(output, "worker")).FullName;
            foreach (var (call, argv) in Calls(label, P("project"), P("proposal"), P("report"), P("job"), scratch, empty, gold))
            {
                var run = await CliProcess.RunAsync(worker, null, true, argv);
                File.WriteAllText(Path.Combine(output, call + ".out"), run.Output);
                File.WriteAllText(Path.Combine(output, call + ".err"), run.Error);
                File.WriteAllText(Path.Combine(output, call + ".exit"), run.ExitCode.ToString());
            }
        }
    }

    private static IEnumerable<(string Call, string[] Argv)> Calls(string label, string project, string proposal, string report, string job,
        string scratch, string empty, string gold)
    {
        string[] Head(params string[] more) => [.. more];
        if (label == "old")
        {
            yield return ("report-json", Head("proposal", "trial", "--project", project, proposal, "--report", report, "--json"));
            yield return ("latest", Head("proposal", "trial", "--project", project, proposal, "--latest", "--json"));
            yield return ("out", Head("proposal", "trial", "--project", project, proposal, "--report", report, "--out", Path.Combine(scratch, "rows.jsonl"), "--json"));
            yield return ("out-unwritable", Head("proposal", "trial", "--project", project, proposal, "--report", report, "--out", Path.Combine(scratch, "no-dir", "x", "rows.jsonl"), "--json"));
            yield return ("export-page", Head("proposal", "trial", "export", job, "--project", project, "--limit", "200", "--json"));
            yield return ("loss-page", Head("proposal", "trial", "--project", project, proposal, "--report", report, "--detail", "full", "--section", "wordforms",
                "--flag", "new-word-failures", "--limit", "200", "--json"));
            yield return ("check-job", Head("proposal", "trial", "delta", "--project", project, "--job", job, "--limit", "1", "--alias-created", "false", "--json", "--expect-retired", empty,
                "--max-doubled", "5", "--max-doubled-frac", "0.5", "--expect-gold-doubled", gold, "--write-receipt", Path.Combine(scratch, "receipt-job.json")));
            yield return ("check-proposal", Head("proposal", "trial", "delta", "--project", project, "--job", job, "--limit", "1", "--alias-created", "false", "--json", "--expect-retired", empty,
                "--expect-added", empty, "--keep-case", "--write-receipt", Path.Combine(scratch, "receipt-proposal.json")));
            yield return ("delta-plain", Head("proposal", "trial", "delta", "--project", project, "--job", job, "--classes", "sense-changed", "--limit", "200", "--json"));
            yield return ("manifests", Head("proposal", "trial", "delta", "--project", project, "--job", job, "--write-manifests", Path.Combine(scratch, "manifests"), "--limit", "1", "--alias-created", "false", "--json"));
        }
        else
        {
            yield return ("out", Head("proposal", "trial", "--project", project, proposal, "--report", report, "--out", Path.Combine(scratch, "rows.jsonl"), "--json"));
            yield return ("latest", Head("proposal", "trial", "--project", project, proposal, "--latest", "--json"));
            yield return ("out-unwritable", Head("proposal", "trial", "--project", project, proposal, "--report", report, "--out", Path.Combine(scratch, "no-dir", "x", "rows.jsonl"), "--json"));
            yield return ("read", Head("proposal", "trial", "--project", project, proposal, "--report", report, "--json"));
            yield return ("check-job", Head("proposal", "trial", "--project", project, proposal, "--job", job, "--out", Path.Combine(scratch, "check-rows.jsonl"), "--json", "--expect-retired", empty,
                "--max-doubled", "5", "--max-doubled-frac", "0.5", "--expect-gold-doubled", gold, "--write-receipt", Path.Combine(scratch, "receipt-job.json")));
            yield return ("check-proposal", Head("proposal", "trial", "--project", project, proposal, "--out", Path.Combine(scratch, "check-rows2.jsonl"), "--json", "--expect-retired", empty,
                "--expect-added", empty, "--keep-case", "--write-receipt", Path.Combine(scratch, "receipt-proposal.json")));
            yield return ("out-report-only", Head("proposal", "trial", "--project", project, proposal, "--report", report, "--out", Path.Combine(scratch, "report-only.jsonl"), "--select", "report", "--json"));
            yield return ("refresh", Head("proposal", "trial", "--project", project, proposal, "--report", report, "--refresh-report", "--json"));
            yield return ("check-inline", Head("proposal", "trial", "--project", project, proposal, "--job", job, "--json", "--expect-retired", empty));
        }
    }
}
