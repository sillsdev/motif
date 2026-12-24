using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.PanGloss;

/// <summary>
/// A <c>serve</c> session with an added stem answers readings on it, with no form or MSA. The answers here are the pinned
/// parser's own: Motif's readers accept them and count none as a reading of the grammar.
/// </summary>
[Collection(LcmCacheParallelCollections.Group0)]
public sealed class SuppliedRootReadingRealParserTests(PristineProjectFixture pristine)
{
    [RealParserFact]
    public async Task AReadingOnASuppliedRootIsReadAndIsNotAReadingOfTheGrammar()
    {
        using var cache = pristine.NewScratch();
        BuildVerbWithSuffix(cache);
        var (official, supplied) = await ServeAsync(cache.ProjectId.Path);

        var answer = supplied.Parse;
        var morphs = Assert.Single(answer["analyses"]!.AsArray())!["morphs"]!.AsArray();
        Assert.Equal(2, morphs.Count);
        Assert.Null(morphs[0]!["form"]);
        Assert.Null(morphs[0]!["msa"]);
        Assert.Equal(supplied.EntryId, (string?)morphs[0]!["suppliedEntry"]);
        Assert.NotNull(morphs[1]!["form"]);

        Assert.Empty(Assert.Single(ParseMorphEvidence.Read(Row(0, "bano", answer), ["bano"])).Analyses);
        Assert.Single(Assert.Single(ParseMorphEvidence.Read(Row(0, "tubo", official), ["tubo"])).Analyses);

        var path = Path.Combine(Path.GetDirectoryName(cache.ProjectId.Path)!, "supplied-analyses.jsonl");
        File.WriteAllText(path, Row(0, "bano", answer) + "\n" + Row(1, "tubo", official) + "\n");
        var index = RealizesParseIndex.FromBatch(path, ["bano", "tubo"]);
        Assert.Empty(index.Words["bano"].Analyses);
        Assert.Equal(IndexedStatus.Ok, index.Words["bano"].Status);
        Assert.Single(index.Words["tubo"].Analyses);

        var traced = supplied.Trace;
        Assert.NotEmpty(traced["result"]!["analyses"]!.AsArray());
        Assert.Empty(PanGlossTraceDiagnosticReader.Read(traced.ToJsonString()).Analyses);
    }

    private static string Row(int index, string word, JsonObject answer) => new JsonObject
    {
        ["schema"] = ParseMorphEvidence.Schema, ["schemaVersion"] = ParseMorphEvidence.SchemaVersion, ["index"] = index,
        ["word"] = word, ["elapsedMs"] = 0, ["capped"] = false, ["timedOut"] = false, ["invalidShape"] = false,
        ["analyses"] = answer["analyses"]!.DeepClone(), ["unavailable"] = answer["unavailable"]!.DeepClone(),
    }.ToJsonString();

    private sealed record Supplied(string EntryId, JsonObject Parse, JsonObject Trace);

