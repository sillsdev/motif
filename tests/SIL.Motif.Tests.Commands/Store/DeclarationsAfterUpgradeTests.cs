using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using Xunit;
using static SIL.Motif.Tests.Commands.OlderStoreFixture;

namespace SIL.Motif.Tests.Commands;

/// <summary>An upgrade deletes past Trials and writes what was declared on them onto their open Proposals.</summary>
public sealed class DeclarationsAfterUpgradeTests : IDisposable
{
    private readonly string _root = MachineScope.Scratch("motif-declarations-upgrade", Guid.NewGuid().ToString("N"));
    private string Store => Path.Combine(_root, "project.motif.db");
    private ProjectLocator Project => new(Path.Combine(_root, "project.fwdata"), "project");

    public DeclarationsAfterUpgradeTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        StoreFiles.Quiesce(Store);
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private void OpenCurrent() => MotifDatabase.OpenOwned(Store, Project, MotifSchema.CurrentSchema, new Version(1, 0)).Dispose();

    private static string Input(string proposalId, string[]? losses = null, string[]? gold = null, string[]? capped = null,
        string[]? gain = null) => JsonSerializer.Serialize(
            new TrialJobInput($$"""{"proposalId":"{{proposalId}}"}""", null)
            { ExpectedLosses = losses, ExpectedGoldDoubled = gold, ExpectedCapped = capped, ExpectedGain = gain },
            SIL.Motif.Contract.MotifJson.CreateOptions());

    private static void Trial(SqliteConnection db, string jobId, string proposalId, string created, string input)
    {
        Execute(db, "INSERT INTO Jobs (JobId, ProjectKey, Kind, Status, LineageId, CreatedUtc, UpdatedUtc, TrialProposalId) " +
            "VALUES ($job, 'k', 'trial', 'completed', $job, $created, $created, $proposal);",
            ("$job", jobId), ("$created", created), ("$proposal", proposalId));
        Execute(db, "INSERT INTO JobPayloads (JobId, InputJson) VALUES ($job, $input);", ("$job", jobId), ("$input", input));
    }

    private static void Report(SqliteConnection db, string reportId, string jobId, string proposalId, string created,
        params TrialLaterDeclaration[] later) =>
        Execute(db, "INSERT INTO ReviewReports (ReportId, ProjectKey, ProposalId, TrialJobId, ManifestDigest, SummaryJson, " +
            "SummaryDigest, InputReferencesJson, DetailAvailable, DetailBytes, CreatedUtc) " +
            "VALUES ($id, 'k', $proposal, $job, $id, $summary, 'x', '[]', 0, 0, $created);",
            ("$id", reportId), ("$proposal", proposalId), ("$job", jobId), ("$created", created),
            ("$summary", JsonSerializer.Serialize(new { laterDeclarations = later }, ReviewJson.Options)));

    private static TrialLaterDeclaration Later(string kind, params string[] lines) =>
        new(kind, "Ana", "2026-03-04T10:00:00Z", lines, []);

    private List<string> Notes(string proposalId = "p-open")
    {
        using var db = Open(Store);
        using var command = db.CreateCommand();
        command.CommandText = "SELECT Text FROM ProposalComments WHERE ProposalId = $id AND Kind = 'system' " +
            "AND AuthorLabel = 'Motif' AND IntentDigest = 'sha256:b' ORDER BY CommentId;";
        command.Parameters.AddWithValue("$id", proposalId);
        using var reader = command.ExecuteReader();
        var notes = new List<string>();
        while (reader.Read()) notes.Add(reader.GetString(0));
        return notes;
    }

