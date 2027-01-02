using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using SIL.LCModel.Core.WritingSystems;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Grammar;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract;
using SIL.Motif.Host;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Projects;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Scripture;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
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

    // A real project file whose default vernacular writing system declares these Valid Characters.
    private string PutProject(string path, string declared = "")
    {
        var copy = pristine.CopyProjectFile();
        var tag = FwDataIdentityReader.Read(copy).WritingSystems.First(ws => ws.Kind == WritingSystemKind.Vernacular && ws.IsDefault).Id;
        File.Copy(copy, path, overwrite: true);
        var store = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, "WritingSystemStore")).FullName;
        FwDataProjectLoader.Init();
        var definition = new CoreWritingSystemDefinition(tag);
        if (declared.Length > 0)
        {
            var main = new CharacterSetDefinition("main");
            foreach (var mark in declared) main.Characters.Add(mark.ToString());
            definition.CharacterSets.Add(main);
        }
        new LdmlDataMapper(new WritingSystemFactory()).Write(Path.Combine(store, tag + ".ldml"), definition, null);
        return tag;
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

    [Theory]
    [InlineData("\u2019")]
    [InlineData("'")]
    [InlineData("")]
    public void ComposeAuthorTextAndQueryWordsSplitTheSameLineIntoTheSameWords(string declared)
    {
        const string line = "1990\u2019da 1990'da Ankara\u2019da Ankara'da 2nd isa\u2019n\u0131n \u2018ev\u2019 evler\u2019 \u2019saat \"ev\" 'ev'";
        var caseRoot = Directory.CreateDirectory(Path.Combine(_root, "parity-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        var project = Path.Combine(caseRoot, "parity.fwdata");
        var ws = PutProject(project, declared);
        var folder = Directory.CreateDirectory(Path.Combine(caseRoot, "texts")).FullName;
        File.WriteAllText(Path.Combine(folder, "a.txt"), line, Encoding.UTF8);

        var query = CorpusQueryCommand.Forms(new CorpusFormsRequest(folder, "form ~ \".*\"", ProjectPath: project), TestActors.Person);
        Assert.True(query.Succeeded, query.Refusal?.Message);
        var folderForms = query.Value!.Rows.Select(row => row.Form).Order(StringComparer.Ordinal).ToArray();

        const string draft = "parity-text";
        Assert.True(ProposalCommands.New(new(project, "0.1.0", draft, "Parity test"), TestActors.Person).Succeeded);
        var composed = ProposalCommands.ComposeIntent(new ComposeIntentRequest(project, "0.1.0", draft, "compose-author-text",
            JsonSerializer.Serialize(new
            {
                title = "Parity", ws,
                paragraphs = new[] { new { segments = new[] { new { text = line.Normalize(NormalizationForm.FormD) } } } },
            })), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        using var database = ProjectMotifDatabase.Open(project);
        var ops = ProposalCommands.DeserializeDraft(new ProposalRepository(database).GetDraft(draft).ProposalJson!).Operations;
        var createdForms = ops.Where(op => op.Kind == LangProjectWordformsOperationKinds.Create)
            .ToDictionary(op => op.EntityId!, op => op.After!["text"].GetString()!, StringComparer.Ordinal);
        var textOp = ops.Single(op => op.Kind == LangProjectTextsOperationKinds.Create).After!;
        var textForms = textOp["paragraphs"][0].GetProperty("segments")[0].GetProperty("words").EnumerateArray()
            .Select(id => createdForms[id.GetString()!])
            .Select(form => CorpusWordList.Normalize(form, foldCase: false))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(folderForms, textForms);
        if (declared == "\u2019")
        {
            Assert.Contains("1990\u2019da", folderForms);
            Assert.Contains("Ankara\u2019da", folderForms);
            Assert.Contains("2nd", folderForms);
            Assert.Contains("isa\u2019n\u0131n", folderForms);
            Assert.Contains("ev\u2019", folderForms);
            Assert.Contains("evler\u2019", folderForms);
            Assert.Contains("\u2019saat", folderForms);
            Assert.Contains("U+2019", query.Value.Corpus.Splitting, StringComparison.Ordinal);
            Assert.Contains("word edge", query.Value.Corpus.Splitting, StringComparison.Ordinal);
        }
        else if (declared == "'")
        {
            Assert.Contains("Ankara'da", folderForms);
            Assert.Contains("'ev'", folderForms);
            Assert.Contains("U+0027", query.Value.Corpus.Splitting, StringComparison.Ordinal);
            Assert.Contains("word edge", query.Value.Corpus.Splitting, StringComparison.Ordinal);
        }
    }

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
        Assert.Equal(CorpusWordList.FromProject, (string)answer.Value["corpus"]!["writingSystemSource"]!);
        Assert.Contains(answer.Value["warnings"]!.AsArray().Select(w => w!.GetValue<string>()),
            w => w.Contains("U+0027", StringComparison.Ordinal));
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

        var cold = new GuideClaimCheck.Seams(Catalog: seams.Catalog, Forms: (_, _) =>
            CommandOutcome<CorpusFormsResponse>.Refused(RealizesParseIndexCache.ColdRefusal("index")));
        var (notBuilt, findings) = GuideClaimCheck.Check([source], project, true, TimeSpan.FromSeconds(60), TestActors.Person, null, null, false, cold, null, null);
        Assert.Contains($"motif guide check --project '{project}' --build --claims",
            Assert.Single(notBuilt).Message + string.Join(" ", findings.Select(finding => finding.Message)), StringComparison.Ordinal);
    }

    // Follows what a cold block prints: the words after the change of folder, run as the command line runs them.
    [Fact]
    public void TheCommandAColdGuideBlockPrintsMakesThatBlockWarm()
    {
        var project = Project();
        PutFolder(_root);
        File.WriteAllText(Path.Combine(_root, "grammar.json"), "grammar");
        const string line = Line + " --at file:grammar.json --where 'readings > 0'";
        var builder = new GuideEvidenceRunnerTests.Recorded(string.Join("\n", Words.Select(word =>
            GuideEvidenceRunnerTests.Line(word, false, word))) + "\n");
        var cache = Path.Combine(_root, "cache");
        GuideEvidenceResult Block() => GuideEvidenceRunner.Evaluate(line, _root, project, TestActors.Person, null, default, builder, cache);

        var cold = Block();
        Assert.Equal(GuideEvidenceStatus.ColdIndex, cold.Status);
        var printed = cold.BuildCommand![(cold.BuildCommand!.IndexOf(" && ", StringComparison.Ordinal) + 4)..];
        Assert.True(QueryRunLine.TryParseRun(printed, out var parsed, out var refusal), refusal?.Message);
        var run = CorpusQueryCommand.Forms(CorpusRunLine.Resolve(parsed.Corpus!, _root), TestActors.Person, null, default, builder, cache);
        Assert.True(run.Succeeded, run.Refusal?.Message);
        var warm = Block();

        Assert.True(warm.Status == GuideEvidenceStatus.Ready, warm.Message);
    }

    [Fact]
    public void TheAnswerNamesWhereTheWritingSystemCameFrom()
    {
        var project = Project();
        var folder = PutFolder(_root);
        CorpusSummary Read() => CorpusQueryCommand.Forms(new CorpusFormsRequest(folder, "form ~ \".\"", ProjectPath: project),
            TestActors.Person).Value!.Corpus;

        var own = Read();
        Directory.Delete(Path.Combine(Path.GetDirectoryName(project)!, "WritingSystemStore"), true);
        // A tag neither store holds, so only the language's standard definition is left.
        var tag = "qaa-x-" + Guid.NewGuid().ToString("N")[..8];
        var xml = XDocument.Load(project, LoadOptions.PreserveWhitespace);
        foreach (var held in xml.Descendants().Where(element => element.Name.LocalName is "CurVernWss" or "VernWss"))
            held.Elements().Single().Value = tag;
        xml.Save(project, SaveOptions.DisableFormatting);
        var standard = Read();

        Assert.Equal(CorpusWordList.FromProject, own.WritingSystemSource);
        Assert.DoesNotContain("standard definition", own.Splitting, StringComparison.Ordinal);
        Assert.Equal(CorpusWordList.FromStandardDefinition, standard.WritingSystemSource);
        Assert.Contains("another computer may hold differently", standard.Splitting, StringComparison.Ordinal);
    }

    [Fact]
    public void AttestedCountsOverAFolderWithNoProjectSayTheSplitIsApproximate()
    {
        var folder = PutFolder(_root);

        var counted = AllomorphAttestation.Collect(null, "file:" + Project(), "corpus:" + folder, ReadSubjects.Entries, TestActors.Person, default,
            request => CorpusQueryCommand.Forms(request with { ReadParse = false, WithParse = false, At = null }, TestActors.Person,
                (string?)null, default, (Action<string>?)null));

        Assert.True(counted.Succeeded, counted.Refusal?.Message);
        Assert.Contains(CorpusWordList.ApproximateSplitting, counted.Value!.Header["limitations"]!.AsArray().Select(note => (string?)note));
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
