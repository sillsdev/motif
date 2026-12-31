using SIL.LCModel.Core.WritingSystems;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Grammar;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract;
using SIL.Motif.Host;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Projects;
using SIL.Motif.Scripture;
using SIL.Motif.Tests.TestFixtures;
using SIL.WritingSystems;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Each command that reads a folder Source splits it with the project's writing system. The project declares no Valid
/// Characters, so FieldWorks parts the word at its apostrophe, which the reading without a project does not.
/// </summary>
public sealed class FieldWorksWordSplittingCallerTests(PristineProjectFixture pristine) : IClassFixture<PristineProjectFixture>, IDisposable
{
    private const string Text = "ev'de";
    private static readonly string[] Words = ["ev", "de"];
    private readonly string _root = Directory.CreateTempSubdirectory("fw-split-callers").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // A real project file at the given path, with a default vernacular writing system that declares nothing.
    private void PutProject(string path)
    {
        var copy = pristine.CopyProjectFile();
        var tag = FwDataIdentityReader.Read(copy).WritingSystems.First(ws => ws.Kind == WritingSystemKind.Vernacular && ws.IsDefault).Id;
        File.Copy(copy, path, overwrite: true);
        var store = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, "WritingSystemStore")).FullName;
        FwDataProjectLoader.Init();
        new LdmlDataMapper(new WritingSystemFactory()).Write(Path.Combine(store, tag + ".ldml"), new CoreWritingSystemDefinition(tag), null);
    }

    private static string PutFolder(string parent)
    {
        var folder = Directory.CreateDirectory(Path.Combine(parent, "texts")).FullName;
        File.WriteAllText(Path.Combine(folder, "a.txt"), Text);
        return folder;
    }

    private string Project()
    {
        var path = Path.Combine(_root, "split.fwdata");
        PutProject(path);
        return path;
    }

    private static Func<string, CommandOutcome<IReadOnlyList<SourceListEntry>>> Declared(string folder) =>
        _ => CommandOutcome<IReadOnlyList<SourceListEntry>>.Success(
            [new SourceListEntry("T1", "Texts", SourceKind.WordList, "", "", null, null, Path: folder)]);

    [Fact]
    public void QueryWordsSplitsAFolderAsTheProjectDoes()
    {
        var outcome = CorpusQueryCommand.Forms(new CorpusFormsRequest(PutFolder(_root), "form ~ \".*\"", ProjectPath: Project()),
            TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(Words.Order(), outcome.Value!.Rows.Select(row => row.Form).Order());
        Assert.Contains("U+0027", outcome.Value.Corpus.Splitting, StringComparison.Ordinal);
    }

    [Fact]
    public void QueryWordsPairsWarnsOfTheMarkThatPartedAWord()
    {
        var answer = SubjectQueryCommand.Run(new SubjectQueryRequest(Project(), "words", In: "corpus:" + PutFolder(_root),
            Pair: "suffix"), TestActors.Person);

        Assert.True(answer.Succeeded, answer.Refusal?.Message);
        Assert.Contains("U+0027", (string)answer.Value!["corpus"]!["splitting"]!, StringComparison.Ordinal);
    }

    [Fact]
    public void ATrialsSourcesSplitAFolderAsTheProjectDoes()
    {
        var project = Project();

        var read = AffectedRunner.SourcesOf(project, Declared(PutFolder(_root)));

        Assert.True(read.Succeeded, read.Refusal?.Message);
        Assert.Equal(Words.Order(), Assert.Single(read.Value!).Forms.Order());
    }

    [Fact]
    public void CoverageParsesAFolderSplitAsTheProjectDoes()
    {
        var project = Project();
        var builder = new Asked();
        var notices = new List<string>();

        var outcome = CoverageParse.Load(project, "none", new HashSet<string>(), () => builder, Path.Combine(_root, "cache"), notices.Add,
            CancellationToken.None, _ => CommandOutcome<ResolvedCorpus>.Success(new ResolvedCorpus(PutFolder(_root), ["T1"])));

        Assert.True(builder.Words is not null, outcome.Refusal?.Message);
        Assert.Equal(Words.Order(), builder.Words!.Order());
        Assert.Contains(notices, notice => notice.Contains("U+0027", StringComparison.Ordinal));
    }

    [Fact]
    public void GrammarProgressReadsAFolderSplitAsTheProjectDoesAndRecordsTheRule()
    {
        using var fixture = new OverviewMeasuresFixture(_root, new Dictionary<string, int> { ["z"] = 1 }, setDefaultSelection: false);
        PutProject(fixture.FwDataPath);
        var folder = PutFolder(Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(fixture.FwDataPath)!, "corpora")).FullName);
        var sources = Declared(folder)(fixture.FwDataPath).Value!;

        var list = ProjectStoreCommand.Run(fixture.FwDataPath, MotifProductVersion.CurrentText, (database, project) =>
            CommandOutcome<GrammarCoverage.WordList>.Success(GrammarCoverage.ReadList(database, project, sources)!));

        Assert.True(list.Succeeded, list.Refusal?.Message);
        Assert.Equal(Words.Order(), list.Value!.Words.Order());
        Assert.Equal(CorpusWordList.FolderSplitting, list.Value.Splitting);
    }

    private const string Line = "motif query words --in corpus:texts";

    [Fact]
    public void AGuideQueryBlockSplitsAFolderAsTheProjectDoes()
    {
        var project = Project();
        PutFolder(_root);
        var query = new GuideQueryDefinition("words", "Words", Line, [], null, default!);

        var checkedBlock = GuideEvidenceRunner.Evaluate(Line, _root, project, TestActors.Person);
        var saved = GdrTableCommands.LiveTable(query, project, TestActors.Person, null, default);

        foreach (var evidence in new[] { checkedBlock, saved })
        {
            Assert.True(evidence.Status == GuideEvidenceStatus.Ready, evidence.Message);
            Assert.Equal(Words.Length, evidence.Table!.Types);
        }
    }

    [Fact]
    public void AGuideClaimAndItsRemainderSplitAFolderAsTheProjectDoes()
    {
        var project = Project();
        PutFolder(_root);
        var blocks = GuideQueryBlocks.Parse($"```motif-query\nid: words\ntitle: Words\nrun: {Line} --where 'form ~ \".\"'\n```\n\n" +
            "```motif-claim\nid: any\nsays: Words.\nwords: words\nexpect: form ~ \".\"\n```");
        var source = new GdrClaimSource("GDR-1", null, Assert.Single(blocks.Claims), blocks.Queries.Single(), [], [], []);
        var read = new List<string[]>();
        var seams = new GuideClaimCheck.Seams(Catalog: MorphCatalog.From(Array.Empty<(string, string, string)>()), Forms: (request, token) =>
        {
            // The words are what is under test, so all of them are listed and no grammar is asked to parse them.
            var listed = CorpusQueryCommand.Forms(request with { Where = null, Limit = 500, ParseAllWords = false }, TestActors.Person,
                (string?)null, token, (Action<string>?)null);
            read.Add([.. listed.Value!.Rows.Select(row => row.Form!).Order()]);
            return CorpusQueryCommand.Forms(request with { ParseAllWords = false }, TestActors.Person, (string?)null, token, (Action<string>?)null);
        });

        var (runs, _) = GuideClaimCheck.Check([source], project, true, TimeSpan.FromSeconds(60), TestActors.Person, null, null, false, seams, null, null);
        var claimReads = read.Count;
        GuideClaimCheck.Remainder([source], runs, project, TimeSpan.FromSeconds(60), TestActors.Person, null, false, null, seams);

        Assert.True(claimReads > 0 && read.Count > claimReads, $"the claim read {claimReads} times and the remainder {read.Count - claimReads}");
        Assert.All(read, forms => Assert.Equal(Words.Order(), forms));
    }

    private sealed class Asked : IRealizesIndexBuilder
    {
        public IReadOnlyList<string>? Words { get; private set; }

        public string Identity => "sha256:" + new string('0', 64);

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            Words = words;
            throw new RealizesIndexException("only the words are wanted");
        }
    }
}