    // Each fenced block of a note, keyed by the line that introduces it.
    private static Dictionary<string, string[]> Blocks(string note)
    {
        var blocks = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var lines = note.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i] != "```") continue;
            var end = Array.IndexOf(lines, "```", i + 1);
            blocks.Add(lines[i - 2], lines[(i + 1)..end]);
            i = end;
        }
        return blocks;
    }

    private void SeedDeclarations()
    {
        Create(Store, Project);
        using var old = Open(Store);
        Trial(old, "t1", "p-open", "2026-03-01T09:00:00Z", Input("p-open", losses: ["mutu", "kitabu\tanalysis-1"],
            gold: ["maji\ttwo senses"], capped: ["ndefu"], gain: ["vitu"]));
        // The same lists again are written once, naming both Trials.
        Trial(old, "t2", "p-open", "2026-03-02T09:00:00Z", Input("p-open", losses: ["mutu", "kitabu\tanalysis-1"]));
        Trial(old, "t3", "p-open", "2026-03-03T09:00:00Z", Input("p-open"));
        Report(old, "r-old", "t2", "p-open", "2026-03-02T10:00:00Z", Later(TrialDeclarationKinds.Loss, "withdrawn"));
        Report(old, "r-new", "t2", "p-open", "2026-03-04T10:00:00Z", Later(TrialDeclarationKinds.Loss, "baadaye"),
            Later(TrialDeclarationKinds.ExpectedCapped, "refu"));
        Trial(old, "t9", "p-applied", "2026-03-01T09:00:00Z", Input("p-applied", losses: ["decided"]));
    }

    private static readonly Dictionary<string, string[]> Declared = new(StringComparer.Ordinal)
    {
        ["Expected losses (--expect-loss), given when the Trial started. Trial of 2026-03-01, 2026-03-02."] =
            ["mutu", "kitabu\tanalysis-1"],
        ["Expected second readings (--expect-gold-doubled), given when the Trial started. Trial of 2026-03-01."] =
            ["maji\ttwo senses"],
        ["Words expected to stop on a parser budget (--expect-capped), given when the Trial started. Trial of 2026-03-01."] =
            ["ndefu"],
        ["Expected gains (--expect-gain), given when the Trial started. Trial of 2026-03-01."] = ["vitu"],
        ["Expected losses (--expect-loss), declared after the Trial by Ana on 2026-03-04. Trial of 2026-03-02."] = ["baadaye"],
        ["Words expected to stop on a parser budget (--expect-capped), declared after the Trial by Ana on 2026-03-04. Trial of 2026-03-02."] =
            ["refu"],
    };

    [Fact]
    public void WhatWasDeclaredOnAnOpenProposalsTrialsIsANoteOnItAfterwards()
    {
        SeedDeclarations();

        OpenCurrent();

        Assert.Equal(Declared, Blocks(Assert.Single(Notes())));
        using var db = Open(Store);
        Assert.Equal(0, Scalar(db, "SELECT COUNT(*) FROM Jobs;"));
        // Only the open Proposal gets a note, and nothing is declared again.
        Assert.Equal(3, Scalar(db, "SELECT COUNT(*) FROM ProposalComments;"));
    }

    [Fact]
    public void RunningTheUpgradeAgainDoesNotWriteTheNoteTwice()
    {
        SeedDeclarations();
        using (MotifSqliteStore.StepHook.Set(step => { if (step == "carried") throw new IOException("killed"); }))
        { Assert.Throws<MotifStoreUpgradeFailedException>(OpenCurrent); }
        OpenCurrent();
        OpenCurrent();
        StoreFiles.Quiesce(Store);
        using (var db = Open(Store)) Execute(db, $"PRAGMA user_version = {MotifSchema.CurrentSchema - 1};");
        StoreFiles.Quiesce(Store);

        OpenCurrent();

        Assert.Single(Notes());
    }

    [Fact]
    public void AReportThatOutlivedItsTrialJobStillGivesItsStartTimeLosses()
    {
        Create(Store, Project);
        using (var old = Open(Store))
            Execute(old, "INSERT INTO ReviewReports (ReportId, ProjectKey, ProposalId, TrialJobId, ManifestDigest, SummaryJson, " +
                "SummaryDigest, InputReferencesJson, DetailAvailable, DetailBytes, CreatedUtc) " +
                "VALUES ('r', 'k', 'p-open', 'purged', 'r', $summary, 'x', '[]', 0, 0, '2026-03-02T10:00:00Z');",
                ("$summary", JsonSerializer.Serialize(new
                {
                    lossDeclarations = new TrialLossDeclarations(["mutu"], ["baadaye"], [], [], "2026-03-04T10:00:00Z"),
                    laterDeclarations = new[] { Later(TrialDeclarationKinds.Loss, "baadaye") },
                }, ReviewJson.Options)));

        OpenCurrent();

        var blocks = Blocks(Assert.Single(Notes()));
        Assert.Equal(["mutu"], blocks["Expected losses (--expect-loss), given when the Trial started. Trial of 2026-03-02."]);
        Assert.Equal(2, blocks.Count);
    }

    [Fact]
    public void ATrialInputStoredOnItsJobRowIsReadTheSameWay()
    {
        Create(Store, Project);
        using (var old = Open(Store))
        {
            Execute(old, "DROP TABLE JobPayloads; ALTER TABLE Jobs DROP COLUMN TrialProposalId; " +
                "ALTER TABLE Jobs ADD COLUMN InputJson TEXT; DELETE FROM Jobs;");
            Execute(old, "INSERT INTO Jobs (JobId, ProjectKey, Kind, Status, LineageId, CreatedUtc, UpdatedUtc, InputJson) " +
                "VALUES ('t1', 'k', 'trial', 'completed', 't1', '2026-03-01T09:00:00Z', '2026-03-01', $input);",
                ("$input", Input("p-open", losses: ["mutu"])));
        }

        OpenCurrent();

        var block = Assert.Single(Blocks(Assert.Single(Notes())));
        Assert.Equal(["mutu"], block.Value);
    }

    [Fact]
    public void ALargeTrialInputDoesNotPassThroughManagedMemory()
    {
        const int Size = 32 * 1024 * 1024;
        Create(Store, Project);
        using (var old = Open(Store))
        {
            Trial(old, "t1", "p-open", "2026-03-01T09:00:00Z", Input("p-open", losses: ["mutu"]));
            Execute(old, "UPDATE JobPayloads SET InputJson = json_set(InputJson, '$.proposalJson', printf('%.*c', $size, 'x')) " +
                "WHERE JobId = 't1';", ("$size", Size));
        }
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();

        OpenCurrent();

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - allocatedBefore, 0, Size / 2);
        Assert.Single(Notes());
    }

    [Fact]
    public void ATrialWhoseDeclarationsCannotBeReadStopsTheUpgrade()
    {
        Create(Store, Project);
        using (var old = Open(Store)) Trial(old, "t1", "p-open", "2026-03-01T09:00:00Z", "{ torn");
        StoreFiles.Quiesce(Store);
        var before = File.ReadAllBytes(Store);

        var refused = Assert.Throws<MotifStoreUpgradeFailedException>(OpenCurrent);

        Assert.Contains("declarations", refused.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(Store));
    }
}
