using System.Linq;
using Xunit;
using static SIL.TextEditing.Tests.TestDocs;

namespace SIL.TextEditing.Tests
{
    /// <summary>NFD, surrogate pairs and private-use text survive editing; offsets are UTF-16 indices.</summary>
    public class TextFidelityTests
    {
        const string Nfd = "café naïve";
        const string Surrogates = "x\U0001F600y\U00020000z";
        const string PrivateUse = "pq\U000F0001r";

        [Fact]
        public void Offsets_are_utf16_and_an_object_counts_one()
        {
            var p = new Paragraph();
            p.Runs.Add(new Run { Ws = "en", Text = "a\U0001F600" });
            p.Runs.Add(Run.Object("fr", "\u0008pic"));
            p.Runs.Add(new Run { Ws = "fr", Text = "éz" });
            var spans = p.Spans();
            Assert.Equal(new[] { 0, 3, 4 }, spans.Select(s => s.Start).ToArray());
            Assert.Equal(new[] { 3, 1, 3 }, spans.Select(s => s.Length).ToArray());
            Assert.Equal(new[] { "en", "fr", "fr" }, spans.Select(s => s.Ws).ToArray());
            Assert.Equal(7, p.Length);
        }
    }
}
