using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Lexicon;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A PanGloss lexicon document of added stems is read and staged as one Draft of new entries, and nothing is applied.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class LexiconDocumentImportTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-lexdoc-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private sealed record Project(string Path, Guid Pos, Guid Class, Guid Exception, Guid OtherClass, string Ws);

    private Project Seed()
    {
        Directory.CreateDirectory(_root);
        using var cache = pristine.NewScratch();
        Guid pos = default, inflection = default, exception = default, other = default;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var noun = services.GetInstance<IPartOfSpeechFactory>().Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(noun);
            noun.Name.set_String(cache.DefaultAnalWs, "zznoun");
            var verb = services.GetInstance<IPartOfSpeechFactory>().Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(verb);
            var nounClass = services.GetInstance<IMoInflClassFactory>().Create();
            noun.InflectionClassesOC.Add(nounClass);
            var verbClass = services.GetInstance<IMoInflClassFactory>().Create();
            verb.InflectionClassesOC.Add(verbClass);
            var list = cache.LangProject.MorphologicalDataOA.ProdRestrictOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            var restriction = services.GetInstance<ICmPossibilityFactory>().Create();
            list.PossibilitiesOS.Add(restriction);
            restriction.Name.set_String(cache.DefaultAnalWs, "zzNoPlural");
            pos = noun.Guid; inflection = nounClass.Guid; exception = restriction.Guid; other = verbClass.Guid;
        });
        new FwDataProjectLoader().Save(cache);
        return new(cache.ProjectId.Path, pos, inflection, exception, other, cache.ServiceLocator.WritingSystems.DefaultAnalysisWritingSystem.Id);
    }

    /// <summary>A <c>pgl_</c> id: the GUID's 16 bytes in textual order, base64url without padding.</summary>
    private static string PglId(Guid guid) =>
        "pgl_" + Convert.ToBase64String(Convert.FromHexString(guid.ToString("N"))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string SigId(string seed) => "sig_" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(seed))).ToLowerInvariant();

    private static JsonObject Signature(string id, Guid? pos, params (Guid Id, string Label)[] mpr) => new()
    {
        ["id"] = id,
        ["pos"] = pos is null ? null : new JsonObject { ["id"] = pos.ToString(), ["label"] = "noun" },
        ["features"] = pos is null ? new JsonArray() : new JsonArray(new JsonObject
        {
            ["feature"] = new JsonObject { ["id"] = "__pos__", ["label"] = "POS" },
            ["value"] = new JsonObject { ["symbolic"] = new JsonArray(new JsonObject { ["id"] = pos.ToString(), ["label"] = "noun" }) },
        }),
        ["mpr"] = new JsonArray(mpr.Select(item => (JsonNode)new JsonObject { ["id"] = item.Id.ToString(), ["label"] = item.Label }).ToArray()),
        ["canonicalEncoding"] = "enc",
        ["entryCount"] = 1,
    };

    private static JsonObject Stem(Guid guid, string stem, string gloss, string signature, object? state = null) => new()
    {
        ["id"] = PglId(guid), ["stem"] = stem, ["gloss"] = gloss, ["signatures"] = new JsonArray(signature),
        ["dateCreated"] = "2026-12-10T00:00:00Z", ["dateModified"] = "2026-12-10T00:00:00Z",
        ["authority"] = "supplied", ["state"] = state is null ? "active" : JsonNode.Parse(state.ToString()!),
    };

    private string Document(Project project, Action<JsonObject>? edit = null, params JsonObject[] entries)
    {
        var document = new JsonObject
        {
            ["schemaVersion"] = 2, ["grammarName"] = "zz", ["sourceGrammarFingerprint"] = "abc", ["glossLanguage"] = project.Ws,
            ["signatures"] = new JsonArray(Signature(SigId("noun"), project.Pos, (project.Class, "class1"), (project.Exception, "zzNoPlural"))),
            ["entries"] = new JsonArray(entries.Cast<JsonNode>().ToArray()),
        };
        edit?.Invoke(document);
        var path = Path.Combine(_root, "lexicon-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, document.ToJsonString());
        return path;
    }

    private static string Noun => SigId("noun");

    [Fact]
    public void AStemIsStagedAsAnEntryWithTheGuidItsIdEncodesAndTheClassAndExceptionFeatureOfItsSignature()
    {
        var project = Seed();
        var guid = Guid.NewGuid();
        var file = Document(project, null, Stem(guid, "zzstem", "zzgloss", Noun));

        var dry = LexiconDocumentImport.Run(new(project.Path, file));
        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        Assert.Equal("dry-run", dry.Value!.Mode);
        Assert.Equal(1, dry.Value.Staged);

        var staged = LexiconDocumentImport.Run(new(project.Path, file, "lexdoc"));
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(1, staged.Value!.Staged);
        var shown = ProposalCommands.Show(new(project.Path, "0.1.0", staged.Value.ProposalId!));
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Contains(shown.Value!.Operations, operation => operation.EntityId == SIL.Motif.Contract.Ids.CanonicalId.FromGuid(guid).Value);
        Assert.Contains(shown.Value.Operations, operation => operation.Kind == "grammar/moStemMsa/setInflectionClass");
        Assert.Contains(shown.Value.Operations, operation => operation.Kind == "grammar/moStemMsa/addRefProdRestrict");
        Assert.Contains(shown.Value.Operations, operation => operation.Kind == "lexical/lexSense/setGloss");
    }

    [Fact]
    public void AStemWhoseClassDoesNotMapIsReportedWithItsReasonAndNotDropped()
    {
        var project = Seed();
        var wrong = Signature(SigId("wrong"), project.Pos, (project.OtherClass, "verbclass"));
        var file = Document(project, document => ((JsonArray)document["signatures"]!).Add(wrong),
            Stem(Guid.NewGuid(), "zzgood", "g1", Noun),
            Stem(Guid.NewGuid(), "zzbad", "g2", SigId("wrong")),
            Stem(Guid.NewGuid(), "zzempty", "", Noun),
            Stem(Guid.NewGuid(), "zzlost", "g3", SigId("missing")));

        var outcome = LexiconDocumentImport.Run(new(project.Path, file));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(1, outcome.Value!.Staged);
        Assert.Equal(3, outcome.Value.UnmappedCount);
        Assert.Contains(outcome.Value.Unmapped, item => item.Stem == "zzbad" && item.Reason.Contains("does not belong"));
        Assert.Contains(outcome.Value.Unmapped, item => item.Stem == "zzempty" && item.Reason.Contains("no gloss"));
        Assert.Contains(outcome.Value.Unmapped, item => item.Stem == "zzlost" && item.Reason.Contains("does not define"));
    }

    [Fact]
    public void AnEntryTheProjectAlreadyHasIsSkippedAndCounted()
    {
        var project = Seed();
        var guid = Guid.NewGuid();
        var file = Document(project, null, Stem(guid, "zzstem", "zzgloss", Noun));
        Assert.True(LexiconDocumentImport.Run(new(project.Path, file, "first")).Succeeded);
        using (var cache = new FwDataProjectLoader().LoadScratchCache(project.Path))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var services = cache.ServiceLocator;
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                var form = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.LexemeFormOA = form;
                form.Form.set_String(cache.DefaultVernWs, "zzsame");
                var msa = services.GetInstance<IMoStemMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(msa);
                msa.PartOfSpeechRA = (IPartOfSpeech)services.GetInstance<ICmObjectRepository>().GetObject(project.Pos);
                var sense = services.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                sense.MorphoSyntaxAnalysisRA = msa;
                sense.Gloss.set_String(cache.DefaultAnalWs, "zzsamegloss");
            });
            new FwDataProjectLoader().Save(cache);
        }

        var again = LexiconDocumentImport.Run(new(project.Path, Document(project, null,
            Stem(Guid.NewGuid(), "zzsame", "zzsamegloss", Noun), Stem(Guid.NewGuid(), "zznew", "n", Noun))));

        Assert.True(again.Succeeded, again.Refusal?.Message);
        Assert.Equal(1, again.Value!.SkippedIdentical);
        Assert.Equal(1, again.Value.Staged);
    }

    [Fact]
    public void ASupersededStemIsCountedAndAnAllSkippedDocumentMakesNoDraft()
    {
        var project = Seed();
        var file = Document(project, null,
            Stem(Guid.NewGuid(), "zzold", "g", Noun, """{"superseded":{"officialEntryId":"00000000-0000-0000-0000-000000000001"}}"""));

        var dry = LexiconDocumentImport.Run(new(project.Path, file));
        Assert.Equal(1, dry.Value!.SkippedSuperseded);
        var refused = LexiconDocumentImport.Run(new(project.Path, file, "none"));
        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.LexiconDocumentNothingToStage, refused.Refusal!.Code);
        Assert.Empty(ProposalCommands.List(new(project.Path, "0.1.0")).Value!.Proposals);
    }

    [Fact]
    public void AnotherSchemaVersionAndAnUnknownFieldAreRefusedWithTheirCodes()
    {
        var project = Seed();
        var version = LexiconDocumentImport.Run(new(project.Path, Document(project, document => document["schemaVersion"] = 1)));
        Assert.Equal(RefusalCodes.LexiconDocumentSchemaUnsupported, version.Refusal!.Code);

        var topLevel = LexiconDocumentImport.Run(new(project.Path, Document(project, document => document["extra"] = 1)));
        Assert.Equal(RefusalCodes.LexiconDocumentInvalid, topLevel.Refusal!.Code);

        var nested = LexiconDocumentImport.Run(new(project.Path, Document(project, document =>
            ((JsonObject)((JsonArray)document["signatures"]!)[0]!)["extra"] = 1)));
        Assert.Equal(RefusalCodes.LexiconDocumentInvalid, nested.Refusal!.Code);

        var snake = LexiconDocumentImport.Run(new(project.Path, Document(project, document =>
        {
            document["grammar_name"] = document["grammarName"]!.DeepClone();
            document.Remove("grammarName");
        })));
        Assert.Equal(RefusalCodes.LexiconDocumentInvalid, snake.Refusal!.Code);

        var missing = LexiconDocumentImport.Run(new(project.Path, Path.Combine(_root, "absent.json")));
        Assert.Equal(RefusalCodes.LexiconDocumentFileUnreadable, missing.Refusal!.Code);
    }

    [Fact]
    public void AnEntryIdRoundTripsToTheGuidItEncodes()
    {
        var guid = Guid.NewGuid();
        Assert.Equal(guid, LexiconDocumentReader.EntryGuid(PglId(guid)));
    }
}
