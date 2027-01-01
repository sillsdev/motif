using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Contract tests for <see cref="WordReadingStore"/>: span-bearing cache integrity, partial-file rejection,
/// source-adapter priority (<c>AppliedTrialAssessmentSource</c> over <c>SavedAssessmentSource</c>), and
/// mixed hydration across consecutive queries without poisoning <c>*.v11.gz</c>.
/// </summary>
[Collection("Environment")]
public sealed class WordReadingStoreTests : IDisposable
{
    private const string FormA = "00000000-0000-0000-0000-0000000000a1";
    private const string MsaA = "00000000-0000-0000-0000-0000000000b1";
    private const string FormB = "00000000-0000-0000-0000-0000000000a2";
    private const string MsaB = "00000000-0000-0000-0000-0000000000b2";
    private const string GrammarDigest = "sha256:1111111111111111111111111111111111111111111111111111111111111111";
    private const string ParserDigest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private readonly string _root = MachineScope.Scratch("SIL.Motif.WordReadingStoreTests", Guid.NewGuid().ToString("N"));
    private string CacheRoot => Path.Combine(_root, "cache");

    public WordReadingStoreTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class FakeBuilder : IRealizesIndexBuilder
    {
        public int Builds { get; private set; }
        public List<IReadOnlyList<string>> Batches { get; } = [];
        public string Digest { get; init; } = GrammarDigest;
        public string EffectiveParserKey { get; init; } = ParserDigest;
        public ParseLimitsUsed? BuilderLimits { get; init; } = new(ParserWorkLimit.Default, 5_000, "test");
        public string Identity => "sha256:" + EffectiveParserKey[(EffectiveParserKey.IndexOf(':') + 1)..];

        public PreparedGrammar Prepare(string grammarPath, string cacheRoot, CancellationToken cancellationToken) =>
            new(Digest, grammarPath, null);

        public string? ParserKeyFor(string grammarPath) => EffectiveParserKey;

        public ParseLimitsUsed? Limits => BuilderLimits;

        public long? TimeNetMs => BuilderLimits?.TimeoutMs;

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            Builds++;
            Batches.Add([.. words]);
            var path = Path.Combine(Directory.CreateTempSubdirectory("wrs-fake-batch").FullName, "analyses.jsonl");
            var lines = words.Select((word, index) => new JsonObject
            {
                ["schema"] = "pangloss.parse-analysis",
                ["schemaVersion"] = 1,
                ["index"] = index,
                ["word"] = word,
                ["elapsedMs"] = 1,
                ["capped"] = false,
                ["timedOut"] = false,
                ["invalidShape"] = false,
                ["unavailable"] = new JsonArray(),
                ["analyses"] = new JsonArray(new JsonObject
                {
                    ["morphs"] = new JsonArray(new JsonObject
                    {
                        ["form"] = FormA,
                        ["msa"] = MsaA,
                        ["inflType"] = null,
                        ["guessedString"] = null,
                    }),
                    ["morphSpans"] = new JsonObject
                    {
                        ["surface"] = word,
                        ["segmentCount"] = word.Length,
                        ["unattributed"] = new JsonArray(),
                        ["morphemes"] = new JsonArray(new JsonObject
                        {
                            ["item"] = 0,
                            ["reason"] = null,
                            ["rule"] = null,
                            ["spans"] = new JsonArray(new JsonObject
                            {
                                ["offsets"] = new JsonArray(0, word.Length),
                                ["segments"] = new JsonArray(0, word.Length),
                                ["text"] = word,
                            }),
                        }),
                    },
                }),
            }.ToJsonString());
            File.WriteAllText(path, string.Join('\n', lines) + "\n");
            return path;
        }
    }

    [Fact]
    public void StoreSpanBearingRejectsAssessmentHydratedRows()
    {
        var rows = new Dictionary<string, IndexedWord>(StringComparer.Ordinal)
        {
            ["alpha"] = new(IndexedStatus.Ok, []) { FromAssessment = true },
        };

        var error = Assert.Throws<InvalidOperationException>(() =>
            WordReadingStore.StoreSpanBearing(CacheRoot, GrammarDigest, ParserDigest, null, rows, _ => { }));
        Assert.Contains("Assessment-hydrated", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(CacheRoot));
    }

    [Fact]
    public void StoreSpanBearingKeysFileStrictlyToStoredWordSet()
    {
        var rows = new Dictionary<string, IndexedWord>(StringComparer.Ordinal)
        {
            ["alpha"] = new(IndexedStatus.Ok, []),
        };

        var (stored, path) = WordReadingStore.StoreSpanBearing(CacheRoot, GrammarDigest, ParserDigest, null, rows, _ => { });

        Assert.True(stored);
        var expectedPath = Path.Combine(CacheRoot, WordReadingStore.KeyFor(GrammarDigest, ["alpha"], ParserDigest, null));
        Assert.Equal(expectedPath, path);
        Assert.True(File.Exists(expectedPath));
    }

    [Fact]
    public void TryLoadAndTryPeekRejectPartialFilesWithoutDeletingThem()
    {
        var grammar = Path.Combine(_root, "g.fwdata");
        File.WriteAllText(grammar, "grammar");
        var builder = new FakeBuilder();
        Directory.CreateDirectory(CacheRoot);

        // Write a partial index (only "alpha") at the path for ["alpha", "beta"].
        var partialPath = Path.Combine(CacheRoot, WordReadingStore.KeyFor(GrammarDigest, ["alpha", "beta"], builder.Identity, null));
        var partial = new RealizesParseIndex(new Dictionary<string, IndexedWord>(StringComparer.Ordinal)
        {
            ["alpha"] = new(IndexedStatus.Ok, []),
        });
        using (var stream = File.Create(partialPath)) partial.Write(stream);

        Assert.Null(WordReadingStore.TryLoad(CacheRoot, grammar, ["alpha", "beta"], builder, default));
        Assert.Null(WordReadingStore.TryPeek(CacheRoot, grammar, ["alpha", "beta"], builder, default));
        Assert.True(File.Exists(partialPath));
    }

    [Fact]
    public void AppliedTrialSourceIsPrioritizedOverNewerStandaloneAssessmentWithoutDoubleScan()
    {
        using var fixture = new OverviewMeasuresFixture(_root, new Dictionary<string, int> { ["seed"] = 1 }, setDefaultSelection: false);
        var grammar = Path.Combine(_root, "g.fwdata");
        File.WriteAllText(grammar, "grammar");
        var builder = new FakeBuilder();

        using (var database = ProjectMotifDatabase.Open(fixture.FwDataPath))
        {
            var proposalId = CanonicalId.Mint().Value;
            using (var connection = database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "INSERT INTO Proposals (ProposalId, Status) VALUES ($id, 'applied');";
                command.Parameters.AddWithValue("$id", proposalId);
                command.ExecuteNonQuery();
            }

            var assessments = new AssessmentRepository(database);
            var appliedId = SaveAssessment(fixture, assessments, proposalId, "2026-12-01T00:00:00Z", ["alpha"], FormA, MsaA);
            SaveAssessment(fixture, assessments, null, "2026-12-02T00:00:00Z", ["alpha", "beta"], FormB, MsaB);
            assessments.PromoteToCurrent(appliedId);
            new BeforeAssessmentBindingRepository(database).BindAll([appliedId], fixture.Token.SemanticIdentity);
        }

        var result = WordReadingStore.Resolve(
            CacheRoot, grammar, ["alpha", "beta"], builder,
            new ReadingRequirements(RequiresSpans: false, IncludeTransient: false),
            new ReadingBuildPolicy(ProjectPath: fixture.FwDataPath),
            _ => { }, CancellationToken.None);

        Assert.False(result.Built);
        Assert.Equal(0, builder.Builds);
        Assert.Equal(2, result.FromAssessment);
        Assert.Equal(1, result.FromAppliedTrial);
        Assert.Equal(2, result.Borrowed);
        Assert.Equal(FormA, Assert.Single(result.Index.Get("alpha")!.Analyses).Morphs[0].Form);
        Assert.Equal(FormB, Assert.Single(result.Index.Get("beta")!.Analyses).Morphs[0].Form);
        Assert.True(result.Index.Get("alpha")!.FromAssessment);
        Assert.True(result.Index.Get("beta")!.FromAssessment);

        // Span-requiring queries must ignore assessment sources and build span-bearing rows.
        var spanResult = WordReadingStore.Resolve(
            CacheRoot, grammar, ["alpha", "beta"], builder,
            new ReadingRequirements(RequiresSpans: true, IncludeTransient: false),
            new ReadingBuildPolicy(ProjectPath: fixture.FwDataPath),
            _ => { }, CancellationToken.None);

        Assert.True(spanResult.Built);
        Assert.Equal(1, builder.Builds);
        Assert.Equal(0, spanResult.FromAssessment);
        Assert.Equal(0, spanResult.FromAppliedTrial);
        Assert.False(spanResult.Index.Get("alpha")!.FromAssessment);
    }

    [Fact]
    public void MixedHydrationAcrossConsecutiveQueriesNeverPoisonsSpanBearingCache()
    {
        using var fixture = new OverviewMeasuresFixture(_root, new Dictionary<string, int> { ["seed"] = 1 }, setDefaultSelection: false);
        var grammar = Path.Combine(_root, "g.fwdata");
        File.WriteAllText(grammar, "grammar");
        var builder = new FakeBuilder();

        using (var database = ProjectMotifDatabase.Open(fixture.FwDataPath))
        {
            var assessments = new AssessmentRepository(database);
            SaveAssessment(fixture, assessments, null, "2026-12-01T00:00:00Z", ["alpha"], FormB, MsaB);
        }

        // Hydrate "alpha", build "beta"; persist only "beta" under its own key.
        var first = WordReadingStore.Resolve(
            CacheRoot, grammar, ["alpha", "beta"], builder,
            new ReadingRequirements(RequiresSpans: false),
            new ReadingBuildPolicy(ProjectPath: fixture.FwDataPath),
            _ => { }, CancellationToken.None);

        Assert.True(first.Built);
        Assert.Equal(["beta"], Assert.Single(builder.Batches));
        Assert.Equal(1, first.FromAssessment);

        var combinedPath = Path.Combine(CacheRoot, WordReadingStore.KeyFor(GrammarDigest, ["alpha", "beta"], builder.Identity, null));
        var betaOnlyPath = Path.Combine(CacheRoot, WordReadingStore.KeyFor(GrammarDigest, ["beta"], builder.Identity, null));
        Assert.False(File.Exists(combinedPath));
        Assert.True(File.Exists(betaOnlyPath));

        // Second query requiring spans must still parse "alpha" and reuse "beta".
        var second = WordReadingStore.Resolve(
            CacheRoot, grammar, ["alpha", "beta"], builder,
            new ReadingRequirements(RequiresSpans: true),
            new ReadingBuildPolicy(ProjectPath: fixture.FwDataPath),
            _ => { }, CancellationToken.None);

        Assert.True(second.Built);
        Assert.Equal(["alpha"], builder.Batches[1]);
        Assert.Equal(0, second.FromAssessment);
        Assert.Equal(1, second.Borrowed);
    }

    [Fact]
    public void TransientAppliedTrialReadingIsUpgradedBySettledStandaloneAssessmentUnderNoParse()
    {
        using var fixture = new OverviewMeasuresFixture(_root, new Dictionary<string, int> { ["seed"] = 1 }, setDefaultSelection: false);
        var grammar = Path.Combine(_root, "g.fwdata");
        File.WriteAllText(grammar, "grammar");
        var builder = new FakeBuilder();

        using (var database = ProjectMotifDatabase.Open(fixture.FwDataPath))
        {
            var proposalId = CanonicalId.Mint().Value;
            using (var connection = database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "INSERT INTO Proposals (ProposalId, Status) VALUES ($id, 'applied');";
                command.Parameters.AddWithValue("$id", proposalId);
                command.ExecuteNonQuery();
            }

            var assessments = new AssessmentRepository(database);
            var appliedId = SaveAssessment(fixture, assessments, proposalId, "2026-12-01T00:00:00Z", ["alpha"], FormA, MsaA, timedOut: true);
            SaveAssessment(fixture, assessments, null, "2026-12-02T00:00:00Z", ["alpha"], FormB, MsaB);
            assessments.PromoteToCurrent(appliedId);
        }

        var result = WordReadingStore.Resolve(
            CacheRoot, grammar, ["alpha"], builder,
            new ReadingRequirements(RequiresSpans: false, IncludeTransient: true),
            new ReadingBuildPolicy(ProjectPath: fixture.FwDataPath, ForNoParse: true),
            _ => { }, CancellationToken.None);

        Assert.False(result.Built);
        Assert.Equal(0, builder.Builds);
        Assert.Equal(1, result.FromAssessment);
        Assert.Equal(0, result.FromAppliedTrial);
        var alpha = result.Index.Get("alpha")!;
        Assert.Equal(IndexedStatus.Ok, alpha.Status);
        Assert.False(alpha.IsTransient);
        Assert.Equal(FormB, Assert.Single(alpha.Analyses).Morphs[0].Form);
    }

    private static string SaveAssessment(
        OverviewMeasuresFixture fixture,
        AssessmentRepository assessments,
        string? proposalId,
        string savedUtc,
        IReadOnlyList<string> words,
        string form,
        string msa,
        bool timedOut = false)
    {
        var assessmentId = "assess-" + Guid.NewGuid().ToString("N")[..12];
        var scope = ScopeCodec.Write(new StoredScope.Trial("words", words, [AssessmentKind.Coverage], null, ParserWorkLimit.Default));
        var evidence = new BatchInvocationEvidence(
            assessmentId, null, "sha256:src", ParserDigest, null, "sha256:words", null,
            "sha256:tsv", null, "sha256:err", null, ParserWorkLimit.Default, 1)
        {
            GrammarDigest = GrammarDigest,
            GrammarDigestSemantics = PanGlossInterfaceVersions.GrammarDigestSemantics,
        };
        var assessedWords = words.Select(w =>
        {
            var outcome = (timedOut ? WordOutcome.TimedOut : WordOutcome.Analysed).ToStoredOutcome();
            var morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, w, 0, false, timedOut, false,
                [new ParseAnalysis([new ParseMorph(form, msa, null, null)])], [])
            {
                SchemaVersion = ParseMorphEvidence.SchemaVersion,
            };
            return new AssessedWord(w, outcome, [], timedOut ? 5_000 : 5)
            {
                ParserWork = 10,
                Morphology = morphology,
                IsIncomplete = ParseEnding.Of(outcome, morphology).Stopped,
            };
        }).ToArray();
        assessments.Record(new NewAssessmentRecord(
            assessmentId, proposalId is null ? null : CanonicalId.Parse(proposalId), null, "pangloss",
            AssessmentKinds.Coverage, scope, "sha256:scope",
            new AssessmentSubject.Words(Selection.Create("run", words), "whitespace", "1"),
            JsonSerializer.Serialize(fixture.Token, MotifJson.CreateOptions()),
            "sha256:out", "sha256:sem", "sha256:gram", "fp", "pipe", 0,
            new AssessmentRecordMaterial.Words(assessedWords, evidence), savedUtc));
        return assessmentId;
    }
}
