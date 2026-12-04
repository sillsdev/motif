using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Writes the answers of the corpus forms engine over <see cref="CorpusParityFixture"/> as the old verb printed them, one JSON file per case.
/// It runs only when <c>MOTIF_CAPTURE_CORPUS_PARITY</c> names the folder to write; the files are the goldens the words and readings tests read.
/// </summary>
public sealed class CorpusFamilyParityCapture
{
    private const string Variable = "MOTIF_CAPTURE_CORPUS_PARITY";

    /// <summary>The request of each case, spelled for the old verb; the folder holds the files a case reads and writes.</summary>
    internal static IReadOnlyDictionary<string, Func<CorpusParityFixture, CorpusFormsRequest>> Cases { get; } =
        new Dictionary<string, Func<CorpusParityFixture, CorpusFormsRequest>>(StringComparer.Ordinal)
        {
            ["rows-corpus"] = f => new(f.Corpus(), "tokens > 5", Limit: 20, Sum: "tokens"),
            ["rows-grammar"] = f => new(f.Corpus(), "readings > 0", GrammarPath: f.Grammar("now"), Limit: 20, Sum: "tokens"),
            ["write-words"] = f => new(f.Corpus(), "tokens > 5", WriteWords: Path.Combine(f.Folder, "words.out"), Force: true),
            ["write-words-counts"] = f => new(f.Corpus(), "tokens > 5", WriteWords: Path.Combine(f.Folder, "counts.out"), WithCounts: true, GrammarPath: f.Grammar("now")),
            ["sample"] = f => new(f.Corpus(), "tokens > 2", Sample: 4, Seed: 7, WithCounts: true, WriteWords: Path.Combine(f.Folder, "sample.out")),
            ["vs-write-words"] = f => new(f.Corpus(), "change.kind is \"gained\" or change.kind is \"lost\"", GrammarPath: f.Grammar("now"), BaselineGrammarPath: f.Grammar("base"),
                WriteWords: Path.Combine(f.Folder, "vs.out"), WithCounts: true, Force: true),
            ["vs-rows"] = f => new(f.Corpus(), "change.kind not \"same\"", GrammarPath: f.Grammar("now"), BaselineGrammarPath: f.Grammar("base"), Limit: 20),
            ["vs-group-change"] = f => new(f.Corpus(), GrammarPath: f.Grammar("now"), BaselineGrammarPath: f.Grammar("base"), GroupBy: "change.kind", Sum: "tokens"),
            ["vs-group-readings"] = f => new(f.Corpus(), GrammarPath: f.Grammar("now"), BaselineGrammarPath: f.Grammar("base"), GroupBy: "readings", Sum: "tokens"),
            ["group-readings"] = f => new(f.Corpus(), GrammarPath: f.Grammar("now"), GroupBy: "readings", Sum: "tokens"),
            ["group-parse-state"] = f => new(f.Corpus(), GrammarPath: f.Grammar("now"), GroupBy: "parse.state", Sum: "tokens"),
            ["group-two"] = f => new(f.Corpus(), GrammarPath: f.Grammar("now"), GroupBy: "parse.state,readings", Sum: "tokens"),
            ["twin"] = f => new(f.Corpus(), CorpusParityFixture.Suffix, GrammarPath: f.Grammar("now"), Twin: ["$1il"], Limit: 20, Sum: "tokens"),
            ["morph-seq"] = f => new(f.Corpus(), GrammarPath: f.Grammar("now"), ProjectPath: "p.fwdata", CountBy: "morph-seq", Limit: 20),
            ["morph-seq-where"] = f => new(f.Corpus(), "tokens > 5", GrammarPath: f.Grammar("now"), ProjectPath: "p.fwdata", CountBy: "morph-seq", Limit: 20),
            ["morph-seq-retire"] = f => new(f.Corpus(), GrammarPath: f.Grammar("now"), ProjectPath: "p.fwdata", CountBy: "morph-seq", WhatIfRetire: [CorpusParityFixture.Sm], Limit: 20),
            ["by-morph"] = f => new(f.Corpus(), "realizes(" + CorpusParityFixture.Sm + ", attested)", GrammarPath: f.Grammar("now"), ByMorph: true),
            ["group-cause"] = f => new(f.Corpus(), GrammarPath: f.Grammar("now"), ProjectPath: "p.fwdata", GroupBy: "cause"),
            ["what-if-retire"] = f => new(f.Corpus(), GrammarPath: f.Grammar("now"), ProjectPath: "p.fwdata", WhatIfRetire: [CorpusParityFixture.Sm], Limit: 20),
            ["what-if-draft"] = f => new(f.Corpus(), GrammarPath: f.Grammar("now"), ProjectPath: "p.fwdata", WhatIfDraft: CorpusParityFixture.DraftName, Limit: 20,
                Out: Path.Combine(f.Folder, "draft.out"), Force: true),
            ["approved"] = f => new(f.Corpus(), GrammarPath: f.Grammar("now"), ProjectPath: "p.fwdata", Approved: f.Approved()),
        };

    /// <summary>The names of the cases, for a theory.</summary>
    public static TheoryData<string> Names() => new([.. Cases.Keys]);

    [Theory]
    [MemberData(nameof(Names))]
    public void CapturesTheOldAnswer(string name)
    {
        if (Environment.GetEnvironmentVariable(Variable) is not { Length: > 0 } target) return;
        using var fixture = new CorpusParityFixture();
        var outcome = fixture.Forms(Cases[name](fixture));
        var text = outcome.Succeeded ? ProjectionJson.Serialize(outcome.Value!) : "REFUSED " + outcome.Refusal!.Code + ": " + outcome.Refusal.Message;
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, name + ".flat.txt"), outcome.Succeeded
            ? CorpusParityFlat.Of(System.Text.Json.Nodes.JsonNode.Parse(Scrub(text, fixture.Folder))) : Scrub(text, fixture.Folder) + "\n");
        foreach (var file in Directory.GetFiles(fixture.Folder, "*.out"))
            File.Copy(file, Path.Combine(target, name + "." + Path.GetFileName(file)), true);
        Assert.True(outcome.Succeeded, text);
    }

    /// <summary>
    /// The text with the fixture's folder replaced and the separator after it written as a slash, so a golden names
    /// neither a temporary path nor the operating system that recorded it.
    /// </summary>
    internal static string Scrub(string text, string folder) =>
        text.Replace(folder.Replace("\\", "\\\\", StringComparison.Ordinal), "<dir>", StringComparison.Ordinal).Replace(folder, "<dir>", StringComparison.Ordinal)
            .Replace(@"<dir>\\", "<dir>/", StringComparison.Ordinal).Replace(@"<dir>\", "<dir>/", StringComparison.Ordinal);
}
