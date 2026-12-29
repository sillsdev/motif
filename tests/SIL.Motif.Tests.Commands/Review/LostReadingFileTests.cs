using System.Text;
using SIL.Motif.Commands.Review;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

public sealed class LostReadingFileTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("lost-reading-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private (IReadOnlyList<string>? Lines, string? Problem) Read(string text, bool mark = false)
    {
        var path = Path.Combine(_folder, "lost.txt");
        File.WriteAllText(path, text, new UTF8Encoding(mark));
        return DeclaredReadingChanges.ReadLostReadings(path);
    }

    [Fact]
    public void AByteOrderMarkAndCarriageReturnsAreAccepted()
    {
        var read = Read("walked\tmeant\r\n\r\ntalked\tmeant\r\n", mark: true);

        Assert.Null(read.Problem);
        Assert.Equal(["walked\tmeant", "talked\tmeant"], read.Lines);
    }

    [Fact]
    public void ABlankLineCountsInTheLineNumberOfAnError() =>
        Assert.StartsWith("--expect-lost-reading line 3:", Read("walked\tmeant\n\ntalked\n").Problem, StringComparison.Ordinal);

    [Theory]
    [InlineData("")]
    [InlineData("\n\n")]
    public void AnEmptyFileIsRefused(string text) => Assert.Contains("empty file", Read(text).Problem, StringComparison.Ordinal);
}
