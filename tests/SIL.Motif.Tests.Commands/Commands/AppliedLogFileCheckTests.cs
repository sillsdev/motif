using SIL.Motif.Commands;
using SIL.Motif.Host;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class AppliedLogFileCheckTests : IDisposable
{
    private readonly string _dir = MachineScope.UniqueScratch("motif-applied-log-check-");

    public AppliedLogFileCheckTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private string WriteFile(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void MissingFileReturnsNull()
    {
        var missing = Path.Combine(_dir, "does-not-exist.fwdata");
        Assert.Null(AppliedLogFileCheck.TryContainsProposal(missing, Guid.NewGuid()));
    }

    [Fact]
    public void AbsentGuidReturnsFalse()
    {
        var path = WriteFile("absent.fwdata", "<languageproject></languageproject>");
        Assert.False(AppliedLogFileCheck.TryContainsProposal(path, Guid.NewGuid()));
    }

    [Fact]
    public void GuidOutsideCmResourceReturnsFalse()
    {
        var id = Guid.NewGuid();
        var path = WriteFile("other-class.fwdata", $"""
            <languageproject>
            <rt class="LexEntry" guid="{id:D}">
            <Note><AStr><Run>Motif|2|20261119T100000Z|u|d|person|m</Run></AStr></Note>
            </rt>
            </languageproject>
            """);
        Assert.False(AppliedLogFileCheck.TryContainsProposal(path, id));
    }

    [Fact]
    public void ForeignCmResourceWithoutMotifPrefixReturnsFalse()
    {
        var id = Guid.NewGuid();
        var path = WriteFile("foreign.fwdata", $"""
            <languageproject>
            <rt class="CmResource" guid="{Guid.NewGuid():D}">
            <Name><Uni>FlexStyles</Uni></Name>
            <Version val="{id:D}" />
            </rt>
            </languageproject>
            """);
        Assert.False(AppliedLogFileCheck.TryContainsProposal(path, id));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void MatchingCmResourceReturnsTrue(bool uppercaseGuid, bool versionFirst)
    {
        var id = Guid.NewGuid();
        var text = uppercaseGuid ? id.ToString("D").ToUpperInvariant() : id.ToString("D");
        var body = versionFirst
            ? $"<Version val=\"{text}\" />\n<Name><Uni>Motif|2|20261119T100000Z|u|{new string('a', 64)}|person|msg</Uni></Name>"
            : $"<Name><Uni>Motif|2|20261119T100000Z|u|{new string('a', 64)}|person|msg</Uni></Name>\n<Version val=\"{text}\" />";
        var path = WriteFile($"match-{uppercaseGuid}-{versionFirst}.fwdata", $"""
            <languageproject>
            <rt class="CmResource" guid="{Guid.NewGuid():D}">
            {body}
            </rt>
            </languageproject>
            """);
        Assert.True(AppliedLogFileCheck.TryContainsProposal(path, id));
    }

    [Fact]
    public void FalseGuidBeforeMatchingCmResourceStillReturnsTrue()
    {
        var id = Guid.NewGuid();
        var path = WriteFile("decoy-then-match.fwdata", $"""
            <languageproject>
            <rt class="LexEntry" guid="{id:D}">
            <SummaryDefinition><AStr><Run>decoy</Run></AStr></SummaryDefinition>
            </rt>
            <rt class="CmResource" guid="{Guid.NewGuid():D}">
            <Name><Uni>Motif|2|20261119T100000Z|u|{new string('b', 64)}|person|msg</Uni></Name>
            <Version val="{id:D}" />
            </rt>
            </languageproject>
            """);
        Assert.True(AppliedLogFileCheck.TryContainsProposal(path, id));
    }

    [Fact]
    public void MatchingCmResourceCrossingChunkBoundaryReturnsTrue()
    {
        var id = Guid.NewGuid();
        // Pad so the 36-byte GUID straddles the 256 KiB scan buffer boundary.
        var prefix = "<languageproject>\n<rt class=\"CmResource\" guid=\"" + Guid.NewGuid().ToString("D") + "\">\n" +
                     "<Name><Uni>Motif|2|20261119T100000Z|u|" + new string('c', 64) + "|person|msg</Uni></Name>\n" +
                     "<Version val=\"";
        var targetPad = (256 * 1024) - prefix.Length - 18;
        var path = WriteFile("boundary.fwdata",
            "<languageproject>\n" + new string(' ', targetPad) +
            $"<rt class=\"CmResource\" guid=\"{Guid.NewGuid():D}\">\n" +
            $"<Name><Uni>Motif|2|20261119T100000Z|u|{new string('c', 64)}|person|msg</Uni></Name>\n" +
            $"<Version val=\"{id:D}\" />\n</rt>\n</languageproject>");
        Assert.True(AppliedLogFileCheck.TryContainsProposal(path, id));
    }
}
