using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Store;

/// <summary>A measurement kept as a delta reads back as the full copy of it would.</summary>
public sealed class AssessmentDeltaParityTests : IDisposable
{
    private const string Token = "{\"baseline\":true}";
    private readonly string _root = MachineScope.UniqueScratch("motif-delta-parity-");
    private readonly MotifDatabase _database;
    private readonly AssessmentRepository _repository;

    public AssessmentDeltaParityTests()
    {
        Directory.CreateDirectory(_root);
        _database = MotifDatabase.OpenOwned(Path.Combine(_root, "p.motif.db"),
            new ProjectLocator(Path.Combine(_root, "p.fwdata"), "p"), MotifSchema.CurrentSchema, new Version(1, 0));
        _repository = new AssessmentRepository(_database);
    }

    public void Dispose()
    {
        _database.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    // Two spellings are a word and its lowercase second pass.
    private static readonly string[] BaseForms = [.. Enumerable.Range(0, 40).Select(i => $"w{i:D2}"), "W41", "w41"];

    private static AssessedWord Base(string form, int i)
    {
        var word = ProposalCompareExports.SyntheticWord(form, parsed: true, work: 100 + i, lowercaseOf: form == "w41" ? "W41" : null) with
        {
            ElapsedMs = 10 + i,
            Attempts = 1,
            OccurrenceCount = 3,
            MissedApprovedCount = 1,
            ReadingGrades = ["no-opinion"],
            MissedApproved = [new ParserReading([])],
            AnalysisComparison = new([], [], []),
        };
        return form == "w09" ? word with { Morphology = null, Attempts = 4 } : word;
    }

    private static AssessedWord Stopped(string form, string outcome, int? elapsedMs) =>
        ProposalCompareExports.SyntheticWord(form, parsed: false, work: 9, stopped: true) with { Outcome = outcome, ElapsedMs = elapsedMs };

    // Every time differs, a Trial row has no enrichment, and over a quarter of the rows change.
    private static AssessedWord[] Measured() => BaseForms.Where(form => form != "w07").Append("w99")
        .Select((form, i) => form switch
        {
            "w03" or "w41" => ProposalCompareExports.SyntheticWord(form, parsed: false, work: 7,
                lowercaseOf: form == "w41" ? "W41" : null) with { ElapsedMs = 1 },
            "w04" => Stopped(form, "capped", 800),
            "w05" => Stopped(form, "timed-out", null),
            "w06" => Stopped(form, "memory-capped", 900),
            _ => Base(form, i) with
            {
                ElapsedMs = 500 + i, ProjectStanding = i % 3 == 0 ? "changed" : null, OccurrenceCount = null, MissedApprovedCount = null, ReadingGrades = null,
                MissedApproved = null, AnalysisComparison = null,
            },
        })
        // The word's evidence records its own time and batch row.
        .Select((word, i) => word.Morphology is null ? word
            : word with { Morphology = word.Morphology with { ElapsedMs = 700 + i, Index = 900 + i } })
        .Select(word => word.Word switch
        {
            "w08" => word with { Attempts = 5, Morphology = word.Morphology! with { Attempts = 5 } },
            "w09" => word with { Attempts = null },
            _ => word,
        })
        .Reverse().ToArray();

    private void Record(string id, string? baseId, AssessedWord[] words, CanonicalId? proposal, string savedUtc,
        bool fullWhenMostlyChanged = false) =>
        _repository.Record(Pending(id, baseId, words, proposal, savedUtc)
            with { FullWhenMostlyChanged = fullWhenMostlyChanged });

    private NewAssessmentRecord Pending(string id, string? baseId, AssessedWord[] words, CanonicalId? proposal, string savedUtc)
    {
        var forms = words.Select(word => word.Word).ToArray();
        var selection = Selection.Create("all", forms);
        var scope = ScopeCodec.Write(new StoredScope.Trial(
            "all", forms, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        var invocation = new BatchInvocationEvidence("inv/" + id, "source.fwdata", "sha256:source", "sha256:parser",
            "words.txt", "sha256:words", "rows.tsv", "sha256:rows", "stderr.txt", "sha256:stderr", 500, 5000, 1);
        return ProposalCompareExports.NewTestAssessment(id, baseId, Token, scope, selection, invocation, words,
            savedUtc, proposalId: proposal, intentDigest: proposal is null ? null : "sha256:intent");
    }

    private string Read(string id)
    {
        var record = _repository.Get(id);
        var reuse = _repository.ReadWordReuseFacts(id)!;
        var budget = new List<object>();
        _repository.ForEachBaselineBudget([record.Kind], _ => true, (header, row) =>
        {
            if (header.AssessmentId == id) budget.Add(row);
        });
        return JsonSerializer.Serialize(new
        {
            record.Words,
            record.ScopeJson,
            record.ScopeDigest,
            ((AssessmentSubject.Words)record.Subject).Selection,
            Totals = _repository.ReadNewestParserTotals(record.Kind).ToString(),
            Work = _repository.ReadWordWorkByPartition([(null, [id])]).OrderBy(item => item.Key.Word, StringComparer.Ordinal)
                .Select(item => new { item.Key.Word, item.Value.IsIncomplete, item.Value.ParserWork }),
            Incomplete = _repository.ReadIncompleteWords(id),
            reuse.Count,
            reuse.AnyIncomplete,
            Complete = reuse.CompleteWords?.Order(StringComparer.Ordinal),
            TimedOut = _repository.HasTimedOutWord(id),
            Budget = budget,
            Subset = _repository.GetForCorrectness(id, new HashSet<string>(["w03", "w05", "w10", "w41", "w99"])).Words!
                .OrderBy(word => word.Word, StringComparer.Ordinal),
        }, new JsonSerializerOptions { IncludeFields = true });
    }

    private void SaveProposal(CanonicalId id)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($id, 'sha256:intent', 'proposed');";
        command.Parameters.AddWithValue("$id", id.Value);
        command.ExecuteNonQuery();
    }

    [Fact]
    public void ATrialAfterSideKeptAsADeltaReadsAsTheFullCopyWouldInEveryField()
    {
        Record("base", null, BaseForms.Select(Base).ToArray(), null, "2026-01-01T00:00:00Z");
        var proposal = CanonicalId.Mint("proposal/");
        SaveProposal(proposal);
        Record("full", null, Measured(), proposal, "2026-01-02T00:00:00Z");
        var full = Read("full");
        Record("delta", "base", Measured(), proposal, "2026-01-03T00:00:00Z");

        Assert.Equal("base", _repository.Get("delta").BaseAssessmentId);
        Assert.Equal(full, Read("delta"));
        _repository.PromoteToCurrent("delta");
        Assert.Null(_repository.Get("delta").BaseAssessmentId);
        Assert.Equal(full, Read("delta"));
    }

    [Fact]
    public void ABaseStoredWithItsEvidenceTimeReadsAsOneStoredNow()
    {
        Record("base", null, BaseForms.Select(Base).ToArray(), null, "2026-01-01T00:00:00Z");
        HoldAnEvidenceTime("base", "w10");
        var proposal = CanonicalId.Mint("proposal/");
        SaveProposal(proposal);
        Record("delta", "base", BaseForms.Select(Base).ToArray(), proposal, "2026-01-02T00:00:00Z");

        foreach (var id in new[] { "base", "delta" })
        {
            var evidence = _repository.Get(id).Words!.Single(word => word.Word == "w10").Morphology!;
            Assert.Equal((0, 0), (evidence.ElapsedMs, evidence.Index));
        }
    }

    // Rewrites one payload as a store written before evidence times were zeroed holds it.
    private void HoldAnEvidenceTime(string assessmentId, string form)
    {
        using var connection = _database.OpenConnection();
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT p.Hash, p.Payload FROM AssessedWords w JOIN AssessmentWordPayloads p " +
            "ON p.Hash = w.MorphologyJson WHERE w.AssessmentId = $id AND w.Word = $word;";
        read.Parameters.AddWithValue("$id", assessmentId);
        read.Parameters.AddWithValue("$word", form);
        byte[] hash, payload;
        using (var reader = read.ExecuteReader())
        {
            Assert.True(reader.Read());
            (hash, payload) = ((byte[])reader.GetValue(0), (byte[])reader.GetValue(1));
        }
        using var source = new BrotliStream(new MemoryStream(payload), CompressionMode.Decompress);
        var evidence = JsonSerializer.Deserialize<ParseWordEvidence>(source, ParseMorphEvidence.StoredJsonOptions)!;
        using var output = new MemoryStream();
        using (var compressed = new BrotliStream(output, CompressionLevel.Optimal, leaveOpen: true))
            JsonSerializer.Serialize(compressed, evidence with { ElapsedMs = 4321, Index = 77 }, ParseMorphEvidence.StoredJsonOptions);
        using var write = connection.CreateCommand();
        write.CommandText = "UPDATE AssessmentWordPayloads SET Payload = $payload WHERE Hash = $hash;";
        write.Parameters.AddWithValue("$payload", output.ToArray());
        write.Parameters.AddWithValue("$hash", hash);
        Assert.Equal(1, write.ExecuteNonQuery());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void ABeforeSideKeptAsADeltaReadsAsTheFullCopyWouldInEveryField(int changedEvery)
    {
        Record("base", null, BaseForms.Select(Base).ToArray(), null, "2026-01-01T00:00:00Z");
        var rows = BaseForms.Where(form => form != "w07").Append("w99").Select((form, i) => Base(form, i) with
        {
            ElapsedMs = 500 + i,
            ProjectStanding = changedEvery == 4 && i % 8 == 0 ? "changed" : null,
            ReadingGrades = i % 11 == 0 ? ["candidate"] : ["no-opinion"],
        }).ToArray();
        Record("full", null, rows, null, "2026-01-02T00:00:00Z");
        var full = Read("full");
        Record("delta", "base", rows, null, "2026-01-03T00:00:00Z", fullWhenMostlyChanged: true);

        Assert.Equal("base", _repository.Get("delta").BaseAssessmentId);
        Assert.Equal(full, Read("delta"));
    }

    [Fact]
    public void AMeasurementMostlyUnlikeItsBaseIsStoredInFull()
    {
        Record("base", null, BaseForms.Select(Base).ToArray(), null, "2026-01-01T00:00:00Z");
        var changed = BaseForms.Select(form => ProposalCompareExports.SyntheticWord(form, parsed: false, work: 1)).ToArray();
        Record("next", "base", changed, null, "2026-01-02T00:00:00Z", fullWhenMostlyChanged: true);

        Assert.Null(_repository.Get("next").BaseAssessmentId);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("damaged")]
    public void ABaseThatCannotBeReadGivesAFullCopy(string fault)
    {
        var words = BaseForms.Select(Base).ToArray();
        Record("base", null, words, null, "2026-01-01T00:00:00Z");
        if (fault == "damaged") Damage("base", "w10");

        Record("next", fault == "missing" ? "gone" : "base",
            [.. words.Select(word => word.Word == "w10" ? Base("w11", 11) with { Word = "w10" } : word)],
            null, "2026-01-02T00:00:00Z");

        Assert.Null(_repository.Get("next").BaseAssessmentId);
        Assert.Equal(words.Length, _repository.Get("next").Words!.Count);
    }

    [Fact]
    public void ABaseThatChangedAfterItWasComparedGivesAFullCopy()
    {
        var words = BaseForms.Select(Base).ToArray();
        Record("root", null, words, null, "2026-01-01T00:00:00Z");
        Record("base", "root", words, null, "2026-01-02T00:00:00Z");
        var pending = Pending("next", "base", words, null, "2026-01-03T00:00:00Z");
        var plans = _repository.PlanDeltas([pending]);
        _repository.PromoteToCurrent("base");
        Execute("UPDATE Assessments SET BaseAssessmentId = NULL, WorkDeltaPayload = NULL WHERE AssessmentId = 'base';");

        using (var connection = _database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            AssessmentRepository.InsertRecords(connection, transaction, [pending], plans);
            transaction.Commit();
        }

        Assert.Null(_repository.Get("next").BaseAssessmentId);
    }

    [Fact]
    public void TheDeltaBaseIsTheFullCopyBehindTheNewestMeasurementOfTheSameWords()
    {
        var kind = AssessmentKinds.Coverage;
        Assert.Null(_repository.FindDeltaBase(kind, BaseForms));
        Record("base", null, BaseForms.Select(Base).ToArray(), null, "2026-01-01T00:00:00Z");
        Record("delta", "base", BaseForms.Select(Base).ToArray(), null, "2026-01-02T00:00:00Z");
        Record("other", null, BaseForms.Take(3).Select(Base).ToArray(), null, "2026-01-03T00:00:00Z");

        Assert.Equal("base", _repository.FindDeltaBase(kind, BaseForms));
    }

    [Fact]
    public void PruningKeepsTheBaseOfAKeptDeltaAndTheDeltaReadsTheSame()
    {
        Record("base", null, BaseForms.Select(Base).ToArray(), null, "2026-01-01T00:00:00Z");
        Record("delta", "base", BaseForms.Select(Base).ToArray(), null, "2026-01-02T00:00:00Z");
        var before = Read("delta");

        using (var lease = ProjectParseLease.TryAcquire(_database)!)
        using (var connection = _database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            AssessmentRetention.SweepStandalone(connection, transaction, lease,
                AssessmentRetention.StandaloneRetainedPerKind, []);
            transaction.Commit();
        }

        Assert.Equal(before, Read("delta"));
        Assert.NotNull(_repository.GetHeader("base"));
    }

    private void Execute(string sql)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    // Leaves one of the word's payloads undecodable.
    private void Damage(string assessmentId, string form) => Execute(
        "UPDATE AssessmentWordPayloads SET Payload = x'00FF00' WHERE Hash = (SELECT MorphologyJson FROM AssessedWords " +
        $"WHERE AssessmentId = '{assessmentId}' AND Word = '{form}');");
}
