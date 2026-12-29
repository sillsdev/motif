using System.Diagnostics;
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
    [InlineData("open /home/zzme/zz.txt, then zz", "open zz.txt, then zz")]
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

    [Theory]
    [InlineData("zz\u2028/home/zzme/zz.txt")]
    [InlineData("zz\u2029/home/zzme/zz.txt")]
    [InlineData("`/home/zzme/zz.txt`")]
    [InlineData("\u201c/home/zzme/zz.txt\u201d")]
    [InlineData("\u2018/home/zzme/zz.txt\u2019")]
    [InlineData("\u00ab/home/zzme/zz.txt\u00bb")]
    [InlineData("zz\u2014/home/zzme/zz.txt")]
    [InlineData("zz -/home/zzme/zz.txt")]
    [InlineData("zz)/home/zzme/zz.txt")]
    [InlineData("path:/home/zzme/zz.txt")]
    [InlineData("path:/mnt/c/Users/zzme/zz.txt")]
    [InlineData(@"{""c"": ""see\n/home/zzme/x.txt""}")]
    [InlineData(@"see\t/Users/zzme/x.txt")]
    [InlineData(@"see\r/Documents and Settings/zzme/x.txt")]
    [InlineData(@"see\nC:\\Users\\zzme\\x.txt")]
    [InlineData("/mnt/c/Users/zzme")]
    [InlineData("file:///home/zzme")]
    [InlineData(@"C:\Users\zzme\Work\c++\Zz Person\f.txt")]
    [InlineData("/home/zzme/zzdir/x(1)/Zz Person/f.txt")]
    [InlineData("/home/staff/j.doe")]
    public void AHomeFolderIsFoundWhereverItStands(string text) => Assert.True(MotifLocalPaths.IsHomePath(text, null));

    [Theory]
    [InlineData("docs/home/zzpage")]
    [InlineData("./home/zzpage")]
    [InlineData("~/home/zzpage")]
    [InlineData("https://example.org/users/zzme")]
    [InlineData("https://example.org:8080/home/zzme")]
    [InlineData(@"https:\/\/example.org\/users\/zzme")]
    [InlineData("and/or /users/ guide")]
    [InlineData("the /home/ folder")]
    public void AWebAddressOrARelativePathIsNoHomeFolder(string text) =>
        Assert.False(MotifLocalPaths.IsHomePath(text, null));

    [Theory]
    [InlineData("zz\u2028/home/zzme/zz.txt", "zz\u2028zz.txt")]
    [InlineData("`/home/zzme/zz dir/zz.txt`", "`zz.txt`")]
    [InlineData("\u201c/home/zzme/zz dir/zz.txt\u201d", "\u201czz.txt\u201d")]
    [InlineData("zz\u2014/home/zzme/zz.txt", "zz\u2014zz.txt")]
    [InlineData("path:/home/zzme/zz.txt", "path:zz.txt")]
    [InlineData(@"{""c"": ""see\n/home/zzme/x.txt""}", @"{""c"": ""see\nx.txt""}")]
    [InlineData(@"see\nC:\\Users\\zzme\\x.txt", @"see\nx.txt")]
    [InlineData(@"{""c"": ""/home/zzme/x.txt\nzzmore""}", @"{""c"": ""x.txt\nzzmore""}")]
    [InlineData(@"C:\Users\zzme\new\zz.txt", "zz.txt")]
    [InlineData(@"see \\\\\\\\zzserver\\\\zzshare\\\\zz.wav", "see zz.wav")]
    [InlineData("/data/zzcorpus/zz", "zz")]
    [InlineData("/var/zz.log", "zz.log")]
    [InlineData("D:/zzaudio/zz.wav", "zz.wav")]
    [InlineData("/home/zzme/zzdir/zz", "zz")]
    [InlineData(@"\\zzsrv\staff\data\nina.smith\x.txt", "x.txt")]
    [InlineData("/home/me/notes.txt", "notes.txt")]
    public void WhatIsFoundIsCutAtTheSameBreaks(string text, string cut) => Assert.Equal(cut, Cut(text));

    [Theory]
    [InlineData("the /data/ form")]
    [InlineData("/root/ is the stem")]
    [InlineData("[/var/]")]
    [InlineData("[/var/log/]")]
    [InlineData("/tmp/ and /media/ and /private/")]
    [InlineData("/a:/e/")]
    [InlineData("long V:/VV contrast")]
    [InlineData("i:/e alternation")]
    [InlineData("n:/\u014b/")]
    [InlineData(@"C:\Users\zzme\St.Mary Zzname\notes.txt")]
    [InlineData("/home/zzme/J.Doe field work/x.wav")]
    [InlineData("open /home/zzme/zz.txt, and/or zz")]
    [InlineData("/home/staff/zzperson")]
    [InlineData("/home/./zzperson")]
    [InlineData("/home/zzme/zz")]
    [InlineData("/export/home/zzme/zz")]
    [InlineData(@"C:\Users\zzme\Work\c++\Zz Person\f.txt")]
    [InlineData("/home/zzme/zzdir/x(1)/Zz Person/f.txt")]
    [InlineData("/home/staff/j.doe")]
    public void ProseAndAPathThatCannotBeCutSafelyStay(string text) => Assert.Equal(text, Cut(text));

    [Theory]
    [InlineData("\u2018/data/zz ")]
    [InlineData("zz/home/zz")]
    public void ALongTextIsReadOrGivenUpInTime(string piece)
    {
        var text = string.Concat(Enumerable.Repeat(piece, 160_000 / piece.Length));
        var clock = Stopwatch.StartNew();

        var thrown = Record.Exception(() => { MotifLocalPaths.Folders(text); MotifLocalPaths.IsHomePath(text, null); });

        Assert.True(thrown is null or TimeoutException, thrown?.ToString());
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), clock.Elapsed.ToString());
    }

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
