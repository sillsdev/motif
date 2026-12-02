using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Projects;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Mcp;

/// <summary>Every read-only MCP tool in the full profile answers within one byte budget, whatever the project's size.</summary>
[Collection(LcmCacheParallelCollections.Group1)]
public sealed class ReadToolByteBudgetTests(ITestOutputHelper output)
{
    private const int BudgetBytes = 8192;

    // Tool to reason and measured bytes; a line must go when its tool comes under budget.
    private static readonly Dictionary<string, (string Reason, int Bytes)> OverBudget = new(StringComparer.Ordinal)
    {
        ["motif_analyses"] = ("the default call returns more than the budget", 579001),
        ["motif_difference"] = ("the default call returns more than the budget", 11628),
        ["motif_grammar_progress"] = ("the default call returns more than the budget", 11407),
        ["motif_parsimony_expectations"] = ("the default call returns more than the budget", 469455),
        ["motif_parsimony_measures"] = ("the default call returns more than the budget", 18358),
        ["motif_query_schema"] = ("the default call returns more than the budget", 15759),
    };

    // Tool to reason; a line must go when default arguments run the tool.
    private static readonly Dictionary<string, string> NotMeasured = new(StringComparer.Ordinal)
    {
        ["motif_coverage"] = "needs ledger, sidecar and frequency files",
        ["motif_findings"] = "the fixture Baseline has no grammar check run",
        ["motif_forms_explain"] = "needs one morpheme or word",
        ["motif_group"] = "needs an ending or pattern",
        ["motif_guide_show"] = "needs a Grammar Guide section id",
        ["motif_hand_analysis_check"] = "needs a hand-analysis input",
        ["motif_hypothesis_neighbours"] = "needs a change or report kind",
        ["motif_hypothesis_report"] = "needs a change or report kind",
        ["motif_jobs_assessments"] = "the fixture job recorded no Assessments",
        ["motif_jobs_wait"] = "the request needs a typed argument the generic fixture value cannot supply",
        ["motif_lexicon_find"] = "the request needs a typed argument the generic fixture value cannot supply",
        ["motif_parsimony_latest"] = "the fixtures hold no Parsimony Report",
        ["motif_parsimony_report"] = "needs a stored Parsimony Report id",
        ["motif_parsimony_rule_attempts"] = "needs a rule-attempt plan",
        ["motif_parsimony_view"] = "needs a stored Parsimony bundle",
        ["motif_phonology_examples_results"] = "the request needs a typed argument the generic fixture value cannot supply",
        ["motif_phonology_examples_show"] = "needs a stored revision id",
        ["motif_progress"] = "needs a Text scope and mode",
        ["motif_proposal_compare"] = "needs two to eight Proposals",
        ["motif_proposal_difference"] = "the fixtures hold no saved Difference",
        ["motif_proposal_trial_delta"] = "needs a Trial job or Proposal",
        ["motif_proposal_trial_export"] = "the fixtures hold no retained Trial export",
        ["motif_query"] = "the request needs a typed argument the generic fixture value cannot supply",
        ["motif_query_corpus_forms"] = "needs a corpus and a query",
        ["motif_query_pairs"] = "needs a corpus and a query",
        ["motif_query_timing"] = "the fixtures hold no ParseTime Assessment",
        ["motif_report"] = "needs a registered report kind",
        ["motif_retirement_review"] = "needs a stored Draft Proposal",
        ["motif_show_corpus"] = "needs a stored corpus",
        ["motif_source_passage"] = "needs a Source and passage reference",
        ["motif_trace_load"] = "needs a saved trace file",
        ["motif_workset_build"] = "needs a stored hypothesis",
    };

    // Tool to reason; a line must go when limit 1 returns less than limit 100.
    private static readonly Dictionary<string, string> LimitNotProvable = new(StringComparer.Ordinal)
    {
        ["motif_entry"] = "limit 1 and limit 100 return the same bytes on the fixtures",
        ["motif_evidence_export"] = "limit 1 and limit 100 return the same bytes on the fixtures",
        ["motif_inventory"] = "limit 1 and limit 100 return the same bytes on the fixtures",
        ["motif_list_hypotheses"] = "limit 1 and limit 100 return the same bytes on the fixtures",
        ["motif_list_requests"] = "limit 1 and limit 100 return the same bytes on the fixtures",
        ["motif_phonology_examples_list"] = "limit 1 and limit 100 return the same bytes on the fixtures",
        ["motif_proposals"] = "limit 1 and limit 100 return the same bytes on the fixtures",
        ["motif_word"] = "limit 1 and limit 100 return the same bytes on the fixtures",
    };

