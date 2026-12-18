using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Lexicon;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Commands.Records;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A PanGloss lexicon document of added stems is read and staged as one Draft of new entries, and nothing is applied.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class LexiconDocumentImportTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Date = "2026-12-10 08:30:15.123";
    private readonly string _root = MachineScope.UniqueScratch("motif-lexdoc-");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private sealed record Project(string Path, Guid Pos, Guid Class, Guid Exception, Guid OtherClass, string Ws);

    private Project Seed(bool spanish = false)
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
            var secondClass = services.GetInstance<IMoInflClassFactory>().Create();
            noun.InflectionClassesOC.Add(secondClass);
            var verbClass = services.GetInstance<IMoInflClassFactory>().Create();
            verb.InflectionClassesOC.Add(verbClass);
            var list = cache.LangProject.MorphologicalDataOA.ProdRestrictOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            var restriction = services.GetInstance<ICmPossibilityFactory>().Create();
            list.PossibilitiesOS.Add(restriction);
            restriction.Name.set_String(cache.DefaultAnalWs, "zzNoPlural");
            pos = noun.Guid; inflection = nounClass.Guid; exception = restriction.Guid; other = verbClass.Guid;
            SecondClass = secondClass.Guid;
            if (spanish)
            {
                services.WritingSystemManager.GetOrSet("es", out var es);
                services.WritingSystems.AnalysisWritingSystems.Add(es);
            }
        });
        new FwDataProjectLoader().SavePrivate(cache);
        return new(cache.ProjectId.Path, pos, inflection, exception, other, cache.ServiceLocator.WritingSystems.DefaultAnalysisWritingSystem.Id);
    }

    private Guid SecondClass { get; set; }

    /// <summary>A <c>pgl_</c> id from independent vectors: the GUID bytes in textual order, base64url.</summary>
    private static string Pgl(Guid guid) =>
        "pgl_" + Convert.ToBase64String(Convert.FromHexString(guid.ToString("N"))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>PanGloss's own signature id: sha256 of the canonical encoding, as sig_ and lowercase hex.</summary>
    private static string SigId(string encoding) => "sig_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(encoding))).ToLowerInvariant();

    private static JsonObject Signature(string? pos, string[]? extraFeature = null, params (string Id, string Label)[] mpr)
    {
        var posFeature = pos is null ? "" : $"{{\"id\":\"__pos__\",\"symbolic\":[\"{pos}\"]}}";
        var encoding = $"{{\"pos\":{(pos is null ? "null" : $"\"{pos}\"")},\"features\":[{posFeature}{(extraFeature is null ? "" : "," + $"{{\"id\":\"{extraFeature[0]}\",\"symbolic\":[\"x\"]}}")}],\"mpr\":[{string.Join(",", mpr.Select(item => $"\"{item.Id}\""))}]}}";
        var features = new JsonArray();
        if (pos is not null)
            features.Add(new JsonObject
            {
                ["feature"] = new JsonObject { ["id"] = "__pos__", ["label"] = "partsOfSpeech" },
                ["value"] = new JsonObject { ["symbolic"] = new JsonArray(new JsonObject { ["id"] = pos, ["label"] = "Noun" }) },
            });
        if (extraFeature is not null)
            features.Add(new JsonObject
            {
                ["feature"] = new JsonObject { ["id"] = extraFeature[0], ["label"] = extraFeature[0] },
                ["value"] = new JsonObject { ["symbolic"] = new JsonArray(new JsonObject { ["id"] = "x", ["label"] = "x" }) },
            });
        return new JsonObject
        {
            ["canonicalEncoding"] = encoding, ["entryCount"] = 1, ["features"] = features,
            ["id"] = SigId(encoding),
            ["mpr"] = new JsonArray(mpr.Select(item => (JsonNode)new JsonObject { ["id"] = item.Id, ["label"] = item.Label }).ToArray()),
            ["pos"] = pos is null ? null : new JsonObject { ["id"] = pos, ["label"] = "Noun" },
        };
    }

    private static JsonObject Stem(string id, string stem, string gloss, string signature, JsonNode? state = null) => new()
    {
        ["authority"] = "supplied", ["dateCreated"] = Date, ["dateModified"] = Date, ["gloss"] = gloss, ["id"] = id,
        ["signatures"] = new JsonArray(signature), ["state"] = state ?? "active", ["stem"] = stem,
    };

    private static JsonObject Stem(Guid guid, string stem, string gloss, string signature, JsonNode? state = null) =>
        Stem(Pgl(guid), stem, gloss, signature, state);

    private string Write(JsonObject document)
    {
        var path = Path.Combine(_root, "lexicon-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, document.ToJsonString());
        return path;
    }

    private static JsonObject Document(Project project, string? glossLanguage, IEnumerable<JsonObject> signatures, params JsonObject[] entries) => new()
    {
        ["schemaVersion"] = 2, ["grammarName"] = "zz", ["sourceGrammarFingerprint"] = "fp-abc", ["glossLanguage"] = glossLanguage,
        ["signatures"] = new JsonArray(signatures.Cast<JsonNode>().ToArray()), ["entries"] = new JsonArray(entries.Cast<JsonNode>().ToArray()),
    };

    private static JsonObject NounSignature(Project project) =>
        Signature(project.Pos.ToString(), null, (project.Class.ToString(), "class1"), (project.Exception.ToString(), "zzNoPlural"));

    private string Simple(Project project, Action<JsonObject>? edit = null, params JsonObject[] entries)
    {
        var sig = NounSignature(project);
        var document = Document(project, project.Ws, [sig], entries.Length == 0 ? [Stem(Guid.NewGuid(), "zzstem", "zzgloss", sig["id"]!.GetValue<string>())] : entries);
        edit?.Invoke(document);
        return Write(document);
    }

    private static string NounId(Project project) => NounSignature(project)["id"]!.GetValue<string>();

    [Fact]
    public void EntryIdsDecodeToTheGuidsOfIndependentlyComputedVectors()
    {
        Assert.Equal(Guid.Parse("00010203-0405-0607-0809-0a0b0c0d0e0f"), LexiconDocumentReader.EntryGuid("pgl_AAECAwQFBgcICQoLDA0ODw"));
        Assert.Equal(Guid.Parse("8f3a1c52-77de-4b19-a6c0-5d2e91b4f307"), LexiconDocumentReader.EntryGuid("pgl_jzocUnfeSxmmwF0ukbTzBw"));
        Assert.Equal(Guid.Empty, LexiconDocumentReader.EntryGuid("pgl_AAAAAAAAAAAAAAAAAAAAAA"));
    }

    [Fact]
    public void ASignatureIdIsTheSha256OfItsEncodingAsPanGlossGoldenPairs()
    {
        Assert.Equal("sig_2db1c5e06e900a88b0f2440b82a04be8172f36de6b32f25ad4fe64471c2c1f4c",
            SigId("{\"pos\":\"posN\",\"features\":[{\"id\":\"__pos__\",\"symbolic\":[\"posN\"]}],\"mpr\":[\"mprA\"]}"));
    }

    [Fact]
    public void AStemIsStagedAsAnEntryWithTheGuidItsIdEncodesAndTheClassAndExceptionFeatureOfItsSignature()
    {
        var project = Seed();
        var file = Simple(project, null, Stem("pgl_AAECAwQFBgcICQoLDA0ODw", "zzstem", "zzgloss", NounId(project)));

        var dry = LexiconDocumentImport.Run(new(project.Path, file), TestActors.Person);
        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        Assert.Equal("dry-run", dry.Value!.Mode);
        Assert.Equal(1, dry.Value.Staged);
        Assert.Equal("fp-abc", dry.Value.SourceGrammarFingerprint);

        var staged = LexiconDocumentImport.Run(new(project.Path, file, "lexdoc"), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var shown = ProposalCommands.Show(new(project.Path, "0.1.0", staged.Value!.ProposalId!), TestActors.Person);
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        var entry = Assert.Single(shown.Value!.Operations, operation => operation.Kind == "lexical/lexDb/createEntries");
        Assert.Equal(CanonicalId.FromGuid(Guid.Parse("00010203-0405-0607-0809-0a0b0c0d0e0f")).Value, entry.EntityId);
        Assert.Contains(shown.Value.Operations, operation => operation.Kind == "grammar/moStemMsa/setInflectionClass");
        Assert.Contains(shown.Value.Operations, operation => operation.Kind == "grammar/moStemMsa/addRefProdRestrict");
        Assert.Contains(shown.Value.Operations, operation => operation.Kind == "lexical/lexSense/setGloss");
    }

    [Fact]
    public void EveryStemWhoseClassDoesNotMapIsReportedWithItsReasonAndNoneIsDropped()
    {
        var project = Seed();
        var good = NounSignature(project);
        var wrongPos = Signature(project.Pos.ToString(), null, (project.OtherClass.ToString(), "verbclass"));
        var neither = Signature(project.Pos.ToString(), null, (project.Pos.ToString(), "apos"));
        var absentMpr = Signature(project.Pos.ToString(), null, (Guid.NewGuid().ToString(), "ghost"));
        var twoClasses = Signature(project.Pos.ToString(), null, (project.Class.ToString(), "c1"), (SecondClass.ToString(), "c2"));
        var posN = Signature("posN", null, ("mprA", "mprA"));
        var unknownPos = Signature(Guid.NewGuid().ToString());
        var noPos = Signature(null);
        var extra = Signature(project.Pos.ToString(), ["gender"]);
        string Id(JsonObject sig) => sig["id"]!.GetValue<string>();
        JsonObject Of(string stem, JsonObject sig, string gloss = "g") => Stem(Guid.NewGuid(), stem, gloss, Id(sig));
        var file = Write(Document(project, project.Ws, [good, wrongPos, neither, absentMpr, twoClasses, posN, unknownPos, noPos, extra],
            Of("zzok", good), Of("zzwrongpos", wrongPos), Of("zzneither", neither), Of("zzabsent", absentMpr), Of("zztwo", twoClasses),
            Of("zzposn", posN), Of("zzunknownpos", unknownPos), Of("zznopos", noPos), Of("zzextra", extra),
            Of("zzempty", good, ""), Of("", good), Stem(Guid.NewGuid(), "zzmissing", "g", SigId("nothing")),
            Stem(Guid.NewGuid(), "zzinactive", "g", Id(good), new JsonObject { ["inactive"] = new JsonObject { ["diagnostics"] = new JsonArray("bad shape") } }),
            new JsonObject
            {
                ["authority"] = "supplied", ["dateCreated"] = Date, ["dateModified"] = Date, ["gloss"] = "g", ["id"] = Pgl(Guid.NewGuid()),
                ["signatures"] = new JsonArray(Id(good), Id(extra)), ["state"] = "active", ["stem"] = "zzmany",
            }));

        var outcome = LexiconDocumentImport.Run(new(project.Path, file, Limit: 200), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(1, outcome.Value!.Staged);
        Assert.Equal(13, outcome.Value.UnmappedCount);
        Assert.Equal(13, outcome.Value.Unmapped.Count);
        string Reason(string stem) => Assert.Single(outcome.Value.Unmapped, item => item.Stem == stem).Reason;
        Assert.Contains("does not belong", Reason("zzwrongpos"));
        Assert.Contains("neither an inflection class nor an exception feature", Reason("zzneither"));
        Assert.Contains("not an object of the project", Reason("zzabsent"));
        Assert.Contains("more than one inflection class", Reason("zztwo"));
        Assert.Contains("not a part of speech of the project", Reason("zzposn"));
        Assert.Contains("not a part of speech of the project", Reason("zzunknownpos"));
        Assert.Contains("no part of speech", Reason("zznopos"));
        Assert.Contains("does not import yet", Reason("zzextra"));
        Assert.Contains("no gloss", Reason("zzempty"));
        Assert.Contains("stem is empty", Assert.Single(outcome.Value.Unmapped, item => item.Stem == "").Reason);
        Assert.Contains("does not define", Reason("zzmissing"));
        Assert.Contains("inactive", Reason("zzinactive"));
        Assert.Contains("2 class signatures", Reason("zzmany"));
    }

    [Fact]
    public void AGlossLanguageThatIsNotAnAnalysisLanguageOfTheProjectLeavesEveryStemUnmapped()
    {
        var project = Seed();
        var sig = NounSignature(project);
        var file = Write(Document(project, "zz-Latn-QQ", [sig], Stem(Guid.NewGuid(), "zza", "g", NounId(project))));

        var outcome = LexiconDocumentImport.Run(new(project.Path, file), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(0, outcome.Value!.Staged);
        Assert.Contains("is not an analysis writing system", Assert.Single(outcome.Value.Unmapped).Reason);
    }

    private static void AddEntry(LcmCache cache, Project project, string form, string gloss, int glossWs, bool likeTheDocument = true)
    {
        var services = cache.ServiceLocator;
        var entry = services.GetInstance<ILexEntryFactory>().Create();
        var allomorph = services.GetInstance<IMoStemAllomorphFactory>().Create();
        entry.LexemeFormOA = allomorph;
        allomorph.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
        allomorph.Form.set_String(cache.DefaultVernWs, form);
        var msa = services.GetInstance<IMoStemMsaFactory>().Create();
        entry.MorphoSyntaxAnalysesOC.Add(msa);
        msa.PartOfSpeechRA = (IPartOfSpeech)services.GetInstance<ICmObjectRepository>().GetObject(project.Pos);
        if (likeTheDocument)
        {
            msa.InflectionClassRA = (IMoInflClass)services.GetInstance<ICmObjectRepository>().GetObject(project.Class);
            msa.ProdRestrictRC.Add((ICmPossibility)services.GetInstance<ICmObjectRepository>().GetObject(project.Exception));
        }
        var sense = services.GetInstance<ILexSenseFactory>().Create();
        entry.SensesOS.Add(sense);
        sense.MorphoSyntaxAnalysisRA = msa;
        sense.Gloss.set_String(glossWs, gloss);
    }

    [Fact]
    public void AnEntryTheProjectAlreadyHasByIdOrByFormPosAndGlossInTheDocumentsLanguageIsSkippedAndCounted()
    {
        var project = Seed(spanish: true);
        var known = Guid.NewGuid();
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(project.Path))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                AddEntry(cache, project, "zzsame", "zzdefaultgloss", cache.DefaultAnalWs);
                AddEntry(cache, project, "zzsamees", "zzesgloss", cache.ServiceLocator.WritingSystemManager.GetWsFromStr("es"));
                var withId = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create(known, cache.LangProject.LexDbOA);
                _ = withId;
            });
            new FwDataProjectLoader().SavePrivate(cache);
        }
        var english = LexiconDocumentImport.Run(new(project.Path, Write(Document(project, project.Ws, [NounSignature(project)],
            Stem(Guid.NewGuid(), "zzsame", "zzdefaultgloss", NounId(project)), Stem(Guid.NewGuid(), "zzsamees", "zzesgloss", NounId(project)),
            Stem(known, "zzbyid", "x", NounId(project)), Stem(Guid.NewGuid(), "zznew", "n", NounId(project))))), TestActors.Person);
        Assert.True(english.Succeeded, english.Refusal?.Message);
        Assert.Equal(2, english.Value!.SkippedIdentical);
        Assert.Equal(2, english.Value.Staged);

        var spanish = LexiconDocumentImport.Run(new(project.Path, Write(Document(project, "es", [NounSignature(project)],
            Stem(Guid.NewGuid(), "zzsame", "zzdefaultgloss", NounId(project)), Stem(Guid.NewGuid(), "zzsamees", "zzesgloss", NounId(project))))), TestActors.Person);
        Assert.True(spanish.Succeeded, spanish.Refusal?.Message);
        Assert.Equal(1, spanish.Value!.SkippedIdentical);
        Assert.Equal(1, spanish.Value.Staged);
    }

    [Fact]
    public void AStemThatDiffersFromAnExistingEntryOnlyInItsClassIsStagedAndListedAsANearMatch()
    {
        var project = Seed();
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(project.Path))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                AddEntry(cache, project, "zzsame", "zzdefaultgloss", cache.DefaultAnalWs, likeTheDocument: false));
            new FwDataProjectLoader().SavePrivate(cache);
        }
        var file = Write(Document(project, project.Ws, [NounSignature(project)],
            Stem(Guid.NewGuid(), "zzsame", "zzdefaultgloss", NounId(project))));

        var dry = LexiconDocumentImport.Run(new(project.Path, file), TestActors.Person);

        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        Assert.Equal(0, dry.Value!.SkippedIdentical);
        Assert.Equal(1, dry.Value.Staged);
        Assert.Equal(1, dry.Value.NearMatchCount);
        var near = Assert.Single(dry.Value.NearMatches!);
        Assert.Equal("the project", near.Origin);
        Assert.Contains("inflection class", near.Differs);
        Assert.Contains("exception features", near.Differs);
        Assert.True(LexiconDocumentImport.Run(new(project.Path, file, "lexdoc"), TestActors.Person).Succeeded);
    }

    [Fact]
    public void AnEntryIdThatIsAnotherClassOfObjectRefusesTheWholeCall()
    {
        var project = Seed();
        var file = Simple(project, null, Stem(project.Pos, "zzclash", "g", NounId(project)));

        var outcome = LexiconDocumentImport.Run(new(project.Path, file, "clash"), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.LexiconDocumentGuidTaken, outcome.Refusal!.Code);
        Assert.Empty(ProposalCommands.List(new(project.Path, "0.1.0")).Value!.Proposals);
    }

    [Fact]
    public void ASupersededStemIsCountedAndADocumentWithNothingToStageMakesNoDraft()
    {
        var project = Seed();
        var superseded = new JsonObject { ["superseded"] = new JsonObject { ["officialEntryId"] = "official-a" } };
        var file = Simple(project, null, Stem(Guid.NewGuid(), "zzold", "g", NounId(project), superseded),
            Stem(Guid.NewGuid(), "zznogloss", "", NounId(project)));

        var dry = LexiconDocumentImport.Run(new(project.Path, file), TestActors.Person);
        Assert.Equal(1, dry.Value!.SkippedSuperseded);
        Assert.Equal(1, dry.Value.UnmappedCount);
        var refused = LexiconDocumentImport.Run(new(project.Path, file, "none"), TestActors.Person);
        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.LexiconDocumentNothingToStage, refused.Refusal!.Code);
        Assert.Empty(ProposalCommands.List(new(project.Path, "0.1.0")).Value!.Proposals);
    }

    [Fact]
    public void MoreUnmappedStemsThanAPageAreListedByCursorUntilEveryOneIsSeen()
    {
        var project = Seed();
        var entries = Enumerable.Range(0, 30).Select(index => Stem(Guid.NewGuid(), "zzu" + index, "", NounId(project))).ToArray();
        var file = Simple(project, null, entries);

        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = LexiconDocumentImport.Run(new(project.Path, file, Cursor: cursor, Limit: 12), TestActors.Person);
            Assert.True(page.Succeeded, page.Refusal?.Message);
            Assert.Equal(30, page.Value!.UnmappedCount);
            seen.AddRange(page.Value.Unmapped.Select(item => item.Stem));
            cursor = page.Value.NextCursor;
            pages++;
        } while (cursor is not null);

        Assert.Equal(3, pages);
        Assert.Equal(30, seen.Distinct().Count());
        var bad = LexiconDocumentImport.Run(new(project.Path, file, Cursor: "not-a-cursor"), TestActors.Person);
        Assert.Equal(RefusalCodes.PagingInvalid, bad.Refusal!.Code);
        Assert.Equal(RefusalCodes.PagingInvalid, LexiconDocumentImport.Run(new(project.Path, file, Limit: 0), TestActors.Person).Refusal!.Code);
    }

    [Fact]
    public void AProjectThatChangesBetweenThePreviewAndTheStageLeavesNoDraftAndIsRefusedWithItsCode()
    {
        var project = Seed();
        var file = Simple(project, null, Stem(Guid.NewGuid(), "zzrace", "zzracegloss", NounId(project)));

        using (LexiconDocumentImport.BeforeStage.Set(() =>
        {
            using var cache = new FwDataProjectLoader().LoadScratchCopy(project.Path);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => AddEntry(cache, project, "zzrace", "zzracegloss", cache.DefaultAnalWs));
            new FwDataProjectLoader().SavePrivate(cache);
        }))
        {
            var outcome = LexiconDocumentImport.Run(new(project.Path, file, "race"), TestActors.Person);

            Assert.False(outcome.Succeeded);
            Assert.Equal(RefusalCodes.LexiconDocumentChangedSincePreview, outcome.Refusal!.Code);
        }
        Assert.Empty(ProposalCommands.List(new(project.Path, "0.1.0")).Value!.Proposals);
    }

    private string? CodeOf(Project project, Action<JsonObject> edit) =>
        LexiconDocumentImport.Run(new(project.Path, Simple(project, edit)), TestActors.Person).Refusal?.Code;

    [Fact]
    public void AnotherSchemaVersionIsRefusedWithItsCodeWhateverItsShape()
    {
        var project = Seed();
        Assert.Equal(RefusalCodes.LexiconDocumentSchemaUnsupported, CodeOf(project, document => document["schemaVersion"] = 1));
        Assert.Equal(RefusalCodes.LexiconDocumentSchemaUnsupported, CodeOf(project, document => document["schemaVersion"] = "2"));
        Assert.Equal(RefusalCodes.LexiconDocumentSchemaUnsupported, CodeOf(project, document => document["schemaVersion"] = 2.5));
        Assert.Equal(RefusalCodes.LexiconDocumentInvalid, CodeOf(project, document => document.Remove("schemaVersion")));
    }

    [Fact]
    public void ADocumentPanGlossWouldRefuseIsRefusedAsInvalid()
    {
        var project = Seed();
        void Entry(JsonObject document, Action<JsonObject> edit) => edit((JsonObject)((JsonArray)document["entries"]!)[0]!);
        var cases = new Dictionary<string, Action<JsonObject>>
        {
            ["unknown top-level field"] = document => document["extra"] = 1,
            ["unknown signature field"] = document => ((JsonObject)((JsonArray)document["signatures"]!)[0]!)["extra"] = 1,
            ["unknown entry field"] = document => Entry(document, entry => entry["extra"] = 1),
            ["snake case key"] = document => { document["grammar_name"] = "zz"; document.Remove("grammarName"); },
            ["date in ISO form"] = document => Entry(document, entry => entry["dateCreated"] = "2026-12-10T08:30:15Z"),
            ["date without milliseconds"] = document => Entry(document, entry => entry["dateModified"] = "2026-12-10 08:30:15"),
            ["authority unknown"] = document => Entry(document, entry => entry["authority"] = "official"),
            ["suppliedOverride without id"] = document => Entry(document, entry => entry["authority"] = new JsonObject { ["suppliedOverride"] = new JsonObject() }),
            ["suppliedOverride note number"] = document => Entry(document, entry => entry["authority"] = new JsonObject
                { ["suppliedOverride"] = new JsonObject { ["officialEntryId"] = "a", ["note"] = 3 } }),
            ["state unknown"] = document => Entry(document, entry => entry["state"] = "deleted"),
            ["superseded id not a string"] = document => Entry(document, entry => entry["state"] = new JsonObject { ["superseded"] = new JsonObject { ["officialEntryId"] = 3 } }),
            ["inactive diagnostics not strings"] = document => Entry(document, entry => entry["state"] = new JsonObject { ["inactive"] = new JsonObject { ["diagnostics"] = new JsonArray(1) } }),
            ["null gloss"] = document => Entry(document, entry => entry["gloss"] = null),
            ["entry id not canonical"] = document => Entry(document, entry => entry["id"] = "pgl_AAAAAAAAAAAAAAAAAAAAAB"),
            ["entry id wrong prefix"] = document => Entry(document, entry => entry["id"] = "xyz_AAAAAAAAAAAAAAAAAAAAAA"),
            ["signature id malformed"] = document => ((JsonObject)((JsonArray)document["signatures"]!)[0]!)["id"] = "sig_short",
            ["duplicate signature id"] = document =>
            {
                var signatures = (JsonArray)document["signatures"]!;
                signatures.Add(signatures[0]!.DeepClone());
            },
            ["duplicate entry id"] = document =>
            {
                var entries = (JsonArray)document["entries"]!;
                entries.Add(entries[0]!.DeepClone());
            },
        };
        foreach (var (name, edit) in cases)
            Assert.True(RefusalCodes.LexiconDocumentInvalid == CodeOf(project, edit), name);
    }

    [Fact]
    public void ARepeatedJsonKeyAndAMissingFileAreRefusedWithTheirCodes()
    {
        var project = Seed();
        var path = Path.Combine(_root, "dup.json");
        File.WriteAllText(path, File.ReadAllText(Simple(project)).Replace("\"grammarName\":\"zz\"", "\"grammarName\":\"zz\",\"grammarName\":\"yy\""));
        Assert.Equal(RefusalCodes.LexiconDocumentInvalid, LexiconDocumentImport.Run(new(project.Path, path), TestActors.Person).Refusal!.Code);
        File.WriteAllText(path, "not json");
        Assert.Equal(RefusalCodes.LexiconDocumentInvalid, LexiconDocumentImport.Run(new(project.Path, path), TestActors.Person).Refusal!.Code);
        Assert.Equal(RefusalCodes.LexiconDocumentFileUnreadable, LexiconDocumentImport.Run(new(project.Path, Path.Combine(_root, "absent.json")), TestActors.Person).Refusal!.Code);
    }
}
