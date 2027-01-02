using System.Text;
using System.Xml.Linq;
using SIL.LCModel.Utils;
using SIL.LCModel.Core.WritingSystems;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Projects;
using SIL.Motif.Tests.TestFixtures;
using SIL.WritingSystems;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[CollectionDefinition("FieldWorks word splitting", DisableParallelization = true)]
public sealed class FieldWorksWordSplittingCollection;

/// <summary>A folder read with a project splits words as FieldWorks does for that project's Valid Characters.</summary>
[Collection(Name)]
public sealed class FieldWorksWordSplittingTests(PristineProjectFixture pristine) : IClassFixture<PristineProjectFixture>, IDisposable
{
    // A project save moves the shared store's files aside for a moment, so a test that keeps one there runs alone.
    private const string Name = "FieldWorks word splitting";

    private readonly string _folder = Directory.CreateTempSubdirectory("fw-split").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private static CoreWritingSystemDefinition WritingSystem(string tag, string declared)
    {
        FwDataProjectLoader.Init();
        var definition = new CoreWritingSystemDefinition(tag);
        if (declared.Length > 0)
        {
            var main = new CharacterSetDefinition("main");
            foreach (var mark in declared) main.Characters.Add(mark.ToString());
            definition.CharacterSets.Add(main);
        }
        return definition;
    }

    // A real project whose default vernacular writing system declares these Valid Characters on disk.
    private string Project(string declared)
    {
        var path = pristine.CopyProjectFile();
        var tag = FwDataIdentityReader.Read(path).WritingSystems.First(ws => ws.Kind == WritingSystemKind.Vernacular && ws.IsDefault).Id;
        var file = Path.Combine(Path.GetDirectoryName(path)!, "WritingSystemStore", tag + ".ldml");
        new LdmlDataMapper(new WritingSystemFactory()).Write(file, WritingSystem(tag, declared), null);
        return path;
    }

    [Theory]
    [InlineData("1990\u2019da", "", "1990|da")]
    [InlineData("1990\u2019da", "'", "1990|da")]
    [InlineData("1990\u2019da", "\u2019", "1990\u2019da")]
    [InlineData("1990'da", "", "1990|da")]
    [InlineData("1990'da", "\u2019", "1990|da")]
    [InlineData("1990'da", "'", "1990'da")]
    [InlineData("2nd", "", "2nd")]
    [InlineData("2nd", "\u2019", "2nd")]
    [InlineData("2nd", "'", "2nd")]
    [InlineData("1990", "", "1990")]
    [InlineData("1990", "\u2019", "1990")]
    [InlineData("1990", "'", "1990")]
    [InlineData("3.5 1,000", "", "3|5|1|000")]
    [InlineData("Ankara\u2019da", "", "Ankara|da")]
    [InlineData("Ankara\u2019da", "'", "Ankara|da")]
    [InlineData("Ankara\u2019da", "\u2019", "Ankara\u2019da")]
    [InlineData("Ankara'da", "", "Ankara|da")]
    [InlineData("Ankara'da", "\u2019", "Ankara|da")]
    [InlineData("Ankara'da", "'", "Ankara'da")]
    [InlineData("\u2018ev\u2019", "\u2019", "ev\u2019")]
    [InlineData("'ev'", "'", "'ev'")]
    [InlineData("az-\u00e7ok", "", "az|\u00e7ok")]
    [InlineData("az-\u00e7ok", "\u2019", "az|\u00e7ok")]
    [InlineData("az-\u00e7ok", "'", "az|\u00e7ok")]
    [InlineData("az-\u00e7ok", "-", "az-\u00e7ok")]
    [InlineData("a - b", "-", "a|-|b")]
    [InlineData("a^b", "", "a^b")]
    public void TheWordsAreThoseFieldWorksFinds(string text, string declared, string expected)
    {
        var split = FieldWorksWordSplitter.Of(WritingSystem("tr", declared));

        foreach (var input in new[] { text.Normalize(NormalizationForm.FormC), text.Normalize(NormalizationForm.FormD) })
            Assert.Equal(expected.Split('|'), split(input).Select(word => CorpusWordList.Normalize(word, foldCase: false)).ToArray());
    }

