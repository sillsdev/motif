using System.Reflection;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Commands.Commands;

/// <summary>
/// Structural guards ensuring <see cref="TraceReadingBuilder.Resummarize"/> preserves every producer-supplied
/// field on <see cref="WordTraceReading"/> and <see cref="StandaloneTraceProjection"/> consciously accounts for
/// every property on <see cref="WordTraceReading"/> and <see cref="WordTraceResponse"/>.
/// </summary>
public sealed class TraceProjectionCompletenessTests
{
    // Derived properties rebuilt by TraceReadingBuilder.Resummarize from the updated tree/attempts/analyses.
    private static readonly HashSet<string> RecomputedReadingProperties = new(StringComparer.Ordinal)
    {
        nameof(WordTraceReading.Root),
        nameof(WordTraceReading.Attempts),
        nameof(WordTraceReading.Analyses),
        nameof(WordTraceReading.StopGroups),
        nameof(WordTraceReading.ClosestAttempts),
        nameof(WordTraceReading.RulesOnBestPath),
        nameof(WordTraceReading.Refs),
        nameof(WordTraceReading.LogicalAnalyses),
    };

    // Reading properties intentionally reshaped or omitted by StandaloneTraceProjection.
    private static readonly Dictionary<string, string> NonMirroredReadingProperties = new(StringComparer.Ordinal)
    {
        [nameof(WordTraceReading.Root)] = "Flattened into bounded Nodes, NodeDetails, and NodesComplete.",
        [nameof(WordTraceReading.Attempts)] = "Filtered/projected into ClosestAttempts.",
        [nameof(WordTraceReading.LogicalAnalyses)] = "Compact index omitted; full Analyses are already projected.",
    };

    // Response properties intentionally excluded or flattened by StandaloneTraceProjection's privacy filter.
    private static readonly Dictionary<string, string> NonMirroredResponseProperties = new(StringComparer.Ordinal)
    {
        [nameof(WordTraceResponse.Reading)] = "Flattened onto top-level StandaloneTraceProjection properties.",
        [nameof(WordTraceResponse.HostCapture)] = "Flattened into Baseline, LexiconEntryCount, and WritingSystems.",
        [nameof(WordTraceResponse.DiagnosticJson)] = "Raw diagnostic blob excluded from standalone projection.",
        [nameof(WordTraceResponse.DiagnosticFormat)] = "Raw diagnostic format excluded from standalone projection.",
        [nameof(WordTraceResponse.TraceProfile)] = "Raw diagnostic profile excluded from standalone projection.",
        [nameof(WordTraceResponse.Effort)] = "Performance counters excluded from standalone projection.",
        [nameof(WordTraceResponse.ParserWork)] = "Performance measurement excluded from standalone projection.",
        [nameof(WordTraceResponse.TotalParserWork)] = "Derived performance measurement excluded from standalone projection.",
        [nameof(WordTraceResponse.ParserElapsedMs)] = "Performance measurement excluded from standalone projection.",
        [nameof(WordTraceResponse.ElapsedMs)] = "Wall-clock elapsed measurement excluded from standalone projection.",
        [nameof(WordTraceResponse.StepCount)] = "Search size metric excluded from standalone projection.",
        [nameof(WordTraceResponse.WorkLimitUsed)] = "Runtime budget metadata excluded from standalone projection.",
        [nameof(WordTraceResponse.GrammarSource)] = "Internal source path excluded from standalone projection.",
        [nameof(WordTraceResponse.GrammarHashSemantics)] = "Internal digest rule excluded from standalone projection.",
        [nameof(WordTraceResponse.GrammarSourceAvailability)] = "Computed availability enum derived from excluded source metadata.",
        [nameof(WordTraceResponse.SearchCompletion)] = "Computed enum derived from InvalidShape, Complete, and SearchStatus.",
        [nameof(WordTraceResponse.ScriptSpelling)] = "Orthographic display helper not carried on StandaloneTraceProjection.",
    };

    [Fact]
    public void ResummarizePreservesEveryNonRecomputedPropertyOnWordTraceReading()
    {
        var originalRoot = new TraceStep("Root", "original", "in", "out", null, []) { StepId = "0" };
        var updatedRoot = new TraceStep("Root", "updated", "in2", "out2", null, []) { StepId = "0" };
        var noParseReasons = new[] { "sentinel-no-parse-reason" };
        var refusedGuesses = new[]
        {
            new RefusedListedStemGuess(
                "stem-sentinel",
                new MatchedListedStem("grammar", "entry-sentinel") { AllomorphId = "allo-sentinel" },
                0,
                "matched-listed-stem"),
        };
        var existing = new WordTraceReading("sentinel-word", originalRoot, [], [], [], [], [])
        {
            NoParseReasons = noParseReasons,
            RefusedListedStemGuesses = refusedGuesses,
        };

        var beforeByProperty = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in typeof(WordTraceReading).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            beforeByProperty[property.Name] = property.GetValue(existing);

        var rebuilt = TraceReadingBuilder.Resummarize(existing, updatedRoot, [], [], refs => refs);

        Assert.Equal("updated", rebuilt.Root.Source);
        foreach (var property in typeof(WordTraceReading).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (RecomputedReadingProperties.Contains(property.Name)) continue;
            var expected = beforeByProperty[property.Name];
            var actual = property.GetValue(rebuilt);
            Assert.True(
                Equals(expected, actual),
                $"WordTraceReading.{property.Name} was not preserved by TraceReadingBuilder.Resummarize.");
        }
    }

