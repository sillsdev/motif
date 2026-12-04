using System;
using System.Linq;
using SIL.Motif.Help;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>Every cataloged multi-word command resolves as separate words, one row per command.</summary>
public sealed class HelpMultiWordCommandTests : HelpTestBase
{
    public static TheoryData<string> Commands()
    {
        var codes = HelpCatalog.Load().Entries
            .Where(entry => entry.Kind == HelpEntryKind.Command && entry.Code.Contains(' ', StringComparison.Ordinal))
            .Select(entry => entry.Code)
            .ToArray();
        Assert.NotEmpty(codes);
        var data = new TheoryData<string>();
        foreach (var code in codes) data.Add(code);
        return data;
    }

    [Theory]
    [MemberData(nameof(Commands))]
    public void HelpResolvesTheMultiWordCommandAsSeparateWords(string code) =>
        Assert.Equal(0, Run(["help", .. code.Split(' ')]).ExitCode);
}

/// <summary>The shared rows of the two classes that check each cataloged multi-word command opens its own page.</summary>
public abstract class HelpCommandPageTestBase : HelpTestBase
{
    /// <summary>The multi-word commands whose position among them has the given parity; the two parities together are all of them.</summary>
    protected static TheoryData<string> Commands(int parity)
    {
        var codes = CatalogedCommandNames().Where(IsPlainMultiWord).ToArray();
        Assert.NotEmpty(codes);
        var data = new TheoryData<string>();
        for (var index = parity; index < codes.Length; index += 2) data.Add(codes[index]);
        return data;
    }

    protected static void AssertOpensItsOwnPage(string code) => Assert.True(HelpOpensWith(code, []), code);
}

/// <summary>Every other cataloged multi-word command opens its own page, one row per command.</summary>
public sealed class HelpCommandPageEvenTests : HelpCommandPageTestBase
{
    public static TheoryData<string> Even() => Commands(0);

    [Theory]
    [MemberData(nameof(Even))]
    public void HelpResolvesTheCatalogedMultiWordCommandToItsOwnPage(string code) => AssertOpensItsOwnPage(code);
}

/// <summary>The commands the even class leaves, one row per command.</summary>
public sealed class HelpCommandPageOddTests : HelpCommandPageTestBase
{
    public static TheoryData<string> Odd() => Commands(1);

    [Theory]
    [MemberData(nameof(Odd))]
    public void HelpResolvesTheCatalogedMultiWordCommandToItsOwnPage(string code) => AssertOpensItsOwnPage(code);
}
