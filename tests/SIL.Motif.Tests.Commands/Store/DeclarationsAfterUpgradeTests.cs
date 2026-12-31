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
    // These tests are about what an upgrade does, so each asks for one the way `open` does.
    private readonly IDisposable _upgrade = StoreUpgradeRequest.Allow(deleteSavedResults: true);
    private readonly string _root = MachineScope.Scratch("motif-declarations-upgrade", Guid.NewGuid().ToString("N"));
    private string Store => Path.Combine(_root, "project.motif.db");
    private ProjectLocator Project => new(Path.Combine(_root, "project.fwdata"), "project");

    public DeclarationsAfterUpgradeTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _upgrade.Dispose();
        StoreFiles.Quiesce(Store);
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private void OpenCurrent() => MotifDatabase.OpenOwned(Store, Project, MotifSchema.CurrentSchema, new Version(1, 0)).Dispose();

    // The shape an older build stored, which named the Proposal by its whole JSON.
    private static string Input(string proposalId, string[]? losses = null, string[]? gold = null, string[]? capped = null,
        string[]? gain = null, string[]? open = null)
    {
        var input = JsonSerializer.SerializeToNode(
            new TrialJobInput(null, null)
            { ExpectedLosses = losses, ExpectedGoldDoubled = gold, ExpectedCapped = capped, ExpectedGain = gain, ExpectedOpen = open },
            SIL.Motif.Contract.MotifJson.CreateOptions())!.AsObject();
        input["proposalJson"] = $$"""{"proposalId":"{{proposalId}}"}""";
        return input.ToJsonString();
    }

    private static void Trial(SqliteConnection db, string jobId, string proposalId, string created, string input)
    {
        Execute(db, "INSERT INTO Jobs (JobId, ProjectKey, Kind, Status, LineageId, CreatedUtc, UpdatedUtc, TrialProposalId) " +
            "VALUES ($job, 'k', 'trial', 'completed', $job, $created, $created, $proposal);",
            ("$job", jobId), ("$created", created), ("$proposal", proposalId));
        Execute(db, "INSERT INTO JobPayloads (JobId, InputJson) VALUES ($job, $input);", ("$job", jobId), ("$input", input));
    }

    private static void Report(SqliteConnection db, string reportId, string jobId, string proposalId, string created,
        params TrialLaterDeclaration[] later) =>
        Saved(db, reportId, jobId, proposalId, created,
            later.Length == 0 ? new { } : new { laterDeclarations = later });

    private static void Saved(SqliteConnection db, string reportId, string jobId, string proposalId, string created,
        object summary) =>
        Execute(db, "INSERT INTO ReviewReports (ReportId, ProjectKey, ProposalId, TrialJobId, ManifestDigest, SummaryJson, " +
            "SummaryDigest, InputReferencesJson, DetailAvailable, DetailBytes, CreatedUtc) " +
            "VALUES ($id, 'k', $proposal, $job, $id, $summary, 'x', '[]', 0, 0, $created);",
            ("$id", reportId), ("$proposal", proposalId), ("$job", jobId), ("$created", created),
            ("$summary", summary as string ?? JsonSerializer.Serialize(summary, ReviewJson.Options)));

    // The shape a report had before later declarations were kept as their own lists.
    private static object AfterTrial(string[] lines, string declared, params string[] startTime) =>
        new { lossDeclarations = new TrialLossDeclarations(startTime, lines, [], [], declared) };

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

    // Each fenced block of a note, keyed by its kind and the line that introduces it.
    private static Dictionary<string, string[]> Blocks(string note)
    {
        var blocks = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var lines = note.Split('\n');
        var kind = "";
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("### ", StringComparison.Ordinal)) kind = lines[i][4..];
            if (lines[i] != "```") continue;
            var end = Array.IndexOf(lines, "```", i + 1);
            blocks.Add(kind + " | " + lines[i - 2], lines[(i + 1)..end]);
            i = end;
        }
        return blocks;
    }

    private const string Losses = "Expected losses (--expect-loss) | ";
    private const string Gold = "Expected second readings (--expect-gold-doubled) | ";
    private const string Capped = "Words expected to stop on a parser budget (--expect-capped) | ";
    private const string Gains = "Expected gains (--expect-gain) | ";
    private const string StayOpen = "Words meant to stay without a reading (--expect-open) | ";

    private static string AtStart(params string[] days) =>
        "Given when the Trial started. " + (days.Length == 1 ? "Trial of " : "Trials of ") + string.Join(", ", days) + ".";

    private void SeedDeclarations()
    {
        Create(Store, Project);
        using var old = Open(Store);
        Trial(old, "t1", "p-open", "2026-03-01T09:00:00Z", Input("p-open", losses: ["mutu", "kitabu\tanalysis-1"],
            gold: ["maji\ttwo senses"], capped: ["ndefu"], gain: ["vitu"], open: ["kimya\tno root yet"]));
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
        [Losses + AtStart("2026-03-01", "2026-03-02")] = ["kitabu\tanalysis-1", "mutu"],
        [Gold + AtStart("2026-03-01")] = ["maji\ttwo senses"],
        [Capped + AtStart("2026-03-01")] = ["ndefu"],
        [Gains + AtStart("2026-03-01")] = ["vitu"],
        [StayOpen + AtStart("2026-03-01")] = ["kimya\tno root yet"],
        [Losses + "Declared later by Ana on 2026-03-04. Trial of 2026-03-02."] = ["baadaye"],
        [Capped + "Declared later by Ana on 2026-03-04. Trial of 2026-03-02."] = ["refu"],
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

        var note = Assert.Single(Notes());
        var blocks = Blocks(note);
        Assert.Equal(["mutu"], blocks[Losses + AtStart("2026-03-02")]);
        Assert.Equal(2, blocks.Count);
        Assert.Contains("The start-time lists of the Trial of 2026-03-02 could not be recovered in full. " +
            "The backup made by this upgrade has them if the old store did.", note, StringComparison.Ordinal);
    }

    [Fact]
    public void AWordDeclaredOpenAtTheStartIsReadFromTheReportWhenItsTrialJobIsGone()
    {
        Create(Store, Project);
        using (var old = Open(Store))
            Saved(old, "r", "purged", "p-open", "2026-03-02T10:00:00Z",
                new { openWaivedWords = new[] { "kimya\tno root yet" } });

        OpenCurrent();

        var block = Assert.Single(Blocks(Assert.Single(Notes())));
        Assert.Equal(StayOpen + AtStart("2026-03-02"), block.Key);
        Assert.Equal(["kimya\tno root yet"], block.Value);
    }

    private const string NotListed = "; a newer report of this Trial does not list it";

    [Fact]
    public void LossesDeclaredAfterATrialInTheOlderShapeAreReadFromEveryReportOfIt()
    {
        Create(Store, Project);
        using (var old = Open(Store))
        {
            Trial(old, "t1", "p-open", "2026-03-01T09:00:00Z", Input("p-open"));
            Saved(old, "r1", "t1", "p-open", "2026-03-02T10:00:00Z", AfterTrial(["kwanza"], "2026-03-02T10:00:00Z"));
            Saved(old, "r2", "t1", "p-open", "2026-03-03T10:00:00Z", AfterTrial(["pili"], "2026-03-03T10:00:00Z"));
            // A later read without the list does not take back what was declared before it.
            Report(old, "r3", "t1", "p-open", "2026-03-05T10:00:00Z");
        }

        OpenCurrent();

        var blocks = Blocks(Assert.Single(Notes()));
        Assert.Equal(["kwanza"], blocks[Losses + "Declared later on 2026-03-02" + NotListed + ". Trial of 2026-03-01."]);
        Assert.Equal(["pili"], blocks[Losses + "Declared later on 2026-03-03" + NotListed + ". Trial of 2026-03-01."]);
        Assert.Equal(2, blocks.Count);
    }

    [Fact]
    public void AnOlderLossListStaysWhenANewerReportDeclaredOnlyAnotherKind()
    {
        Create(Store, Project);
        using (var old = Open(Store))
        {
            Trial(old, "t1", "p-open", "2026-03-01T09:00:00Z", Input("p-open"));
            Saved(old, "r1", "t1", "p-open", "2026-03-02T10:00:00Z", AfterTrial(["zamani"], "2026-03-02T10:00:00Z"));
            Report(old, "r2", "t1", "p-open", "2026-03-03T10:00:00Z", Later(TrialDeclarationKinds.ExpectedCapped, "refu"));
        }

        OpenCurrent();

        var blocks = Blocks(Assert.Single(Notes()));
        Assert.Equal(["zamani"], blocks[Losses + "Declared later on 2026-03-02" + NotListed + ". Trial of 2026-03-01."]);
        Assert.Equal(2, blocks.Count);
    }

    [Fact]
    public void AListThatANewerLaterLossListReplacedOrWithdrewDoesNotComeBack()
    {
        Create(Store, Project);
        using (var old = Open(Store))
        {
            Trial(old, "t1", "p-open", "2026-03-01T09:00:00Z", Input("p-open"));
            Saved(old, "r1", "t1", "p-open", "2026-03-02T10:00:00Z", AfterTrial(["zamani"], "2026-03-02T10:00:00Z"));
            Report(old, "r2", "t1", "p-open", "2026-03-03T10:00:00Z", Later(TrialDeclarationKinds.Loss, "mpya"));
            Trial(old, "t2", "p-open", "2026-03-04T09:00:00Z", Input("p-open"));
            Saved(old, "r3", "t2", "p-open", "2026-03-04T10:00:00Z", AfterTrial(["futwa"], "2026-03-04T10:00:00Z"));
            Report(old, "r4", "t2", "p-open", "2026-03-05T10:00:00Z", Later(TrialDeclarationKinds.Loss));
            // Withdrawing everything leaves a newest report with no list at all.
            Trial(old, "t3", "p-open", "2026-03-06T09:00:00Z", Input("p-open"));
            Report(old, "r5", "t3", "p-open", "2026-03-06T10:00:00Z", Later(TrialDeclarationKinds.Loss, "withdrawn"));
            Report(old, "r6", "t3", "p-open", "2026-03-07T10:00:00Z");
        }

        OpenCurrent();

        var block = Assert.Single(Blocks(Assert.Single(Notes())));
        Assert.Equal(["mpya"], block.Value);
    }

    [Fact]
    public void APurgedTrialInTheOlderShapeKeepsItsStartTimeAndLaterLosses()
    {
        Create(Store, Project);
        using (var old = Open(Store))
            Saved(old, "r", "purged", "p-open", "2026-03-02T10:00:00Z",
                AfterTrial(["baadaye"], "2026-03-04T10:00:00Z", "mutu"));

        OpenCurrent();

        var blocks = Blocks(Assert.Single(Notes()));
        Assert.Equal(["mutu"], blocks[Losses + AtStart("2026-03-02")]);
        Assert.Equal(["baadaye"], blocks[Losses + "Declared later on 2026-03-04. Trial of 2026-03-02."]);
    }

    [Fact]
    public void APurgedTrialGivesWhatItsReportStillHoldsAndSaysThatIsNotEverything()
    {
        Create(Store, Project);
        using (var old = Open(Store))
            Saved(old, "r", "purged", "p-open", "2026-03-02T10:00:00Z", new
            {
                // The report also counts the words declared later, which are not start-time words.
                gate = new { expectedLosses = new[] { "mutu", "baadaye" } },
                expectedCappedWords = new[] { "ndefu\twork-limit; parsed before", "refu\tmemory-limit; parsed before" },
                heldWaivedWords = new[] { "maji\ttwo senses" },
                gainTargets = new[] { new GainTarget("vitu", GainTargets.Gained) },
                laterDeclarations = new[]
                {
                    Later(TrialDeclarationKinds.Loss, "baadaye"), Later(TrialDeclarationKinds.ExpectedCapped, "refu"),
                },
            });

        OpenCurrent();

        var note = Assert.Single(Notes());
        var blocks = Blocks(note);
        Assert.Equal(["mutu"], blocks[Losses + AtStart("2026-03-02")]);
        Assert.Equal(["ndefu"], blocks[Capped + AtStart("2026-03-02")]);
        Assert.Equal(["maji\ttwo senses"], blocks[Gold + AtStart("2026-03-02")]);
        Assert.Equal(["vitu"], blocks[Gains + AtStart("2026-03-02")]);
        Assert.Contains("Trial of 2026-03-02 could not be recovered in full", note, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{ torn")]
    [InlineData("""{"proposalJson":"{\"proposalId\":\"p-open\"}","expectedLosses":"mutu"}""")]
    public void ATrialWhoseInputCannotBeReadIsNamedAndTheUpgradeGoesOn(string input)
    {
        Create(Store, Project);
        using (var old = Open(Store))
        {
            Trial(old, "t1", "p-open", "2026-03-01T09:00:00Z", input);
            Trial(old, "t2", "p-open", "2026-03-02T09:00:00Z", Input("p-open", losses: ["mutu"]));
            // A decided Proposal's Trial is never looked at.
            Trial(old, "t9", "p-applied", "2026-03-01T09:00:00Z", "{ torn");
        }
        using var told = StoreUpgradeNotices.Begin();

        OpenCurrent();

        var note = Assert.Single(Notes());
        Assert.Contains("The declarations of the Trial of 2026-03-01 (job t1) could not be read. " +
            "The backup made by this upgrade keeps the old store.", note, StringComparison.Ordinal);
        Assert.Equal(["mutu"], Assert.Single(Blocks(note)).Value);
        Assert.Contains("The declarations of 1 Trial(s) could not be read", Assert.Single(told.Notices).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void AReportThatCannotBeReadIsNamedAndTheUpgradeGoesOn()
    {
        Create(Store, Project);
        using (var old = Open(Store))
        {
            Trial(old, "t1", "p-open", "2026-03-01T09:00:00Z", Input("p-open"));
            Saved(old, "r1", "t1", "p-open", "2026-03-02T10:00:00Z", AfterTrial(["zamani"], "2026-03-02T10:00:00Z"));
            Saved(old, "r2", "t1", "p-open", "2026-03-03T10:00:00Z", "{ torn");
        }

        OpenCurrent();

        var note = Assert.Single(Notes());
        Assert.Contains("(job t1) could not be read", note, StringComparison.Ordinal);
        var block = Assert.Single(Blocks(note));
        Assert.Equal(Losses + "Declared later on 2026-03-02; a newer report of this Trial could not be read. " +
            "Trial of 2026-03-01.", block.Key);
        Assert.Equal(["zamani"], block.Value);
    }

    [Fact]
    public void ALongListIsOneBlockPerKindAndSaysHowManyLinesItLeavesOut()
    {
        Create(Store, Project);
        var words = Enumerable.Range(0, 700).Select(index => $"neno{index:D4}").ToArray();
        using (var old = Open(Store))
            for (var day = 1; day <= 9; day++)
                Trial(old, $"t{day}", "p-open", $"2026-03-0{day}T09:00:00Z", Input("p-open", losses: words));

        OpenCurrent();

        var note = Assert.Single(Notes());
        var block = Assert.Single(Blocks(note));
        Assert.Equal(Losses + "Given when the Trial started. Trials of 2026-03-01, 2026-03-02, 2026-03-03 and 6 more, " +
            "the last 2026-03-09.", block.Key);
        Assert.Equal(words[..500], block.Value);
        Assert.Contains("200 more lines of this kind are left out of this note. The backup made by this upgrade has them.",
            note, StringComparison.Ordinal);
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
}