    private sealed record Run(string Tool, string Project, string Label, int Bytes, bool Refused, string? Code);

    private sealed class Subject(string name, string project, string? proposal, string? report, string? job, string word)
    {
        public string Name { get; } = name;
        public string Project { get; } = project;
        public string? Proposal { get; } = proposal;
        public string? Report { get; } = report;
        public string? Job { get; } = job;
        public string Word { get; } = word;
        public string? EntryId { get; set; }
    }

    private static JsonNode? Supply(Subject subject, string name, JsonNode schema)
    {
        var text = subject.Name;
        return name switch
        {
            "project" => subject.Project,
            "proposal" or "proposal_id" => subject.Proposal ?? "proposal/none",
            "report" or "report_id" => subject.Report ?? "report/none",
            "job" or "job_id" => subject.Job ?? "job/none",
            "word" => subject.Word,
            "ids" => new JsonArray(subject.EntryId ?? Guid.Empty.ToString("D")),
            "proposal_ids" => new JsonArray(subject.Proposal ?? "proposal/none"),
            "timeout" => "1s",
            "scope" => new JsonObject { ["kind"] = "all" },
            _ when schema["enum"] is JsonArray choices && choices.Count > 0 => choices[0]!.DeepClone(),
            _ => schema["type"]?.GetValue<string>() switch
            {
                "array" => new JsonArray(),
                "object" => new JsonObject(),
                "integer" => 1,
                "boolean" => false,
                _ => "x" + text.Length,
            },
        };
    }

    // Arguments a caller always names to read something real, though the schema leaves them optional.
    private static readonly string[] SubjectArguments = ["proposal", "report", "proposal_id", "job_id"];

    private async Task<(string Text, bool Refused, string? Code)> Call(ServerContext context, IReadOnlyList<ExposedTool> tools,
        string tool, JsonObject arguments)
    {
        var args = arguments.ToDictionary(pair => pair.Key, pair => JsonSerializer.SerializeToElement(pair.Value));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var result = await MotifMcpServer.CallAsync(context, tools, tool, args, cancel.Token);
        var text = string.Concat(result.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Select(block => block.Text));
        string? code = null;
        if (result.IsError == true)
        {
            var match = Regex.Match(text, @"\b[a-z][a-z-]*\.[a-z][a-z.-]*\b");
            code = (match.Success ? match.Value : "refused") + " " + Regex.Replace(text, @"\s+", " ")[..Math.Min(110, text.Length)];
        }
        return (text, result.IsError == true, code);
    }

