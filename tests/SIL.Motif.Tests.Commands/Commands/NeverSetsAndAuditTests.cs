using System.Text;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Covers all three parts of #2787: unkept never-forms notice, one-step set registration, and SharedSettings audit.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class NeverSetsAndAuditTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Version = "0.1.0";
    private readonly string _root = MachineScope.Scratch("SIL.Motif.NeverSetsAuditTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void CheckReportsUnkeptNeverFormsIncludingThoseOnlyInInactiveSets()
    {
        var path = pristine.CopyProjectFile();
        var dir = Path.GetDirectoryName(path)!;
        var project = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
        WriteManifest(Path.Combine(dir, "active-neg.jsonl"), "keptbad");
        WriteManifest(Path.Combine(dir, "inactive-neg.jsonl"), "stalebad");
        File.WriteAllText(ProjectConfigurationReader.PathFor(project),
            "[gate]\nword-sets = [\"active-neg\"]\n" +
            "[[review-word-set]]\nid = \"active-neg\"\nname = \"Active neg\"\nrole = \"negative\"\nmanifest = \"active-neg.jsonl\"\n" +
            "[[review-word-set]]\nid = \"inactive-neg\"\nname = \"Inactive neg\"\nrole = \"negative\"\nmanifest = \"inactive-neg.jsonl\"\n");
        Assert.True(ProposalCommands.New(new(path, Version, "unkept-never", "Nothing"), TestActors.Person).Succeeded);

        var outcome = CheckCommand.Run(
            new CheckRequest(path, "unkept-never", ["sag"], Never: ["keptbad", "stalebad", "freshbad"]),
            "pangloss", CancellationToken.None, EmptyParseInvoker());

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var unkept = outcome.Value!.Never.Unkept;
        Assert.NotNull(unkept);
        Assert.Equal(2, unkept!.Count);
        Assert.Equal(["freshbad", "stalebad"], unkept.Words);
        Assert.Contains("motif config add-word-set", unkept.KeepCommand, StringComparison.Ordinal);
        Assert.Contains(outcome.Value.Page!.Changes, line => line.Contains("2 not in any active negative set", StringComparison.Ordinal));

        // When every --never word is in an active negative set, Unkept is null.
        var allKept = CheckCommand.Run(
            new CheckRequest(path, "unkept-never", ["sag"], Never: ["keptbad"]),
            "pangloss", CancellationToken.None, EmptyParseInvoker());
        Assert.True(allKept.Succeeded, allKept.Refusal?.Message);
        Assert.Null(allKept.Value!.Never.Unkept);
    }

    [Fact]
    public void AddWordSetCreatesManifestRegistersActivatesAndValidatesProvenance()
    {
        var path = pristine.CopyProjectFile();
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(_root);
        var wordsFile = Path.Combine(_root, "bad-words.txt");
        File.WriteAllText(wordsFile, "# confirmed wrong\nfoo\n\nbar\nfoo\n");

        // Blank reason or confirmed-by must refuse.
        var noReason = ConfigCommands.AddWordSet(new AddReviewWordSetRequest(
            path, Version, "neg-a", "Neg A", "negative", wordsFile, "", "Ada", WritingSystemId: "qaa"));
        Assert.False(noReason.Succeeded);
        Assert.Equal(RefusalCodes.ConfigWordSetInvalid, noReason.Refusal!.Code);

        var noConfirmer = ConfigCommands.AddWordSet(new AddReviewWordSetRequest(
            path, Version, "neg-a", "Neg A", "negative", wordsFile, "overgen check", "  ", WritingSystemId: "qaa"));
        Assert.False(noConfirmer.Succeeded);
        Assert.Equal(RefusalCodes.ConfigWordSetInvalid, noConfirmer.Refusal!.Code);

        // One-step register and activate.
        var added = ConfigCommands.AddWordSet(new AddReviewWordSetRequest(
            path, Version, "neg-a", "Neg A", "negative", wordsFile, "confirmed false readings", "Ada", WritingSystemId: "qaa"));
        Assert.True(added.Succeeded, added.Refusal?.Message);
        Assert.Equal(2, added.Value!.WordCount);
        Assert.True(added.Value.Activated);
        Assert.Equal(["neg-a"], added.Value.GateWordSets);
        Assert.True(File.Exists(added.Value.FullManifestPath));
        Assert.Equal("SharedSettings/neg-a.jsonl", added.Value.ManifestPath);

        // Duplicate id.
        var dup = ConfigCommands.AddWordSet(new AddReviewWordSetRequest(
            path, Version, "neg-a", "Neg A dup", "negative", wordsFile, "dup", "Ada", WritingSystemId: "qaa"));
        Assert.False(dup.Succeeded);
        Assert.Equal(RefusalCodes.ConfigWordSetInvalid, dup.Refusal!.Code);

        // --no-activate registers without adding to [gate] word-sets.
        var inactive = ConfigCommands.AddWordSet(new AddReviewWordSetRequest(
            path, Version, "neg-b", "Neg B", "negative", wordsFile, "waiting review", "Ada", WritingSystemId: "qaa", Activate: false));
        Assert.True(inactive.Succeeded, inactive.Refusal?.Message);
        Assert.False(inactive.Value!.Activated);
        Assert.Equal(["neg-a"], inactive.Value.GateWordSets);

        var shown = ConfigCommands.Show(new ShowConfigRequest(path, Version));
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Equal(["neg-a"], shown.Value!.GateWordSets);
        Assert.Equal(["neg-b"], shown.Value.UnlistedWordSets);
        Assert.Null(shown.Value.UnregisteredWordSets);
        Assert.Null(shown.Value.UnreadableWordSets);
    }

    [Fact]
    public void AuditAndConfigShowReportUnregisteredAndUnreadableSharedSettingsFiles()
    {
        var path = pristine.CopyProjectFile();
        var dir = Path.GetDirectoryName(path)!;
        var shared = Directory.CreateDirectory(Path.Combine(dir, "SharedSettings")).FullName;
        var project = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));

        WriteManifest(Path.Combine(shared, "registered-ok.jsonl"), "good");
        File.WriteAllText(Path.Combine(shared, "registered-broken.jsonl"), "{\"word\":\"missing-header\"}\n");
        WriteManifest(Path.Combine(shared, "unregistered-ok.jsonl"), "extra");
        File.WriteAllText(Path.Combine(shared, "unregistered-broken.jsonl"), "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}\n{\"word\":\"no-case-id\"}\n");

        File.WriteAllText(ProjectConfigurationReader.PathFor(project),
            "[gate]\nword-sets = [\"ok\"]\n" +
            "[[review-word-set]]\nid = \"ok\"\nname = \"Ok\"\nrole = \"regression\"\nmanifest = \"SharedSettings/registered-ok.jsonl\"\n" +
            "[[review-word-set]]\nid = \"broken\"\nname = \"Broken\"\nrole = \"negative\"\nmanifest = \"SharedSettings/registered-broken.jsonl\"\n" +
            "[[review-word-set]]\nid = \"missing\"\nname = \"Missing\"\nrole = \"negative\"\nmanifest = \"SharedSettings/does-not-exist.jsonl\"\n");

        var shown = ConfigCommands.Show(new ShowConfigRequest(path, Version));
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Equal(["SharedSettings/unregistered-broken.jsonl", "SharedSettings/unregistered-ok.jsonl"],
            shown.Value!.UnregisteredWordSets);
        var unreadable = shown.Value.UnreadableWordSets!;
        Assert.Equal(3, unreadable.Count);
        Assert.Contains(unreadable, item => item.Id is null && item.Path == "SharedSettings/unregistered-broken.jsonl");
        Assert.Contains(unreadable, item => item.Id == "broken" && item.Path == "SharedSettings/registered-broken.jsonl");
        Assert.Contains(unreadable, item => item.Id == "missing" && item.Path == "SharedSettings/does-not-exist.jsonl" && item.Reason == "file not found");

        // Verify TrialGate round-trip preserves the new fields.
        var gate = new TrialGate(TrialGateState.Green, null, 0, [], [], [])
        {
            UnregisteredWordSets = shown.Value.UnregisteredWordSets,
            UnreadableWordSets = unreadable,
        };
        var json = JsonSerializer.Serialize(gate, SIL.Motif.Contract.MotifJson.CreateOptions());
        var parsed = JsonSerializer.Deserialize<TrialGate>(json, SIL.Motif.Contract.MotifJson.CreateOptions())!;
        Assert.Equal(shown.Value.UnregisteredWordSets, parsed.UnregisteredWordSets);
        Assert.Equal(3, parsed.UnreadableWordSets!.Count);
    }

    private static void WriteManifest(string path, string word) =>
        File.WriteAllText(path,
            "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}\n" +
            "{\"caseId\":\"c-1\",\"word\":\"" + word + "\",\"writingSystemId\":\"qaa\",\"source\":{\"citation\":\"test\"},\"expectationRefs\":[]}\n");

    private static FakeInvoker EmptyParseInvoker() => new()
    {
        Respond = request =>
        {
            var batch = (PanGlossRequest.Batch)request;
            var dirWork = batch.WorkDirectory!;
            Directory.CreateDirectory(dirWork);
            var tsv = new StringBuilder("idx\tword\telapsed_ms\tstatus\tsignature\twork_steps\n");
            var jsonl = new StringBuilder();
            for (var i = 0; i < batch.Words.Count; i++)
            {
                var w = batch.Words[i];
                tsv.Append(i).Append('\t').Append(w).Append("\t1\tok\t-\t10\n");
                var row = new ParseWordEvidence(ParseMorphEvidence.Schema, i, w, 1, false, false, false, [], [])
                    { SchemaVersion = ParseMorphEvidence.SchemaVersion };
                jsonl.Append(JsonSerializer.Serialize(row, ParseMorphEvidence.JsonOptions)).Append('\n');
            }
            File.WriteAllText(Path.Combine(dirWork, "out.tsv"), tsv.ToString());
            File.WriteAllText(Path.Combine(dirWork, "analyses.jsonl"), jsonl.ToString());
            return new PanGlossOutcome.Completed("", "", TimeSpan.Zero);
        },
    };
}
