using SIL.Motif.LiveHost.Issues;
using SIL.Motif.Model.AppliedLog;
using Xunit;

namespace SIL.Motif.Tests.Runner;

public sealed class MotifLocalPathsTests
{
    [Theory]
    [InlineData("/home/zzme/zzdir/zz.txt", "zz.txt")]
    [InlineData(@"C:\Users\zzme\zz.txt", "zz.txt")]
    [InlineData(@"{""file"": ""C:\\Users\\zzme\\zz.txt""}", @"{""file"": ""zz.txt""}")]
    [InlineData(@"{""file"": ""\/home\/zzme\/zz.txt""}", @"{""file"": ""zz.txt""}")]
    [InlineData(@"{""a"": ""{\""file\"": \""/home/zzme/zz.txt\""}""}", @"{""a"": ""{\""file\"": \""zz.txt\""}""}")]
    [InlineData(@"see \\zzserver\share\zz.wav, then", "see zz.wav, then")]
    [InlineData(@"""\\\\zzserver\\share\\zz.wav""", @"""zz.wav""")]
    [InlineData("file://zzserver/share/zz.txt", "zz.txt")]
    [InlineData("file:///C%3A/Users/zzme/zz.txt", "zz.txt")]
    [InlineData("(/mnt/d/zzaudio/zz.wav)", "(zz.wav)")]
    [InlineData("'/home/zzme/zz dir/zz's file.txt' zz", "'zz's file.txt' zz")]
    [InlineData("open /home/zzme/zz.txt, and/or zz", "open zz.txt, and/or zz")]
    [InlineData("/export/home/zzme/zz", "zz")]
    [InlineData("/home/zzme/zzone.txt /home/zzme/zztwo.txt", "zzone.txt zztwo.txt")]
    [InlineData("/home/zzme/zzone.txt,/home/zzme/zztwo.txt", "zzone.txt,zztwo.txt")]
    [InlineData(@"""/home/zzme/zzone.txt;/home/zzme/zztwo.txt""", @"""zzone.txt;zztwo.txt""")]
    public void TheFolderOfALocalPathIsCutAndEveryOtherCharacterStays(string text, string cut) =>
        Assert.Equal(cut, Cut(text));

    [Theory]
    [InlineData("/home/zzme")]
    [InlineData(@"""C:\Users\Zz Person""")]
    [InlineData(@"C:\Users\Zz Person\zz.txt")]
    [InlineData(@"C:\Documents and Settings\zzme\zz.txt")]
    [InlineData("""{"file": "/home/zzme/zz.txt""")]
    [InlineData("/home/zzme/zz dir/zz.txt")]
    [InlineData("https://example.org/home/zzme/zz")]
    [InlineData("docs/home/zzme/zz and/or /users/ guide")]
    [InlineData(@"\lx zzword \ge zzgloss")]
    public void WhatIsNoLocalPathOrCannotBeCutSafelyStays(string text) => Assert.Equal(text, Cut(text));

    [Fact]
    public void AWholeValueMayHoldSpaces() =>
        Assert.Equal((0, "/home/zzme/zz dir/".Length), Assert.Single(MotifLocalPaths.Folders("/home/zzme/zz dir/zz file.txt", true)));

    [Fact]
    public void AnEmptiedRecordKeepsItsShape()
    {
        var digest = new string('a', 64);
        Assert.Equal($"Motif|1|20260101T000000Z|zz|{digest}|",
            AppliedLogFormat.Emptied($"Motif|1|20260101T000000Z|zz|{digest}|zz | zz", description: true));
        Assert.Null(AppliedLogFormat.Emptied("zzforeign", description: true));
    }

    private static string Cut(string text)
    {
        foreach (var (start, length) in MotifLocalPaths.Folders(text).Reverse()) text = text.Remove(start, length);
        return text;
    }
}
