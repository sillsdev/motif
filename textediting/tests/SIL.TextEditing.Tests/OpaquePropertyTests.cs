using System.Linq;
using Xunit;
using static SIL.TextEditing.Tests.TestDocs;

namespace SIL.TextEditing.Tests
{
    /// <summary>Properties the editor does not understand survive every edit, undo, paste and round trip.</summary>
    public class OpaquePropertyTests
    {
        const int UnknownInt = 4242;
        const int UnknownStr = 4243;
        const string Weird = "a;b=c<&>é";

        static Document OpaqueDoc()
        {
            var p = new Paragraph();
            p.Runs.Add(new Run { Ws = "en", Text = "plain " });
            var r = new Run { Ws = "en", Text = "opaque run" };
            r.Props.SetInt(UnknownInt, 42, 3).SetStr(UnknownStr, Weird);
            p.Runs.Add(r);
            p.Runs.Add(new Run { Ws = "en", Text = " tail" });
            return Doc(p);
        }

        [Fact]
        public void Property_numbers_in_the_two_spaces_do_not_collide()
        {
            var bag = new PropertyBag().SetInt(3, 1).SetStr(3, "para style");
            Assert.True(bag.TryGetInt(3, out var i));
            Assert.Equal(1, i);
            Assert.True(bag.TryGetStr(3, out var s));
            Assert.Equal("para style", s);
            Assert.Equal(2, bag.Count);
            Assert.True(bag.ContentEquals(bag.Clone()));
        }

        [Fact]
        public void Runs_with_different_bags_do_not_merge()
        {
            var p = new Paragraph();
            p.Runs.Add(new Run { Ws = "en", Text = "a" });
            var bold = new Run { Ws = "en", Text = "b" };
            bold.Props.SetInt(TextPropertyNumbers.Bold, TextPropertyNumbers.ToggleOn);
            p.Runs.Add(bold);
            p.Runs.Add(new Run { Ws = "en", Text = "c" });
            p.Normalize();
            Assert.Equal(3, p.Runs.Count);
            p.Runs[1].Props = new PropertyBag();
            p.Normalize();
            Assert.Single(p.Runs);
            Assert.Equal("abc", p.Text);
        }
    }
}
