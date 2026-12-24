using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

/// <summary>A Trial measures its Before side once per writing-system partition; a later partition's prune must not delete an earlier one's.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class TrialBeforePruneTests : IDisposable
{
    private readonly WalkthroughProject _project;
    private readonly string _parser;

    public TrialBeforePruneTests(PristineProjectFixture pristine)
    {
        _project = new WalkthroughProject(pristine);
        _parser = FakeParser.CopyRecordingInvocations(Path.Combine(_project.ManagedRoot, "parser"));
    }

    public void Dispose() => _project.Dispose();

    [Fact]
    public void ALaterPartitionsPruneOverTheCountCapKeepsTheEarlierPartitionsBeforeAssessments()
    {
        var first = Before(SeededProject.FirstForm, []);
        SeedNewerStandalone(first, 22);
        var second = Before(SeededProject.SecondForm, first);

        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        var repository = new AssessmentRepository(database);
        Assert.All(first, id => Assert.NotNull(repository.GetHeader(id)));
        Assert.All(second, id => Assert.NotNull(repository.GetHeader(id)));
    }

    [Fact]
    public void WithoutTheEarlierIdsTheCountCapPruneDeletesThem()
    {
        var first = Before(SeededProject.FirstForm, []);
        SeedNewerStandalone(first, 22);
        Before(SeededProject.SecondForm, []);

        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        Assert.All(first, id => Assert.Null(new AssessmentRepository(database).GetHeader(id)));
    }

    [Fact]
    public void ASecondBeforeSideOfTheSameWordsIsKeptAsADeltaAgainstTheFirst()
    {
        var first = Before(SeededProject.FirstForm, []);
        var second = TrialBaselines.Assess(_project.FwDataPath, [SeededProject.FirstForm], _project.ManagedRoot, _parser,
            CancellationToken.None,
            new SIL.Motif.Contract.Assess.TrialLimits(null, new SIL.Motif.Contract.Assess.ParserWorkLimit(4321)));
        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.False(second.Value!.ReusedEvidence);

        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        var repository = new AssessmentRepository(database);
        var bases = second.Value.AssessmentIds.Select(id => repository.GetHeader(id)!.BaseAssessmentId).ToArray();
        Assert.All(bases, baseId => Assert.Contains(baseId, first));
    }

    // Newer standalone Assessments of each reference's kind push the references past the cap.
    private void SeedNewerStandalone(IReadOnlyList<string> referenceIds, int count)
    {
        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        var kinds = new SortedSet<string>(StringComparer.Ordinal);
        var saved = DateTimeOffset.MinValue;
        using (var connection = database.OpenConnection())
            foreach (var id in referenceIds)
            {
                using var read = connection.CreateCommand();
                read.CommandText = "SELECT Kind, SavedUtc FROM Assessments WHERE AssessmentId = $id;";
                read.Parameters.AddWithValue("$id", id);
                using var reader = read.ExecuteReader();
                Assert.True(reader.Read());
                kinds.Add(reader.GetString(0));
                var when = DateTimeOffset.Parse(reader.GetString(1), System.Globalization.CultureInfo.InvariantCulture);
                if (when > saved) saved = when;
            }
        var repository = new AssessmentRepository(database);
        foreach (var kind in kinds)
            for (var i = 0; i < count; i++)
                repository.Record(new NewAssessmentRecord($"seeded-{kind}-{i:D2}", null, null, "pangloss", kind, "{}", "scope",
                    new AssessmentSubject.Words(Selection.Create("fixture", ["word"]), "none", "1"), "{}", "outcome",
                    "semantic", "grammar", "model", "pipeline", 0,
                    new AssessmentRecordMaterial.Words([new AssessedWord("seeded" + i, "analysed", [])]),
                    saved.AddMilliseconds(i + 1).ToString("O")));
    }

    [Fact]
    public void ABusySecondPartitionRetriesWithTheFirstPartitionsAssessmentsStillProtectedAndKept()
    {
        var created = ProposalCommands.New(new NewDraftRequest(_project.FwDataPath, "1.0", "busy-prune", null), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var edited = ProposalCommands.AddSetGloss(new AddSetGlossRequest(_project.FwDataPath, "1.0", "busy-prune",
            SIL.Motif.Contract.Ids.CanonicalId.FromGuid(_project.Seed.FirstSenseId).Value, "en", "changed gloss"), TestActors.Person);
        Assert.True(edited.Succeeded, edited.Refusal?.Message);
        var request = new EnqueueTrialRequest(_project.FwDataPath, "1.0", created.Value!.ProposalId,
            Words: [SeededProject.FirstForm, SeededProject.SecondForm]);
        Assert.True(TrialBaselines.EnsureCurrentBaseline(request, _project.ManagedRoot).Succeeded);
        var seen = new List<string[]>();
        var firstIds = new List<string>();
        using var backoff = Contention.OverrideBackoff(Contention.Budgets.TrialBeforeAssessName, TimeSpan.FromMilliseconds(10));
        TrialBaselines.PartitionsForTests.Value =
        [
            new ReviewParsePartition("one", [SeededProject.FirstForm], []),
            new ReviewParsePartition("two", [SeededProject.SecondForm], []),
        ];
        try
        {
            var queued = TrialBaselines.EnqueueWithBaseline(request, (words, limits, writingSystem, onPartial, earlier, _) =>
            {
                seen.Add(earlier.ToArray());
                if (seen.Count == 2) throw new Microsoft.Data.Sqlite.SqliteException("database is locked", 5);
                var assess = TrialBaselines.Assess(_project.FwDataPath, words, _project.ManagedRoot, _parser,
                    CancellationToken.None, limits, writingSystemId: null, onPartial: onPartial, alsoProtect: earlier);
                if (assess.Succeeded && seen.Count == 1) firstIds.AddRange(assess.Value!.AssessmentIds);
                return assess;
            });

            Assert.True(queued.Succeeded, queued.Refusal?.Message);
            Assert.Equal(3, seen.Count);
            Assert.NotEmpty(firstIds);
            Assert.Equal(firstIds, seen[1]);
            Assert.Equal(firstIds, seen[2]);
            using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
            Assert.All(firstIds, id => Assert.NotNull(new AssessmentRepository(database).GetHeader(id)));
        }
        finally
        {
            TrialBaselines.PartitionsForTests.Value = null;
        }
    }

    [Fact]
    public void TheTrialsPartitionLoopHandsEachPartitionTheIdsMeasuredBeforeIt()
    {
        var created = ProposalCommands.New(new NewDraftRequest(_project.FwDataPath, "1.0", "prune", null), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var edited = ProposalCommands.AddSetGloss(new AddSetGlossRequest(_project.FwDataPath, "1.0", "prune",
            SIL.Motif.Contract.Ids.CanonicalId.FromGuid(_project.Seed.FirstSenseId).Value, "en", "changed gloss"), TestActors.Person);
        Assert.True(edited.Succeeded, edited.Refusal?.Message);
        var request = new EnqueueTrialRequest(_project.FwDataPath, "1.0", created.Value!.ProposalId,
            Words: [SeededProject.FirstForm, SeededProject.SecondForm]);
        Assert.True(TrialBaselines.EnsureCurrentBaseline(request, _project.ManagedRoot).Succeeded);
        var seen = new List<string[]>();
        var measured = new List<string>();
        TrialBaselines.PartitionsForTests.Value =
        [
            new ReviewParsePartition("one", [SeededProject.FirstForm], []),
            new ReviewParsePartition("two", [SeededProject.SecondForm], []),
        ];
        try
        {
            var queued = TrialBaselines.EnqueueWithBaseline(request, (words, limits, writingSystem, onPartial, earlier, _) =>
            {
                seen.Add(earlier.ToArray());
                var assess = TrialBaselines.Assess(_project.FwDataPath, words, _project.ManagedRoot, _parser,
                    CancellationToken.None, limits, writingSystemId: null, onPartial: onPartial, alsoProtect: earlier);
                if (assess.Succeeded) measured.AddRange(assess.Value!.AssessmentIds);
                return assess;
            });

            Assert.True(queued.Succeeded, queued.Refusal?.Message);
            Assert.Equal(2, seen.Count);
            Assert.Empty(seen[0]);
            Assert.NotEmpty(seen[1]);
            Assert.All(seen[1], id => Assert.Contains(id, measured));
        }
        finally
        {
            TrialBaselines.PartitionsForTests.Value = null;
        }
    }

    [Fact]
    public void InterruptedBeforeCountsOnlyTheBatchTheParserReceived()
    {
        const string observed = "observed";
        const string dispatchedOnly = "dispatched";
        const string neverDispatched = "undispatched";
        var proposal = ProposalCommands.New(new NewDraftRequest(_project.FwDataPath, "1.0", "before-dispatch", null), TestActors.Person);
        Assert.True(proposal.Succeeded, proposal.Refusal?.Message);
        var request = new EnqueueTrialRequest(_project.FwDataPath, "1.0", proposal.Value!.ProposalId,
            Words: [observed, dispatchedOnly, neverDispatched]);
        Assert.True(TrialBaselines.EnsureCurrentBaseline(request, _project.ManagedRoot).Succeeded);
        var job = TrialBaselines.EnqueueWithBaseline(request, (_, _, _, onPartial, _, onDispatched) =>
        {
            onDispatched([observed, dispatchedOnly], "sha256:" + new string('a', 64));
            onPartial([new("pangloss.parse-analysis", 0, observed, 0, false, false, false, [], [])]);
            return SIL.Motif.Contract.Commands.CommandOutcome<SIL.Motif.Contract.Responses.AssessCommandResponse>.Refused(
                new(SIL.Motif.Contract.Commands.RefusalCodes.AssessmentStoppedByBudget,
                    SIL.Motif.Contract.Responses.FailureReason.StoppedByBudget, "Stopped"));
        });
        Assert.True(job.Succeeded, job.Refusal?.Message);
        using var db = ProjectMotifDatabase.Open(_project.FwDataPath);
        var reportInfo = new SIL.Motif.Worker.Store.ReviewReportRepository(db).ReadLatestForTrial(job.Value!.JobId);
        Assert.NotNull(reportInfo);
        var manifest = new SIL.Motif.Worker.Store.ReviewReportRepository(db).ReadManifest(
            new SIL.Motif.Contract.Review.ReviewReportId(reportInfo!.Value.ReportId))!;
        Assert.Equal(2, manifest.Provenance!.BeforeDispatchedCount);
        Assert.Equal(1, manifest.Provenance.BeforeFinishedCount);
        var reader = SIL.Motif.Commands.Review.TrialWitnessReader.TryOpen(db, job.Value.JobId,
            reportInfo.Value.ReportId, reportInfo.Value.ManifestDigest);
        Assert.NotNull(reader);
        var rows = reader!.ReadPage(0, 200).Words.ToDictionary(
            row => row.SubmittedForm,
            row => row.ExpandedForms[0].Before);
        Assert.True(rows[observed].Complete);
        Assert.True(rows[dispatchedOnly].Dispatched);
        Assert.False(rows[dispatchedOnly].Complete);
        Assert.False(rows[neverDispatched].Dispatched);
    }

    private string Refusal(IReadOnlyList<string> ids) =>
        TrialBaselines.EnqueueWithBaseline(new EnqueueTrialRequest(_project.FwDataPath, "1.0", "proposal/x",
            Words: [SeededProject.FirstForm], BaselineAssessmentIds: ids.ToArray()),
            (_, _, _, _, _, _) => throw new InvalidOperationException("must not assess")).Refusal?.Code ?? "";

    private void SetStoredToken(Func<SIL.Motif.Contract.Baselines.BaselineToken?, string> token)
    {
        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        var current = new SIL.Motif.Worker.Baselines.BaselineRepository(database)
            .GetCurrentEvidence(SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(new SIL.Motif.Contract.Projects.ProjectLocator(Path.GetFullPath(_project.FwDataPath), Path.GetFileNameWithoutExtension(_project.FwDataPath))))?.Baseline.Token;
        using var connection = database.OpenConnection();
        using var update = connection.CreateCommand();
        update.CommandText = "UPDATE Assessments SET BaselineToken = $token";
        update.Parameters.AddWithValue("$token", token(current));
        Assert.True(update.ExecuteNonQuery() > 0);
    }

    private static string Json(SIL.Motif.Contract.Baselines.BaselineToken token) =>
        System.Text.Json.JsonSerializer.Serialize(token, SIL.Motif.Contract.MotifJson.CreateOptions());

    [Fact]
    public void SuppliedAssessmentsFromARecapturedBaselineWithTheSameSemanticsAreAccepted()
    {
        var ids = Before(SeededProject.FirstForm, []);
        SetStoredToken(token => Json(new(token!.ProjectIdentity, token.SemanticSnapshotDigest, token.ProjectionVersion,
            "2030-01-01T00:00:00Z", "sha256:" + new string('b', 64))));
        Assert.NotEqual(SIL.Motif.Contract.Commands.RefusalCodes.JobBaselineAssessmentMismatch, Refusal(ids));
    }

    [Fact]
    public void SuppliedAssessmentsMeasuredOnADifferentGrammarRefuseTheTrial()
    {
        var ids = Before(SeededProject.FirstForm, []);
        SetStoredToken(token => Json(new(token!.ProjectIdentity, "sha256:" + new string('c', 64), token.ProjectionVersion,
            token.CapturedUtc, token.BundleDigest)));
        Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.JobBaselineAssessmentMismatch, Refusal(ids));
    }

    [Fact]
    public void SuppliedAssessmentsWithAnUnreadableTokenRefuseTheTrial()
    {
        var ids = Before(SeededProject.FirstForm, []);
        SetStoredToken(_ => "other");
        Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.JobBaselineAssessmentMismatch, Refusal(ids));
    }

    [Fact]
    public void SuppliedAssessmentsRefuseTheTrialWhenTheProjectHasNoBaseline()
    {
        using (var database = ProjectMotifDatabase.Open(_project.FwDataPath))
        using (var connection = database.OpenConnection())
        using (var delete = connection.CreateCommand())
        {
            delete.CommandText = "DELETE FROM Baselines";
            delete.ExecuteNonQuery();
        }
        Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.JobBaselineAssessmentMismatch, Refusal(["assessment/none"]));
    }

    private IReadOnlyList<string> Before(string word, IReadOnlyCollection<string> earlier)
    {
        var assess = TrialBaselines.Assess(_project.FwDataPath, [word], _project.ManagedRoot, _parser,
            CancellationToken.None, null, alsoProtect: earlier);
        Assert.True(assess.Succeeded, assess.Refusal?.Message);
        return assess.Value!.AssessmentIds;
    }
}
