using System.Linq;
using Xunit;
using static SIL.TextEditing.Tests.TestDocs;

namespace SIL.TextEditing.Tests
{
    public class ClipboardFormsTests
    {
        [Fact]
        public void Paste_prefers_TsString_then_FieldWorks_Markdown_then_plain_text_by_default()
        {
            Assert.Equal(new[] { "TsString", "FieldWorks Markdown", "text/plain" }, new ClipboardForms().PasteOrder.ToArray());
        }

        [Fact]
        public void A_form_with_the_same_id_replaces_the_earlier_one_and_is_found_by_id()
        {
            var forms = new ClipboardForms();
            var first = new FakeClipboardForm("a");
            var second = new FakeClipboardForm("a");
            forms.Add(first).Add(new FakeClipboardForm("b")).Add(second);
            Assert.Same(second, forms.Find("a"));
            Assert.Equal(2, forms.Count());
            Assert.True(forms.Remove("a"));
            Assert.Null(forms.Find("a"));
        }

        [Fact]
        public void Copy_as_lists_only_the_forms_that_offer_it()
        {
            var forms = new ClipboardForms().Add(new FakeClipboardForm("tsstring", offersCopyAs: false)).Add(new FakeClipboardForm("md"));
            Assert.Equal(new[] { "md" }, forms.CopyAsForms.Select(f => f.Id).ToArray());
        }

        [Fact]
        public void The_debug_dump_form_round_trips_runs_and_properties()
        {
            var p = Para("en", "en", "plain ", "fr", "opaque");
            p.Runs[1].Props.SetInt(4242, 42);
            var form = new InterchangeClipboardForm();
            var back = form.Read(form.Write(new[] { p })!)!;
            Assert.Equal(Interchange.Json(Doc(p)), Interchange.Json(Doc(back.ToArray())));
        }
    }
}
