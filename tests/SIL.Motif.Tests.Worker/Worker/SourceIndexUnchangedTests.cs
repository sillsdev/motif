using System.Text;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Core.WritingSystems;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.WritingSystems;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Sources;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Scripture;
using SIL.Motif.Tests.Scripture;
using SIL.Motif.Tests.Scripture.Fixtures;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Sources;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>A refresh rebuilds only when something the Source index reads changed, and never ends in other rows.</summary>
[Collection(LcmCacheParallelCollections.Group0)]
public sealed class SourceIndexUnchangedTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-source-unchanged-");
    private readonly TinyProject _folder = TinyProject.Create();
    private readonly IDisposable _environment;
    private readonly PristineProjectFixture _pristine;
    private readonly LcmCache _cache;
    private readonly SeededText _seeded;
    private readonly MotifDatabase _database;
    private readonly List<string> _textsRead = [];

    public SourceIndexUnchangedTests(PristineProjectFixture pristine)
    {
        _pristine = pristine;
        Directory.CreateDirectory(_root);
        _environment = MotifSettings.Push((MotifSettings.UserDataHome, _root));
        _cache = pristine.NewScratch();
        _seeded = SeededProject.SeedText(_cache, pristine.Seed);
        SeededSourceList.AddList(_cache, new("TINY", "Invented source", "MAT", "Paratext", "English"),
            new("UNBOUND", "Source with no folder", "MAT", "Paratext", "English"));
        Save();
        var project = new ProjectLocator(_cache.ProjectId.Path, _cache.LangProject.Guid.ToString());
        ScriptureLocalStore.ForInstallation().SetSourcePath(ProjectWorkspaceKey.Compute(project), "TINY", _folder.Folder);
        _database = Open("project", project);
        Assert.Equal(JobStatus.Completed, SourceIndexRefresh.Run(_database).Status);
        FieldWorksTextsIndex.TextRead.Value = _textsRead.Add;
    }

    [Fact]
    public void AGrammarOnlyEditRebuildsNothingAndLeavesEveryGenerationCurrent()
    {
        var before = Dump(_database);
        var generations = Generations();
        Edit(() =>
        {
            var services = _cache.ServiceLocator;
            var entry = services.GetInstance<ILexEntryRepository>().GetObject(_pristine.Seed.FirstEntryId);
            entry.LexemeFormOA.Form.set_String(_cache.DefaultVernWs, "motifgrammar");
            entry.SensesOS[0].Gloss.set_String(_cache.DefaultAnalWs, "motifgloss");
            var added = services.GetInstance<ILexEntryFactory>().Create();
            added.LexemeFormOA = services.GetInstance<IMoStemAllomorphFactory>().Create();
            var phonemes = services.GetInstance<IPhPhonemeSetFactory>().Create();
            _cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Add(phonemes);
            phonemes.PhonemesOC.Add(services.GetInstance<IPhPhonemeFactory>().Create());
            services.GetInstance<IPartOfSpeechRepository>().GetObject(_pristine.Seed.PartOfSpeechId)
                .Name.set_String(_cache.DefaultAnalWs, "motifrenamed");
        });

        Assert.Null(SourceIndexRefresh.BuildInForeground(_database));

        Assert.Empty(_textsRead);
        Assert.Equal(before, Dump(_database));
        Assert.NotEqual(generations, Generations());
        Assert.True(SourceIndexRefresh.IsCurrent(_database));
        Assert.Equal(before, FullRebuild());
    }

    [Theory]
    [InlineData("added Text", true)]
    [InlineData("changed baseline text", true)]
    [InlineData("analysis approved at an occurrence", true)]
    [InlineData("analysis disapproved at an occurrence", true)]
    [InlineData("analysis disapproved only", false)]
    [InlineData("deleted wordform", true)]
    [InlineData("changed writing system", true)]
    [InlineData("changed Source list", false)]
    [InlineData("changed Source folder", true)]
    [InlineData("approved Source occurrence", true)]
    [InlineData("rebound Source folder", true)]
    public void AChangeToWhatTheIndexReadsUpdatesItToAFullRebuild(string change, bool rowsChange)
    {
        var before = Dump(_database, withState: false);

        Change(change);
        Assert.Null(SourceIndexRefresh.BuildInForeground(_database));

        Assert.NotEmpty(_textsRead);
        Assert.Equal(rowsChange, before != Dump(_database, withState: false));
        Assert.Equal(FullRebuild(), Dump(_database));
        Assert.True(SourceIndexRefresh.IsCurrent(_database));
    }

    [Fact]
    public void APublicationThatDiesHalfWayLeavesTheLastCompleteIndex()
    {
        var before = Dump(_database, withState: false);
        Change("changed Source folder");
        SourceIndexRepository.Publishing.Value = () => throw new IOException("The disk went away.");

        Assert.NotNull(SourceIndexRefresh.BuildInForeground(_database));

        SourceIndexRepository.Publishing.Value = null;
        Assert.Equal(before, Dump(_database, withState: false));
        Assert.Null(SourceIndexRefresh.BuildInForeground(_database));
        Assert.Equal(FullRebuild(), Dump(_database));
        Assert.NotEqual(before, Dump(_database, withState: false));
    }

    [Fact]
    public void AFolderChangedWhileItsGenerationIsBeingKeptIsRebuilt()
    {
        var before = Dump(_database, withState: false);
        var book = Path.Combine(_folder.Folder, "41MAT.SFM");
        var changed = false;
        SourceIndexIdentity.BeforeReadFile.Value = path =>
        {
            if (changed || path != book) return;
            changed = true;
            Change("changed Source folder");
        };

        Assert.Null(SourceIndexRefresh.BuildInForeground(_database));

        Assert.True(changed);
        Assert.NotEqual(before, Dump(_database, withState: false));
        Assert.Equal(FullRebuild(), Dump(_database));
    }

    [Fact]
    public void ASourceThatCouldNotPublishIsIndexedByTheNextRefresh()
    {
        Change("analysis disapproved only");
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            // As when the Source is new: nothing of it is stored yet.
            command.CommandText = "DELETE FROM SourceWordPlaces WHERE SourceId='TINY';" +
                "DELETE FROM SourcePassages WHERE SourceId='TINY';DELETE FROM SourceWordforms WHERE SourceId='TINY';" +
                "DELETE FROM SourceIndexState WHERE SourceId='TINY';";
            command.ExecuteNonQuery();
        }
        var changed = false;
        SourceIndexRefresh.PassageTokenized.Value = _ =>
        {
            if (changed) return;
            changed = true;
            Change("changed Source folder");
        };
        // The background run, which queues a retry and leaves the other generations as they are.
        Assert.Equal(JobStatus.Failed, SourceIndexRefresh.Run(_database).Status);
        SourceIndexRefresh.PassageTokenized.Value = null;
        Assert.Null(new SourceIndexRepository(_database).ReadState("TINY"));

        Assert.Equal(JobStatus.Completed, SourceIndexRefresh.Run(_database).Status);

        Assert.Equal(FullRebuild(), Dump(_database));
    }

    [Fact]
    public void AReferencedObjectRemovedFromTheFileAloneIsNotSkipped()
    {
        var form = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(_pristine.Seed.FirstEntryId)
            .LexemeFormOA.Guid;
        var path = _database.Project.FullFwDataPath;
        var content = File.ReadAllText(path);
        var from = content.LastIndexOf("<rt ", content.IndexOf($" guid=\"{form:D}\" ownerguid=", StringComparison.Ordinal),
            StringComparison.Ordinal);
        var to = content.IndexOf("</rt>", from, StringComparison.Ordinal) + "</rt>".Length;
        File.WriteAllText(path, content.Remove(from, to - from), new UTF8Encoding(false));

        var failure = SourceIndexRefresh.BuildInForeground(_database);

        // The rebuild runs, finishes with the index ready, and warns about the dangling reference.
        Assert.NotEmpty(_textsRead);
        Assert.Null(failure);
        Assert.True(SourceIndexRefresh.IsCurrent(_database));
        var state = new SourceIndexRepository(_database).ReadState(FieldWorksTextsIndex.SourceId);
        var identity = SourceIndexIdentity.Parse(state!.IdentityJson);
        Assert.Contains(identity!.Warnings!, warning =>
            warning.Contains(form.ToString("D"), StringComparison.OrdinalIgnoreCase) &&
            warning.Contains(SeededProject.TextTitle, StringComparison.Ordinal) &&
            warning.Contains(SeededProject.AnalysedWordForm, StringComparison.Ordinal));
    }

    [Fact]
    public void AGenerationStoredWithoutAnInputDigestIsRebuilt()
    {
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            // As a Motif from before the digest stored it.
            command.CommandText = "UPDATE SourceIndexState SET IdentityJson=json_remove(IdentityJson, '$.InputDigest');";
            command.ExecuteNonQuery();
        }

        Assert.Null(SourceIndexRefresh.BuildInForeground(_database));
        Assert.NotEmpty(_textsRead);
        _textsRead.Clear();
        Assert.Null(SourceIndexRefresh.BuildInForeground(_database));
        Assert.Empty(_textsRead);
    }

    [Fact]
    public void FoldersAreHashedWhileOtherWritersCanWrite()
    {
        var book = Path.Combine(_folder.Folder, "41MAT.SFM");
        Exception? refused = null;
        var tried = false;
        SourceIndexIdentity.BeforeReadFile.Value = path =>
        {
            if (tried || path != book) return;
            tried = true;
            using var connection = _database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandTimeout = 1;
            command.CommandText = "UPDATE SourceIndexState SET Status=Status;";
            refused = Record.Exception(() => command.ExecuteNonQuery());
        };

        Assert.Null(SourceIndexRefresh.BuildInForeground(_database));

        Assert.True(tried);
        Assert.Null(refused);
    }

    private void Change(string change)
    {
        var services = _cache.ServiceLocator;
        var vern = _cache.DefaultVernWs;
        var analysis = services.GetInstance<IWfiWordformRepository>().GetObject(_seeded.AnalysedWordformId)
            .AnalysesOC.Single(each => each.Guid == _seeded.ApprovedAnalysisId);
        var first = services.GetInstance<ISegmentRepository>().GetObject(_seeded.FirstSegmentId);
        var second = services.GetInstance<ISegmentRepository>().GetObject(_seeded.SecondSegmentId);
        switch (change)
        {
            case "added Text":
                SeededProject.SeedText(_cache, _pristine.Seed);
                Save();
                break;
            case "changed baseline text":
                Edit(() =>
                {
                    var paragraph = (IStTxtPara)second.Owner;
                    paragraph.Contents = TsStringUtils.MakeString(paragraph.Contents.Text + " motifmore", vern);
                });
                break;
            case "analysis approved at an occurrence":
                Edit(() => second.AnalysesRS.Replace(0, 1, [analysis]));
                break;
            case "analysis disapproved at an occurrence":
                Edit(() =>
                {
                    first.AnalysesRS.Replace(0, 1, [(IWfiWordform)analysis.Owner]);
                    _cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, Opinions.disapproves);
                });
                break;
            case "analysis disapproved only":
                Edit(() => _cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, Opinions.disapproves));
                break;
            case "deleted wordform":
                Edit(() => analysis.Owner.Delete());
                break;
            case "changed writing system":
                var writingSystem = services.WritingSystems.DefaultVernacularWritingSystem;
                // The seeded word is outside the project's exemplars, so naming its letters makes it eligible.
                var only = new CharacterSetDefinition("main");
                foreach (var letter in SeededProject.AnalysedWordForm) only.Characters.Add(letter.ToString());
                writingSystem.CharacterSets.Clear();
                writingSystem.CharacterSets.Add(only);
                services.WritingSystemManager.Save();
                Save();
                break;
            case "changed Source list":
                Edit(() => ScriptureSourceLookup.FindItem(_cache, "TINY")!.Description
                    .set_String(_cache.DefaultAnalWs, "MAT, GEN"));
                break;
            case "changed Source folder":
                var book = Path.Combine(_folder.Folder, "41MAT.SFM");
                var lines = File.ReadAllLines(book);
                var verse = Array.FindIndex(lines, line => line.StartsWith("\\v ", StringComparison.Ordinal));
                lines[verse] = "\\v 1 motifshorter";
                File.WriteAllLines(book, lines, new UTF8Encoding(false));
                break;
            case "rebound Source folder":
                Change("changed Source folder");
                var moved = Path.Combine(_root, "moved");
                Directory.CreateDirectory(moved);
                foreach (var file in Directory.GetFiles(_folder.Folder))
                    File.Copy(file, Path.Combine(moved, Path.GetFileName(file)));
                ScriptureLocalStore.ForInstallation()
                    .SetSourcePath(ProjectWorkspaceKey.Compute(_database.Project), "TINY", moved);
                break;
            case "approved Source occurrence":
                Approve(analysis);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }
    }

    private void Approve(IWfiAnalysis analysis)
    {
        var place = new SourceIndexRepository(_database).ReadPage("TINY", "MAT 1", 0, 1).Single().Place;
        var passage = ParatextPassages.Read(_folder.Folder).Single(each => each.Locator == "MAT 1");
        var verse = SourceApprovals.VerseFingerprints(passage)[ScriptureApprovalDocument.VerseOf(place.Anchor)];
        Edit(() =>
        {
            var store = ScriptureApprovalStore.For(_cache);
            var source = ScriptureSourceLookup.FindItem(_cache, "TINY")!;
            store.RequireSource(source);
            store.RequireField();
            var (item, blob) = store.Own(source, "MAT 1", Guid.NewGuid(), create: true)!.Value;
            blob.Set(new(place.Anchor, new(analysis.Guid, verse, place.Surface,
                ScriptureApprovalFields.Signature(analysis)), "1", []));
            store.Write(item, blob);
        });
    }

    private void Edit(Action change)
    {
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () => change());
        Save();
    }

    private void Save() => new FwDataProjectLoader().SavePrivate(_cache);

    private MotifDatabase Open(string name, ProjectLocator project) =>
        MotifDatabase.OpenOwned(Path.Combine(_root, name + ".motif.db"), project, MotifSchema.CurrentSchema, new Version(1, 0));

    private string FullRebuild()
    {
        using var fresh = Open("full-" + Guid.NewGuid().ToString("N"), _database.Project);
        var observed = FieldWorksTextsIndex.TextRead.Value;
        Assert.Equal(JobStatus.Completed, SourceIndexRefresh.Run(fresh).Status);
        FieldWorksTextsIndex.TextRead.Value = observed;
        return Dump(fresh);
    }

    private string Generations()
    {
        var repository = new SourceIndexRepository(_database);
        return repository.ReadState(FieldWorksTextsIndex.SourceId)!.Generation + repository.ReadState("TINY")!.Generation;
    }

    // Every stored row, without what names one publication or one save of the file rather than its content.
    private static string Dump(MotifDatabase database, bool withState = true)
    {
        var text = new StringBuilder();
        using var connection = database.OpenConnection();
        var queries = new List<string>
        {
            "SELECT * FROM SourcePassages ORDER BY SourceId, PassageId;",
            "SELECT * FROM SourceWordforms ORDER BY SourceId, WordformKey;",
            "SELECT * FROM SourceWordPlaces ORDER BY SourceId, PassageId, Ordinal;",
        };
        if (withState)
            queries.Add("SELECT SourceId, Kind, SourceDigest, Status, TokenizerVersion, AnchorVersion, " +
                "json_remove(IdentityJson, '$.InputDigest', '$.ProjectIdentityJson', '$.Files') FROM SourceIndexState ORDER BY SourceId;");
        foreach (var query in queries)
        {
            using var command = connection.CreateCommand();
            command.CommandText = query;
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                var values = new object[rows.FieldCount];
                rows.GetValues(values);
                text.AppendJoin('|', values).Append('\n');
            }
        }
        return text.ToString();
    }

    public void Dispose()
    {
        FieldWorksTextsIndex.TextRead.Value = null;
        SourceIndexIdentity.BeforeReadFile.Value = null;
        SourceIndexRefresh.PassageTokenized.Value = null;
        SourceIndexRepository.Publishing.Value = null;
        _database.Dispose();
        _cache.Dispose();
        _environment.Dispose();
        _folder.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
