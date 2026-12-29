using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

[CollectionDefinition(StoredWordsMeasureCollection.Name, DisableParallelization = true)]
public sealed class StoredWordsMeasureCollection
{
    public const string Name = "stored-words-measure";
}

/// <summary>Measurement only: fails on purpose so that CI prints what it measured.</summary>
[Trait("MotifTestLevel", "Unit")]
[Collection(StoredWordsMeasureCollection.Name)]
public sealed class StoredWordsMemoryMeasureTests : IDisposable
{
    private readonly TestTempDirectory _temp = TestTempDirectory.Create("stored-words-measure");

    public void Dispose() => _temp.Dispose();

    private const int PerFile = 20_000;

    private static string Word(int i) => "nikuwa" + i.ToString("0000000");

    private static string Id(int kind, int i) => $"{kind:x8}-0000-4000-8000-{i:x12}";

    // Two analyses of three morphs, each from a pool of a few thousand, as a parsed word has.
    private static string Line(string word)
    {
        var seed = 0;
        foreach (var c in word) seed = seed * 31 + c;
        seed &= 0x3fffffff;
        var analyses = new JsonArray();
        for (var a = 0; a < 2; a++)
        {
            var morphs = new JsonArray();
            var spans = new JsonArray();
            var cuts = new[] { 0, 2, word.Length - 3, word.Length };
            for (var m = 0; m < 3; m++)
            {
                var pick = (seed / (m * 7 + 1) + a * 13) % (m == 1 ? 3000 : 40);
                morphs.Add(new JsonObject { ["form"] = Id(m + 1, pick), ["msa"] = Id(m + 11, pick), ["inflType"] = null, ["guessedString"] = null });
                spans.Add(new JsonObject
                {
                    ["item"] = m, ["reason"] = null, ["rule"] = null,
                    ["spans"] = new JsonArray(new JsonObject
                    {
                        ["segments"] = new JsonArray(cuts[m], cuts[m + 1]), ["offsets"] = new JsonArray(cuts[m], cuts[m + 1]),
                        ["text"] = word[cuts[m]..cuts[m + 1]],
                    }),
                });
            }
            analyses.Add(new JsonObject
            {
                ["morphs"] = morphs,
                ["morphSpans"] = new JsonObject { ["surface"] = word, ["segmentCount"] = word.Length, ["morphemes"] = spans, ["unattributed"] = new JsonArray() },
            });
        }
        return new JsonObject
        {
            ["schema"] = "pangloss.parse-analysis", ["schemaVersion"] = 1, ["index"] = 0, ["word"] = word, ["elapsedMs"] = 1,
            ["capped"] = false, ["timedOut"] = false, ["invalidShape"] = false, ["analyses"] = analyses, ["unavailable"] = new JsonArray(),
        }.ToJsonString();
    }

    private sealed class Recorded : IRealizesIndexBuilder
    {
        public int Parsed { get; private set; }
        public string Identity => "measure-build-000";
        public string Folder { get; init; } = "";
        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            Parsed += words.Count;
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(Folder, "batch-" + Guid.NewGuid().ToString("N"))).FullName, "analyses.jsonl");
            File.WriteAllLines(path, words.Select(Line));
            return path;
        }
    }

    private string Grammar()
    {
        var path = Path.Combine(_temp.FullName, "g.fwdata");
        if (!File.Exists(path)) File.WriteAllText(path, "grammar");
        return path;
    }

    private string Write(Recorded builder, int files, int perFile)
    {
        var root = Directory.CreateDirectory(Path.Combine(_temp.FullName, "cache" + files + "-" + perFile)).FullName;
        var digest = ((IRealizesIndexBuilder)builder).PeekDigest(Grammar(), root)!;
        // Parsed once and renamed for the other files, so writing 40 files stays quick.
        var first = Enumerable.Range(0, perFile).Select(Word).ToList();
        var batch = builder.Build(Grammar(), first, null, default);
        var template = RealizesParseIndex.FromBatch(batch, first);
        Directory.Delete(Path.GetDirectoryName(batch)!, true);
        for (var file = 0; file < files; file++)
        {
            var rows = new Dictionary<string, IndexedWord>(StringComparer.Ordinal);
            for (var i = 0; i < perFile; i++)
            {
                var word = Word(file * perFile + i);
                var held = template.Words[first[i]];
                rows[word] = new IndexedWord(held.Status, [.. held.Analyses.Select(analysis => analysis with { Surface = word })]);
            }
            using var stream = File.Create(Path.Combine(root, RealizesParseIndexCache.KeyFor(digest, rows.Keys, builder.Identity)));
            new RealizesParseIndex(rows).Write(stream);
        }
        return root;
    }

    private static long Status(string key) => long.Parse(File.ReadLines("/proc/self/status").First(line => line.StartsWith(key, StringComparison.Ordinal))
        .Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture);

    private static void Settle()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
    }

    // One new word, and the stored ones taken evenly from every file, so every file is read.
    private string Measure(string root, int files, int perFile)
    {
        var words = Enumerable.Range(0, files).SelectMany(file => Enumerable.Range(file * perFile, perFile / files).Select(Word))
            .Append("nikuwanewword").ToArray();
        var builder = new Recorded { Folder = _temp.FullName };
        var grammar = Grammar();
        var stored = Directory.GetFiles(root);
        var sizes = Directory.GetFiles(root, "*.gz").Select(file => new FileInfo(file).Length).ToList();
        Settle();
        var managedBefore = GC.GetTotalMemory(false);
        File.WriteAllText("/proc/self/clear_refs", "5");
        var before = Status("VmRSS");
        var clock = Stopwatch.StartNew();
        var answer = RealizesParseIndexCache.GetOrBuild(root, grammar, words, builder, _ => { }, default);
        var seconds = clock.Elapsed.TotalSeconds;
        var peak = Status("VmHWM");
        var managedAfter = GC.GetTotalMemory(false);
        Settle();
        var managedKept = GC.GetTotalMemory(false);
        Assert.Equal(words.Length, answer.Index.Words.Count);
        foreach (var added in Directory.GetFiles(root).Except(stored)) File.Delete(added);
        return string.Create(CultureInfo.InvariantCulture,
            $"MEASURE files={files} asked={words.Length} parsed={builder.Parsed} peakWorkingSetKB={peak} workingSetBeforeKB={before} growthKB={peak - before} " +
            $"managedBeforeKB={managedBefore / 1024} managedAfterKB={managedAfter / 1024} managedKeptKB={managedKept / 1024} seconds={seconds:F2} " +
            $"storedFiles={sizes.Count} storedBytes={sizes.Sum()} largestFileBytes={sizes.Max()}");
    }

    [Fact]
    public void Measure_memory_and_time_over_one_and_forty_stored_files()
    {
        var builder = new Recorded { Folder = _temp.FullName };
        var one = Write(builder, 1, PerFile);
        var forty = Write(builder, 40, PerFile);
        // Compiles what is measured, so the first figure is not the just-in-time compiler's.
        Measure(Write(builder, 2, 200), 2, 200);
        var report = new StringBuilder();
        foreach (var (root, files) in new[] { (one, 1), (forty, 40), (one, 1), (forty, 40) })
            report.AppendLine(Measure(root, files, PerFile));
        Assert.Fail($"serverGC={System.Runtime.GCSettings.IsServerGC}\n{report}");
    }
}
