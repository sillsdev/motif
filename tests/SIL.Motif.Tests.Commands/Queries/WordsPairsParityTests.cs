using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Requests;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Until <c>query pairs</c> is deleted: <c>query words --pair</c> gives the same pairs, tokens, bases and examples it does.</summary>
public sealed class WordsPairsParityTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("words-pairs-parity").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private const string Tamil = "கோ\t1\nகோன\t2\nகொ\t1\nடு\t3\nடுகோ\t1\nplain\t1\nplains\t2\nkoon\t3\nkoo\t4\n";

    public static TheoryData<string, string, string?, string?, int?, bool> Cases => new()
    {
        { "fixture", "suffix", null, null, null, false },
        { "fixture", "prefix", null, null, null, false },
        { "fixture", "suffix", "an|in", null, null, false },
        { "fixture", "suffix", null, "an,in", null, false },
        { "fixture", "suffix", "a", null, 1, false },
        { "fixture", "suffix", null, null, 2, true },
        { "tamil", "suffix", null, null, 3, false },
        { "tamil", "prefix", null, null, 3, false },
        { "plain", "suffix", "S|s", null, null, true },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void WordsPairGivesWhatQueryPairsGave(string fixture, string differ, string? x, string? having, int? maxX, bool fold)
    {
        var text = fixture switch
        {
            "fixture" => WordsPairsTests.Fixture,
            "tamil" => Tamil,
            _ => "Plain\t1\nPlains\t2\nplainS\t1\nplain\t4\n",
        };
        var path = Path.Combine(_folder, "words.tsv");
        File.WriteAllText(path, text);
        var list = having?.Split(',');

        var old = CorpusQueryCommand.Pairs(new PairsQueryRequest(path, differ, x, list, null, fold, false, maxX, 1000, 5));
        Assert.True(old.Succeeded, old.Refusal?.Message);
        var perX = Words(path, differ, x, having, maxX, fold, "x");
        var perBase = Words(path, differ, x, having, maxX, fold, "base");

        Assert.Equal(old.Value!.PairCount, (int)perX["pair"]!["pairs"]!);
        Assert.Equal(old.Value.Xs.Count, (int)perX["total"]!);
        Assert.Equal(old.Value.Xs.Select(row => (row.X, row.Bases, row.Tokens, row.BaseTokens,
                Examples: string.Join("|", row.Examples.Select(item => $"{item.Base}>{item.Derived}:{item.BaseTokens}:{item.DerivedTokens}")))),
            perX["groups"]!.AsArray().Select(group => ((string)group!["x"]!, (int)group["count"]!, (long)group["tokens"]!, (long)group["baseTokens"]!,
                Examples: string.Join("|", (group["examples"]?.AsArray() ?? []).Select(item => $"{(string)item!["base"]!}>{(string)item["derived"]!}:{(long)item["baseTokens"]!}:{(long)item["derivedTokens"]!}")))));
        Assert.Equal(old.Value.Bases.Count, (int)perBase["total"]!);
        Assert.Equal(old.Value.Bases.Select(row => (row.Base, row.Tokens, string.Join("|", row.Xs))),
            perBase["groups"]!.AsArray().Select(group => ((string)group!["base"]!, (long)group["tokens"]!, string.Join("|", group["xs"]!.AsArray().Select(item => (string)item!)))));
        Assert.Equal(old.Value.Corpus.Types, (int)perX["corpus"]!["types"]!);
    }

    private static JsonObject Words(string path, string differ, string? x, string? having, int? maxX, bool fold, string group)
    {
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "words", In: "file:" + path, Pair: differ, X: x, With: having, MaxX: maxX,
            FoldCase: fold, Group: group, Examples: group == "x" ? 5 : 0, Limit: 200));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }
}
