using System.Text;
using System.Xml;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Core.WritingSystems;
using SIL.LCModel.DomainServices;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Projects;
using SIL.WritingSystems;

namespace SIL.Motif.Host.Corpus;

/// <summary>
/// Splits running text into words as FieldWorks does, by handing it to LibLCM's <see cref="WordMaker"/> with the
/// project's default vernacular writing system. That system is read from the project's own LDML file, so no project
/// is loaded.
/// </summary>
public static class FieldWorksWordSplitter
{
    /// <summary>
    /// The options a folder of text is read with: those given, splitting as <paramref name="fwDataPath"/> does, or
    /// unchanged without a project. The project is read only if a folder is.
    /// </summary>
    public static CorpusOptions For(string? fwDataPath, CorpusOptions options)
    {
        if (string.IsNullOrWhiteSpace(fwDataPath)) return options;
        var split = new Lazy<Func<string, IEnumerable<string>>>(() => Open(fwDataPath));
        return options with
        {
            Splitter = text => split.Value(text),
            PartsAt = mark => split.Value("a" + mark + "a").Skip(1).Any(),
        };
    }

    private static Func<string, IEnumerable<string>> Open(string fwDataPath)
    {
        try
        {
            var tag = FwDataIdentityReader.Read(fwDataPath).WritingSystems
                .FirstOrDefault(ws => ws.Kind == WritingSystemKind.Vernacular && ws.IsDefault)?.Id;
            if (tag is null) throw Unreadable("it names no default vernacular writing system");
            var path = Path.Combine(Path.GetDirectoryName(MachineScope.FullPath(fwDataPath))!, "WritingSystemStore", tag + ".ldml");
            FwDataProjectLoader.Init();
            // FieldWorks makes a writing system it has no file for from its tag alone, with no Valid Characters.
            if (!File.Exists(path)) return Of(new CoreWritingSystemDefinition(tag));
            var definition = new CoreWritingSystemDefinition();
            using (var xml = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
                new LdmlDataMapper(new WritingSystemFactory()).Read(xml, definition);
            return Of(definition);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException or ArgumentException)
        {
            throw Unreadable(exception.Message);
        }
    }

    /// <summary>The words <paramref name="writingSystem"/>'s Valid Characters make of a text, as it is registered here.</summary>
    public static Func<string, IEnumerable<string>> Of(CoreWritingSystemDefinition writingSystem)
    {
        FwDataProjectLoader.Init();
        var manager = new WritingSystemManager();
        manager.Set(writingSystem);
        return text => Split(text, manager, writingSystem.Handle);
    }

    private static CorpusFormatException Unreadable(string why) => new(
        "Words are split as FieldWorks splits them, and the project's writing system could not be read: " + why);

    private static IEnumerable<string> Split(string text, WritingSystemManager manager, int writingSystem)
    {
        // FieldWorks holds text decomposed, and its Valid Characters are matched against it.
        var words = new WordMaker(TsStringUtils.MakeString(text.Normalize(NormalizationForm.FormD), writingSystem), manager);
        while (words.NextWord(out _, out _) is { } word)
            yield return word.Text;
    }
}
