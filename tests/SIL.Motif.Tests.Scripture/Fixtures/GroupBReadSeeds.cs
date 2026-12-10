using SIL.Motif.Commands;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Phonology;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Sources;
using SIL.Motif.Host.Store;
using SIL.Motif.Scripture;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Sources;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Tests.Scripture.Fixtures;

/// <summary>
/// Projects holding far more rows than one 8 KB page, for the tests that read a changed read through the CLI and the MCP server
/// and count what comes out (part of #398).
/// </summary>
internal static class GroupBReadSeeds
{
    internal const int Texts = 150;
    internal const int Sets = 61;
    internal const int Examples = 150;
    internal const int Places = 501;
    internal const int Passages = 400;
    private static readonly string BareHash = new('a', 64);

    internal static (string Path, IReadOnlyList<Guid> TextIds) ProgressTexts(PristineProjectFixture pristine)
    {
        var path = pristine.CopyProjectFile();
        var texts = Enumerable.Range(0, Texts).Select(index => new ProgressText(Guid.NewGuid(), "Text number " + index + " " + new string('t', 40),
            [new ProgressIncidence(Guid.NewGuid(), null, "en", "word" + index, "unmeasured", "parser-evidence-unavailable", 1)],
            new Dictionary<string, int>())).ToList();
        var seeded = ProjectStoreCommand.Run(path, MotifProductVersion.CurrentText, (database, _) =>
        {
            using var connection = database.OpenConnection();
            using var transaction = connection.BeginTransaction();
            ProgressRepository.Publish(connection, transaction, new ProgressProjection(texts), "content/copy", "judgement/copy",
                File.GetLastWriteTimeUtc(path));
            transaction.Commit();
            return CommandOutcome<string>.Success("seeded");
        });
        if (!seeded.Succeeded) throw new InvalidOperationException(seeded.Refusal?.Message);
        return (path, texts.Select(text => text.Id).ToArray());
    }

    /// <summary>A project with <see cref="Sets"/> Example Sets, one of <see cref="Examples"/> examples, and a stored Assessment of them.</summary>
    internal static (string Path, string RevisionId, string AssessmentId, string[] ExampleIds, string[] SetIds) Phonology(PristineProjectFixture pristine)
    {
        var path = pristine.CopyProjectFile();
        var ids = Enumerable.Range(0, Examples).Select(index => "example" + index.ToString("D3")).ToArray();
        var saved = PhonologyExampleCommands.Save(new SavePhonologyExamplesRequest(path, "Set",
            [.. ids.Select(id => new PhonologyExample(id, "a-ku-" + id, ["e-ki", "e-ka", "o-ku"],
                new PhonologyGenerationContext.HcXmlEntry("entry-17"), new CitationView("Field notes " + new string('c', 60), "example " + id)))]));
        if (!saved.Succeeded) throw new InvalidOperationException(saved.Refusal?.Message);
        var setIds = new List<string> { saved.Value!.ExampleSet.Revision.SetId };
        for (var set = 1; set < Sets; set++)
        {
            var more = PhonologyExampleCommands.Save(new SavePhonologyExamplesRequest(path, "Set " + set + " " + new string('n', 100),
                [new PhonologyExample("x", "a", ["b"], new PhonologyGenerationContext.HcXmlEntry("entry-17"))]));
            if (!more.Succeeded) throw new InvalidOperationException(more.Refusal?.Message);
            setIds.Add(more.Value!.ExampleSet.Revision.SetId);
        }
        var revision = saved.Value.ExampleSet.Revision;
        return (path, revision.RevisionId, StoreCheck(path, revision, ids), ids, [.. setIds]);
    }

