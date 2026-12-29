using SIL.Motif.Tests.TestFixtures;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// The one recorded corpus, two grammars, approved file and Draft that the parity capture and the words and readings tests share, so a
/// request spelled for the old verb and one spelled for the subjects read the same parse.
/// </summary>
internal sealed class CorpusParityFixture : IDisposable
{
    private readonly TestTempDirectory _temp = TestTempDirectory.Create("corpus-parity");

    public CorpusParityFixture() => Folder = _temp.FullName;

    /// <summary>The folder every file of the fixture lives in.</summary>
    public string Folder { get; }

    public void Dispose() => _temp.Dispose();

    private static string G(int n) => Guid.Parse($"00000000-0000-0000-0000-{n:x12}").ToString("D");

    public static readonly string Root = G(0xa1), Fused = G(0xa2), Deriv = G(0xa3), Sm = G(0xb1), Om = G(0xb2);
    public static readonly string[] Entries = Enumerable.Range(1, 5).Select(n => G(0xe0 + n)).ToArray();
    public static readonly string SlotId = G(0x51);
    private static readonly string Slot = SlotId, Class = G(0x61), Template = G(0x71);

    /// <summary>The approved reading of <c>kulishana</c> that is also produced; <c>pend/root + wa/SM</c> is another.</summary>
    public const string Suffix = "form ~ \"(.*)ilirunthu$\"";

    private static string Form(string msa) => msa.Replace("a", "c").Replace("b", "d");

    private static (string Msa, string Text) M(string msa, string text) => (msa, text);

    private static string Line(string word, bool capped, params (string Msa, string Text)[][] readings)
    {
        var analyses = new JsonArray();
        foreach (var reading in readings)
        {
            var morphs = new JsonArray();
            var spans = new JsonArray();
            var at = 0;
            for (var item = 0; item < reading.Length; item++)
            {
                morphs.Add(new JsonObject { ["form"] = Form(reading[item].Msa), ["msa"] = reading[item].Msa, ["inflType"] = null, ["guessedString"] = null });
                var end = at + reading[item].Text.Length;
                spans.Add(new JsonObject
                {
                    ["item"] = item, ["reason"] = null, ["rule"] = null,
                    ["spans"] = new JsonArray(new JsonObject { ["offsets"] = new JsonArray(at, end), ["segments"] = new JsonArray(at, end), ["text"] = reading[item].Text }),
                });
                at = end;
            }
            // PanGloss's --rules-fired: the derivational affix fills a template slot; a phonological rule fills none.
            var fired = new JsonArray(new JsonObject { ["kind"] = "phonological", ["key"] = Class, ["quality"] = "authored", ["template"] = null, ["slot"] = null, ["slotIndex"] = null });
            foreach (var morph in reading.Where(morph => morph.Msa == Deriv))
                fired.Add(new JsonObject { ["kind"] = "affixProcess", ["key"] = morph.Msa, ["quality"] = "authored", ["template"] = Template, ["slot"] = Slot, ["slotIndex"] = 0 });
            analyses.Add(new JsonObject
            {
                ["morphs"] = morphs,
                ["morphOccurrences"] = morphs.DeepClone(),
                ["rulesFired"] = fired,
                ["morphSpans"] = new JsonObject { ["morphemes"] = spans, ["segmentCount"] = at + 1, ["surface"] = word, ["unattributed"] = new JsonArray() },
            });
        }
        return new JsonObject
        {
            ["schema"] = "pangloss.parse-analysis", ["schemaVersion"] = 1, ["index"] = 0, ["word"] = word, ["elapsedMs"] = 0,
            ["capped"] = capped, ["timedOut"] = false, ["invalidShape"] = false, ["analyses"] = analyses, ["unavailable"] = new JsonArray(),
        }.ToJsonString();
    }

    /// <summary>The words of the corpus, most frequent first, and their tokens.</summary>
    public static readonly (string Word, long Tokens)[] Words =
    [
        ("tofauti", 50), ("kulishana", 40), ("pendwa", 30), ("dupe", 20), ("solo", 15), ("cappedw", 10), ("nothing", 8),
        ("tamililirunthu", 6), ("tamilil", 5), ("kadilirunthu", 4), ("tamirunthu", 3), ("missing", 2),
    ];

