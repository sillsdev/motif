using System.Collections.Generic;
using System.Linq;
using Xunit;
using static SIL.TextEditing.Tests.TestDocs;

namespace SIL.TextEditing.Tests
{
    public class InterchangeTests
    {
        [Fact]
        public void Xml_keeps_paragraph_key_direction_writing_systems_and_exact_text()
        {
            var p = Para("ar", "en", "a\u0001b\\c", "ar", "مرحبا");
            p.Rtl = true;
            p.Style = "Normal";
            p.Key = "key0";
            p.Runs[0].Props.SetInt(TextPropertyNumbers.FontSize, 12000, TextPropertyNumbers.VariationMilliPoint);
            var back = Interchange.FromXml(Interchange.ToXml(new[] { p }));
            Assert.Single(back);
            Assert.Null(back[0].Key);                       // the clipboard format carries no paragraph keys
            Assert.DoesNotContain("key0", Interchange.ToXml(new[] { p }));
            Assert.True(back[0].Rtl);
            Assert.Equal("Normal", back[0].Style);
            Assert.Equal("ar", back[0].DefaultWs);
            Assert.Equal(p.Runs.Select(r => r.Text), back[0].Runs.Select(r => r.Text));
            Assert.Equal(p.Runs.Select(r => r.Ws), back[0].Runs.Select(r => r.Ws));
            Assert.Equal(new IntPropValue(TextPropertyNumbers.VariationMilliPoint, 12000), back[0].Runs[0].Props.IntProps[TextPropertyNumbers.FontSize]);
        }

        [Fact]
        public void Json_dump_differs_when_a_property_differs()
        {
            var a = OneParagraph("x");
            var b = a.Clone();
            Assert.Equal(Interchange.Json(a), Interchange.Json(b));
            b.Paragraphs[0].Runs[0].Props.SetStr(1, "Arial");
            Assert.NotEqual(Interchange.Json(a), Interchange.Json(b));
        }
    }
}
