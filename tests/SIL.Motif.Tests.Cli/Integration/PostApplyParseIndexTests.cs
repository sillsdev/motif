using SIL.Motif.Host;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Integration;

/// <summary>
/// After a Proposal is applied and the Baseline recaptured, <c>query words --at baseline</c> reads the parse
/// index that <c>--at &lt;Proposal&gt;</c> built from its scratch copy, so the first Baseline query after Apply is no cold build.
/// </summary>
[Trait("MotifTestLevel", "System")]
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class PostApplyParseIndexTests(ITestOutputHelper output)
{
    private delegate Task<(int ExitCode, string Output, string Error)> Cli(params string[] arguments);

    private static async Task<string> Finalize(Cli run, string project, string draft)
    {
        Assert.Equal(0, (await run("label", "--project", project, "--draft", draft, "Add to the grammar")).ExitCode);
        var draftId = ProposalCommands.Show(new SIL.Motif.Commands.Requests.ShowProposalRequest(
            project, SIL.Motif.Host.MotifProductVersion.CurrentText, draft), TestActors.Person).Value!.ProposalId;
        Assert.Equal(0, (await run("proposal", "rationale", draftId, "--project", project, "--text",
            "The change is needed by this disposable grammar.")).ExitCode);
        DraftRationale.EnsureBlack(project, "1.0", draft);
        var finalized = await run("finalize", "--project", project, "--draft", draft, "--json");
        Assert.Equal(0, finalized.ExitCode);
        using var answer = JsonDocument.Parse(finalized.Output);
        return answer.RootElement.GetProperty("proposalId").GetString()!;
    }

    private static async Task<string> Author(Cli run, string project, string draft, params string[] phonemes)
    {
        Assert.Equal(0, (await run("new", "--project", project, "--draft", draft, "--json")).ExitCode);
        var batch = JsonSerializer.Serialize(new
        {
            intents = phonemes.Select(phoneme => new
            {
                verb = "compose-author-phoneme",
                intent = new { name = phoneme, representations = new[] { phoneme } },
            }).ToArray(),
        });
        var composed = ProposalCommands.ComposeBatch(
            new(project, SIL.Motif.Host.MotifProductVersion.CurrentText, draft, batch), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        return await Finalize(run, project, draft);
    }

    private static async Task<string> AuthorEntry(Cli run, string project)
    {
        var stem = CanonicalId.FromGuid(new Guid("d7f713e8-e8cf-11d3-9764-00c04f186933")).Value;
        var batch = JsonSerializer.Serialize(new
        {
            intents = new object[]
            {
                new { verb = "compose-author-phoneme", @as = "s", intent = new { name = "s", representations = new[] { "s" } } },
                new { verb = "compose-author-phoneme", @as = "z", intent = new { name = "z", representations = new[] { "z" } } },
                new { verb = "compose-author-part-of-speech", @as = "noun", intent = new { name = "noun", ws = "en", abbreviation = "n" } },
                new
                {
                    verb = "compose-author-lexical-entry", @as = "entry",
                    intent = new { form = "kiti", formWs = "swh", morphType = stem, gloss = "chair", analysisWs = "en", msa = new { kind = "stem", category = "@noun" } },
                },
                new { verb = "compose-author-alternate-form", intent = new { entry = "@entry", form = "kitis", formWs = "swh", morphType = stem } },
                new { verb = "compose-add-sense", intent = new { entry = "@entry", gloss = "seat", analysisWs = "en" } },
                new
                {
                    verb = "compose-author-phonological-rule",
                    intent = new
                    {
                        name = "s becomes z", direction = "left-to-right",
                        input = new[] { new { phoneme = "@s" } }, output = new[] { new { phoneme = "@z" } },
                        left = new[] { new { boundary = "word" } },
                    },
                },
            },
        });
        Assert.Equal(0, (await run("new", "--project", project, "--draft", "lexicon")).ExitCode);
        var composed = ProposalCommands.ComposeBatch(new(project, SIL.Motif.Host.MotifProductVersion.CurrentText, "lexicon", batch), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        return await Finalize(run, project, "lexicon");
    }

    [RealParserFact]
    public async Task AnAppliedProposalsParseIndexIsTheNextBaselinesForPhonemesAndThenForAWholeEntry()
    {
        var root = MachineScope.UniqueScratch("motif-post-apply-index-");
        var projectRoot = Path.Combine(root, "project");
        Directory.CreateDirectory(projectRoot);
        var corpus = Path.Combine(root, "words.tsv");
        File.WriteAllLines(corpus, ["form\tcount", "kwa\t3", "heri\t2", "kiti\t1", "ha\t4"]);
        var options = IsolatedRunner.Options(Path.Combine(root, "worker"));
        try
        {
            async Task<(int ExitCode, string Output, string Error)> Run(params string[] arguments)
            {
                var start = CliProcess.Start(options, arguments);
                start.Environment[MotifSettings.DeveloperCommands] = "1";
                if (arguments[0] == "project") start.Environment[CommandSurfacePolicy.AutonomousEnvironmentVariable] = "1";
                start.Environment[PanGlossExecutable.PathVariable] = PanGlossExecutable.TryLocate()!;
                start.Environment[MotifSettings.UserDataHome] = Path.Combine(root, "user-data");
                var result = await CliInProcess.RunDrainingAsync(start);
                output.WriteLine($"{string.Join(' ', arguments)} exit={result.ExitCode}\n{(arguments[0] == "dry-run" ? "" : result.Output)}\n{result.Error}");
                return result;
            }

            var created = await Run("project", "create", "--into", projectRoot, "--name", "Kiswahili", "--vernacular", "swh", "--json");
            Assert.Equal(0, created.ExitCode);
            var project = JsonDocument.Parse(created.Output).RootElement.GetProperty("fwDataPath").GetString()!;
            Assert.Equal(0, (await Run("baseline", "capture", "--project", project, "--json")).ExitCode);

            async Task ApplyThenCapture(string cycle, string proposal)
            {
                async Task Succeeds(params string[] arguments)
                {
                    var result = await Run(arguments);
                    Assert.True(result.ExitCode == 0, $"{cycle}: {arguments[0]} {arguments[1]}: {result.Output}{result.Error}");
                }

                var query = new[] { "query", "words", "--in", "corpus:" + corpus, "--project", project };
                await Succeeds([.. query, "--at", proposal, "--vs", "baseline", "--json"]);
                await Succeeds("dry-run", proposal, "--project", project, "--wait", "--wait-timeout-ms", "60000", "--json");
                await Succeeds("apply", "--proposal", proposal, "--project", project, "--force", "--json");
                string[] atBaseline = [.. query, "--at", "baseline", "--where", "parse.state not none", "--json"];
                var stale = await Run(atBaseline);
                Assert.True(stale.Error.Contains("query.state-unavailable", StringComparison.Ordinal), $"{cycle}: {stale.Output}{stale.Error}");
                await Succeeds("baseline", "capture", "--project", project, "--json");
                var after = await Run(atBaseline);
                Assert.True(after.ExitCode == 0, $"{cycle}: {after.Output}{after.Error}");
                Assert.True(after.Output.Contains("its parse index was already cached", StringComparison.Ordinal), $"{cycle}: {after.Output}");
            }

            await ApplyThenCapture("phonemes",
                await Author(Run, project, "setup", "k", "w", "a", "h", "e", "r", "i", "t"));
            await ApplyThenCapture("lexical entry", await AuthorEntry(Run, project));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }
}