    [Fact]
    public void EveryWordTraceReadingAndResponsePropertyIsProjectedOrAllowlisted()
    {
        var projectedNames = typeof(StandaloneTraceProjection)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(property => property.Name)
            .ToHashSet(StringComparer.Ordinal);

        var missingReading = typeof(WordTraceReading)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(property => property.Name)
            .Where(name => !projectedNames.Contains(name) && !NonMirroredReadingProperties.ContainsKey(name))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.True(
            missingReading.Length == 0,
            "Unmapped WordTraceReading properties on StandaloneTraceProjection: " + string.Join(", ", missingReading));

        var missingResponse = typeof(WordTraceResponse)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(property => property.Name)
            .Where(name => !projectedNames.Contains(name) && !NonMirroredResponseProperties.ContainsKey(name))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.True(
            missingResponse.Length == 0,
            "Unmapped WordTraceResponse properties on StandaloneTraceProjection: " + string.Join(", ", missingResponse));

        // Guard against stale allowlist entries when properties are renamed or removed.
        var readingNames = typeof(WordTraceReading)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(property => property.Name)
            .ToHashSet(StringComparer.Ordinal);
        var responseNames = typeof(WordTraceResponse)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(property => property.Name)
            .ToHashSet(StringComparer.Ordinal);
        Assert.All(NonMirroredReadingProperties.Keys, name => Assert.Contains(name, readingNames));
        Assert.All(NonMirroredResponseProperties.Keys, name => Assert.Contains(name, responseNames));
    }

    [Fact]
    public void ToJsonNodeAndExplainOutputSharePrivacyFilterAndRefusedGuesses()
    {
        var root = new TraceStep("Root", "src", "word", "word", null, []) { StepId = "0" };
        var reading = new WordTraceReading("word", root, [], [], [], [], [])
        {
            NoParseReasons = ["no root"],
            RefusedListedStemGuesses =
            [
                new RefusedListedStemGuess(
                    "stem",
                    new MatchedListedStem("grammar", "entry-1") { AllomorphId = "allo-1" },
                    0,
                    "matched-listed-stem"),
            ],
        };
        var token = new BaselineToken(
            "proj-id",
            "sha256:" + new string('a', 64),
            "v1",
            "2026-01-01T00:00:00Z",
            "sha256:" + new string('b', 64));
        var capture = new TraceHostCapture(
            "proj-id",
            "grammar-hash",
            "semantics",
            "bundle",
            DateTimeOffset.UnixEpoch,
            42,
            [])
        {
            Baseline = new TraceBaselineSource(token, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "desc"),
            LexiconEntryCount = 7,
        };
        var response = new WordTraceResponse("word", false, true, null, 3, "Root", 15, reading)
        {
            ParserWork = 123,
            ParserElapsedMs = 9.5,
            Effort = [new TraceEffort("lex", 1, 0, 0, 1, 0, 0, 1.0)],
            DiagnosticJson = "{\"raw\":true}",
            DiagnosticFormat = "pangloss.diagnostic/3",
            TraceProfile = "full",
            GrammarHash = "grammar-hash",
            GrammarHashSemantics = "semantics",
            GrammarSource = "/secret/path",
            HostCapture = capture,
        };

        JsonObject standalone = StandaloneTraceProjection.ToJsonNode(response);
        JsonObject explain = ExplainOutput.Document(response);

        foreach (var node in new[] { standalone, explain })
        {
            Assert.NotNull(node["refusedListedStemGuesses"]);
            Assert.False(node.ContainsKey("diagnosticJson"));
            Assert.False(node.ContainsKey("diagnosticFormat"));
            Assert.False(node.ContainsKey("effort"));
            Assert.False(node.ContainsKey("parserWork"));
            Assert.False(node.ContainsKey("parserElapsedMs"));
            Assert.False(node.ContainsKey("grammarSource"));
            Assert.False(node.ContainsKey("grammarHashSemantics"));
            Assert.False(node.ContainsKey("traceProfile"));
        }
        Assert.Equal("baseline", explain["tracedAgainst"]!.GetValue<string>());
    }
}
