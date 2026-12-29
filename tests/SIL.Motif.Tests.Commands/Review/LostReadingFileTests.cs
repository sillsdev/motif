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
    [InlineData("expect-loss", "")]
    [InlineData("expect-loss", "\n \n")]
    [InlineData("expect-changed", "")]
    [InlineData("expect-changed", "\n \n")]
    [InlineData("expect-capped", "")]
    [InlineData("expect-capped", "\n \n")]
    [InlineData("expect-gain", "")]
    [InlineData("expect-gain", "\n \n")]
    [InlineData("expect-gold-doubled", "")]
    [InlineData("expect-gold-doubled", "\n \n")]
    [InlineData("expect-open", "")]
    [InlineData("expect-open", "\n \n")]
    [InlineData("expect-lost-reading", "")]
    [InlineData("expect-lost-reading", "\n \n")]
    public void AFileWithNothingInItDeclaresNothing(string flag, string text)
    {
        var path = Path.Combine(_folder, "declared.txt");
        File.WriteAllText(path, text);

        var (lines, problem) = flag switch
        {
            "expect-gold-doubled" => DeclaredReadingChanges.ReadGoldDoubled(path),
            "expect-open" => DeclaredReadingChanges.ReadOpen(path),
            "expect-lost-reading" => DeclaredReadingChanges.ReadLostReadings(path),
            _ => (DeclaredReadingChanges.ReadWordList(path).Value, DeclaredReadingChanges.ReadWordList(path).Refusal?.Message),
        };

        Assert.Null(problem);
        Assert.DoesNotContain(lines!, line => !string.IsNullOrWhiteSpace(line));
    }
}
