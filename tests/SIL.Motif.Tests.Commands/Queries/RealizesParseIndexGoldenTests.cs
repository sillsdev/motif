using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using SIL.Motif.Commands.Queries;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>
/// What the parse index stores for fixed parser output. The cache is shared between Motif builds, so an entry written under one
/// <see cref="RealizesParseIndex.FileTag"/> must mean the same in every build; this golden holds the tag and the stored bytes, so a change to either alone fails.
/// </summary>
public sealed class RealizesParseIndexGoldenTests : IDisposable
{
    private const string Golden = "stored.golden.txt";
    private readonly string _folder = Directory.CreateTempSubdirectory("parse-index-golden").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private static string Resource(string name)
    {
        using var stream = typeof(RealizesParseIndexGoldenTests).Assembly.GetManifestResourceStream("ParseIndexGolden." + name)!;
        return new StreamReader(stream, Encoding.UTF8).ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static string Stored(RealizesParseIndex index)
    {
        using var packed = new MemoryStream();
        index.Write(packed);
        packed.Position = 0;
        using var zip = new GZipStream(packed, CompressionMode.Decompress);
        return new StreamReader(zip, Encoding.UTF8).ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private sealed class Scripted(params string[] recordings) : IRealizesIndexBuilder
    {
        public string Identity { get; } = "golden-build-00001".PadRight(16, '0')[..16];

        private int _builds;

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            var path = Path.Combine(Directory.CreateTempSubdirectory("golden-index").FullName, "analyses.jsonl");
            File.WriteAllText(path, recordings[Math.Min(_builds++, recordings.Length - 1)]);
            return path;
        }
    }

    [Fact]
    public void WhatTheIndexStoresForFixedParserOutputIsPinnedWithItsFileTag()
    {
        var raw = Resource("raw.jsonl");
        var retry = Resource("retry.jsonl");
        string[] words = [.. raw.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => System.Text.Json.JsonDocument.Parse(line).RootElement.GetProperty("word").GetString()!), "late"];

        var rawFile = Path.Combine(_folder, "raw.jsonl");
        File.WriteAllText(rawFile, raw);
        var fresh = Stored(RealizesParseIndex.FromBatch(rawFile, words));

        // The second load parses the timed-out word and the unanswered one again and merges the answers into the entry.
        var grammar = Path.Combine(_folder, "grammar.fwdata");
        File.WriteAllText(grammar, "grammar");
        var cache = Path.Combine(_folder, "cache");
        var builder = new Scripted(raw, retry);
        RealizesParseIndexCache.GetOrBuild(cache, grammar, words, builder, _ => { }, default);
        var merged = RealizesParseIndexCache.GetOrBuild(cache, grammar, words, builder, _ => { }, default);

        var actual = $"FileTag: {RealizesParseIndex.FileTag}\nHeader: {RealizesParseIndex.Header}\n--- FromBatch(raw.jsonl)\n{fresh}--- after a retry merge (retry.jsonl)\n{Stored(merged.Index)}";
        if (Environment.GetEnvironmentVariable("MOTIF_UPDATE_GOLDEN") == "1") File.WriteAllText(SourceGolden(), actual);
        Assert.True(Resource(Golden) == actual,
            "What the realizes parse index stores for fixed parser output changed, or its FileTag did. A change to ReadAnalysis, the Widen or Reparse merge or Write "
            + "alters what a cached entry means, so bump RealizesParseIndex.FileTag (and Header) in the same commit and refresh the golden with MOTIF_UPDATE_GOLDEN=1 "
            + "(then rebuild). A refreshed golden with no bump, or a bump with no refreshed golden, fails here too.");
    }

    private static string SourceGolden([CallerFilePath] string here = "") =>
        Path.Combine(Path.GetDirectoryName(here)!, "..", "Fixtures", "ParseIndexGolden", Golden);
}
