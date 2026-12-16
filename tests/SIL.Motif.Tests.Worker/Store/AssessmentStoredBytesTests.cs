using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Store;

public sealed class AssessmentStoredBytesTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-stored-bytes-" + Guid.NewGuid().ToString("N"));

    // Taken from the positional writer (c1d7703931), so a typed row that stores one byte differently fails here.
    private const string GoldenLargeDigest = "7A5A1E5E6191D8182729836FF4D96B124584CB92A7C241C6DC3B880CF4109852";

    private const string GoldenDigest = "472E7080A9B8FD538FDE701711233C0E38DBBD5232655447BE296B48EAF75D69";

    [Fact]
    public void RecordedWordRowsAreTheBytesThePositionalWriterStored()
    {
        Directory.CreateDirectory(_root);
        var project = new ProjectLocator(Path.Combine(_root, "p.fwdata"), "p");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "p.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new AssessmentRepository(database);
        var words = Enumerable.Range(0, 7).Select(Word).ToArray();
        repository.Record(NewRecord("first", words));
        repository.Record(NewRecord("same-words", words));
        repository.Record(NewRecord("other", words.Reverse().Take(3).ToArray()));

        var digest = DigestOfStoredRows(database);
        output.WriteLine(digest);
        Assert.Equal(GoldenDigest, digest);
        var restored = repository.Get("first").Words!;
        Assert.Equal(words.Length, restored.Count);
        Assert.Equal("grade-3", restored[3].ReadingGrades![0]);
        Assert.Equal(3, restored[3].Attempts);
        Assert.Equal("word-3", restored[3].LowercaseOf);
        Assert.Equal(7, restored[3].ParserWork);
    }

    [Fact]
    public void ALargeAssessmentWithNullsStoresTheBytesThePositionalWriterStored()
    {
        Directory.CreateDirectory(_root);
        var project = new ProjectLocator(Path.Combine(_root, "large.fwdata"), "large");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "large.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new AssessmentRepository(database);
        // 230 words are two full batches of 100 and a remainder of 30; payloads repeat every 40 words.
        var words = Enumerable.Range(0, 230).Select(NullableWord).ToArray();
        repository.Record(NewRecord("large", words));
        repository.Record(NewRecord("large-same", words));

        var digest = DigestOfStoredRows(database);
        output.WriteLine(digest);
        Assert.Equal(GoldenLargeDigest, digest);
        Assert.Equal(230, repository.Get("large").Words!.Count);
    }

    // Each always-set column is null for some word, so the null path of every column is stored and read back.
    private static AssessedWord NullableWord(int index)
    {
        var fixture = SIL.Motif.Tests.TestFixtures.CorrectnessFixture.Word("w" + index % 40, index % 2 == 0);
        bool Null(int every) => index % every == 3;
        return new AssessedWord(fixture.Word, fixture.Outcome,
            index % 4 == 0 ? [] : [new ParsedAnalysis(Null(5) ? null : "cat-" + index, ["m-" + index], index, "sha256:" + index),
                new ParsedAnalysis("cat-b" + index, ["m-b" + index, "n"], 1, "sha256:b" + index)],
            Null(7) ? null : index * 10, Null(11) ? null : "raw-" + index)
        {
            Morphology = Null(13) ? null : fixture.Morphology, Correctness = Null(17) ? null : fixture.Correctness,
            ReadingGrades = Null(6) ? null : ["grade-" + index % 40],
            MissedApprovedCount = Null(8) ? null : index, MissedApproved = Null(9) ? null : [],
            AnalysisComparison = index % 3 == 0 ? new WordAnalysisComparison([], [], []) : null,
            ProjectStanding = Null(10) ? null : "standing", OccurrenceCount = Null(12) ? null : index,
            IsIncomplete = index % 2 == 1, Attempts = Null(14) ? null : index, ParserWork = Null(15) ? null : index + 4L,
            LowercaseOf = Null(16) ? null : "word-" + index,
        };
    }

    internal static AssessedWord Word(int index)
    {
        var fixture = SIL.Motif.Tests.TestFixtures.CorrectnessFixture.Word("w" + index, index % 2 == 0);
        return new AssessedWord(fixture.Word, fixture.Outcome,
            [new ParsedAnalysis(index % 3 == 0 ? null : "cat-" + index, ["m-" + index, "n"], index, "sha256:" + index)],
            index * 10, index % 2 == 0 ? "raw-" + index : null)
        {
            Morphology = fixture.Morphology, Correctness = fixture.Correctness,
            ReadingGrades = ["grade-" + index], MissedApprovedCount = index,
            MissedApproved = index % 2 == 0 ? [] : null,
            AnalysisComparison = index % 3 == 0 ? new WordAnalysisComparison([], [], []) : null,
            ProjectStanding = "standing", OccurrenceCount = index, IsIncomplete = index % 2 == 1, Attempts = index,
            ParserWork = index + 4, LowercaseOf = "word-" + index,
        };
    }

    internal static NewAssessmentRecord NewRecord(string id, IReadOnlyList<AssessedWord> words) => new(
        AssessmentId: id, ProposalId: null, ProposalIntentDigest: null, Assessor: "pangloss", Kind: "Correctness",
        ScopeJson: "{}", ScopeDigest: "sha256:scope", Subject: new AssessmentSubject.Words(
            Selection.Create("selection-1", ["bo"]), "whitespace", "1"),
        BaselineToken: "{}", OutcomeDigest: "o", SemanticDigest: "s", GrammarSourceSha256: "g",
        ModelFingerprint: "f", Pipeline: "p", DiagnosticCount: 0, Material: new AssessmentRecordMaterial.Words(words),
        SavedUtc: null);

    internal static string DigestOfStoredRows(MotifDatabase database)
    {
        using var connection = database.OpenConnection();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var table in new[] { "AssessmentWordPayloads", "AssessedWords", "ParsedAnalyses", "AssessmentWordSetBindings" })
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM {table} ORDER BY 1, 2;";
            using var reader = command.ExecuteReader();
            hash.AppendData(Encoding.UTF8.GetBytes(table));
            while (reader.Read())
                for (var column = 0; column < reader.FieldCount; column++)
                {
                    hash.AppendData(Encoding.UTF8.GetBytes(reader.GetName(column) + ":"));
                    hash.AppendData(reader.IsDBNull(column) ? [0xFF]
                        : reader.GetValue(column) is byte[] bytes ? bytes
                        : Encoding.UTF8.GetBytes(Convert.ToString(reader.GetValue(column), System.Globalization.CultureInfo.InvariantCulture)!));
                }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }
}