    // The grammar file's text names its recording, as the compare tests do.
    private static readonly Dictionary<string, string[]> Recordings = new()
    {
        ["now"] =
        [
            Line("tofauti", false, [M(Fused, "tofauti")], [M(Root, "tofaut"), M(Deriv, "i")]),
            Line("kulishana", false, [M(Root, "kuli"), M(Sm, "sha"), M(Om, "na")], [M(Root, "kuli"), M(Om, "sha"), M(Sm, "na")]),
            Line("pendwa", false, [M(Root, "pend"), M(Sm, "wa")], [M(Root, "pend"), M(Om, "wa")]),
            Line("dupe", false, [M(Root, "du"), M(Sm, "pe")], [M(Deriv, "dup"), M(Om, "e")]),
            Line("solo", false, [M(Root, "so"), M(Sm, "lo")]),
            Line("cappedw", true, [M(Fused, "cap"), M(Sm, "pedw")]),
            Line("nothing", false),
            Line("tamililirunthu", false, [M(Root, "tamil"), M(Sm, "il"), M(Om, "irunthu")]),
            Line("tamilil", false, [M(Root, "tamil"), M(Sm, "il")]),
            Line("kadilirunthu", false, [M(Root, "kad"), M(Om, "ilirunthu")]),
            Line("tamirunthu", false, [M(Root, "tam"), M(Om, "irunthu")]),
            Line("kadil", false),
        ],
        ["base"] =
        [
            Line("tofauti", false, [M(Fused, "tofauti")]),
            Line("kulishana", false, [M(Root, "kuli"), M(Om, "sha"), M(Sm, "na")], [M(Root, "kuli"), M(Sm, "sha"), M(Om, "na")]),
            Line("pendwa", false, [M(Root, "pend"), M(Sm, "wa")]),
            Line("dupe", false),
            Line("solo", false, [M(Root, "so"), M(Om, "lo")]),
            Line("cappedw", true, [M(Fused, "cap"), M(Sm, "pedw")]),
            Line("nothing", false),
            Line("tamililirunthu", false, [M(Root, "tamil"), M(Sm, "il"), M(Om, "irunthu")]),
            Line("tamilil", false, [M(Root, "tamil"), M(Sm, "il")]),
            Line("kadilirunthu", false, [M(Root, "kad"), M(Om, "ilirunthu")]),
            Line("tamirunthu", false, [M(Root, "tam"), M(Om, "irunthu")]),
            Line("kadil", false),
        ],
    };

    private sealed class Recorded : IRealizesIndexBuilder
    {
        public string Identity { get; } = "corpus-parity".PadRight(16, '0');

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-parity").FullName, "analyses.jsonl");
            File.WriteAllText(path, string.Join("\n", Recordings[File.ReadAllText(grammarPath)]) + "\n");
            return path;
        }
    }

    /// <summary>Builds the parse index from the recording the grammar file names.</summary>
    internal IRealizesIndexBuilder Builder { get; } = new Recorded();

    /// <summary>The folder the parse indexes are cached in.</summary>
    public string Cache => Path.Combine(Folder, "cache");

    /// <summary>The corpus word list, one <c>word TAB tokens</c> line each.</summary>
    public string Corpus()
    {
        var path = Path.Combine(Folder, "words.tsv");
        File.WriteAllText(path, string.Concat(Words.Select(item => item.Word + "\t" + item.Tokens + "\n")));
        return path;
    }

    /// <summary>A grammar file whose text names its recording: <c>now</c> or <c>base</c>.</summary>
    public string Grammar(string kind)
    {
        var path = Path.Combine(Folder, kind + ".fwdata");
        File.WriteAllText(path, kind);
        return path;
    }

    /// <summary>The approved readings: one word in agreement, one with a reading the grammar lacks, one the grammar overproduces, and a word it never parses.</summary>
    public string Approved()
    {
        var path = Path.Combine(Folder, "approved.jsonl");
        File.WriteAllText(path, string.Join("\n",
            Oracle("tofauti", "tofauti/fused", "tofaut/root + i/der"), Oracle("pendwa", "pend/root + wa/SM", "pend/root + wa/ZZ"),
            Oracle("solo", "so/root + lo/SM"), Oracle("absentword", "a/root")) + "\n");
        return path;
    }

    private static string Oracle(string word, params string[] glosses) =>
        "{\"type\": \"" + word + "\", \"readings\": [" + string.Join(", ", glosses.Select(gloss => "{\"gloss\": \"" + gloss + "\", \"class\": \"correct\"}")) + "]}";

    /// <summary>The project's view of the analyses: each its own entry, with the class and gloss the morph sequences render.</summary>
    internal static MorphCatalog Catalog() => MorphCatalog.From(new (string, string, string, string?)[]
    {
        (Root, Entries[0], MorphKinds.Stem, "root"), (Fused, Entries[1], MorphKinds.Stem, "fused"), (Deriv, Entries[2], MorphKinds.Derivational, "der"),
        (Sm, Entries[3], MorphKinds.Inflectional, "SM"), (Om, Entries[4], MorphKinds.Inflectional, "OM"),
    });

    /// <summary>The Draft the parity cases estimate: it removes the subject marker's alternate form.</summary>
    internal static StructuralInputs Structural() => new(
        [new DraftStep("op1", "lexical/lexEntry/removeAlternateForm", Entries[3], new Dictionary<string, IReadOnlyList<string>> { ["form"] = [Form(Sm)] })],
        StructureMap.From(
        [
            (Slot, StructureMap.Slot, [Om], []),
            (Template, StructureMap.Template, [Om], []),
            (Class, StructureMap.InflectionClass, [Sm], [Form(Sm)]),
        ]));

    /// <summary>Runs the old engine over this fixture; a request names the files it reads.</summary>
    internal CommandOutcome<CorpusFormsResponse> Forms(CorpusFormsRequest request) =>
        CorpusQueryCommand.Forms(request, TestActors.Person, null, default, Builder, Cache, catalog: Catalog(), structural: Structural(),
            entryOfForm: item => item.Value == "tofaut" ? Entries[0] : null);

    /// <summary>The names of the Draft's source files, for a request that carries them.</summary>
    public const string DraftName = "my-draft";
}
