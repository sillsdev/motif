using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Cellar;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Trial and Apply run an operation's handler once each on copies of one project, so a handler that gives a new object a
/// random guid makes the two grammars differ and fails parity. Each sample here applies one operation to two copies of
/// the same saved project and compares the two through the digest the parity check uses.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class OperationParityTests(PristineProjectFixture pristine)
{
    /// <summary>Seeds a project and builds operations once for both copies.</summary>
    private sealed record Sample(string Kind, Func<LcmCache, Guid> Seed, Func<LcmCache, Guid, OperationEnvelope[]> Operations);

    private static OperationEnvelope Op(string kind, CanonicalId? target = null, CanonicalId? entity = null,
        object? after = null, Placement? placement = null) =>
        new(CanonicalId.Mint(), kind, entityId: entity, target: target,
            after: after is null ? null : JsonSerializer.SerializeToElement(after), placement: placement);

    private static CanonicalId Id(ICmObject item) => CanonicalId.FromGuid(item.Guid);

    private static Guid NoSeed(LcmCache _) => Guid.Empty;

    private static Guid InUnitOfWork(LcmCache cache, Func<Guid> action)
    {
        Guid result = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => result = action());
        return result;
    }

    private static string[] Categories(LcmCache cache) =>
        cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Select(item => Id(item).Value).ToArray();

    private static string VernWs(LcmCache cache) => cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);

    private static string AnalWs(LcmCache cache) => cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);

    private static Guid SeedCategories(LcmCache cache) => InUnitOfWork(cache, () =>
    {
        var list = cache.LangProject.PartsOfSpeechOA ??= cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
        foreach (var name in new[] { "Noun", "Verb" })
        {
            var category = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create(Guid.NewGuid(), list);
            category.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString(name, cache.DefaultAnalWs));
        }
        cache.LangProject.MorphologicalDataOA ??= cache.ServiceLocator.GetInstance<IMoMorphDataFactory>().Create();
        return cache.LangProject.MorphologicalDataOA.Guid;
    });

    private static OperationEnvelope CompoundRule(LcmCache cache, string kind, bool headLast)
    {
        var (noun, verb) = (Categories(cache)[0], Categories(cache)[1]);
        object after = kind == "endocentric"
            ? new { kind, left = noun, right = verb, headLast }
            : new { kind, left = noun, right = verb, result = noun };
        return Op(CompoundRuleCreateOperationKinds.Create, Id(cache.LangProject.MorphologicalDataOA), CanonicalId.Mint(), after);
    }

    private static ILexEntry CreateEntry(LcmCache cache, string? form = null, bool withSense = false,
        bool withMsa = false, string? gloss = null, bool affix = false)
    {
        var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create(Guid.NewGuid(), cache.LangProject.LexDbOA);
        if (form is not null)
        {
            IMoForm allomorph = affix
                ? cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create()
                : cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = allomorph;
            allomorph.Form.set_String(cache.DefaultVernWs, form);
            allomorph.MorphTypeRA = cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>().GetObject(
                affix ? MoMorphTypeTags.kguidMorphPrefix : MoMorphTypeTags.kguidMorphStem);
        }
        if (withMsa)
            entry.MorphoSyntaxAnalysesOC.Add(cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create());
        if (withSense)
        {
            var sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create(Guid.NewGuid(), entry);
            if (gloss is not null)
                sense.Gloss.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString(gloss, cache.DefaultAnalWs));
        }
        return entry;
    }

    private static OperationEnvelope Listing(string kind, Dictionary<string, object> payload, LcmCache cache)
    {
        payload["listEntity"] = CanonicalId.Mint().Value;
        return Op(kind, Id(cache.LangProject), CanonicalId.Mint(), payload);
    }

    private static ICmObject ResolveGeneratedOwner(LcmCache cache, string kind, FieldWriteCapability write, string childClass)
    {
        if (kind == CmPossibilityListPossibilitiesOperationKinds.Create)
        {
            var factory = cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>();
            return childClass switch
            {
                "CmPossibility" => cache.LangProject.MorphologicalDataOA.ProdRestrictOA ??= factory.Create(),
                "PhPhonRuleFeat" => cache.LangProject.PhonologicalDataOA.PhonRuleFeatsOA ??= factory.Create(),
                _ => cache.LangProject.PartsOfSpeechOA ??= factory.Create(),
            };
        }
        var ownerClass = write.OwnerClass ?? write.DeclaringClass;
        if (ownerClass == "PhTerminalUnit") ownerClass = "PhPhoneme";
        return OwningFieldCapabilityTests.MakeOwner(cache, ownerClass);
    }

    private static Placement? AppendPlacement(LcmCache cache, ICmObject owner, FieldWriteCapability write)
    {
        if (write.Placement != FieldWritePlacement.RequiredWhenNonempty) return null;
        var flid = cache.MetaDataCacheAccessor.GetFieldId(owner.ClassName, write.Field, true);
        var count = cache.DomainDataByFlid.get_VecSize(owner.Hvo, flid);
        if (count == 0) return null;
        var last = cache.ServiceLocator.ObjectRepository.GetObject(cache.DomainDataByFlid.get_VecItem(owner.Hvo, flid, count - 1));
        return new Placement(after: Id(last), before: null);
    }

    private static Sample GeneratedOwningCreateSample(string kind, FieldWriteCapability write, string childClass) => new(
        kind,
        cache => InUnitOfWork(cache, () => ResolveGeneratedOwner(cache, kind, write, childClass).Guid),
        (cache, ownerGuid) =>
        {
            var owner = cache.ServiceLocator.ObjectRepository.GetObject(ownerGuid);
            object after = write.CreatePayload == OwningCreatePayload.ClassProperty
                ? new { @class = childClass }
                : new { };
            return [Op(kind, Id(owner), CanonicalId.Mint(), after, AppendPlacement(cache, owner, write))];
        });

    private static Sample SimpleOwnerCreateSample(string kind, string ownerClass) => new(
        kind,
        cache => InUnitOfWork(cache, () => OwningFieldCapabilityTests.MakeOwner(cache, ownerClass).Guid),
        (cache, ownerGuid) => [Op(kind, CanonicalId.FromGuid(ownerGuid), CanonicalId.Mint(), new { })]);

    private static Sample TextCreateSample(bool parsed) => new(
        LangProjectTextsOperationKinds.Create,
        cache => InUnitOfWork(cache, () => cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
            .Create(TsStringUtils.MakeString("kala", cache.DefaultVernWs)).Guid),
        (cache, wordGuid) =>
        {
            var vern = VernWs(cache);
            var anal = AnalWs(cache);
            var word = CanonicalId.FromGuid(wordGuid).Value;
            object paragraph = parsed
                ? new
                {
                    id = CanonicalId.Mint().Value,
                    ws = vern,
                    text = "kala.",
                    segments = new[]
                    {
                        new
                        {
                            id = CanonicalId.Mint().Value,
                            beginOffset = 0,
                            words = new[] { word },
                            freeTranslation = "fish",
                            literalTranslation = "fish",
                            notes = new[] { new { id = CanonicalId.Mint().Value, text = "note" } },
                        },
                    },
                }
                : new
                {
                    id = CanonicalId.Mint().Value,
                    ws = vern,
                    segments = new[]
                    {
                        new { id = CanonicalId.Mint().Value, words = new[] { word } },
                    },
                };
            object after = parsed
                ? new
                {
                    name = new { ws = anal, text = "Story" },
                    contents = CanonicalId.Mint().Value,
                    analysisWs = anal,
                    paragraphs = new[] { paragraph },
                }
                : new
                {
                    name = new { ws = anal, text = "Story" },
                    contents = CanonicalId.Mint().Value,
                    paragraphs = new[] { paragraph },
                };
            return [Op(LangProjectTextsOperationKinds.Create, Id(cache.LangProject), CanonicalId.Mint(), after)];
        });

    private static Sample StyleCreateSample() => new(
        StyleCreateOperationKinds.Create,
        cache => InUnitOfWork(cache, () =>
        {
            // Heading 1 depends on Normal, and a fresh project may already contain either.
            foreach (var existing in cache.LangProject.StylesOC.Where(s => s.Name == "Heading 1").ToArray())
                existing.Delete();
            if (cache.LangProject.StylesOC.All(s => s.Name != "Normal"))
            {
                var normal = StandardStyles.Find("Normal", StyleType.kstParagraph)!;
                OperationHandlerRegistry.Resolve(StyleCreateOperationKinds.Create, "seed")
                    .ApplyAndCaptureEffect(cache, Op(StyleCreateOperationKinds.Create, Id(cache.LangProject),
                        CanonicalId.FromGuid(normal.Guid), new { name = "Normal", type = "paragraph" }), []);
            }
            return cache.LangProject.Guid;
        }),
        (cache, _) =>
        {
            var heading = StandardStyles.Find("Heading 1", StyleType.kstParagraph)!;
            return [Op(StyleCreateOperationKinds.Create, Id(cache.LangProject),
                CanonicalId.FromGuid(heading.Guid), new { name = "Heading 1", type = "paragraph" })];
        });

    private static Sample AdhocProhibitionSample(bool morpheme) => new(
        AdhocProhibitionCreateOperationKinds.Create,
        cache => InUnitOfWork(cache, () =>
        {
            cache.LangProject.MorphologicalDataOA ??= cache.ServiceLocator.GetInstance<IMoMorphDataFactory>().Create();
            CreateEntry(cache, form: "pa", withMsa: true);
            CreateEntry(cache, form: "ta", withMsa: true);
            return cache.LangProject.MorphologicalDataOA.Guid;
        }),
        (cache, morphGuid) =>
        {
            var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                .OrderBy(e => e.Guid).ToArray();
            var (first, second) = morpheme
                ? (Id(entries[0].MorphoSyntaxAnalysesOC.First()).Value, Id(entries[1].MorphoSyntaxAnalysesOC.First()).Value)
                : (Id(entries[0].LexemeFormOA).Value, Id(entries[1].LexemeFormOA).Value);
            return [Op(AdhocProhibitionCreateOperationKinds.Create, CanonicalId.FromGuid(morphGuid), CanonicalId.Mint(),
                new
                {
                    kind = morpheme ? AdhocProhibitionPayload.Morpheme : AdhocProhibitionPayload.Allomorph,
                    first,
                    rest = new[] { second },
                    adjacency = "adjacent-to-right",
                })];
        });

    private static Sample AlternateFormSample(bool process) => new(
        LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms,
        cache => InUnitOfWork(cache, () => CreateEntry(cache, form: "ba", affix: process).Guid),
        (cache, entryGuid) =>
        {
            object after = process
                ? new { @class = "MoAffixProcess", morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphPrefix).Value }
                : new { morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value, ws = VernWs(cache), text = "bi" };
            return [Op(LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms,
                CanonicalId.FromGuid(entryGuid), CanonicalId.Mint(), after)];
        });

    private static Sample LexemeFormSample(bool process) => new(
        LexEntryLexemeFormOperationKinds.CreateLexemeForm,
        cache => InUnitOfWork(cache, () => CreateEntry(cache).Guid),
        (cache, entryGuid) =>
        {
            object after = process
                ? new { @class = "MoAffixProcess", morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphPrefix).Value }
                : new { morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value, ws = VernWs(cache), text = "ka" };
            return [Op(LexEntryLexemeFormOperationKinds.CreateLexemeForm,
                CanonicalId.FromGuid(entryGuid), CanonicalId.Mint(), after)];
        });

    private static Sample SegmentNotesSample() => new(
        EditTextNotesOperationKinds.Set,
        cache => InUnitOfWork(cache, () =>
        {
            var text = cache.ServiceLocator.GetInstance<ITextFactory>().Create(Guid.NewGuid());
            text.ContentsOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create(Guid.NewGuid());
            var para = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create(Guid.NewGuid());
            text.ContentsOA.ParagraphsOS.Add(para);
            para.Contents = TsStringUtils.MakeString("hi.", cache.DefaultVernWs);
            while (para.SegmentsOS.Count > 0) para.SegmentsOS.RemoveAt(para.SegmentsOS.Count - 1);
            return cache.ServiceLocator.GetInstance<ISegmentFactory>().Create(para, 0, cache, Guid.NewGuid()).Guid;
        }),
        (cache, segmentGuid) => [Op(EditTextNotesOperationKinds.Set, CanonicalId.FromGuid(segmentGuid),
            after: new
            {
                ws = AnalWs(cache),
                note = new { id = CanonicalId.Mint().Value, text = "check" },
                expected = Array.Empty<object>(),
            })]);

    private static Guid SeedScriptureSourceAndAnalysis(LcmCache cache, bool withOtherApproval)
    {
        var sourceId = CanonicalId.Mint();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            OperationHandlerRegistry.Resolve(ScriptureSourceOperationKinds.Create, "seed").ApplyAndCaptureEffect(cache,
                Op(ScriptureSourceOperationKinds.Create, Id(cache.LangProject), sourceId, new
                {
                    listEntity = CanonicalId.Mint().Value,
                    id = "WEB",
                    name = "Bible",
                    versification = "English",
                    context = "GEN",
                    kind = "paratext",
                }), []);
            var word = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("kala", cache.DefaultVernWs));
            var created = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
            word.AnalysesOC.Add(created);
            var analysis = created.Guid;
            if (withOtherApproval)
            {
                OperationHandlerRegistry.Resolve(ScriptureApprovalOperationKinds.Approve, "seed").ApplyAndCaptureEffect(cache,
                    Op(ScriptureApprovalOperationKinds.Approve, sourceId, after: new
                    {
                        passage = "MAT 5",
                        anchor = "MAT 5:3#1",
                        installation = Guid.NewGuid().ToString("D"),
                        analysis = CanonicalId.FromGuid(analysis).Value,
                        verse = "abcd",
                        word = "kala",
                    }), []);
            }
        });
        return sourceId.ToGuid();
    }

    private static Sample ScriptureApprovalSample(bool clear) => new(
        clear ? ScriptureApprovalOperationKinds.Clear : ScriptureApprovalOperationKinds.Approve,
        cache => SeedScriptureSourceAndAnalysis(cache, withOtherApproval: clear),
        (cache, sourceGuid) =>
        {
            var installation = Guid.NewGuid().ToString("D");
            if (clear)
            {
                return [Op(ScriptureApprovalOperationKinds.Clear, CanonicalId.FromGuid(sourceGuid), after: new
                {
                    passage = "MAT 5",
                    anchor = "MAT 5:3#1",
                    installation,
                })];
            }
            var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisRepository>().AllInstances().First();
            return [Op(ScriptureApprovalOperationKinds.Approve, CanonicalId.FromGuid(sourceGuid), after: new
            {
                passage = "MAT 5",
                anchor = "MAT 5:3#1",
                installation,
                analysis = Id(analysis).Value,
                verse = "abcd",
                word = "kala",
            })];
        });

    private static Sample TextParagraphsSample(bool custom) => new(
        TextParagraphsOperationKinds.Set,
        cache => custom
            ? InUnitOfWork(cache, () =>
            {
                var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
                metadata.AddCustomField("LexEntry", "ZedText", CellarPropertyType.OwningAtomic,
                    metadata.GetClassId("StText"), string.Empty, 0, Guid.Empty);
                return CreateEntry(cache, form: "kala").Guid;
            })
            : NoSeed(cache),
        (cache, targetGuid) =>
        [
            Op(TextParagraphsOperationKinds.Set,
                custom ? CanonicalId.FromGuid(targetGuid) : Id(cache.LangProject.LexDbOA),
                after: new
                {
                    field = custom ? "custom:LexEntry.ZedText" : "LexDb.Introduction",
                    order = new string?[] { null },
                    removed = Array.Empty<string>(),
                    changed = new[]
                    {
                        new { index = 0, key = (string?)null, runs = new[] { new { text = "hello", ws = AnalWs(cache) } } },
                    },
                    expected = new { },
                }),
        ]);

    private static Sample GuidePatternCreateSample() => new(
        GuidePatternOperationKinds.Create,
        cache =>
        {
            SeededGdrs.Seed(cache);
            return InUnitOfWork(cache, () =>
            {
                CreateEntry(cache, form: "pa", withMsa: true);
                CreateEntry(cache, form: "ta", withMsa: true);
                return GdrSectionSupport.FindAny(cache, "GDR-2")!.Guid;
            });
        },
        (cache, sectionGuid) =>
        {
            var section = (ICmPossibility)cache.ServiceLocator.ObjectRepository.GetObject(sectionGuid);
            var msas = cache.ServiceLocator.GetInstance<IMoStemMsaRepository>().AllInstances()
                .OrderBy(m => m.Guid).Cast<IMoMorphSynAnalysis>().Take(2).ToArray();
            var anal = AnalWs(cache);
            var projectName = cache.ProjectId.Name;
            var block = new GuidePatternBlock("cli:person", GuidePatternBlock.PersonClass,
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), null, null, null,
                GuideClaimStamp.Of(section), GuideMorphemeStamp.Of(msas, []), []);
            var lines = block.Lines(_ => "item");
            var blockChanged = lines.Select((line, index) => new TextParagraphChange(index, null, null, [new TextRun(line, anal)])).ToArray();
            var blockPayload = new TextParagraphsPayload("CmPossibility.Discussion", lines.Select(_ => (string?)null).ToArray(),
                blockChanged, [], new Dictionary<string, TextParagraphExpected>(StringComparer.Ordinal));
            var forms = msas.Select(msa =>
            {
                var label = ((ILexEntry)msa.Owner).HeadWord.Text;
                var run = new TextRun(label, anal, ObjData: GdrReader.ItemLinkData(cache, projectName, msa));
                var formPayload = new TextParagraphsPayload("CmPossibility.Discussion", [null],
                    [new TextParagraphChange(0, null, null, [run])], [],
                    new Dictionary<string, TextParagraphExpected>(StringComparer.Ordinal));
                return new { entity = CanonicalId.Mint().Value, name = label, paragraphs = formPayload.ToJson() };
            }).ToArray();
            return [Op(GuidePatternOperationKinds.Create, Id(cache.LangProject), CanonicalId.Mint(), new
            {
                parent = Id(section).Value,
                name = GuidePatternBlock.NamePrefix + string.Join(" | ", forms.Select(f => f.name)),
                ws = anal,
                paragraphs = blockPayload.ToJson(),
                forms,
            })];
        });

    private static IReadOnlyDictionary<string, Sample> BuildSamples()
    {
        OperationRegistryBootstrap.Initialize();
        var samples = new Dictionary<string, Sample>(StringComparer.Ordinal);

        void Add(string name, Sample sample) => samples.Add(name, sample);

        // Generic owning creates come from the generator's declared FieldWriteCapability metadata.
        foreach (var kind in OperationHandlerRegistry.RegisteredKinds.Order(StringComparer.Ordinal))
        {
            var write = OperationHandlerRegistry.FieldWrites(kind)
                .FirstOrDefault(w => w.Verb == RecordWriteVerb.AddObject && w.CreatePayload != OwningCreatePayload.Unspecified);
            if (write is null) continue;
            var children = write.ChildClasses.Order(StringComparer.Ordinal).ToArray();
            if (children.Length == 1)
                Add(kind, GeneratedOwningCreateSample(kind, write, children[0]));
            else
                foreach (var child in children)
                    Add($"{kind} ({child})", GeneratedOwningCreateSample(kind, write, child));
        }

        Add(GuideSourceOperationKinds.Create, new(GuideSourceOperationKinds.Create, NoSeed, (cache, _) =>
            [Listing(GuideSourceOperationKinds.Create, new()
            {
                ["kind"] = "grammar",
                ["kindEntity"] = CanonicalId.Mint().Value,
                ["title"] = "A Grammar",
                ["ws"] = "en",
                ["lines"] = new GuideSourceBlock("cli:person", "person", DateTimeOffset.UtcNow,
                    new Dictionary<string, string> { ["citation"] = "c" }).Lines(),
            }, cache)]));
        Add(GdrSectionOperationKinds.Create, new(GdrSectionOperationKinds.Create, NoSeed, (cache, _) =>
            [Listing(GdrSectionOperationKinds.Create, new() { ["id"] = "GDR-1", ["title"] = "Title", ["ws"] = "en" }, cache)]));
        Add(ScriptureSourceOperationKinds.Create, new(ScriptureSourceOperationKinds.Create, NoSeed, (cache, _) =>
            [Listing(ScriptureSourceOperationKinds.Create, new()
            {
                ["id"] = "WEB",
                ["name"] = "Bible",
                ["versification"] = "English",
                ["context"] = "GEN",
                ["kind"] = "paratext",
            }, cache)]));
        Add(LexDbEntriesOperationKinds.Create, new(LexDbEntriesOperationKinds.Create, NoSeed, (cache, _) =>
            [Op(LexDbEntriesOperationKinds.Create, Id(cache.LangProject.LexDbOA), CanonicalId.Mint(), new { })]));
        Add(LexExampleOperationKinds.Create, new(LexExampleOperationKinds.Create,
            cache => InUnitOfWork(cache, () => CreateEntry(cache, form: "x", withSense: true).SensesOS[0].Guid),
            (cache, senseGuid) => [Op(LexExampleOperationKinds.Create, CanonicalId.FromGuid(senseGuid), CanonicalId.Mint(), new
            {
                text = new[] { new { ws = "en", text = "x" } },
                translations = new[] { new { id = CanonicalId.Mint().Value, type = "free", text = new[] { new { ws = "en", text = "y" } } } },
            })]));
        Add(CompoundRuleCreateOperationKinds.Create + " endocentric",
            new(CompoundRuleCreateOperationKinds.Create, SeedCategories, (cache, _) => [CompoundRule(cache, "endocentric", true)]));
        Add(CompoundRuleCreateOperationKinds.Create + " exocentric",
            new(CompoundRuleCreateOperationKinds.Create, SeedCategories, (cache, _) => [CompoundRule(cache, "exocentric", true)]));

        Add(LangProjectTextsOperationKinds.Create + " legacy", TextCreateSample(parsed: false));
        Add(LangProjectTextsOperationKinds.Create + " parsed", TextCreateSample(parsed: true));
        Add(StyleCreateOperationKinds.Create, StyleCreateSample());
        Add(AdhocProhibitionCreateOperationKinds.Create + " morpheme", AdhocProhibitionSample(morpheme: true));
        Add(AdhocProhibitionCreateOperationKinds.Create + " allomorph", AdhocProhibitionSample(morpheme: false));
        Add(ComplexFormRefCreateOperationKinds.Create, new(ComplexFormRefCreateOperationKinds.Create,
            cache => InUnitOfWork(cache, () =>
            {
                CreateEntry(cache, form: "base");
                return CreateEntry(cache, form: "derived").Guid;
            }),
            (cache, entryGuid) =>
            {
                var component = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                    .First(e => e.Guid != entryGuid);
                var complexType = cache.LangProject.LexDbOA.ComplexEntryTypesOA.PossibilitiesOS.OfType<ILexEntryType>().First();
                return [Op(ComplexFormRefCreateOperationKinds.Create, CanonicalId.FromGuid(entryGuid), CanonicalId.Mint(), new
                {
                    complexTypes = new[] { Id(complexType).Value },
                    components = new[] { Id(component).Value },
                })];
            }));
        Add(LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms + " allomorph", AlternateFormSample(process: false));
        Add(LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms + " process", AlternateFormSample(process: true));
        Add(LangProjectWordformsOperationKinds.Create, new(LangProjectWordformsOperationKinds.Create, NoSeed, (cache, _) =>
            [Op(LangProjectWordformsOperationKinds.Create, Id(cache.LangProject), CanonicalId.Mint(),
                new { ws = VernWs(cache), text = "kala" })]));

        Add(LexEntryLexemeFormOperationKinds.CreateLexemeForm + " allomorph", LexemeFormSample(process: false));
        Add(LexEntryLexemeFormOperationKinds.CreateLexemeForm + " process", LexemeFormSample(process: true));
        Add(VariantRefCreateOperationKinds.Create, new(VariantRefCreateOperationKinds.Create,
            cache => InUnitOfWork(cache, () =>
            {
                CreateEntry(cache, form: "main");
                return CreateEntry(cache, form: "var").Guid;
            }),
            (cache, entryGuid) =>
            {
                var component = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                    .First(e => e.Guid != entryGuid);
                var variantType = cache.LangProject.LexDbOA.VariantEntryTypesOA.PossibilitiesOS.OfType<ILexEntryType>().First();
                return [Op(VariantRefCreateOperationKinds.Create, CanonicalId.FromGuid(entryGuid), CanonicalId.Mint(), new
                {
                    component = Id(component).Value,
                    variantType = Id(variantType).Value,
                })];
            }));
        Add(FsFeatStrucFeatureSpecsOperationKinds.CreateFeatureSpecs,
            SimpleOwnerCreateSample(FsFeatStrucFeatureSpecsOperationKinds.CreateFeatureSpecs, "FsFeatStruc"));
        Add(MoAffixAllomorphMsEnvFeaturesOperationKinds.CreateMsEnvFeatures,
            SimpleOwnerCreateSample(MoAffixAllomorphMsEnvFeaturesOperationKinds.CreateMsEnvFeatures, "MoAffixAllomorph"));
        Add(MoDerivAffMsaMsFeaturesOperationKinds.CreateFromMsFeatures,
            SimpleOwnerCreateSample(MoDerivAffMsaMsFeaturesOperationKinds.CreateFromMsFeatures, "MoDerivAffMsa"));
        Add(MoDerivAffMsaMsFeaturesOperationKinds.CreateToMsFeatures,
            SimpleOwnerCreateSample(MoDerivAffMsaMsFeaturesOperationKinds.CreateToMsFeatures, "MoDerivAffMsa"));
        Add(MoInflAffMsaInflFeatsOperationKinds.CreateInflFeats,
            SimpleOwnerCreateSample(MoInflAffMsaInflFeatsOperationKinds.CreateInflFeats, "MoInflAffMsa"));
        Add(MoStemMsaMsFeaturesOperationKinds.CreateMsFeatures,
            SimpleOwnerCreateSample(MoStemMsaMsFeaturesOperationKinds.CreateMsFeatures, "MoStemMsa"));
        Add(EditTextNotesOperationKinds.Set, SegmentNotesSample());
        Add(TextParagraphsOperationKinds.Set + " stock", TextParagraphsSample(custom: false));
        Add(TextParagraphsOperationKinds.Set + " custom", TextParagraphsSample(custom: true));
        Add(ScriptureApprovalOperationKinds.Approve, ScriptureApprovalSample(clear: false));
        Add(ScriptureApprovalOperationKinds.Clear, ScriptureApprovalSample(clear: true));
        Add(WfiAnalysisAgentEvaluationOperationKinds.Add, new(WfiAnalysisAgentEvaluationOperationKinds.Add,
            cache => InUnitOfWork(cache, () =>
            {
                var word = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("kala", cache.DefaultVernWs));
                var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                word.AnalysesOC.Add(analysis);
                return analysis.Guid;
            }),
            (_, analysisGuid) => [Op(WfiAnalysisAgentEvaluationOperationKinds.Add, CanonicalId.FromGuid(analysisGuid), after: new
            {
                agent = new { id = CanonicalId.Mint().Value, name = "motif-test-agent", version = "1.0" },
                member = AgentEvaluationPayload.Approves,
            })]));
        Add(WfiAnalysisOperationKinds.CreateAnalysis, new(WfiAnalysisOperationKinds.CreateAnalysis,
            cache => InUnitOfWork(cache, () => cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("kala", cache.DefaultVernWs)).Guid),
            (_, wordGuid) => [Op(WfiAnalysisOperationKinds.CreateAnalysis, CanonicalId.FromGuid(wordGuid), CanonicalId.Mint(), new
            {
                morphs = new[] { new { guessedString = "kala" } },
            })]));
        Add(LexEntryMergeOperationKinds.Merge, new(LexEntryMergeOperationKinds.Merge,
            cache => InUnitOfWork(cache, () =>
            {
                CreateEntry(cache, form: "cat", withSense: true, gloss: "feline");
                return CreateEntry(cache, form: "dog", withSense: true, gloss: "canine").Guid;
            }),
            (cache, mergedGuid) =>
            {
                var survivor = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                    .First(e => e.Guid != mergedGuid);
                return [Op(LexEntryMergeOperationKinds.Merge, CanonicalId.FromGuid(mergedGuid), after: new
                {
                    lexicon = Id(cache.LangProject.LexDbOA).Value,
                    into = Id(survivor).Value,
                    duplicateSensesLeft = Array.Empty<string>(),
                })];
            }));
        Add(GuidePatternOperationKinds.Create, GuidePatternCreateSample());

        return samples;
    }

    private static readonly IReadOnlyDictionary<string, Sample> Samples = BuildSamples();

    [Fact]
    public void DerivedGuidsAreStableForAParentAndRole() =>
        Assert.Equal(Guid.Parse("d8b8218b-22ff-8f6a-9fa4-86d4a260dd97"),
            CreateIdentity.Derived(Guid.Parse("11111111-2222-3333-4444-555555555555"), "left"));

    [Fact]
    public void EveryRegisteredOperationKindHasAParitySampleOrAnExemption()
    {
        OperationRegistryBootstrap.Initialize();
        var registered = OperationHandlerRegistry.RegisteredKinds.ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(registered);

        var sampled = Samples.Values.Select(sample => sample.Kind).ToHashSet(StringComparer.Ordinal);
        var exempt = OperationParityExemptions.ByKind;

        var missing = registered.Where(kind => !sampled.Contains(kind) && !exempt.ContainsKey(kind))
            .Order(StringComparer.Ordinal).ToArray();
        var stale = exempt.Keys.Where(kind => !registered.Contains(kind))
            .Order(StringComparer.Ordinal).ToArray();
        var overlap = sampled.Where(exempt.ContainsKey)
            .Order(StringComparer.Ordinal).ToArray();
        var blank = exempt.Where(pair => string.IsNullOrWhiteSpace(pair.Value)).Select(pair => pair.Key)
            .Order(StringComparer.Ordinal).ToArray();
        var unknownSampled = sampled.Where(kind => !registered.Contains(kind))
            .Order(StringComparer.Ordinal).ToArray();

        Assert.True(missing.Length == 0, "Registered kinds missing a parity sample or exemption:\n" + string.Join('\n', missing));
        Assert.True(stale.Length == 0, "Stale exemption rows for unregistered kinds:\n" + string.Join('\n', stale));
        Assert.True(overlap.Length == 0, "Kinds that have both a parity sample and an exemption row:\n" + string.Join('\n', overlap));
        Assert.True(blank.Length == 0, "Exemption rows without a reason:\n" + string.Join('\n', blank));
        Assert.True(unknownSampled.Length == 0, "Samples naming unregistered kinds:\n" + string.Join('\n', unknownSampled));
    }

    public static TheoryData<string> SampleNames => new(Samples.Keys.Order(StringComparer.Ordinal));

    [Theory]
    [MemberData(nameof(SampleNames))]
    public void ApplyingAnOperationToTwoCopiesOfOneProjectMakesTheSameGrammar(string name)
    {
        var sample = Samples[name];
        using var seeded = pristine.NewScratch();
        var anchor = sample.Seed(seeded);
        new FwDataProjectLoader().SavePrivate(seeded);
        var saved = seeded.ProjectId.Path;
        var folder = Path.GetDirectoryName(saved)!;
        var copies = new[] { "trial", "apply" }.Select(role =>
        {
            var path = Path.Combine(folder, role + "-" + Guid.NewGuid().ToString("N") + ".fwdata");
            File.Copy(saved, path);
            return new FwDataProjectLoader().LoadScratchCache(path);
        }).ToArray();
        try
        {
            var operations = sample.Operations(copies[0], anchor);
            foreach (var cache in copies)
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    foreach (var operation in operations)
                        OperationHandlerRegistry.Resolve(operation.Kind, "test").ApplyAndCaptureEffect(cache, operation, []);
                });

            var differing = BaselineSemanticDigest.DifferingObjects(copies[0], copies[1], 20);
            Assert.Empty(differing);
            Assert.Equal(BaselineSemanticDigest.Compute(copies[0]), BaselineSemanticDigest.Compute(copies[1]));
        }
        finally
        {
            foreach (var cache in copies) cache.Dispose();
        }
    }
}