    // One serve session: an official word, then the same parser with "ban" added as a stem of the verb's class.
    private static async Task<(JsonObject Official, Supplied Supplied)> ServeAsync(string projectPath)
    {
        var start = new ProcessStartInfo(PanGlossExecutable.TryLocate() ?? throw new InvalidOperationException("PanGloss is not staged."));
        foreach (var argument in new[] { "serve", "--project", projectPath }) start.ArgumentList.Add(argument);
        using var parser = TestChildren.Start(start, keepInput: true, keepOutput: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try
        {
            async Task<JsonObject> ReadAsync() => JsonNode.Parse(await parser.ReadOutputLineAsync(deadline.Token) ??
                throw new InvalidOperationException("pangloss serve ended."))!.AsObject();
            async Task<JsonObject> AskAsync(JsonObject request)
            {
                request["id"] = "t";
                await parser.Input.WriteAsync(Encoding.UTF8.GetBytes(request.ToJsonString() + "\n"), deadline.Token);
                await parser.Input.FlushAsync(deadline.Token);
                var reply = await ReadAsync();
                Assert.True((string?)reply["type"] == "result", reply.ToJsonString());
                return reply;
            }
            Task<JsonObject> ParseAsync(string word) =>
                AskAsync(new JsonObject { ["op"] = "parse", ["word"] = word, ["analyses"] = true });

            Assert.Equal("ready", (string?)(await ReadAsync())["type"]);
            var official = await ParseAsync("tubo");
            var inventory = await AskAsync(new JsonObject { ["op"] = "inventory" });
            var stemClass = inventory["stemClasses"]!.AsArray().Single(candidate =>
                candidate!["info"]!["sampleRoots"]!.AsArray().Any(root => (string?)root == "tub"))!.DeepClone().AsObject();
            stemClass.Remove("info");
            stemClass.Remove("properNoun");
            const string entry = "pgl_AAAAAAAAAAAAAAAAAAAAAQ";
            await AskAsync(new JsonObject
            {
                ["op"] = "lexicon",
                ["document"] = new JsonObject
                {
                    ["schemaVersion"] = 2, ["grammarName"] = inventory["grammarName"]!.DeepClone(),
                    ["sourceGrammarFingerprint"] = "sha256_0", ["glossLanguage"] = "en",
                    ["signatures"] = new JsonArray(stemClass),
                    ["entries"] = new JsonArray(new JsonObject
                    {
                        ["id"] = entry, ["stem"] = "ban", ["gloss"] = "ban",
                        ["signatures"] = new JsonArray(stemClass["id"]!.DeepClone()),
                        ["dateCreated"] = "2026-01-01 00:00:00.000", ["dateModified"] = "2026-01-01 00:00:00.000",
                        ["authority"] = "supplied", ["state"] = "active",
                    }),
                },
            });
            var parse = await ParseAsync("bano");
            var trace = await AskAsync(new JsonObject { ["op"] = "parse", ["word"] = "bano", ["traceDetails"] = true });
            return (official, new Supplied(entry, parse, trace["result"]!.DeepClone().AsObject()));
        }
        finally
        {
            parser.Stop();
        }
    }

    private static void BuildVerbWithSuffix(LcmCache cache)
    {
        RealParserProject.PrepareForParsing(cache, "t", "u", "b", "a", "n", "o");
        var ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        var vern = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        CanonicalId Created(IReadOnlyList<OperationEnvelope> operations, string kind)
        {
            var proposal = new Proposal(new Dictionary<string, string> { ["lists"] = "1.0", ["lexical"] = "1.0", ["grammar"] = "1.0" },
                CanonicalId.Mint(), null, operations);
            ProposalApplier.Apply(cache, proposal, ScratchDryRun.Of(cache, proposal).Anchor, "supplied", "",
                SIL.Motif.Contract.Requests.ApplyModes.Person);
            return proposal.Operations.First(operation => operation.Kind == kind).EntityId!.Value;
        }
        var verb = Created(AuthorPartOfSpeechComposer.Build(cache, new AuthorPartOfSpeechIntent("Verb", ws, "V")),
            CmPossibilityListPossibilitiesOperationKinds.Create);
        var slot = Created(AuthorAffixSlotComposer.Build(cache, new AuthorAffixSlotIntent(verb, "PAST", ws, false)),
            PartOfSpeechAffixSlotsOperationKinds.Create);
        Created(AuthorAffixTemplateComposer.Build(cache, new AuthorAffixTemplateIntent(verb, "T", ws, [], [slot], true)),
            PartOfSpeechAffixTemplatesOperationKinds.Create);
        void Entry(string form, Guid morphType, LexicalEntryMsa msa) => Created(AuthorLexicalEntryComposer.Build(cache,
            new AuthorLexicalEntryIntent(form, vern, CanonicalId.FromGuid(morphType), form, ws, msa)),
            LexDbEntriesOperationKinds.Create);
        Entry("tub", MoMorphTypeTags.kguidMorphStem, new LexicalEntryMsa(LexicalEntryMsaKind.Stem, verb));
        Entry("o", MoMorphTypeTags.kguidMorphSuffix, new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, verb, Slots: [slot]));
        new FwDataProjectLoader().SavePrivate(cache);
    }
}
