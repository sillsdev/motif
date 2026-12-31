using System.Text;
using System.Xml;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Core.WritingSystems;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Utils;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Projects;
using SIL.WritingSystems;

namespace SIL.Motif.Host.Corpus;

/// <summary>
/// Splits running text into words as FieldWorks does, by handing it to LibLCM's <see cref="WordMaker"/> with the
/// project's default vernacular writing system. That system is read from the project's own LDML file, or failing that
/// from where opening the project would take it, so no project is loaded.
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
        var opened = new Lazy<(Func<string, IEnumerable<string>> Split, string Source)>(() => Open(fwDataPath));
        return options with
        {
            Splitter = text => opened.Value.Split(text),
            PartsAt = mark => opened.Value.Split("a" + mark + "a").Skip(1).Any(),
            SplitterSource = () => opened.IsValueCreated ? opened.Value.Source : null,
        };
    }

    private static (Func<string, IEnumerable<string>> Split, string Source) Open(string fwDataPath)
    {
        try
        {
            var tag = FwDataIdentityReader.Read(fwDataPath).WritingSystems
                .FirstOrDefault(ws => ws.Kind == WritingSystemKind.Vernacular && ws.IsDefault)?.Id;
            if (tag is null) throw Unreadable("it names no default vernacular writing system");
            var path = Path.Combine(Path.GetDirectoryName(MachineScope.FullPath(fwDataPath))!, "WritingSystemStore", tag + ".ldml");
            FwDataProjectLoader.Init();
            if (!File.Exists(path))
            {
                var (unfiled, source) = Unfiled(tag);
                return (Of(unfiled), source);
            }
            var definition = new CoreWritingSystemDefinition();
            using (var xml = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
                new LdmlDataMapper(new WritingSystemFactory()).Read(xml, definition);
            return (Of(definition), CorpusWordList.FromProject);
        }
        // SIL.WritingSystems reports XML that is not LDML as an ApplicationException.
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException
            or ArgumentException or ApplicationException)
        {
            throw Unreadable(exception.Message);
        }
    }

    // As opening the project does without a file: the shared store's definition, else the standard one. Read only.
    private static (CoreWritingSystemDefinition, string) Unfiled(string tag) => FwDataProjectLoader.Serialized(() =>
    {
        var shared = (CoreGlobalWritingSystemRepository)SingletonsContainer.Item(typeof(CoreGlobalWritingSystemRepository).FullName!)!;
        var source = CorpusWordList.FromSharedStore;
        if (!shared.TryGet(tag, out var held))
        {
            shared.WritingSystemFactory.Create(tag, out held);
            source = CorpusWordList.FromStandardDefinition;
        }
        // The store keeps the instance it hands out, and splitting registers the one it is given.
        return (new CoreWritingSystemDefinition(held), source);
    });

    /// <summary>The words <paramref name="writingSystem"/>'s Valid Characters make of a text, as it is registered here.</summary>
    public static Func<string, IEnumerable<string>> Of(CoreWritingSystemDefinition writingSystem)
    {
        FwDataProjectLoader.Init();
        var manager = new WritingSystemManager();
        manager.Set(writingSystem);
        // Running text repeats its words, and no word crosses white space, so each distinct run is split once.
        var seen = new Dictionary<string, string[]>(StringComparer.Ordinal);
        return text => Runs(text).SelectMany(run => seen.TryGetValue(run, out var words)
            ? words
            : seen[run] = [.. Split(run, manager, writingSystem.Handle)]);
    }

    private static IEnumerable<string> Runs(string text)
    {
        var start = 0;
        for (var at = 0; at <= text.Length; at++)
        {
            if (at < text.Length && !char.IsWhiteSpace(text[at])) continue;
            if (at > start) yield return text[start..at];
            start = at + 1;
        }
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
