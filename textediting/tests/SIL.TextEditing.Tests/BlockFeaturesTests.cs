using System.Collections.Generic;
using System.Linq;
using Xunit;
using static SIL.TextEditing.Tests.TestDocs;

namespace SIL.TextEditing.Tests
{
    /// <summary>ADR 0033 (owner decision Q79): which of tables, lists and headings a field may hold.</summary>
    public class BlockFeaturesTests
    {
        const string Row = "Table Row", Head = "Table Header";

        static readonly IBlockRecognizer Recognizer = new StyleBlockRecognizer(
            new[] { "Heading 1", "Heading 2" }, new[] { "Bulleted List", "Numbered List" }, new[] { Head, Row });

        static Paragraph Styled(string style, params string[] wsAndText)
        {
            var p = Para("en", wsAndText);
            p.Style = style;
            p.Props.StrProps[TextPropertyNumbers.NamedStyle] = style;
            return p;
        }

        static Paragraph TableRow(params string[] cells)
        {
            var args = new List<string>();
            for (int i = 0; i < cells.Length; i++)
            {
                if (i > 0) { args.Add("en"); args.Add("\t"); }
                args.Add("en"); args.Add(cells[i]);
            }
            return Styled(Row, args.ToArray());
        }

        // The first pasted paragraph joins the paragraph under the caret and takes its style (as it always did), so a paste of blocks starts with a plain lead paragraph.
        static List<Paragraph> Frag(params Paragraph[] blocks) => new[] { Para("en", "en", "lead") }.Concat(blocks).ToList();

        [Fact]
        public void The_recogniser_goes_by_the_hosts_style_names_and_never_by_GDR()
        {
            Assert.Equal(BlockFeatures.Headings, Recognizer.Recognize(Styled("Heading 2", "en", "x")));
            Assert.Equal(BlockFeatures.Lists, Recognizer.Recognize(Styled("Numbered List", "en", "x")));
            Assert.Equal(BlockFeatures.Tables, Recognizer.Recognize(Styled(Head, "en", "x")));
            Assert.Equal(BlockFeatures.None, Recognizer.Recognize(Styled("Normal", "en", "x")));
            // The default recogniser has no table style: the host names them.
            Assert.Equal(BlockFeatures.None, StyleBlockRecognizer.Default.Recognize(Styled("GDR Table Row", "en", "x")));
            var gdr = new StyleBlockRecognizer(null, null, new[] { "GDR Table Header", "GDR Table Row" });
            Assert.Equal(BlockFeatures.Tables, gdr.Recognize(Styled("GDR Table Row", "en", "x")));
        }

        [Fact]
        public void A_bullet_scheme_of_the_paragraphs_own_makes_it_a_list_item()
        {
            var p = Para("en", "en", "x");
            p.Props.SetInt(TextPropertyNumbers.BulNumScheme, 100);
            Assert.Equal(BlockFeatures.Lists, Recognizer.Recognize(p));
            p.Props.SetInt(TextPropertyNumbers.BulNumScheme, 0);
            Assert.Equal(BlockFeatures.None, Recognizer.Recognize(p));
        }

        // ---- the flattener, shared with the record reader

        [Fact]
        public void Flatten_reports_what_it_changed_and_leaves_allowed_and_plain_paragraphs_alone()
        {
            var paras = new List<Paragraph> { Para("en", "en", "plain"), Styled("Heading 1", "en", "t"), TableRow("a", "b"), Styled("Numbered List", "en", "n") };
            var report = BlockFlattener.Flatten(paras, BlockFeatures.Lists, Recognizer);
            Assert.Equal(1, report.Headings);
            Assert.Equal(1, report.TableRows);
            Assert.Equal(0, report.ListItems);
            Assert.Equal(2, report.Total);
            Assert.Equal("Numbered List", paras[3].Style);
            Assert.Equal("a | b", paras[2].Text);
            Assert.Equal(0, BlockFlattener.Flatten(paras, BlockFeatures.All, Recognizer).Total);
        }

        sealed class CombinedRecognizer : IBlockRecognizer
        {
            public int Flattens;
            public BlockFeatures Recognize(Paragraph paragraph) => BlockFeatures.All;
            public BlockFeatures RecognizeStyle(string styleName) => BlockFeatures.All;
            public void Flatten(Paragraph paragraph, BlockFeatures kind) => Flattens++;
        }
    }
}