    [Fact]
    public void AFolderIsCountedInThoseWords()
    {
        var texts = Directory.CreateDirectory(Path.Combine(_folder, "texts")).FullName;
        File.WriteAllText(Path.Combine(texts, "a.txt"), "2nd Ankara'da\n2ND \u00e7ok", new UTF8Encoding(true));

        var list = CorpusWordList.Load(texts, FieldWorksWordSplitter.For(Project("'"), new CorpusOptions(FoldCase: true)));

        Assert.Equal([("2nd", 2L), ("ankara'da", 1L), ("\u00e7ok", 1L)], list.Words.Select(word => (word.Form, word.Tokens)));
    }

    [Fact]
    public void AWordListGivesTheSameWordsWithAProjectAsWithout()
    {
        var path = Path.Combine(_folder, "words.tsv");
        File.WriteAllText(path, "1990\u2019da\t3\nAnkara'da\t2\naz-\u00e7ok\t1\n'ev'\t4\nda\t5\n");

        var with = CorpusWordList.Load(path, FieldWorksWordSplitter.For(Project("'"), new CorpusOptions()));

        Assert.Equal(CorpusWordList.Load(path).Words, with.Words);
    }

    [Fact]
    public void EachUndeclaredMarkThatPartsAWordIsWarnedOfOnceForTheWholeRead()
    {
        var project = Project("");
        var texts = Directory.CreateDirectory(Path.Combine(_folder, "texts")).FullName;
        var more = Directory.CreateDirectory(Path.Combine(_folder, "more")).FullName;
        File.WriteAllText(Path.Combine(texts, "a.txt"), "ev'de ev\u2019de ev\u02BCde bir-iki 'son' - x");
        File.WriteAllText(Path.Combine(texts, "b.txt"), "ev\u2019de");
        File.WriteAllText(Path.Combine(more, "c.txt"), "ev\u2019de");

        var list = CorpusWordList.LoadMany([texts, more], FieldWorksWordSplitter.For(project, new CorpusOptions()), out _);

        Assert.Collection(list.Warnings,
            warning => Assert.Contains("U+0027 (') between letters or digits 1 time,", warning, StringComparison.Ordinal),
            warning => Assert.Contains("U+002D (-) between letters or digits 1 time,", warning, StringComparison.Ordinal),
            warning => Assert.Contains("U+2019 (\u2019) between letters or digits 3 times,", warning, StringComparison.Ordinal));
    }

    [Fact]
    public void AMarkThatPartsANumberFromItsEndingIsWarnedOfToo()
    {
        var texts = Directory.CreateDirectory(Path.Combine(_folder, "texts")).FullName;
        File.WriteAllText(Path.Combine(texts, "a.txt"), "1990'da 1990\u2019da A2-b");

        var list = CorpusWordList.Load(texts, FieldWorksWordSplitter.For(Project(""), new CorpusOptions()));

        Assert.Collection(list.Warnings,
            warning => Assert.Contains("U+0027 (') between letters or digits 1 time,", warning, StringComparison.Ordinal),
            warning => Assert.Contains("U+002D (-) between letters or digits 1 time,", warning, StringComparison.Ordinal),
            warning => Assert.Contains("U+2019 (\u2019) between letters or digits 1 time,", warning, StringComparison.Ordinal));
    }

    [Fact]
    public void ADeclaredMarkIsNotWarnedOf()
    {
        var texts = Directory.CreateDirectory(Path.Combine(_folder, "texts")).FullName;
        File.WriteAllText(Path.Combine(texts, "a.txt"), "ev'de");

        var list = CorpusWordList.Load(texts, FieldWorksWordSplitter.For(Project("'"), new CorpusOptions()));

        Assert.Empty(list.Warnings);
    }

