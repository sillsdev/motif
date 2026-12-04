using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Affected;

/// <summary>The marked screen run for real on a conformance grammar, on a grammar that ships with root guessing on.</summary>
[Collection(LcmCacheParallelCollections.Group0)]
public sealed class MarkedScreenSourceRealParserTests
{
    [RealParserFact]
    public void TheRealScreenAnswersMaybeAndNoOnAGuessingGrammar()
    {
        using var project = new ConformanceProject();
        using var cache = new FwDataProjectLoader().LoadScratchCache(project.FwDataPath);
        var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(Guid.Parse("0562019d-9f0a-469c-a232-fea24ee87a24"));
        var marks = AffectedMarks.Compute([new OperationEnvelope(CanonicalId.Mint("op/"), "grammar/moForm/setForm",
            target: CanonicalId.FromGuid(entry.LexemeFormOA.Guid), after: JsonSerializer.SerializeToElement(new { ws = "x", text = "y" }))], cache, cache);
        var words = new[] { "k", "xk", "zzz" };
        var path = PanGlossExecutableLocator();

        using var invoker = new PanGlossInvoker(path);
        var copy = Path.Combine(Path.GetTempPath(), "SIL.Motif.MarkedScreen", Guid.NewGuid().ToString("N"));
        try
        {
            CopyDirectory(Path.GetDirectoryName(project.FwDataPath)!, copy);
            var file = Path.Combine(copy, Path.GetFileName(project.FwDataPath));
            const string Anchor = "&lt;AcceptUnspecifiedGraphemes&gt;";
            var text = File.ReadAllText(file);
            Assert.Contains(Anchor, text);
            File.WriteAllText(file, text.Replace(Anchor, "&lt;GuessRoots&gt;true&lt;/GuessRoots&gt;" + Anchor));
            Assert.Contains("&lt;GuessRoots&gt;true&lt;/GuessRoots&gt;", File.ReadAllText(file));
            var answered = new MarkedScreenSource(invoker).Screen(new MarkedScreenInput(file, file, marks, words, null), _ => { }, default);
            Assert.Null(answered.WholeCorpusReason);
            Assert.Equal("no", answered.Words.Single(word => word.Form == "zzz").Verdict);
            Assert.Equal("maybe", answered.Words.Single(word => word.Form == "k").Verdict);
            Assert.Equal([marks.Queries.Single().Name], answered.Words.Single(word => word.Form == "k").Objects);
        }
        finally { Directory.Delete(copy, recursive: true); }
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (var directory in Directory.GetDirectories(from)) CopyDirectory(directory, Path.Combine(to, Path.GetFileName(directory)));
    }

    private static string PanGlossExecutableLocator() =>
        SIL.Motif.Host.Parser.PanGlossExecutable.TryLocate() ?? throw new InvalidOperationException("PanGloss is not staged.");
}