    [Fact]
    public async Task EveryReadToolStaysWithinTheByteBudgetAndLimitBoundsIt()
    {
        var root = Path.Combine(Path.GetTempPath(), "motif-budget-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var managed = PrivateManagedRoot.Use(root);
            using var trial = new ReviewAcceptanceFixture(10_000);
            using var large = new LargeProjectFixture();
            var managedRoot = RunnerOptions.ResolveRoot();
            var key = ProjectStoreCommand.Run<string>(large.FwDataPath, MotifProductVersion.CurrentText,
                (_, locator) => SIL.Motif.Contract.Commands.CommandOutcome<string>.Success(ProjectWorkspaceKey.Compute(locator))).Value!;
            using (var machine = MachineDatabase.Open(managedRoot))
            {
                var registry = new KnownProjectRegistry(machine);
                registry.Record(trial.ProjectKey, trial.Project, DateTimeOffset.UtcNow);
                registry.Record(key, large.FwDataPath, DateTimeOffset.UtcNow);
            }
            Assert.True(SIL.Motif.Commands.Baselines.BaselineCaptureCommand.Capture(
                new SIL.Motif.Commands.Baselines.BaselineCaptureRequest(large.FwDataPath, true), managedRoot).Succeeded);
            var profile = ToolProfile.Load("full");
            var context = new ServerContext(trial.Project, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(managedRoot, null)),
                new ActivityLog(), profile, TextWriter.Null);
            var tools = MotifMcpServer.Expose(profile);

            // The catalog's own listing: what a client's tools/list returns, read-only hint set.
            var listed = tools.Where(tool => tool.Describe().Annotations?.ReadOnlyHint == true).OrderBy(tool => tool.Name, StringComparer.Ordinal).ToList();
            Assert.True(listed.Count > 50, "the full profile lists " + listed.Count + " read tools");

            var subjects = new[]
            {
                new Subject("review", trial.Project, trial.Proposal, trial.Report, "job/acceptance", "approved"),
                new Subject("lexicon", large.FwDataPath, null, null, null, large.Words[0].Form),
            };
            foreach (var subject in subjects)
            {
                var found = await Call(context, tools, "motif_lexicon_find", new JsonObject { ["project"] = subject.Project, ["limit"] = 1 });
                subject.EntryId = Regex.Match(found.Text, "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}").Value is { Length: > 0 } id ? id : null;
            }

            var failures = new List<string>();
            var table = new List<string>();
            foreach (var exposed in listed)
            {
                var schema = exposed.Tool.InputSchema;
                var properties = (JsonObject)schema["properties"]!;
                var required = schema["required"]?.AsArray().Select(node => node!.GetValue<string>()).ToArray() ?? [];
                var runs = new List<Run>();
                (int One, int Hundred)? limits = null;
                foreach (var subject in subjects)
                {
                    JsonObject Args(int? limit = null)
                    {
                        var args = new JsonObject();
                        foreach (var name in required) args[name] = Supply(subject, name, properties[name]!);
                        foreach (var name in SubjectArguments)
                            if (properties.ContainsKey(name) && !required.Contains(name) && subject.Proposal is not null)
                                args[name] = Supply(subject, name, properties[name]!);
                        if (exposed.Name == "motif_find_composer") args["goal"] = "add a suffix";
                        if (limit is { } value) args["limit"] = value;
                        return args;
                    }
                    var (text, refused, code) = await Call(context, tools, exposed.Name, Args());
                    var bytes = Encoding.UTF8.GetByteCount(text);
                    runs.Add(new Run(exposed.Name, subject.Name, "default", bytes, refused, code));
                    if (refused || !properties.ContainsKey("limit")) continue;
                    var (one, oneRefused, _) = await Call(context, tools, exposed.Name, Args(1));
                    var (hundred, hundredRefused, _) = await Call(context, tools, exposed.Name, Args(100));
                    if (oneRefused || hundredRefused) continue;
                    var pair = (Encoding.UTF8.GetByteCount(one), Encoding.UTF8.GetByteCount(hundred));
                    if (limits is null || pair.Item2 > limits.Value.Hundred) limits = pair;
                }
                var measured = runs.Where(run => !run.Refused).ToList();
                var worst = measured.Count == 0 ? runs.Max(run => run.Bytes) : measured.Max(run => run.Bytes);
                var line = $"{exposed.Name}\t{string.Join('\t', runs.Select(run => run.Refused ? $"refused {run.Code} ({run.Bytes})" : run.Bytes.ToString()))}" +
                    $"\t{(limits is { } l ? $"limit1={l.One} limit100={l.Hundred}" : properties.ContainsKey("limit") ? "limit: not run" : "no limit")}";
                table.Add(line);

                if (measured.Count == 0)
                {
                    if (!NotMeasured.ContainsKey(exposed.Name))
                        failures.Add($"{exposed.Name} was refused on every fixture ({runs[0].Code}) and is not on the NotMeasured list");
                }
                else if (NotMeasured.ContainsKey(exposed.Name))
                    failures.Add($"{exposed.Name} now runs with default arguments; remove it from NotMeasured");
                if (measured.Count > 0)
                {
                    if (worst > BudgetBytes && !OverBudget.ContainsKey(exposed.Name))
                        failures.Add($"{exposed.Name} returned {worst} bytes, over {BudgetBytes}, and is not on the OverBudget list");
                    if (worst <= BudgetBytes && OverBudget.ContainsKey(exposed.Name))
                        failures.Add($"{exposed.Name} is now {worst} bytes, under the budget; remove it from OverBudget");
                }
                if (properties.ContainsKey("limit") && measured.Count > 0)
                {
                    var provable = limits is { } pair && pair.One < pair.Hundred;
                    if (!provable && !LimitNotProvable.ContainsKey(exposed.Name))
                        failures.Add($"{exposed.Name}: limit 1 ({limits?.One}) is not smaller than limit 100 ({limits?.Hundred})");
                    if (provable && LimitNotProvable.ContainsKey(exposed.Name))
                        failures.Add($"{exposed.Name}: limit now bounds the result; remove it from LimitNotProvable");
                }
            }
            output.WriteLine("TOOL\t" + string.Join('\t', subjects.Select(subject => subject.Name)) + "\tlimit");
            foreach (var line in table) output.WriteLine(line);
            foreach (var name in OverBudget.Keys.Concat(NotMeasured.Keys).Concat(LimitNotProvable.Keys))
                if (listed.All(tool => tool.Name != name)) failures.Add($"{name} is on a named list but is not a read tool in the full profile");
            Assert.True(failures.Count == 0, string.Join("\n", failures));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