    [Fact]
    public void ADeclaredApostropheAtAWordEdgeIsWarnedOfWithoutTouchingMedialOrDoubleQuotedWords()
    {
        var texts = Directory.CreateDirectory(Path.Combine(_folder, "texts")).FullName;
        var more = Directory.CreateDirectory(Path.Combine(_folder, "more")).FullName;
        File.WriteAllText(Path.Combine(texts, "a.txt"), "isa\u2019n\u0131n \u2018ev\u2019 evler\u2019 \u2019saat \"ev\" \u2019");
        File.WriteAllText(Path.Combine(more, "b.txt"), "'ev'");

        var curly = CorpusWordList.Load(texts, FieldWorksWordSplitter.For(Project("\u2019"), new CorpusOptions()));
        var straight = CorpusWordList.LoadMany([texts, more], FieldWorksWordSplitter.For(Project("'\u2019"), new CorpusOptions()), out _);

        Assert.Equal(["ev", "evler\u2019", "ev\u2019", "isa\u2019n\u0131n", "\u2019", "\u2019saat"],
            curly.Words.Select(word => word.Form).Order(StringComparer.Ordinal));
        Assert.Collection(curly.Warnings,
            warning => Assert.Contains("U+2019 (\u2019) at a word edge 3 times,", warning, StringComparison.Ordinal));
        Assert.Collection(straight.Warnings,
            warning => Assert.Contains("U+0027 (') at a word edge 2 times,", warning, StringComparison.Ordinal),
            warning => Assert.Contains("U+2019 (\u2019) at a word edge 3 times,", warning, StringComparison.Ordinal));
    }

    [Fact]
    public void AProjectWithNoWritingSystemFileSplitsAsOneThatDeclaresNoValidCharacters()
    {
        var project = Project("'");
        Directory.Delete(Path.Combine(Path.GetDirectoryName(project)!, "WritingSystemStore"), true);
        var texts = Directory.CreateDirectory(Path.Combine(_folder, "texts")).FullName;
        File.WriteAllText(Path.Combine(texts, "a.txt"), "ev'de");

        var list = CorpusWordList.Load(texts, FieldWorksWordSplitter.For(project, new CorpusOptions()));

        Assert.Equal(["de", "ev"], list.Words.Select(word => word.Form));
    }

    [Fact]
    public void AWritingSystemTheProjectHasNoFileForIsTheOneTheSharedStoreHolds()
    {
        var project = Project("");
        // A tag no other test uses, so the definition put in this process's shared store reaches no other test.
        var tag = "qaa-x-" + Guid.NewGuid().ToString("N")[..8];
        var xml = XDocument.Load(project, LoadOptions.PreserveWhitespace);
        foreach (var held in xml.Descendants().Where(element => element.Name.LocalName is "CurVernWss" or "VernWss"))
            held.Elements().Single().Value = tag;
        xml.Save(project, SaveOptions.DisableFormatting);
        var shared = (CoreGlobalWritingSystemRepository)SingletonsContainer.Item(typeof(CoreGlobalWritingSystemRepository).FullName!)!;
        var file = Path.Combine(shared.PathToWritingSystems, tag + ".ldml");
        new LdmlDataMapper(new WritingSystemFactory()).Write(file, WritingSystem(tag, "'"), null);
        var texts = Directory.CreateDirectory(Path.Combine(_folder, "texts")).FullName;
        File.WriteAllText(Path.Combine(texts, "a.txt"), "ev'de");
        try
        {
            var stored = File.ReadAllBytes(file);
            var store = Path.Combine(Path.GetDirectoryName(project)!, "WritingSystemStore");
            var files = Directory.GetFiles(store);

            var list = CorpusWordList.Load(texts, FieldWorksWordSplitter.For(project, new CorpusOptions()));

            Assert.Equal(["ev'de"], list.Words.Select(word => word.Form));
            Assert.Equal(CorpusWordList.FromSharedStore, list.WritingSystemSource);
            Assert.Empty(list.Warnings);
            Assert.Equal(stored, File.ReadAllBytes(file));
            Assert.Equal(files, Directory.GetFiles(store));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData("not xml")]
    [InlineData("<x/>")]
    public void AFolderWhoseProjectsWritingSystemFileIsDamagedIsRefused(string damage)
    {
        var project = Project("");
        foreach (var file in Directory.GetFiles(Path.Combine(Path.GetDirectoryName(project)!, "WritingSystemStore")))
            File.WriteAllText(file, damage);
        var texts = Directory.CreateDirectory(Path.Combine(_folder, "texts")).FullName;
        File.WriteAllText(Path.Combine(texts, "a.txt"), "kaon");

        var refused = Assert.Throws<CorpusFormatException>(() =>
            CorpusWordList.Load(texts, FieldWorksWordSplitter.For(project, new CorpusOptions())));

        Assert.Contains("writing system", refused.Message, StringComparison.Ordinal);
    }
}
