using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Platform;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Commands.Affected;

/// <summary>Guards that a small change parses a constant count on a 4x larger list, and a repeat word query starts no parser.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class ParserWorkGuardTests(PristineProjectFixture pristine, ITestOutputHelper output)
{
    [Fact]
    public void SmallChangeOn100And400WordsParsesTheSameCountAndStartsTheSameParserProcesses()
    {
        var small = RunFrozenTrial(100);
        var large = RunFrozenTrial(400);

        output.WriteLine($"100 words: processes={small.Processes} parsed={small.Parsed} screened={small.Screened} queries={small.Queries} selected={small.Selected}");
        output.WriteLine($"400 words: processes={large.Processes} parsed={large.Parsed} screened={large.Screened} queries={large.Queries} selected={large.Selected}");

        Assert.True(small.Processes > 0, "expected the screen step to start a parser process");
        Assert.Equal(small.Processes, large.Processes);
        Assert.Equal(small.Parsed, large.Parsed);
        Assert.Equal(small.Selected, large.Selected);
        Assert.True(large.Screened > small.Screened,
            $"expected screening to grow with the list (100->{small.Screened}, 400->{large.Screened})");
    }

    private (int Processes, long Parsed, long Screened, long Queries, int Selected) RunFrozenTrial(int wordCount)
    {
        var words = Enumerable.Range(0, wordCount)
            .Select(n => $"more{(char)('a' + n / 26)}{(char)('a' + n % 26)}").ToArray();
        string path;
        using (var cache = pristine.NewScratch())
        {
            SeededProject.SeedText(cache, pristine.Seed);
            SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(cache, cache.ProjectId.Path, words);
            new FwDataProjectLoader().Save(cache);
            path = cache.ProjectId.Path;
        }
        // Fix the canary size so the 100-word and 400-word lists compare only the change's own parsed set.
        File.WriteAllText(Path.ChangeExtension(path, ".motif.toml"), "[trial]\ncanary = 0\n");
        var root = Path.Combine(Path.GetDirectoryName(path)!, $"work-guard-{wordCount}");
        Directory.CreateDirectory(root);
        var parser = FakeParser.Copy(Path.Combine(root, "parser"));
        FakeParser.WriteGrammarDigest(parser, new string('b', 64));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            Words = words.Select(word => new { Word = word, Outcome = "complete", ElapsedMs = 400, ParserWork = 1000 }).ToArray(),
            ScreenAnswers = words.ToDictionary(word => word, _ => "no"),
            ScreenAffected = words.ToDictionary(word => word, _ => "no"),
        });
        using var pin = AmbientEnvironment.Push(new Dictionary<string, string?> { [PanGlossExecutable.PathVariable] = parser });
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var assessed = AssessCommand.Assess(new AssessRequest(path, new SelectionRequest(false, [], words, false, null),
            NoBackground: true), root, parser, null, CancellationToken.None);
        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);

        var version = MotifProductVersion.CurrentText;
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, version, "work", "work"), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.AddDeleteLexemeForm(new AddDeleteLexemeFormRequest(path, version, "work",
            CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value), TestActors.Person).Succeeded);
        DraftRationale.Author(path, "work", "work", "Why work is bounded.");
        var finalized = DraftRationale.Finalize(new FinalizeRequest(path, version, "work"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);

        using var tally = CostTally.Start();
        var frozen = TrialAffectedFreeze.Freeze(new EnqueueTrialRequest(path, version, finalized.Value!.ProposalId), null,
            null, CancellationToken.None);
        Assert.True(frozen.Succeeded, frozen.Refusal?.Message);
        Assert.Equal(TrialScreenCost.Screened, frozen.Value!.Affected!.ScreenCost?.Decision);
        return (tally.ParserProcesses, tally.WordsParsed, tally.WordsScreened, tally.ScreenQueries, frozen.Value.Words!.Count);
    }

    [RequiresNonWindowsFact]
    public async Task RepeatWordQueryStartsNoParserExportsNoGrammarAndStoresNothing()
    {
        var root = MachineScope.Scratch(nameof(ParserWorkGuardTests), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var fixture = new TrialsTests.ProjectFixture(root);
            var record = new BaselineRepository(fixture.Database).GetCurrent(ProjectWorkspaceKey.Compute(fixture.Project))!;
            var source = GroupCorpusFixture.Create(pristine);
            Directory.CreateDirectory(Path.GetDirectoryName(record.FwDataPath)!);
            foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(source)!, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(Path.GetDirectoryName(record.FwDataPath)!, Path.GetRelativePath(Path.GetDirectoryName(source)!, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, true);
            }
            var copied = Path.Combine(Path.GetDirectoryName(record.FwDataPath)!, Path.GetFileName(source));
            if (copied != record.FwDataPath) File.Move(copied, record.FwDataPath, true);
            var words = Path.Combine(root, "w.tsv");
            File.WriteAllText(words, "kaonan\t3\nkaon\t2\n");
            var parser = Path.Combine(root, "fake-pangloss.sh");
            File.WriteAllText(parser, "#!/bin/sh\nif [ \"$1\" = --version ]; then echo 'pangloss 0.50.0'; exit 0; fi\n" +
                "if [ \"$1\" = import ]; then echo '{\"grammarDigest\":\"sha256:" + new string('a', 64) +
                "\",\"grammarDigestSemantics\":\"snapshot-grammar-sha256-v2\",\"complete\":true}'; exit 0; fi\n" +
                "while [ $# -gt 0 ]; do case \"$1\" in --analyses) out=\"$2\";; esac; shift; done\n" +
                "cat <<'JSONL' > \"$out\"\n" +
                "{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"index\":0,\"word\":\"kaonan\",\"elapsedMs\":0,\"capped\":false,\"timedOut\":false,\"invalidShape\":false,\"analyses\":[{\"morphs\":[{\"form\":\"573d0f58-2271-409c-ba66-dac1d356373a\",\"msa\":\"568c4482-a8ab-46c5-8434-beadf5fcd625\",\"inflType\":null,\"guessedString\":null}],\"morphSpans\":{\"morphemes\":[{\"item\":0,\"reason\":null,\"rule\":null,\"spans\":[{\"offsets\":[0,6],\"segments\":[0,6],\"text\":\"kaonan\"}]}],\"segmentCount\":6,\"surface\":\"kaonan\",\"unattributed\":[]}}],\"unavailable\":[]}\n" +
                "{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"index\":1,\"word\":\"kaon\",\"elapsedMs\":0,\"capped\":false,\"timedOut\":false,\"invalidShape\":false,\"analyses\":[{\"morphs\":[{\"form\":\"573d0f58-2271-409c-ba66-dac1d356373a\",\"msa\":\"568c4482-a8ab-46c5-8434-beadf5fcd625\",\"inflType\":null,\"guessedString\":null}],\"morphSpans\":{\"morphemes\":[{\"item\":0,\"reason\":null,\"rule\":null,\"spans\":[{\"offsets\":[0,4],\"segments\":[0,4],\"text\":\"kaon\"}]}],\"segmentCount\":4,\"surface\":\"kaon\",\"unattributed\":[]}}],\"unavailable\":[]}\n" +
                "JSONL\n");
            if (!HostPlatform.IsWindows) File.SetUnixFileMode(parser, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var cacheRoot = Path.Combine(root, "cache");
            var builder = new PanGlossIndexBuilder(parser, new ParseLimitsUsed(ParserWorkLimit.Default, 180_000, "test"));
            JsonObject Query()
            {
                var request = new SubjectQueryRequest(fixture.Project.FullFwDataPath, "words", At: "baseline",
                    Select: "form,parse.state,readings", In: "file:" + words);
                var outcome = WordsSubject.Run(request, null, TestActors.Person, default,
                    forms => CorpusQueryCommand.Forms(forms, TestActors.Person, null, default, builder, cacheRoot));
                Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
                return outcome.Value!;
            }

            var (_, firstCost) = await CommandCost.OfAsync(() => Task.FromResult(Query()), () => [root]);
            static Dictionary<string, string> SnapshotBytes(string dir) =>
                Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                    .OrderBy(path => path, StringComparer.Ordinal)
                    .ToDictionary(path => Path.GetRelativePath(dir, path),
                        path => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))));
            var beforeSecond = SnapshotBytes(root);
            var (_, secondCost) = await CommandCost.OfAsync(() => Task.FromResult(Query()), () => [root]);
            var afterSecond = SnapshotBytes(root);

            output.WriteLine($"first:  projectLoads={firstCost.ProjectLoads} grammarExports={firstCost.GrammarExports} keptBytes={firstCost.KeptBytes} parserProcesses={firstCost.ParserProcesses}");
            output.WriteLine($"second: projectLoads={secondCost.ProjectLoads} grammarExports={secondCost.GrammarExports} keptBytes={secondCost.KeptBytes} parserProcesses={secondCost.ParserProcesses}");
            Assert.True(firstCost.ParserProcesses > 0, "expected the first query to start a parser process");
            Assert.Equal(0, secondCost.ParserProcesses);
            Assert.Equal(0, secondCost.GrammarExports);
            // Cache hits may refresh LRU timestamps, never add or rewrite bytes.
            Assert.Equal(beforeSecond, afterSecond);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
