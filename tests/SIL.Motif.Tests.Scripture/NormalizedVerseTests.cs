using System.Text;
using SIL.Machine.Corpora;
using SIL.Motif.Scripture;
using SIL.Motif.Tests.Scripture.Fixtures;
using SIL.Scripture;
using Xunit;

namespace SIL.Motif.Tests.Scripture;

public sealed class NormalizedVerseTests
{
    private static ScrVers Custom(string name, string table, ScrVers baseVersification)
    {
        using (CorporaUtils.VersificationLock.Lock())
        {
            using var reader = new StringReader(table);
            var versification = Versification.Table.Implementation.Load(reader, "vers.txt", baseVersification, name);
            Versification.Table.Implementation.RemoveAllUnknownVersifications();
            return versification;
        }
    }

    private static SegmentTexts Read(ScrVers versification, bool includeAllText, params (string Id, string Usfm)[] books)
    {
        var stylesheet = new UsfmTokenizer().Stylesheet;
        var corpus = new ScriptureTextCorpus(versification, books.Select(book =>
            (IText)new UsfmMemoryText(stylesheet, new UTF8Encoding(false), book.Id, book.Usfm, versification, includeAllText: includeAllText)));
        return NormalizedVerses.Read(corpus);
    }

    private static string Book(string id, string body) => $"\\id {id}\n\\c 1\n\\p\n{body}";

    [Fact]
    public void ProbeCustomForms()
    {
        var report = new StringBuilder();
        foreach (var table in new[] { "MAT 1:2 = MAT 1:2-3\nMAT 1:3 = MAT 1:4", "&MAT 1:2 = MAT 1:2-3\nMAT 1:3 = MAT 1:4",
                     "MAT 1:2 = MAT 1:2\nMAT 1:2 = MAT 1:3\nMAT 1:3 = MAT 1:4", "MAT 1:2-3 = MAT 1:2\nMAT 1:4 = MAT 1:3" })
        {
            var versification = Custom("probe" + Guid.NewGuid().ToString("N"), table, ScrVers.English);
            var result = Read(versification, false, ("MAT", Book("MAT", "\\v 1 t1\n\\v 2 t2\n\\v 3 t3\n\\v 4 t4\n")));
            report.AppendLine(table.Replace("\n", " | "));
            foreach (var segment in result.Segments) report.AppendLine($"  {segment.Id} <- {string.Join(",", segment.From)}: {segment.Text}");
            foreach (var lost in result.Unplaced) report.AppendLine($"  UNPLACED {lost}");
            var stylesheet = new UsfmTokenizer().Stylesheet;
            var corpus = new ScriptureTextCorpus(versification, new UsfmMemoryText(stylesheet, new UTF8Encoding(false), "MAT", Book("MAT", "\\v 1 t1\n\\v 2 t2\n\\v 3 t3\n\\v 4 t4\n"), versification));
            foreach (var (text, refRef, own) in corpus.ExtractScripture().Where(line => line.Text.Length > 0 && line.RefCorpusVerseRef.BookNum == 40 && line.RefCorpusVerseRef.ChapterNum == 1))
                report.AppendLine($"  MACHINE {refRef} <- {own}: {text}");
            foreach (var verse in new[] { "MAT 1:1", "MAT 1:2", "MAT 1:3", "MAT 1:4" })
                report.AppendLine($"  place {verse} -> [{string.Join(",", NormalizedVerses.Place(new VerseRef(verse, versification), out _))}]");
        }
        foreach (var (name, v) in new[] { ("Vulgate", ScrVers.Vulgate), ("English", ScrVers.English) })
            foreach (var verse in new[] { "PSA 3:1", "PSA 9:22", "PSA 10:1", "PSA 113:1", "PSA 114:1" })
            {
                var o = new VerseRef(verse, v);
                var ids = NormalizedVerses.Place(o, out var reason);
                report.AppendLine($"{name} {verse} -> [{string.Join(",", ids)}] {reason}");
            }
        foreach (var (name, v) in new[] { ("English", ScrVers.English), ("Vulgate", ScrVers.Vulgate), ("Septuagint", ScrVers.Septuagint), ("RussianOrthodox", ScrVers.RussianOrthodox), ("RussianProtestant", ScrVers.RussianProtestant) })
        {
            int forwardMulti = 0, backMulti = 0, unlisted = 0, total = 0, collisions = 0;
            var seen = new Dictionary<string, int>();
            foreach (var verse in v.AllIncludedVerses())
            {
                total++;
                var o = verse.Clone(); o.ChangeVersificationWithSegments(ScrVers.Original);
                if (o.HasMultiple) forwardMulti++;
                var first = o.AllVerses().First();
                if (!NormalizedVerses.IsListed(NormalizedVerses.Id(first))) unlisted++;
                seen[NormalizedVerses.Id(first)] = seen.GetValueOrDefault(NormalizedVerses.Id(first)) + 1;
            }
            collisions = seen.Values.Count(count => count > 1);
            foreach (var id in NormalizedVerses.Listed)
            {
                var o = new VerseRef(id, ScrVers.Original); o.ChangeVersificationWithSegments(v);
                if (o.HasMultiple) backMulti++;
            }
            report.AppendLine($"{name}: own verses {total}, forward-multiple {forwardMulti}, unlisted {unlisted}, segments reached by 2+ own verses {collisions}, listed verses whose own form is a range {backMulti}");
        }
        report.AppendLine($"ESG 4:6 listed {NormalizedVerses.IsListed("ESG 4:6")}, ESG 8:40 listed {NormalizedVerses.IsListed("ESG 8:40")}, list size {NormalizedVerses.Listed.Count}");
        Assert.Fail(report.ToString());
    }
}
