using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Tests.Scripture.Fixtures;

/// <summary>Projects holding far more rows than three 8 KB pages, for the serialized-output tests of the reads of #398 slice C.</summary>
internal static class GroupCReadSeeds
{
    internal const int Texts = 150;
    internal const int Jobs = 150;
    internal const int Documents = 150;
    internal const int Sources = 120;

    /// <summary>A project with <see cref="Texts"/> Texts and a captured Baseline; the Text ids in the order the inventory lists them.</summary>
    internal static (string Path, IReadOnlyList<string> TextIds) TextProject(PristineProjectFixture pristine, string root)
    {
        using var cache = pristine.NewScratch();
        var services = cache.ServiceLocator;
        var made = new List<(Guid Id, string Title)>();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            for (var index = 0; index < Texts; index++)
            {
                var text = services.GetInstance<ITextFactory>().Create();
                var title = "Text number " + index.ToString("D3") + " " + new string('t', 30);
                text.Name.set_String(cache.DefaultAnalWs, title);
                var contents = services.GetInstance<IStTextFactory>().Create();
                text.ContentsOA = contents;
                var paragraph = services.GetInstance<IStTxtParaFactory>().Create();
                contents.ParagraphsOS.Add(paragraph);
                paragraph.Contents = TsStringUtils.MakeString("word" + index, cache.DefaultVernWs);
                made.Add((text.Guid, title));
            }
        });
        new FwDataProjectLoader().SavePrivate(cache);
        var path = cache.ProjectId.Path;
        Directory.CreateDirectory(root);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
        if (!captured.Succeeded) throw new InvalidOperationException(captured.Refusal?.Message);
        return (path, made.OrderBy(text => text.Title, StringComparer.CurrentCultureIgnoreCase).Select(text => text.Id.ToString()).ToArray());
    }

    /// <summary>A placeholder project holding <see cref="Jobs"/> queued jobs, known to the machine registry under <paramref name="machineRoot"/>.</summary>
    internal static (string Path, IReadOnlyList<string> JobIds) JobProject(string root, string machineRoot)
    {
        var path = Placeholder(root);
        var project = new ProjectLocator(path, "project");
        var key = ProjectWorkspaceKey.Compute(project);
        using (var machine = MachineDatabase.Open(machineRoot))
            new KnownProjectRegistry(machine).Record(key, path, DateTimeOffset.UtcNow);
        using var database = MotifDatabase.OpenOwned(
            ProjectDatabaseCatalog.DatabasePathFor(project), project, MotifSchema.CurrentSchema, MotifProductVersion.Current);
        var jobs = new JobRepository(database);
        var ids = Enumerable.Range(0, Jobs).Select(index => "job-c-" + Guid.NewGuid().ToString("N")).ToArray();
        foreach (var id in ids)
            jobs.Create(id, key, "trial", "{}", JobTimestamp.FormatUtc(DateTimeOffset.UtcNow));
        return (path, ids);
    }

    /// <summary>Takes one job out of the active queue, as a finishing runner does between a reader's pages.</summary>
    internal static void LeaveQueue(string path, string jobId)
    {
        var project = new ProjectLocator(path, "project");
        using var database = MotifDatabase.OpenOwned(
            ProjectDatabaseCatalog.DatabasePathFor(project), project, MotifSchema.CurrentSchema, MotifProductVersion.Current);
        new JobRepository(database).Transition(jobId, SIL.Motif.Contract.Jobs.JobStatus.Cancelled);
    }

    /// <summary>A project whose Source list holds a word-list Source with a 30 KB path and filter beside a small one, with a captured Baseline.</summary>
    internal static string HugePathSourceProject(PristineProjectFixture pristine, string root)
    {
        using var cache = pristine.NewScratch();
        SeededSourceList.AddList(cache,
            [new SeededSourceList.Item("BIG", "Big", "", "word-list", null, null, new string('p', 30_000), "origin", "CC0", new string('f', 30_000)),
             new SeededSourceList.Item("SMALL", "Small", "", "word-list", null, null, "small", "origin", "CC0", null)]);
        new FwDataProjectLoader().SavePrivate(cache);
        var path = cache.ProjectId.Path;
        Directory.CreateDirectory(root);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
        if (!captured.Succeeded) throw new InvalidOperationException(captured.Refusal?.Message);
        return path;
    }

    /// <summary>A project whose corpus Source holds three Documents, the middle one titled with 30 KB of text, with a captured Baseline.</summary>
    internal static (string Path, IReadOnlyList<string> DocumentIds) HugeRowSourceProject(PristineProjectFixture pristine, string root)
    {
        using var cache = pristine.NewScratch();
        SeededSourceList.AddList(cache, [new SeededSourceList.Item("NOTES", "Notes", "", "corpus", null, null, "notes", "Field notes", "CC0", null)]);
        new FwDataProjectLoader().SavePrivate(cache);
        var path = cache.ProjectId.Path;
        Directory.CreateDirectory(root);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
        if (!captured.Succeeded) throw new InvalidOperationException(captured.Refusal?.Message);
        var added = CorpusCommands.AddCorpus(new AddCorpusRequest(path, MotifProductVersion.CurrentText, "NOTES", "Corpus", null, null,
            LicenceCapabilities.Unknown(), "whitespace-and-punctuation", "1", null));
        if (!added.Succeeded) throw new InvalidOperationException(added.Refusal?.Message);
        var documents = new[] { "doc1", "doc2", "doc3" };
        foreach (var id in documents)
        {
            AddDocument(path, "NOTES", id, id == "doc2" ? new string('T', 30_000) : "Document " + id, "some text for " + id);
        }
        return (path, documents);
    }

    /// <summary>A project whose Source list holds a Corpus of <see cref="Documents"/> Documents and <see cref="Sources"/> more Sources, with a captured Baseline.</summary>
    internal static (string Path, IReadOnlyList<string> DocumentIds, IReadOnlyList<string> SourceIds) SourceProject(PristineProjectFixture pristine, string root)
    {
        using var cache = pristine.NewScratch();
        var items = new List<SeededSourceList.Item> { new("NOTES", "Notes", "", "corpus", null, null, "notes", "Field notes", "CC0", null) };
        items.AddRange(Enumerable.Range(0, Sources).Select(index => new SeededSourceList.Item("S" + index.ToString("D3"),
            "Source number " + index + " " + new string('n', 40), "MAT 1", "Paratext", "English")));
        SeededSourceList.AddList(cache, [.. items]);
        new FwDataProjectLoader().SavePrivate(cache);
        var path = cache.ProjectId.Path;
        Directory.CreateDirectory(root);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
        if (!captured.Succeeded) throw new InvalidOperationException(captured.Refusal?.Message);
        var added = CorpusCommands.AddCorpus(new AddCorpusRequest(path, MotifProductVersion.CurrentText, "NOTES", "Corpus", null, null,
            LicenceCapabilities.Unknown(), "whitespace-and-punctuation", "1", null));
        if (!added.Succeeded) throw new InvalidOperationException(added.Refusal?.Message);
        var documents = Enumerable.Range(0, Documents).Select(index => "doc" + index.ToString("D3")).ToArray();
        foreach (var id in documents)
        {
            AddDocument(path, "NOTES", id, "Document " + id + " " + new string('d', 40), "some text for " + id);
        }
        return (path, documents, items.Select(item => item.Id).Order(StringComparer.Ordinal).ToArray());
    }

    private static void AddDocument(string path, string corpusId, string documentId, string title, string text)
    {
        var project = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
        using var database = MotifDatabase.OpenOwned(
            ProjectDatabaseCatalog.DatabasePathFor(project), project, MotifSchema.CurrentSchema, new Version(1, 0));
        var store = CorpusCommands.StoreFor(database);
        store.Save(store.Load(corpusId)!.With(new CorpusDocument(documentId, title, new DocumentSource.Paste(), text,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text))), DateTimeOffset.UtcNow)));
    }

    /// <summary>A call-log folder of many tools, lanes and sessions, so the summary needs several pages.</summary>
    internal static string ActivityLog(string root)
    {
        var folder = Path.Combine(root, "calls");
        Directory.CreateDirectory(folder);
        var lines = new List<string>();
        for (var tool = 0; tool < 150; tool++)
            for (var call = 0; call < 2; call++)
                lines.Add(JsonSerializer.Serialize(new { tool = "tool" + tool.ToString("D3"), outcome = "ok", lane = "lane" + tool,
                    session = "session" + tool, argHash = "hash", ts = "2026-12-01T10:00:00Z" }));
        File.WriteAllLines(Path.Combine(folder, "calls-2026-12-01.jsonl"), lines);
        return folder;
    }

    /// <summary>A project path that holds only a placeholder file, for a read that needs a project argument and nothing in it.</summary>
    internal static string PlaceholderProject(string root) => Placeholder(root);

    private static string Placeholder(string root)
    {
        var folder = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "project.fwdata");
        File.WriteAllText(path, "saved-file-placeholder");
        return path;
    }

    /// <summary>The rows of one activity page, from every list and table, named by section and key.</summary>
    internal static IEnumerable<string> ActivityRows(System.Text.Json.Nodes.JsonNode page)
    {
        foreach (var (section, node) in page.AsObject())
        {
            if (node is System.Text.Json.Nodes.JsonArray array && section is "repeats" or "neverCalledVerbs" or "neverCalledDefaultTools")
                foreach (var row in array) yield return section + " " + row!.ToJsonString();
            else if (node is System.Text.Json.Nodes.JsonObject table && section is "byTool" or "refusalsByCode" or "byLane" or "bySession"
                or "byProfile" or "bySurface" or "byLaneTool" or "repeatsByLaneHour")
                foreach (var pair in table) yield return section + " " + pair.Key;
        }
    }
}