    private static string StoreCheck(string projectPath, PhonologyRevisionReference revision, string[] ids)
    {
        var baseline = new SIL.Motif.Contract.Baselines.BaselineToken("project", "sha256:" + new string('b', 64), "projection",
            "2026-01-01T00:00:00Z", "sha256:" + new string('c', 64));
        var limits = new PhonologyLimits(200, 100);
        var rows = ids.Select((id, index) => new PhonologyMeasuredRow(id,
            new PhonologyGenerationContext.HcXmlEntry("entry-17"), new PhonologyGenerationContext.HcXmlEntry("entry-17"),
            "a-ku-" + id, ["e-ki", "e-ka", "o-ku"], new PhonologyLimits(limits.WorkCap / (ulong)ids.Length + ((ulong)index < limits.WorkCap % (ulong)ids.Length ? 1UL : 0UL), limits.TimeoutMs),
            PhonologyDisposition.Agree, PhonologyCompletion.Complete, [true], "e-ki", null, 1, false, false, ["r1"], ["r1"], ["r1"]) { ParserWork = 1 }).ToArray();
        var measurement = new PhonologyMeasurement(BareHash, [new("WritingSystemStore/ws.ldml", BareHash)],
            new string('e', 64), new string('f', 64), "producer-build", new string('d', 64), BareHash, 1024, limits, 9, rows);
        var assessmentId = "assessment/phonology-budget";
        var record = new NewAssessmentRecord(assessmentId, null, null, "pangloss", "PhonologyExamples",
            ScopeCodec.Write(new StoredScope.PhonologyExamples(revision, limits)), "sha256:scope",
            new AssessmentSubject.PhonologyExamples(revision),
            System.Text.Json.JsonSerializer.Serialize(baseline, MotifJson.CreateOptions()), null, null, "sha256:" + BareHash, null, null, null,
            new AssessmentRecordMaterial.PhonologyExamples(new PhonologyBaselineSource(baseline), limits,
                new PhonologyAssessmentOutcome.Produced(measurement)));
        ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, _) =>
        {
            new AssessmentRepository(database).Record(record);
            return CommandOutcome<string>.Success("ok");
        });
        return assessmentId;
    }

    /// <summary>A saved-file placeholder whose Source index holds <see cref="Places"/> places in MAT 1 and <see cref="Passages"/> Passages.</summary>
    internal static string SourceProject(string root)
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "project.fwdata");
        File.WriteAllText(path, "saved-file-placeholder");
        var project = new ProjectLocator(path, "project");
        using var database = MotifDatabase.OpenOwned(
            ProjectDatabaseCatalog.DatabasePathFor(project), project, MotifSchema.CurrentSchema, MotifProductVersion.Current);
        var folder = Path.Combine(root, project.FieldWorksProjectIdentity + "-source");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "Settings.xml"), "settings-placeholder");
        File.WriteAllText(Path.Combine(folder, "book"), "source-placeholder");
        ScriptureLocalStore.ForInstallation().SetSourcePath(ProjectWorkspaceKey.Compute(project), "WEB", folder);
        var identity = new SourceIndexIdentity(folder, "MAT", "English", "Active", "en",
            ProgressSourceIdentity.Capture(project.FullFwDataPath)!.Serialize(), SourceIndexIdentity.Metadata(folder));
        var state = new SourceIndexState("WEB", "Paratext", Guid.NewGuid().ToString("N"), "digest", identity.Serialize(), "ready",
            ParatextPassages.TokenizerVersion, ParatextPassages.AnchorVersion);
        new SourceIndexRepository(database).Publish(state, [new("MAT 1", "MAT 1", "hash", Places, Places)],
            [new("word", "en", "word", "Word")], Enumerable.Range(1, Places)
                .Select(i => new SourceWordPlace("MAT 1", i, "MAT 1:1#" + i, "MAT 1:1", "Word", "word")));
        using var connection = database.OpenConnection();
        using var insert = connection.CreateCommand();
        insert.CommandText = "WITH RECURSIVE n(i) AS (SELECT 2 UNION ALL SELECT i+1 FROM n WHERE i<" + Passages + ") " +
            "INSERT INTO SourcePassages SELECT 'WEB','PASSAGE ' || printf('%04d', i),'PASSAGE ' || printf('%04d', i) || ' of the long locator','hash',7,5 FROM n;";
        insert.ExecuteNonQuery();
        return path;
    }

    /// <summary>
    /// Reads page after page with no limit, each as the serialized bytes the caller gets and the answer inside them, and asserts every page
    /// fits 8 KB, there is more than one, and the rows named by <paramref name="rowsKey"/> are exactly <paramref name="expected"/>, each once, in order.
    /// </summary>
    internal static void WalkEveryRowOnce(Func<string?, (int Bytes, System.Text.Json.Nodes.JsonNode Answer)> read, string rowsKey,
        Func<System.Text.Json.Nodes.JsonNode, string> idOf, IReadOnlyList<string> expected, int minimumPages = 2)
    {
        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var (bytes, answer) = read(cursor);
            Xunit.Assert.True(bytes <= SIL.Motif.Contract.Query.Subjects.ReadBudget.Bytes, "page " + pages + " is " + bytes + " bytes; "
                + string.Join(", ", answer.AsObject().Select(property => property.Key + "=" + property.Value?.ToJsonString().Length)));
            var rows = answer[rowsKey]!.AsArray();
            Xunit.Assert.NotEmpty(rows);
            seen.AddRange(rows.Select(row => idOf(row!)));
            cursor = answer["nextCursor"]?.GetValue<string>();
            pages++;
            Xunit.Assert.True(pages < expected.Count + 2, "paging does not end");
        }
        while (cursor is not null);
        Xunit.Assert.True(pages >= minimumPages, expected.Count + " rows must need " + minimumPages + " 8 KB pages, not " + pages);
        Xunit.Assert.Equal(expected, seen);
    }
}
